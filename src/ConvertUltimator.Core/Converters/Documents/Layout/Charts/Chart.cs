using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Layout.Charts;

internal enum ChartKind
{
    Column,

    /// <summary>Lying columns.</summary>
    Bar,
    Line,
    Area,
    Pie,
    Doughnut,
    Scatter,
    Bubble,
    Radar,
}

internal enum ChartStack
{
    None,
    Stacked,

    /// <summary>Stacked, and always up to 100 %.</summary>
    Full,
}

internal enum MarkerKind
{
    None,
    Circle,
    Square,
    Diamond,
    Triangle,
    Cross,
    Plus,
    Dash,
}

internal sealed record ChartLine(SKColor Color, float Thick = 0.75f, float[]? Dashes = null);

/// <summary>How an area looks. Null for a part means that the file leaves it to the program.</summary>
/// <param name="Empty">Someone chose to have no fill.</param>
internal sealed record ChartInk(SKColor? Fill = null, ChartLine? Line = null, bool Empty = false, bool NoLine = false);

internal sealed record ChartMarker(MarkerKind Kind, float Size = 5, ChartInk? Ink = null);

internal enum LabelPlace
{
    Best,
    Center,
    InsideEnd,
    InsideBase,
    OutsideEnd,
    Above,
    Below,
    Left,
    Right,
}

/// <summary>What stands next to the points.</summary>
internal sealed record ChartLabels
{
    public bool Value { get; init; }

    public bool Category { get; init; }

    public bool Series { get; init; }

    public bool Percent { get; init; }

    public string Separator { get; init; } = ", ";

    public LabelPlace Place { get; init; }

    public string? Format { get; init; }

    public Look? Look { get; init; }

    /// <summary>For single points: other labels, or null for none.</summary>
    public IReadOnlyDictionary<int, ChartLabels?> Points { get; init; } = new Dictionary<int, ChartLabels?>();

    /// <summary>Words typed in place of the number.</summary>
    public string? Text { get; init; }

    public bool Any => Value || Category || Series || Percent || Text is not null;
}

internal sealed record ChartSeries
{
    public string? Name { get; init; }

    /// <summary>Null where there is no point.</summary>
    public IReadOnlyList<double?> Values { get; init; } = [];

    /// <summary>Only for scatter and bubble; empty to count 1, 2, 3.</summary>
    public IReadOnlyList<double?> Across { get; init; } = [];

    /// <summary>Only for bubbles.</summary>
    public IReadOnlyList<double?> Sizes { get; init; } = [];

    public ChartInk Ink { get; init; } = new();

    public IReadOnlyDictionary<int, ChartInk> Points { get; init; } = new Dictionary<int, ChartInk>();

    /// <summary>Null leaves it to the program.</summary>
    public ChartMarker? Marker { get; init; }

    public bool Smooth { get; init; }

    public ChartLabels? Labels { get; init; }

    /// <summary>The format code of the numbers.</summary>
    public string Format { get; init; } = NumberCode.General;

    /// <summary>Which colour of the theme it gets when the file names none.</summary>
    public int Number { get; init; }

    /// <summary>How far a slice of a pie is pulled out, as a part of the radius.</summary>
    public float Pulled { get; init; }
}

internal sealed record ChartPlot(ChartKind Kind, IReadOnlyList<ChartSeries> Series)
{
    public ChartStack Stack { get; init; }

    /// <summary>The room between groups of columns as a part of a column's width.</summary>
    public float Gap { get; init; } = 1.5f;

    /// <summary>How much columns of a group overlap; below 0 for room between them.</summary>
    public float Overlap { get; init; }

    /// <summary>Every point has its own colour.</summary>
    public bool Colorful { get; init; }

    /// <summary>Points without a marker of their own get one.</summary>
    public bool Markers { get; init; }

    /// <summary>For scatter: points aren't joined unless the series says so.</summary>
    public bool Joined { get; init; } = true;

    /// <summary>As a part of the radius.</summary>
    public float Hole { get; init; } = 0.5f;

    /// <summary>Degrees from the top, clockwise.</summary>
    public float Start { get; init; }

    public bool Filled { get; init; }

    /// <summary>Uses the second pair of axes.</summary>
    public bool Second { get; init; }

    public ChartLabels? Labels { get; init; }

    /// <summary>A line from the highest to the lowest point, as in charts of shares.</summary>
    public ChartLine? HighLow { get; init; }

    public float BubbleScale { get; init; } = 1;
}

internal enum AxisLabels
{
    NextTo,
    Low,
    High,
    None,
}

