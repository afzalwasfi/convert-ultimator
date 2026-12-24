using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Layout.Charts;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Sheets;

/// <param name="Source">The chart as Excel wrote it, so a writer can keep it.</param>
internal sealed record ChartItem(Anchor Anchor, Chart Chart, byte[]? Source = null) : SheetItem(Anchor)
{
    public override void Draw(DrawnPage page, SKRect area) => Chart.Draw(page, area);
}

/// <summary>Several things that move as one.</summary>
/// <param name="Parts">Each with its place, as parts of 1 of the whole.</param>
internal sealed record GroupItem(Anchor Anchor, IReadOnlyList<(SheetItem Item, SKRect Place)> Parts) : SheetItem(Anchor)
{
    public override void Draw(DrawnPage page, SKRect area)
    {
        foreach (var (item, place) in Parts)
        {
            item.DrawTurned(page, new SKRect(area.Left + (place.Left * area.Width), area.Top + (place.Top * area.Height), area.Left + (place.Right * area.Width), area.Top + (place.Bottom * area.Height)));
        }
    }
}

internal sealed record ShapeText(IReadOnlyList<Piece> Pieces, Setting Setting, Look End);

/// <summary>A box, line or other simple shape, with words in it.</summary>
internal sealed record ShapeItem(Anchor Anchor, string Kind) : SheetItem(Anchor)
{
    public SKColor? Fill { get; init; }

    public SKColor? Line { get; init; }

    public float Thick { get; init; } = 0.75f;

    public float[]? Dashes { get; init; }

    public bool FlipAcross { get; init; }

    public bool FlipDown { get; init; }

    public bool StartArrow { get; init; }

    public bool EndArrow { get; init; }

    public IReadOnlyList<ShapeText> Text { get; init; } = [];

    /// <summary>Room between the edge and the words: left, top, right, bottom.</summary>
    public SKRect Inside { get; init; } = new(7.2f, 3.6f, 7.2f, 3.6f);

    public Upright Upright { get; init; } = Upright.Top;

    public override void Draw(DrawnPage page, SKRect area)
    {
        var (fill, line, kind, thick, dashes, flipX, flipY) = (Fill, Line, Kind, Thick, Dashes, FlipAcross, FlipDown);
        if (kind is "line" or "straightConnector1" || kind.Contains("Connector", StringComparison.Ordinal))
        {
            var (x1, x2) = flipX ? (area.Right, area.Left) : (area.Left, area.Right);
            var (y1, y2) = flipY ? (area.Bottom, area.Top) : (area.Top, area.Bottom);
            if (line is { } ink)
            {
                page.Line(x1, y1, x2, y2, thick, ink, dashes);
                if (EndArrow)
                {
                    Arrow(page, x1, y1, x2, y2, ink);
                }

                if (StartArrow)
                {
                    Arrow(page, x2, y2, x1, y1, ink);
                }
            }

            return;
        }

        if (fill is not null || line is not null)
        {
            page.Add(canvas =>
            {
                using var path = Outline(kind, area, flipX, flipY);
                if (fill is { } color)
                {
                    using var paint = new SKPaint { Color = color, IsAntialias = true };
                    canvas.DrawPath(path, paint);
                }

                if (line is { } edge)
                {
                    using var effect = dashes is null ? null : SKPathEffect.CreateDash(dashes, 0);
                    using var paint = new SKPaint { Color = edge, IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = thick, PathEffect = effect };
                    canvas.DrawPath(path, paint);
                }
            });
        }

        Words(page, area);
    }

    private void Words(DrawnPage page, SKRect area)
    {
        if (Text.Count == 0)
        {
            return;
        }

        var room = new SKRect(area.Left + Inside.Left, area.Top + Inside.Top, area.Right - Inside.Right, area.Bottom - Inside.Bottom);
        var lines = Text.SelectMany(t => new SetText(t.Pieces, t.Setting, t.End).Lines(Math.Max(1, room.Width))).ToList();
        var height = lines.Sum(l => l.Height);
        var y = Upright switch
        {
            Upright.Center => room.MidY - (height / 2),
            Upright.Bottom => room.Bottom - height,
            _ => room.Top,
        };
        foreach (var line in lines)
        {
            line.Draw(page, room.Left, y);
            y += line.Height;
        }
    }

