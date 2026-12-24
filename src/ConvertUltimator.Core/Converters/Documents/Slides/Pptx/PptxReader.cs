using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Layout.Charts;
using ConvertUltimator.Core.Converters.Documents.Layout.Shapes;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Slides.Pptx;

/// <summary>Reads PowerPoint files (pptx, potx, ppsx and those with macros, which are never run).</summary>
internal static class PptxReader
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
        var package = new Package(zip);
        var start = package.Relations(string.Empty);
        var main = package.Open(start.Values.FirstOrDefault(r => r.Kind == "officeDocument")) ?? package.Open("ppt/presentation.xml");
        if (main?.Root.Name.LocalName != "presentation")
        {
            throw new ConversionException("This file is damaged or is not a presentation.");
        }

        var size = main.Root.Kid("sldSz");
        var (width, height) = (size.Points("cx") ?? 720, size.Points("cy") ?? 540);
        if (width is < 10 or > 14400 || height is < 10 or > 14400)
        {
            throw new ConversionException("The slides of this presentation have a size that can't be used.");
        }

        var parts = new List<Part>();
        foreach (var id in main.Root.Kid("sldIdLst").Kids("sldId").Take(MostSlides))
        {
            if (package.Open(main.Find(id.Relation("id"))) is { } part)
            {
                parts.Add(part);
            }
        }

        if (parts.Count == 0)
        {
            throw new ConversionException("This presentation has no slides.");
        }

        var numbers = parts.Select((p, i) => (p.Name, Number: i + 1)).DistinctBy(p => p.Name).ToDictionary(p => p.Name, p => p.Number, StringComparer.OrdinalIgnoreCase);
        var from = main.Root.Whole("firstSlideNum") ?? 1;
        var styles = package.Open(main.First("tableStyles"));
        var slides = new List<Slide>();
        for (var i = 0; i < parts.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var facts = new SlideFacts(from + i, r => numbers.TryGetValue(r.Target, out var number) ? "#slide" + number.ToString(CultureInfo.InvariantCulture) : null);
            slides.Add(new SlideReader(package, main, parts[i], styles, facts, width, height).Read(ct));
        }

        var about = package.Open(start.Values.FirstOrDefault(r => r.Kind == "core-properties"))?.Root;
        return new Deck(width, height, slides)
        {
            Title = Filled(about.Kid("title")?.Value),
            Author = Filled(about.Kid("creator")?.Value),
            Language = parts[0].Root.Descendants().Where(e => e.Name.LocalName is "rPr" or "endParaRPr").Select(e => e.Text("lang")).FirstOrDefault(l => l is not null),
        };
    }

    private static string? Filled(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
}

/// <summary>Reads one slide with what it takes over from its layout and master.</summary>
internal sealed class SlideReader
{
    private const int DeepestGroup = 40;
    private const int MostItems = 50_000;

    private readonly Package _package;
    private readonly Part _slide;
    private readonly Part? _layout;
    private readonly Part? _master;
    private readonly Paints _paints;
    private readonly Texts _texts;
    private readonly Tables _tables;
    private readonly IReadOnlyList<Source> _defaults;
    private readonly SlideFacts _facts;
    private readonly SKSize _size;
    private Paint? _background;
    private int _count;

    public SlideReader(Package package, Part main, Part slide, Part? styles, SlideFacts facts, float width, float height)
    {
        _package = package;
        _slide = slide;
        _facts = facts;
        _size = new SKSize(width, height);
        _layout = package.Open(slide.First("slideLayout"));
        _master = package.Open(_layout?.First("slideMaster"));
        var themes = package.Open(_master?.First("theme")) ?? package.Open(main.First("theme"));

        // A slide or layout can have colours of its own instead of the master's.
        var own = new[] { slide, _layout }.Select(p => p?.Root.Kid("clrMapOvr", "overrideClrMapping")).FirstOrDefault(m => m is not null);
        var colors = package.Open(slide.First("themeOverride")) ?? package.Open(_layout?.First("themeOverride"));
        _paints = new Paints(package, new Theme(themes, own ?? _master?.Root.Kid("clrMap"), colors?.Root.Kid("clrScheme")));
        _texts = new Texts(_paints, facts);
        _defaults = [.. new[] { Of(main.Root.Kid("defaultTextStyle"), main), Of(_master?.Root.Kid("txStyles", "otherStyle"), _master ?? main) }.Where(s => s.Element is not null)];
        _tables = new Tables(_paints, _texts, styles, _defaults);
    }

