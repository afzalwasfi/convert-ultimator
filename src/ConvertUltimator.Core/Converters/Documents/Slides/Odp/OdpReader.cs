using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Layout.Shapes;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Slides.Odp;

/// <summary>Reads OpenDocument presentations and drawings (odp, otp, odg).</summary>
internal static class OdpReader
{
    private const int MostSlides = 20_000;

    public static Deck Read(string path, CancellationToken ct)
    {
        try
        {
            using var zip = new ZipGuard(path);
            return Read(zip, ct);
        }
        catch (Exception ex) when (ex is XmlException or InvalidDataException or EndOfStreamException or FormatException or ArgumentException or InvalidOperationException or OverflowException or NotSupportedException)
        {
            throw new ConversionException("This presentation is damaged and can't be read.", ex);
        }
    }

    private static Deck Read(ZipGuard zip, CancellationToken ct)
    {
        var content = zip.Xml("content.xml")?.Root;
        var show = content.One("office:body").One("office:presentation") ?? content.One("office:body").One("office:drawing");
        if (content is null || show is null)
        {
            throw new ConversionException("This file is damaged or is not a presentation.");
        }

        var looks = zip.Xml("styles.xml")?.Root;
        var styles = new OdfStyles(looks, content);
        var masters = new Dictionary<string, XElement>(StringComparer.Ordinal);
        foreach (var master in looks.One("office:master-styles").All("style:master-page"))
        {
            masters.TryAdd(master.Get("style:name") ?? string.Empty, master);
        }

        var pages = show.All("draw:page").Take(MostSlides).ToList();
        if (pages.Count == 0)
        {
            throw new ConversionException("This presentation has no slides.");
        }

        var size = Size(masters.GetValueOrDefault(pages[0].Get("draw:master-page-name") ?? string.Empty) ?? masters.Values.FirstOrDefault(), styles);
        var numbers = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < pages.Count; i++)
        {
            numbers.TryAdd(pages[i].Get("draw:name") ?? "page" + (i + 1).ToString(CultureInfo.InvariantCulture), i + 1);
        }

        // Links between slides have the name of the slide, or a word such as "Slide 3".
        string? Jump(string name)
        {
            name = Uri.UnescapeDataString(name);
            var found = numbers.TryGetValue(name, out var number) || (name.Split(' ', '|')[^1] is var last && int.TryParse(last, NumberStyles.None, CultureInfo.InvariantCulture, out number) && number >= 1 && number <= pages.Count);
            return found ? "#slide" + number.ToString(CultureInfo.InvariantCulture) : null;
        }

        var paints = new OdfPaints(zip, styles);
        var slides = new List<Slide>();
        for (var i = 0; i < pages.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var master = masters.GetValueOrDefault(pages[i].Get("draw:master-page-name") ?? string.Empty);
            slides.Add(new OdpSlideReader(zip, styles, paints, show, pages[i], master, size, i + 1, pages.Count, Jump).Read(ct));
        }

        var about = zip.Xml("meta.xml")?.Root.One("office:meta");
        var letters = styles.Default("graphic");
        var (language, country) = (letters.Get("text-properties", "fo:language"), letters.Get("text-properties", "fo:country"));
        return new Deck(size.Width, size.Height, slides)
        {
            Title = Filled(about.One("dc:title")?.Value),
            Author = Filled(about.One("meta:initial-creator")?.Value) ?? Filled(about.One("dc:creator")?.Value),
            Language = language is null or "none" or "zxx" ? null : country is null or "none" ? language : language + "-" + country,
        };
    }

    private static SKSize Size(XElement? master, OdfStyles styles)
    {
        var look = styles.Page(master.Get("style:page-layout-name")).One("style:page-layout-properties");
        var (width, height) = (Odf.Length(look.Get("fo:page-width")) ?? 793.7f, Odf.Length(look.Get("fo:page-height")) ?? 446.5f);
        if (width is < 10 or > 14400 || height is < 10 or > 14400)
        {
            throw new ConversionException("The slides of this presentation have a size that can't be used.");
        }

        return new SKSize(width, height);
    }

    public static string? Filled(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
}

/// <summary>Reads one slide with its master page.</summary>
internal sealed class OdpSlideReader
{
    private const int DeepestGroup = 40;
    private const int MostItems = 50_000;

