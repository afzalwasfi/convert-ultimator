using Avalonia;
using Avalonia.Controls;
using ConvertUltimator.App.ViewModels;

namespace ConvertUltimator.App.Controls;

/// <summary>
/// Stacks the lanes. Closed ones take the height of their header, the open one gets all the room that is left,
/// so every header stays in sight and only the open list scrolls. On a very low window the lanes scroll together.
/// </summary>
public sealed class LanePanel : Panel
{
    public static readonly StyledProperty<double> ViewportHeightProperty = AvaloniaProperty.Register<LanePanel, double>(nameof(ViewportHeight));

    private const double Gap = 8;
    private const double LowestList = 160;

    static LanePanel() => AffectsMeasure<LanePanel>(ViewportHeightProperty);

    public double ViewportHeight
    {
        get => GetValue(ViewportHeightProperty);
        set => SetValue(ViewportHeightProperty, value);
    }

    private static bool IsOpen(Control child) => child.DataContext is LaneViewModel { IsExpanded: true };

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = availableSize.Width;
        var used = Gap * Math.Max(0, Children.Count - 1);
        foreach (var child in Children.Where(c => !IsOpen(c)))
        {
            child.Measure(new Size(width, double.PositiveInfinity));
            used += child.DesiredSize.Height;
        }

        foreach (var child in Children.Where(IsOpen))
        {
            child.Measure(new Size(width, Math.Max(LowestList, ViewportHeight - used)));
            used += child.DesiredSize.Height;
        }

        return new Size(double.IsInfinity(width) ? 0 : width, used);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var y = 0.0;
        foreach (var child in Children)
        {
            child.Arrange(new Rect(0, y, finalSize.Width, child.DesiredSize.Height));
            y += child.DesiredSize.Height + Gap;
        }

        return finalSize;
    }
}
