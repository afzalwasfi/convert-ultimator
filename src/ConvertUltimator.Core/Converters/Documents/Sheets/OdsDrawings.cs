using System.Xml.Linq;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Layout.Shapes;
using ConvertUltimator.Core.Converters.Documents.Old.Art;
using SkiaSharp;
using static ConvertUltimator.Core.Converters.Documents.Sheets.OdsStyles;

namespace ConvertUltimator.Core.Converters.Documents.Sheets;

/// <summary>Reads pictures, charts and simple shapes of OpenDocument spreadsheets.</summary>
internal static class OdsDrawings
{
    private const int MostItems = 5000;
    private const int MostDepth = 8;

    /// <param name="row">The cell it belongs to, or -1 when it lies on the sheet.</param>
    public static void Read(XElement e, WorkSheet sheet, int row, int column, OdsStyles styles, ZipGuard zip, Workbook book)
    {
        if (sheet.Items.Count < MostItems && Box(e) is { } box && Item(e, new Anchor(row, column, box.Left, box.Top, box.Width, box.Height), 0) is { } item)
        {
            sheet.Items.Add(item with { Layer = Whole(Get(e, "z-index"), 0) });
        }

        SheetItem? Item(XElement e, Anchor anchor, int depth)
        {
            var look = styles.Look("graphic", Get(e, "style-name"));
            switch (e.Name.LocalName)
            {
                case "a":
                    return e.Elements().FirstOrDefault() is { } inside && depth < MostDepth ? Item(inside, anchor, depth + 1) : null;
                case "frame":
                    return Frame(e, anchor, look, styles, zip, book);
                case "g" when depth < MostDepth:
                    var all = Box(e)!.Value;
                    var parts = new List<(SheetItem, SKRect)>();
                    foreach (var part in e.Elements().Take(MostItems))
                    {
                        if (Box(part) is { } own && Item(part, anchor, depth + 1) is { } made)
                        {
                            var (w, h) = (Math.Max(0.01f, all.Width), Math.Max(0.01f, all.Height));
                            parts.Add((made, SKRect.Create((own.Left - all.Left) / w, (own.Top - all.Top) / h, own.Width / w, own.Height / h)));
                        }
                    }

                    return parts.Count == 0 ? null : new GroupItem(anchor, parts);
                case "line" or "connector" or "measure":
                    return Shape(e, anchor, look, new PresetOutline("line"), styles) with
                    {
                        Fill = null,
                        FlipAcross = Length(Get(e, "x2")) < Length(Get(e, "x1")),
                        FlipDown = Length(Get(e, "y2")) < Length(Get(e, "y1")),
                    };
                case "ellipse" or "circle":
                    return Shape(e, anchor, look, new PresetOutline("ellipse"), styles);
                case "rect":
                    return Shape(e, anchor, look, Length(Get(e, "corner-radius")) > 0 ? new PresetOutline("roundRect") : Outline.Box, styles);
                case "custom-shape":
                    var form = Child(e, "enhanced-geometry");
                    return Shape(e, anchor, look, Named(Get(form, "type")), styles) with { FlipAcross = Get(form, "mirror-horizontal") == "true", FlipDown = Get(form, "mirror-vertical") == "true" };
                default:
                    return null;
            }
        }
    }

    private static SheetItem? Frame(XElement e, Anchor anchor, OdsLook look, OdsStyles styles, ZipGuard zip, Workbook book)
    {
        if (Child(e, "object") is { } held && Get(held, "href") is { } folder)
        {
            var part = ZipGuard.Resolve(string.Empty, folder.TrimEnd('/')) + "/content.xml";
            if (zip.Has(part) && zip.Xml(part)?.Root is { } root && OdsChart.Read(root, zip.Xml(part[..^11] + "styles.xml")?.Root, book) is { } chart)
            {
                return new ChartItem(anchor, chart);
            }
        }

        foreach (var picture in e.Elements().Where(c => c.Name.LocalName == "image"))
        {
            if (Get(picture, "href") is { } name && ZipGuard.Resolve(string.Empty, name) is var file && zip.Has(file) && zip.Bytes(file) is { } bytes && Drawing.Load(bytes) is { } image)
            {
                return new PictureItem(anchor, image, bytes) { Turn = Turn(e) };
            }
        }

        return Child(e, "text-box") is { } box ? Shape(e, anchor, look, Outline.Box, styles, box) : null;
    }

