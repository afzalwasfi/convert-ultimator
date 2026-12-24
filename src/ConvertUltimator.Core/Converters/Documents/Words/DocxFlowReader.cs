using System.Xml.Linq;
using ConvertUltimator.Core.Converters.Documents.Layout;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Words;

/// <summary>Reads a Word document with everything that decides how it looks. Nothing it links to is opened.</summary>
internal sealed partial class DocxFlowReader
{
    /// <summary>Tables in tables in text boxes: deeper than anyone writes, and hostile files stop here.</summary>
    private const int MostDepth = 25;

    private readonly ZipGuard _zip;
    private readonly CancellationToken _ct;
    private readonly WordPart _main;
    private readonly XElement? _settings;
    private readonly WordTheme _theme;
    private readonly WordNumbers _numbers;
    private readonly WordStyles _styles;
    private readonly bool _oldTables;
    private readonly bool _largerGap;
    private readonly WordFonts _fonts;
    private readonly Dictionary<string, byte[]?> _pictures = [];

    /// <summary>The part that is being read: text, header or notes. Each has its own links.</summary>
    private WordPart _part;

    /// <summary>The section the text is in, for sizes that are a part of the page.</summary>
    private Section _page = new([]);

    /// <summary>How wide the text is here: a column, or a cell.</summary>
    private float _room;

    private int _column;

    private DocxFlowReader(ZipGuard zip, CancellationToken ct)
    {
        _zip = zip;
        _ct = ct;
        var target = zip.Xml("_rels/.rels")?.Root?.Elements().FirstOrDefault(e => e.Attr("Type")?.EndsWith("/officeDocument", StringComparison.Ordinal) == true).Attr("Target");
        _main = _part = Part(target is null ? "word/document.xml" : ZipGuard.Resolve(string.Empty, target));
        _settings = Related("settings");
        _theme = new WordTheme(Related("theme"), _settings);
        var styles = Related("styles");
        _numbers = new WordNumbers(Related("numbering"), styles, _theme);
        _styles = new WordStyles(styles, _theme, _numbers);
        _fonts = new WordFonts(Related("fontTable"));
        _largerGap = _settings.Child("compat").Switch("doNotUseHTMLParagraphAutoSpacing") != true;

        // Until Word 2010 the text in the first cell stood under the text above, and the table reached into the margin.
        var mode = _settings.Child("compat").Children("compatSetting").FirstOrDefault(c => c.Attr("name") == "compatibilityMode").Attr("val");
        _oldTables = WordXml.Whole(mode, 12) < 15;
    }

    /// <exception cref="ConversionException">When it is damaged, locked or no Word document.</exception>
    public static Flow Read(string path, CancellationToken ct = default)
    {
        try
        {
            using var zip = new ZipGuard(path);
            return new DocxFlowReader(zip, ct).Read();
        }
        catch (Exception ex) when (ex is not (ConversionException or OperationCanceledException or IOException or UnauthorizedAccessException or OutOfMemoryException) || ex is InvalidDataException or EndOfStreamException)
        {
            throw new ConversionException("This Word document is damaged and could not be read.", ex);
        }
    }

    /// <summary>One file in the package, with what its links point to.</summary>
    private sealed record WordPart(string Name, IReadOnlyDictionary<string, (string Target, bool External, string Type)> Links);

    private WordPart Part(string name)
    {
        var links = new Dictionary<string, (string, bool, string)>();
        foreach (var link in _zip.Xml(ZipGuard.Resolve(name, "_rels/" + name[(name.LastIndexOf('/') + 1)..] + ".rels"))?.Root?.Elements() ?? [])
        {
            if (link.Attr("Id") is { } id && link.Attr("Target") is { } target)
            {
                var external = link.Attr("TargetMode") == "External";
                links[id] = (external ? target : ZipGuard.Resolve(name, target), external, link.Attr("Type") ?? string.Empty);
            }
        }

        return new WordPart(name, links);
    }

    /// <summary>A part that the text belongs to by its kind, such as "styles".</summary>
    private XElement? Related(string kind)
    {
        var name = _main.Links.Values.FirstOrDefault(l => !l.External && l.Type.EndsWith("/" + kind, StringComparison.Ordinal)).Target ?? ZipGuard.Resolve(_main.Name, kind == "theme" ? "theme/theme1.xml" : kind + ".xml");
        return _zip.Xml(name)?.Root;
    }