    public Slide Read(CancellationToken ct)
    {
        _background = Background();
        var behind = new List<SlideItem>();
        if (_slide.Root.Flag("showMasterSp") != false && _layout is not null)
        {
            if (_layout.Root.Flag("showMasterSp") != false && _master is not null)
            {
                Items(behind, _master.Root.Kid("cSld", "spTree"), _master, Frame.Same, null, 0, ct);
            }

            Items(behind, _layout.Root.Kid("cSld", "spTree"), _layout, Frame.Same, null, 0, ct);
        }

        var items = new List<SlideItem>();
        Items(items, _slide.Root.Kid("cSld", "spTree"), _slide, Frame.Same, null, 0, ct);
        var notes = _package.Open(_slide.First("notesSlide"))?.Root.Kid("cSld", "spTree").Kids("sp")
            .Where(s => s.Kid("nvSpPr", "nvPr", "ph").Text("type") == "body").Select(s => Texts.Words(s.Kid("txBody"))).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t));
        return new Slide(items)
        {
            Background = _background,
            Behind = behind,
            Hidden = _slide.Root.Flag("show") == false,
            Notes = notes,
            Name = _slide.Root.Kid("cSld").Text("name"),
        };
    }

    private static Source Of(XElement? element, Part part) => new(element, part);

    private Paint? Background()
    {
        foreach (var part in new[] { _slide, _layout, _master })
        {
            if (part?.Root.Kid("cSld", "bg") is not { } background)
            {
                continue;
            }

            if (background.Kid("bgPr") is { } own)
            {
                return _paints.Fill([Of(own, part)]);
            }

            var reference = background.Kid("bgRef");
            return _paints.One(new Source(_paints.Theme.Format("fillStyleLst", reference.Whole("idx") ?? 0), _paints.Theme.Part ?? part, _paints.Theme.Color(reference)));
        }

        return null;
    }

    private void Items(List<SlideItem> items, XElement? tree, Part part, Frame frame, Paint? group, int depth, CancellationToken ct)
    {
        if (tree is null || depth > DeepestGroup)
        {
            return;
        }

        foreach (var element in tree.Elements())
        {
            ct.ThrowIfCancellationRequested();
            if (_count++ > MostItems)
            {
                return;
            }

            if (About(element).Flag("hidden") == true)
            {
                continue;
            }

            switch (element.Name.LocalName)
            {
                case "sp" or "cxnSp":
                    Shape(items, element, part, frame, group);
                    break;
                case "pic":
                    if (Picture(element, part, frame, group, null) is { } picture)
                    {
                        items.Add(picture);
                    }

                    break;
                case "graphicFrame":
                    Graphic(items, element, part, frame, ct);
                    break;
                case "grpSp":
                    var properties = element.Kid("grpSpPr");
                    var place = Place.Read(properties.Kid("xfrm"));
                    var inside = new List<SlideItem>();
                    var (area, inner) = frame.Group(properties.Kid("xfrm"));
                    Items(inside, element, part, inner, _paints.Fill([Of(properties, part)], group), depth + 1, ct);
                    if (inside.Count > 0)
                    {
                        items.Add(Named(new SlideGroup(area, inside) { Turn = place.Turn, FlipX = place.FlipX, FlipY = place.FlipY }, element, part));
                    }

                    break;
            }
        }
    }

    /// <summary>Its name, description and links.</summary>
    private static XElement? About(XElement element) => element.Elements().FirstOrDefault(e => e.Name.LocalName.StartsWith("nv", StringComparison.Ordinal)).Kid("cNvPr");

    private T Named<T>(T item, XElement element, Part part)
        where T : SlideItem
    {
        var about = About(element);
        return item with { Name = about.Text("name"), Alt = about.Text("descr") is { Length: > 0 } alt ? alt : null, Link = _texts.Link(about.Kid("hlinkClick"), part) };
    }

    private void Shape(List<SlideItem> items, XElement element, Part part, Frame frame, Paint? group)
    {
        var holder = element.Kid("nvSpPr", "nvPr", "ph");
        if (holder is not null && part != _slide)
        {
            // Places for text on a layout are only shown once a slide fills them.
            return;
        }

        var type = holder.Text("type") ?? (holder is null ? null : "obj");
        var above = holder is null ? [] : Holders(type!, holder.Text("idx"));
        var shapes = above.Select(a => Of(a.Element.Kid("spPr"), a.Part)).Prepend(Of(element.Kid("spPr"), part)).Where(s => s.Element is not null).ToList();
        var position = shapes.Select(s => s.Element.Kid("xfrm")).FirstOrDefault(x => x is not null);
        var body = element.Kid("txBody");
        var hasText = body.Deep("t") is { Value.Length: > 0 } || body.Deep("fld") is not null;
        if (position is null || (holder is not null && !hasText && element.Kid("spPr") is not { HasElements: true }))
        {
            if (position is not null || !hasText)
            {
                return;
            }

            // Text must not get lost because its place is missing.
            position = new XElement("xfrm", new XElement("off", new XAttribute("x", 0), new XAttribute("y", 0)), new XElement("ext", new XAttribute("cx", (long)(_size.Width * 12700)), new XAttribute("cy", (long)(_size.Height * 12700))));
        }

        var place = Place.Read(position);
        var area = frame.Map(place);
        var style = element.Kid("style");
        var fill = element.Flag("useBgFill") == true ? Window(area) : _paints.Fill([.. shapes, Styled(style.Kid("fillRef"), "fillStyleLst", part)], group);
        var shape = new SlideShape(area)
        {
            Turn = place.Turn,
            FlipX = place.FlipX,
            FlipY = place.FlipY,
            Outline = Outlines.Read(shapes.Select(s => s.Element), area),
            Fill = element.Name.LocalName == "cxnSp" ? null : fill,
            Line = _paints.Line([.. shapes.Select(s => s with { Element = s.Element.Kid("ln") }), Styled(style.Kid("lnRef"), "lnStyleLst", part, false)]),
            Shadow = _paints.Shadow([.. shapes, Styled(style.Kid("effectRef"), "effectStyleLst", part, false)]),
            Text = hasText ? _texts.Read(body, part, Styles(type, above, style, part)) : null,
            Role = type switch
            {
                "title" or "ctrTitle" => SlideRole.Title,
                "subTitle" => SlideRole.Subtitle,
                "dt" => SlideRole.Date,
                "ftr" => SlideRole.Footer,
                "sldNum" => SlideRole.Number,
                null => SlideRole.None,
                _ => SlideRole.Body,
            },
        };

        if (element.Kid("txXfrm") is { } apart && shape.Text is { } text)
        {
            // Shapes of SmartArt say where their text goes.
            var textPlace = Place.Read(apart);
            items.Add(Named(shape with { Text = null }, element, part));
            items.Add(new SlideShape(frame.Map(textPlace)) { Turn = textPlace.Turn, Text = text });
            return;
        }

        items.Add(Named(shape, element, part));
    }

    /// <summary>A shape that shows the background of the slide, hiding what is between.</summary>
    private Paint? Window(SKRect area) => _background switch
    {
        PicturePaint { Tile: false } picture when picture.Crop == default && picture.Inset == default => picture with { Crop = new SKRect(area.Left / _size.Width, area.Top / _size.Height, 1 - (area.Right / _size.Width), 1 - (area.Bottom / _size.Height)) },
        SolidPaint or null => _background ?? new SolidPaint(SKColors.White),
        _ => null,
    };

    /// <summary>The ready-made look of the theme that a shape's style points to.</summary>
    /// <param name="wrap">The list holds fills themselves instead of things that have one.</param>
    private Source Styled(XElement? reference, string list, Part part, bool wrap = true)
    {
        var format = _paints.Theme.Format(list, reference.Whole("idx") ?? 0);
        return new Source(format is not null && wrap ? new XElement("fill", format) : format, _paints.Theme.Part ?? part, _paints.Theme.Color(reference));
    }

    private TextStyles Styles(string? type, List<(XElement Element, Part Part)> above, XElement? style, Part part)
    {
        var levels = new List<Source>();
        if (style.Kid("fontRef") is { HasElements: true } font)
        {
            levels.Add(Of(Tables.AllLevels(new XElement("defRPr", new XElement("solidFill", font.Elements()), new XElement("latin", new XAttribute("typeface", font.Text("idx") == "major" ? "+mj-lt" : "+mn-lt")))), part));
        }

        levels.AddRange(above.Select(a => Of(a.Element.Kid("txBody", "lstStyle"), a.Part)));
        if (type is not null && _master is not null)
        {
            var name = type switch { "title" or "ctrTitle" => "titleStyle", "dt" or "ftr" or "sldNum" or "hdr" => "otherStyle", _ => "bodyStyle" };
            levels.Add(Of(_master.Root.Kid("txStyles", name), _master));
        }

        levels.AddRange(_defaults);
        return new TextStyles([.. levels.Where(l => l.Element is not null)], [.. above.Select(a => Of(a.Element.Kid("txBody", "bodyPr"), a.Part)).Where(b => b.Element is not null)]);
    }

    /// <summary>The places on the layout and master that a slide's text goes into, as those decide how it looks.</summary>
    private List<(XElement Element, Part Part)> Holders(string type, string? index)
    {
        var found = new List<(XElement, Part)>();
        var kind = type;
        if (_layout is not null && Find(_layout, h => index is not null && h.Text("idx") == index && Group(h.Text("type") ?? "obj") == Group(type)) is { } same)
        {
            found.Add((same, _layout));
            kind = same.Kid("nvSpPr", "nvPr", "ph").Text("type") ?? "obj";
        }
        else if (_layout is not null && (Find(_layout, h => (h.Text("type") ?? "obj") == type) ?? Find(_layout, h => Group(h.Text("type") ?? "obj") == Group(type) && Group(type) != "body") ?? Find(_layout, h => index is not null && h.Text("idx") == index)) is { } similar)
        {
            found.Add((similar, _layout));
        }

        if (_master is not null && Find(_master, h => Group(h.Text("type") ?? "obj") == Group(kind)) is { } first)
        {
            found.Add((first, _master));
        }

        return found;

        static XElement? Find(Part part, Func<XElement, bool> fits) => part.Root.Kid("cSld", "spTree").Kids("sp").FirstOrDefault(s => s.Kid("nvSpPr", "nvPr", "ph") is { } h && fits(h));

        static string Group(string type) => type switch { "title" or "ctrTitle" => "title", "dt" or "ftr" or "sldNum" or "hdr" => type, _ => "body" };
    }

    private SlideItem? Picture(XElement element, Part part, Frame frame, Paint? group, SKRect? given)
    {
        var holder = element.Kid("nvPicPr", "nvPr", "ph");
        if (holder is not null && part != _slide)
        {
            return null;
        }

        var above = holder is null ? [] : Holders(holder.Text("type") ?? "obj", holder.Text("idx"));
        var shapes = above.Select(a => Of(a.Element.Kid("spPr"), a.Part)).Prepend(Of(element.Kid("spPr"), part)).Where(s => s.Element is not null).ToList();
        var position = shapes.Select(s => s.Element.Kid("xfrm")).FirstOrDefault(x => x is not null);
        if (position is null && given is null)
        {
            return null;
        }

        var place = Place.Read(position);
        var area = given ?? frame.Map(place);
        var filling = element.Kid("blipFill");
        if (_paints.Blip(Of(filling, part)) is not var (bytes, opacity))
        {
            // Linked to a file or page somewhere else, which is never opened.
            return Named(new SlidePicture(area, []) { Turn = place.Turn }, element, part);
        }

        var crop = Paints.Edges(filling.Kid("srcRect"));
        var inset = Paints.Edges(filling.Kid("stretch", "fillRect"));
        if (inset != default && 1 - inset.Left - inset.Right is > 0.01f and var wide && 1 - inset.Top - inset.Bottom is > 0.01f and var high)
        {
            // The picture is placed inside the shape or reaches out of it, which is the same as cropping it.
            var (w, h) = (1 - crop.Left - crop.Right, 1 - crop.Top - crop.Bottom);
            crop = new SKRect(crop.Left - (inset.Left / wide * w), crop.Top - (inset.Top / high * h), crop.Right - (inset.Right / wide * w), crop.Bottom - (inset.Bottom / high * h));
        }

        var style = element.Kid("style");
        var own = Of(element.Kid("spPr"), part);
        return Named(
            new SlidePicture(area, bytes)
            {
                Turn = place.Turn,
                FlipX = place.FlipX,
                FlipY = place.FlipY,
                Crop = crop,
                Opacity = opacity,
                Outline = Outlines.Read(shapes.Select(s => s.Element), area),
                Fill = _paints.Fill([own], group),
                Line = _paints.Line([own with { Element = own.Element.Kid("ln") }, Styled(style.Kid("lnRef"), "lnStyleLst", part, false)]),

                // The shadow of a picture follows its see-through parts, so only full ones get it.
                Shadow = bytes is [0xFF, 0xD8, ..] ? _paints.Shadow([own, Styled(style.Kid("effectRef"), "effectStyleLst", part, false)]) : null,
            },
            element,
            part);
    }

    private void Graphic(List<SlideItem> items, XElement element, Part part, Frame frame, CancellationToken ct)
    {
        var place = Place.Read(element.Kid("xfrm"));
        var area = frame.Map(place);
        var data = element.Kid("graphic", "graphicData");
        if (data.Kid("tbl") is { } table)
        {
            items.Add(Named(_tables.Read(table, part, area), element, part));
        }
        else if (data.Kid("chart") is { } chart)
        {
            items.Add(Named(ChartOf(_package.Open(part.Find(chart.Relation("id"))), area), element, part));
        }
        else if (data.Kid("relIds") is { } diagram)
        {
            SmartArt(items, diagram, part, area, ct);
        }
        else if (data.Deep("pic") is { } picture)
        {
            if (Picture(picture, part, frame, null, area) is { } shown)
            {
                items.Add(shown);
            }
        }
        else if (data.Kid("oleObj") is { } old && OldPicture(old, part) is { } bytes)
        {
            items.Add(Named(new SlidePicture(area, bytes), element, part));
        }
    }

    /// <summary>Embedded things of older files have their picture in a drawing of the format before this one.</summary>
    private byte[]? OldPicture(XElement embedded, Part part)
    {
        var id = embedded.Text("spid");
        if (id is null || _package.Open(part.First("vmlDrawing")) is not { } drawing)
        {
            return null;
        }

        var shape = drawing.Root.Descendants().FirstOrDefault(e => e.Name.LocalName is "shape" or "rect" && (e.Text("id") == id || e.Relation("spid") == id));
        return _package.File(drawing.Find(shape.Kid("imagedata").Relation("relid")));
    }

    /// <summary>PowerPoint keeps a finished drawing next to the data of SmartArt. Without it, its words are shown in a list.</summary>
    private void SmartArt(List<SlideItem> items, XElement diagram, Part part, SKRect area, CancellationToken ct)
    {
        var data = _package.Open(part.Find(diagram.Relation("dm")));
        var id = data?.Root.Deep("dataModelExt").Text("relId");
        var drawing = _package.Open(part.Find(id)) ?? _package.Open(part.First("diagramDrawing"));
        if (drawing?.Root.Kid("spTree") is { } tree)
        {
            var inside = new List<SlideItem>();
            Items(inside, tree, drawing, new Frame(1, 1, area.Left, area.Top), null, 1, ct);
            items.Add(new SlideGroup(area, inside));
            return;
        }

        var words = data?.Root.Kid("ptLst").Kids("pt").Where(p => p.Text("type") is null or "node").Select(p => Texts.Words(p.Kid("t"))).Where(w => w.Length > 0).ToList();
        if (words is { Count: > 0 })
        {
            var look = new Look { Font = _paints.Theme.Font("+mn-lt") ?? FontBook.Default, Size = 18, Color = _paints.Theme.Named("tx1") ?? SKColors.Black };
            items.Add(new SlideShape(area) { Text = new SlideText([.. words.Select(w => new SlideParagraph([new TextPiece(w, look)]) { List = new ListMark("•", look), Setting = new Setting { Left = 18, First = -18 } })]) { Fit = TextFit.Shrink } });
        }
    }

    private SlideChart ChartOf(Part? part, SKRect area)
    {
        var theme = part?.First("themeOverride") is { } own ? new Theme(_package.Open(own), null) : _paints.Theme;
        var chart = part is null ? null : ChartReader.Read(part.Root, theme.ForCharts());
        if (chart is not null && part!.Root.Kid("spPr") is null)
        {
            // Unlike in a spreadsheet the slide can be seen through it.
            chart = chart with { Back = new ChartInk(Empty: true, NoLine: true) };
        }

        var title = chart?.Title is { } heading ? string.Concat(heading.Pieces.Select(p => p is TextPiece t ? t.Text : " ")).Trim() : string.Empty;
        return new SlideChart(area, title.Length > 0 ? title : "Chart", chart is null ? null : chart.Draw)
        {
            Words = SlideWords.Of(chart, title),
        };
    }
}

