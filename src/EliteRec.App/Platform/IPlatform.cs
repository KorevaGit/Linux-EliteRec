using EliteRec.Core.Audio;
using EliteRec.Core.Recording;

namespace EliteRec.App;

/// <summary>Значок в области уведомлений: Linux — StatusNotifierItem/XApp по D-Bus, Windows — Shell_NotifyIcon.</summary>
internal interface ITrayIcon : IDisposable
{
    Task StartAsync();
    /// <param name="pixels">ARGB по строкам, <paramref name="size"/>×<paramref name="size"/>.</param>
    void Update(string title, int size, byte[] pixels);
    void SetMenuOpen(bool value);
}

/// <summary>
/// Обновления программы. Linux — служба eliterec-updater (обмен через общий каталог, <see cref="EliteRec.Updates.UpdateExchange"/>);
/// Windows — сама программа (<see cref="WindowsUpdates"/>).
/// </summary>
internal interface IUpdates
{
    /// <summary>Есть ли канал обновлений (программа поставлена из пакета или установщика с заводской настройкой).</summary>
    bool IsAvailable { get; }
    /// <summary>«Проверь канал сейчас». false — проверять нечем.</summary>
    bool RequestCheck();
    DateTime StatusWrittenAt();
    string? ReadStatus();
    /// <summary>«Не обновлять во время записи»: отметки «пишу» и «ставлю».</summary>
    EliteRec.Updates.UpdateCoordination Coordination { get; }
}

/// <summary>
/// Всё, чем рабочий стол и звук Linux отличаются от Windows. Окна, модель и запись в файл — общие;
/// выбор платформы — один раз при запуске (<see cref="Platform.Current"/>).
/// </summary>
internal interface IPlatform
{
    /// <summary>Каталог настроек приложения (devices.json).</summary>
    string SettingsDirectory { get; }
    IAudioDeviceCatalog Catalog { get; }
    IAsyncDisposable WatchDevices(Action<AudioDeviceSnapshot, IReadOnlyList<AudioDeviceChange>> onChange, Action<Exception> onError);
    Task<IRecordingSession> OpenSessionAsync(string microphone, string system, CancellationToken token);
    /// <summary>true — мы первые; false — уже запущен другой экземпляр, ему передано «покажи окно».</summary>
    bool ClaimSingleInstance(Action show);
    /// <summary>Есть ли куда поставить значок. Без него окно в трей не прячем.</summary>
    Task<bool> TrayAvailableAsync();
    ITrayIcon CreateTrayIcon(Action activate, Action<int, int> menu, Action<string> log);
    Task<bool> NotifyAsync(string summary, string body);
    /// <summary>Открывает папку с выделенными файлами — чтобы сразу перетащить их в Битрикс.</summary>
    Task<bool> ShowFilesAsync(IEnumerable<string> paths);
    /// <summary>Открывает папку в файловом менеджере; сбой — IOException или Win32Exception.</summary>
    void OpenFolder(string folder);
    /// <summary>Идёт запись — компьютер не должен уснуть сам. Вызывается с потока интерфейса.</summary>
    void KeepAwake(bool recording);
    IUpdates Updates { get; }
    /// <summary>Проигрывает WAV пробы (кнопка «Прослушать»). Dispose — остановить. Не вышло — InvalidOperationException.</summary>
    IDisposable Play(string file);
}

internal static class Platform
{
    internal static IPlatform Current { get; set; } = OperatingSystem.IsWindows() ? new WindowsPlatform() : new LinuxPlatform();
}
