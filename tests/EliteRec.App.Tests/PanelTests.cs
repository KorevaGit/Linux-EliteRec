using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.VisualTree;
using EliteRec.App;
using EliteRec.Core.Audio;
using EliteRec.Core.Settings;
using EliteRec.Core.Recording;
using EliteRec.Encoding;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(EliteRec.App.Tests.HeadlessSetup))]

namespace EliteRec.App.Tests;

public static class HeadlessSetup
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

public class PanelTests
{

    [AvaloniaFact]
    public void OpenSettingsWindowUsesTheSelectedPalette()
    {
        var window = new SettingsWindow { RequestedThemeVariant = ThemeVariant.Dark };
        window.Show();
        try
        {
            var frame = Assert.Single(window.GetVisualDescendants().OfType<Border>(), b => b.Classes.Contains("frame"));
            var title = Assert.Single(window.GetVisualDescendants().OfType<TitleBar>());
            Assert.Equal(Colors.Transparent, Assert.IsAssignableFrom<ISolidColorBrush>(title.Background).Color);
            Assert.Equal(Color.Parse("#222222"), Assert.IsAssignableFrom<ISolidColorBrush>(window.TransparencyBackgroundFallback).Color);
            Assert.Equal(Color.Parse("#2B2B2B"), Assert.IsAssignableFrom<ILinearGradientBrush>(frame.Background).GradientStops[0].Color);

            window.RequestedThemeVariant = ThemeVariant.Light;

            Assert.Equal(Colors.Transparent, Assert.IsAssignableFrom<ISolidColorBrush>(title.Background).Color);
            Assert.Equal(Color.Parse("#F3F3F2"), Assert.IsAssignableFrom<ISolidColorBrush>(window.TransparencyBackgroundFallback).Color);
            Assert.Equal(Color.Parse("#FAFAF9"), Assert.IsAssignableFrom<ILinearGradientBrush>(frame.Background).GradientStops[0].Color);
        }
        finally
        {
            window.Close();
        }
    }


    private static readonly AudioDeviceSnapshot Desk = new(
        [new("mic", "USB Headset", AudioDeviceDirection.Capture)],
        [new("out", "USB Headset", AudioDeviceDirection.Render, CaptureSourceId: "monitor")], "mic", "out");

    [Fact]
    public void RefreshDoesNotSaveOrReplaceMissingSelection()
    {
        List<DevicePreferences> saved = [];
        var model = new MainPanelModel(new("usb-missing", null), saved.Add);
        model.Apply(Desk);
        Assert.Equal("usb-missing", model.Microphone!.Id);
        Assert.Contains("недоступно", model.Microphone.Title);
        Assert.Empty(saved);
        model.Microphone = model.Microphones.Single(d => d.Id == "mic");
        Assert.Equal(new("mic", null), Assert.Single(saved));
    }

    [Fact]
    public void MissingDeviceSwitchesToSystem()
    {
        List<DevicePreferences> saved = [];
        var model = new MainPanelModel(new("nui_mic_remap", "out"), saved.Add);
        model.Apply(Desk);
        Assert.True(model.ForgetMissingDevices());
        Assert.Null(model.Microphone!.Id); // пропал — «Системный»
        Assert.Equal("out", model.Output!.Id); // есть — выбор не трогаем
        Assert.Equal(new(null, "out"), Assert.Single(saved));
        Assert.False(model.ForgetMissingDevices());
    }

    [Fact]
    public void NothingIsForgottenWithoutServer()
    {
        var model = new MainPanelModel(new("nui_mic_remap", null), _ => throw new InvalidOperationException("must not save"));
        model.Apply(AudioDeviceSnapshot.Unavailable("нет сервера"));
        Assert.False(model.ForgetMissingDevices());
        Assert.Equal("nui_mic_remap", model.Microphone!.Id);
    }

