using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.Styling;
using EliteRec.App.Resources;
using EliteRec.Core.Audio;
using EliteRec.Core.Recording;
using EliteRec.Core.Settings;
using EliteRec.Encoding;
using EliteRec.Updates;

namespace EliteRec.App;

public partial class MainWindow : Window
{
    private IAsyncDisposable? _watch;
    private IRecordingSession? _session;
    private CancellationTokenSource? _previewCancellation;
    private readonly SemaphoreSlim _previewGate = new(1, 1);
    private readonly DispatcherTimer _meterTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private AudioDeviceSnapshot _devices = AudioDeviceSnapshot.Unavailable("");
    private (string? Mic, string? System) _route;
    private int _generation;
    private bool _closing, _allowClose, _busy, _followingDevices;
    private TitleWindow? _titleDialog; // окно названия записи: создаётся один раз, живёт до выхода
    private DateTime _followRetry, _silentProbe;
    // Пробы вернуться на молчащий микрофон: удавшаяся — снова через 2 с; неудачные — всё реже
    // (2 → 10 → 30 с): гарнитура с приёмником в USB может молчать часами, каждая проба —
    // открытие Pulse-стрима с ожиданием 1,5 с, на слабом ПК это лишний пробег несколько раз в минуту.
    private static readonly TimeSpan ProbeStart = TimeSpan.FromSeconds(2), ProbeMax = TimeSpan.FromSeconds(30);
    private TimeSpan _silentProbeDelay = ProbeStart;
    private string? _silentMicrophone;
    private Tray? _tray;
    private bool _quitting, _toldAboutTray;
    private int _blink;
    private readonly EliteRec.Updates.UpdateCoordination _updates = Platform.Current.Updates.Coordination;
    private PosixSignalRegistration[] _terminate = [];
    private readonly System.Diagnostics.Stopwatch _started = System.Diagnostics.Stopwatch.StartNew();