internal sealed record ChartAxis
{
    public bool Hidden { get; init; }

    public double? Least { get; init; }

    public double? Most { get; init; }

    public double? Step { get; init; }

    /// <summary>Above 1 for a logarithmic axis.</summary>
    public double Log { get; init; }

    public bool Reversed { get; init; }

    public ChartText? Title { get; init; }

    public string? Format { get; init; }

    /// <summary>Null for none.</summary>
    public ChartLine? Grid { get; init; }

    public ChartLine? Line { get; init; } = new(new SKColor(0x86, 0x86, 0x86));

    public bool Ticks { get; init; } = true;

    public AxisLabels Labels { get; init; }

    public Look Look { get; init; } = new() { Size = 10 };

    /// <summary>Degrees against the clock for the labels, or null to let the program choose.</summary>
    public float? Turn { get; init; }

    /// <summary>Stands at the far end of the other axis.</summary>
    public bool AtEnd { get; init; }

    /// <summary>Crosses the other axis at this value; null for 0.</summary>
    public double? CrossAt { get; init; }

    /// <summary>For numbers: points stand on the marks, not between them.</summary>
    public bool OnMarks { get; init; }

    /// <summary>Shows one of so many labels.</summary>
    public int? Every { get; init; }
}

internal sealed record ChartText(IReadOnlyList<Piece> Pieces, SKRect? Place = null, bool Over = false);

internal sealed record ChartLegend(Side Side, Look Look)
{
    /// <summary>Below or above the chart; then <see cref="Side"/> doesn't count.</summary>
    public bool Below { get; init; }

    public bool Above { get; init; }

    public bool Over { get; init; }

    public IReadOnlySet<int> Hidden { get; init; } = new HashSet<int>();

    public SKRect? Place { get; init; }
}

/// <summary>A chart that no longer needs the file it came from. All places are parts of 1 of the whole.</summary>
internal sealed record Chart
{
    /// <summary>What new files use when nothing else is said.</summary>
    public static readonly IReadOnlyList<SKColor> UsualColors = [new(0x44, 0x72, 0xC4), new(0xED, 0x7D, 0x31), new(0xA5, 0xA5, 0xA5), new(0xFF, 0xC0, 0x00), new(0x5B, 0x9B, 0xD5), new(0x70, 0xAD, 0x47)];

    public ChartText? Title { get; init; }

    public IReadOnlyList<ChartPlot> Plots { get; init; } = [];

    public IReadOnlyList<string> Categories { get; init; } = [];

    /// <summary>Groups of categories, such as years over months: where each starts and what it is called.</summary>
    public IReadOnlyList<IReadOnlyList<(int Start, string Name)>> Groups { get; init; } = [];

    /// <summary>The axis with the categories, or the lower one of a scatter chart.</summary>
    public ChartAxis Across { get; init; } = new();

    public ChartAxis Up { get; init; } = new() { Grid = new ChartLine(new SKColor(0xD9, 0xD9, 0xD9)) };

    public ChartAxis? SecondUp { get; init; }

    public ChartLegend? Legend { get; init; }

    public ChartInk Back { get; init; } = new(SKColors.White);

    public ChartInk Inside { get; init; } = new();

    /// <summary>Where the axes are, or null to let the program choose.</summary>
    public SKRect? Place { get; init; }

    /// <summary>Whether <see cref="Place"/> includes the labels of the axes.</summary>
    public bool PlaceHasLabels { get; init; }

    public IReadOnlyList<SKColor> Colors { get; init; } = UsualColors;

    public Look Look { get; init; } = new() { Size = 10 };

    /// <summary>Lines go through 0 or past a point that is missing instead of stopping there.</summary>
    public bool GapsAreZero { get; init; }

    public bool GapsAreJoined { get; init; }

    public bool From1904 { get; init; }

    public void Draw(DrawnPage page, SKRect area)
    {
        if (area.Width >= 4 && area.Height >= 4)
        {
            new ChartPainter(this, page, area).Draw();
        }
    }

    /// <summary>The colour of a series or slice: the accents of the theme, then darker and lighter ones.</summary>
    public SKColor ColorOf(int number)
    {
        number = Math.Max(0, number);
        var color = Colors[number % Colors.Count];
        return (number / Colors.Count % 4) switch
        {
            0 => color,
            1 => ThemeColors.Tint(color, -0.4),
            2 => ThemeColors.Tint(color, 0.4),
            _ => ThemeColors.Tint(color, -0.2),
        };
    }
}