    [Fact]
    public void DefaultDeviceCanChangeWithoutLosingSystemSelection()
    {
        var model = new MainPanelModel(new(), _ => throw new InvalidOperationException("Refresh must not save"));
        model.Apply(Desk);
        Assert.Null(model.Output!.Id);
        Assert.Contains("USB Headset", model.Output.Title);
        model.Apply(Desk with { DefaultOutputId = null });
        Assert.Null(model.Output!.Id);
        Assert.Contains("недоступен", model.Output.Title);
    }

    [Fact]
    public void SettingsWriteFailureIsVisible()
    {
        var model = new MainPanelModel(new(), _ => throw new IOException("disk full"));
        model.Apply(Desk);
        model.Microphone = model.Microphones.Single(d => d.Id == "mic");
        Assert.NotNull(model.SettingsError);
        Assert.Equal("mic", model.Microphone!.Id);
    }

    [Fact]
    public void SuccessfulSaveClearsTransientError()
    {
        bool fail = true;
        var model = new MainPanelModel(new(), _ => { if (fail) throw new IOException("disk full"); });
        model.Apply(Desk);
        model.Microphone = model.Microphones.Single(d => d.Id == "mic");
        Assert.NotNull(model.SettingsError);
        fail = false;
        model.Microphone = model.Microphones.Single(d => d.Id is null);
        Assert.Null(model.SettingsError);
    }

    [AvaloniaFact]
    public void ShellRendersRealLayoutAndCannotPretendToRecord()
    {
        var model = new MainPanelModel(new(), _ => { });
        model.Apply(Desk);
        var window = new MainWindow(model);
        try
        {
            window.Show();
            Assert.Equal(2, window.GetVisualDescendants().OfType<ComboBox>().Count()); // микрофон, вывод; формат — в настройках
            Assert.False(window.FindControl<Button>("StartRecordingButton")!.IsEnabled); // звука ещё нет
            Conversation(model, RecordingState.Preview);
            using var frame = window.CaptureRenderedFrame();
            Assert.NotNull(frame);
            string folder = Path.Combine(AppContext.BaseDirectory, "snapshots");
            Directory.CreateDirectory(folder);
            frame.Save(Path.Combine(folder, "r1-panel.png"), PngBitmapEncoderOptions.Default);
        }
        finally { window.Close(); }
    }

    [Fact]
    public void RecordingControlsFollowBackendAndLockDeviceSelection()
    {
        var model = new MainPanelModel(new(), _ => { });
        model.Apply(Desk);
        var snapshot = new RecordingSnapshot(RecordingState.Preview, 0, .25f, .5f, new(0, 0, 0, 0, 0, 0));
        model.UpdateRecording(snapshot);
        Assert.True(model.CanStartRecording);
        model.UpdateRecording(snapshot with { State = RecordingState.Recording, RecordedFrames = 480000 });
        Assert.Equal("00:00:10", model.TimerLabel);
        Assert.False(model.CanChooseDevices);
        model.Microphone = model.Microphones.Single(d => d.Id == "mic");
        Assert.Null(model.Preferences.MicrophoneId);
        model.UpdateRecording(snapshot with { State = RecordingState.Paused, RecordedFrames = 480000 });
        Assert.Equal("00:00:10", model.TimerLabel);
        Assert.Equal("Продолжить", model.PauseLabel);
        Assert.True(model.CanStopRecording);
    }

    [Fact]
    public void FormatIsSavedAndLockedWhileRecording()
    {
        List<DevicePreferences> saved = [];
        var model = new MainPanelModel(new(Format: "unknown"), saved.Add);
        Assert.Equal(RecordingFormat.Mp3, model.Format);
        model.Format = RecordingFormat.Flac;
        Assert.Equal("flac", Assert.Single(saved).Format);
        model.UpdateRecording(new(RecordingState.Preview, 0, 0, 0, new(0, 0, 0, 0, 0, 0)));
        Assert.Equal("FLAC", model.FormatChoice.Title);
        model.UpdateRecording(new(RecordingState.Recording, 0, 0, 0, new(0, 0, 0, 0, 0, 0)));
        model.Format = RecordingFormat.Wav;
        Assert.Equal(RecordingFormat.Flac, model.Format);
        Assert.Single(saved);
    }

