using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace EliteRec.App;

/// <summary>
/// Название записи после «Стоп»: видно имя файла, дописывается только название. Результат — введённый
/// текст; закрытие окна — то же, что «Сохранить» с пустым полем (запись уже на диске).
/// Окно живёт всё время работы приложения и переиспользуется: платформенное окно создаётся один раз
/// (первый показ стоил ~170 мс на UI-потоке — провал кадра волны), дальше только карта/скрытие.
/// </summary>
public partial class TitleWindow : Window
{
    private TaskCompletionSource<string?> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TitleWindow() : this("2026-10-28_10-32.mp3") { }

    /// <param name="fileName">Имя общего файла записи, например 2026-10-28_10-32.mp3.</param>
    public TitleWindow(string fileName)
    {
        InitializeComponent();
        Prepare(fileName);
        Opened += (_, _) => TitleBox.Focus();
        // Крестик и Alt+F4 — то же, что «Сохранить имя» с пустым полем: запись уже на диске.
        Closing += (_, e) =>
        {
            Complete(null);
            // Выход из сеанса Windows закрывает все окна: отказ здесь задержал бы выключение компьютера.
            if (e.CloseReason is WindowCloseReason.OSShutdown or WindowCloseReason.ApplicationShutdown) return;
            e.Cancel = true; Hide();
        };
    }

    /// <summary>Заполнить окно под новую запись. Переиспользуемое окно показывает его многократно.</summary>
    public void Prepare(string fileName)
    {
        StampText.Text = Path.GetFileNameWithoutExtension(fileName) + "_";
        ExtensionText.Text = Path.GetExtension(fileName);
        TitleBox.Text = "";
    }

    /// <summary>Модальный показ поверх владельца; результат — введённое название или null.
    /// Позицию задаём вручную над центром владельца: прогрев зажал позицию платформенного
    /// окна, и CentreOwner её не переспрашивал — окно открывалось в углу экрана.</summary>
    public Task<string?> ShowFor(Window owner)
    {
        _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var topLeft = owner.PointToScreen(new Point(0, 0));
        var center = owner.PointToScreen(new Point(owner.Width / 2, owner.Height / 2));
        var size = this.PointToScreen(new Point(Width, Height)) - topLeft;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Position = new PixelPoint(center.X - size.X / 2, center.Y - size.Y / 2);
        Show(owner);
        return _result.Task;
    }

    private void Complete(string? title)
    {
        if (_result.Task.IsCompleted) return;
        _result.TrySetResult(title);
    }

    private void OnSave(object? sender, RoutedEventArgs e)
    {
        Complete(TitleBox.Text);
        Hide();
    }
}
