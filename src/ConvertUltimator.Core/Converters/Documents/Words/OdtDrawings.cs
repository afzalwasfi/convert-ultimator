using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Layout.Shapes;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Words;

// Frames with pictures or text, shapes, groups, equations and controls.
internal sealed partial class OdtFlowReader
{
    private const float Thin = 0.01f;

    /// <summary>What a drawing leaves in the text.</summary>
    private List<Piece> Drawn(XElement element, string? link, int depth)
    {
        if (depth > MostDepth * 4)
        {
            return [];
        }

        if (element.Name.LocalName == "a")
        {
            var target = Target(element.Attr("href"));
            return [.. element.Elements().SelectMany(e => Drawn(e, target ?? link, depth + 1))];
        }

        if (element.Name.LocalName == "frame" && Equation(element) is { } equation)
        {
            return equation;
        }

        if (Thing(element, link, depth) is not { } piece)
        {
            return [];
        }

        if (element.Attr("anchor-type") == "as-char")
        {
            return [piece is { Picture: { } picture, Shape: null, Line: null, Fill: null } && piece.Padding == default ? picture with { Turn = piece.Turn } : piece with { InLine = true }];
        }

        return [Placed(piece, element, _styles.Find("graphic", element.Attr("style-name")).Own)];
    }

    private FloatPiece? Thing(XElement element, string? link, int depth)
    {
        if (depth > MostDepth * 4)
        {
            return null;
        }

        var style = _styles.Find("graphic", element.Attr("style-name"));
        if (element.Attr("display") is "none" or "printer-none")
        {
            return null;
        }

        var kind = element.Name.LocalName;
        if (kind == "g")
        {
            return Group(element, link, depth);
        }

        if (kind == "control")
        {
            return Control(element, style);
        }

        if (kind is not ("frame" or "rect" or "ellipse" or "circle" or "line" or "polyline" or "polygon" or "path" or "regular-polygon" or "connector" or "custom-shape" or "caption" or "measure"))
        {
            return null;
        }

        var area = Area(element, style.Own, out var turn, out var flip);
        var piece = new FloatPiece(Math.Max(Thin, area.Width), Math.Max(Thin, area.Height)) { X = area.Left, Y = area.Top, Turn = turn, Fill = FillOf(style.Own), Line = LineOf(style.Own, kind == "frame"), Padding = default };
        piece = kind switch
        {
            "frame" => Frame(element, piece, style, link, depth),
            "line" or "connector" or "measure" => piece with { Preset = "line", Fill = null, FlipX = flip.X, FlipY = flip.Y },
            "ellipse" or "circle" => piece with { Preset = "ellipse" },
            "rect" when Points(element.Attr("corner-radius")) is > 0 and var round => piece with { Preset = "roundRect", Adjust = new Dictionary<string, double> { ["adj"] = Math.Min(50_000, round / Math.Max(1, Math.Min(area.Width, area.Height)) * 100_000) } },
            "polyline" or "polygon" or "path" => piece with { Drawn = Path(element, area), Fill = kind == "polyline" ? null : piece.Fill },
            "custom-shape" => Custom(element, piece),
            _ => piece,
        };

        if (kind != "frame" && element.Elements().Any(e => e.Name.LocalName is "p" or "list"))
        {
            var padding = PaddingOf(style.Own);
            var blocks = Inside(element, piece.Width - padding.Left - padding.Right, piece.Fill, depth, element.Attr("text-style-name"), style);
            if (blocks.Any(b => b is not FlowParagraph { Pieces.Count: 0 }))
            {
                piece = piece with { Blocks = blocks, Padding = padding, TextAt = At(style.Own), Grows = style.Own.Is("auto-grow-height") };
            }
        }

        return piece;
    }

    private static float? Points(string? text) => OdtLook.Points(text);

    private static Side At(OdtLook look) => (look["textarea-vertical-align"] ?? look["vertical-align"]) switch { "middle" or "justify" => Side.Center, "bottom" => Side.Right, _ => Side.Left };

    private static SKRect PaddingOf(OdtLook look) => new(
        Math.Max(0, look.Length("padding-left") ?? 7.1f), Math.Max(0, look.Length("padding-top") ?? 3.5f), Math.Max(0, look.Length("padding-right") ?? 7.1f), Math.Max(0, look.Length("padding-bottom") ?? 3.5f));

