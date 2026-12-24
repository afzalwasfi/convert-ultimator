using System.Globalization;
using System.Xml.Linq;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Layout.Charts;
using ConvertUltimator.Core.Converters.Documents.Layout.Shapes;
using ConvertUltimator.Core.Converters.Documents.Slides.Pptx;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Words;

// Pictures, shapes and text boxes: DrawingML, and the older VML.
internal sealed partial class DocxFlowReader
{
    private const float Thin = 0.01f;

    private static readonly SKRect UsualPadding = new(7.2f, 3.6f, 7.2f, 3.6f);

    /// <summary>What a drawing leaves in the text: a picture or box in the line, or something with its own place.</summary>
    private List<Piece> Drawn(XElement drawing, string? link, int depth)
    {
        var pieces = new List<Piece>();
        if (depth > MostDepth)
        {
            return pieces;
        }

        if (drawing.Name.LocalName == "drawing")
        {
            foreach (var place in drawing.Elements())
            {
                if (Modern(place, link, depth) is { } piece)
                {
                    pieces.Add(piece);
                }
            }

            return pieces;
        }

        foreach (var shape in drawing.Elements())
        {
            if (Vml(shape, null, depth) is { } piece)
            {
                pieces.Add(piece is { InLine: true, Picture: { } picture, Shape: null, Line: null, Fill: null, Blocks.Count: 0 } ? picture with { Link = link } : piece);
            }
        }

        return pieces;
    }

    // DrawingML.

    private Piece? Modern(XElement place, string? link, int depth)
    {
        var extent = place.Child("extent");
        var (width, height) = (WordXml.Emu(extent.Attr("cx")), WordXml.Emu(extent.Attr("cy")));
        var about = place.Child("docPr");
        if (about.Switch("hidden") == true || about.Attr("hidden") is "1" or "true")
        {
            return null;
        }

        var click = about.Child("hlinkClick").Attr("id") is { } id && _part.Links.TryGetValue(id, out var known) && known.External ? known.Target : null;
        var alt = about.Attr("descr") ?? about.Attr("title") ?? string.Empty;
        var data = place.Path("graphic", "graphicData");
        if (data?.Elements().Select(e => Graphic(e, width, height, alt, click ?? link, depth)).FirstOrDefault(p => p is not null) is not { } piece)
        {
            return null;
        }

        if (place.Name.LocalName == "inline")
        {
            return piece is { Picture: { } picture, Shape: null, Line: null, Fill: null } ? picture : piece with { InLine = true };
        }

        piece = Sized(piece, place);
        var wrap = place.Elements().FirstOrDefault(e => e.Name.LocalName.StartsWith("wrap", StringComparison.Ordinal))?.Name.LocalName;
        float Away(string side) => WordXml.Emu(place.Attr(side));
        piece = piece with
        {
            Wrap = wrap switch { "wrapSquare" or "wrapTight" or "wrapThrough" => Wrap.Around, "wrapTopAndBottom" => Wrap.Above, _ => Wrap.None },
            Behind = place.Attr("behindDoc") is { } behind && WordXml.IsOn(behind),
            Away = new SKRect(Away("distL"), Away("distT"), Away("distR"), Away("distB")),
        };
        return Across(Down(piece, place.Child("positionV")), place.Child("positionH"));
    }

    /// <summary>Sizes that are a part of the page or its margins.</summary>
    private FloatPiece Sized(FloatPiece piece, XElement place)
    {
        var (inside, tall) = (_page.PageWidth - _page.Left - _page.Right, _page.PageHeight - Math.Abs(_page.Top) - Math.Abs(_page.Bottom));
        var (across, down) = (place.Child("sizeRelH"), place.Child("sizeRelV"));
        if (WordXml.Whole(across.Child("pctWidth")?.Value) is > 0 and var w)
        {
            piece = piece with { Width = w / 100_000f * (across.Attr("relativeFrom") switch { "page" => _page.PageWidth, "leftMargin" or "outsideMargin" or "insideMargin" => _page.Left, "rightMargin" => _page.Right, _ => inside }) };
        }

        if (WordXml.Whole(down.Child("pctHeight")?.Value) is > 0 and var h)
        {
            piece = piece with { Height = h / 100_000f * (down.Attr("relativeFrom") switch { "page" => _page.PageHeight, "topMargin" => Math.Abs(_page.Top), "bottomMargin" => Math.Abs(_page.Bottom), _ => tall }) };
        }

        return piece;
    }

