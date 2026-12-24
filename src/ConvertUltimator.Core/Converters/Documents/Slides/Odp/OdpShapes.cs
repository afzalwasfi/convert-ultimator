using System.Text;
using System.Xml.Linq;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Layout.Shapes;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Slides.Odp;

/// <summary>Writes what is on a slide or a master page.</summary>
/// <param name="names">Those of all slides, for links between them.</param>
/// <param name="number">What the slide shows as its number, or null when that can't be a field.</param>
/// <param name="shared">For a master page, which doesn't belong to one slide.</param>
internal sealed class OdpShapes
{
    private const int MostItems = 50_000;

    private readonly StyleShelf _styles;
    private readonly SlideMedia _media;
    private readonly OdpPaints _paints;
    private readonly OdpTexts _texts;
    private readonly IReadOnlyList<string> _names;
    private readonly int? _number;
    private readonly bool _shared;
    private readonly HashSet<SlideRole> _taken = [];
    private int _count;

    public OdpShapes(StyleShelf styles, StyleShelf common, SlideMedia media, IReadOnlyList<string> names, string? language, int? number, bool shared)
    {
        (_styles, _media, _names, _number, _shared) = (styles, media, names, number, shared);
        _paints = new OdpPaints(common, media);
        _texts = new OdpTexts(styles, language, Address);
    }

    public static XAttribute?[] Link(string target) => [Out.At("xlink:href", target), Out.At("xlink:type", "simple"), Out.At("xlink:show", "embed"), Out.At("xlink:actuate", "onLoad")];

    private string? Address(string link) => SlideParts.Slide(link, _names.Count) is { } slide ? "#" + _names[slide - 1] : SlideParts.Web(link);

    public List<XElement> Items(IReadOnlyList<SlideItem> items, CancellationToken ct)
    {
        var written = new List<XElement>();
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            if (_count++ > MostItems)
            {
                break;
            }

            if (Item(item, ct) is not { } element)
            {
                continue;
            }

            // Links to the web go around a shape, those to a slide are something that happens on a click.
            if (item.Link is { } link && SlideParts.Slide(link, _names.Count) is null && SlideParts.Web(link) is { } address)
            {
                element = Out.E("draw:a", Out.At("xlink:href", address), Out.At("xlink:type", "simple"), element);
            }

            written.Add(element);
        }