/// <param name="Area">Before the groups around it are looked at.</param>
internal readonly record struct Place(SKRect Area, float Turn, bool FlipX, bool FlipY)
{
    public static Place Read(XElement? position)
    {
        var (off, ext) = (position.Kid("off"), position.Kid("ext"));
        return new Place(SKRect.Create(off.Points("x") ?? 0, off.Points("y") ?? 0, Math.Max(0, ext.Points("cx") ?? 0), Math.Max(0, ext.Points("cy") ?? 0)), position.Angle("rot"), position.Flag("flipH") == true, position.Flag("flipV") == true);
    }
}

/// <summary>Turns places inside groups into places on the slide.</summary>
internal readonly record struct Frame(float ScaleX, float ScaleY, float MoveX, float MoveY)
{
    public static readonly Frame Same = new(1, 1, 0, 0);

    public SKRect Map(Place place)
    {
        var a = place.Area;
        if (Math.Abs(place.Turn % 180) is > 45 and < 135)
        {
            // It lies on its side, so what makes the group wider makes this higher.
            var (cx, cy) = ((a.MidX * ScaleX) + MoveX, (a.MidY * ScaleY) + MoveY);
            var (w, h) = (a.Width * ScaleY, a.Height * ScaleX);
            return SKRect.Create(cx - (w / 2), cy - (h / 2), w, h);
        }

        return SKRect.Create((a.Left * ScaleX) + MoveX, (a.Top * ScaleY) + MoveY, a.Width * ScaleX, a.Height * ScaleY);
    }

    public (SKRect Area, Frame Inner) Group(XElement? position)
    {
        if (position is null)
        {
            return (default, this);
        }

        var area = Map(Place.Read(position));
        var (from, size) = (position.Kid("chOff"), position.Kid("chExt"));
        var (w, h) = (size.Points("cx") ?? 0, size.Points("cy") ?? 0);
        var (sx, sy) = (w > 0 ? area.Width / w : ScaleX, h > 0 ? area.Height / h : ScaleY);
        return (area, new Frame(sx, sy, area.Left - ((from.Points("x") ?? 0) * sx), area.Top - ((from.Points("y") ?? 0) * sy)));
    }
}

