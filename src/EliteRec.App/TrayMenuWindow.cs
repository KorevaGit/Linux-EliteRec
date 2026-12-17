using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using EliteRec.App.Resources;

namespace EliteRec.App;

/// <summary>
/// Меню значка в трее в стиле окна (как TrayMenuWindow EliteSIP): тёмная плашка, шапка с точкой и таймером, как
/// капсула главного окна; «Стоп» — красный. Закрывается при потере фокуса, по Escape и по второму правому щелчку.
/// Строится один раз: таймер меняется каждую секунду, и пересборка сбивала бы наведение.
/// </summary>
internal sealed class TrayMenuWindow : Window
{
    private static readonly IBrush Red = new SolidColorBrush(Color.Parse("#FF6B57")), Amber = new SolidColorBrush(Color.Parse("#E8B04A"));
    private readonly MainPanelModel _model;
    private readonly Ellipse _dot = new() { Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _status = new() { FontSize = 12, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _timer = new() { FontFamily = new FontFamily("monospace, Consolas"), FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _start, _pause, _stop;
    private readonly Icon _pauseIcon;
    private readonly TextBlock _pauseText;
    private DateTime _hiddenAt;
    private bool _closing;

    internal TrayMenuWindow(MainPanelModel model, Action start, Action pause, Action stop, Action show, Action folder, Action quit)
    {
        _model = model;
        WindowDecorations = WindowDecorations.None; ShowInTaskbar = false; CanResize = false; Topmost = true;
        Background = Brushes.Transparent; TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        Width = 264; SizeToContent = SizeToContent.Height; WindowStartupLocation = WindowStartupLocation.Manual; Title = "EliteRec";
        Deactivated += (_, _) => Hide();
        KeyDown += OnMenuKey;
        PropertyChanged += (_, e) => { if (e.Property == IsVisibleProperty && !IsVisible) _hiddenAt = DateTime.UtcNow; };

        var rows = new StackPanel { Spacing = 2 };
        var timer = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, Children = { _dot, _timer } };
        var heading = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(10, 8, 10, 6), Children = { _status, timer } };
        Grid.SetColumn(timer, 1);
        _status.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("TextSecondaryBrush"));
        rows.Children.Add(heading);
        void Separator()
        {
            var line = new Border { Height = 1, Margin = new Thickness(6, 4) };
            line.Bind(Border.BackgroundProperty, this.GetResourceObservable("SeparatorBrush"));
            rows.Children.Add(line);
        }
        Button Add(Control mark, TextBlock text, Action action)
        {
            var content = new Grid { ColumnDefinitions = new ColumnDefinitions("26,*"), Children = { mark, text } };
            Grid.SetColumn(text, 1);
            var button = new Button { Content = content, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            button.Classes.Add("tray-menu");
            button.Click += (_, _) => { Hide(); action(); };
            rows.Children.Add(button);
            return button;
        }
        Icon Glyph(string kind) => new() { Kind = kind, Width = 16, Height = 16, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
        TextBlock Label(string text) => new() { Text = text, VerticalAlignment = VerticalAlignment.Center };

        Separator();
        _start = Add(new Ellipse { Width = 12, Height = 12, Fill = Red, Margin = new Thickness(2, 0, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center },
            Label(Text.Get("TrayStart")), start);
        _pauseIcon = Glyph("pause.fill"); _pauseText = Label("");
        _pause = Add(_pauseIcon, _pauseText, pause);
        _stop = Add(new Border { Width = 11, Height = 11, CornerRadius = new CornerRadius(2), Background = Red, Margin = new Thickness(2, 0, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center },
            new TextBlock { Text = Text.Get("TrayStop"), Foreground = Red, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center }, stop);
        Separator();
        Add(Glyph("settings.monitor"), Label(Text.Get("TrayShow")), show);
        Add(Glyph("folder"), Label(Text.Get("OpenFolder")), folder);
        Separator();
        Add(Glyph("settings.power"), Label(Text.Get("TrayQuit")), quit);

        var frame = new Border
        {
            Child = rows, Padding = new Thickness(6), Margin = new Thickness(6), CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1), BoxShadow = BoxShadows.Parse("0 6 18 0 #59000000"),
        };
        frame.Bind(Border.BackgroundProperty, this.GetResourceObservable("WindowBackgroundBrush"));
        frame.Bind(Border.BorderBrushProperty, this.GetResourceObservable("ControlBorderBrush"));
        Content = frame;
        Refresh();
    }

    /// <summary>Правый щелчок, пока меню открыто, сначала снимает фокус (меню прячется), потом приходит сам —
    /// без этой паузы меню тут же открылось бы снова.</summary>
    internal bool JustHidden => DateTime.UtcNow - _hiddenAt < TimeSpan.FromMilliseconds(400);

    internal void Refresh()
    {
        bool recording = _model.IsRecording;
        _status.Text = recording ? Text.Get(_model.IsPaused ? "Pause" : "RecordingStatus") : Text.ReadyToRecord;
        _timer.Text = _model.TimerLabel;
        _dot.Fill = !recording ? Brushes.Gray : _model.IsPaused ? Amber : Red;
        _timer.IsVisible = _dot.IsVisible = recording;
        _start.IsVisible = !recording;
        _pause.IsVisible = _stop.IsVisible = recording;
        _pauseText.Text = _model.PauseLabel; _pauseIcon.Kind = _model.IsPaused ? "play.fill" : "pause.fill";
        _pause.IsEnabled = _model.CanPauseRecording; _stop.IsEnabled = _model.CanStopRecording;
    }

    internal void ClosePermanently() { _closing = true; Close(); }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!_closing) { e.Cancel = true; Hide(); }
        base.OnClosing(e);
    }

    private void OnMenuKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { Hide(); e.Handled = true; return; }
        if (e.Key is not (Key.Up or Key.Down or Key.Home or Key.End)) return;
        var buttons = this.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible && b.IsEnabled).ToArray();
        if (buttons.Length == 0) return;
        int index = Array.FindIndex(buttons, b => b.IsKeyboardFocusWithin);
        index = e.Key switch { Key.Home => 0, Key.End => buttons.Length - 1, Key.Up => (index <= 0 ? buttons.Length : index) - 1, _ => (index + 1) % buttons.Length };
        buttons[index].Focus(); e.Handled = true;
    }

    /// <summary>У точки щелчка, но целиком в рабочей области экрана (панель с значком не перекрываем).</summary>
    internal void OpenAt(int x, int y)
    {
        Refresh();
        Position = new PixelPoint(x, y); Show();
        var screen = Screens.ScreenFromPoint(new PixelPoint(x, y)) ?? Screens.Primary;
        if (screen is not null)
        {
            var area = screen.WorkingArea;
            int width = (int)Math.Ceiling(ClientSize.Width * screen.Scaling), height = (int)Math.Ceiling(ClientSize.Height * screen.Scaling);
            Position = new PixelPoint(Math.Clamp(x, area.X, Math.Max(area.X, area.Right - width)), Math.Clamp(y, area.Y, Math.Max(area.Y, area.Bottom - height)));
        }
        Activate();
    }
}