    private readonly ZipGuard _zip;
    private readonly OdfStyles _styles;
    private readonly OdfPaints _paints;
    private readonly OdfTexts _texts;
    private readonly XElement _page;
    private readonly XElement? _master;
    private readonly StyleChain _look;
    private readonly SKSize _size;
    private readonly OdfFacts _facts;
    private SKColor _behind = SKColors.White;
    private int _count;

    public OdpSlideReader(ZipGuard zip, OdfStyles styles, OdfPaints paints, XElement show, XElement page, XElement? master, SKSize size, int number, int count, Func<string, string?> jump)
    {
        (_zip, _styles, _paints, _page, _master, _size) = (zip, styles, paints, page, master, size);
        _look = styles.Chain("drawing-page", page.Get("draw:style-name"), false);
        string? Said(string kind)
        {
            var name = page.Get($"presentation:use-{kind}-name");
            var said = name is null ? null : show.All($"presentation:{kind}-decl").FirstOrDefault(d => d.Get("presentation:name") == name);
            return said is null ? null : kind == "date-time" && said.Get("presentation:source") == "current-date" ? DateTime.Now.ToString("d", CultureInfo.CurrentCulture) : said.Value;
        }

        _facts = new OdfFacts(number, count, Said("footer"), Said("header"), Said("date-time"), page.Get("draw:name"), jump);
        _texts = new OdfTexts(styles, _facts);
    }

    public Slide Read(CancellationToken ct)
    {
        string? Page(string name) => _look.Get("drawing-page-properties", name);
        var master = _styles.Chain("drawing-page", _master.Get("draw:style-name"), true);
        var background = Page("draw:fill") is not null || Page("presentation:background-visible") == "false" ? _paints.Fill(_look, false, "drawing-page-properties") : _paints.Fill(master, false, "drawing-page-properties");
        _behind = ShapePainter.Plain(background) ?? SKColors.White;

        var behind = new List<SlideItem>();
        if (_master is not null && Page("presentation:background-objects-visible") != "false")
        {
            Items(behind, _master, true, 0, ct);
        }

        var items = new List<SlideItem>();
        Items(items, _page, false, 0, ct);
        var notes = string.Join('\n', _page.One("presentation:notes").All("draw:frame").Where(f => f.Get("presentation:class") == "notes" && f.Get("presentation:placeholder") != "true").Select(f => _texts.Words(f.One("draw:text-box"))));
        return new Slide(items)
        {
            Background = background,
            Behind = behind,
            Hidden = Page("presentation:visibility") == "hidden",
            Notes = OdpReader.Filled(notes),
            Name = _page.Get("draw:name"),
        };
    }

    private void Items(List<SlideItem> items, XElement holder, bool master, int depth, CancellationToken ct, string? link = null)
    {
        if (depth > DeepestGroup)
        {
            return;
        }

        foreach (var element in holder.Elements())
        {
            ct.ThrowIfCancellationRequested();
            if (_count++ > MostItems)
            {
                return;
            }

            if (element.Is("draw:a"))
            {
                Items(items, element, master, depth + 1, ct, _texts.Link(element.Get("xlink:href") ?? string.Empty));
                continue;
            }

            if ((element.Get("draw:display") ?? element.Get("drawooo:display")) is "none" or "printer" || !Shown(element, master))
            {
                continue;
            }

            if (Item(element, master, depth, ct) is { } item)
            {
                items.Add(Named(item, element, link));
            }
        }
    }

    /// <summary>Places for text on a master page aren't part of a slide, and a slide says whether it has a footer.</summary>
    private bool Shown(XElement element, bool master)
    {
        if (element.Get("presentation:placeholder") == "true")
        {
            return false;
        }

        if (!master)
        {
            return true;
        }

        bool Wanted(string kind, string? text) => _look.Get("drawing-page-properties", $"presentation:display-{kind}") is { } said ? said == "true" : !string.IsNullOrEmpty(text);
        return element.Get("presentation:class") switch
        {
            null => true,
            "footer" => Wanted("footer", _facts.Footer),
            "header" => Wanted("header", _facts.Header),
            "date-time" => Wanted("date-time", _facts.Date),
            "page-number" => Wanted("page-number", null),
            _ => false,
        };
    }