internal static class Outlines
{
    private const int MostSteps = 200_000;

    /// <summary>The first of the elements that has a form decides.</summary>
    public static Outline Read(IEnumerable<XElement?> properties, SKRect area)
    {
        foreach (var element in properties)
        {
            if (element.Kid("custGeom") is { } drawn)
            {
                return Drawn(drawn, area);
            }

            if (element.Kid("prstGeom") is { } preset)
            {
                var sums = new Sums(area.Width * 12700.0, area.Height * 12700.0);
                var adjust = preset.Kid("avLst").Kids("gd").Where(g => g.Text("name") is not null && g.Text("fmla") is not null).DistinctBy(g => g.Text("name")).ToDictionary(g => g.Text("name")!, g => sums.Guide(g.Text("fmla")!), StringComparer.Ordinal);

                // Some programs write "adj" where the shape has "adj1", or the other way round.
                if (adjust.Count == 1 && PresetForms.Usual(preset.Text("prst") ?? "rect") is [var only] && !adjust.ContainsKey(only.Name) && adjust.Keys.First().StartsWith("adj", StringComparison.Ordinal))
                {
                    adjust = new Dictionary<string, double> { [only.Name] = adjust.Values.First() };
                }

                return new PresetOutline(preset.Text("prst") ?? "rect", adjust.Count > 0 ? adjust : null);
            }
        }

        return Outline.Box;
    }