        return written;
    }

    private XElement? Item(SlideItem item, CancellationToken ct)
    {
        switch (item)
        {
            case SlideShape shape:
                return Shape(shape);
            case SlidePicture picture when _media.Add(picture.Bytes) is not null:
                return Picture(picture);
            case SlidePicture picture:
                return Shape(SlideParts.Missing(picture, picture.Alt ?? string.Empty));
            case SlideChart { Draw: { } draw, Place: { Width: > 0, Height: > 0 } } chart:
                return Frame(chart, _media.Drawn(chart.Place.Size, draw), Graphic(null, null, null), SlideParts.Describe(chart));
            case SlideChart chart:
                return Shape(SlideParts.Missing(chart, chart.Title));
            case SlideTable { Rows.Count: > 0, Columns.Count: > 0 } table:
                return Table(table);
            case SlideGroup group:
                // Groups can't be turned in these files, so what is in them is.
                var inside = Items(group.Turn != 0 || group.FlipX || group.FlipY ? [.. DeckPages.Flat([group with { Link = null }])] : group.Items, ct);
                return inside.Count == 0 ? null : Out.E("draw:g", Name(group), Layer(), About(group, group.Alt), inside);
            default:
                return null;
        }
    }

    private static XAttribute? Name(SlideItem item) => string.IsNullOrWhiteSpace(item.Name) ? null : Out.At("draw:name", SlideParts.Line(item.Name));

    private XAttribute? Layer() => Out.At("draw:layer", _shared ? "backgroundobjects" : "layout");

    /// <summary>The description, and where a click leads.</summary>
    private object?[] About(SlideItem item, string? alt) =>
    [
        string.IsNullOrWhiteSpace(alt) ? null : Out.E("svg:desc", SlideParts.Line(alt)),
        SlideParts.Slide(item.Link, _names.Count) is not { } slide ? null : Out.E("office:event-listeners", Out.E("presentation:event-listener",
            new XAttribute(XName.Get("event-name", "urn:oasis:names:tc:opendocument:xmlns:script:1.0"), "dom:click"), Out.At("presentation:action", "show"), Out.At("xlink:href", "#" + _names[slide - 1]), Out.At("xlink:type", "simple"))),
    ];

    /// <param name="turn">In degrees, clockwise.</param>
    private static XAttribute?[] Place(SKRect place, float turn)
    {
        var (w, h) = (Math.Max(0, place.Width), Math.Max(0, place.Height));
        if (turn % 360 == 0)
        {
            return [Out.At("svg:width", Out.Points(w)), Out.At("svg:height", Out.Points(h)), Out.At("svg:x", Out.Points(place.Left)), Out.At("svg:y", Out.Points(place.Top))];
        }

        // Turned around the top left corner, then moved so that the middle is where it was.
        var angle = turn * Math.PI / 180;
        var (sin, cos) = Math.SinCos(angle);
        var (x, y) = (place.MidX - ((w / 2 * cos) - (h / 2 * sin)), place.MidY - ((w / 2 * sin) + (h / 2 * cos)));
        return [Out.At("svg:width", Out.Points(w)), Out.At("svg:height", Out.Points(h)), Out.At("draw:transform", $"rotate ({Out.Number(-angle)}) translate ({Out.Points(x)} {Out.Points(y)})")];
    }

    private XElement Graphic(Paint? fill, Pen? line, Shadow? shadow, params object?[] more) =>
        Out.E("style:graphic-properties", _paints.Line(line), _paints.Fill(fill), OdpPaints.Shadow(shadow), more);

    private XElement Shape(SlideShape shape)
    {
        var form = Form.Of(shape.Outline, shape.Place.Width, shape.Place.Height);
        var preset = (shape.Outline as PresetOutline)?.Name;
        if (shape.Text is null && form.Paths.Count > 0 && (preset is "line" or "lineInv" or "straightConnector1" || preset?.Contains("Connector", StringComparison.Ordinal) == true || (shape.Line is { } pen && (pen.Start ?? pen.End) is not null && form.Paths.All(p => !p.Filled || !p.Steps.Any(s => s.Kind == StepKind.Close)))))
        {
            return Way(shape, form);
        }

        var holder = _shared || shape.Text is null || preset != "rect" ? null : shape.Role switch
        {
            SlideRole.Title when _taken.Add(SlideRole.Title) => "title",
            SlideRole.Subtitle when _taken.Add(SlideRole.Body) => "subtitle",
            SlideRole.Body when _taken.Add(SlideRole.Body) => "outline",
            _ => null,
        };
        var box = Graphic(shape.Fill, shape.Line, shape.Shadow, Box(shape.Text, holder is not null, shape.Place.Height));
        var way = shape.Text is null ? null : Out.E("style:paragraph-properties", Out.At("style:writing-mode", ((shape.Text.Turn % 360) + 360) % 360 == 90 ? "tb-rl" : "lr-tb"), Spacing(shape.Text));
        var text = _texts.Write(shape.Text, _shared || shape.Role == SlideRole.Number ? _number : null, _shared ? "<number>" : null);
        if (holder is not null)
        {
            // Text in a shape that is upside down is upside down too.
            return Out.E("draw:frame", Name(shape), Out.At("presentation:style-name", _styles.Style("presentation", "pr", box, way)), Layer(), Place(shape.Place, shape.Turn + (shape.FlipY ? 180 : 0)), Out.At("presentation:class", holder), Out.At("presentation:user-transformed", "true"),
                Out.E("draw:text-box", text), About(shape, shape.Alt).Reverse());
        }

        // The turn of a mirrored shape counts the other way.
        return Out.E("draw:custom-shape", Name(shape), Out.At("draw:style-name", _styles.Style("graphic", "gr", box, way)), Layer(), Place(shape.Place, shape.FlipX ^ shape.FlipY ? -shape.Turn : shape.Turn),
            About(shape, shape.Alt), text, Geometry(shape, form));
    }

    /// <summary>LibreOffice only takes this from a shape or a cell, not from its paragraphs.</summary>
    private static XAttribute? Spacing(SlideText? text) => Out.At("style:font-independent-line-spacing", text?.Paragraphs.Any(p => p.Setting.LetterHeight is not null) == true ? "true" : "false");

    private static object?[] Box(SlideText? text, bool framed, float height)
    {
        if (text is null)
        {
            return [Out.At("draw:auto-grow-height", "false")];
        }

        var middle = text.Paragraphs.Select(p => p.Setting.Side).FirstOrDefault();
        return
        [
            Out.At("draw:textarea-horizontal-align", text.Middle ? "center" : text.Wrap ? "justify" : middle switch { Side.Center => "center", Side.Right => "right", _ => "left" }),
            Out.At("draw:textarea-vertical-align", text.At switch { Side.Center => "middle", Side.Right => "bottom", _ => "top" }),
            Out.At("draw:auto-grow-height", text.Fit == TextFit.Grow ? "true" : "false"), framed ? Out.At("draw:auto-grow-width", text.Wrap ? "false" : "true") : null, framed ? Out.At("fo:min-height", Out.Points(height)) : null,
            Out.At("draw:fit-to-size", text.Fit == TextFit.Shrink ? "shrink-to-fit" : "false"), Out.At("style:shrink-to-fit", text.Fit == TextFit.Shrink ? "true" : "false"),
            Out.At("fo:padding-left", Out.Points(text.Padding.Left)), Out.At("fo:padding-top", Out.Points(text.Padding.Top)), Out.At("fo:padding-right", Out.Points(text.Padding.Right)), Out.At("fo:padding-bottom", Out.Points(text.Padding.Bottom)),
            Out.At("fo:wrap-option", text.Wrap ? "wrap" : "no-wrap"),
            text.Columns > 1 ? Out.E("style:columns", Out.At("fo:column-count", Out.Number(text.Columns)), Out.At("fo:column-gap", Out.Points(text.ColumnGap))) : null,
        ];
    }

    /// <summary>Forms count in hundredths of a millimetre, as LibreOffice does not scale where their text goes.</summary>
    private const float Fine = 2540 / 72f;

    private static XElement Geometry(SlideShape shape, Form form)
    {
        var (w, h) = (Math.Max(1, MathF.Round(shape.Place.Width * Fine)), Math.Max(1, MathF.Round(shape.Place.Height * Fine)));
        var (plain, toned) = (new StringBuilder(), form.Paths.Any(p => p.Tone != 0) ? new StringBuilder() : null);
        foreach (var path in form.Paths)
        {
            Add(plain, path, true, false);
            Add(toned ?? plain, toned is null ? path with { Steps = [] } : path, true, true);
        }

        var preset = shape.Outline as PresetOutline;
        var usual = preset is null ? [] : PresetForms.Usual(preset.Name);
        var turn = shape.Text is null ? 0 : ((shape.Text.Turn % 360) + 360) % 360;
        return Out.E("draw:enhanced-geometry",
            Out.At("svg:viewBox", $"0 0 {Out.Number(w)} {Out.Number(h)}"), Out.At("draw:type", preset is null ? "non-primitive" : "ooxml-" + preset.Name),
            shape.FlipX ? Out.At("draw:mirror-horizontal", "true") : null, shape.FlipY ? Out.At("draw:mirror-vertical", "true") : null,
            Out.At("draw:text-areas", string.Join(' ', new[] { form.Text.Left, form.Text.Top, form.Text.Right, form.Text.Bottom }.Select(v => Out.Number(MathF.Round(v * Fine))))),
            turn is 0 or 90 ? null : Out.At("draw:text-rotate-angle", Out.Number(turn)),
            preset?.Adjust is { Count: > 0 } changes && usual.Count > 0 ? Out.At("draw:modifiers", string.Join(' ', usual.Select(u => Out.Number(changes.GetValueOrDefault(u.Name, u.Value))))) : null,
            Out.At("draw:enhanced-path", plain.ToString().Trim()), toned is null ? null : Out.At("drawooo:enhanced-path", toned.ToString().Trim()));
    }

    /// <param name="signs">Also say whether it is filled, has a line and is lighter or darker.</param>
    private static void Add(StringBuilder text, FormPath path, bool signs, bool tone)
    {
        if (path.Steps.Count == 0)
        {
            return;
        }

        void Points(string command, params ReadOnlySpan<SKPoint> points)
        {
            text.Append(command);
            foreach (var point in points)
            {
                text.Append(' ').Append(Out.Number(MathF.Round(point.X * Fine))).Append(' ').Append(Out.Number(MathF.Round(point.Y * Fine)));
            }

            text.Append(' ');
        }

        if (signs)
        {
            text.Append(path.Filled ? string.Empty : "F ").Append(path.Stroked ? string.Empty : "S ");
            text.Append(!tone ? string.Empty : path.Tone switch { > 0.3f => "J ", > 0 => "K ", < -0.3f => "H ", < 0 => "I ", _ => string.Empty });
        }

        if (path.Steps[0].Kind != StepKind.Move)
        {
            Points("M", default(SKPoint));
        }

        foreach (var step in path.Steps)
        {
            switch (step.Kind)
            {
                case StepKind.Move: Points("M", step.A); break;
                case StepKind.Line: Points("L", step.A); break;
                case StepKind.Curve: Points("C", step.A, step.B, step.C); break;
                case StepKind.Close: text.Append("Z "); break;
            }
        }

        text.Append(signs ? "N " : string.Empty);
    }

    /// <summary>A line or a path. Custom shapes can't have arrow heads.</summary>
    private XElement Way(SlideShape shape, Form form)
    {
        var (w, h) = (shape.Place.Width, shape.Place.Height);
        var paths = form.Paths.Select(p => p.Map(q => new SKPoint(shape.FlipX ? w - q.X : q.X, shape.FlipY ? h - q.Y : q.Y))).ToList();
        var style = Out.At("draw:style-name", _styles.Style("graphic", "gr", Graphic(null, shape.Line, shape.Shadow)));
        if (paths is [{ Steps: [{ Kind: StepKind.Move } from, { Kind: StepKind.Line } to] }])
        {
            var turn = SKMatrix.CreateTranslation(shape.Place.Left, shape.Place.Top).PostConcat(SKMatrix.CreateRotationDegrees(shape.Turn, shape.Place.MidX, shape.Place.MidY));
            var (a, b) = (turn.MapPoint(from.A), turn.MapPoint(to.A));
            return Out.E("draw:line", Name(shape), style, Layer(), Out.At("svg:x1", Out.Points(a.X)), Out.At("svg:y1", Out.Points(a.Y)), Out.At("svg:x2", Out.Points(b.X)), Out.At("svg:y2", Out.Points(b.Y)), About(shape, shape.Alt));
        }

        var way = new StringBuilder();
        foreach (var path in paths)
        {
            Add(way, path, false, false);
        }

        return Out.E("draw:path", Name(shape), style, Layer(), Place(shape.Place, shape.Turn), Out.At("svg:viewBox", $"0 0 {Out.Number(Math.Max(1, MathF.Round(w * Fine)))} {Out.Number(Math.Max(1, MathF.Round(h * Fine)))}"), Out.At("svg:d", way.ToString().Trim()), About(shape, shape.Alt));
    }

    private XElement? Picture(SlidePicture picture)
    {
        if (picture.Outline is not PresetOutline { Name: "rect" })
        {
            // Only shapes can have another form than a box, so the picture becomes the fill of one.
            return Shape(new SlideShape(picture.Place)
            {
                Outline = picture.Outline, Fill = new PicturePaint(picture.Bytes, picture.Crop) { Opacity = picture.Opacity }, Line = picture.Line, Shadow = picture.Shadow,
                Turn = picture.Turn, FlipX = picture.FlipX, FlipY = picture.FlipY, Name = picture.Name, Alt = picture.Alt, Link = picture.Link,
            });
        }

        // Upside down is the same as mirrored and turned by half.
        var turn = picture.Turn + (picture.FlipY ? 180 : 0);
        var look = Graphic(picture.Fill, picture.Line, picture.Shadow,
            Out.At("style:mirror", picture.FlipX ^ picture.FlipY ? "horizontal" : "none"), picture.Opacity < 1 ? Out.At("draw:image-opacity", Out.Percent(picture.Opacity)) : null);
        return _media.Add(picture.Bytes, picture.Crop) is { } file ? Frame(picture with { Turn = turn }, file, look, picture.Alt) : null;
    }

    private XElement Frame(SlideItem item, MediaFile file, XElement look, string? alt) => Out.E("draw:frame", Name(item), Out.At("draw:style-name", _styles.Style("graphic", "gr", look)), Layer(), Place(item.Place, item.Turn),
        Out.E("draw:image", Link("Pictures/" + file.FileName)), About(item, alt).Reverse());

    private XElement Table(SlideTable table)
    {
        var reach = SlideParts.Reach(table);

        // These files have the first column on the left.
        IEnumerable<int> Order() => table.RightToLeft ? Enumerable.Range(0, table.Columns.Count).Reverse() : Enumerable.Range(0, table.Columns.Count);
        var columns = Order().Select(c => Out.E("table:table-column", Out.At("table:style-name", _styles.Style("table-column", "co", Out.E("style:table-column-properties", Out.At("style:column-width", Out.Points(table.Columns[c])), Out.At("style:use-optimal-column-width", "false"))))));
        var rows = table.Rows.Select((row, r) => Out.E("table:table-row",
            Out.At("table:style-name", _styles.Style("table-row", "ro", Out.E("style:table-row-properties", Out.At("style:row-height", Out.Points(row.Height)), Out.At("style:use-optimal-row-height", "false")))),
            Order().Select(c =>
            {
                if (!table.RightToLeft)
                {
                    return reach[r, c] is null ? Cell(c < row.Cells.Count ? row.Cells[c] : new SlideCell(), table.Rows.Count - r, table.Columns.Count - c) : Out.E("table:covered-table-cell");
                }

                // A wide cell has to begin at its left end, which is the last column it covers.
                var (down, right, owner) = reach[r, c] ?? (0, 0, c < row.Cells.Count ? row.Cells[c] : new SlideCell());
                return down == 0 && right == Math.Clamp(owner.Columns, 1, table.Columns.Count - c + right) - 1 ? Cell(owner, table.Rows.Count - r, table.Columns.Count - c + right) : Out.E("table:covered-table-cell");
            })));
        return Out.E("draw:frame", Name(table), Out.At("draw:style-name", _styles.Style("graphic", "gr", Graphic(null, null, null))), Layer(), Place(table.Place, 0), Out.E("table:table", columns, rows), About(table, table.Alt).Reverse());
    }

    private XElement Cell(SlideCell cell, int rowsLeft, int columnsLeft)
    {
        var text = cell.Text ?? new SlideText([]);
        var (wide, high) = (Math.Clamp(cell.Columns, 1, columnsLeft), Math.Clamp(cell.Rows, 1, rowsLeft));
        static string Side(Edge edge) => edge.Width <= 0 || edge.Color.Alpha == 0 ? "none" : $"{Out.Points(edge.Width)} {(edge.Kind switch { EdgeKind.Dotted => "dotted", EdgeKind.Dashed => "dashed", EdgeKind.Double => "double", _ => "solid" })} {Out.Color(edge.Color)}";
        var look = _styles.Style("table-cell", "ce",
            new XElement(Odf.Name("loext:graphic-properties"), _paints.Fill(cell.Fill), Out.At("draw:textarea-vertical-align", text.At switch { Layout.Side.Center => "middle", Layout.Side.Right => "bottom", _ => "top" }),
                Out.At("fo:padding-left", Out.Points(text.Padding.Left)), Out.At("fo:padding-top", Out.Points(text.Padding.Top)), Out.At("fo:padding-right", Out.Points(text.Padding.Right)), Out.At("fo:padding-bottom", Out.Points(text.Padding.Bottom))),
            Out.E("style:paragraph-properties", Out.At("fo:border-left", Side(cell.Border.Left)), Out.At("fo:border-right", Side(cell.Border.Right)), Out.At("fo:border-top", Side(cell.Border.Top)), Out.At("fo:border-bottom", Side(cell.Border.Bottom)), Spacing(cell.Text)));
        return Out.E("table:table-cell", Out.At("table:style-name", look), wide > 1 ? Out.At("table:number-columns-spanned", Out.Number(wide)) : null, high > 1 ? Out.At("table:number-rows-spanned", Out.Number(high)) : null, _texts.Write(cell.Text));
    }
}