    private FloatPiece Across(FloatPiece piece, XElement? position)
    {
        var from = position.Attr("relativeFrom") ?? "column";
        var offset = WordXml.Emu(position.Child("posOffset")?.Value);
        var side = SideOf(position.Child("align")?.Value.Trim());
        if (WordXml.Whole(position.Child("pctPosHOffset")?.Value) is not 0 and var part)
        {
            offset = part / 100_000f * (from == "page" ? _page.PageWidth : _page.PageWidth - _page.Left - _page.Right);
        }

        return from switch
        {
            "page" => piece with { AcrossFrom = Reference.Page, X = offset, Across = side },
            "margin" => piece with { AcrossFrom = Reference.Margin, X = offset, Across = side },
            "leftMargin" or "insideMargin" => InStrip(0, _page.Left),
            "rightMargin" or "outsideMargin" => InStrip(_page.PageWidth - _page.Right, _page.Right),
            _ => piece with { AcrossFrom = Reference.Column, X = offset, Across = side },
        };

        FloatPiece InStrip(float start, float wide) => piece with { AcrossFrom = Reference.Page, Across = null, X = start + Aligned(side, offset, wide, piece.Width) };
    }

    private FloatPiece Down(FloatPiece piece, XElement? position)
    {
        var from = position.Attr("relativeFrom") ?? "paragraph";
        var offset = WordXml.Emu(position.Child("posOffset")?.Value);
        var side = SideOf(position.Child("align")?.Value.Trim());
        if (WordXml.Whole(position.Child("pctPosVOffset")?.Value) is not 0 and var part)
        {
            offset = part / 100_000f * (from == "page" ? _page.PageHeight : _page.PageHeight - Math.Abs(_page.Top) - Math.Abs(_page.Bottom));
        }

        return from switch
        {
            "page" => piece with { DownFrom = Reference.Page, Y = offset, Down = side },
            "margin" => piece with { DownFrom = Reference.Margin, Y = offset, Down = side },
            "topMargin" or "insideMargin" => InStrip(0, Math.Abs(_page.Top)),
            "bottomMargin" or "outsideMargin" => InStrip(_page.PageHeight - Math.Abs(_page.Bottom), Math.Abs(_page.Bottom)),
            _ => piece with { DownFrom = Reference.Paragraph, Y = offset, Down = side },
        };

        FloatPiece InStrip(float start, float tall) => piece with { DownFrom = Reference.Page, Down = null, Y = start + Aligned(side, offset, tall, piece.Height) };
    }

    private static float Aligned(Side? side, float offset, float room, float size) => side switch
    {
        null => offset,
        Side.Center => (room - size) / 2,
        Side.Right => room - size,
        _ => 0,
    };

    /// <summary>A picture, shape, group or chart, without its place.</summary>
    private FloatPiece? Graphic(XElement e, float width, float height, string alt, string? link, int depth) => depth > MostDepth ? null : e.Name.LocalName switch
    {
        "pic" => Photo(e, width, height, alt, link),
        "wsp" or "sp" or "cxnSp" => Shape(e, width, height, depth),
        "wgp" or "grpSp" or "wpc" or "lockedCanvas" => Group(e, width, height, alt, link, depth),
        "AlternateContent" => WordXml.Choice(e)?.Elements().Select(x => Graphic(x, width, height, alt, link, depth + 1)).FirstOrDefault(p => p is not null),
        "chart" => Chart(e, width, height, alt),
        "relIds" => Diagram(width, height, depth),
        _ => null,
    };

