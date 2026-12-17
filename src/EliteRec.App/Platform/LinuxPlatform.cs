using EliteRec.Audio.Pulse;
using EliteRec.Core.Audio;
using EliteRec.Core.Recording;

namespace EliteRec.App;

/// <summary>Linux: PulseAudio/PipeWire через libpulse, рабочий стол — D-Bus сессии (<see cref="Desktop"/>).</summary>
internal sealed class LinuxPlatform : IPlatform
{
    public string SettingsDirectory
    {
        get
        {
            string basePath = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } config && Path.IsPathRooted(config)
                ? config : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
            return Path.Combine(basePath, "EliteRec");
        }
    }

    public IAudioDeviceCatalog Catalog { get; } = new PulseDeviceCatalog();

    public IAsyncDisposable WatchDevices(Action<AudioDeviceSnapshot, IReadOnlyList<AudioDeviceChange>> onChange, Action<Exception> onError) =>
        new PulseDeviceWatch(onChange, onError);

    public async Task<IRecordingSession> OpenSessionAsync(string microphone, string system, CancellationToken token) =>
        await PulseRecordingSession.OpenAsync(microphone, system, token);

    public bool ClaimSingleInstance(Action show) => SingleInstance.ClaimAsync(show).GetAwaiter().GetResult();
    public Task<bool> TrayAvailableAsync() => Desktop.TrayHostAvailableAsync();
    public ITrayIcon CreateTrayIcon(Action activate, Action<int, int> menu, Action<string> log) => new StatusNotifierIcon(activate, menu, log);
    public Task<bool> NotifyAsync(string summary, string body) => Desktop.NotifyAsync(summary, body, IconFile());
    public Task<bool> ShowFilesAsync(IEnumerable<string> paths) => Desktop.ShowFilesAsync(paths);

    public void OpenFolder(string folder) =>
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("xdg-open", [folder]) { UseShellExecute = false })?.Dispose();

    public IUpdates Updates { get; } = new LinuxUpdates();

    public IDisposable Play(string file)
    {
        // В EliteLinux (PipeWire) есть pw-play, а paplay — только если стоит pulseaudio-utils.
        foreach (string player in new[] { "pw-play", "paplay" })
        {
            try
            {
                var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(player, [file]) { UseShellExecute = false })
                    ?? throw new InvalidOperationException(player + " не запустился");
                return new Player(process);
            }
            catch (System.ComponentModel.Win32Exception) { }
        }
        throw new InvalidOperationException("нет pw-play и paplay");
    }

    private sealed class Player(System.Diagnostics.Process process) : IDisposable
    {
        public void Dispose()
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (InvalidOperationException) { }
            process.Dispose();
        }
    }

    private sealed class LinuxUpdates : IUpdates
    {
        public bool IsAvailable => EliteRec.Updates.UpdateExchange.IsAvailable;
        public bool RequestCheck() => EliteRec.Updates.UpdateExchange.RequestCheck();
        public DateTime StatusWrittenAt() => EliteRec.Updates.UpdateExchange.StatusWrittenAt();
        public string? ReadStatus() => EliteRec.Updates.UpdateExchange.ReadStatus();
        public EliteRec.Updates.UpdateCoordination Coordination { get; } = new();
    }

    // На Linux сон по простою программа не запрещала и не запрещает.
    public void KeepAwake(bool recording) { }

    /// <summary>Иконка для уведомлений: путь к файлу (avares:// сервер уведомлений не прочтёт), раз в кэш.</summary>
    private static string? IconFile()
    {
        // Из пакета значок стоит в теме — уведомлениям хватает имени.
        if (File.Exists("/usr/share/icons/hicolor/256x256/apps/eliterec.png")) return "eliterec";
        try
        {
            string cache = Environment.GetEnvironmentVariable("XDG_CACHE_HOME") is { Length: > 0 } c && Path.IsPathRooted(c)
                ? c : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache");
            string path = Path.Combine(cache, "EliteRec", "eliterec.png");
            if (!File.Exists(path))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var source = Avalonia.Platform.AssetLoader.Open(new Uri("avares://EliteRec.App/Assets/eliterec.png"));
                using var target = File.Create(path);
                source.CopyTo(target);
            }
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}
