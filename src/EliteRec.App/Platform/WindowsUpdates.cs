using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using EliteRec.Updates;

namespace EliteRec.App;

/// <summary>
/// Обновление на Windows делает сама программа: она стоит в профиле пользователя, и служба от SYSTEM ей не
/// нужна. Порядок тот же, что у eliterec-updater на Linux: подписанный манифест линии
/// (<see cref="ReleaseChannel.WindowsManifestKey"/>) → установщик и его отпечаток → отметка «ставлю» и проверка
/// записи → тихий установщик. Установщик закрывает программу диспетчером перезапуска и поднимает её в трее.
/// Проверка — через минуту после запуска, раз в 4 часа и по кнопке в настройках.
/// </summary>
/// <remarks>
/// Установка на всех пользователей (/ALLUSERS, Program Files) пользователю не по правам: там такт делает задача
/// SYSTEM «EliteRec\Update» (<c>EliteRec.exe --system-update</c>, при старте Windows и раз в 4 часа), программа
/// только просит её проверить сейчас. Отметки «пишу»/«ставлю» и статус — в общем %ProgramData%\EliteRec\updates,
/// установщик — в %ProgramData%\EliteRec\installer, куда пользователи не пишут. После установки программа
/// поднимается в сеансах пользователей задачей «EliteRec\Start».
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed class WindowsUpdates : IUpdates
{
    private const long MaxManifest = 64 * 1024, MaxPackage = 1L << 30;
    private static readonly TimeSpan Period = TimeSpan.FromHours(4), RecordingRetry = TimeSpan.FromMinutes(10);
    internal enum Mode { User, Machine, System }
    private const string UpdateTask = @"EliteRec\Update";
    private readonly Mode _mode;
    private readonly string _directory, _installers, _statusPath;
    private readonly Provisioning? _provisioning;
    private readonly SemaphoreSlim _running = new(1, 1);
    private Timer? _timer;

    public UpdateCoordination Coordination { get; }
    public bool IsAvailable => _provisioning is not null;

    /// <summary>Режим по месту установки: из Program Files — на всех пользователей.</summary>
    internal static WindowsUpdates ForThisInstall(string userDirectory)
    {
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        bool machine = AppContext.BaseDirectory.StartsWith(programFiles + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        return machine ? new WindowsUpdates(Mode.Machine, SharedDirectory, SharedDirectory) : new WindowsUpdates(Mode.User, userDirectory, userDirectory);
    }

    private static string SharedDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "EliteRec", "updates");

    /// <summary><c>EliteRec.exe --system-update</c>: один такт от SYSTEM для установки на всех пользователей.</summary>
    internal static int RunSystemTick()
    {
        var updates = new WindowsUpdates(Mode.System, SharedDirectory,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "EliteRec", "installer"));
        if (updates._provisioning is null) { updates.Log("нет provisioning.json — установка собрана без канала обновлений"); return 0; }
        updates.TickAsync().GetAwaiter().GetResult();
        return 0;
    }

    private WindowsUpdates(Mode mode, string directory, string installers)
    {
        _mode = mode;
        _directory = directory;
        _installers = installers;
        _statusPath = Path.Combine(directory, "status");
        string installing = Path.Combine(directory, "installing");
        try
        {
            if (mode != Mode.Machine) { Directory.CreateDirectory(directory); Directory.CreateDirectory(installers); }
            // Мы запустились — прежняя установка кончилась (это она нас и подняла) или не состоялась.
            // Отметкой «ставлю» в общем каталоге распоряжается задача SYSTEM.
            if (mode == Mode.User) File.Delete(installing);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Console.Error.WriteLine("Обновления: " + ex.Message); }
        Coordination = new UpdateCoordination(directory, installing);
        _provisioning = Provisioning.TryRead(Path.Combine(AppContext.BaseDirectory, "provisioning.json"));
        // Первый запуск после установки: статус «ставлю X» сменяется итогом, скачанный установщик больше не нужен.
        if (mode != Mode.System && ReadStatus() is { } status && status.EndsWith("ставлю " + Installed.ToString(3), StringComparison.Ordinal))
        {
            Log("поставлено " + Installed.ToString(3));
            Prune(keep: "");
        }
    }

    private static Version Installed
    {
        get
        {
            var version = typeof(WindowsUpdates).Assembly.GetName().Version ?? new Version(0, 0, 0);
            return new Version(version.Major, version.Minor, Math.Max(0, version.Build));
        }
    }

    public bool RequestCheck()
    {
        if (_provisioning is null) return false;
        if (_mode == Mode.Machine) return RunUpdateTask();
        _timer ??= new Timer(_ => _ = TickAsync(), null, Period, Period);
        _ = TickAsync();
        return true;
    }

    /// <summary>Просит задачу SYSTEM проверить канал сейчас (пользователям её запуск разрешён установщиком).</summary>
    private static bool RunUpdateTask()
    {
        try
        {
            using var run = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"))
            { UseShellExecute = false, CreateNoWindow = true, ArgumentList = { "/Run", "/TN", UpdateTask } });
            if (run is null) return false;
            run.WaitForExit(10000);
            return run.HasExited && run.ExitCode == 0;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Console.Error.WriteLine("Обновления: задача не запустилась — " + ex.Message);
            return false;
        }
    }

    public DateTime StatusWrittenAt()
    {
        try { return File.Exists(_statusPath) ? File.GetLastWriteTime(_statusPath) : DateTime.MinValue; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return DateTime.MinValue; }
    }

    public string? ReadStatus()
    {
        try { return File.Exists(_statusPath) ? File.ReadAllText(_statusPath).TrimEnd() : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private void Log(string message)
    {
        Console.Error.WriteLine("Обновления: " + message);
        try { File.WriteAllText(_statusPath, DateTime.Now.ToString("d MMM HH:mm", CultureInfo.CurrentCulture) + " — " + message + "\n"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private async Task TickAsync()
    {
        if (_provisioning is not { } provisioning || !await _running.WaitAsync(0)) return;
        try { await RunAsync(provisioning); }
        catch (Exception ex) { Log("сбой проверки: " + ex.Message); } // обновление не должно уронить запись
        finally { _running.Release(); }
    }

    private async Task RunAsync(Provisioning provisioning)
    {
        var installed = Installed;
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"EliteRec/{installed.ToString(3)} (Windows)");
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(provisioning.User + ":" + provisioning.Password)));

        var manifestAddress = new Uri(provisioning.BaseUrl, ReleaseChannel.WindowsManifestKey);
        ReleaseManifest manifest;
        try
        {
            using var response = await http.GetAsync(manifestAddress, HttpCompletionOption.ResponseHeadersRead);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound) { Log("на канале нет выпуска EliteRec для Windows"); return; }
            if (!response.IsSuccessStatusCode) { Log($"канал ответил {(int)response.StatusCode}"); return; }
            if (response.Content.Headers.ContentLength > MaxManifest) { Log("манифест слишком большой"); return; }
            byte[] data = await response.Content.ReadAsByteArrayAsync();
            if (data.Length > MaxManifest) { Log("манифест слишком большой"); return; }
            manifest = ReleaseManifest.Verified(data, provisioning.ReleasesPublicKey);
        }
        catch (HttpRequestException ex) { Log("канал недоступен: " + ex.Message); return; }
        catch (TaskCanceledException) { Log("канал не ответил вовремя"); return; }
        catch (ReleaseException ex) { Log("манифест отклонён: " + ex.Message); return; }
        if (!manifest.IsServedFrom(manifestAddress)) { Log($"установщик {manifest.Url} не в каталоге EliteRec этого канала — отклонён"); return; }
        if (!manifest.IsNewerThan(installed)) { Log($"актуально: {installed.ToString(3)}"); return; }

        string installer = Path.Combine(_installers, ReleaseChannel.WindowsPackageName(manifest.Version));
        if (!await EnsureInstallerAsync(http, manifest, installer)) return;

        // «Ставлю» — до проверки записи; программа ставит «пишу» до проверки установки (UpdateCoordination).
        File.WriteAllText(Coordination.InstallingMarkerPath, manifest.Version.ToString(3));
        bool handedOff = false;
        try
        {
            if (Coordination.RecordingProcesses(IsEliteRec).Count > 0)
            {
                Log($"идёт запись — {manifest.Version.ToString(3)} поставится после неё");
                // Задача SYSTEM придёт снова по своему расписанию; программа повторяет сама.
                if (_mode == Mode.User) _ = Task.Delay(RecordingRetry).ContinueWith(_ => TickAsync(), TaskScheduler.Default);
                return;
            }
            // Отпечаток ещё раз — перед самым запуском: файл лежит в профиле, его могли подменить после скачивания.
            if (!Matches(installer, manifest)) { Log("отпечаток установщика не совпал с манифестом — отклонён"); File.Delete(installer); return; }
            Log($"ставлю {manifest.Version.ToString(3)}");
            if (_mode == Mode.System)
            {
                await CloseRunningAppsAsync();
                HandOff(installer);
                handedOff = true;
                return;
            }
            using var setup = Process.Start(new ProcessStartInfo(installer)
            {
                UseShellExecute = false,
                ArgumentList = { "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/SP-", "/LOG=" + Path.Combine(_installers, "setup.log"), "/CURRENTUSER" },
            }) ?? throw new InvalidOperationException("установщик не запустился");
            await setup.WaitForExitAsync();
            // Удачная установка закрывает программу пользователя раньше, чем установщик выйдет; дожили — не удалось.
            Log($"установка {manifest.Version.ToString(3)} не удалась (код {setup.ExitCode}), журнал: {Path.Combine(_installers, "setup.log")}");
        }
        finally
        {
            if (!handedOff) TryDelete(Coordination.InstallingMarkerPath);
            Prune(installer);
        }
    }

    /// <summary>
    /// Такт SYSTEM сам запущен из каталога программы, и установщик не может заменить его файлы, пока он жив.
    /// Поэтому установщик запускается через cmd после паузы, когда такт уже вышел; отметку «ставлю» снимает
    /// та же строка cmd. Итог («поставлено») пишет первая запущенная новая версия.
    /// </summary>
    private void HandOff(string installer)
    {
        string log = Path.Combine(_installers, "setup.log");
        string command = $"ping -n 6 127.0.0.1 >nul & \"{installer}\" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP- \"/LOG={log}\" /ALLUSERS"
            + $" & del /f /q \"{Coordination.InstallingMarkerPath}\"";
        using var _ = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), $"/d /s /c \"{command}\"")
        { UseShellExecute = false, CreateNoWindow = true }) ?? throw new InvalidOperationException("установщик не запустился");
    }

    private async Task<bool> EnsureInstallerAsync(HttpClient http, ReleaseManifest manifest, string installer)
    {
        if (File.Exists(installer) && Matches(installer, manifest)) return true;
        string part = installer + ".part";
        try
        {
            using var response = await http.GetAsync(manifest.Url, HttpCompletionOption.ResponseHeadersRead);
            if (!response.IsSuccessStatusCode) { Log($"установщик: ответ {(int)response.StatusCode}"); return false; }
            await using (var source = await response.Content.ReadAsStreamAsync())
            await using (var target = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                byte[] buffer = new byte[81920];
                long total = 0;
                for (int read; (read = await source.ReadAsync(buffer)) > 0;)
                {
                    total += read;
                    if (total > MaxPackage || (manifest.Size > 0 && total > manifest.Size)) { Log("установщик больше заявленного — отклонён"); return false; }
                    await target.WriteAsync(buffer.AsMemory(0, read));
                }
            }
            // Ставим только то, что подписано: отпечаток из подписанного манифеста.
            if (!Matches(part, manifest)) { Log("отпечаток установщика не совпал с манифестом — отклонён"); return false; }
            File.Move(part, installer, overwrite: true);
            return true;
        }
        catch (HttpRequestException ex) { Log("установщик не скачался: " + ex.Message); return false; }
        catch (TaskCanceledException) { Log("установщик не скачался вовремя"); return false; }
        finally { TryDelete(part); }
    }

    /// <summary>
    /// От SYSTEM диспетчер перезапуска программы в сеансах пользователей не закрывает («Session Mismatch»), и
    /// установщик упирается в занятые файлы. Каждую копию просим выйти её же событием «Session\N\EliteRec.Quit»
    /// (то же, что «Выход» в меню значка), ждём, оставшиеся снимаем. Запись к этому моменту не идёт — проверено выше.
    /// </summary>
    private static async Task CloseRunningAppsAsync()
    {
        // Сам такт — тоже EliteRec.exe: себя не трогаем.
        var running = Process.GetProcessesByName("EliteRec").Where(p => p.Id != Environment.ProcessId).ToArray();
        try
        {
            foreach (var app in running)
            {
                try
                {
                    if (EventWaitHandle.TryOpenExisting($@"Session\{app.SessionId}\{WindowsPlatform.QuitEventName}", out var quit))
                        using (quit) quit.Set();
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or InvalidOperationException) { }
            }
            var deadline = DateTime.UtcNow.AddSeconds(20);
            foreach (var app in running)
            {
                try
                {
                    var left = deadline - DateTime.UtcNow;
                    if (!app.WaitForExit(left > TimeSpan.Zero ? left : TimeSpan.Zero)) { app.Kill(); await app.WaitForExitAsync(); }
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
        }
        finally { foreach (var app in running) app.Dispose(); }
    }

    /// <summary>Живой EliteRec: у установки в профиль — только мы; от SYSTEM — процесс EliteRec любого пользователя.</summary>
    private bool IsEliteRec(int pid)
    {
        if (_mode == Mode.User) return pid == Environment.ProcessId;
        try { using var process = Process.GetProcessById(pid); return process.ProcessName.Equals("EliteRec", StringComparison.OrdinalIgnoreCase); }
        catch (ArgumentException) { return false; }
    }

    private static bool Matches(string path, ReleaseManifest manifest)
    {
        using var file = File.OpenRead(path);
        return (manifest.Size <= 0 || file.Length == manifest.Size)
            && Convert.ToHexString(SHA256.HashData(file)).Equals(manifest.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    private void Prune(string keep)
    {
        try
        {
            foreach (string old in Directory.EnumerateFiles(_installers, "EliteRec-*-setup.exe"))
                if (!string.Equals(old, keep, StringComparison.OrdinalIgnoreCase)) TryDelete(old);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Заводская настройка рядом с программой (provisioning.json кладёт установщик): канал, пара, ключ линии.</summary>
    private sealed record Provisioning(Uri BaseUrl, string User, string Password, string ReleasesPublicKey)
    {
        internal static Provisioning? TryRead(string path)
        {
            if (!File.Exists(path)) return null;
            try
            {
                using var json = JsonDocument.Parse(File.ReadAllBytes(path));
                var root = json.RootElement;
                var updates = root.GetProperty("updates");
                return new(new Uri(updates.GetProperty("baseURL").GetString()!.TrimEnd('/') + "/"), updates.GetProperty("user").GetString()!,
                    updates.GetProperty("password").GetString()!, root.GetProperty("releasesPublicKey").GetString()!);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException
                or InvalidOperationException or UriFormatException or NullReferenceException)
            {
                Console.Error.WriteLine("Обновления: provisioning.json не читается — " + ex.Message);
                return null;
            }
        }
    }
}