    private Flow Read()
    {
        var root = _zip.Xml(_main.Name)?.Root;
        if (root.Child("body") is not { } body)
        {
            throw new ConversionException("This Word document is damaged: its text is missing.");
        }

        var sections = new List<Section>();
        var blocks = new List<XElement>();
        XElement? last = null;
        foreach (var element in body.Flat())
        {
            if (element.Name.LocalName == "sectPr")
            {
                last = element;
                continue;
            }

            blocks.Add(element);
            if (element.Name.LocalName == "p" && element.Path("pPr", "sectPr") is { } own)
            {
                Finish(own);
            }
        }

        if (blocks.Count > 0 || sections.Count == 0)
        {
            Finish(last);
        }

        var about = _zip.Xml("docProps/core.xml")?.Root;
        var paper = _settings.Switch("displayBackgroundShape") == true ? _theme.Of(root.Child("background"), "color") : null;
        return new Flow(sections)
        {
            Title = Text(about.Child("title")),
            Author = Text(about.Child("creator")),
            Language = Text(about.Child("language")),
            EvenAndOdd = _settings.Switch("evenAndOddHeaders") == true,
            Paper = paper,
            DefaultTab = Tab(),
            LargerGap = _largerGap,
        };

        void Finish(XElement? properties)
        {
            var section = ReadSection(properties, sections.LastOrDefault());
            _page = section;
            _room = ColumnWidth(section);
            _part = _main;
            sections.Add(section with { Blocks = Blocks(blocks, TableLook.None, 0) });
            blocks.Clear();
        }

        static string? Text(XElement? element) => string.IsNullOrWhiteSpace(element?.Value) ? null : element.Value.Trim();
    }

    private float Tab() => WordXml.Twips(_settings.Val("defaultTabStop")) is { } tab and > 1 ? tab : 36;

    private float ColumnWidth(Section section)
    {
        _column = 0;
        return section.Columns.Count > 0 ? section.Columns[0].Width : Math.Max(20, section.PageWidth - section.Left - section.Right);
    }

    /// <summary>Columns can have different widths, and sizes in percent count from the one the text is in.</summary>
    private void NextColumn(bool page)
    {
        if (_page.Columns.Count > 1)
        {
            _column = page ? 0 : (_column + 1) % _page.Columns.Count;
            _room = _page.Columns[_column].Width;
        }
    }

    // Sections, headers and footers.

    private Section ReadSection(XElement? properties, Section? previous)
    {
        var (size, margins, columns, numbers) = (properties.Child("pgSz"), properties.Child("pgMar"), properties.Child("cols"), properties.Child("pgNumType"));
        var section = new Section([])
        {
            PageWidth = Math.Clamp(WordXml.Twips(size.Attr("w")) ?? 612, 30, 15_000),
            PageHeight = Math.Clamp(WordXml.Twips(size.Attr("h")) ?? 792, 30, 15_000),
            Top = WordXml.Twips(margins.Attr("top")) ?? 72,
            Bottom = WordXml.Twips(margins.Attr("bottom")) ?? 72,
            Left = (WordXml.Twips(margins.Attr("left")) ?? 72) + (WordXml.Twips(margins.Attr("gutter")) ?? 0),
            Right = WordXml.Twips(margins.Attr("right")) ?? 72,
            HeaderAt = Math.Max(0, WordXml.Twips(margins.Attr("header")) ?? 36),
            FooterAt = Math.Max(0, WordXml.Twips(margins.Attr("footer")) ?? 36),
            Start = properties.Val("type") switch
            {
                "continuous" => SectionStart.SamePage,
                "nextColumn" => SectionStart.NewColumn,
                "evenPage" => SectionStart.EvenPage,
                "oddPage" => SectionStart.OddPage,
                _ => SectionStart.NewPage,
            },
            RightToLeft = properties.Switch("bidi") == true,
            FirstIsDifferent = properties.Switch("titlePg") == true,
            FirstNumber = numbers.Attr("start") is { } start ? WordXml.Whole(start, 1) : null,
            Numbers = KindOf(numbers.Attr("fmt")) ?? NumberKind.Decimal,
            ColumnLine = columns.Attr("sep") is { } line && WordXml.IsOn(line),
        };
        section = section with { Columns = ReadColumns(columns, section), Border = PageBorder(properties.Child("pgBorders"), section) };

        _page = section;
        _room = Math.Max(20, section.PageWidth - section.Left - section.Right);
        return section with
        {
            // What a section doesn't say is as in the one before.
            Header = Story("headerReference", "default") ?? previous?.Header,
            FirstHeader = Story("headerReference", "first") ?? previous?.FirstHeader,
            EvenHeader = Story("headerReference", "even") ?? previous?.EvenHeader,
            Footer = Story("footerReference", "default") ?? previous?.Footer,
            FirstFooter = Story("footerReference", "first") ?? previous?.FirstFooter,
            EvenFooter = Story("footerReference", "even") ?? previous?.EvenFooter,
        };

        IReadOnlyList<FlowBlock>? Story(string kind, string type)
        {
            var id = properties.Children(kind).FirstOrDefault(r => (r.Attr("type") ?? "default") == type).Attr("id");
            if (id is null || !_main.Links.TryGetValue(id, out var link) || link.External || _zip.Xml(link.Target)?.Root is not { } root)
            {
                return null;
            }

            _part = Part(link.Target);
            var blocks = Blocks([.. root.Flat()], TableLook.None, 0);
            _part = _main;
            return blocks;
        }
    }

