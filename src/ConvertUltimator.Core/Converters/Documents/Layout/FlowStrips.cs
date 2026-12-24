using ConvertUltimator.Core.Converters.Documents.Layout.Shapes;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Layout;

/// <summary>A part of a page that is never cut: a line of text, a table row, or the room between two paragraphs.</summary>
/// <param name="Draw">Gets the left edge of the area and the top of the strip.</param>
/// <param name="Room">Only empty room, which is left out at the top of a page.</param>
internal sealed record Strip(float Height, Action<DrawnPage, float, float> Draw, bool Room = false, IReadOnlyList<NotePiece>? Notes = null)
{
    public static Strip Space(float height) => new(height, (_, _, _) => { }, Room: true);

    public static float Total(IEnumerable<Strip> strips) => strips.Sum(s => s.Height);

    public static void DrawAll(IEnumerable<Strip> strips, DrawnPage page, float x, float y)
    {
        foreach (var strip in strips)
        {
            strip.Draw(page, x, y);
            y += strip.Height;
        }
    }
}

/// <summary>An area that text has to go around.</summary>
internal readonly record struct Obstacle(SKRect Area, bool FullWidth);

/// <summary>What a page number shows while a part is laid out.</summary>
internal readonly record struct PageNumbers(int Page, int Pages, NumberKind Kind)
{
    public string Text(PagePiece piece) => piece.Total ? Numbering.Text(Pages, piece.Kind ?? NumberKind.Decimal) : Numbering.Text(Page, piece.Kind ?? Kind);
}