    private FloatPiece? Photo(XElement e, float width, float height, string alt, string? link)
    {
        var blip = e.Path("blipFill", "blip");
        var look = e.Child("spPr");
        if (PictureBytes(blip.Attr("embed")) is not { } bytes)
        {
            if (blip is null)
            {
                return null;
            }

            // The picture is somewhere else and is never fetched; its place and description stay.
            bytes = [];
        }

        var cut = e.Path("blipFill", "srcRect");
        float Cut(string side) => Math.Clamp(WordXml.Whole(cut.Attr(side)) / 100_000f, -1, 0.98f);
        var turn = WordXml.Whole(look.Child("xfrm").Attr("rot")) / 60_000f;
        var picture = new PicturePiece(bytes, width, height, alt.Length > 0 ? alt : e.Path("nvPicPr", "cNvPr").Attr("descr") ?? string.Empty, new SKRect(Cut("l"), Cut("t"), Cut("r"), Cut("b")), link, turn);
        return new FloatPiece(width, height) { Picture = picture, Line = LineOf(look.Child("ln"), null), Padding = default };
    }

    private Edge? LineOf(XElement? line, XElement? style)
    {
        var usual = style.Child("lnRef") is { } reference ? _theme.Line(WordXml.Whole(reference.Attr("idx"))) : null;
        if (line.Child("noFill") is not null || (line is null && usual is null))
        {
            return null;
        }

        var own = _theme.Drawn(style.Child("lnRef"));
        var color = _theme.Fill(line, own) ?? (usual is null ? null : _theme.Fill(usual, own));
        if (color is null || color.Value.Alpha == 0)
        {
            return null;
        }

        var width = WordXml.Emu(line.Attr("w") ?? usual.Attr("w") ?? "9525");
        var kind = (line.Child("prstDash") ?? usual.Child("prstDash")).Attr("val") switch
        {
            null or "solid" => EdgeKind.Solid,
            "dot" or "sysDot" => EdgeKind.Dotted,
            _ => EdgeKind.Dashed,
        };
        return new Edge(Math.Max(0.25f, width), color.Value, line.Attr("cmpd") is "dbl" ? EdgeKind.Double : kind);
    }

    private FloatPiece Shape(XElement e, float width, float height, int depth)
    {
        var (look, style, body) = (e.Child("spPr"), e.Child("style"), e.Child("bodyPr") ?? e.Path("txBody", "bodyPr"));
        var place = look.Child("xfrm");
        var preset = look.Child("prstGeom").Attr("prst");
        var form = Outlines.Read([look], new SKRect(0, 0, width, height));
        var line = preset is "line" || (preset?.Contains("Connector", StringComparison.Ordinal) ?? false);

        // Without a fill of its own it has the one its style names, which can also be none.
        var fill = look.Child("noFill") is not null || line ? null
            : _theme.Fill(look) ?? (style.Child("fillRef") is { } filling && WordXml.Whole(filling.Attr("idx")) is > 0 and var index ? _theme.Fill(WithParent(_theme.Filling(index)), _theme.Drawn(filling)) ?? _theme.Drawn(filling) : null);
        var picture = look.Path("blipFill", "blip") is { } blip && PictureBytes(blip.Attr("embed")) is { } bytes ? new PicturePiece(bytes, width, height) : null;

        var blocks = new List<FlowBlock>();
        var text = e.Path("txbx", "txbxContent");
        var padding = new SKRect(Inset("lIns", 7.2f), Inset("tIns", 3.6f), Inset("rIns", 7.2f), Inset("bIns", 3.6f));
        if (text is not null)
        {
            var color = _theme.Drawn(style.Child("fontRef"));
            blocks = Inside([.. text.Flat()], width - padding.Left - padding.Right, fill, color is null ? TableLook.None : new TableLook(new RunLook { Color = color, AutoColor = false }, []), depth);
        }
        else if (e.Child("txBody") is { } plain)
        {
            blocks = [.. plain.Children("p").Select(p => DrawnParagraph(p, _theme.Drawn(style.Child("fontRef"))))];
        }

        return new FloatPiece(Math.Max(Thin, width), Math.Max(Thin, height))
        {
            Preset = (form as PresetOutline)?.Name is null or "rect" ? null : preset,
            Adjust = (form as PresetOutline)?.Adjust,
            Drawn = form as PathOutline,
            FlipX = place.Attr("flipH") is { } fx && WordXml.IsOn(fx),
            FlipY = place.Attr("flipV") is { } fy && WordXml.IsOn(fy),
            Turn = WordXml.Whole(place.Attr("rot")) / 60_000f,
            Fill = fill is { Alpha: > 0 } ? fill : null,
            Line = LineOf(look.Child("ln"), style),
            Picture = picture,
            Blocks = blocks,
            Padding = blocks.Count == 0 ? default : padding,
            TextAt = body.Attr("anchor") switch { "ctr" => Side.Center, "b" => Side.Right, _ => Side.Left },
            Grows = body.Child("spAutoFit") is not null && blocks.Count > 0,
        };

        float Inset(string side, float usual) => body.Attr(side) is { } inset ? WordXml.Emu(inset) : usual;

        static XElement? WithParent(XElement? fill) => fill is null ? null : new XElement("fill", fill);
    }