    private T Named<T>(T item, XElement element, string? link)
        where T : SlideItem
    {
        link ??= element.One("office:event-listeners").All("presentation:event-listener").Select(e => e.Get("xlink:href")).FirstOrDefault(h => h is not null) is { } click ? _texts.Link(click) : null;
        return item with
        {
            Name = element.Get("draw:name"),
            Alt = OdpReader.Filled(element.One("svg:desc")?.Value) ?? OdpReader.Filled(element.One("svg:title")?.Value),
            Link = link,
            Role = element.Get("presentation:class") switch
            {
                "title" => SlideRole.Title,
                "subtitle" => SlideRole.Subtitle,
                "outline" => SlideRole.Body,
                "date-time" => SlideRole.Date,
                "footer" => SlideRole.Footer,
                "page-number" => SlideRole.Number,
                _ => SlideRole.None,
            },
        };
    }

    private StyleChain Look(XElement element, bool master)
    {
        var presentation = _styles.Chain("presentation", element.Get("presentation:style-name"), master);
        return presentation.Styles.Count > 0 ? presentation : _styles.Chain("graphic", element.Get("draw:style-name"), master);
    }

    private SlideItem? Item(XElement element, bool master, int depth, CancellationToken ct)
    {
        switch (element.Name.LocalName)
        {
            case "g":
                var inside = new List<SlideItem>();
                Items(inside, element, master, depth + 1, ct);
                return inside.Count == 0 ? null : new SlideGroup(Reach(inside), inside);
            case "frame":
                return Frame(element, master);
            case "custom-shape":
                var place = Placed(element);
                var (outline, flipX, flipY) = OdfForms.Custom(element.One("draw:enhanced-geometry"), place.Area.Size, HasText(element));
                // LibreOffice writes the turn of mirrored shapes as if they were mirrored last.
                var turn = Mirrored(element, "horizontal") ^ Mirrored(element, "vertical") ? -place.Turn : place.Turn;
                return Shape(element, master, place.Area, outline, true, element) with { Turn = turn, FlipX = flipX ^ place.FlipX, FlipY = flipY ^ place.FlipY };
            case "rect":
                var round = Odf.Length(element.Get("draw:corner-radius")) ?? Odf.Length(element.Get("svg:rx")) ?? 0;
                return Turned(element, master, p => round > 0 && Math.Min(p.Width, p.Height) is > 0 and var least ? new PresetOutline("roundRect", new Dictionary<string, double> { ["adj"] = Math.Min(0.5, round / least) * 100_000 }) : Outline.Box);
            case "ellipse" or "circle":
                var kind = element.Get("draw:kind") ?? "full";
                return Turned(element, master, _ => kind == "full" ? new PresetOutline("ellipse") : OdfForms.Round(kind, Odf.Angle(Degrees(element.Get("draw:start-angle"))) ?? 0, Odf.Angle(Degrees(element.Get("draw:end-angle"))) ?? 360));
            case "path":
                return OdfForms.Svg(element.Get("svg:d"), element.Get("svg:viewBox"), true, out _) is { } drawn ? Turned(element, master, _ => Closed(element, drawn)) : null;
            case "polygon" or "polyline":
                return Turned(element, master, _ => OdfForms.Points(element.Get("draw:points"), element.Get("svg:viewBox"), element.Name.LocalName == "polygon"));
            case "regular-polygon":
                return Turned(element, master, _ => OdfForms.Regular((int)Math.Clamp(Odf.Number(element.Get("draw:corners")) ?? 3, 3, 1000), element.Get("draw:concave") == "true", Odf.Percent(element.Get("draw:sharpness")) ?? 0));
            case "line" or "connector" or "measure":
                return Line(element, master);
            case "caption":
                return Turned(element, master, _ => Outline.Box);
            default:
                return null;
        }
    }

    private static bool Mirrored(XElement element, string way) => element.One("draw:enhanced-geometry").Get("draw:mirror-" + way) == "true";

    /// <summary>These angles are in whole degrees where others count tenths.</summary>
    private static string? Degrees(string? angle) => Odf.Number(angle) is not null ? angle + "deg" : angle;

    /// <summary>Lines that don't come back to where they began have no fill in LibreOffice.</summary>
    private static PathOutline Closed(XElement element, PathOutline drawn) =>
        (element.Get("svg:d") ?? string.Empty).AsSpan().IndexOfAny('z', 'Z') < 0 ? drawn with { Paths = [.. drawn.Paths.Select(p => p with { Filled = false })] } : drawn;

    private SlideShape Turned(XElement element, bool master, Func<SKSize, Outline> outline)
    {
        var place = Placed(element);
        return Shape(element, master, place.Area, outline(place.Area.Size), true, element) with { Turn = place.Turn, FlipX = place.FlipX, FlipY = place.FlipY };
    }

