using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Layout.Shapes;

/// <summary>The form of a shape, for any size.</summary>
internal abstract record Outline
{
    public static readonly Outline Box = new PresetOutline("rect");
}

/// <summary>One of the ready-made forms of Office, by its DrawingML name such as "roundRect".</summary>
/// <param name="Adjust">Values that differ from the usual ones, such as "adj1" to 25000.</param>
internal sealed record PresetOutline(string Name, IReadOnlyDictionary<string, double>? Adjust = null) : Outline;

/// <summary>A form drawn point by point.</summary>
internal sealed record PathOutline(IReadOnlyList<OutlinePath> Paths) : Outline
{
    /// <summary>Where text goes, as parts of the shape from 0 to 1. The whole shape if there is none.</summary>
    public SKRect? TextArea { get; init; }
}

/// <param name="Width">The points count in a box of this size, which is stretched over the shape. 0 when it is as wide as the points reach.</param>
internal sealed record OutlinePath(IReadOnlyList<Step> Steps, float Width, float Height)
{
    public bool Filled { get; init; } = true;

    public bool Stroked { get; init; } = true;

    /// <summary>Above 0 for lighter and below 0 for darker than the fill, from -1 to 1.</summary>
    public float Tone { get; init; }
}

internal enum StepKind
{
    Move,
    Line,
    Curve,
    Close,
}

/// <param name="A">Where a line goes, or the first handle of a curve.</param>
/// <param name="C">Where a curve ends.</param>
internal readonly record struct Step(StepKind Kind, SKPoint A = default, SKPoint B = default, SKPoint C = default)
{
    public static Step Move(float x, float y) => new(StepKind.Move, new SKPoint(x, y));

    public static Step Line(float x, float y) => new(StepKind.Line, new SKPoint(x, y));

    public static Step Curve(SKPoint a, SKPoint b, SKPoint to) => new(StepKind.Curve, a, b, to);

    public static Step Close() => new(StepKind.Close);
}

/// <summary>What an area is filled with.</summary>
internal abstract record Paint;

internal sealed record SolidPaint(SKColor Color) : Paint;

internal enum GradientKind
{
    Linear,
    Circle,
    Rectangle,
}

/// <param name="Stops">From 0 to 1. For the round kinds 0 is the middle.</param>
internal sealed record GradientPaint(IReadOnlyList<GradientStop> Stops) : Paint
{
    public GradientKind Kind { get; init; }

    /// <summary>In degrees, clockwise: 0 goes from left to right, 90 from top to bottom.</summary>
    public float Angle { get; init; }

    /// <summary>The angle is that of a square and is stretched with the shape.</summary>
    public bool Scaled { get; init; }

    /// <summary>The middle of the round kinds, as parts of the shape.</summary>
    public SKPoint Middle { get; init; } = new(0.5f, 0.5f);
}

internal readonly record struct GradientStop(float At, SKColor Color);

/// <param name="Crop">Parts to cut off at the left, top, right and bottom, from 0 to 1; below 0 leaves room.</param>
internal sealed record PicturePaint(byte[] Bytes, SKRect Crop = default) : Paint
{
    /// <summary>Repeated at its own size instead of stretched over the area.</summary>
    public bool Tile { get; init; }

    /// <summary>For tiles: 1 for the picture's own size.</summary>
    public float ScaleX { get; init; } = 1;

    public float ScaleY { get; init; } = 1;

    /// <summary>For tiles, in points from the corner given by <see cref="AlignX"/> and <see cref="AlignY"/>.</summary>
    public float OffsetX { get; init; }

    public float OffsetY { get; init; }

    /// <summary>For tiles: 0 for left, 0.5 for the middle and 1 for right.</summary>
    public float AlignX { get; init; }

    public float AlignY { get; init; }

    /// <summary>For tiles: every other one is a mirror image.</summary>
    public bool MirrorX { get; init; }

    public bool MirrorY { get; init; }

    /// <summary>Room left free around a stretched picture, as parts of the shape: left, top, right and bottom.</summary>
    public SKRect Inset { get; init; }

    public float Opacity { get; init; } = 1;
}

/// <param name="Name">The DrawingML name, such as "pct20" or "ltUpDiag".</param>
internal sealed record PatternPaint(string Name, SKColor Fore, SKColor Back) : Paint;

internal enum ArrowKind
{
    None,
    Triangle,
    Stealth,
    Diamond,
    Oval,
    Open,
}

/// <param name="Width">2, 3 or 5 times the line for small, medium and large.</param>
/// <param name="Length">The same.</param>
internal sealed record Arrow(ArrowKind Kind, float Width = 3, float Length = 3);

/// <summary>How a line looks.</summary>
/// <param name="Width">In points.</param>
internal sealed record Pen(float Width, SKColor Color)
{
    /// <summary>Lengths of line and gap, in line widths, round and square ends included in the line. Empty for a full line.</summary>
    public IReadOnlyList<float> Dashes { get; init; } = [];

    /// <summary>Used instead of the colour when there is one.</summary>
    public GradientPaint? Gradient { get; init; }

    public SKStrokeCap Cap { get; init; }

    public SKStrokeJoin Join { get; init; } = SKStrokeJoin.Round;

    public Arrow? Start { get; init; }

    public Arrow? End { get; init; }
}

/// <param name="X">How far it is moved, in points.</param>
internal sealed record Shadow(SKColor Color, float X, float Y, float Blur);