    private static List<(float Width, float Gap)> ReadColumns(XElement? columns, Section section)
    {
        var room = section.PageWidth - section.Left - section.Right;
        var count = Math.Clamp(WordXml.Whole(columns.Attr("num"), 1), 1, 45);
        var gap = WordXml.Twips(columns.Attr("space")) ?? 36;
        if (columns.Attr("equalWidth") is { } equal && !WordXml.IsOn(equal) && columns.Children("col").Any())
        {
            var own = columns.Children("col").Take(45).Select(c => (Width: WordXml.Twips(c.Attr("w")) ?? 0, Gap: WordXml.Twips(c.Attr("space")) ?? 0)).Where(c => c.Width > 5).ToList();
            return own.Count > 1 ? own : [];
        }

        var width = (room - (gap * (count - 1))) / count;
        return count < 2 || width < 5 ? [] : [.. Enumerable.Repeat((width, gap), count)];
    }

    private Edges? PageBorder(XElement? borders, Section section)
    {
        if (borders is null)
        {
            return null;
        }

        // Distances count from the page or from the text; here always from the page.
        var fromPage = borders.Attr("offsetFrom") == "page";
        var edges = new Edges(Side("top", section.Top), Side("right", section.Right), Side("bottom", section.Bottom), Side("left", section.Left));
        return edges == Edges.None ? null : edges;

        Edge Side(string name, float margin) => ParagraphLook.EdgeOf(borders.Child(name), _theme) is { Width: > 0 } edge
            ? edge with { Space = Math.Max(0, fromPage ? edge.Space : Math.Abs(margin) - edge.Space - (edge.Width / 2)) }
            : Edge.None;
    }

    private static NumberKind? KindOf(string? format) => format switch
    {
        "lowerRoman" => NumberKind.LowerRoman,
        "upperRoman" => NumberKind.UpperRoman,
        "lowerLetter" => NumberKind.LowerLetter,
        "upperLetter" => NumberKind.UpperLetter,
        "decimal" or "numberInDash" => NumberKind.Decimal,
        _ => null,
    };

    // Blocks.

    private List<FlowBlock> Blocks(IReadOnlyList<XElement> elements, TableLook inside, int depth)
    {
        var blocks = new List<FlowBlock>();
        if (depth > FlowParts.MostInside)
        {
            // Nobody nests things this deep on purpose, but the words stay.
            var words = string.Join(' ', elements.SelectMany(e => e.Descendants()).Where(e => e.Name.LocalName == "t").Select(t => t.Value));
            return words.Length == 0 ? blocks : [new FlowParagraph([new TextPiece(words, Look.Default)])];
        }

        var story = new Story(this, inside, depth);
        for (var i = 0; i < elements.Count; i++)
        {
            _ct.ThrowIfCancellationRequested();
            var element = elements[i];
            switch (element.Name.LocalName)
            {
                case "p":
                    // Paragraphs with the same frame stand in one box beside the text.
                    if (Frame(element) is { } frame)
                    {
                        var members = new List<XElement> { element };
                        while (i + 1 < elements.Count && elements[i + 1].Name.LocalName == "p" && Frame(elements[i + 1]) is { } next && Same(next, frame))
                        {
                            members.Add(elements[++i]);
                        }

                        story.Waiting.Add(FrameBox(frame, members, inside, depth));
                        break;
                    }

                    story.Add(element, blocks);
                    break;
                case "tbl":
                    story.Flush(blocks, element);
                    if (Table(element, depth) is { } table)
                    {
                        blocks.Add(table);
                    }

                    break;
                case "oMathPara" or "oMath":
                    story.Add(new XElement(element.Parent!.Name.Namespace + "p", element), blocks);
                    break;
                case "altChunk":
                    break;
            }
        }

        story.Flush(blocks, null);
        AutoSpaces(blocks, story.Auto, depth > 0);
        return blocks;
    }

