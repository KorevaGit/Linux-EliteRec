using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;

namespace EliteRec.App;

/// <summary>
/// Значок из комплекта (<see cref="IconLibrary"/>) цветом <see cref="Foreground"/>.
/// Имя — <see cref="Kind"/>; размер и выравнивание — обычные Width/Height разметки,
/// как и было; сам значок рисуется без дерева элементов, как в EliteSIP (Theme/Icon.cs).
/// </summary>
public sealed class Icon : Control
{
    public static readonly StyledProperty<string?> KindProperty =
        AvaloniaProperty.Register<Icon, string?>(nameof(Kind));

    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        TextElement.ForegroundProperty.AddOwner<Icon>();

    static Icon()
    {
        AffectsRender<Icon>(KindProperty, ForegroundProperty);
        IsHitTestVisibleProperty.OverrideDefaultValue<Icon>(false);
        FocusableProperty.OverrideDefaultValue<Icon>(false);
    }

    public string? Kind
    {
        get => GetValue(KindProperty);
        set => SetValue(KindProperty, value);
    }

    public IBrush? Foreground
    {
        get => GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        if (IconLibrary.Find(Kind) is not { } shape || Foreground is not { } brush)
        {
            return;
        }

        double side = Math.Min(Bounds.Width, Bounds.Height);
        if (side <= 0)
        {
            return;
        }

        var scale = side / IconLibrary.CanvasSize;
        var offset = new Point((Bounds.Width - side) / 2, (Bounds.Height - side) / 2);

        using var placed = context.PushTransform(Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(offset.X, offset.Y));
        foreach (var stroke in shape.Strokes)
        {
            using var transformed = context.PushTransform(stroke.Transform);
            var pen = stroke.IsStroked
                ? new Pen(brush, stroke.Thickness, lineCap: stroke.Cap, lineJoin: stroke.Join)
                : null;

            context.DrawGeometry(stroke.IsFilled ? brush : null, pen, stroke.Geometry);
        }
    }
}
