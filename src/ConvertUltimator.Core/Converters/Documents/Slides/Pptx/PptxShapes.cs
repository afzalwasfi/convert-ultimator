using System.Globalization;
using System.Xml.Linq;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Layout.Shapes;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Slides.Pptx;

/// <summary>Writes what is on one slide or layout.</summary>
/// <param name="slide">The number of the slide, which its text may show.</param>
/// <param name="shared">For a layout, which doesn't belong to one slide.</param>
internal sealed class PptxShapes
{
    private const int MostItems = 50_000;

    private static readonly XNamespace A = Dml.A;
    private static readonly XNamespace P = Dml.P;

    private readonly SlideMedia _media;
    private readonly PartLinks _links;
    private readonly PptxPaints _paints;
    private readonly PptxTexts _texts;
    private readonly int _number;
    private readonly int _count;
    private readonly bool _shared;
    private readonly HashSet<SlideRole> _taken = [];
    private int _id = 1;

    public PptxShapes(SlideMedia media, PartLinks links, string? language, int number, int count, bool shared)
    {
        (_media, _links, _number, _count, _shared) = (media, links, number, count, shared);
        _paints = new PptxPaints(media, links);
        _texts = new PptxTexts(language, l => Click(l));
    }

    public XElement Background(Paint? background) => new(P + "bg", new XElement(P + "bgPr", _paints.Fill(background ?? new SolidPaint(SKColors.White)), new XElement(A + "effectLst")));

    public XElement Tree(IReadOnlyList<SlideItem> items, CancellationToken ct)
    {
        static XElement Zero(string name, string x, string y) => new(A + name, Dml.At(x, 0), Dml.At(y, 0));
        return new XElement(P + "spTree",
            new XElement(P + "nvGrpSpPr", new XElement(P + "cNvPr", Dml.At("id", 1), Dml.At("name", string.Empty)), new XElement(P + "cNvGrpSpPr"), new XElement(P + "nvPr")),
            new XElement(P + "grpSpPr", new XElement(A + "xfrm", Zero("off", "x", "y"), Zero("ext", "cx", "cy"), Zero("chOff", "x", "y"), Zero("chExt", "cx", "cy"))),
            Items(items, ct));
    }

    private List<XElement> Items(IReadOnlyList<SlideItem> items, CancellationToken ct)
    {
        var written = new List<XElement>();
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            if (_id > MostItems)
            {
                break;
            }

            if (Item(item, ct) is { } element)
            {
                written.Add(element);
            }
        }