    private static PathOutline Drawn(XElement drawn, SKRect area)
    {
        double w = Math.Max(area.Width, 0.001) * 12700, h = Math.Max(area.Height, 0.001) * 12700;
        var sums = new Sums(w, h);
        foreach (var guide in drawn.Kid("avLst").Kids("gd").Concat(drawn.Kid("gdLst").Kids("gd")).Take(10_000))
        {
            if (guide.Text("name") is { } name && guide.Text("fmla") is { } formula)
            {
                sums[name] = sums.Guide(formula);
            }
        }

        var count = 0;
        var paths = new List<OutlinePath>();
        foreach (var path in drawn.Kid("pathLst").Kids("path"))
        {
            var draw = new PathDrawer();
            SKPoint Point(XElement? p) => new((float)sums[p.Text("x") ?? "0"], (float)sums[p.Text("y") ?? "0"]);
            foreach (var step in path.Elements())
            {
                if (count++ > MostSteps)
                {
                    break;
                }

                var points = step.Kids("pt").Select(Point).ToList();
                switch (step.Name.LocalName)
                {
                    case "moveTo" when points.Count > 0: draw.Move(points[0].X, points[0].Y); break;
                    case "lnTo" when points.Count > 0: draw.Line(points[0].X, points[0].Y); break;
                    case "cubicBezTo" when points.Count > 2: draw.Curve(points[0], points[1], points[2]); break;
                    case "quadBezTo" when points.Count > 1: draw.Quad(points[0], points[1]); break;
                    case "arcTo": draw.Arc((float)sums[step.Text("wR") ?? "0"], (float)sums[step.Text("hR") ?? "0"], sums[step.Text("stAng") ?? "0"], sums[step.Text("swAng") ?? "0"]); break;
                    case "close": draw.Close(); break;
                }
            }

            // Without a size of their own the points count in the units of the shape.
            var (wide, high) = ((float)(path.Number("w") ?? 0), (float)(path.Number("h") ?? 0));
            paths.Add(new OutlinePath(draw.Steps, wide > 0 ? wide : (float)w, high > 0 ? high : (float)h)
            {
                Filled = path.Text("fill") != "none",
                Stroked = path.Flag("stroke") != false,
                Tone = path.Text("fill") switch { "lighten" => 0.4f, "lightenLess" => 0.2f, "darken" => -0.4f, "darkenLess" => -0.2f, _ => 0 },
            });
        }

        SKRect? text = null;
        if (drawn.Kid("rect") is { } rect)
        {
            float V(string name) => (float)sums[rect.Text(name) ?? "0"];
            var found = new SKRect(V("l") / (float)w, V("t") / (float)h, V("r") / (float)w, V("b") / (float)h);
            text = found.Width > 0 && found.Height > 0 ? found : null;
        }

        return new PathOutline(paths) { TextArea = text };
    }
}