    [Fact]
    public void FallbackRouteRecordsSilentlyOtherProblemsWarn()
    {
        var model = new MainPanelModel(new(), _ => { });
        model.UpdateRecording(new(RecordingState.Recording, 0, 0, 0, new(0, 0, 0, 0, 0, 0)));
        model.SetRoute(new("builtin-mic", "speakers.monitor", MicrophoneFallback: true));
        Assert.Contains("предупредите клиента", model.RecordingHint); // пропавшее — молча «Системный»
        model.SetRoute(new("jabra-mic", "speakers.monitor"));
        Assert.Contains("предупредите клиента", model.RecordingHint);
        model.SetRoute(new("jabra-mic", null));
        Assert.Contains("«Система» пишется тишиной", model.RecordingHint);
        model.SetRoute(new("builtin-mic", "speakers.monitor", MicrophoneSilent: true), silentSource: "jabra-mic");
        Assert.Equal("Гарнитура молчит (выключена?), пишем с системного микрофона", model.RecordingHint);
        model.SetRoute(new("jabra-mic", "speakers.monitor", MicrophoneSilent: true), silentSource: "jabra-mic");
        Assert.Contains("включите её", model.RecordingHint);
    }

    [Fact]
    public void CommandErrorSurvivesMeterUpdates()
    {
        var model = new MainPanelModel(new(), _ => { });
        model.SetCommandError("Нет места на диске");
        model.UpdateRecording(new(RecordingState.Preview, 0, 0, 0, new(0, 0, 0, 0, 0, 0)));
        Assert.Equal("Нет места на диске", model.RecordingHint);
    }

    [AvaloniaFact]
    public void RecordingPanelRendersLevelsAndPauseState()
    {
        var model = new MainPanelModel(new(), _ => { });
        model.Apply(Desk);
        var window = new MainWindow(model);
        try
        {
            var snapshot = new RecordingSnapshot(RecordingState.Recording, 480000, .25f, .65f, new(0, 0, 0, 0, 0, 0));
            model.UpdateRecording(snapshot with { State = RecordingState.Preview });
            window.Show();
            using var preview = window.CaptureRenderedFrame();
            var startButton = window.FindControl<Button>("StartRecordingButton")!;
            var stopButton = window.FindControl<Button>("StopRecordingButton")!;
            Assert.True(startButton.IsVisible);
            Assert.True(startButton.IsEnabled);
            Assert.False(stopButton.IsVisible);
            AssertRecordButtonColor(startButton, "#F8EDD9");
            Point buttonCenter = startButton.TranslatePoint(new Point(startButton.Bounds.Width / 2, startButton.Bounds.Height / 2), window)!.Value;
            window.MouseMove(buttonCenter);
            AssertRecordButtonColor(startButton, "#FFF4E1");
            window.MouseDown(buttonCenter, MouseButton.Left);
            AssertRecordButtonColor(startButton, "#A42631");
            window.MouseMove(new Point(window.ClientSize.Width / 2, window.ClientSize.Height / 2));
            window.MouseUp(new Point(window.ClientSize.Width / 2, window.ClientSize.Height / 2), MouseButton.Left);
            AssertRecordButtonColor(startButton, "#F8EDD9");

            Conversation(model, RecordingState.Recording);
            Assert.False(startButton.IsVisible);
            Assert.True(stopButton.IsVisible);
            Assert.All(window.GetVisualDescendants().OfType<ComboBox>(), box => Assert.False(box.IsEnabled));
            using var frame = window.CaptureRenderedFrame();
            Assert.NotNull(frame);
            AssertRecordButtonColor(stopButton, "#C43D47");
            string folder = Path.Combine(AppContext.BaseDirectory, "snapshots");
            Directory.CreateDirectory(folder);
            frame.Save(Path.Combine(folder, "r2-recording.png"), PngBitmapEncoderOptions.Default);
            model.UpdateRecording(snapshot with { State = RecordingState.Paused });
            Assert.Contains("не пишется", model.RecordingHint);
            Assert.True(model.IsWarning);
            using var paused = window.CaptureRenderedFrame();
            paused!.Save(Path.Combine(folder, "r5-paused.png"), PngBitmapEncoderOptions.Default);
        }
        finally { window.Close(); }
    }