    /// <summary>Place and size, also of things that are given by two points or by a turn and a shift.</summary>
    private SKRect Area(XElement element, OdtLook look, out float turn, out (bool X, bool Y) flip)
    {
        turn = 0;
        flip = default;
        if (element.Attr("x1") is not null || element.Attr("x2") is not null)
        {
            var (x1, y1) = (Points(element.Attr("x1")) ?? 0, Points(element.Attr("y1")) ?? 0);
            var (x2, y2) = (Points(element.Attr("x2")) ?? 0, Points(element.Attr("y2")) ?? 0);
            flip = (x1 > x2, y1 > y2);
            return new SKRect(Math.Min(x1, x2), Math.Min(y1, y2), Math.Max(x1, x2), Math.Max(y1, y2));
        }

        var width = Size("width", look["horizontal-rel"] is "page" ? _page.PageWidth : _room);
        var tall = _page.PageHeight - _page.Top - _page.Bottom;
        var height = Size("height", look["vertical-rel"] is "page" ? _page.PageHeight : tall);
        if (element.Name.LocalName == "circle" && Points(element.Attr("r")) is > 0 and var r)
        {
            (width, height) = (r * 2, r * 2);
        }

        var (x, y) = (Points(element.Attr("x")) ?? (Points(element.Attr("cx")) - (width / 2)) ?? 0, Points(element.Attr("y")) ?? (Points(element.Attr("cy")) - (height / 2)) ?? 0);
        if (element.Attr("transform") is { Length: < 1000 } transform)
        {
            // Turned about the corner first and then moved, in the order they are written.
            var matrix = SKMatrix.CreateIdentity();
            foreach (Match step in Moves().Matches(transform))
            {
                var parts = step.Groups[2].Value.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries);
                switch (step.Groups[1].Value)
                {
                    case "rotate" when float.TryParse(parts.FirstOrDefault(), NumberStyles.Float, CultureInfo.InvariantCulture, out var angle) && float.IsFinite(angle):
                        turn -= angle * 180 / MathF.PI;
                        matrix = matrix.PostConcat(SKMatrix.CreateRotation(-angle));
                        break;
                    case "translate":
                        matrix = matrix.PostConcat(SKMatrix.CreateTranslation(Points(parts.ElementAtOrDefault(0)) ?? 0, Points(parts.ElementAtOrDefault(1)) ?? 0));
                        break;
                }
            }

            var middle = matrix.MapPoint(x + (width / 2), y + (height / 2));
            (x, y) = (middle.X - (width / 2), middle.Y - (height / 2));
            turn = ((turn % 360) + 360) % 360;
        }

        return SKRect.Create(Math.Clamp(x, -20_000, 20_000), Math.Clamp(y, -20_000, 20_000), width, height);