    /// <summary>The text of a box, which has its own width and colour around it.</summary>
    private List<FlowBlock> Inside(IReadOnlyList<XElement> elements, float room, SKColor? fill, TableLook look, int depth)
    {
        var (before, behind) = (_room, _behind);
        (_room, _behind) = (Math.Max(5, room), fill ?? behind);
        var blocks = Blocks(elements, look, depth + 1);
        (_room, _behind) = (before, behind);
        return blocks;
    }

    private FloatPiece Group(XElement e, float width, float height, string alt, string? link, int depth)
    {
        var place = (e.Child("grpSpPr") ?? e.Child("wgp").Child("grpSpPr")).Child("xfrm");
        var (from, size) = (place.Child("chOff"), place.Child("chExt"));
        var (left, top) = (WordXml.Emu(from.Attr("x")), WordXml.Emu(from.Attr("y")));
        var (wide, tall) = (WordXml.Emu(size.Attr("cx")), WordXml.Emu(size.Attr("cy")));
        var (scaleX, scaleY) = (wide > 0 ? width / wide : 1, tall > 0 ? height / tall : 1);
        var parts = new List<FloatPiece>();
        foreach (var child in e.Flat())
        {
            _ct.ThrowIfCancellationRequested();
            var own = (child.Child("spPr") ?? child.Child("grpSpPr")).Child("xfrm") ?? child.Child("xfrm");
            if (own is null)
            {
                continue;
            }

            var (x, y) = (WordXml.Emu(own.Child("off").Attr("x")), WordXml.Emu(own.Child("off").Attr("y")));
            var (w, h) = (WordXml.Emu(own.Child("ext").Attr("cx")) * scaleX, WordXml.Emu(own.Child("ext").Attr("cy")) * scaleY);
            if (Graphic(child, w, h, alt, link, depth + 1) is { } part)
            {
                parts.Add(part with { X = (x - left) * scaleX, Y = (y - top) * scaleY });
            }
        }

        return new FloatPiece(Math.Max(Thin, width), Math.Max(Thin, height)) { Parts = parts, Padding = default, Turn = WordXml.Whole(place.Attr("rot")) / 60_000f };
    }

    /// <summary>A diagram comes with a drawing of itself.</summary>
    private FloatPiece? Diagram(float width, float height, int depth)
    {
        var target = _part.Links.Values.FirstOrDefault(l => !l.External && l.Type.EndsWith("/diagramDrawing", StringComparison.Ordinal)).Target;
        if (target is null || _zip.Xml(target)?.Root.Child("spTree") is not { } tree)
        {
            return null;
        }

        var before = _part;
        _part = Part(target);
        var group = Group(tree, width, height, string.Empty, null, depth + 1);
        _part = before;
        return group;
    }

