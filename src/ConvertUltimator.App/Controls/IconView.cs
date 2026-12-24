using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace ConvertUltimator.App.Controls;

/// <summary>
/// Draws a 24 x 24 stroke icon at any size with a constant on-screen stroke width,
/// so 16 px and 20 px icons look like the same family.
/// </summary>
public sealed class IconView : Control
{
    public static readonly StyledProperty<Geometry?> DataProperty =
        AvaloniaProperty.Register<IconView, Geometry?>(nameof(Data));

    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        AvaloniaProperty.Register<IconView, IBrush?>(nameof(Foreground));

    public static readonly StyledProperty<double> StrokeThicknessProperty =
        AvaloniaProperty.Register<IconView, double>(nameof(StrokeThickness), 1.75);

    static IconView()
    {
        AffectsRender<IconView>(DataProperty, ForegroundProperty, StrokeThicknessProperty);
    }

    public Geometry? Data
    {
        get => GetValue(DataProperty);
        set => SetValue(DataProperty, value);
    }

    public IBrush? Foreground
    {
        get => GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    public double StrokeThickness
    {
        get => GetValue(StrokeThicknessProperty);
        set => SetValue(StrokeThicknessProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        if (Data is { } data && Foreground is { } brush)
        {
            Draw(context, Bounds.Size, data, brush, StrokeThickness);
        }
    }

    internal static void Draw(DrawingContext context, Size bounds, Geometry data, IBrush brush, double stroke)
    {
        var size = Math.Min(bounds.Width, bounds.Height);
        if (size <= 0)
        {
            return;
        }

        var scale = size / 24.0;
        var offset = new Vector((bounds.Width - size) / 2, (bounds.Height - size) / 2);
        var pen = new Pen(brush, stroke / scale, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        using (context.PushTransform(Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(offset)))
        {
            context.DrawGeometry(null, pen, data);
        }
    }
}