    private SlideShape Shape(XElement element, bool master, SKRect area, Outline outline, bool painted, XElement text)
    {
        var look = Look(element, master);
        var all = look.Then(_styles.Default("graphic"));
        var fill = _paints.Fill(all, painted);
        return new SlideShape(area)
        {
            Outline = outline,
            Fill = fill,
            Line = _paints.Line(all, painted),
            Shadow = _paints.Shadow(all),
            Text = HasText(text) ? Text(text, element, look, master, fill) : null,
        };
    }

    private static bool HasText(XElement holder) => holder.Elements().Any(e => (e.Is("text:p") || e.Is("text:list") || e.Is("text:h")) && (!string.IsNullOrWhiteSpace(e.Value) || e.Descendants().Any(d => d.Is("text:page-number") || d.Name.NamespaceName == Odf.Spaces["presentation"])));

    private SlideText Text(XElement holder, XElement element, StyleChain look, bool master, Paint? fill)
    {
        var all = look.Then(_styles.Default("graphic"));
        var paragraphs = _styles.Chain("paragraph", element.Get("draw:text-style-name"), master);
        var back = ShapePainter.Plain(fill) is { Alpha: > 127 } own ? own : _behind;
        var automatic = ((back.Red * 0.299) + (back.Green * 0.587) + (back.Blue * 0.114)) < 98 ? SKColors.White : SKColors.Black;

        // The levels of an outline have styles of their own, which come after what the shape itself says.
        var levels = look.Styles.TakeWhile(s => !(s.Get("style:name") ?? string.Empty).EndsWith("-outline1", StringComparison.Ordinal)).ToList();
        var outline = levels.Count < look.Styles.Count ? look.Styles[levels.Count].Get("style:name") : null;
        var styles = new OdfTextStyles(paragraphs.Then(outline is null ? look : new StyleChain(levels)), outline, automatic, master);

        float Padding(string side) => Odf.Length(all.Graphic("fo:padding-" + side)) ?? Odf.Length(all.Graphic("fo:padding")) ?? (side is "left" or "right" ? 7.1f : 3.55f);
        var framed = element.Is("draw:frame");
        var direction = all.Graphic("style:writing-mode") ?? all.Get("paragraph-properties", "style:writing-mode");
        var side = all.Graphic("draw:textarea-horizontal-align");
        var wrap = framed ? all.Graphic("draw:auto-grow-width") != "true" : all.Graphic("fo:wrap-option") != "no-wrap";
        var columns = all.Parts("graphic-properties").Select(p => p.One("style:columns")).FirstOrDefault(c => c is not null);
        return new SlideText(_texts.Read(holder, styles))
        {
            Padding = new SKRect(Padding("left"), Padding("top"), Padding("right"), Padding("bottom")),
            At = all.Graphic("draw:textarea-vertical-align") switch { "middle" => Side.Center, "bottom" => Side.Right, _ => Side.Left },
            Middle = !wrap && side is null or "center" or "justify",
            Wrap = wrap,
            Fit = all.Graphic("draw:fit-to-size") == "shrink-to-fit" || all.Graphic("style:shrink-to-fit") == "true" ? TextFit.Shrink : all.Graphic("draw:auto-grow-height") == "true" ? TextFit.Grow : TextFit.None,
            Columns = (int)Math.Clamp(Odf.Number(columns.Get("fo:column-count")) ?? 1, 1, 16),
            ColumnGap = Math.Max(0, Odf.Length(columns.Get("fo:column-gap")) ?? 0),
            Turn = direction switch { "tb-rl" or "tb-rl90" or "tb-lr" => 90, "bt-lr" => 270, _ => 0 } + (float)(Odf.Number(element.One("draw:enhanced-geometry").Get("draw:text-rotate-angle")) ?? 0),
        };
    }