    private static void AssertRecordButtonColor(Button button, string expected)
    {
        var surface = Assert.Single(button.GetVisualDescendants().OfType<Border>(), b => b.Name == "Surface");
        var fill = Assert.IsAssignableFrom<ILinearGradientBrush>(surface.Background);
        Assert.Equal(Color.Parse(expected), fill.GradientStops[0].Color);
    }

    [AvaloniaFact]
    public void DeviceChoiceSurvivesNewDeviceList()
    {
        // Живое окно: список устройств приходит уже после показа, ComboBox сбрасывает выбор.
        var model = new MainPanelModel(new(), _ => { });
        var window = new MainWindow(model);
        window.Show();
        model.Apply(Desk);
        var combo = window.GetVisualDescendants().OfType<ComboBox>().First();
        Assert.Equal(model.Microphone, combo.SelectedItem);
        combo.SelectedItem = model.Microphones[1];
        Assert.Equal("mic", model.Microphone!.Id);
        model.Apply(new AudioDeviceSnapshot([], [], null, null));
        Assert.Equal(model.Microphone, combo.SelectedItem);
        Assert.Contains("недоступно", ((DeviceOption)combo.SelectedItem!).Title);
    }

    [Fact]
    public void WaveUsesDbScaleStubAndGlowAndSettlesOnPause()
    {
        Assert.Equal(1, LevelWave.Level(1)); // 0 дБ
        Assert.InRange(LevelWave.Level(.01f), .39, .40); // −40 дБ на шкале от −66 дБ
        var wave = new LevelWave();
        for (int i = 0; i < 40; i++) wave.Add(i * .05, .5f, 0, false);
        Assert.True(wave.LeftGlow.Opacity > .8); // говорит менеджер — фон слева подсвечен
        Assert.Equal(LevelWave.GlowFloor, wave.RightGlow.Opacity, 2);
        Assert.True(wave.LeftBars[0].Opacity > wave.LeftBars[^1].Opacity); // к краям прозрачнее
        for (int i = 0; i < 100; i++) wave.Add(2 + i * .05, .9f, .9f, true); // пауза: звук есть, волна оседает
        Assert.All(wave.LeftBars.Concat(wave.RightBars), bar => Assert.Equal(LevelWave.Stub * LevelWave.BarHeight, bar.Height, 1));
    }

    [Fact]
    public void WaveIgnoresSteadyBackgroundAndShowsSpeechAboveIt()
    {
        // Как в записи 2026-10-28_10-31: фон гарнитуры около −30 дБ, речь — пики около −6 дБ.
        var wave = new LevelWave();
        float noise = .03f, speech = .5f;
        double t = 0;
        for (int i = 0; i < 200; i++, t += .05) wave.Add(t, noise * (1 + .2f * (i % 3)), 0, false); // 10 с молчания
        Assert.All(wave.LeftBars, bar => Assert.True(bar.Height < LevelWave.BarHeight * .1, $"молчание рисуется на {bar.Height}"));
        for (int i = 0; i < 10; i++, t += .05) wave.Add(t, speech, 0, false);
        Assert.True(wave.LeftBars[0].Height > LevelWave.BarHeight * .6, $"речь рисуется лишь на {wave.LeftBars[0].Height}");

        var floor = new LevelWave.NoiseFloor();
        for (int i = 0; i < 400; i++) floor.Level(speech, .05); // 20 с сплошной громкой речи
        Assert.Equal(LevelWave.NoiseFloor.MaxDb, floor.Db); // фон не поднимается до речи
        Assert.True(floor.Level(speech, .05) > .5);
    }