    private static float Turn(XElement e)
    {
        // rotate (0.52) translate (1cm 2cm), against the clock and in radians.
        var text = Get(e, "transform") ?? string.Empty;
        var at = text.IndexOf("rotate", StringComparison.Ordinal);
        var open = at < 0 ? -1 : text.IndexOf('(', at);
        var close = open < 0 ? -1 : text.IndexOf(')', open);
        return close > 0 && Real(text[(open + 1)..close].Trim()) is { } angle ? (float)(-angle * 180 / Math.PI) : 0;
    }

    private static SKRect? Box(XElement e)
    {
        if (e.Name.LocalName is "line" or "connector" or "measure")
        {
            if (Length(Get(e, "x1")) is { } x1 && Length(Get(e, "y1")) is { } y1 && Length(Get(e, "x2")) is { } x2 && Length(Get(e, "y2")) is { } y2)
            {
                return new SKRect(Math.Min(x1, x2), Math.Min(y1, y2), Math.Max(x1, x2), Math.Max(y1, y2));
            }

            return null;
        }

        if (e.Name.LocalName is "g" or "a")
        {
            SKRect? all = null;
            foreach (var part in e.Elements().Take(MostItems))
            {
                // Groups in groups are rare, and only a damaged file has them very deep.
                if (part.Ancestors().Take(MostDepth + 3).Count() <= MostDepth + 2 && Box(part) is { } own)
                {
                    all = all is { } before ? SKRect.Union(before, own) : own;
                }
            }

            return all;
        }

        if (Length(Get(e, "width")) is not { } width || Length(Get(e, "height") ?? Get(Child(e, "text-box"), "min-height")) is not { } height || width < 0 || height < 0)
        {
            return null;
        }

        var (left, top) = (Length(Get(e, "x")) ?? 0, Length(Get(e, "y")) ?? 0);
        if (Get(e, "transform") is { } transform && transform.IndexOf("translate", StringComparison.Ordinal) is var at and >= 0 && transform.IndexOf('(', at) is var open and > 0 && transform.IndexOf(')', open) is var close and > 0)
        {
            // It turns around its corner and is moved after that; the middle stays the same however it is turned.
            var to = transform[(open + 1)..close].Split([' ', ','], StringSplitOptions.RemoveEmptyEntries);
            var angle = Turn(e) * Math.PI / 180;
            var (cx, cy) = ((width / 2 * Math.Cos(angle)) - (height / 2 * Math.Sin(angle)), (width / 2 * Math.Sin(angle)) + (height / 2 * Math.Cos(angle)));
            left = (Length(to.ElementAtOrDefault(0)) ?? 0) + (float)cx - (width / 2);
            top = (Length(to.ElementAtOrDefault(1)) ?? 0) + (float)cy - (height / 2);
        }

        return SKRect.Create(left, top, width, height);
    }

    private static Outline Named(string? type)
    {
        if (type is null)
        {
            return Outline.Box;
        }

        if (type.StartsWith("ooxml-", StringComparison.Ordinal))
        {
            return new PresetOutline(type[6..]);
        }

        if (type.StartsWith("mso-spt", StringComparison.Ordinal) && Whole(type[7..], 0) is > 0 and var number)
        {
            return ArtForms.Name(number) is { } known ? new PresetOutline(known) : Outline.Box;
        }

        return new PresetOutline(type switch
        {
            "round-rectangle" => "roundRect",
            "ellipse" or "diamond" or "parallelogram" or "trapezoid" or "hexagon" or "octagon" or "cube" or "can" or "chevron" => type,
            "isosceles-triangle" => "triangle",
            "right-triangle" => "rtTriangle",
            "pentagon" => "pentagon",
            "pentagon-right" => "homePlate",
            "cross" => "plus",
            "right-arrow" => "rightArrow",
            "left-arrow" => "leftArrow",
            "up-arrow" => "upArrow",
            "down-arrow" => "downArrow",
            "left-right-arrow" => "leftRightArrow",
            "up-down-arrow" => "upDownArrow",
            "star5" or "star4" or "star8" => type,
            "smiley" => "smileyFace",
            "heart" or "sun" or "moon" => type,
            "cloud" or "cloud-callout" => "cloud",
            "rectangular-callout" => "wedgeRectCallout",
            "round-rectangular-callout" => "wedgeRoundRectCallout",
            "round-callout" => "wedgeEllipseCallout",
            "flowchart-process" => "flowChartProcess",
            "flowchart-decision" => "flowChartDecision",
            "flowchart-data" => "flowChartInputOutput",
            "flowchart-document" => "flowChartDocument",
            "flowchart-terminator" => "flowChartTerminator",
            "flowchart-connector" => "flowChartConnector",
            _ => "rect",
        });
    }

