using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using EliteRec.Audio.Wasapi;
using EliteRec.Core.Audio;
using EliteRec.Core.Recording;

namespace EliteRec.App;

/// <summary>
/// Windows 10/11: WASAPI (микрофон и loopback вывода), значок через Shell_NotifyIcon, один экземпляр через
/// именованные объекты сеанса, выделение файлов в проводнике. Образец решений — Win EliteSIP.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsPlatform : IPlatform
{
    private const uint EsContinuous = 0x80000000, EsSystemRequired = 0x00000001;
    // Живут до конца процесса: с ними живёт и «мы первые».
    private static Mutex? _instance;
    private static EventWaitHandle? _show;
    private bool _awake;

    /// <summary>%LOCALAPPDATA%\EliteRec: настройки и журнал; не перемещаемый профиль — выбор устройств относится к этой машине.</summary>
    public string SettingsDirectory => DataDirectory;

    internal static string DataDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EliteRec");

    public IAudioDeviceCatalog Catalog { get; } = new WasapiDeviceCatalog();

    private WindowsUpdates? _updates;
    public IUpdates Updates => _updates ??= WindowsUpdates.ForThisInstall(Path.Combine(DataDirectory, "updates"));

    public IAsyncDisposable WatchDevices(Action<AudioDeviceSnapshot, IReadOnlyList<AudioDeviceChange>> onChange, Action<Exception> onError) =>
        new WasapiDeviceWatch(onChange, onError);

    public async Task<IRecordingSession> OpenSessionAsync(string microphone, string system, CancellationToken token) =>
        await WasapiRecordingSession.OpenAsync(microphone, system, token);

    /// <summary>
    /// Один экземпляр на сеанс пользователя (префикс Local\): мьютекс — «мы первые», событие — «покажи окно».
    /// Второй запуск (ярлык при работающем автозапуске) будит первый и выходит — как SingleInstance Win EliteSIP.
    /// </summary>
    public bool ClaimSingleInstance(Action show)
    {
        try
        {
            var wake = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\EliteRec.Show");
            var mutex = new Mutex(initiallyOwned: true, @"Local\EliteRec.SingleInstance", out bool first);
            if (!first)
            {
                wake.Set();
                mutex.Dispose(); wake.Dispose();
                return false;
            }
            _instance = mutex; _show = wake;
            var quit = new EventWaitHandle(false, EventResetMode.AutoReset, QuitEvent);
            new Thread(() =>
            {
                while (true)
                    if (WaitHandle.WaitAny([wake, quit]) == 0) show(); else App.RequestQuit();
            }) { IsBackground = true, Name = "EliteRec.SingleInstance" }.Start();
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
        {
            // Лучше лишний экземпляр, чем никакого.
            Console.Error.WriteLine("Проверка второго запуска: " + ex.Message);
            return true;
        }
    }

    internal const string QuitEventName = "EliteRec.Quit";
    private const string QuitEvent = @"Local\" + QuitEventName;

    /// <summary>
    /// «EliteRec.exe --quit»: просит запущенный экземпляр выйти, как «Выход» в меню значка, — идущая запись
    /// дописывается. Нужен удалению программы: окно спрятано в трей, и обычное «закрой окно» его только прячет.
    /// </summary>
    internal static void RequestQuit()
    {
        if (EventWaitHandle.TryOpenExisting(QuitEvent, out var quit))
            using (quit) quit.Set();
    }

    public Task<bool> TrayAvailableAsync() => Task.FromResult(true);

    /// <summary>
    /// Проба — WAV PCM 48 кГц; его играет сама Windows (PlaySound) на устройство вывода по умолчанию — внешние
    /// проигрыватели Linux (pw-play, paplay) здесь не нужны.
    /// </summary>
    public IDisposable Play(string file)
    {
        if (!PlaySoundW(file, 0, SndAsync | SndFilename | SndNoDefault))
            throw new InvalidOperationException("Windows не проиграла файл пробы.");
        return new Stopper();
    }

    private const uint SndAsync = 0x0001, SndNoDefault = 0x0002, SndFilename = 0x00020000;

    private sealed class Stopper : IDisposable
    {
        public void Dispose() => PlaySoundW(null, 0, 0);
    }

    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    private static extern bool PlaySoundW(string? sound, nint module, uint flags);

    public ITrayIcon CreateTrayIcon(Action activate, Action<int, int> menu, Action<string> log) => new WindowsTrayIcon(activate, menu, log);

    public Task<bool> NotifyAsync(string summary, string body) => Task.FromResult(WindowsTrayIcon.Current?.Notify(summary, body) ?? false);

    /// <summary>Проводник с выделенными файлами (SHOpenFolderAndSelectItems): одно окно на все файлы записи.</summary>
    public Task<bool> ShowFilesAsync(IEnumerable<string> paths)
    {
        string[] files = paths.Where(File.Exists).ToArray();
        if (files.Length == 0 || Path.GetDirectoryName(files[0]) is not { } directory) return Task.FromResult(false);
        nint folder = 0;
        nint[] items = new nint[files.Length];
        try
        {
            if (SHParseDisplayName(directory, 0, out folder, 0, out _) != 0) return Task.FromResult(false);
            for (int i = 0; i < files.Length; i++)
                if (SHParseDisplayName(files[i], 0, out items[i], 0, out _) != 0) return Task.FromResult(false);
            return Task.FromResult(SHOpenFolderAndSelectItems(folder, (uint)items.Length, items, 0) == 0);
        }
        finally
        {
            foreach (nint item in items) if (item != 0) ILFree(item);
            if (folder != 0) ILFree(folder);
        }
    }

    public void OpenFolder(string folder) =>
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(folder) { UseShellExecute = true })?.Dispose();

    /// <summary>
    /// Пока идёт запись, компьютер не засыпает по простою: менеджер слушает клиента и мышь не трогает, а
    /// уснувший ПК оборвал бы запись. Экран гаснуть может. Запрет привязан к потоку — поэтому поток интерфейса.
    /// </summary>
    public void KeepAwake(bool recording)
    {
        if (recording == _awake) return;
        if (SetThreadExecutionState(recording ? EsContinuous | EsSystemRequired : EsContinuous) != 0) _awake = recording;
    }

    /// <summary>
    /// У оконной программы нет консоли: ошибки (Console.Error) уходят в журнал %LOCALAPPDATA%\EliteRec\eliterec.log,
    /// а диагностические запуски из cmd (--devices, --check-codecs) печатают в окно, из которого запущены.
    /// </summary>
    internal static void AttachOutput(bool diagnostic)
    {
        if (diagnostic)
        {
            // Вывод уже перенаправлен в файл или конвейер — оставляем как есть; иначе берём консоль родителя.
            if (!Console.IsOutputRedirected) AttachConsole(-1);
            return;
        }
        try
        {
            Directory.CreateDirectory(DataDirectory);
            string path = Path.Combine(DataDirectory, "eliterec.log");
            // Журнал не растёт без конца: перевалил за мегабайт — прежний остаётся одним файлом .old.
            if (File.Exists(path) && new FileInfo(path).Length > 1 << 20) File.Move(path, path + ".old", overwrite: true);
            var file = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) { AutoFlush = true };
            Console.SetError(new StampedWriter(file));
            AppDomain.CurrentDomain.UnhandledException += (_, e) => Console.Error.WriteLine("Необработанное исключение: " + e.ExceptionObject);
            TaskScheduler.UnobservedTaskException += (_, e) => Console.Error.WriteLine("Незамеченный сбой задачи: " + e.Exception);
            Console.Error.WriteLine($"запуск {typeof(WindowsPlatform).Assembly.GetName().Version?.ToString(3)}, {Environment.OSVersion.VersionString}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* журнал не важнее запуска */ }
    }

    private sealed class StampedWriter(TextWriter inner) : TextWriter
    {
        private readonly object _gate = new();
        public override System.Text.Encoding Encoding => inner.Encoding;
        public override void Write(char value) { lock (_gate) inner.Write(value); }
        public override void WriteLine(string? value)
        {
            lock (_gate) inner.WriteLine(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff ", System.Globalization.CultureInfo.InvariantCulture) + value);
        }
    }

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);
    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int processId);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(string name, nint bindContext, out nint item, uint attributesIn, out uint attributesOut);
    [DllImport("shell32.dll")]
    private static extern int SHOpenFolderAndSelectItems(nint folder, uint count, [In] nint[] items, uint flags);
    [DllImport("shell32.dll")]
    private static extern void ILFree(nint item);
}