    private static void Arrow(DrawnPage page, float x1, float y1, float x2, float y2, SKColor color)
    {
        var length = MathF.Sqrt(((x2 - x1) * (x2 - x1)) + ((y2 - y1) * (y2 - y1)));
        if (length < 1)
        {
            return;
        }

        var (dx, dy) = ((x2 - x1) / length * 6, (y2 - y1) / length * 6);
        page.Add(canvas =>
        {
            using var made = new SKPathBuilder();
            made.MoveTo(x2, y2);
            made.LineTo(x2 - dx - (dy / 2), y2 - dy + (dx / 2));
            made.LineTo(x2 - dx + (dy / 2), y2 - dy - (dx / 2));
            made.Close();
            using var path = made.Detach();
            using var paint = new SKPaint { Color = color, IsAntialias = true };
            canvas.DrawPath(path, paint);
        });
    }

    private static SKPath Outline(string kind, SKRect a, bool flipX, bool flipY)
    {
        using var made = new SKPathBuilder();
        switch (kind)
        {
            case "ellipse" or "flowChartConnector":
                made.AddOval(a);
                break;
            case "roundRect" or "flowChartAlternateProcess" or "flowChartTerminator":
                var round = Math.Min(a.Width, a.Height) * (kind == "flowChartTerminator" ? 0.5f : 0.1667f);
                made.AddRoundRect(a, round, round);
                break;
            case "triangle" or "flowChartExtract": Lines((0.5f, 0), (1, 1), (0, 1)); break;
            case "rtTriangle": Lines((0, 0), (1, 1), (0, 1)); break;
            case "diamond" or "flowChartDecision": Lines((0.5f, 0), (1, 0.5f), (0.5f, 1), (0, 0.5f)); break;
            case "parallelogram" or "flowChartInputOutput": Lines((0.2f, 0), (1, 0), (0.8f, 1), (0, 1)); break;
            case "hexagon": Lines((0.2f, 0), (0.8f, 0), (1, 0.5f), (0.8f, 1), (0.2f, 1), (0, 0.5f)); break;
            case "pentagon": Lines((0.5f, 0), (1, 0.38f), (0.81f, 1), (0.19f, 1), (0, 0.38f)); break;
            case "homePlate": Lines((0, 0), (0.75f, 0), (1, 0.5f), (0.75f, 1), (0, 1)); break;
            case "chevron": Lines((0, 0), (0.75f, 0), (1, 0.5f), (0.75f, 1), (0, 1), (0.25f, 0.5f)); break;
            case "rightArrow": Lines((0, 0.25f), (0.7f, 0.25f), (0.7f, 0), (1, 0.5f), (0.7f, 1), (0.7f, 0.75f), (0, 0.75f)); break;
            case "leftArrow": Lines((1, 0.25f), (0.3f, 0.25f), (0.3f, 0), (0, 0.5f), (0.3f, 1), (0.3f, 0.75f), (1, 0.75f)); break;
            case "downArrow": Lines((0.25f, 0), (0.75f, 0), (0.75f, 0.7f), (1, 0.7f), (0.5f, 1), (0, 0.7f), (0.25f, 0.7f)); break;
            case "upArrow": Lines((0.25f, 1), (0.75f, 1), (0.75f, 0.3f), (1, 0.3f), (0.5f, 0), (0, 0.3f), (0.25f, 0.3f)); break;
            case "star5": Lines([.. Enumerable.Range(0, 10).Select(i => (0.5f + (MathF.Sin(i * MathF.PI / 5) * (i % 2 == 0 ? 0.5f : 0.2f)), 0.5f - (MathF.Cos(i * MathF.PI / 5) * (i % 2 == 0 ? 0.5f : 0.2f))))]); break;
            default:
                made.AddRect(a);
                break;
        }

        return made.Detach();

        void Lines(params (float X, float Y)[] points)
        {
            for (var i = 0; i < points.Length; i++)
            {
                var x = a.Left + ((flipX ? 1 - points[i].X : points[i].X) * a.Width);
                var y = a.Top + ((flipY ? 1 - points[i].Y : points[i].Y) * a.Height);
                if (i == 0)
                {
                    made.MoveTo(x, y);
                }
                else
                {
                    made.LineTo(x, y);
                }
            }

            made.Close();
        }
    }
}