    private static ShapeItem Shape(XElement e, Anchor anchor, OdsLook look, Outline form, OdsStyles styles, XElement? words = null)
    {
        var text = (words ?? e).Elements().Where(p => p.Name.LocalName is "p" or "h").Take(1000).Select(p => Paragraph(p, styles, look)).ToList();
        while (text.Count > 0 && text[^1].Pieces.Count == 0)
        {
            text.RemoveAt(text.Count - 1);
        }

        return new ShapeItem(anchor, form)
        {
            Fill = Fill(look, styles, words is null),
            Line = Pen(look, words is null),
            Turn = Turn(e),
            Inside = new SKRect(Pad("left", 7.1f), Pad("top", 3.55f), Pad("right", 7.1f), Pad("bottom", 3.55f)),
            Upright = look["graphic/textarea-vertical-align"] switch { "middle" => Upright.Center, "bottom" => Upright.Bottom, _ => Upright.Top },
            Text = text,
        };

        float Pad(string side, float usual) => Math.Clamp(look.Points("graphic/padding-" + side) ?? usual, 0, 1000);
    }

    /// <param name="usual">Whether something that says nothing is filled.</param>
    public static Paint? Fill(OdsLook look, OdsStyles styles, bool usual)
    {
        var kind = look["graphic/fill"] ?? (usual ? "solid" : "none");
        var see = Real(look["graphic/opacity"]?.TrimEnd('%')) ?? 100;
        if (kind == "gradient" && look["graphic/fill-gradient-name"] is { } name && styles.Gradients.TryGetValue(name, out var gradient) && Color(Get(gradient, "start-color")) is { } from && Color(Get(gradient, "end-color")) is { } to)
        {
            var angle = (float)(Real(Get(gradient, "angle")?.Replace("deg", string.Empty, StringComparison.Ordinal)) ?? 0);
            return new GradientPaint([new GradientStop(0, from), new GradientStop(1, to)]) { Angle = 90 - (Get(gradient, "angle")?.EndsWith("deg", StringComparison.Ordinal) == true ? angle : angle / 10) };
        }

        return kind is "none" ? null : Color(look["graphic/fill-color"]) is { } color ? new SolidPaint(color.WithAlpha((byte)Math.Clamp(see * 2.55, 0, 255))) : kind == "solid" && usual ? new SolidPaint(new SKColor(0x72, 0x9F, 0xCF)) : null;
    }

    public static Pen? Pen(OdsLook look, bool usual)
    {
        var kind = look["graphic/stroke"] ?? (usual ? "solid" : "none");
        return kind == "none" ? null : new Pen(Math.Clamp(look.Points("graphic/stroke-width") ?? 0, 0.5f, 100), Color(look["graphic/stroke-color"]) ?? SKColors.Black)
        {
            Dashes = kind == "dash" ? [4, 3] : [],
            Start = Head("graphic/marker-start"),
            End = Head("graphic/marker-end"),
        };

        Arrow? Head(string name) => string.IsNullOrEmpty(look[name]) ? null : new Arrow(ArrowKind.Triangle);
    }

    private static ShapeText Paragraph(XElement p, OdsStyles styles, OdsLook shape)
    {
        var own = styles.Look("paragraph", Get(p, "style-name"));
        var start = styles.Font(own, styles.Font(shape, new Look { Font = "Arial", Size = 10 }));
        var pieces = new List<Piece>();
        Words(p, start, 0);
        return new ShapeText(pieces, new Setting
        {
            Side = (own["paragraph/text-align"] ?? shape["paragraph/text-align"]) switch { "center" => Side.Center, "end" or "right" => Side.Right, "justify" => Side.Justify, _ => Side.Start },
            RightToLeft = own["paragraph/writing-mode"] == "rl-tb",
        }, start);

        void Words(XElement holder, Look look, int depth)
        {
            foreach (var node in holder.Nodes())
            {
                if (node is XText text)
                {
                    pieces.Add(new TextPiece(text.Value, look));
                }
                else if (node is XElement e && depth < 20)
                {
                    switch (e.Name.LocalName)
                    {
                        case "s": pieces.Add(new TextPiece(new string(' ', Math.Clamp(Whole(Get(e, "c"), 1), 1, 1000)), look)); break;
                        case "tab": pieces.Add(new TextPiece("    ", look)); break;
                        case "line-break": pieces.Add(new LinePiece(look)); break;
                        case "span": Words(e, styles.Font(styles.Look("text", Get(e, "style-name")), look), depth + 1); break;
                        default: Words(e, look, depth + 1); break;
                    }
                }
            }
        }
    }
}