    [Fact]
    public void WaveRisesAtAxisFirstAndSpreadsOutward()
    {
        var wave = new LevelWave();
        var bars = wave.LeftBars;
        wave.Add(0, .5f, 0, false);
        Assert.True(bars[0].Height > 60); // у оси — сразу, быстрая атака
        Assert.Equal(LevelWave.Stub * LevelWave.BarHeight, bars[5].Height, 1); // дальше — ещё тишина
        for (int i = 1; i < 10; i++) wave.Add(i * .05, .5f, 0, false);
        Assert.True(bars[5].Height > 60); // волна дошла
        Assert.All(wave.RightBars, bar => Assert.True(bar.Height < 10)); // система молчит — своя половина не дёргается
        double loud = bars[0].Height;
        wave.Add(.6, 0, 0, false);
        Assert.InRange(bars[0].Height, loud * .5, loud * .95); // спад медленнее подъёма
    }

    [Fact]
    public void ChipShowsDeviceNotItsRole()
    {
        Assert.Equal("JBL Quantum 350", new DeviceOption("a", "t", "Микрофон (JBL Quantum 350)").Chip);
        Assert.Equal("USB Headset", new DeviceOption("a", "t", "USB Headset").Chip);
        Assert.Equal("Системный (недоступен)", new DeviceOption(null, "Системный (недоступен)").Chip);
    }