        return written;
    }

    private XElement? Item(SlideItem item, CancellationToken ct)
    {
        switch (item)
        {
            case SlideShape shape:
                return Shape(shape);
            case SlidePicture picture when _paints.Picture(picture.Bytes) is { } id:
                return Picture(picture, id, picture.Crop, picture.Alt);
            case SlidePicture picture:
                return Shape(SlideParts.Missing(picture, picture.Alt ?? string.Empty));
            case SlideChart { Draw: { } draw, Place: { Width: > 0, Height: > 0 } } chart:
                return Picture(new SlidePicture(chart.Place, []) { Name = chart.Name, Link = chart.Link, Turn = chart.Turn }, _paints.Picture(_media.Drawn(chart.Place.Size, draw)), default, SlideParts.Describe(chart));
            case SlideChart chart:
                return Shape(SlideParts.Missing(chart, chart.Title));
            case SlideTable { Rows.Count: > 0, Columns.Count: > 0 } table:
                return Table(table);
            case SlideGroup group:
                var about = About(group, "Group");
                var inside = Items(group.Items, ct);
                return inside.Count == 0 ? null : new XElement(P + "grpSp",
                    new XElement(P + "nvGrpSpPr", about, new XElement(P + "cNvGrpSpPr"), new XElement(P + "nvPr")),
                    new XElement(P + "grpSpPr", Place(group, true)),
                    inside);
            default:
                return null;
        }
    }

    private XElement About(SlideItem item, string kind, string? alt = null)
    {
        var id = ++_id;
        var name = SlideParts.Line(item.Name);
        return new XElement(P + "cNvPr", Dml.At("id", id),
            Dml.At("name", name.Length > 0 ? name : kind + " " + (id - 1).ToString(CultureInfo.InvariantCulture)),
            (alt ?? item.Alt) is { Length: > 0 } words ? Dml.At("descr", words) : null,
            item.Link is null ? null : Click(item.Link));
    }

    private XElement? Click(string link)
    {
        if (SlideParts.Slide(link, _count) is { } slide)
        {
            return _shared ? null : new XElement(A + "hlinkClick", Dml.At(Dml.R + "id", _links.Add("slide", $"slide{slide.ToString(CultureInfo.InvariantCulture)}.xml")), Dml.At("action", "ppaction://hlinksldjump"));
        }

        if (SlideParts.Web(link) is not { } address)
        {
            return null;
        }

        // Without this the link gets the colour of the theme instead of its own.
        XNamespace own = "http://schemas.microsoft.com/office/drawing/2018/hyperlinkcolor";
        return new XElement(A + "hlinkClick", Dml.At(Dml.R + "id", _links.Add("hyperlink", address, true)),
            new XElement(A + "extLst", new XElement(A + "ext", Dml.At("uri", "{A12FA001-AC4F-418D-AE19-62706E023703}"), new XElement(own + "hlinkClr", new XAttribute(XNamespace.Xmlns + "ahyp", own), Dml.At("val", "tx")))));
    }

    private static XElement Place(SlideItem item, bool group = false)
    {
        var place = item.Place;
        XElement[] Box(string at, string size) =>
        [
            new XElement(A + at, Dml.At("x", Dml.Emu(place.Left)), Dml.At("y", Dml.Emu(place.Top))),
            new XElement(A + size, Dml.At("cx", Math.Max(0, Dml.Emu(place.Width))), Dml.At("cy", Math.Max(0, Dml.Emu(place.Height)))),
        ];
        return new XElement(A + "xfrm",
            Dml.Angle(item.Turn) is var turn and not 0 ? Dml.At("rot", turn) : null, Dml.Flag("flipH", item.FlipX), Dml.Flag("flipV", item.FlipY),
            Box("off", "ext"), group ? Box("chOff", "chExt") : null);
    }

    private XElement Shape(SlideShape shape)
    {
        var plain = shape.Outline is PresetOutline { Name: "rect" } && shape.Fill is null && shape.Line is null;
        var connects = shape.Text is null && shape.Outline is PresetOutline { Name: var name } && (name == "line" || name.Contains("Connector", StringComparison.Ordinal));
        var look = new XElement(P + "spPr", Place(shape), PptxPaints.Form(shape.Outline), _paints.Fill(shape.Fill), _paints.Line(shape.Line), PptxPaints.Shadow(shape.Shadow));
        if (connects)
        {
            return new XElement(P + "cxnSp", new XElement(P + "nvCxnSpPr", About(shape, "Line"), new XElement(P + "cNvCxnSpPr"), new XElement(P + "nvPr")), look);
        }

        var shown = shape.Role == SlideRole.Number || _shared ? _number : (int?)null;
        return new XElement(P + "sp",
            new XElement(P + "nvSpPr", About(shape, plain ? "Text" : "Shape"), new XElement(P + "cNvSpPr", plain ? Dml.Flag("txBox", true) : null), new XElement(P + "nvPr", _shared ? null : Holder(shape.Role))),
            look,
            shape.Text is null ? null : _texts.Body(P + "txBody", shape.Text, shown, _shared ? "‹#›" : null));
    }

    /// <summary>The first title and the first text of a slide are marked as such, for outlines and for people who can't see the slide.</summary>
    private XElement? Holder(SlideRole role) => role switch
    {
        SlideRole.Title when _taken.Add(SlideRole.Title) => new XElement(P + "ph", Dml.At("type", "title")),
        SlideRole.Body or SlideRole.Subtitle when _taken.Add(SlideRole.Body) => new XElement(P + "ph", Dml.At("type", "body"), Dml.At("idx", 1)),
        _ => null,
    };

    private XElement Picture(SlidePicture picture, string id, SKRect crop, string? alt) => new(P + "pic",
        new XElement(P + "nvPicPr", About(picture, "Picture", alt), new XElement(P + "cNvPicPr", new XElement(A + "picLocks", Dml.At("noChangeAspect", 1))), new XElement(P + "nvPr")),
        new XElement(P + "blipFill", PptxPaints.Blip(id, picture.Opacity), PptxPaints.Rectangle("srcRect", crop), new XElement(A + "stretch", new XElement(A + "fillRect"))),
        new XElement(P + "spPr", Place(picture), PptxPaints.Form(picture.Outline), _paints.Fill(picture.Fill), _paints.Line(picture.Line), PptxPaints.Shadow(picture.Shadow)));

    private XElement Table(SlideTable table)
    {
        var reach = SlideParts.Reach(table);
        var rows = table.Rows.Select((row, r) => new XElement(A + "tr", Dml.At("h", Math.Max(0, Dml.Emu(row.Height))),
            table.Columns.Select((_, c) => Cell(c < row.Cells.Count ? row.Cells[c] : new SlideCell(), reach[r, c], table.Rows.Count - r, table.Columns.Count - c))));
        var frame = Place(table);
        frame.Name = P + "xfrm";
        frame.RemoveAttributes();
        return new XElement(P + "graphicFrame",
            new XElement(P + "nvGraphicFramePr", About(table, "Table"), new XElement(P + "cNvGraphicFramePr", new XElement(A + "graphicFrameLocks", Dml.At("noGrp", 1))), new XElement(P + "nvPr")),
            frame,
            new XElement(A + "graphic", new XElement(A + "graphicData", Dml.At("uri", "http://schemas.openxmlformats.org/drawingml/2006/table"),
                new XElement(A + "tbl",
                    new XElement(A + "tblPr", Dml.Flag("rtl", table.RightToLeft)),
                    new XElement(A + "tblGrid", table.Columns.Select(w => new XElement(A + "gridCol", Dml.At("w", Math.Max(0, Dml.Emu(w)))))),
                    rows))));
    }

    private XElement Cell(SlideCell cell, (int Down, int Right, SlideCell Owner)? reach, int rowsLeft, int columnsLeft)
    {
        // Cells under another one repeat how far it reaches from here, as PowerPoint does.
        var owner = reach?.Owner ?? cell;
        var wide = reach is { Right: > 0 } ? 1 : Math.Clamp(owner.Columns, 1, columnsLeft);
        var high = reach is { Down: > 0 } ? 1 : Math.Clamp(owner.Rows, 1, rowsLeft);
        var text = reach is null ? cell.Text : null;
        var padding = (text ?? new SlideText([])).Padding;
        static long Room(float points) => Dml.Within(points * 12700.0, 0, 51_206_400);
        var border = cell.Border;
        return new XElement(A + "tc",
            high > 1 ? Dml.At("rowSpan", high) : null, wide > 1 ? Dml.At("gridSpan", wide) : null,
            Dml.Flag("hMerge", reach is { Right: > 0 }), Dml.Flag("vMerge", reach is { Down: > 0 }),
            _texts.Body(A + "txBody", text is null ? null : text with { Turn = 0, Stacked = false }),
            new XElement(A + "tcPr",
                Dml.At("marL", Room(padding.Left)), Dml.At("marR", Room(padding.Right)), Dml.At("marT", Room(padding.Top)), Dml.At("marB", Room(padding.Bottom)),
                PptxTexts.Way(text) is { } way ? Dml.At("vert", way) : null,
                Dml.At("anchor", PptxTexts.Anchor(text)), Dml.Flag("anchorCtr", text?.Middle == true),
                Side("lnL", border.Left), Side("lnR", border.Right), Side("lnT", border.Top), Side("lnB", border.Bottom),
                cell.Falling is { } falling ? Side("lnTlToBr", falling) : null, cell.Rising is { } rising ? Side("lnBlToTr", rising) : null,
                _paints.Fill(owner.Fill)));
    }

    private XElement Side(string name, Edge edge)
    {
        if (edge.Width <= 0)
        {
            return new XElement(A + name, Dml.At("w", 0), new XElement(A + "noFill"));
        }

        var line = _paints.Line(new Pen(edge.Width, edge.Color) { Dashes = edge.Kind switch { EdgeKind.Dotted => Paints.Dashes("sysDot"), EdgeKind.Dashed => Paints.Dashes("dash"), _ => [] } }, name);
        if (edge.Kind == EdgeKind.Double)
        {
            line.Add(Dml.At("cmpd", "dbl"));
        }

        return line;
    }
}