    /// <summary>A paragraph of DrawingML text, as diagrams have it.</summary>
    private FlowParagraph DrawnParagraph(XElement paragraph, SKColor? color)
    {
        var properties = paragraph.Child("pPr");
        var usual = new Look { Font = _theme.Font("minorHAnsi") ?? FontBook.Default, Size = 18, Color = color ?? SKColors.Black };
        var pieces = new List<Piece>();
        foreach (var run in paragraph.Elements())
        {
            var p = run.Child("rPr");
            var font = p.Child("latin").Attr("typeface");
            var look = usual with
            {
                Size = p.Attr("sz") is { } size ? WordXml.Whole(size, 1800) / 100f : usual.Size,
                Bold = p.Attr("b") is { } b && WordXml.IsOn(b),
                Italic = p.Attr("i") is { } i && WordXml.IsOn(i),
                Color = _theme.Fill(p) ?? usual.Color,
                Font = font is null || font.StartsWith('+') ? font?.StartsWith("+mj", StringComparison.Ordinal) == true ? _theme.Font("majorHAnsi") ?? usual.Font : usual.Font : font,
            };
            if (run.Name.LocalName is "r" or "fld" && run.Child("t")?.Value is { Length: > 0 } text)
            {
                pieces.Add(new TextPiece(text, look));
            }
            else if (run.Name.LocalName == "br")
            {
                pieces.Add(new LinePiece(look));
            }
        }

        var line = WordXml.Whole(properties.Path("lnSpc", "spcPct").Attr("val"), 100_000) / 100_000f;
        return new FlowParagraph(pieces)
        {
            Setting = Setting.Default with { Side = properties.Attr("algn") switch { "ctr" => Side.Center, "r" => Side.Right, "just" => Side.Justify, _ => Side.Left }, Line = Math.Clamp(line, 0.5f, 5) },
            End = pieces.OfType<TextPiece>().LastOrDefault()?.Look ?? usual,
        };
    }

    private FloatPiece? Chart(XElement e, float width, float height, string alt)
    {
        if (e.Attributes().FirstOrDefault(a => a.Name.LocalName == "id")?.Value is not { } id || !_part.Links.TryGetValue(id, out var link) || link.External || _zip.Xml(link.Target)?.Root is not { } root)
        {
            return null;
        }

        if (ChartReader.Read(root, _theme.ForCharts) is { } drawn)
        {
            return new FloatPiece(width, height) { Shape = drawn.Draw, Picture = new PicturePiece([], width, height, alt.Length > 0 ? alt : OdfChart.Words(drawn)), Padding = default };
        }

        // A kind that nothing here draws: its words and numbers.
        var look = new Look { Font = _theme.Font("minorHAnsi") ?? FontBook.Default, Size = 9, Color = new SKColor(0x40, 0x40, 0x40) };
        var title = string.Concat(root.Path("chart", "title").Inside("tx")?.Descendants().Where(t => t.Name.LocalName is "t" or "v").Select(t => t.Value) ?? []);
        var blocks = new List<FlowBlock>();
        if (title.Length > 0 || alt.Length > 0)
        {
            blocks.Add(new FlowParagraph([new TextPiece(title.Length > 0 ? title : alt, look with { Size = 13 })]) { Setting = Setting.Default with { Side = Side.Center }, After = 6 });
        }

        foreach (var series in root.Descendants().Where(s => s.Name.LocalName == "ser").Take(12))
        {
            string[] Values(string name) => [.. series.Child(name)?.Descendants().Where(p => p.Name.LocalName == "pt").Take(12).Select(p => p.Child("v")?.Value ?? string.Empty) ?? []];
            var name = Values("tx").FirstOrDefault() ?? string.Empty;
            var (labels, values) = (Values("cat"), Values("val"));
            var text = string.Join(", ", values.Select((v, i) => (labels.ElementAtOrDefault(i) is { Length: > 0 } label ? label + ": " : string.Empty)
                + (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n.ToString("0.##", CultureInfo.InvariantCulture) : v)));
            blocks.Add(new FlowParagraph([new TextPiece(name.Length > 0 ? name + "  " : string.Empty, look with { Bold = true }), new TextPiece(text, look)]) { After = 3 });
        }

        return new FloatPiece(width, height) { Blocks = blocks, Line = new Edge(0.5f, new SKColor(0xBF, 0xBF, 0xBF)), Fill = SKColors.White };
    }