internal static class Numbering
{
    public static string Text(int number, NumberKind kind) => kind switch
    {
        _ when number <= 0 => number.ToString(System.Globalization.CultureInfo.InvariantCulture),
        NumberKind.LowerRoman => Roman(number).ToLowerInvariant(),
        NumberKind.UpperRoman => Roman(number),
        NumberKind.LowerLetter => Letters(number, 'a'),
        NumberKind.UpperLetter => Letters(number, 'A'),
        _ => number.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    /// <summary>a to z, then aa, bb and so on, as Word counts.</summary>
    private static string Letters(int number, char first) => new((char)(first + ((number - 1) % 26)), Math.Min(20, ((number - 1) / 26) + 1));

    private static string Roman(int number)
    {
        if (number > 4999)
        {
            return number.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        (int Value, string Sign)[] signs = [(1000, "M"), (900, "CM"), (500, "D"), (400, "CD"), (100, "C"), (90, "XC"), (50, "L"), (40, "XL"), (10, "X"), (9, "IX"), (5, "V"), (4, "IV"), (1, "I")];
        var text = new System.Text.StringBuilder();
        foreach (var (value, sign) in signs)
        {
            for (; number >= value; number -= value)
            {
                text.Append(sign);
            }
        }

        return text.ToString();
    }
}

/// <summary>Lays out parts that don't know about pages: table cells, text boxes, headers and notes. Pages use the same pieces for everything else.</summary>
internal sealed class FlowStrips(PageNumbers numbers, float tallest, CancellationToken ct)
{
    private const int MostNested = 12;
    private const float LeastBeside = 40;

    private readonly Dictionary<byte[], Drawing?> _drawings = [];
    private readonly Dictionary<(object Table, int Width), (TablePlan Plan, PageNumbers? For)> _plans = [];
    private int _numbersShown;

    public PageNumbers Numbers { get; set; } = numbers;

    /// <summary>The highest a picture can be.</summary>
    public float Tallest { get; set; } = tallest;

    public bool UsedTotal { get; private set; }

    /// <summary>See <see cref="Flow.LargerGap"/>.</summary>
    public bool LargerGap { get; init; }

    public List<Strip> Lay(IReadOnlyList<FlowBlock> blocks, float width, int depth = 0)
    {
        ct.ThrowIfCancellationRequested();
        var strips = new List<Strip>();
        if (depth > MostNested)
        {
            return strips;
        }

        var obstacles = new List<Obstacle>();
        var y = 0f;
        for (var i = 0; i < blocks.Count; i++)
        {
            var before = strips.Count;
            switch (blocks[i])
            {
                case FlowParagraph paragraph:
                    var (previous, next) = (i > 0 ? blocks[i - 1] as FlowParagraph : null, i + 1 < blocks.Count ? blocks[i + 1] as FlowParagraph : null);
                    AddParagraph(strips, paragraph, previous, next, width, y, obstacles, depth);
                    break;
                case FlowTable table:
                    strips.AddRange(Plan(table, width, depth).Strips());
                    break;
            }

            y += strips.Skip(before).Sum(s => s.Height);
        }

        // Something that stands beside the text can reach further down than the text does.
        var reach = obstacles.Count == 0 ? 0 : obstacles.Max(o => o.Area.Bottom);
        if (reach > y)
        {
            strips.Add(new Strip(reach - y, (_, _, _) => { }));
        }

        return strips;
    }

    public TablePlan Plan(FlowTable table, float width, int depth)
    {
        var key = ((object)table, (int)(width * 20));
        if (_plans.TryGetValue(key, out var known) && (known.For is null || known.For == Numbers))
        {
            // The table around this one shows the number too.
            _numbersShown += known.For is null ? 0 : 1;
            return known.Plan;
        }

        // A table with page numbers in it looks different on every page.
        var before = _numbersShown;
        var plan = new TablePlan(this, table, width, depth);
        _plans[key] = (plan, _numbersShown > before ? Numbers : null);
        return plan;
    }

    private void AddParagraph(List<Strip> strips, FlowParagraph paragraph, FlowParagraph? previous, FlowParagraph? next, float width, float y, List<Obstacle> obstacles, int depth)
    {
        var gap = Before(paragraph, previous);
        if (gap > 0)
        {
            var joined = previous is null ? null : new ParagraphFrame(previous, null, paragraph, width);
            strips.Add(joined is { JoinsBelow: true } ? new Strip(gap, (page, x, top) => joined.Draw(page, x, top, gap, first: false, last: false), Room: true) : Strip.Space(gap));
            y += gap;
        }

        var text = Prepare(paragraph, width, depth);
        var top = y;
        var floats = text.Marks.Select(m => m.Tag).OfType<FloatPiece>().Select(f => (Float: f, Laid: LayFloat(f, width, depth))).ToList();
        var placed = new List<(FloatPiece Float, SKRect Area, Action<DrawnPage, SKRect> Draw)>();
        foreach (var (piece, laid) in floats)
        {
            var area = Place(piece, laid.Size, new SKRect(0, 0, width, Tallest), new SKRect(0, 0, width, Tallest), new SKRect(0, 0, width, Tallest), top);
            placed.Add((piece, area, laid.Draw));
            if (piece.Wrap != Wrap.None)
            {
                obstacles.Add(new Obstacle(Around(area, piece.Away), piece.Wrap == Wrap.Above));
            }
        }

        var frame = new ParagraphFrame(paragraph, previous, next, width);
        var at = 0;
        var first = true;
        while (true)
        {
            var (line, skip) = NextLine(text, at, width, 0, y, obstacles);
            if (skip > 0)
            {
                strips.Add(new Strip(skip, (_, _, _) => { }));
                y += skip;
            }

            var isFirst = first;
            var topOfLine = y;
            var above = isFirst ? frame.Above : 0;
            var below = line.Last ? frame.Below : 0;
            var notes = Notes(text, line);
            strips.Add(new Strip(
                above + line.Height + below,
                (page, x, lineTop) =>
                {
                    if (isFirst)
                    {
                        foreach (var (piece, area, draw) in placed)
                        {
                            draw(page, SKRect.Create(area.Left + x, area.Top - topOfLine + lineTop, area.Width, area.Height));
                        }

                        Name(page, paragraph, x, lineTop);
                    }

                    frame.Draw(page, x, lineTop, above + line.Height + below, isFirst, line.Last);
                    line.Draw(page, x, lineTop + above);
                },
                Notes: notes));
            y += above + line.Height + below;
            first = false;
            if (line.Last)
            {
                break;
            }

            at = line.End;
        }

        var after = After(paragraph, next);
        if (after > 0)
        {
            strips.Add(frame.JoinsBelow ? new Strip(after, (page, x, top) => frame.Draw(page, x, top, after, first: false, last: false), Room: true) : Strip.Space(after));
        }
    }

    public static void Name(DrawnPage page, FlowParagraph paragraph, float x, float y)
    {
        foreach (var name in paragraph.Names)
        {
            page.Name(name, x, y);
        }
    }

    public float Before(FlowParagraph paragraph, FlowParagraph? previous) =>
        paragraph.Snug && previous is not null && previous.Style == paragraph.Style ? 0
        : LargerGap && previous is not null ? Math.Max(0, paragraph.Before - After(previous, paragraph))
        : paragraph.Before;

    public static float After(FlowParagraph paragraph, FlowParagraph? next) =>
        paragraph.Snug && next is not null && next.Style == paragraph.Style ? 0 : paragraph.After;

    public static IReadOnlyList<NotePiece>? Notes(SetText text, SetLine line)
    {
        if (text.Marks.Count == 0)
        {
            return null;
        }

        var notes = text.Marks.Where(m => m.At >= line.Start && (m.At < line.End || line.Last)).Select(m => m.Tag).OfType<NotePiece>().Where(n => !n.AtEnd).ToList();
        return notes.Count == 0 ? null : notes;
    }

    /// <summary>The next line, beside or below whatever stands in its way.</summary>
    public static (SetLine Line, float Skip) NextLine(SetText text, int at, float width, float left, float y, IReadOnlyList<Obstacle> obstacles)
    {
        var line = text.Next(at, width);
        if (obstacles.Count == 0)
        {
            return (line, 0);
        }

        var top = y;
        for (var tries = 0; tries < 200; tries++)
        {
            float from = 0, to = width;
            var bottom = float.MaxValue;
            foreach (var o in obstacles)
            {
                if (o.Area.Bottom <= top + 0.5f || o.Area.Top >= top + line.Height - 0.5f || (!o.FullWidth && (o.Area.Right <= left || o.Area.Left >= left + width)))
                {
                    continue;
                }

                bottom = Math.Min(bottom, o.Area.Bottom);
                if (o.FullWidth)
                {
                    to = from;
                }
                else if (o.Area.Left - left - from >= to - (o.Area.Right - left))
                {
                    to = Math.Min(to, o.Area.Left - left);
                }
                else
                {
                    from = Math.Max(from, o.Area.Right - left);
                }
            }

            if (bottom == float.MaxValue)
            {
                return (line, top - y);
            }

            if (to - from >= Math.Min(LeastBeside, width / 2))
            {
                // Without anything on a side, a line may begin or end outside the margin.
                return (text.Next(at, width, from > 0 ? from : float.MinValue, to < width ? to : float.MaxValue), top - y);
            }

            top = bottom;
        }

        return (line, top - y);
    }

    /// <summary>Turns everything that stands in the text into letters, boxes and marks.</summary>
    public SetText Prepare(FlowParagraph paragraph, float width, int depth = 0)
    {
        var pieces = new List<Piece>(paragraph.Pieces.Count + 2);
        if (paragraph.List is { Text.Length: > 0 } list)
        {
            pieces.Add(new TextPiece(list.Text, list.Look));
            if (list.Follow != ListFollow.Nothing)
            {
                pieces.Add(list.Follow == ListFollow.Tab ? new TabPiece(list.Look) : new TextPiece(" ", list.Look));
            }
        }

        var room = Math.Max(10, width - paragraph.Setting.Left - paragraph.Setting.Right);
        foreach (var piece in paragraph.Pieces)
        {
            switch (piece)
            {
                case PagePiece number:
                    UsedTotal |= number.Total;
                    _numbersShown++;
                    pieces.Add(new TextPiece(Numbers.Text(number), number.Look));
                    break;
                case NotePiece note:
                    pieces.Add(new MarkPiece(note));
                    pieces.Add(new TextPiece(note.Mark, note.Look));
                    break;
                case FloatPiece { InLine: true } box:
                    if (depth < MostNested)
                    {
                        var (size, draw) = LayFloat(box, room, depth);
                        pieces.Add(new BoxPiece(size.Width, size.Height, 0, (page, x, y) => draw(page, SKRect.Create(x, y, size.Width, size.Height))));
                    }

                    break;
                case FloatPiece:
                    pieces.Add(new MarkPiece(piece));
                    break;
                case PicturePiece picture:
                    pieces.Add(Box(picture, room));
                    break;
                case NewPagePiece or NewColumnPiece:
                    break;
                default:
                    pieces.Add(piece);
                    break;
            }
        }

        var setting = paragraph.Setting;
        if (paragraph.List is { Text.Length: > 0, Side: Side.Center or Side.Right } mark)
        {
            // Such a number ends where others start, or has its middle there.
            var wide = new SetText([new TextPiece(mark.Text, mark.Look)], Setting.Default).Lines(10_000)[0].Width;
            setting = setting with { First = setting.First - (mark.Side == Side.Right ? wide : wide / 2) };
        }

        return new SetText(pieces, setting, paragraph.End);
    }

    private BoxPiece Box(PicturePiece picture, float room)
    {
        var (width, height) = (Math.Max(0.1f, picture.Width), Math.Max(0.1f, picture.Height));
        var scale = Math.Min(1, Math.Min(room / width, Tallest / height));
        return new BoxPiece(width * scale, height * scale, 0, (page, x, y) => DrawPicture(page, picture, SKRect.Create(x, y, width * scale, height * scale)));
    }

    public void DrawPicture(DrawnPage page, PicturePiece picture, SKRect area)
    {
        if (!_drawings.TryGetValue(picture.Bytes, out var drawing))
        {
            _drawings[picture.Bytes] = drawing = Drawing.Load(picture.Bytes);
        }

        if (drawing is null)
        {
            // Say what was there instead of leaving a hole.
            page.Line(area.Left, area.Top, area.Right, area.Top, 0.5f, SKColors.LightGray);
            page.Line(area.Left, area.Bottom, area.Right, area.Bottom, 0.5f, SKColors.LightGray);
            if (picture.Alt.Length > 0 && area.Width > 30)
            {
                var line = new SetText([new TextPiece(picture.Alt, new Look { Size = 8, Color = SKColors.Gray })], Setting.Default).Next(0, area.Width - 4);
                if (line.Height < area.Height)
                {
                    line.Draw(page, area.Left + 2, area.Top + 2);
                }
            }

            return;
        }

        var turned = picture.Turn % 360 != 0;
        if (turned)
        {
            page.Save(SKMatrix.CreateRotationDegrees(picture.Turn, area.MidX, area.MidY));
        }

        var crop = picture.Crop;
        if (crop != default && crop.Left + crop.Right < 0.99f && crop.Top + crop.Bottom < 0.99f)
        {
            var (fullWidth, fullHeight) = (area.Width / (1 - crop.Left - crop.Right), area.Height / (1 - crop.Top - crop.Bottom));
            page.Clip(area);
            drawing.Draw(page, SKRect.Create(area.Left - (crop.Left * fullWidth), area.Top - (crop.Top * fullHeight), fullWidth, fullHeight));
            page.Restore();
        }
        else
        {
            drawing.Draw(page, area);
        }

        if (turned)
        {
            page.Restore();
        }

        if (picture.Link is { } link)
        {
            page.Link(area, link);
        }
    }

    /// <summary>How large a floating box is, and how to draw it once its place is known.</summary>
    public (SKSize Size, Action<DrawnPage, SKRect> Draw) LayFloat(FloatPiece piece, float room, int depth)
    {
        var width = piece.Width > 0 ? piece.Width : room;
        var height = piece.Height;
        var pad = piece.Padding;
        var inside = piece.Blocks.Count == 0 ? [] : Lay(piece.Blocks, Math.Max(5, width - pad.Left - pad.Right), depth + 1);
        var tall = Strip.Total(inside);
        if (piece.Grows || height <= 0)
        {
            height = Math.Max(piece.Grows ? 0 : height, tall + pad.Top + pad.Bottom);
        }

        var parts = depth >= MostNested ? [] : piece.Parts.Select(p => (Part: p, Laid: LayFloat(p, width, depth + 1))).ToList();
        return (new SKSize(width, height), (page, area) =>
        {
            var turned = piece.Turn % 360 != 0;
            if (turned)
            {
                page.Save(SKMatrix.CreateRotationDegrees(piece.Turn, area.MidX, area.MidY));
            }

            var isForm = piece.Preset is not null || piece.Drawn is not null;
            if (isForm)
            {
                DrawForm(page, area, piece);
            }
            else if (piece.Fill is { } fill)
            {
                page.Fill(area, fill);
            }

            piece.Shape?.Invoke(page, area);
            if (piece.Picture is { } picture && piece.Shape is null)
            {
                DrawPicture(page, picture, area);
            }

            if (piece.Line is { Width: > 0 } line && !isForm)
            {
                ParagraphFrame.Box(page, area, Edges.All(line));
            }

            foreach (var (part, laid) in parts)
            {
                laid.Draw(page, SKRect.Create(area.Left + part.X, area.Top + part.Y, laid.Size.Width, laid.Size.Height));
            }

            var spare = area.Height - pad.Top - pad.Bottom - tall;
            var top = area.Top + pad.Top + (piece.TextAt == Side.Center ? Math.Max(0, spare / 2) : piece.TextAt == Side.Right ? Math.Max(0, spare) : 0);
            Strip.DrawAll(inside, page, area.Left + pad.Left, top);
            if (turned)
            {
                page.Restore();
            }
        });
    }

    private static void DrawForm(DrawnPage page, SKRect area, FloatPiece piece)
    {
        var line = piece.Line is { Width: > 0 } edge
            ? new Pen(edge.Width, edge.Color) { Dashes = edge.Kind switch { EdgeKind.Dotted => [1, 1.5f], EdgeKind.Dashed => [4, 3], _ => [] } }
            : null;
        ShapePainter.Draw(page, area, (Outline?)piece.Drawn ?? new PresetOutline(piece.Preset!, piece.Adjust), piece.Fill is { } fill ? new SolidPaint(fill) : null, line, null, 0, piece.FlipX, piece.FlipY);
    }

    public static SKRect Around(SKRect area, SKRect away) => new(area.Left - away.Left, area.Top - away.Top, area.Right + away.Right, area.Bottom + away.Bottom);

    /// <param name="line">The top of the paragraph it belongs to.</param>
    public static SKRect Place(FloatPiece piece, SKSize size, SKRect page, SKRect margin, SKRect column, float line)
    {
        var across = piece.AcrossFrom switch { Reference.Page => page, Reference.Margin => margin, _ => column };
        var x = piece.Across switch
        {
            Side.Center => across.MidX - (size.Width / 2),
            Side.Right => across.Right - size.Width,
            null => across.Left + piece.X,
            _ => across.Left,
        };
        var down = piece.DownFrom switch { Reference.Page => page, Reference.Margin => margin, _ => new SKRect(0, line, 0, line) };
        var y = piece.Down switch
        {
            Side.Center => down.MidY - (size.Height / 2),
            Side.Right => down.Bottom - size.Height,
            null => down.Top + piece.Y,
            _ => down.Top,
        };
        return SKRect.Create(x, y, size.Width, size.Height);
    }
}

/// <summary>The lines around a paragraph and the colour behind it. Neighbours with the same frame share one.</summary>
internal sealed class ParagraphFrame
{
    private readonly FlowParagraph _paragraph;
    private readonly float _width;
    private readonly bool _joinsAbove;
    private readonly bool _joinsBelow;

    public ParagraphFrame(FlowParagraph paragraph, FlowParagraph? previous, FlowParagraph? next, float width)
    {
        _paragraph = paragraph;
        _width = width;
        _joinsAbove = Same(previous, paragraph);
        _joinsBelow = Same(paragraph, next);
        Above = _joinsAbove ? 0 : Room(paragraph.Border?.Top);
        Below = _joinsBelow ? 0 : Room(paragraph.Border?.Bottom);
        JoinsBelow = _joinsBelow && paragraph.Border is not null;
    }

    /// <summary>Extra height for the line above and its distance.</summary>
    public float Above { get; }

    public float Below { get; }

    /// <summary>The frame goes on in the next paragraph, and so over the room between them.</summary>
    public bool JoinsBelow { get; }

    public void Draw(DrawnPage page, float x, float y, float height, bool first, bool last)
    {
        if (_paragraph.Border is null && _paragraph.Shade is null)
        {
            return;
        }

        var hang = Math.Min(0, _paragraph.Setting.First);
        var border = _paragraph.Border ?? Edges.None;
        var (left, right) = (x + _paragraph.Setting.Left + (_paragraph.Setting.RightToLeft ? 0 : hang), x + _width - _paragraph.Setting.Right - (_paragraph.Setting.RightToLeft ? hang : 0));
        var area = new SKRect(left - Room(border.Left), y, right + Room(border.Right), y + height);
        if (_paragraph.Shade is { } shade)
        {
            page.Fill(area, shade);
        }

        Box(page, area, border with { Top = first && !_joinsAbove ? border.Top : Edge.None, Bottom = last && !_joinsBelow ? border.Bottom : Edge.None });
    }

    public static void Box(DrawnPage page, SKRect area, Edges edges)
    {
        Line(page, edges.Top, area.Left, area.Top, area.Right, area.Top);
        Line(page, edges.Bottom, area.Left, area.Bottom, area.Right, area.Bottom);
        Line(page, edges.Left, area.Left, area.Top, area.Left, area.Bottom);
        Line(page, edges.Right, area.Right, area.Top, area.Right, area.Bottom);
    }

    public static void Line(DrawnPage page, Edge edge, float x1, float y1, float x2, float y2)
    {
        if (edge.Width <= 0)
        {
            return;
        }

        if (edge.Kind == EdgeKind.Double)
        {
            var thin = Math.Max(0.25f, edge.Width / 3);
            var (dx, dy) = x1 == x2 ? (thin, 0f) : (0f, thin);
            page.Line(x1 - dx, y1 - dy, x2 - dx, y2 - dy, thin, edge.Color);
            page.Line(x1 + dx, y1 + dy, x2 + dx, y2 + dy, thin, edge.Color);
            return;
        }

        float[]? dashes = edge.Kind switch
        {
            EdgeKind.Dotted => [edge.Width, edge.Width * 1.5f],
            EdgeKind.Dashed => [Math.Max(3, edge.Width * 4), Math.Max(2, edge.Width * 2)],
            _ => null,
        };

        // Corners meet when each line reaches half its width further.
        var reach = dashes is null ? edge.Width / 2 : 0;
        var (rx, ry) = x1 == x2 ? (0f, reach) : (reach, 0f);
        page.Line(x1 - rx, y1 - ry, x2 + rx, y2 + ry, edge.Width, edge.Color, dashes);
    }

    private static float Room(Edge? edge) => edge is { Width: > 0 } ? edge.Width + edge.Space : 0;

    private static bool Same(FlowParagraph? a, FlowParagraph? b) =>
        a is not null && b is not null && (a.Border is not null || a.Shade is not null) && a.Border == b.Border && a.Shade == b.Shade
        && a.Setting.Left + Math.Min(0, a.Setting.First) == b.Setting.Left + Math.Min(0, b.Setting.First) && a.Setting.Right == b.Setting.Right;
}