    private void OnTerminate(PosixSignalContext context)
    {
        context.Cancel = true;
        _ = Task.Run(async () =>
        {
            try { if (_session is { } session) await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (Exception ex) { Console.Error.WriteLine(ex.Message); }
            finally { _updates.EndRecording(); Environment.Exit(0); }
        });
    }
    /// <summary>
    /// Windows завершает сеанс (или установщик закрывает программу для обновления): идущая запись дописывается
    /// штатно прямо здесь — после ответа на запрос система процесс уже не ждёт.
    /// </summary>
    private void OnShutdownRequested(object? sender, Avalonia.Controls.ApplicationLifetimes.ShutdownRequestedEventArgs e)
    {
        if (_allowClose) return;
        _closing = true; _meterTimer.Stop(); _previewCancellation?.Cancel();
        try { if (_session is { } session) Task.Run(() => session.DisposeAsync().AsTask()).Wait(TimeSpan.FromSeconds(10)); }
        catch (Exception ex) { Console.Error.WriteLine("Завершение записи при выходе: " + ex.Message); }
        _updates.EndRecording();
        Platform.Current.KeepAwake(false);
        _tray?.Dispose(); _tray = null;
        _allowClose = true; // окно больше не прячется в трей — закрывается вместе с приложением
    }

    private DateTime _reviveRetry;

    /// <summary>
    /// Предпрослушивание потеряло источник без события об устройствах (компьютер спал, служба звука
    /// перезапустилась): сессия открывается заново, иначе индикатор молчал бы до перезапуска программы.
    /// </summary>
    private void ReviveLostPreview()
    {
        if (_busy || Model.IsRecording || !Model.Animate || _session?.Snapshot is not { } snapshot || DateTime.UtcNow < _reviveRetry) return;
        bool lost = snapshot.State == RecordingState.Faulted
            || (snapshot.State == RecordingState.Preview && (snapshot.MicrophoneSource is null || snapshot.SystemSource is null));
        if (!lost) return;
        _reviveRetry = DateTime.UtcNow.AddSeconds(3);
        _route = default;
        _ = UnobservedAsync(RefreshPreviewAsync());
    }

    private const double SilenceLimit = 3;
    private MainPanelModel Model => (MainPanelModel)DataContext!;

    public MainWindow() : this(CreateModel())
    {
        ApplyTheme();
        Model.SelectionChanged += () => _ = UnobservedAsync(RefreshPreviewAsync());
        _watch = Platform.Current.WatchDevices((snapshot, changes) => Dispatcher.UIThread.Post(() =>
        {
            if (_closing) return;
            _devices = snapshot;
            Model.Apply(snapshot);
            _ = UnobservedAsync(RefreshPreviewAsync());
            _ = UnobservedAsync(FollowDevicesAsync());
        }), ex => Console.Error.WriteLine(ex.Message));
        _meterTimer.Tick += (_, _) =>
        {


            if (_closing || _session is null) return;
            // Пока идёт команда («Записать»/«Стоп»), на экране её оптимистичный отклик —
            // не откатываем вид к ещё не подтверждённому такту воркера (иначе «Стоп» мигает в «Записать»).
            // Волна при этом живёт: обновляем только её, кнопки не трогаем.
            if (_busy) { Model.UpdateWave(_session.Snapshot); return; }
            Model.UpdateRecording(_session.Snapshot, _busy);
            // Точка «пишем» мигает раз в 0,8 с — два кадра вместо анимации с частотой экрана.
            TimerDot.Opacity = Model.IsLive && ++_blink / 16 % 2 == 1 ? .3 : 1;
            if (!Model.Animate && !Model.IsRecording) PaceTimer(); // запись кончилась, окно спрятано
            if (!Model.IsRecording && !_busy) _updates.EndRecording(); // «Стоп», сбой — обновлению больше не мешаем
            Platform.Current.KeepAwake(Model.IsRecording);
            ReviveLostPreview();
            Model.ExpireSaved(DateTime.UtcNow);
            // Пропало устройство — «Системный». Первые 15 с — нет: EliteMic создаёт свой микрофон после входа.
            if (_started.Elapsed > TimeSpan.FromSeconds(15)) Model.ForgetMissingDevices();
            _ = FollowDevicesAsync(); // поток мог умереть и без события об устройстве
        };
        _meterTimer.Start();
        Closing += OnClosing;
        // Главное окно закрыто — программа выходит. Сама она этого не сделает: окно названия записи
        // создано заранее и остаётся спрятанным, а приложение живёт до закрытия последнего окна.
        Closed += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            try { (Avalonia.Application.Current?.ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.Shutdown(); }
            catch (InvalidOperationException) { /* завершение уже идёт */ }
        });
        // Выход из сеанса или выключение: идущая запись дописывается штатно (как «Стоп», без названия),
        // а не остаётся частями для восстановления. Без окна — X-сервер к этому моменту может уже уйти.
        _terminate = [PosixSignalRegistration.Create(PosixSignal.SIGTERM, OnTerminate), PosixSignalRegistration.Create(PosixSignal.SIGHUP, OnTerminate)];
        // Windows сигналов не шлёт: выход из сеанса, выключение и закрытие установщиком приходят запросом завершения.
        if (OperatingSystem.IsWindows() && Avalonia.Application.Current?.ApplicationLifetime
                is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime lifetime)
            lifetime.ShutdownRequested += OnShutdownRequested;
        PropertyChanged += (_, e) =>
        {
            if (e.Property != IsVisibleProperty && e.Property != WindowStateProperty) return;
            Model.Animate = IsVisible && WindowState != WindowState.Minimized;
            // Окно не видно и запись не идёт — захват ни к чему: на слабом ПК это несколько процентов
            // ядра весь день. Вернётся окно — захват откроется снова.
            if (Model.Animate) _ = UnobservedAsync(RefreshPreviewAsync());
            else _ = UnobservedAsync(SuspendPreviewAsync());
            PaceTimer();
        };
        FindIncompleteRecordings();
        _ = StartTrayAsync();
        _ = CheckUpdatesOnStartAsync();
        // Прогрев окна названия: после «Стоп» первый показ тратил ~170 мс на разогрев UI-потока —
        // единичный провал кадра волны. Однократно создаём окно в фоне старта (не показывая):
        // разметка и стили компилируются заранее, последующий показ стоит миллисекунды.
        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                if (_titleDialog is not null) return;
                _titleDialog = new TitleWindow();
                // Прогрев полного показа: первое создание платформенного окна стоило ~170 мс
                // на UI-потоке. Показываем невидимо (вне экрана) и сразу прячем — дальше
                // каждое «Стоп» только карта/скрытие готового окна.
                _titleDialog.Prepare("warm");
                _titleDialog.Opacity = 0.01;
                _titleDialog.Position = new Avalonia.PixelPoint(-20000, -20000);
                _titleDialog.Show();
                _titleDialog.Hide();
                _titleDialog.Opacity = 1;
            }
            catch { /* прогрев не критичен */ }
        }, DispatcherPriority.Background);
    }

    /// <summary>Проверка обновлений при запуске, как у EliteSIP: не сразу — сначала окно и звук,
    /// через минуту отметка в общем каталоге; eliterec-updater.path будит службу сразу.</summary>
    private async Task CheckUpdatesOnStartAsync()
    {
        await Task.Delay(TimeSpan.FromMinutes(1));
        if (_closing || !Platform.Current.Updates.IsAvailable) return;
        Platform.Current.Updates.RequestCheck();
    }

    // Трей — только если панель его покажет (как в EliteSIP): иначе спрятанное окно не вернуть.
    private async Task StartTrayAsync()
    {
        // Не раньше, чем приложение покажет главное окно: Windows отвечает про трей сразу, и окно, спрятанное
        // ещё в конструкторе, показалось бы следом.
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        bool trayHost = await Platform.Current.TrayAvailableAsync();
        // Автозапуск: окно спрятано в трей; трея нет — окно свёрнуто в панель задач, а не закрыто.
        if (Program.StartInTray)
        {
            if (trayHost && !_closing) Hide();
            else WindowState = WindowState.Minimized;
            Opacity = 1;
        }
        if (!trayHost || _closing) return;
        _tray = new Tray(Model,
            start: StartFromTrayAsync,
            pause: () => OnPauseRecording(null, new RoutedEventArgs()),
            stop: () => OnStopRecording(null, new RoutedEventArgs()),
            show: ShowFromTray,
            folder: () => OnOpenFolder(null, new RoutedEventArgs()),
            quit: Quit);
    }

    /// <summary>Выход из программы (а не «спрятать в трей»): идущая запись дописывается в OnClosing.</summary>
    internal void Quit() { _quitting = true; Close(); }

    // В трее до записи захват закрыт (экономия на слабом ПК) — сначала открыть его, потом писать.
    private async void StartFromTrayAsync()
    {
        if (_session is null) await UnobservedAsync(RefreshPreviewAsync(true));
        OnStartRecording(null, new RoutedEventArgs());
    }

    internal void ShowFromTray()
    {
        if (_allowClose) return; // окно уже закрыто (выход идёт) — второй запуск опоздал
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    internal MainWindow(MainPanelModel model)
    {
        InitializeComponent();
        DataContext = model;
        if (Program.StartInTray) Opacity = 0; // не мелькнуть окном, пока выясняется, есть ли трей
        foreach (var grip in ResizeGrips.Children.OfType<Border>())
            grip.PointerPressed += (_, e) =>
            {
                if (e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed && Enum.TryParse(grip.Tag as string, out WindowEdge edge))
                    BeginResizeDrag(edge, e);
            };
        model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MainPanelModel.Microphone) or nameof(MainPanelModel.Microphones)
                or nameof(MainPanelModel.Output) or nameof(MainPanelModel.Outputs)) ShowChosenDevices();
        };
        ShowChosenDevices();
    }

    /// <summary>
    /// Задачи без ожидания (таймер, события устройств): сбой не должен остаться незамеченным и
    /// упасть в unobserved-исключение — журнал stderr и никакого падения интерфейса.
    /// </summary>
    private static async Task UnobservedAsync(Task task)
    {
        try { await task; }
        catch (Exception ex) { Console.Error.WriteLine(ex.Message); }
    }

    private bool _showingDevices;

    private void ShowChosenDevices()
    {
        _showingDevices = true;
        try { MicrophoneBox.SelectedItem = Model.Microphone; OutputBox.SelectedItem = Model.Output; }
        finally { _showingDevices = false; }
    }

    private void OnDeviceChosen(object? sender, SelectionChangedEventArgs e)
    {
        if (_showingDevices || sender is not ComboBox { SelectedItem: DeviceOption choice } box) return;
        if (box == MicrophoneBox) Model.Microphone = choice; else Model.Output = choice;
        ShowChosenDevices(); // выбор могли не принять (запись идёт) — вернуть показанный
    }

    private async Task RefreshPreviewAsync(bool force = false)
    {
        if (_closing || Model.IsRecording || _busy || (!Model.Animate && !force)) return;
        var desired = RecordingRoute.For(_devices, Model.Preferences.MicrophoneId, Model.Preferences.OutputId);
        var route = (desired.MicrophoneSource, desired.SystemSource);
        if (_session?.Snapshot.State == RecordingState.Preview && _route == route) return;
        int generation = ++_generation;
        _previewCancellation?.Cancel();
        var cancellation = new CancellationTokenSource();
        _previewCancellation = cancellation;
        await _previewGate.WaitAsync();
        try
        {
            if (_closing || generation != _generation) return;
            if (_session is not null) { await _session.DisposeAsync(); _session = null; }
            _route = default;
            Model.UpdateRecording(null, busy: true);
            Model.SetRoute(desired);
            if (desired.MicrophoneSource is not { } microphone || desired.SystemSource is not { } system) return;
            var session = await Platform.Current.OpenSessionAsync(microphone, system, cancellation.Token);
            if (_closing || generation != _generation) { await session.DisposeAsync(); return; }
            _session = session; _route = route;
            Model.SetCommandError(null);
            Model.UpdateRecording(session.Snapshot);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            // Полный список причин отказа libpulse не выразить фильтром (EntryPointNotFound,
            // сбои при перечислении устройств) — иначе сбой уйдёт в unobserved и станет тихим.
            Console.Error.WriteLine(ex.Message);
            if (!_closing && generation == _generation) ShowError(ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_previewCancellation, cancellation)) _previewCancellation = null;
            cancellation.Dispose(); _previewGate.Release();
            if (!_closing && generation == _generation && _session is null) Model.UpdateRecording(null);
        }
    }

    /// <summary>
    /// Таймер окна будит интерфейс: 20 раз в секунду — около 4 % ядра даже впустую (замер 28 октября).
    /// Окно видно — 50 мс ради плавной волны; спрятано и пишем — 0,5 с (переключение устройств,
    /// подсказка трея); спрятано и не пишем — стоит.
    /// </summary>
    private void PaceTimer()
    {
        if (_closing) return;
        if (Model.Animate) { _meterTimer.Interval = TimeSpan.FromMilliseconds(50); _meterTimer.Start(); }
        else if (Model.IsRecording) { _meterTimer.Interval = TimeSpan.FromMilliseconds(500); _meterTimer.Start(); }
        else _meterTimer.Stop();
    }

    private async Task SuspendPreviewAsync()
    {
        if (_closing || _busy || Model.IsRecording || _session is null) return;
        _previewCancellation?.Cancel();
        await _previewGate.WaitAsync();
        try
        {
            if (_closing || _busy || Model.Animate || _session is not { } session || session.Snapshot.State != RecordingState.Preview) return;
            _session = null; _route = default;
            await session.DisposeAsync();
            Model.UpdateRecording(null);
        }
        finally { _previewGate.Release(); }
    }

    /// <summary>
    /// Во время записи держит источники в согласии с правилами <see cref="RecordingRoute"/>:
    /// пропало выбранное — системное, вернулось — снова оно, «Системный» следует за умолчанием.
    /// Выбранный микрофон, присылающий ровно нули дольше <see cref="SilenceLimit"/> (гарнитура
    /// выключена, приёмник в USB), обходится так же; проба вернуться — если он зазвучал,
