using System.ComponentModel;
using System.Globalization;
using Avalonia.Platform;
using Avalonia.Threading;
using EliteRec.App.Resources;

namespace EliteRec.App;

/// <summary>
/// Значок в трее: серый — не пишем, красный — запись, жёлтый — пауза или предупреждение. Свой транспорт
/// (Linux — <see cref="StatusNotifierIcon"/>, Windows — <see cref="WindowsTrayIcon"/>, как в EliteSIP): левый щелчок — окно, правый — меню в стиле окна
/// (<see cref="TrayMenuWindow"/>); системное меню панели (DBusMenu) не выглядит как EliteRec.
/// </summary>
public sealed class Tray : IDisposable
{
    public enum Look { Idle, Recording, Attention }

    private readonly MainPanelModel _model;
    private readonly ITrayIcon _icon;
    private readonly TrayMenuWindow _menu;
    private readonly Dictionary<Look, byte[]> _pixels;
    private Look? _look;
    private string? _tip;
    private bool _disposed;

    public Tray(MainPanelModel model, Action start, Action pause, Action stop, Action show, Action folder, Action quit)
    {
        _model = model;
        _pixels = Enum.GetValues<Look>().ToDictionary(look => look, look => Pixels($"avares://EliteRec.App/Assets/tray-{look.ToString().ToLowerInvariant()}.png"));
        _menu = new TrayMenuWindow(model, start, pause, stop, show, folder, quit);
        _icon = Platform.Current.CreateTrayIcon(
            () => Dispatcher.UIThread.Post(() => { if (!_disposed) { _menu.Hide(); show(); } }),
            (x, y) => Dispatcher.UIThread.Post(() =>
            {
                if (_disposed) return;
                if (_menu.IsVisible || _menu.JustHidden) _menu.Hide(); else _menu.OpenAt(x, y);
            }),
            message => Console.Error.WriteLine(message));
        _menu.PropertyChanged += (_, e) => { if (e.Property == Avalonia.Visual.IsVisibleProperty) _icon.SetMenuOpen(_menu.IsVisible); };
        model.PropertyChanged += OnModelChanged;
        Update();
        _ = _icon.StartAsync();
    }

    /// <summary>Какой значок показать — вынесено для теста.</summary>
    public static Look LookFor(MainPanelModel model) =>
        model.IsLive && !model.IsWarning ? Look.Recording : model.IsRecording ? Look.Attention : Look.Idle;

    /// <summary>ARGB по строкам, как ждут IconPixmap и XApp-картинка (StatusNotifierIcon).</summary>
    private static byte[] Pixels(string asset)
    {
        using var stream = AssetLoader.Open(new Uri(asset));
        using var source = SkiaSharp.SKBitmap.Decode(stream);
        byte[] pixels = new byte[64 * 64 * 4];
        for (int y = 0; y < 64; y++)
            for (int x = 0; x < 64; x++)
            {
                var color = source.GetPixel(x * source.Width / 64, y * source.Height / 64);
                int at = (y * 64 + x) * 4;
                pixels[at] = color.Alpha; pixels[at + 1] = color.Red; pixels[at + 2] = color.Green; pixels[at + 3] = color.Blue;
            }
        return pixels;
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainPanelModel.IsRecording) or nameof(MainPanelModel.IsLive) or nameof(MainPanelModel.IsWarning)
            or nameof(MainPanelModel.CanStartRecording) or nameof(MainPanelModel.TimerLabel) or nameof(MainPanelModel.PauseLabel))
            Update();
    }

    private void Update()
    {
        if (_disposed) return;
        var look = LookFor(_model);
        string tip = !_model.IsRecording ? Text.Get("TrayIdleTip")
            : string.Format(CultureInfo.CurrentCulture, Text.Get(_model.IsPaused ? "TrayPausedTip" : "TrayRecordingTip"), _model.TimerLabel);
        // Значок и подсказка шлются панели, только когда изменились: таймер тикает 20 раз в секунду.
        if (look != _look || tip != _tip) { _look = look; _tip = tip; _icon.Update(tip, 64, _pixels[look]); }
        if (_menu.IsVisible) _menu.Refresh();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _model.PropertyChanged -= OnModelChanged;
        _icon.Dispose();
        _menu.ClosePermanently();
    }
}