        float Size(string name, float relative)
        {
            var size = OdtLook.Percent(element.Attr("rel-" + name)) is > 0 and var part ? relative * Math.Min(part, 5) : Points(element.Attr(name)) ?? 0;
            return Math.Clamp(size, 0, 15_000);
        }
    }

    [GeneratedRegex(@"([a-zA-Z]+)\s*\(([^)]*)\)", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Moves();

    private static SKColor? FillOf(OdtLook look)
    {
        var kind = look["fill"];
        var color = kind switch
        {
            "none" => null,
            null => OdtLook.Color(look["background-color"]) ?? (look["fill-color"] is null ? null : OdtLook.Color(look["fill-color"])),
            _ => OdtLook.Color(look["fill-color"]) ?? OdtLook.Color(look["background-color"]) ?? new SKColor(0xCF, 0xE7, 0xF5),
        };
        var part = OdtLook.Percent(look["opacity"]) ?? (1 - (OdtLook.Percent(look["background-transparency"]) ?? 0));
        return color is { } c && part > 0 ? c.WithAlpha((byte)Math.Clamp(part * 255, 0, 255)) : null;
    }

    private static Edge? LineOf(OdtLook look, bool frame)
    {
        if (look["stroke"] is { } stroke && stroke != "none")
        {
            return new Edge(Math.Clamp(look.Length("stroke-width") ?? 0, 0.25f, 200), OdtLook.Color(look["stroke-color"]) ?? SKColors.Black, stroke == "dash" ? EdgeKind.Dashed : EdgeKind.Solid);
        }

        // Boxes have borders like paragraphs, on all sides or some; here the same line goes all around.
        if (frame && look.Edges() is { Top.Width: > 0, Bottom.Width: > 0, Left.Width: > 0 } edges)
        {
            return edges.Top;
        }

        return !frame && look["stroke"] is null && look["stroke-color"] is not null ? new Edge(Math.Max(0.25f, look.Length("stroke-width") ?? 0), OdtLook.Color(look["stroke-color"]) ?? SKColors.Black) : null;
    }

    private FloatPiece Frame(XElement element, FloatPiece piece, OdtStyle style, string? link, int depth)
    {
        if (element.Child("text-box") is { } box)
        {
            var padding = style.Own.Padding();
            var least = Points(box.Attr("min-height"));
            var width = piece.Width;
            var fits = width <= 1;
            var blocks = Inside(box, fits ? _room : width - padding.Left - padding.Right, piece.Fill, depth, null, null);
            if (fits)
            {
                // As wide as its text.
                var most = blocks.OfType<FlowParagraph>().Select(p => new SetText(p.Pieces, p.Setting with { Side = Side.Left }, p.End).Widths().Most).DefaultIfEmpty(0).Max();
                width = Math.Clamp(most + 1 + padding.Left + padding.Right, Points(box.Attr("min-width")) ?? 5, Math.Max(5, _room));
            }

            var grows = least is not null || piece.Height <= 1 || style.Own.Is("auto-grow-height");
            return piece with
            {
                Width = width,
                Height = Math.Max(piece.Height, Math.Max(0, least ?? 0)),
                Blocks = blocks.Count == 0 ? [new FlowParagraph([])] : blocks,
                Padding = padding,
                Grows = grows,
                TextAt = At(style.Own),
            };
        }

        // The first form of the picture that this app can show. The rest are the same picture in other formats.
        var alt = (element.Child("desc") ?? element.Child("title"))?.Value ?? string.Empty;
        byte[]? bytes = null;
        foreach (var image in element.Children("image"))
        {
            var own = image.Child("binary-data") is { } data ? Decode(data.Value) : PictureBytes(image.Attr("href"));
            if (own is not null && IsKnown(own))
            {
                bytes = own;
                break;
            }

            bytes ??= own;
        }

        if ((bytes is null || !IsKnown(bytes)) && element.Child("object") is { } inner && Chart(inner, piece) is { } chart)
        {
            return chart;
        }

        var pad = style.Own.Padding();
        var picture = new PicturePiece(bytes ?? [], piece.Width - pad.Left - pad.Right, piece.Height - pad.Top - pad.Bottom, alt, Clip(style.Own["clip"], bytes), link);
        return piece with { Picture = picture };

        static byte[]? Decode(string text)
        {
            var made = new byte[(text.Length / 4 * 3) + 3];
            return Convert.TryFromBase64String(text, made, out var count) ? made[..count] : null;
        }
    }

    private static bool IsKnown(byte[] bytes) => TextFiles.Pictures.Format(bytes) is not null || bytes.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xD7, 0xCD, 0xC6, 0x9A]) || bytes.AsSpan().StartsWith((ReadOnlySpan<byte>)[1, 0, 0, 0])
        || (bytes.Length > 18 && bytes[0] is 1 or 2 && bytes[1] == 0 && bytes[2] == 9 && bytes[3] == 0);

    /// <summary>"rect(1cm, 0cm, 0cm, 2cm)" cuts at the top, right, bottom and left, in the picture's own size.</summary>
    private static SKRect Clip(string? clip, byte[]? bytes)
    {
        if (clip is null || bytes is null || !clip.StartsWith("rect(", StringComparison.Ordinal))
        {
            return default;
        }

        var parts = clip[5..].TrimEnd(')').Split([',', ' '], StringSplitOptions.RemoveEmptyEntries).Select(p => Points(p) ?? 0).ToList();
        if (parts.Count != 4 || parts.All(p => Math.Abs(p) < 0.05f) || SizeOf(bytes) is not { Width: > 0, Height: > 0 } size)
        {
            return default;
        }

        float Part(float cut, float of) => Math.Clamp(cut / of, -1, 0.98f);
        return new SKRect(Part(parts[3], size.Width), Part(parts[0], size.Height), Part(parts[1], size.Width), Part(parts[2], size.Height));

    }

    /// <summary>The picture's own size in points, which cuts are measured in.</summary>
    internal static SKSize? SizeOf(byte[] bytes)
    {
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data);
        if (codec is null)
        {
            return Drawing.Load(bytes) is { } drawing ? new SKSize(drawing.Width, drawing.Height) : null;
        }

        var (across, down) = Dots(bytes);
        return new SKSize(codec.Info.Width * 72 / across, codec.Info.Height * 72 / down);
    }

    /// <summary>Dots to the inch as the picture says itself, or 96.</summary>
    private static (float Across, float Down) Dots(byte[] bytes)
    {
        try
        {
            Images.MagickSetup.Ensure();
            var info = new ImageMagick.MagickImageInfo(bytes, new ImageMagick.MagickReadSettings { Format = TextFiles.Pictures.Format(bytes) ?? ImageMagick.MagickFormat.Png });
            var density = info.Density;
            var unit = density?.Units == ImageMagick.DensityUnit.PixelsPerCentimeter ? 2.54f : 1;
            return density is { X: > 0, Y: > 0 } && density.Units != ImageMagick.DensityUnit.Undefined ? ((float)density.X * unit, (float)density.Y * unit) : (96, 96);
        }
        catch (ImageMagick.MagickException)
        {
            return (96, 96);
        }
    }

    /// <summary>The text of a box, which has its own width and colour around it.</summary>
    /// <param name="shape">For text that stands in a shape itself and takes over its look.</param>
    private List<FlowBlock> Inside(XElement element, float room, SKColor? fill, int depth, string? usual, OdtStyle? shape)
    {
        var (before, behind) = (_room, _behind);
        (_room, _behind) = (Math.Max(5, room), fill ?? behind);
        var sink = new Sink(main: false);
        _inside++;
        if (shape is not null)
        {
            foreach (var paragraph in element.Elements().Where(e => e.Name.LocalName == "p" && e.Attr("style-name") is null && usual is not null).ToList())
            {
                paragraph.SetAttributeValue(paragraph.Name.Namespace + "style-name", usual);
            }

            foreach (var part in element.Elements().Where(e => e.Name.LocalName is "p" or "list").ToList())
            {
                Walk(new XElement("holder", part), sink, null, 0);
            }
        }
        else
        {
            Walk(element, sink, null, 0);
        }

        _inside--;
        (_room, _behind) = (before, behind);
        return sink.Blocks;
    }

    private FloatPiece? Group(XElement element, string? link, int depth)
    {
        var parts = element.Elements().Select(e => Thing(e.Name.LocalName == "a" ? e.Elements().FirstOrDefault() ?? e : e, link, depth + 1)).OfType<FloatPiece>().ToList();
        if (parts.Count == 0)
        {
            return null;
        }

        var area = SKRect.Create(parts[0].X, parts[0].Y, parts[0].Width, parts[0].Height);
        foreach (var part in parts)
        {
            area.Union(SKRect.Create(part.X, part.Y, part.Width, part.Height));
        }

        return new FloatPiece(Math.Max(Thin, area.Width), Math.Max(Thin, area.Height)) { X = area.Left, Y = area.Top, Padding = default, Parts = [.. parts.Select(p => p with { X = p.X - area.Left, Y = p.Y - area.Top })] };
    }

    /// <summary>Boxes to fill in, as they look when printed.</summary>
    private FloatPiece? Control(XElement element, OdtStyle style)
    {
        if (element.Attr("control") is not { } id || !_controls.TryGetValue(id, out var control))
        {
            return null;
        }

        var kind = control.Name.LocalName;
        var text = control.Attr("current-value") ?? control.Attr("value") ?? control.Attr("label") ?? string.Empty;
        if (kind is "checkbox" or "radio")
        {
            var on = (control.Attr("current-state") ?? control.Attr("state") ?? control.Attr("current-selected") ?? control.Attr("selected")) is "checked" or "true";
            text = (kind == "radio" ? on ? "◉ " : "○ " : on ? "☒ " : "☐ ") + (control.Attr("label") ?? string.Empty);
        }

        var area = Area(element, style.Own, out _, out _);
        var look = LookOf(style.Text, Letters.Latin, null) with { Size = Math.Clamp(style.Text.Length("font-size") ?? 10, 4, 40), Font = kind is "checkbox" or "radio" ? "Segoe UI Symbol" : FontBook.Default };
        return new FloatPiece(Math.Max(Thin, area.Width), Math.Max(Thin, area.Height))
        {
            X = area.Left,
            Y = area.Top,
            Blocks = text.Length == 0 ? [] : [new FlowParagraph([new TextPiece(text, look)]) { End = look }],
            Padding = new SKRect(2, 0, 2, 0),
            TextAt = Side.Center,
            Line = kind is "checkbox" or "radio" or "fixed-text" ? null : new Edge(0.5f, SKColors.Gray),
        };
    }

    // Forms.

    private static PathOutline? Path(XElement element, SKRect area)
    {
        var box = (element.Attr("viewBox") ?? string.Empty).Split([' ', ','], StringSplitOptions.RemoveEmptyEntries).Select(n => float.TryParse(n, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && float.IsFinite(v) ? v : 0).ToList();
        SKPath? path = null;
        if (element.Attr("d") is { Length: < 2_000_000 } drawn)
        {
            path = SKPath.ParseSvgPathData(drawn);
        }
        else if (element.Attr("points") is { Length: < 2_000_000 } points)
        {
            path = SKPath.ParseSvgPathData("M" + string.Join(" L", points.Split(' ', StringSplitOptions.RemoveEmptyEntries)) + (element.Name.LocalName == "polygon" ? "Z" : string.Empty));
        }

        if (path is null)
        {
            return null;
        }

        using var _ = path;
        var bounds = path.Bounds;
        var (left, top) = box.Count == 4 ? (box[0], box[1]) : (bounds.Left, bounds.Top);
        var (width, height) = box is [_, _, > 0, > 0] ? (box[2], box[3]) : (Math.Max(bounds.Width, 0.01f), Math.Max(bounds.Height, 0.01f));
        SKPoint At(SKPoint p) => new(p.X - left, p.Y - top);
        var steps = new List<Step>();
        using var iterator = path.CreateRawIterator();
        var points4 = new SKPoint[4];
        for (var verb = iterator.Next(points4); verb != SKPathVerb.Done && steps.Count < 200_000; verb = iterator.Next(points4))
        {
            switch (verb)
            {
                case SKPathVerb.Move:
                    steps.Add(Layout.Shapes.Step.Move(At(points4[0]).X, At(points4[0]).Y));
                    break;
                case SKPathVerb.Line:
                    steps.Add(Layout.Shapes.Step.Line(At(points4[1]).X, At(points4[1]).Y));
                    break;
                case SKPathVerb.Quad or SKPathVerb.Conic:
                    var (a, b, c) = (At(points4[0]), At(points4[1]), At(points4[2]));
                    steps.Add(Layout.Shapes.Step.Curve(new SKPoint(a.X + ((b.X - a.X) * 2 / 3), a.Y + ((b.Y - a.Y) * 2 / 3)), new SKPoint(c.X + ((b.X - c.X) * 2 / 3), c.Y + ((b.Y - c.Y) * 2 / 3)), c));
                    break;
                case SKPathVerb.Cubic:
                    steps.Add(Layout.Shapes.Step.Curve(At(points4[1]), At(points4[2]), At(points4[3])));
                    break;
                case SKPathVerb.Close:
                    steps.Add(Layout.Shapes.Step.Close());
                    break;
            }
        }

        return steps.Count == 0 ? null : new PathOutline([new OutlinePath(steps, width, height)]);
    }

    private static FloatPiece Custom(XElement element, FloatPiece piece)
    {
        var form = element.Child("enhanced-geometry");
        var name = form.Attr("type") ?? "rectangle";
        var preset = name.StartsWith("ooxml-", StringComparison.Ordinal) ? name[6..] : name switch
        {
            "rectangle" => "rect",
            "round-rectangle" => "roundRect",
            "isosceles-triangle" => "triangle",
            "right-triangle" => "rtTriangle",
            "trapezoid" => "trapezoid",
            "ring" => "donut",
            "right-arrow" => "rightArrow",
            "left-arrow" => "leftArrow",
            "up-arrow" => "upArrow",
            "down-arrow" => "downArrow",
            "left-right-arrow" => "leftRightArrow",
            "up-down-arrow" => "upDownArrow",
            "pentagon-right" => "homePlate",
            "cross" => "plus",
            "sun" => "sun",
            "star5" => "star5",
            "star4" => "star4",
            "star6" => "star6",
            "star8" => "star8",
            "star24" => "star24",
            "smiley" => "smileyFace",
            "rectangular-callout" => "wedgeRectCallout",
            "round-rectangular-callout" => "wedgeRoundRectCallout",
            "round-callout" => "wedgeEllipseCallout",
            "cloud-callout" => "cloudCallout",
            "flowchart-process" => "flowChartProcess",
            "flowchart-alternate-process" => "flowChartAlternateProcess",
            "flowchart-decision" => "flowChartDecision",
            "flowchart-data" => "flowChartInputOutput",
            "flowchart-terminator" => "flowChartTerminator",
            "flowchart-document" => "flowChartDocument",
            "flowchart-connector" => "flowChartConnector",
            _ => name,
        };
        if (!PresetForms.Has(preset))
        {
            // A form of its own; many are written with numbers only.
            return piece with { Drawn = Enhanced(form) };
        }

        Dictionary<string, double>? adjust = null;
        var values = (form.Attr("modifiers") ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var usual = PresetForms.Usual(preset);
        if (name.StartsWith("ooxml-", StringComparison.Ordinal) && values.Length == usual.Count && usual.Count > 0)
        {
            adjust = [];
            for (var i = 0; i < usual.Count; i++)
            {
                adjust[usual[i].Name] = double.TryParse(values[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) ? v : usual[i].Value;
            }
        }

        return piece with
        {
            Preset = preset,
            Adjust = adjust,
            FlipX = form.Attr("mirror-horizontal") == "true",
            FlipY = form.Attr("mirror-vertical") == "true",
        };
    }

    /// <summary>"M 0 0 L 21600 0 21600 21600 Z N". Forms that need sums stay a plain box.</summary>
    private static PathOutline? Enhanced(XElement? form)
    {
        if (form.Attr("enhanced-path") is not { Length: < 500_000 } text || text.Any(c => c is '?' or '$' || (char.IsLetter(c) && c is not ('M' or 'L' or 'C' or 'Z' or 'N' or 'F' or 'S'))))
        {
            return null;
        }

        var stand = new XElement("path", new XAttribute("d", text.Replace("N", string.Empty, StringComparison.Ordinal).Replace("F", string.Empty, StringComparison.Ordinal).Replace("S", string.Empty, StringComparison.Ordinal)));
        if (form.Attr("viewBox") is { } box)
        {
            stand.SetAttributeValue("viewBox", box);
        }

        return Path(stand, default);
    }

    // Places.

    private FloatPiece Placed(FloatPiece piece, XElement element, OdtLook look)
    {
        var wrap = look["wrap"];
        var isShape = element.Name.LocalName is not "frame";
        var box = SKRect.Create(piece.X, piece.Y, piece.Width, piece.Height);
        piece = piece with
        {
            Wrap = wrap switch { "none" => Wrap.Above, "run-through" => Wrap.None, null => isShape ? Wrap.None : Wrap.Above, _ => Wrap.Around },
            Behind = look["run-through"] == "background" && wrap is "run-through" or null,
            Away = new SKRect(Math.Max(0, look.Length("margin-left") ?? 0), Math.Max(0, look.Length("margin-top") ?? 0), Math.Max(0, look.Length("margin-right") ?? 0), Math.Max(0, look.Length("margin-bottom") ?? 0)),
        };

        var side = look["horizontal-pos"] switch { "left" or "inside" => Side.Left, "center" => Side.Center, "right" or "outside" => Side.Right, _ => (Side?)null };
        var anchor = element.Attr("anchor-type");
        var across = look["horizontal-rel"] ?? (anchor == "page" ? "page" : "paragraph");
        piece = across switch
        {
            "page" => piece with { AcrossFrom = Reference.Page, Across = side, X = box.Left },
            "page-content" => piece with { AcrossFrom = Reference.Margin, Across = side, X = box.Left },
            "page-start-margin" => Strip(0, _page.Left),
            "page-end-margin" => Strip(_page.PageWidth - _page.Right, _page.Right),
            _ => piece with { AcrossFrom = Reference.Column, Across = side, X = box.Left },
        };

        var down = look["vertical-pos"] switch { "top" => Side.Left, "middle" => Side.Center, "bottom" => Side.Right, _ => (Side?)null };
        var under = look["vertical-rel"] ?? (anchor == "page" ? "page" : "paragraph");
        return under switch
        {
            "page" => piece with { DownFrom = Reference.Page, Down = down, Y = box.Top },
            "page-content" => piece with { DownFrom = Reference.Margin, Down = down, Y = box.Top },

            // Beside a paragraph it starts at the top; "below" would need the height of the paragraph.
            _ => piece with { DownFrom = Reference.Paragraph, Down = null, Y = down is null ? box.Top : 0 },
        };

        FloatPiece Strip(float start, float wide) => piece with
        {
            AcrossFrom = Reference.Page,
            Across = null,
            X = start + side switch { null => box.Left, Side.Center => (wide - piece.Width) / 2, Side.Right => wide - piece.Width, _ => 0 },
        };
    }

    // Objects.

    private XElement? ObjectOf(XElement? inner)
    {
        if (inner is null)
        {
            return null;
        }

        if (inner.Elements().FirstOrDefault(e => e.Name.LocalName is "math" or "document") is { } inline)
        {
            return inline;
        }

        return inner.Attr("href") is { } target && !target.Contains(':', StringComparison.Ordinal) ? _zip.Xml(ZipGuard.Resolve(string.Empty, target.TrimEnd('/') + "/content.xml"))?.Root : null;
    }

    private List<Piece>? Equation(XElement frame)
    {
        // The picture of it that comes along is in a format of LibreOffice's own.
        if (frame.Child("object") is not { } inner || ObjectOf(inner) is not { Name.LocalName: "math" } math)
        {
            return null;
        }

        var size = Math.Clamp((Points(frame.Attr("height")) ?? 14) * 0.85f, 9, 12);
        return MathMl.Read(math, new Look { Font = "Cambria Math", Size = size });
    }

    private FloatPiece? Chart(XElement inner, FloatPiece piece)
    {
        if (ObjectOf(inner) is not { } document || document.Descendants().FirstOrDefault(e => e.Name.LocalName == "chart" && e.Attr("class") is not null) is not { } chart)
        {
            return null;
        }

        if (OdfChart.Read(document) is { } drawn)
        {
            return piece with { Shape = drawn.Draw, Picture = new PicturePiece([], piece.Width, piece.Height, OdfChart.Words(drawn)) };
        }

        // A kind that nothing here draws: its words and numbers.
        var look = new Look { Font = "Arial", Size = 9, Color = new SKColor(0x40, 0x40, 0x40) };
        var blocks = new List<FlowBlock>();
        if (chart.Child("title") is { } title)
        {
            blocks.Add(new FlowParagraph([new TextPiece(Plain(title.Value), look with { Size = 13 })]) { Setting = Setting.Default with { Side = Side.Center }, After = 6 });
        }

        foreach (var row in chart.Child("table")?.Descendants().Where(e => e.Name.LocalName == "table-row").Take(40) ?? [])
        {
            blocks.Add(new FlowParagraph([new TextPiece(string.Join("   ", row.Children("table-cell").Take(20).Select(c => Plain(c.Value)).Where(v => v.Length > 0)), look)]) { After = 2 });
        }

        return piece with { Blocks = blocks, Line = new Edge(0.5f, new SKColor(0xBF, 0xBF, 0xBF)), Fill = SKColors.White, Padding = new SKRect(7.2f, 3.6f, 7.2f, 3.6f) };
    }
}