    private SlideItem? Frame(XElement element, bool master)
    {
        var place = Placed(element);
        if (element.One("draw:text-box") is { } box)
        {
            var shape = Shape(element, master, place.Area, Outline.Box, false, box);
            if (Odf.Length(box.Get("fo:min-height")) is { } high && high > shape.Place.Height)
            {
                shape = shape with { Place = SKRect.Create(shape.Place.Left, shape.Place.Top, shape.Place.Width, high) };
            }

            return shape with { Turn = place.Turn, FlipX = place.FlipX, FlipY = place.FlipY };
        }

        if (element.One("table:table") is { } table)
        {
            return Table(table, place.Area, master);
        }

        var pictures = element.All("draw:image").Select(_paints.File).Where(b => b is { Length: > 0 }).ToList();
        var picture = pictures.FirstOrDefault(b => ShapePainter.Picture(b!) is not null);
        if (element.One("draw:object") is { } embedded && Chart(embedded, place.Area, picture) is { } chart)
        {
            return chart;
        }

        if (picture is null && element.One("draw:image") is null)
        {
            return null;
        }

        var look = Look(element, master).Then(_styles.Default("graphic"));
        var opened = picture is null ? null : ShapePainter.Picture(picture);
        return new SlidePicture(place.Area, picture ?? [])
        {
            Turn = place.Turn,
            FlipX = place.FlipX ^ (look.Graphic("style:mirror") ?? string.Empty).Contains("horizontal", StringComparison.Ordinal),
            FlipY = place.FlipY ^ (look.Graphic("style:mirror") ?? string.Empty).Contains("vertical", StringComparison.Ordinal),
            Crop = opened is null ? default : Crop(look.Graphic("fo:clip"), opened),
            Opacity = Math.Clamp(Odf.Percent(look.Graphic("draw:image-opacity")) ?? 1, 0, 1),
            Fill = _paints.Fill(look, false),
            Line = _paints.Line(look, false),
            Shadow = picture is [0xFF, 0xD8, ..] ? _paints.Shadow(look) : null,
        };
    }

    /// <summary>"rect(1cm, 0cm, 1cm, 0cm)": what is cut off at the top, right, bottom and left of the picture in its own size.</summary>
    private static SKRect Crop(string? clip, Drawing picture)
    {
        if (clip is null || !clip.StartsWith("rect(", StringComparison.Ordinal) || picture.Width <= 0 || picture.Height <= 0)
        {
            return default;
        }

        var sides = clip[5..].TrimEnd(')').Split([',', ' '], StringSplitOptions.RemoveEmptyEntries).Select(s => Odf.Length(s) ?? 0).ToList();
        if (sides.Count != 4)
        {
            return default;
        }

        var crop = new SKRect(sides[3] / picture.Width, sides[0] / picture.Height, sides[1] / picture.Width, sides[2] / picture.Height);
        return crop.Left + crop.Right < 0.99f && crop.Top + crop.Bottom < 0.99f ? crop : default;
    }

    private SlideItem? Chart(XElement embedded, SKRect area, byte[]? picture)
    {
        var folder = (embedded.Get("xlink:href") ?? string.Empty).TrimStart('.', '/').TrimEnd('/');
        var root = folder.Length == 0 ? null : _zip.Xml(folder + "/content.xml")?.Root;
        if (root.One("office:body").One("office:chart") is null)
        {
            return null;
        }

        var chart = OdfCharts.Read(root);
        var title = chart?.Title is { } heading ? string.Concat(heading.Pieces.Select(p => p is TextPiece t ? t.Text : " ")).Trim() : string.Empty;
        var drawing = picture is null ? null : ShapePainter.Picture(picture);
        return new SlideChart(area, title.Length > 0 ? title : "Chart", chart is not null ? chart.Draw : drawing is not null ? drawing.Draw : null) { Words = SlideWords.Of(chart, title) };
    }

