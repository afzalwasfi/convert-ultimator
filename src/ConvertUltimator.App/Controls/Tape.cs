using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Media;
using ConvertUltimator.App.Batch;

namespace ConvertUltimator.App.Controls;

/// <param name="Before">The length of this kind: its size, or the work it takes.</param>
/// <param name="Fraction">How much of it is done, 0 to 1.</param>
/// <param name="After">The size of the results, once they are known.</param>
public readonly record struct TapeSegment(FileKind Kind, double Before, double Fraction, double? After)
{
    public double Length => Math.Max(Before, After ?? 0);
}

/// <summary>
/// The batch as a length of tape: one band for each kind of file, as long as its share. It fills while the work
/// runs. At the end it shrinks to the size of the results, and the empty track shows what was saved.
/// </summary>
public sealed class Tape : Control
{
    public static readonly StyledProperty<IReadOnlyList<TapeSegment>?> SegmentsProperty = AvaloniaProperty.Register<Tape, IReadOnlyList<TapeSegment>?>(nameof(Segments));

    public static readonly StyledProperty<bool> ReduceMotionProperty = AvaloniaProperty.Register<Tape, bool>(nameof(ReduceMotion));

    /// <summary>0: as long as the originals. 1: as long as the results.</summary>
    private static readonly StyledProperty<double> WindProperty = AvaloniaProperty.Register<Tape, double>("Wind");

    private const double Radius = 3;
    private const double Gap = 2;
    private const double Shortest = 6;

    static Tape() => AffectsRender<Tape>(SegmentsProperty, WindProperty);

    public IReadOnlyList<TapeSegment>? Segments
    {
        get => GetValue(SegmentsProperty);
        set => SetValue(SegmentsProperty, value);
    }

    public bool ReduceMotion
    {
        get => GetValue(ReduceMotionProperty);
        set => SetValue(ReduceMotionProperty, value);
    }

    private static bool HasResults(IReadOnlyList<TapeSegment>? segments) => segments is { Count: > 0 } && segments[0].After is not null;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SegmentsProperty)
        {
            var results = HasResults(change.GetNewValue<IReadOnlyList<TapeSegment>?>());
            if (results != HasResults(change.GetOldValue<IReadOnlyList<TapeSegment>?>()))
            {
                // Winding up is the one moment worth showing; going back to the full length is not.
                Transitions = results && !ReduceMotion
                    ? [new DoubleTransition { Property = WindProperty, Duration = TimeSpan.FromMilliseconds(420), Easing = new SplineEasing(0.77, 0, 0.175, 1) }]
                    : null;
                SetValue(WindProperty, results ? 1.0 : 0.0);
            }
        }
        else if (change.Property.Name == "ActualThemeVariant")
        {
            InvalidateVisual();
        }
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new TapePeer(this);

    /// <summary>Where each band starts and ends. Every kind keeps a visible sliver, however small its files are.</summary>
    internal static IReadOnlyList<(double Start, double Width)> Lay(IReadOnlyList<double> lengths, double scaleTo, double width)
    {
        var result = new List<(double, double)>(lengths.Count);
        if (lengths.Count == 0 || scaleTo <= 0 || width <= 0)
        {
            return result;
        }

        var room = Math.Max(0, width - (Gap * (lengths.Count - 1)));
        var wanted = lengths.Select(l => Math.Max(Shortest, room * l / scaleTo)).ToList();

        // What the slivers took is given back by the longest band.
        var over = wanted.Sum() - (room * Math.Min(1, lengths.Sum() / scaleTo));
        var longest = wanted.IndexOf(wanted.Max());
        wanted[longest] = Math.Max(Shortest, wanted[longest] - Math.Max(0, over));
        var x = 0.0;
        foreach (var w in wanted)
        {
            result.Add((x, w));
            x += w + Gap;
        }

        return result;
    }

    public override void Render(DrawingContext context)
    {
        IBrush Brush(string key) => this.TryFindResource(key, ActualThemeVariant, out var value) && value is IBrush b ? b : Brushes.Gray;
        var (width, height) = (Bounds.Width, Bounds.Height);
        var track = new Rect(0, 0, width, height);
        context.DrawRectangle(Brush("TapeTrackBrush"), null, track, Radius, Radius);
        if (Segments is not { Count: > 0 } segments || width <= 0)
        {
            return;
        }

        var wind = GetValue(WindProperty);
        var lengths = segments.Select(s => s.After is { } after ? s.Before + ((after - s.Before) * wind) : s.Before).ToList();
        var full = Math.Max(segments.Sum(s => s.Before), segments.Sum(s => s.After ?? 0));
        var bands = Lay(lengths, full, width);
        using (context.PushClip(new RoundedRect(track, Radius)))
        {
            for (var i = 0; i < bands.Count; i++)
            {
                var (start, w) = bands[i];
                var kind = segments[i].Kind;
                context.FillRectangle(Brush($"{kind}TintBrush"), new Rect(start, 0, w, height));
                var filled = w * Math.Clamp(segments[i].Fraction, 0, 1);
                if (filled > 0)
                {
                    context.FillRectangle(Brush($"{kind}Brush"), new Rect(start, 0, filled, height));
                }
            }
        }
    }

    private sealed class TapePeer(Tape owner) : ControlAutomationPeer(owner), IRangeValueProvider
    {
        public bool IsReadOnly => true;

        public double Minimum => 0;

        public double Maximum => 100;

        public double Value
        {
            get
            {
                var segments = owner.Segments ?? [];
                var all = segments.Sum(s => s.Before);
                return all > 0 ? Math.Round(100 * segments.Sum(s => s.Before * s.Fraction) / all) : 0;
            }
        }

        public double LargeChange => 0;

        public double SmallChange => 0;

        public void SetValue(double value)
        {
        }

        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.ProgressBar;
    }
}