    // VML.

    private sealed record VmlGroup(float Left, float Top, float ScaleX, float ScaleY);

    private FloatPiece? Vml(XElement shape, VmlGroup? group, int depth)
    {
        var kind = shape.Name.LocalName;
        if (depth > MostDepth || kind is not ("shape" or "rect" or "oval" or "roundrect" or "line" or "group" or "polyline" or "arc" or "curve"))
        {
            return null;
        }

        var style = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in (shape.Attr("style") ?? string.Empty).Split(';'))
        {
            var colon = part.IndexOf(':');
            if (colon > 0)
            {
                style[part[..colon].Trim()] = part[(colon + 1)..].Trim();
            }
        }

        if (style.GetValueOrDefault("visibility") == "hidden" || style.GetValueOrDefault("display") == "none")
        {
            return null;
        }

        // In a group, numbers without a unit count in the group's own measure.
        float Size(string name, bool across) => style.TryGetValue(name, out var text)
            ? group is not null && float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n * (across ? group.ScaleX : group.ScaleY) : WordXml.Measure(text, 4 / 3f) ?? 0
            : 0;
        var (width, height) = (Size("width", true), Size("height", false));
        var (x, y) = group is null ? (Size("margin-left", true) + Size("left", true), Size("margin-top", false) + Size("top", false)) : (Size("left", true) - (group.Left * group.ScaleX), Size("top", false) - (group.Top * group.ScaleY));
        var (flipX, flipY) = (style.GetValueOrDefault("flip")?.Contains('x') == true, style.GetValueOrDefault("flip")?.Contains('y') == true);
        if (kind == "line")
        {
            var (from, to) = (Point(shape.Attr("from")), Point(shape.Attr("to")));
            (x, y, width, height) = (x + Math.Min(from.X, to.X), y + Math.Min(from.Y, to.Y), Math.Abs(from.X - to.X), Math.Abs(from.Y - to.Y));
            flipX = from.X > to.X;
            flipY = from.Y > to.Y;
        }

        if (shape.Attr("hr") is "t" or "true")
        {
            var percent = WordXml.Whole(shape.Attr("hrpct")) / 1000f;
            width = width > 0 ? width : _room * (percent is > 0 and <= 1 ? percent : 1);
        }

        var isText = shape.Attr("type")?.EndsWith("_t202", StringComparison.Ordinal) == true;
        var isPicture = shape.Child("imagedata") is not null;
        var fillColor = VmlColor(shape.Child("fill").Attr("color") ?? shape.Attr("fillcolor")) ?? SKColors.White;
        var opacity = shape.Child("fill").Attr("opacity") is { } o ? Fraction(o) : 1;
        var filled = !IsOff(shape.Attr("filled")) && !IsOff(shape.Child("fill").Attr("on")) && kind is not "line" and not "group" && !isPicture;
        var stroked = !IsOff(shape.Attr("stroked")) && !IsOff(shape.Child("stroke").Attr("on")) && kind != "group" && (!isPicture || shape.Attr("stroked") is not null);
        var line = !stroked ? null : new Edge(
            Math.Max(0.25f, WordXml.Measure(shape.Attr("strokeweight") ?? shape.Child("stroke").Attr("weight"), 12700) ?? 0.75f),
            VmlColor(shape.Attr("strokecolor") ?? shape.Child("stroke").Attr("color")) ?? SKColors.Black,
            shape.Child("stroke").Attr("dashstyle") switch { null or "solid" => EdgeKind.Solid, "1 1" or "dot" or "shortdot" => EdgeKind.Dotted, _ => EdgeKind.Dashed });