    private SlideItem? Line(XElement element, bool master)
    {
        float At(string name) => Odf.Length(element.Get(name)) ?? 0;
        var (x1, y1, x2, y2) = (At("svg:x1"), At("svg:y1"), At("svg:x2"), At("svg:y2"));
        var area = new SKRect(Math.Min(x1, x2), Math.Min(y1, y2), Math.Max(x1, x2), Math.Max(y1, y2));

        // Connectors come with the way they take, in hundredths of a millimetre on the slide.
        if (element.Is("draw:connector") && element.Get("draw:type") is not ("line" or "lines") && OdfForms.Svg(element.Get("svg:d"), null, false, out var reach) is { } way)
        {
            const float ToPoints = 72 / 2540f;
            var (middleX, middleY) = (reach.MidX * ToPoints, reach.MidY * ToPoints);
            var place = SKRect.Create(reach.Left * ToPoints, reach.Top * ToPoints, reach.Width * ToPoints, reach.Height * ToPoints);
            if (Math.Abs(middleX - area.MidX) < 100 + area.Width && Math.Abs(middleY - area.MidY) < 100 + area.Height)
            {
                return Shape(element, master, place, way, true, element) with { Fill = null };
            }
        }

        var line = Shape(element, master, area, new PresetOutline("line"), true, element) with { Fill = null, FlipX = x2 < x1, FlipY = y2 < y1 };
        if (element.Get("draw:transform") is not { } transform)
        {
            return line;
        }

        var matrix = Matrix(transform);
        var (a, b) = (matrix.MapPoint(x1, y1), matrix.MapPoint(x2, y2));
        return line with { Place = new SKRect(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y)), FlipX = b.X < a.X, FlipY = b.Y < a.Y };
    }

    private readonly record struct Spot(SKRect Area, float Turn, bool FlipX, bool FlipY);

    private static Spot Placed(XElement element)
    {
        float At(string name) => Odf.Length(element.Get(name)) ?? 0;
        var (x, y, w, h) = (At("svg:x"), At("svg:y"), Math.Max(0, At("svg:width")), Math.Max(0, At("svg:height")));
        if (element.Is("draw:circle") || element.Is("draw:ellipse"))
        {
            // These can also be given by their middle.
            var (rx, ry) = (Odf.Length(element.Get("svg:r")) ?? Odf.Length(element.Get("svg:rx")), Odf.Length(element.Get("svg:r")) ?? Odf.Length(element.Get("svg:ry")));
            if (element.Get("svg:width") is null && rx is { } across && ry is { } down)
            {
                (x, y, w, h) = (At("svg:cx") - across, At("svg:cy") - down, across * 2, down * 2);
            }
        }

        if (element.Get("draw:transform") is not { } transform)
        {
            return new Spot(SKRect.Create(x, y, w, h), 0, false, false);
        }

        var matrix = Matrix(transform);
        var middle = matrix.MapPoint(x + (w / 2), y + (h / 2));
        var (wide, high) = (w * MathF.Sqrt((matrix.ScaleX * matrix.ScaleX) + (matrix.SkewY * matrix.SkewY)), h * MathF.Sqrt((matrix.SkewX * matrix.SkewX) + (matrix.ScaleY * matrix.ScaleY)));
        var flipped = (matrix.ScaleX * matrix.ScaleY) - (matrix.SkewX * matrix.SkewY) < 0;
        var turn = MathF.Atan2(matrix.SkewY, matrix.ScaleX) * 180 / MathF.PI;
        return new Spot(SKRect.Create(middle.X - (wide / 2), middle.Y - (high / 2), wide, high), turn, false, flipped);
    }

    /// <summary>"rotate (0.5) translate (2cm 3cm)": done one after the other. Turns go against the clock.</summary>
    private static SKMatrix Matrix(string text)
    {
        var matrix = SKMatrix.Identity;
        foreach (var part in text.Split(')', StringSplitOptions.RemoveEmptyEntries).Take(20))
        {
            if (part.Split('(') is not [var name, var inside])
            {
                continue;
            }

            var words = inside.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries);
            float Number(int i) => i < words.Length ? (float)(Odf.Number(words[i]) ?? 0) : 0;
            float Length(int i) => i < words.Length ? Odf.Length(words[i]) ?? 0 : 0;
            var next = name.Trim(' ', ',') switch
            {
                "rotate" => SKMatrix.CreateRotation(-Number(0)),
                "translate" => SKMatrix.CreateTranslation(Length(0), Length(1)),
                "scale" => SKMatrix.CreateScale(Number(0), words.Length > 1 ? Number(1) : Number(0)),
                "skewX" => SKMatrix.CreateSkew(MathF.Tan(-Number(0)), 0),
                "skewY" => SKMatrix.CreateSkew(0, MathF.Tan(-Number(0))),
                "matrix" => new SKMatrix(Number(0), Number(2), Length(4), Number(1), Number(3), Length(5), 0, 0, 1),
                _ => SKMatrix.Identity,
            };
            matrix = matrix.PostConcat(next);
        }

        return matrix;
    }

    private static SKRect Reach(List<SlideItem> items)
    {
        var reach = items[0].Place;
        foreach (var item in items)
        {
            var place = SKMatrix.CreateRotationDegrees(item.Turn, item.Place.MidX, item.Place.MidY).MapRect(item.Place);
            reach = new SKRect(Math.Min(reach.Left, place.Left), Math.Min(reach.Top, place.Top), Math.Max(reach.Right, place.Right), Math.Max(reach.Bottom, place.Bottom));
        }

        return reach;
    }

    private SlideTable Table(XElement table, SKRect area, bool master) => new OdfTable(_styles, _paints, _texts, master, _behind).Read(table, area);
}
