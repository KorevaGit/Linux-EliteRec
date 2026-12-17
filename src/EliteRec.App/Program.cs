using Avalonia;
using System.Text.Json;

namespace EliteRec.App;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Windows: у оконной программы нет консоли — диагностика печатает в консоль родителя, ошибки идут в журнал.
        if (OperatingSystem.IsWindows())
            WindowsPlatform.AttachOutput(diagnostic: args.Any(a => a is "--devices" or "--watch-devices" or "--check-codecs" or "--quit"));
        // Диагностический вход для приёмки R1 без графической сессии и pactl.
        if (args.Contains("--devices", StringComparer.Ordinal))
        {
            // Не на STA-потоке Main: перечисление MMDevice на Windows ждёт обычный поток.
            var snapshot = Task.Run(() => Platform.Current.Catalog.ReadSnapshot()).GetAwaiter().GetResult();
            Console.WriteLine(JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true }));
            return snapshot.ServerAvailable ? 0 : 2;
        }
        if (args.Contains("--watch-devices", StringComparer.Ordinal)) return WatchDevices();
        if (args.Contains("--check-codecs", StringComparer.Ordinal)) return CheckCodecs();
        if (OperatingSystem.IsWindows() && args.Contains("--system-update", StringComparer.Ordinal)) return WindowsUpdates.RunSystemTick();
        if (OperatingSystem.IsWindows() && args.Contains("--quit", StringComparer.Ordinal)) { WindowsPlatform.RequestQuit(); return 0; }
        // Автозапуск при входе в систему (пакет: /etc/xdg/autostart): сразу в трей, без окна.
        StartInTray = args.Contains("--tray", StringComparer.Ordinal);
        // Уже запущен (ярлык при работающем автозапуске) — показать его окно и выйти.
        if (!Platform.Current.ClaimSingleInstance(() => Avalonia.Threading.Dispatcher.UIThread.Post(App.ShowMainWindow)))
            return 0;
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static bool StartInTray { get; private set; }

    /// <summary>
    /// Диагностика установки: секунда тишины в каждом формате во временную папку. Проверяет, что
    /// кодеки (libmp3lame, libFLAC, libopus; на Windows — DLL рядом с программой) найдены и работают; код 0 — все форматы пишутся.
    /// </summary>
    private static int CheckCodecs()
    {
        string folder = Directory.CreateTempSubdirectory("eliterec-codecs-").FullName;
        int failed = 0;
        try
        {
            foreach (var format in Enum.GetValues<EliteRec.Encoding.RecordingFormat>())
            {
                try
                {
                    using (var sink = new EliteRec.Encoding.RecordingSink(Path.Combine(folder, format.ToString()), format, mono: true))
                    {
                        float[] block = new float[480];
                        for (int i = 0; i < 100; i++) sink.Write(block, block, block);
                    }
                    Console.WriteLine($"{format}: ok");
                }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or IOException or InvalidOperationException)
                {
                    failed++;
                    Console.WriteLine($"{format}: ошибка — {ex.Message}");
                }
            }
        }
        finally { Directory.Delete(folder, recursive: true); }
        return failed == 0 ? 0 : 1;
    }

    private static int WatchDevices()
    {
        using var stopped = new ManualResetEventSlim();
        ConsoleCancelEventHandler handler = (_, e) => { e.Cancel = true; stopped.Set(); };
        Console.CancelKeyPress += handler;
        var watch = Platform.Current.WatchDevices((snapshot, changes) => Console.WriteLine(JsonSerializer.Serialize(new { Snapshot = snapshot, Changes = changes })),
            ex => Console.Error.WriteLine(ex.Message));
        try { stopped.Wait(); }
        finally
        {
            watch.DisposeAsync().AsTask().GetAwaiter().GetResult();
            Console.CancelKeyPress -= handler;
        }
        return 0;
    }

    // Без сеансового управления X11 (XSMP): приложение — фоновый рекордер, X-состояние не сохраняет.
    // С участием оно не отвечало на SaveYourself, сеанс подвисал на ~20 с и отменял выключение
    // (журнал 19.11, 13:14:00 — «SMLib reported an error … mOpcode 7»). Завершение у нас
    // и так штатное: SIGTERM (PosixSignalRegistration) + DisposeAsync + Exit(0).
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect()
        .With(new Avalonia.X11PlatformOptions { EnableSessionManagement = false })
        .LogToTrace();
}