        var box = shape.Child("textbox");
        var insets = (box.Attr("inset") ?? string.Empty).Split(',');
        float Inset(int i, float usual) => insets.ElementAtOrDefault(i) is { Length: > 0 } inset ? WordXml.Measure(inset, 4 / 3f) ?? usual : usual;
        var padding = new SKRect(Inset(0, 7.2f), Inset(1, 3.6f), Inset(2, 7.2f), Inset(3, 3.6f));
        var fill = filled ? fillColor.WithAlpha((byte)Math.Clamp(opacity * 255, 0, 255)) : (SKColor?)null;
        var blocks = box.Child("txbxContent") is { } text ? Inside([.. text.Flat()], width - padding.Left - padding.Right, fill, TableLook.None, depth) : [];

        var parts = new List<FloatPiece>();
        if (kind == "group")
        {
            var (size, origin) = (Pair(shape.Attr("coordsize"), 1000), Pair(shape.Attr("coordorigin"), 0));
            var inner = new VmlGroup(origin.X, origin.Y, size.X == 0 ? 1 : width / size.X, size.Y == 0 ? 1 : height / size.Y);
            parts.AddRange(shape.Elements().Select(e => Vml(e, inner, depth + 1)).OfType<FloatPiece>());
        }

        PicturePiece? picture = null;
        if (shape.Child("imagedata") is { } image && (image.Attributes().FirstOrDefault(a => a.Name.LocalName is "id" or "pict" && a.Name.NamespaceName.Contains("relationships", StringComparison.Ordinal))?.Value ?? image.Attr("relid")) is { } id)
        {
            float Cut(string side) => image.Attr(side) is { } cut ? Math.Clamp(Fraction(cut), -1, 0.98f) : 0;
            if (PictureBytes(id) is { } bytes)
            {
                picture = new PicturePiece(bytes, width, height, shape.Attr("alt") ?? string.Empty, new SKRect(Cut("cropleft"), Cut("croptop"), Cut("cropright"), Cut("cropbottom")));
            }
        }

        var piece = new FloatPiece(Math.Max(Thin, width), Math.Max(Thin, height))
        {
            X = x,
            Y = y,
            InLine = group is null && style.GetValueOrDefault("position") is not ("absolute" or "relative"),
            Preset = kind switch { "oval" => "ellipse", "roundrect" => "roundRect", "line" => "line", _ => VmlPreset(shape.Attr("type")) },
            FlipX = flipX,
            FlipY = flipY,
            Fill = fill,
            Line = line,
            Picture = picture,
            Parts = parts,
            Blocks = blocks,
            Padding = blocks.Count == 0 ? default : padding,
            Turn = Degrees(style.GetValueOrDefault("rotation")),
            TextAt = style.GetValueOrDefault("v-text-anchor") switch { "middle" or "middle-center" => Side.Center, "bottom" => Side.Right, _ => Side.Left },
            Grows = isText && box.Attr("style")?.Contains("mso-fit-shape-to-text:t", StringComparison.OrdinalIgnoreCase) == true,
        };

        if (shape.Child("textpath").Attr("string") is { Length: > 0 } words)
        {
            piece = piece with { Fill = null, Line = null, Preset = null, Shape = WordArt(words, shape.Child("textpath").Attr("style"), fill ?? line?.Color ?? SKColors.Silver) };
        }

        if (piece.InLine || group is not null)
        {
            return piece;
        }

