using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Layout.Charts;
using ConvertUltimator.Core.Converters.Documents.Layout.Shapes;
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

/// <summary>A box, line or other shape, with words in it.</summary>
internal sealed record ShapeItem(Anchor Anchor, Outline Form) : SheetItem(Anchor)
{
    public Paint? Fill { get; init; }

    public Pen? Line { get; init; }

    public Shadow? Shadow { get; init; }

    public bool FlipAcross { get; init; }

    public bool FlipDown { get; init; }

    public IReadOnlyList<ShapeText> Text { get; init; } = [];

    /// <summary>Room between the edge and the words: left, top, right, bottom.</summary>
    public SKRect Inside { get; init; } = new(7.2f, 3.6f, 7.2f, 3.6f);

    public Upright Upright { get; init; } = Upright.Top;

    public override void Draw(DrawnPage page, SKRect area)
    {
        ShapePainter.Draw(page, area, Form, Fill, Line, Shadow, 0, FlipAcross, FlipDown);
        if (Text.Count == 0)
        {
            return;
        }

        var free = ShapePainter.TextArea(Form, area);
        var room = new SKRect(free.Left + Inside.Left, free.Top + Inside.Top, free.Right - Inside.Right, free.Bottom - Inside.Bottom);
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
}
