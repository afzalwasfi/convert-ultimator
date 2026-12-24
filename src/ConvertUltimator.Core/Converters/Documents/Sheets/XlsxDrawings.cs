using System.Globalization;
using System.Xml.Linq;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Layout.Charts;
using ConvertUltimator.Core.Converters.Documents.Layout.Shapes;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Sheets;

/// <summary>Reads pictures, charts and simple shapes that lie over the cells.</summary>
internal static class XlsxDrawings
{
    private const float Emu = 12700;
    private const int MostItems = 5000;
    private const int MostDepth = 8;

    /// <param name="bytes">Gets the file behind a relationship.</param>
    /// <param name="xml">Gets the part behind a relationship.</param>
    public static void Read(XElement root, WorkSheet sheet, ThemeColors theme, Func<string, byte[]?> bytes, Func<string, XElement?> xml, Func<string, IReadOnlyList<object?>?> cells)
    {
        var known = new Dictionary<string, (Drawing Image, byte[] Bytes)?>();
        foreach (var holder in root.Elements().SelectMany(Real).Take(MostItems))
        {
            if (Place(holder) is not { } anchor)
            {
                continue;
            }

            foreach (var e in holder.Elements().SelectMany(Real))
            {
                if (Item(e, anchor, 0) is { } item)
                {
                    sheet.Items.Add(item);
                }
            }
        }

        SheetItem? Item(XElement e, Anchor anchor, int depth)
        {
            if (Get(e.Elements().FirstOrDefault(c => c.Name.LocalName.StartsWith("nv", StringComparison.Ordinal)), "cNvPr") is { } about && XlsxStyles.Flag(about, "hidden") == true)
            {
                return null;
            }

            var shape = XlsxStyles.Child(e, "spPr") ?? XlsxStyles.Child(e, "grpSpPr");
            var form = XlsxStyles.Child(shape, "xfrm");
            var turn = (XlsxStyles.Real(form, "rot") ?? 0) / 60000;
            switch (e.Name.LocalName)
            {
                case "pic":
                    var blip = Get(XlsxStyles.Child(e, "blipFill"), "blip");
                    var id = blip?.Attributes().FirstOrDefault(a => a.Name.LocalName == "embed")?.Value;
                    if (id is null)
                    {
                        return null;
                    }

                    if (!known.TryGetValue(id, out var image))
                    {
                        known[id] = image = bytes(id) is { } file && Drawing.Load(file) is { } drawing ? (drawing, file) : null;
                    }

                    var crop = Get(XlsxStyles.Child(e, "blipFill"), "srcRect");
                    return image is { } found ? new PictureItem(anchor, found.Image, found.Bytes, new SKRect(Part(crop, "l"), Part(crop, "t"), Part(crop, "r"), Part(crop, "b"))) { Turn = (float)turn } : null;
                case "graphicFrame":
                    var chart = e.Descendants().FirstOrDefault(c => c.Name.LocalName == "chart")?.Attributes().FirstOrDefault(a => a.Name.LocalName == "id")?.Value;
                    return chart is not null && xml(chart) is { } space && ChartReader.Read(space, theme, cells) is { } read ? new ChartItem(anchor, read, bytes(chart)) : null;
                case "sp" or "cxnSp":
                    return Shape(e, anchor, shape, form, theme) with { Turn = (float)turn };
                case "grpSp" when depth < MostDepth:
                    var (origin, size) = (XlsxStyles.Child(form, "chOff"), XlsxStyles.Child(form, "chExt"));
                    double x = XlsxStyles.Real(origin, "x") ?? 0, y = XlsxStyles.Real(origin, "y") ?? 0, w = Math.Max(1, XlsxStyles.Real(size, "cx") ?? 1), h = Math.Max(1, XlsxStyles.Real(size, "cy") ?? 1);
                    var parts = new List<(SheetItem, SKRect)>();
                    foreach (var child in e.Elements().SelectMany(Real).Take(MostItems))
                    {
                        var own = XlsxStyles.Child(XlsxStyles.Child(child, "spPr") ?? XlsxStyles.Child(child, "grpSpPr") ?? child, "xfrm");
                        if (own is not null && Item(child, anchor, depth + 1) is { } made)
                        {
                            var (at, wide) = (XlsxStyles.Child(own, "off"), XlsxStyles.Child(own, "ext"));
                            parts.Add((made, SKRect.Create((float)(((XlsxStyles.Real(at, "x") ?? 0) - x) / w), (float)(((XlsxStyles.Real(at, "y") ?? 0) - y) / h), (float)((XlsxStyles.Real(wide, "cx") ?? 0) / w), (float)((XlsxStyles.Real(wide, "cy") ?? 0) / h))));
                        }
                    }

                    return parts.Count == 0 ? null : new GroupItem(anchor, parts) { Turn = (float)turn };
                default:
                    return null;
            }
        }
    }

