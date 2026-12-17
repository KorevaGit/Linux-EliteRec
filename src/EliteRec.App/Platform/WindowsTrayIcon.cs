using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace EliteRec.App;

/// <summary>
/// Значок в области уведомлений Windows — <c>Shell_NotifyIcon</c> руками, как в Win EliteSIP (Shell/TrayIcon.cs):
/// левый щелчок — окно, правый — своё меню (<see cref="TrayMenuWindow"/>) у курсора. Уведомления («Идёт запись»)
/// показываются через этот же значок: Windows 10/11 выводит их всплывающим уведомлением без регистрации приложения.
/// </summary>
/// <remarks>
/// Создаётся и живёт на потоке интерфейса: сообщения значка приходят скрытому окну, а его очередь разбирает
/// цикл сообщений Avalonia. Окно обычное верхнего уровня, не message-only: только таким проводник рассылает
/// «TaskbarCreated» после своего перезапуска, и без него значок пропадал бы до перезапуска программы.
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed class WindowsTrayIcon : ITrayIcon
{
    private const int NimAdd = 0, NimModify = 1, NimDelete = 2;
    private const int NifMessage = 0x01, NifIcon = 0x02, NifTip = 0x04, NifInfo = 0x10;
    private const int NiifUser = 0x04;
    private const int CallbackMessage = 0x0400 + 1; // WM_APP-диапазон: щелчки по значку
    private const int WmLeftButtonUp = 0x0202, WmRightButtonUp = 0x0205, WmContextMenu = 0x007B;
    private const string ClassName = "EliteRec.Tray";
    // Номер выдаёт система по имени, одинаково всем процессам.
    private static readonly uint TaskbarCreated = RegisterWindowMessageW("TaskbarCreated");
    private static readonly WindowProcedure Procedure = OnMessage; // делегат обязан жить дольше класса окна
    private static WindowsTrayIcon? _current;
    private static bool _classRegistered;

    private readonly Action _activate;
    private readonly Action<int, int> _menu;
    private readonly Action<string> _log;
    private nint _window, _icon;
    private string _tip = "EliteRec";
    private byte[]? _pixels;
    private int _size;
    private bool _added, _disposed;

    internal WindowsTrayIcon(Action activate, Action<int, int> menu, Action<string> log)
    { _activate = activate; _menu = menu; _log = log; }

    /// <summary>Значок, через который показываются уведомления; null — трея нет.</summary>
    internal static WindowsTrayIcon? Current => _current;

    public Task StartAsync()
    {
        if (_disposed || _window != 0) return Task.CompletedTask;
        nint module = GetModuleHandleW(null);
        if (!_classRegistered)
        {
            var windowClass = new WindowClass
            {
                Size = Marshal.SizeOf<WindowClass>(), Procedure = Marshal.GetFunctionPointerForDelegate(Procedure),
                Instance = module, ClassName = ClassName,
            };
            if (RegisterClassExW(ref windowClass) == 0) { _log("трей: класс окна не зарегистрирован, код " + Marshal.GetLastPInvokeError()); return Task.CompletedTask; }
            _classRegistered = true;
        }
        _window = CreateWindowExW(0, ClassName, "EliteRec", 0, 0, 0, 0, 0, 0, 0, module, 0);
        if (_window == 0) { _log("трей: окно значка не создано, код " + Marshal.GetLastPInvokeError()); return Task.CompletedTask; }
        _current = this;
        Place();
        return Task.CompletedTask;
    }

    public void Update(string title, int size, byte[] pixels)
    {
        // Подсказка у Windows — до 127 знаков.
        _tip = title.Length > 127 ? title[..127] : title;
        bool redraw = !ReferenceEquals(pixels, _pixels);
        _pixels = pixels; _size = size;
        if (_disposed || _window == 0) return;
        if (!_added) { Place(); return; }
        nint previous = _icon;
        var data = Data();
        data.Flags = NifTip | (redraw ? NifIcon : 0);
        if (redraw) data.Icon = _icon = CreateIcon(pixels, size);
        data.Tip = _tip;
        if (!Shell_NotifyIconW(NimModify, ref data)) _added = false; // проводник перезапускается — вернёмся по TaskbarCreated
        // Прежняя ручка освобождается после подмены: до этого мгновения система рисует её.
        if (redraw && previous != 0) DestroyIcon(previous);
    }

    public void SetMenuOpen(bool value) { }

    /// <summary>Всплывающее уведомление у значка. false — значка нет, показать нечем.</summary>
    internal bool Notify(string summary, string body)
    {
        if (_disposed || !_added) return false;
        var data = Data();
        // NIIF_USER берёт картинку уведомления из hIcon — значок передаётся заново вместе с текстом.
        data.Flags = NifInfo | NifIcon;
        data.Icon = _icon;
        data.InfoTitle = summary.Length > 63 ? summary[..63] : summary;
        data.Info = body.Length > 255 ? body[..255] : body;
        data.InfoFlags = NiifUser;
        bool shown = Shell_NotifyIconW(NimModify, ref data);
        if (!shown) _log("трей: уведомление не принято системой");
        return shown;
    }

    /// <summary>Ставит значок. Годится и на повтор — после перезапуска проводника.</summary>
    private void Place()
    {
        if (_pixels is null) return;
        nint previous = _icon;
        var data = Data();
        data.Flags = NifMessage | NifIcon | NifTip;
        data.CallbackMessage = CallbackMessage;
        data.Icon = _icon = CreateIcon(_pixels, _size);
        data.Tip = _tip;
        _added = Shell_NotifyIconW(NimAdd, ref data);
        if (previous != 0) DestroyIcon(previous);
        if (!_added) _log("трей: значок не встал (проводник ещё не готов?)");
    }

    private NotifyIconData Data() => new() { Size = Marshal.SizeOf<NotifyIconData>(), Window = _window, Id = 1, Tip = "", Info = "", InfoTitle = "" };

    private static nint OnMessage(nint window, uint message, nint wParam, nint lParam)
    {
        if (_current is { _disposed: false } icon && icon._window == window)
        {
            try
            {
                if (message == CallbackMessage)
                {
                    int what = (int)(lParam & 0xFFFF);
                    if (what == WmLeftButtonUp) icon._activate();
                    else if (what is WmRightButtonUp or WmContextMenu && GetCursorPos(out var point))
                    {
                        // Без этого своё меню не станет передним окном и не закроется щелчком мимо.
                        SetForegroundWindow(window);
                        icon._menu(point.X, point.Y);
                    }
                    return 0;
                }
                if (message == TaskbarCreated) { icon._added = false; icon.Place(); return 0; }
            }
            catch (Exception ex) { icon._log("трей: " + ex.Message); } // исключению нельзя уйти в оконную процедуру
        }
        return DefWindowProcW(window, message, wParam, lParam);
    }

    /// <summary>
    /// Ручка значка из ARGB. Через PNG в файле значка в памяти, а не CreateIconIndirect: тому нужна отдельная
    /// маска, и полупрозрачные края в неё не помещаются (рваная кайма) — так же сделано в Win EliteSIP.
    /// </summary>
    private static nint CreateIcon(byte[] argb, int size)
    {
        byte[] png;
        using (var bitmap = new SkiaSharp.SKBitmap(new SkiaSharp.SKImageInfo(size, size, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Unpremul)))
        {
            var pixels = bitmap.GetPixelSpan();
            for (int i = 0; i < size * size * 4; i += 4)
            { pixels[i] = argb[i + 3]; pixels[i + 1] = argb[i + 2]; pixels[i + 2] = argb[i + 1]; pixels[i + 3] = argb[i]; }
            using var encoded = bitmap.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
            png = encoded.ToArray();
        }
        using var file = new MemoryStream();
        using (var writer = new BinaryWriter(file, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            // Заголовок ICO: тип 1, одна картинка; нулевые ширина и высота — «бери из самой картинки».
            writer.Write((short)0); writer.Write((short)1); writer.Write((short)1);
            writer.Write((byte)0); writer.Write((byte)0); writer.Write((byte)0); writer.Write((byte)0);
            writer.Write((short)1); writer.Write((short)32);
            writer.Write(png.Length); writer.Write(22);
            writer.Write(png);
        }
        byte[] bytes = file.ToArray();
        // Размер значка трея — системный (16 при 100 %, 32 при 200 %): система уменьшит картинку сама.
        int side = Math.Max(16, GetSystemMetrics(49));
        nint buffer = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, buffer, bytes.Length);
            int offset = LookupIconIdFromDirectoryEx(buffer, true, side, side, 0);
            return offset <= 0 ? 0 : CreateIconFromResourceEx(buffer + offset, (uint)(bytes.Length - offset), true, 0x30000, side, side, 0);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (ReferenceEquals(_current, this)) _current = null;
        // Значок снимается руками: неснятый висит призраком, пока по нему не проведут мышью.
        if (_window != 0)
        {
            var data = Data();
            Shell_NotifyIconW(NimDelete, ref data);
            DestroyWindow(_window);
            _window = 0;
        }
        if (_icon != 0) { DestroyIcon(_icon); _icon = 0; }
    }

    private delegate nint WindowProcedure(nint window, uint message, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X, Y; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClass
    {
        public int Size, Style;
        public nint Procedure;
        public int ClassExtra, WindowExtra;
        public nint Instance, Icon, Cursor, Background;
        public string? MenuName;
        public string ClassName;
        public nint SmallIcon;
    }

    // NOTIFYICONDATAW целиком (Vista и новее): поля уведомления идут после подсказки.
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public int Size;
        public nint Window;
        public int Id, Flags, CallbackMessage;
        public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public int State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public int Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
        public int InfoFlags;
        public Guid Item;
        public nint BalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIconW(int message, ref NotifyIconData data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WindowClass windowClass);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowExW(int exStyle, string className, string title, int style, int x, int y, int width, int height,
        nint parent, nint menu, nint instance, nint parameter);
    [DllImport("user32.dll")]
    private static extern nint DefWindowProcW(nint window, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(nint window);
    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint icon);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string name);
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")]
    private static extern int LookupIconIdFromDirectoryEx(nint directory, bool icon, int width, int height, int flags);
    [DllImport("user32.dll")]
    private static extern nint CreateIconFromResourceEx(nint resource, uint size, bool icon, int version, int width, int height, int flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string? name);
}