    /// <summary>"Automatic" room between paragraphs works as on web pages: the larger one counts, and none at the edges.</summary>
    private void AutoSpaces(List<FlowBlock> blocks, Dictionary<FlowBlock, (bool Before, bool After)> auto, bool inCell)
    {
        if (auto.Count == 0)
        {
            return;
        }

        for (var i = 0; i < blocks.Count; i++)
        {
            if (blocks[i] is not FlowParagraph paragraph || !auto.TryGetValue(paragraph, out var own))
            {
                continue;
            }

            var above = i > 0 ? blocks[i - 1] as FlowParagraph : null;
            var before = own.Before ? i == 0 || (paragraph.List is not null && above?.List is not null) ? 0 : 14 : paragraph.Before;
            var next = i + 1 < blocks.Count ? blocks[i + 1] as FlowParagraph : null;
            var after = own.After ? (inCell && i == blocks.Count - 1) || (paragraph.List is not null && next?.List is not null) ? 0 : 14 : paragraph.After;
            if (own.Before && above is not null && !_largerGap)
            {
                before = Math.Max(0, before - above.After);
            }

            blocks[i] = paragraph with { Before = before, After = after };
        }
    }

    private XElement? Frame(XElement paragraph)
    {
        var frame = paragraph.Path("pPr", "framePr");
        if (frame is null && paragraph.Path("pPr").Val("pStyle") is { } style)
        {
            frame = _styles.Find(style).Chain.Select(s => s.Path("pPr", "framePr")).LastOrDefault(f => f is not null);
        }

        // A frame of no kind and no size is no frame.
        return frame is not null && (frame.Attr("dropCap") is "drop" or "margin" || frame.Attr("w") is not null || frame.Attr("wrap") is not null || frame.Attr("hAnchor") is not null || frame.Attr("vAnchor") is not null) ? frame : null;
    }

    private static bool Same(XElement a, XElement b) => ReferenceEquals(a, b) || (a.Attributes().Count() == b.Attributes().Count() && a.Attributes().All(x => (string?)b.Attribute(x.Name) == x.Value));

    private FloatPiece FrameBox(XElement frame, IReadOnlyList<XElement> members, TableLook inside, int depth)
    {
        var width = WordXml.Twips(frame.Attr("w")) ?? 0;
        var height = WordXml.Twips(frame.Attr("h")) ?? 0;
        var drop = frame.Attr("dropCap") is "drop" or "margin";
        var story = new Story(this, inside, depth + 1);
        var blocks = new List<FlowBlock>();
        foreach (var member in members)
        {
            story.Add(member, blocks);
        }

        story.Flush(blocks, null);
        var measured = blocks.OfType<FlowParagraph>().Select(p => new SetText(p.Pieces, p.Setting, p.End).Widths().Most).DefaultIfEmpty(0).Max();
        width = width > 0 ? width : Math.Min(measured + 1, _room);
        var (across, x) = Place(frame.Attr("hAnchor") ?? (drop ? "text" : "page"), WordXml.Twips(frame.Attr("x")) ?? 0);
        var (down, y) = PlaceDown(frame.Attr("vAnchor") ?? (drop ? "text" : "page"), WordXml.Twips(frame.Attr("y")) ?? 0);
        if (frame.Attr("dropCap") == "margin")
        {
            x -= width;
        }

        var gap = WordXml.Twips(frame.Attr("hSpace")) ?? 0;
        var gapY = WordXml.Twips(frame.Attr("vSpace")) ?? 0;
        return new FloatPiece(width, height)
        {
            AcrossFrom = across,
            DownFrom = down,
            X = x,
            Y = y,
            Across = SideOf(frame.Attr("xAlign")),
            Down = SideOf(frame.Attr("yAlign")),
            Wrap = frame.Attr("wrap") switch { "none" or "notBeside" => Wrap.Above, _ => Wrap.Around },
            Away = new SKRect(gap, gapY, gap, gapY),
            Blocks = blocks,
            Padding = default,
            Grows = frame.Attr("hRule") != "exact",
        };
    }

    private static (Reference From, float At) Place(string? from, float at) => (from switch { "page" => Reference.Page, "margin" => Reference.Margin, _ => Reference.Column }, at);

    private static (Reference From, float At) PlaceDown(string? from, float at) => (from switch { "page" => Reference.Page, "margin" => Reference.Margin, _ => Reference.Paragraph }, at);

    private static Side? SideOf(string? align) => align switch
    {
        "left" or "inside" or "top" => Side.Left,
        "center" => Side.Center,
        "right" or "outside" or "bottom" => Side.Right,
        _ => null,
    };

    private byte[]? PictureBytes(string? id)
    {
        if (id is null || !_part.Links.TryGetValue(id, out var link) || link.External)
        {
            return null;
        }

        if (!_pictures.TryGetValue(link.Target, out var bytes))
        {
            _pictures[link.Target] = bytes = _zip.Has(link.Target) ? _zip.Bytes(link.Target) : null;
        }

        return bytes is { Length: > 0 } ? bytes : null;
    }
}

/// <summary>What a table style says about the text in one cell.</summary>
internal sealed record TableLook(RunLook Run, IReadOnlyList<XElement> Paragraph)
{
    public static readonly TableLook None = new(RunLook.Empty, []);
}
