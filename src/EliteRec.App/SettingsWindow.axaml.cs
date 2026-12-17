using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using EliteRec.App.Resources;
using EliteRec.Updates;

namespace EliteRec.App;

public partial class SettingsWindow : Window
{
    private readonly Func<SettingsModel, Task>? _runTest;
    private Process? _player;
    private SettingsModel Model => (SettingsModel)DataContext!;

    public SettingsWindow() : this(new SettingsModel(default, false), null) { }

    /// <param name="runTest">Пробная запись через сессию главного окна; результат — в модель.</param>
    public SettingsWindow(SettingsModel model, Func<SettingsModel, Task>? runTest)
    {
        InitializeComponent();
        DataContext = model;
        _runTest = runTest;
        Closing += (_, e) => { if (Model.IsTesting) e.Cancel = true; else StopPlayer(); };
    }

    private async void OnRunTest(object? sender, RoutedEventArgs e)
    {
        StopPlayer();
        if (_runTest is not null) await _runTest(Model);
    }

    /// <summary>
    /// «Проверить обновления»: отметка будит обновляльщика (eliterec-updater.path), дальше ждём его
    /// ответ в файле статуса — скачивание пакета может занять минуты. Пока ждём, кнопка закрыта.
    /// </summary>
    private async void OnCheckUpdates(object? sender, RoutedEventArgs e)
    {
        if (!Model.CanCheckUpdates) return;
        Model.BeginUpdateCheck();
        if (!Platform.Current.Updates.RequestCheck()) { Model.FinishUpdateCheck(Text.Get("UpdateUnavailable")); return; }
        DateTime started = DateTime.UtcNow;
        var deadline = started.AddMinutes(5);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(TimeSpan.FromSeconds(2));
            // Запас 2 с: ответ мог быть записан за мгновение до нажатия — это не ответ на нас.
            if (Platform.Current.Updates.StatusWrittenAt() < started - TimeSpan.FromSeconds(2)) continue;
            Model.FinishUpdateCheck(Platform.Current.Updates.ReadStatus() ?? Text.Get("UpdateNoAnswer"));
            return;
        }
        Model.FinishUpdateCheck(Text.Get("UpdateNoAnswer"));
    }

    private void OnListen(object? sender, RoutedEventArgs e)
    {
        if (Model.TestFile is not { } file) return;
        StopPlayer();
        // В EliteLinux (PipeWire) есть pw-play, а paplay — только если стоит pulseaudio-utils.
        foreach (string player in new[] { "pw-play", "paplay" })
        {
            try { _player = Process.Start(new ProcessStartInfo(player, [file]) { UseShellExecute = false }); return; }
            catch (System.ComponentModel.Win32Exception) { }
            catch (InvalidOperationException ex) { Model.Fail(ex.Message); return; }
        }
        Model.Fail("нет pw-play и paplay");
    }

    private void StopPlayer()
    {
        try { if (_player is { HasExited: false }) _player.Kill(); }
        catch (InvalidOperationException) { }
        _player?.Dispose(); _player = null;
    }

    private async void OnChooseFolder(object? sender, RoutedEventArgs e)
    {
        try
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = Text.Get("FolderCaption"), AllowMultiple = false,
                SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(Model.FolderLabel),
            });
            if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } path) Model.Folder = path;
        }
        // Папку могли удалить, пока открыты настройки: без обработки async void роняет процесс.
        catch (Exception ex) when (ex is DirectoryNotFoundException or UnauthorizedAccessException or IOException)
        { Console.Error.WriteLine("Выбор папки: " + ex.Message); }
    }

    private void OnDefaultFolder(object? sender, RoutedEventArgs e) => Model.Folder = null;

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(false);
    private void OnSave(object? sender, RoutedEventArgs e) => Close(true);
}