    /// <summary>What a newer program would show is in Choice; what this one can show is often only in Fallback.</summary>
    private static IEnumerable<XElement> Real(XElement e) => e.Name.LocalName != "AlternateContent" ? [e]
        : (e.Elements().FirstOrDefault(c => c.Name.LocalName == "Choice" && !c.Descendants().Any(d => d.Name.LocalName == "graphicFrame" && !d.Descendants().Any(x => x.Name.LocalName == "chart"))) ?? XlsxStyles.Child(e, "Fallback"))?.Elements() ?? [];

    private static XElement? Get(XElement? e, string name) => XlsxStyles.Child(e, name);

    private static float Part(XElement? e, string name) => (float)Math.Clamp((XlsxStyles.Real(e, name) ?? 0) / 100_000, 0, 0.99);

    private static float Points(XElement? e, string name) => (float)Math.Clamp((XlsxStyles.Real(e, name) ?? 0) / Emu, -1e6, 1e6);

    private static Anchor? Place(XElement holder)
    {
        var (from, to, size) = (Get(holder, "from"), Get(holder, "to"), Get(holder, "ext"));
        if (holder.Name.LocalName == "absoluteAnchor")
        {
            var at = Get(holder, "pos");
            return new Anchor(-1, -1, Points(at, "x"), Points(at, "y"), Points(size, "cx"), Points(size, "cy"));
        }

        if (from is null || (to is null && size is null))
        {
            return null;
        }

        var start = (Row: Whole(from, "row", WorkSheet.MostRows), Column: Whole(from, "col", WorkSheet.MostColumns), X: Offset(from, "colOff"), Y: Offset(from, "rowOff"));
        return to is not null ? new Anchor(start.Row, start.Column, start.X, start.Y, 0, 0, Whole(to, "row", WorkSheet.MostRows), Whole(to, "col", WorkSheet.MostColumns), Offset(to, "colOff"), Offset(to, "rowOff"))
            : new Anchor(start.Row, start.Column, start.X, start.Y, Points(size, "cx"), Points(size, "cy"));

        static int Whole(XElement e, string name, int most) => int.TryParse(Get(e, name)?.Value, NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite, CultureInfo.InvariantCulture, out var n) ? Math.Clamp(n, 0, most - 1) : 0;

        static float Offset(XElement e, string name) => double.TryParse(Get(e, name)?.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? (float)Math.Clamp(n / Emu, 0, 10_000) : 0;
    }

    private static ShapeItem Shape(XElement e, Anchor anchor, XElement? shape, XElement? form, ThemeColors theme)
    {
        var style = Get(e, "style");
        var line = Get(shape, "ln");
        var paint = shape?.Elements().FirstOrDefault(c => c.Name.LocalName is "noFill" or "solidFill" or "gradFill" or "pattFill" or "blipFill");
        SKColor? fill = paint?.Name.LocalName switch
        {
            null => XlsxStyles.Int(Get(style, "fillRef"), "idx") > 0 ? theme.Read(Get(style, "fillRef")) : null,
            "solidFill" => theme.Read(paint),
            "gradFill" => theme.Read(paint.Descendants().FirstOrDefault(g => g.Name.LocalName == "gs")),
            "pattFill" => theme.Read(Get(paint, "bgClr")),
            _ => null,
        };
        SKColor? edge = line is not null && Get(line, "noFill") is not null ? null
            : theme.Read(Get(line, "solidFill")) ?? (XlsxStyles.Int(Get(style, "lnRef"), "idx") > 0 ? theme.Read(Get(style, "lnRef")) : null);
        var body = Get(e, "txBody");
        var settings = Get(body, "bodyPr");
        var usual = theme.Read(Get(style, "fontRef")) ?? SKColors.Black;
        var thick = line?.Attribute("w") is null ? 0.75f : Math.Clamp(Points(line, "w"), 0.25f, 100);
        return new ShapeItem(anchor, new PresetOutline((string?)Get(shape, "prstGeom")?.Attribute("prst") ?? (e.Name.LocalName == "cxnSp" ? "line" : "rect"), Adjust(shape)))
        {
            Fill = fill is { } inside ? new SolidPaint(inside) : null,
            Line = edge is not { } ink ? null : new Pen(thick, ink)
            {
                Dashes = (string?)Get(line, "prstDash")?.Attribute("val") switch
                {
                    null or "solid" => [],
                    "dot" or "sysDot" => [1, 2],
                    "lgDash" => [8, 3],
                    "dashDot" or "sysDashDot" or "lgDashDot" => [4, 3, 1, 3],
                    _ => [4, 3],
                },
                Start = Head("headEnd"),
                End = Head("tailEnd"),
            },
            FlipAcross = XlsxStyles.Flag(form, "flipH") == true,
            FlipDown = XlsxStyles.Flag(form, "flipV") == true,
            Upright = (string?)settings?.Attribute("anchor") switch { "ctr" => Upright.Center, "b" => Upright.Bottom, _ => Upright.Top },
            Inside = new SKRect(Inset("lIns", 7.2f), Inset("tIns", 3.6f), Inset("rIns", 7.2f), Inset("bIns", 3.6f)),
            Text = [.. (body?.Elements().Where(p => p.Name.LocalName == "p") ?? []).Take(1000).Select(p => Paragraph(p, usual, theme))],
        };

        Arrow? Head(string name) => (string?)Get(line, name)?.Attribute("type") switch
        {
            null or "none" => null,
            "arrow" => new Arrow(ArrowKind.Open),
            "stealth" => new Arrow(ArrowKind.Stealth),
            "diamond" => new Arrow(ArrowKind.Diamond),
            "oval" => new Arrow(ArrowKind.Oval),
            _ => new Arrow(ArrowKind.Triangle),
        };

        float Inset(string name, float other) => settings?.Attribute(name) is null ? other : Points(settings, name);
    }

    /// <summary>How far the handles of a ready-made form were pulled.</summary>
    private static Dictionary<string, double>? Adjust(XElement? shape)
    {
        var all = Get(Get(shape, "prstGeom"), "avLst")?.Elements().Take(20)
            .Select(g => (Name: (string?)g.Attribute("name"), Formula: (string?)g.Attribute("fmla")))
            .Where(g => g.Name is not null && g.Formula?.StartsWith("val ", StringComparison.Ordinal) == true && double.TryParse(g.Formula.AsSpan(4), NumberStyles.Float, CultureInfo.InvariantCulture, out _))
            .GroupBy(g => g.Name!).ToDictionary(g => g.Key, g => double.Parse(g.First().Formula.AsSpan(4), NumberStyles.Float, CultureInfo.InvariantCulture));
        return all is { Count: > 0 } ? all : null;
    }

    private static ShapeText Paragraph(XElement p, SKColor usual, ThemeColors theme)
    {
        var start = new Look { Font = theme.Body ?? FontBook.Default, Color = usual };
        var pieces = new List<Piece>();
        foreach (var run in p.Elements())
        {
            if (run.Name.LocalName is "r" or "fld")
            {
                pieces.Add(new TextPiece(string.Concat(run.Elements().Where(t => t.Name.LocalName == "t").Select(t => t.Value)), Words(Get(run, "rPr"), start, theme)));
            }
            else if (run.Name.LocalName == "br")
            {
                pieces.Add(new LinePiece(Words(Get(run, "rPr"), start, theme)));
            }
        }

        var settings = Get(p, "pPr");
        return new ShapeText(pieces, new Setting
        {
            Side = (string?)settings?.Attribute("algn") switch { "ctr" => Side.Center, "r" => Side.Right, "just" => Side.Justify, _ => Side.Start },
            RightToLeft = XlsxStyles.Flag(settings, "rtl") == true,
            Left = Math.Clamp(Points(settings, "marL"), 0, 1000),
        }, Words(Get(p, "endParaRPr"), start, theme));
    }

    private static Look Words(XElement? look, Look start, ThemeColors theme) => look is null ? start : start with
    {
        Size = (float)Math.Clamp((XlsxStyles.Real(look, "sz") ?? (start.Size * 100)) / 100, 1, 400),
        Bold = XlsxStyles.Flag(look, "b") ?? start.Bold,
        Italic = XlsxStyles.Flag(look, "i") ?? start.Italic,
        Underline = (string?)look.Attribute("u") is { } line ? line != "none" : start.Underline,
        Strike = (string?)look.Attribute("strike") is { } cut ? cut != "noStrike" : start.Strike,
        Color = theme.Read(Get(look, "solidFill")) ?? start.Color,
        Font = theme.Font((string?)Get(look, "latin")?.Attribute("typeface")) ?? start.Font,
    };
}