    [AvaloniaFact]
    public void LongDeviceNamesStayClearOfTimer()
    {
        var model = new MainPanelModel(new("mic", null), _ => { });
        model.Apply(new AudioDeviceSnapshot(
            [new("mic", "Микрофон (JBL Quantum 350 Wireless Моно)", AudioDeviceDirection.Capture)],
            [new("out", "Динамики (Встроенное аудио Аналоговый стерео)", AudioDeviceDirection.Render, CaptureSourceId: "monitor")], "mic", "out"));
        var window = new MainWindow(model) { Width = 320 };
        try
        {
            window.Show();
            window.UpdateLayout();
            var timer = window.GetVisualDescendants().OfType<Border>().Single(b => b.Height == 32);
            double timerLeft = timer.TranslatePoint(new(0, 0), window)!.Value.X, timerRight = timerLeft + timer.Bounds.Width;
            foreach (var name in window.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Text?.StartsWith("JBL") == true || t.Text?.StartsWith("Встроенное") == true))
            {
                double left = name.TranslatePoint(new(0, 0), window)!.Value.X;
                Assert.True(left + name.Bounds.Width <= timerLeft || left >= timerRight, $"{name.Text}: {left}..{left + name.Bounds.Width}, таймер {timerLeft}..{timerRight}");
            }
            // Шеврон теперь в шаблоне ComboBox (EliteSIP, Popups.axaml) — считаем кнопки-шевроны
            var toggles = window.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>().Where(t => t.Name == "toggle").ToArray();
            Assert.Equal(2, toggles.Length);
            double chevronRight = toggles.Select(c => c.TranslatePoint(new(c.Bounds.Width, 0), window)!.Value.X).Min();
            Assert.True(chevronRight <= timerLeft - 4, $"шеврон {chevronRight}, таймер {timerLeft}");
            using var frame = window.CaptureRenderedFrame();
            string folder = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "snapshots")).FullName; // порядок тестов не задан
            frame!.Save(Path.Combine(folder, "r5-narrow.png"), PngBitmapEncoderOptions.Default);
        }
        finally { window.Close(); }
    }

    [Fact]
    public void SelfTestJudgesEachSideAndOffersPlayback()
    {
        var settings = new SettingsModel(RecordingFormat.Flac, testAvailable: true);
        Assert.Equal(RecordingFormat.Flac, settings.SelectedFormat.Value);
        Assert.True(settings.CanTest);
        settings.Begin();
        Assert.False(settings.CanTest);
        Assert.False(settings.IsIdle); // «Сохранить» и формат заблокированы, пока идёт проба
        settings.Report(.3f, 0, TimeSpan.FromSeconds(2.4));
        Assert.Contains("3", settings.TestStatus);
        settings.Finish(.05f, .0004f, "/tmp/check_стерео.wav"); // речь −26 дБ; система −68 дБ — тишина
        Assert.True(settings.MicHeard);
        Assert.False(settings.SystemHeard);
        Assert.Contains("не слышно", settings.SystemResult);
        Assert.True(settings.CanListen);
        Assert.False(SettingsModel.Heard(.002f)); // шум выключенного микрофона, −54 дБ
    }

    [Fact]
    public void SelfTestUnavailableWithoutAudioExplainsWhy()
    {
        var settings = new SettingsModel(RecordingFormat.Mp3, testAvailable: false);
        Assert.False(settings.CanTest);
        Assert.Contains("доступна", settings.TestStatus);
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void SettingsWindowRenders(bool light)
    {
        var settings = new SettingsModel(RecordingFormat.Mp3, testAvailable: true, null, "/home/manager/Рабочий стол/Записи EliteRec");
        var window = new SettingsWindow(settings, null)
        {
            RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark,
        };
        try
        {
            window.Show();
            settings.Finish(.05f, .0004f, "/tmp/check.wav");
            using var frame = window.CaptureRenderedFrame();
            string folder = Path.Combine(AppContext.BaseDirectory, "snapshots");
            Directory.CreateDirectory(folder);
            frame!.Save(Path.Combine(folder, light ? "r5-settings-light.png" : "r5-settings.png"), PngBitmapEncoderOptions.Default);
        }
        finally { window.Close(); }
    }

    [Fact]
    public void TrayIsGrayIdleRedWhileRecordingYellowOnPauseOrWarning()
    {
        var model = new MainPanelModel(new(), _ => { });
        model.Apply(Desk);
        var stats = new SynchronizerStatistics(0, 0, 0, 0, 0, 0);
        model.UpdateRecording(new(RecordingState.Preview, 0, 0, 0, stats));
        Assert.Equal(Tray.Look.Idle, Tray.LookFor(model));
        model.UpdateRecording(new(RecordingState.Recording, 48000, 0, 0, stats));
        Assert.Equal(Tray.Look.Recording, Tray.LookFor(model));
        model.UpdateRecording(new(RecordingState.Paused, 48000, 0, 0, stats));
        Assert.Equal(Tray.Look.Attention, Tray.LookFor(model));
        model.UpdateRecording(new(RecordingState.Recording, 48000, 0, 0, stats));
        model.SetRoute(new RecordingRoute("builtin", "monitor", MicrophoneFallback: true));
        Assert.Equal(Tray.Look.Recording, Tray.LookFor(model)); // гарнитура пропала — пишем с системного без предупреждения
    }

    [Fact]
    public void SettingsSaveFolderAndMixVolumesInOneWrite()
    {
        var settings = new SettingsModel(RecordingFormat.Mp3, false, null, "/home/u/Рабочий стол/Записи EliteRec", 1, 1);
        Assert.Equal("/home/u/Рабочий стол/Записи EliteRec", settings.FolderLabel);
        Assert.False(settings.IsCustomFolder);
        settings.Folder = "/data/calls";
        settings.MicrophoneVolume = 5; // вне диапазона — до +6 дБ
        settings.SystemVolume = .5;
        Assert.Equal(SettingsModel.MaxVolume, settings.MicrophoneVolume);
        Assert.Equal("50 %", settings.SystemVolumeLabel);

        List<DevicePreferences> saved = [];
        var model = new MainPanelModel(new(), saved.Add);
        model.ApplySettings(RecordingFormat.Opus, settings.Folder, saveMono: true, settings.MicrophoneVolume, settings.SystemVolume,
            openFolderOnFinish: false);
        var written = Assert.Single(saved);
        Assert.Equal(("opus", "/data/calls", true, 2.0, .5, false), (written.Format, written.Folder, written.SaveMono, written.MicrophoneVolume, written.SystemVolume, written.OpenFolderOnFinish));
    }

    [Fact]
    public void SavedNoticeShowsRenamedFileForTenSeconds()
    {
        var model = new MainPanelModel(new(), _ => { });
        model.Apply(Desk);
        var stats = new SynchronizerStatistics(0, 0, 0, 0, 0, 0);
        model.UpdateRecording(new(RecordingState.Preview, 0, 0, 0, stats, Files: new("/r/2026-10-26_14-30.mp3")));
        model.SetSaved(new("/r/2026-10-26_14-30_Иванов.mp3"));
        Assert.Contains("2026-10-26_14-30_Иванов.mp3", model.Notice);
        model.ExpireSaved(DateTime.UtcNow.AddSeconds(9));
        Assert.Contains("Иванов", model.Notice);
        model.ExpireSaved(DateTime.UtcNow.AddSeconds(11));
        Assert.Null(model.Notice); // 10 с — и хватит
        model.UpdateRecording(new(RecordingState.Recording, 0, 0, 0, stats));
        model.UpdateRecording(new(RecordingState.Preview, 0, 0, 0, stats, Files: new("/r/2026-10-26_15-00.mp3")));
        Assert.Contains("15-00", model.Notice); // следующая запись — снова видно
        model.UpdateRecording(new(RecordingState.Recording, 0, 0, 0, stats));
        model.UpdateRecording(new(RecordingState.Preview, 0, 0, 0, stats));
        Assert.Null(model.Notice);
    }

    [AvaloniaFact]
    public void TitleDialogRenders()
    {
        var window = new TitleWindow("2026-10-28_10-32.mp3");
        try
        {
            window.Show();
            Assert.Equal("2026-10-28_10-32_", window.FindControl<TextBlock>("StampText")!.Text);
            using var frame = window.CaptureRenderedFrame();
            frame!.Save(Path.Combine(Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "snapshots")).FullName, "r5-title.png"), PngBitmapEncoderOptions.Default);
        }
        finally { window.Close(); }
    }

    // Разговор по очереди: сначала говорит клиент, потом менеджер — у оси слева речь, справа затихающий хвост.
    private static void Conversation(MainPanelModel model, RecordingState state)
    {
        for (int i = 0; i < 26; i++)
        {
            bool client = i < 16;
            float speech(double k) => (float)(.08 + .6 * Math.Abs(Math.Sin(i * k)));
            model.UpdateRecording(new(state, 480000, client ? .003f : speech(1.1), client ? speech(.7) : .004f, new(0, 0, 0, 0, 0, 0)));
        }
    }

    [AvaloniaFact]
    public void TrayMenuFollowsRecordingState()
    {
        var model = new MainPanelModel(new(), _ => { });
        List<string> calls = [];
        var menu = new TrayMenuWindow(model, () => calls.Add("start"), () => calls.Add("pause"), () => calls.Add("stop"),
            () => calls.Add("show"), () => calls.Add("folder"), () => calls.Add("quit"));
        string[] Visible() { menu.UpdateLayout(); return [.. menu.GetVisualDescendants().OfType<Button>().Where(b => b.IsVisible)
            .Select(b => string.Join(" ", b.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text)))]; }
        menu.Show();
        Assert.Equal(["Начать запись", "Открыть окно", "Открыть папку записей", "Выход"], Visible());
        var stats = new SynchronizerStatistics(0, 0, 0, 0, 0, 0);
        model.UpdateRecording(new(RecordingState.Recording, 48000, 0, 0, stats));
        menu.Refresh();
        Assert.Equal(["Пауза", "Остановить и сохранить", "Открыть окно", "Открыть папку записей", "Выход"], Visible());
        model.UpdateRecording(new(RecordingState.Paused, 48000, 0, 0, stats));
        menu.Refresh();
        Assert.Equal("Продолжить", Visible()[0]);
        menu.GetVisualDescendants().OfType<Button>().First(b => b.IsVisible).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(["pause"], calls);
        Assert.False(menu.IsVisible); // пункт закрывает меню
        menu.ClosePermanently();
    }
}