/// неудачные пробы — всё реже, от 2 с до 30 с.
    /// </summary>
    private async Task FollowDevicesAsync()
    {
        if (_closing || _followingDevices || !Model.IsRecording || _session is not { } session || DateTime.UtcNow < _followRetry) return;
        var current = session.Snapshot;
        var preferred = RecordingRoute.For(_devices, Model.Preferences.MicrophoneId, Model.Preferences.OutputId);
        if (_silentMicrophone is null && current.MicrophoneSource is { } source && source == preferred.MicrophoneSource
            && RecordingRoute.ZerosMeanSwitchedOff(source) && current.MicrophoneSilenceSeconds > SilenceLimit)
        {
            _silentMicrophone = source;
            _silentProbeDelay = ProbeStart;
        }
        else if (_silentMicrophone is { } silent && (preferred.MicrophoneSource != silent
            || (current.MicrophoneSource == silent && current.MicrophoneSilenceSeconds < 1)))
            _silentMicrophone = null; // выбор сменился, устройство пропало или снова звучит
        _followingDevices = true;
        try
        {
            if (_silentMicrophone is { } probe && current.MicrophoneSource != probe && DateTime.UtcNow >= _silentProbe)
            {
                if (await session.SwitchSourceAsync(AudioChannel.Microphone, probe,
                        Note("MicrophoneNote", DeviceName(_devices.Inputs.FirstOrDefault(d => d.Id == probe)), false), requireSound: true))
                { _silentMicrophone = null; _silentProbeDelay = ProbeStart; current = session.Snapshot; }
                else
                {
                    _silentProbeDelay = _silentProbeDelay * 5 < ProbeMax ? _silentProbeDelay * 5 : ProbeMax;
                    _silentProbe = DateTime.UtcNow.Add(_silentProbeDelay);
                }
            }
            var desired = RecordingRoute.For(_devices, Model.Preferences.MicrophoneId, Model.Preferences.OutputId, _silentMicrophone);
            if (current.MicrophoneSource != desired.MicrophoneSource)
                await session.SwitchSourceAsync(AudioChannel.Microphone, desired.MicrophoneSource,
                    Note("MicrophoneNote", DeviceName(_devices.Inputs.FirstOrDefault(d => d.Id == desired.MicrophoneSource)),
                        desired.MicrophoneFallback, desired.MicrophoneSilent));
            if (current.SystemSource != desired.SystemSource)
                await session.SwitchSourceAsync(AudioChannel.System, desired.SystemSource,
                    Note("SystemNote", DeviceName(_devices.Outputs.FirstOrDefault(d => d.CaptureSourceId == desired.SystemSource)), desired.SystemFallback));
            Model.SetRoute(desired, silentSource: _silentMicrophone);
        }
        catch (Exception ex)
        {
            _followRetry = DateTime.UtcNow.AddSeconds(2);
            // Сессия закрыта или умерла — переключение источников уже ни к чему; это шум, а не
            // ошибка маршрута, в интерфейсе её нет (состояние покажет таймер).
            if (session.Snapshot.State is RecordingState.Closed or RecordingState.Faulted)
                Console.Error.WriteLine("Следование устройствам: " + ex.Message);
            else
                Model.SetRoute(RecordingRoute.For(_devices, Model.Preferences.MicrophoneId, Model.Preferences.OutputId, _silentMicrophone), ex.Message, _silentMicrophone);
        }
        finally { _followingDevices = false; }
    }

    private static string? DeviceName(AudioDevice? device) => device?.DisplayName;

    private static string Note(string key, string? device, bool fallback, bool silent = false) =>
        string.Format(CultureInfo.CurrentCulture, Text.Get(key), device ?? Text.Get("NoSource"))
        + (fallback ? " " + Text.Get("FallbackNote") : silent ? " " + Text.Get("SilentNote") : "");

    private async void OnStartRecording(object? sender, RoutedEventArgs e)
    {
        // «Не обновлять во время записи»: сначала своя отметка «пишу», потом проверка установки (UpdateCoordination).
        if (!_updates.TryBeginRecording(Environment.ProcessId)) { ShowError(Text.Get("UpdateInstalling")); return; }
        bool started = false;
        await RunCommandAsync(async session =>
        {
            _silentMicrophone = null;
            var format = Model.Format;
            string folder = RecordingsFolder();
            Directory.CreateDirectory(folder);
            string basePath = RecordingNames.NewBase(folder, DateTime.Now, format);
            var preferences = Model.Preferences;
            session.SetMixLevels((float)preferences.MicrophoneVolume, (float)preferences.SystemVolume);
            // Оптимистичный отклик: яркая «Стоп» сразу, не дожидаясь такта аудиопотока
            Model.UpdateRecording(session.Snapshot with { State = RecordingState.Recording });
            await session.StartRecordingAsync(() => new RecordingSink(basePath, format, mono: preferences.SaveMono));
            started = true;
        });
        if (!started) _updates.EndRecording();
        PaceTimer();
        // План: «При старте записи — „Идёт запись — предупредите клиента“».
        if (started) await Platform.Current.NotifyAsync(Text.Get("RecordingStartedTitle"), Text.Get("RecordingStartedBody"));
    }

    private void ApplyTheme()
    {
        if (Avalonia.Application.Current is { } app)
            app.RequestedThemeVariant = Model.Preferences.LightTheme switch
            {
                true => ThemeVariant.Light,
                false => ThemeVariant.Dark,
                null => ThemeVariant.Default,
            };
    }

    private async void OnOpenSettings(object? sender, RoutedEventArgs e)
    {
        var preferences = Model.Preferences;
        var settings = new SettingsModel(Model.Format, Model.CanStartRecording, preferences.Folder, DefaultRecordingsFolder(),
            preferences.MicrophoneVolume, preferences.SystemVolume)
        {
            SaveMono = preferences.SaveMono,
            OpenFolderOnFinish = preferences.OpenFolderOnFinish,
            SelectedTheme = SettingsModel.Themes.Single(theme => theme.Light == preferences.LightTheme),
        };
        string folder = Path.Combine(Path.GetTempPath(), "EliteRec-check-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            if (await new SettingsWindow(settings, s => RunSelfTestAsync(s, folder)).ShowDialog<bool>(this))
            {
                Model.ApplySettings(settings.SelectedFormat.Value, settings.Folder, settings.SaveMono, settings.MicrophoneVolume, settings.SystemVolume,
                    settings.OpenFolderOnFinish, settings.SelectedTheme.Light);
                ApplyTheme();
                FindIncompleteRecordings(); // в новой папке могут быть свои незавершённые записи
            }
        }
        finally
        {
            try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Console.Error.WriteLine(ex.Message); }
        }
    }

    /// <summary>
    /// Самопроверка: короткая настоящая запись (WAV во временную папку) через ту же сессию, что и
    /// обычная запись, — проверяет весь путь звука, а не только индикатор. Потом сессия открывается заново,
    /// чтобы на главном экране не осталось «Сохранено …» от пробы.
    /// </summary>
    private async Task RunSelfTestAsync(SettingsModel settings, string folder)
    {
        if (_closing || _busy || _session is not { } session || Model.IsRecording) return;
        if (!_updates.TryBeginRecording(Environment.ProcessId)) { settings.Fail(Text.Get("UpdateInstalling")); return; }
        _busy = true;
        settings.Begin();
        float microphone = 0, system = 0;
        try
        {
            Directory.CreateDirectory(folder);
            await session.StartRecordingAsync(() => new RecordingSink(Path.Combine(folder, "check"), RecordingFormat.Wav));
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (clock.Elapsed < SettingsModel.TestLength && !_closing)
            {
                await Task.Delay(50);
                var snapshot = session.Snapshot;
                microphone = Math.Max(microphone, snapshot.MicrophonePeak); system = Math.Max(system, snapshot.SystemPeak);
                settings.Report(snapshot.MicrophonePeak, snapshot.SystemPeak, SettingsModel.TestLength - clock.Elapsed);
            }
            await session.StopRecordingAsync();
            settings.Finish(microphone, system, session.Snapshot.Files?.StereoPath);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            settings.Fail(ex.Message);
        }
        finally
        {
            _updates.EndRecording();
            _busy = false;
            _route = default; // пересоздать сессию предпрослушивания
            if (!_closing) await RefreshPreviewAsync();
        }
    }

    private void OnOpenFolder(object? sender, RoutedEventArgs e) => OpenFolder(RecordingsFolder());

    private void OpenFolder(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            Platform.Current.OpenFolder(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        { ShowError(ex.Message); }
    }

    private string RecordingsFolder() => Model.Preferences.Folder ?? DefaultRecordingsFolder();

    private static string DefaultRecordingsFolder()
    {
        string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (string.IsNullOrEmpty(desktop)) desktop = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Desktop");
        return Path.Combine(desktop, Text.Get("RecordingsFolder"));
    }

    private void FindIncompleteRecordings()
    {
        try { Model.SetRecovery(RecordingRecovery.Find(RecordingsFolder()).FirstOrDefault()); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { ShowError(ex.Message); }
    }

    private void OnRecoverRecording(object? sender, RoutedEventArgs e) => ResolveRecovery(recording =>
    {
        var saved = RecordingRecovery.Recover(recording);
        Model.SetCommandError(Text.Get("Recovered") + " " + string.Join(", ", saved.Select(Path.GetFileName)));
    });

    private void OnDiscardRecording(object? sender, RoutedEventArgs e) => ResolveRecovery(RecordingRecovery.Discard);

    private void ResolveRecovery(Action<IncompleteRecording> action)
    {
        if (Model.PendingRecovery is not { } recording) return;
        try { action(recording); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { ShowError(ex.Message); }
        FindIncompleteRecordings();
    }

    private async void OnPauseRecording(object? sender, RoutedEventArgs e) => await RunCommandAsync(session =>
        session.Snapshot.State == RecordingState.Paused ? session.ResumeAsync() : session.PauseAsync());

    private async void OnStopRecording(object? sender, RoutedEventArgs e)
    {
        await RunCommandAsync(session =>
        {
            // Оптимистичный отклик: таблетка снова «Записать» сразу, пока файл дописывается
            Model.UpdateRecording(session.Snapshot with { State = RecordingState.Preview }, busy: true);
            return session.StopRecordingAsync();
        });
        _updates.EndRecording();
        var files = _session?.Snapshot.Files;
        if (files is null || _closing || !File.Exists(files.StereoPath))
        {
            if (!_closing) { Model.Apply(_devices); await RefreshPreviewAsync(); }
            return;
        }
        // Сначала окно названия (запись уже на диске), устройства обновляем после — без задержки перед окном
        await SaveAsync(files);
        if (!_closing) { Model.Apply(_devices); await RefreshPreviewAsync(); }
    }

    /// <summary>
    /// План: после «Стоп» — «Название записи (необязательно)» → сохранение → папка с выделенными
    /// файлами, чтобы перетащить их в Битрикс. Запись уже на диске; название только дописывается в имя.
    /// </summary>
    private async Task SaveAsync(RecordingFiles files)
    {
        if (!IsVisible) ShowFromTray();
        string? title = null;
        _titleDialog ??= new TitleWindow();
        _titleDialog.Prepare(Path.GetFileName(files.StereoPath));
        IsHitTestVisible = false; // модальность без ShowDialog: платформенное окно живёт между записями
        try { title = await _titleDialog.ShowFor(this); }
        // Запись уже на диске: сбой окна названия сохраняем файл без названия, не роняя процесс.
        catch (Exception ex) { Console.Error.WriteLine("Окно названия: " + ex.Message); }
        finally { IsHitTestVisible = true; }
        try { files = RecordingNames.AddTitle(files, title); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { ShowError(ex.Message); }
        Model.SetSaved(files);
        if (Model.Preferences.OpenFolderOnFinish && !await Platform.Current.ShowFilesAsync(files.All))
            OpenFolder(Path.GetDirectoryName(files.StereoPath)!);
    }

    private async Task RunCommandAsync(Func<IRecordingSession, Task> command)
    {
        if (_closing || _busy || _session is null) return;
        _busy = true;
        Model.SetCommandError(null);
        try { await command(_session); }
        catch (Exception ex)
        {
            // Обработчики кнопок — async void: непойманное исключение здесь роняет процесс.
            Console.Error.WriteLine(ex.Message);
            ShowError(ex.Message);
        }
        finally
        {
            _busy = false;
            if (!_closing && _session is not null) Model.UpdateRecording(_session.Snapshot);
        }
    }

    private void ShowError(string message) => Model.SetCommandError(message);

    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_allowClose) return;
        e.Cancel = true;
        // С треем крестик прячет окно (запись продолжается); выходят через «Выход» в меню значка.
        if (_tray is not null && !_quitting)
        {
            Hide();
            if (!_toldAboutTray)
            {
                _toldAboutTray = true;
                await Platform.Current.NotifyAsync(Text.Get("HiddenToTrayTitle"), Text.Get("HiddenToTrayBody"));
            }
            return;
        }
        if (_closing) return;
        _closing = true; _meterTimer.Stop(); _previewCancellation?.Cancel();
        await _previewGate.WaitAsync();
        try
        {
            try { if (_session is not null) await _session.DisposeAsync(); }
            finally { if (_watch is not null) await _watch.DisposeAsync(); }
        }
        catch (Exception ex) { Console.Error.WriteLine(ex.Message); }
        finally { _previewGate.Release(); _tray?.Dispose(); _tray = null; _updates.EndRecording(); Platform.Current.KeepAwake(false); _allowClose = true; Close(); }
    }

    private static MainPanelModel CreateModel()
    {
        var store = new DevicePreferencesStore(Path.Combine(Platform.Current.SettingsDirectory, "devices.json"));
        DevicePreferences preferences = new();
        string? error = null;
        bool canSave = true;
        try { preferences = store.Load(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { error = Text.Get("SettingsReadFailed"); canSave = false; }
        return new MainPanelModel(preferences, value => { if (canSave) store.Save(value); }, error);
    }
}