        var wrap = shape.Child("wrap").Attr("type");
        return piece with
        {
            Wrap = wrap switch { "square" or "tight" or "through" => Wrap.Around, "topAndBottom" => Wrap.Above, _ => Wrap.None },
            Behind = style.GetValueOrDefault("z-index")?.StartsWith('-') == true,
            Away = new SKRect(Size("mso-wrap-distance-left", true), Size("mso-wrap-distance-top", false), Size("mso-wrap-distance-right", true), Size("mso-wrap-distance-bottom", false)),
            AcrossFrom = style.GetValueOrDefault("mso-position-horizontal-relative") switch { "page" => Reference.Page, "margin" => Reference.Margin, _ => Reference.Column },
            DownFrom = style.GetValueOrDefault("mso-position-vertical-relative") switch { "page" => Reference.Page, "margin" => Reference.Margin, _ => Reference.Paragraph },
            Across = SideOf(style.GetValueOrDefault("mso-position-horizontal")),
            Down = SideOf(style.GetValueOrDefault("mso-position-vertical")),
        };

        (float X, float Y) Point(string? point)
        {
            var parts = (point ?? string.Empty).Split(',');
            float One(int i, bool across) => parts.ElementAtOrDefault(i) is { Length: > 0 } text
                ? group is not null && float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n * (across ? group.ScaleX : group.ScaleY) : WordXml.Measure(text, 4 / 3f) ?? 0
                : 0;
            return (One(0, true), One(1, false));
        }

        static (float X, float Y) Pair(string? text, float usual)
        {
            var parts = (text ?? string.Empty).Split(',');
            float One(int i) => float.TryParse(parts.ElementAtOrDefault(i), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : usual;
            return (One(0), One(1));
        }

        static bool IsOff(string? value) => value is "f" or "false" or "0";
    }

    private static string? VmlPreset(string? type) => type?[(type.LastIndexOf('t') + 1)..] switch
    {
        "2" => "roundRect",
        "3" => "ellipse",
        "4" => "diamond",
        "5" => "triangle",
        "20" or "32" => "line",
        "13" => "rightArrow",
        "66" => "leftArrow",
        "12" => "star5",
        _ => null,
    };

    /// <summary>"0.5" and "32768f" are both one half.</summary>
    private static float Fraction(string text) => text.EndsWith('f')
        ? WordXml.Whole(text[..^1]) / 65536f
        : text.EndsWith('%') ? WordXml.Whole(text[..^1]) / 100f
        : float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : 0;

    private static float Degrees(string? text) => text is null ? 0 : text.EndsWith("fd", StringComparison.Ordinal) ? WordXml.Whole(text[..^2]) / 65536f
        : float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n % 360 : 0;

    private static SKColor? VmlColor(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        // "#4f81bd [3204]" also names the theme colour it came from.
        var name = text.Trim().Split(' ')[0];
        return name.Length == 4 && name[0] == '#' ? WordXml.Hex(string.Concat(name.Skip(1).Select(c => new string(c, 2)))) : WordXml.Hex(name) ?? WordTheme.Preset(name);
    }

    /// <summary>Words stretched over an area, such as a watermark.</summary>
    private static Action<DrawnPage, SKRect> WordArt(string words, string? style, SKColor color)
    {
        var family = style?.Split(';').Select(s => s.Split(':')).FirstOrDefault(s => s[0].Trim() == "font-family" && s.Length > 1)?[1].Trim().Trim('"');
        return (page, area) => page.Add(canvas =>
        {
            using var font = new SKFont(FontBook.Find(family, style?.Contains("font-weight:bold", StringComparison.Ordinal) == true), 100);
            using var path = font.GetTextPath(words);
            var bounds = path.Bounds;
            if (bounds.Width <= 0 || bounds.Height <= 0)
            {
                return;
            }

            canvas.Save();
            canvas.Translate(area.Left, area.Top);
            canvas.Scale(area.Width / bounds.Width, area.Height / bounds.Height);
            canvas.Translate(-bounds.Left, -bounds.Top);
            using var paint = new SKPaint { Color = color, IsAntialias = true };
            canvas.DrawPath(path, paint);
            canvas.Restore();
        });
    }
}
