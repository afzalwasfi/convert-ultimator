using System.Xml.Linq;
using ConvertUltimator.Core.Converters.Documents.Layout;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Words;

/// <summary>Reads an OpenDocument text (odt, ott) with everything that decides how it looks. Nothing it links to is opened.</summary>
internal sealed partial class OdtFlowReader
{
    private const int MostDepth = 25;

    private readonly ZipGuard _zip;
    private readonly CancellationToken _ct;
    private readonly OdtStyles _styles;
    private readonly XElement _text;
    private readonly Dictionary<string, XElement> _masters = [];
    private readonly Dictionary<string, Section> _pages = [];
    private readonly Dictionary<string, byte[]?> _pictures = [];
    private readonly Dictionary<string, OdtCounter> _countersById = [];
    private readonly Dictionary<string, OdtCounter> _countersByStyle = [];
    private readonly Dictionary<XElement, OdtLevel?[]> _levels = [];
    private readonly Dictionary<string, XElement> _controls = [];
    private readonly bool _tabsFromIndent;
    private readonly bool _largerGap;
    private readonly bool _gapAfterMark;
    private readonly OdtCounter _outline = new(0);
    private int _lists;

    /// <summary>How many cells, boxes and notes are around the text.</summary>
    private int _inside;
    private bool _evenAndOdd;

    /// <summary>Things that hang on a page and not on a paragraph, and the page they are on.</summary>
    private readonly List<(int Page, FloatPiece Piece)> _onPages = [];

    /// <summary>The section the text is in, for sizes that are a part of the page.</summary>
    private Section _page = new([]);

    /// <summary>How wide the text is here: a column, a cell or a box.</summary>
    private float _room;

    private int _column;

    /// <summary>The colour around the text, which decides whether letters without a colour are black or white.</summary>
    private SKColor? _behind;

    private OdtFlowReader(ZipGuard zip, CancellationToken ct)
    {
        _zip = zip;
        _ct = ct;
        var content = zip.Xml("content.xml")?.Root;
        var styles = zip.Xml("styles.xml")?.Root;
        if (content.Path("body", "text") is not { } text)
        {
            throw new ConversionException(content.Child("body") is null ? "This OpenDocument file is damaged: its text is missing." : "This OpenDocument file is not a text document.");
        }

        _text = text;
        _styles = new OdtStyles(styles, content);
        foreach (var master in styles.Child("master-styles").Children("master-page"))
        {
            _masters.TryAdd(master.Attr("name") ?? string.Empty, master);
        }

        foreach (var control in text.Child("forms")?.Descendants() ?? [])
        {
            if ((control.Attributes().FirstOrDefault(a => a.Name.LocalName == "id")?.Value) is { } id)
            {
                _controls.TryAdd(id, control);
            }
        }

        // Only these settings change where text goes. What a file doesn't say is as in new documents.
        var settings = zip.Xml("settings.xml")?.Root?.Descendants().Where(e => e.Name.LocalName == "config-item").ToLookup(e => e.Attr("name"), e => e.Value);
        _tabsFromIndent = settings?["TabsRelativeToIndent"].FirstOrDefault() != "false";
        _gapAfterMark = settings?["NoGapAfterNoteNumber"].FirstOrDefault() != "true";
        _largerGap = settings?["AddParaTableSpacing"].FirstOrDefault() == "false";
    }

    /// <exception cref="ConversionException">When it is damaged, locked or no OpenDocument text.</exception>
    public static Flow Read(string path, CancellationToken ct = default)
    {
        try
        {
            if (Office.PasswordCheck.IsLocked(path))
            {
                throw new ConversionException(Office.PasswordCheck.Message);
            }

            using var zip = new ZipGuard(path);
            return new OdtFlowReader(zip, ct).Read();
        }
        catch (Exception ex) when (ex is not (ConversionException or OperationCanceledException or IOException or UnauthorizedAccessException or OutOfMemoryException) || ex is InvalidDataException or EndOfStreamException)
        {
            throw new ConversionException("This OpenDocument file is damaged and could not be read.", ex);
        }
    }

    // The text and its pages.

    /// <summary>Where paragraphs go. Only the text itself can start new pages with another look.</summary>
    private sealed class Sink(bool main)
    {
        public bool Main { get; } = main;

        public List<FlowBlock> Blocks { get; set; } = [];

        /// <summary>The paragraph before asked for a new page or column after it.</summary>
        public bool PageNext { get; set; }

        public bool ColumnNext { get; set; }
    }

    private readonly List<Section> _sections = [];
    private string _master = "Standard";

    private Flow Read()
    {
        var sink = new Sink(main: true);
        if (!_masters.ContainsKey(_master) && _masters.Count > 0)
        {
            _master = _masters.Keys.First();
        }

        Use(PageOf(_master));
        Walk(_text, sink, null, 0);
        Finish(sink);
        PlaceOnPages();

        var about = _zip.Xml("meta.xml")?.Root.Child("meta");
        var usual = _styles.Find("paragraph", null).Text;
        var paper = _styles.Layout(_masters.GetValueOrDefault(_sections.Count > 0 ? _master : string.Empty).Attr("page-layout-name")).Child("page-layout-properties").Attr("background-color");
        return new Flow(_sections)
        {
            Title = Word(about.Child("title")),
            Author = Word(about.Child("creator")) ?? Word(about.Child("initial-creator")),
            Language = usual["language"] is { Length: > 0 } language and not ("none" or "zxx") ? usual["country"] is { Length: > 0 } country and not "none" ? $"{language}-{country}" : language : null,
            EvenAndOdd = _evenAndOdd,
            Paper = OdtLook.Color(paper) is { } color && color != SKColors.White ? color : null,
            DefaultTab = DefaultTab(_styles.Find("paragraph", "Standard").Paragraph),
            LargerGap = _largerGap,
        };

        static string? Word(XElement? element) => string.IsNullOrWhiteSpace(element?.Value) ? null : element.Value.Trim();
    }

    private static float DefaultTab(OdtLook paragraph) => paragraph.Length("tab-stop-distance") is > 1 and var tab ? tab : 35.45f;

    private void Use(Section page)
    {
        _page = page;
        _column = 0;
        _room = page.Columns.Count > 0 ? page.Columns[0].Width : Math.Max(20, page.PageWidth - page.Left - page.Right);
    }

    /// <summary>Closes the section so far. One without text only keeps its place, so that the next can take it.</summary>
    private bool Finish(Sink sink)
    {
        if (sink.Blocks.Count == 0 && _sections.Count > 0)
        {
            return false;
        }

        _sections.Add(_page with { Blocks = sink.Blocks });
        sink.Blocks = [];
        return true;
    }

    /// <summary>Goes on with another kind of page, or another number.</summary>
    private void Turn(Sink sink, string master, int? number)
    {
        if (sink.Blocks.Count > 0)
        {
            Finish(sink);
        }

        _master = _masters.ContainsKey(master) ? master : _master;
        var usage = _styles.Layout(_masters.GetValueOrDefault(_master).Attr("page-layout-name")).Attr("page-usage");
        Use(PageOf(_master) with { FirstNumber = number, Start = usage switch { "left" => SectionStart.EvenPage, "right" => SectionStart.OddPage, _ => SectionStart.NewPage } });
        (sink.PageNext, sink.ColumnNext) = (false, false);
    }

    private string? NextMaster(string master) => _masters.GetValueOrDefault(master).Attr("next-style-name") is { } next && next != master && _masters.ContainsKey(next) ? next : null;

    /// <summary>Does what the style of a paragraph or table says about pages before it.</summary>
    /// <returns>Whether it still has to start a page itself.</returns>
    private bool Break(Sink sink, OdtStyle style, OdtLook properties)
    {
        var page = sink.PageNext || properties["break-before"] == "page";
        var column = sink.ColumnNext || properties["break-before"] == "column";
        (sink.PageNext, sink.ColumnNext) = (properties["break-after"] == "page", properties["break-after"] == "column");
        if (!sink.Main)
        {
            return false;
        }

        var after = (sink.PageNext, sink.ColumnNext);
        var number = int.TryParse(properties["page-number"], out var n) && n > 0 ? n : (int?)null;
        if (style.Says("master-page-name") is { Length: > 0 } master && _masters.ContainsKey(master))
        {
            Turn(sink, master, number);
            page = false;
        }
        else if (page && (NextMaster(_master) is not null || number is not null))
        {
            // The first page has a look of its own and is over.
            Turn(sink, NextMaster(_master) ?? _master, number);
            page = false;
        }
        else if (column && !page)
        {
            sink.Blocks.Add(Nothing([new NewColumnPiece()]));
            _column = (_column + 1) % Math.Max(1, _page.Columns.Count);
            _room = _page.Columns.Count > 0 ? _page.Columns[_column].Width : _room;
        }

        (sink.PageNext, sink.ColumnNext) = after;
        return page && (sink.Blocks.Count > 0 || _sections.Count > 0);
    }

    /// <summary>A paragraph that takes no room.</summary>
    private static FlowParagraph Nothing(IReadOnlyList<Piece> pieces) => new(pieces) { Setting = Setting.Default with { Rule = LineRule.Exact, Line = 0.1f }, KeepWithNext = true };

    private Section PageOf(string name)
    {
        if (_pages.TryGetValue(name, out var known))
        {
            return known;
        }

        var master = _masters.GetValueOrDefault(name);
        var layout = _styles.Layout(master.Attr("page-layout-name"));
        var look = OdtLook.Empty.With(layout.Child("page-layout-properties"));
        float Margin(string side) => Math.Max(0, look.Length("margin-" + side) ?? 56.7f);
        var (edges, padding) = (look.Edges(), look.Padding());
        float Inner(string side, float pad) => edges is null ? pad : pad + look.Edge(side).Width;

        // Templates can leave the size to the country they are used in.
        var letter = _styles.Find("paragraph", null).Text["country"] is "US" or "CA" or "MX";
        var section = new Section([])
        {
            PageWidth = Math.Clamp(look.Length("page-width") ?? (letter ? 612 : 595.3f), 30, 15_000),
            PageHeight = Math.Clamp(look.Length("page-height") ?? (letter ? 792 : 841.9f), 30, 15_000),
            Left = Margin("left") + Inner("left", padding.Left),
            Right = Margin("right") + Inner("right", padding.Right),
            Top = Margin("top") + Inner("top", padding.Top),
            Bottom = Margin("bottom") + Inner("bottom", padding.Bottom),
            Numbers = OdtLevel.KindOf(look["num-format"]),
            RightToLeft = look["writing-mode"] is "rl-tb" or "rl",
        };
        if (section.PageWidth - section.Left - section.Right < 20)
        {
            section = section with { Left = 10, Right = 10 };
        }

        if (edges is not null)
        {
            section = section with
            {
                Border = new Edges(edges.Top with { Space = Margin("top") }, edges.Right with { Space = Margin("right") }, edges.Bottom with { Space = Margin("bottom") }, edges.Left with { Space = Margin("left") }),
            };
        }

        section = section with { HeaderAt = section.Top, FooterAt = section.Bottom, Columns = Columns(look.Part("columns"), section.PageWidth - section.Left - section.Right), ColumnLine = look.Part("columns").Child("column-sep") is not null };

        // While its headers are read they need the size of the page.
        var (before, room, behind) = (_page, _room, _behind);
        _page = section;
        _room = section.PageWidth - section.Left - section.Right;
        _behind = null;
        _styles.InPages = true;
        var (header, footer) = (Story(master, "header", null), Story(master, "footer", null));
        section = Room(section, layout, header is not null, footer is not null) with { Header = header, Footer = footer };
        if (Story(master, "header-left", header) is { } evenHeader)
        {
            section = section with { EvenHeader = evenHeader, EvenFooter = Story(master, "footer-left", footer) ?? footer };
        }
        else if (Story(master, "footer-left", footer) is { } evenFooter)
        {
            section = section with { EvenHeader = header, EvenFooter = evenFooter };
        }

        if (section.EvenHeader is not null || section.EvenFooter is not null)
        {
            _evenAndOdd = true;
        }

        if (Story(master, "header-first", header) is { } firstHeader)
        {
            section = section with { FirstIsDifferent = true, FirstHeader = firstHeader, FirstFooter = Story(master, "footer-first", footer) ?? footer };
        }
        else if (Story(master, "footer-first", footer) is { } firstFooter)
        {
            section = section with { FirstIsDifferent = true, FirstHeader = header, FirstFooter = firstFooter };
        }

        _styles.InPages = false;
        (_page, _room, _behind) = (before, room, behind);
        _pages[name] = section;

        // Text that runs over from a first page goes on with the headers of the next kind of page.
        if (NextMaster(name) is { } next && !_pages.ContainsKey(next))
        {
            _ = PageOf(next);
        }

        if (NextMaster(name) is { } after && _pages.TryGetValue(after, out var following) && !section.FirstIsDifferent)
        {
            section = section with
            {
                FirstIsDifferent = true,
                FirstHeader = header ?? [],
                FirstFooter = footer ?? [],
                Header = following.Header,
                Footer = following.Footer,
                EvenHeader = following.EvenHeader,
                EvenFooter = following.EvenFooter,
                HeaderAt = header is null ? following.HeaderAt : section.HeaderAt,
                HeaderGap = header is null ? following.HeaderGap : section.HeaderGap,
                FooterAt = footer is null ? following.FooterAt : section.FooterAt,
                FooterGap = footer is null ? following.FooterGap : section.FooterGap,
            };
        }

        return _pages[name] = section;
    }

    /// <summary>The room that headers and footers take from the text.</summary>
    private static Section Room(Section section, XElement? layout, bool header, bool footer)
    {
        var (above, below) = (layout.Path("header-style", "header-footer-properties"), layout.Path("footer-style", "header-footer-properties"));
        if (header && above is not null)
        {
            var (height, gap, fixedGap) = Sizes(above, "bottom");
            section = section with { Top = section.Top + Math.Max(height, gap), HeaderGap = fixedGap ? gap : 0 };
        }

        if (footer && below is not null)
        {
            var (height, gap, fixedGap) = Sizes(below, "top");
            section = section with { Bottom = section.Bottom + Math.Max(height, gap), FooterGap = fixedGap ? gap : 0 };
        }

        return section;

        // The height counts with the distance to the text.
        static (float Height, float Gap, bool Fixed) Sizes(XElement properties, string side)
        {
            var look = OdtLook.Empty.With(properties);
            return (Math.Clamp(look.Length("min-height") ?? look.Length("height") ?? 0, 0, 2000), Math.Clamp(look.Length("margin-" + side) ?? 0, 0, 2000), !look.Is("dynamic-spacing"));
        }
    }

    /// <param name="usual">What the other pages have. Without it, there is nothing special about these.</param>
    private List<FlowBlock>? Story(XElement? master, string name, List<FlowBlock>? usual)
    {
        if (master.Child(name) is not { } story || story.Attr("display") == "false" || (name.Contains('-') && usual is null && !story.HasElements))
        {
            return null;
        }

        var sink = new Sink(main: false);
        if (story.Child("region-left") is not null || story.Child("region-center") is not null || story.Child("region-right") is not null)
        {
            foreach (var region in story.Elements())
            {
                Walk(region, sink, null, 1);
            }
        }
        else
        {
            Walk(story, sink, null, 1);
        }

        return sink.Blocks;
    }

    private static List<(float Width, float Gap)> Columns(XElement? columns, float room)
    {
        var count = Math.Clamp(WordXml.Whole(columns.Attr("column-count"), 1), 1, 45);
        if (count < 2)
        {
            return [];
        }

        var gap = OdtLook.Points(columns.Attr("column-gap")) ?? 0;
        var own = columns.Children("column").Take(count).ToList();
        if (own.Count == count)
        {
            // Shares of the whole width, each with its half of the gaps inside.
            var shares = own.Select(c => Math.Max(0.001f, float.TryParse((c.Attr("rel-width") ?? "1").TrimEnd('*'), System.Globalization.CultureInfo.InvariantCulture, out var s) ? s : 1)).ToList();
            var all = shares.Sum();
            var made = new List<(float, float)>();
            for (var i = 0; i < count; i++)
            {
                float Inset(int at, string side) => at >= 0 && at < count ? OdtLook.Points(own[at].Attr(side)) ?? 0 : 0;
                made.Add((Math.Max(5, (room * shares[i] / all) - Inset(i, "start-indent") - Inset(i, "end-indent")), Inset(i, "end-indent") + Inset(i + 1, "start-indent")));
            }

            return made;
        }

        var width = (room - (gap * (count - 1))) / count;
        return width < 5 ? [] : [.. Enumerable.Repeat((width, gap), count)];
    }

    /// <summary>Goes through what stands one under the other.</summary>
    private void Walk(XElement parent, Sink sink, ListState? list, int depth)
    {
        if (depth > MostDepth || _inside > FlowParts.MostInside)
        {
            // Nobody nests things this deep on purpose, but the words stay.
            if (Plain(parent.Value).Trim() is { Length: > 0 } words)
            {
                sink.Blocks.Add(new FlowParagraph([new TextPiece(words, LookOf(_styles.Find("paragraph", null).Text, Letters.Latin, null))]));
            }

            return;
        }

        foreach (var element in parent.Elements())
        {
            _ct.ThrowIfCancellationRequested();
            switch (element.Name.LocalName)
            {
                case "p" or "h":
                    Paragraph(element, sink, list, depth);
                    break;
                case "list":
                    List(element, sink, list, depth);
                    break;
                case "numbered-paragraph":
                    Numbered(element, sink, depth);
                    break;
                case "table":
                    Table(element, sink, depth);
                    break;
                case "section":
                    TextSection(element, sink, list, depth);
                    break;
                case "table-of-content" or "alphabetical-index" or "illustration-index" or "table-index" or "object-index" or "user-index" or "bibliography":
                    Walk(element.Child("index-body") ?? element, sink, list, depth + 1);
                    break;
                case "index-title" or "index-body":
                    Walk(element, sink, list, depth + 1);
                    break;
                case "tracked-changes" or "forms" or "sequence-decls" or "variable-decls" or "user-field-decls" or "dde-connection-decls" or "annotation" or "soft-page-break":
                    break;
                default:
                    // Things on the page itself stand among the paragraphs.
                    if (Drawn(element, null, depth + 1) is { Count: > 0 } pieces)
                    {
                        var number = Math.Max(1, WordXml.Whole(element.Attr("anchor-page-number"), 1));
                        foreach (var piece in pieces)
                        {
                            if (sink.Main && element.Attr("anchor-type") == "page" && piece is FloatPiece floating)
                            {
                                _onPages.Add((number, floating));
                            }
                            else
                            {
                                sink.Blocks.Add(Nothing([piece]));
                            }
                        }
                    }

                    break;
            }
        }
    }

    /// <summary>Hangs what belongs to a page on a paragraph that is surely on it. Behind the first page only page breaks in the text tell where that is.</summary>
    private void PlaceOnPages()
    {
        foreach (var (page, piece) in _onPages)
        {
            var number = 1;
            var (section, block) = (0, 0);
            for (var s = 0; s < _sections.Count && number < page; s++)
            {
                number += s > 0 && _sections[s].Start is not (SectionStart.SamePage or SectionStart.NewColumn) ? 1 : 0;
                for (var b = 0; b < _sections[s].Blocks.Count && number <= page; b++)
                {
                    number += _sections[s].Blocks[b] is FlowParagraph { NewPage: true } && (b > 0 || s == 0) ? 1 : 0;
                    (section, block) = number <= page ? (s, b) : (section, block);
                }
            }

            if (_sections.Count == 0 || section >= _sections.Count)
            {
                continue;
            }

            var blocks = _sections[section].Blocks.ToList();
            var at = blocks.FindIndex(Math.Min(block, Math.Max(0, blocks.Count - 1)), b => b is FlowParagraph);
            if (at >= 0)
            {
                var paragraph = (FlowParagraph)blocks[at];
                blocks[at] = paragraph with { Pieces = [piece, .. paragraph.Pieces] };
            }
            else
            {
                blocks.Insert(0, Nothing([piece]));
            }

            _sections[section] = _sections[section] with { Blocks = blocks };
        }
    }

    private void TextSection(XElement element, Sink sink, ListState? list, int depth)
    {
        if (element.Attr("display") == "none" || (element.Attr("display") == "condition" && element.Attr("is-hidden") == "true"))
        {
            return;
        }

        var look = _styles.Find("section", element.Attr("style-name")).Own;
        var around = _page;
        var columns = sink.Main ? Columns(look.Part("columns"), _page.PageWidth - _page.Left - _page.Right) : [];
        if (columns.Count < 2)
        {
            Walk(element, sink, list, depth + 1);
            return;
        }

        Go(columns, look.Part("columns").Child("column-sep") is not null);
        Walk(element, sink, list, depth + 1);

        // Inside, the pages can have changed; the columns end here in any case.
        Go(_page.PageWidth == around.PageWidth ? around.Columns : [], around.ColumnLine);

        void Go(IReadOnlyList<(float, float)> next, bool line)
        {
            var pages = _page with { Columns = next, ColumnLine = line };
            if (sink.Blocks.Count > 0)
            {
                Finish(sink);
                pages = pages with { Start = SectionStart.SamePage, FirstNumber = null };
            }

            Use(pages);
        }
    }

    // Lists.

    private sealed record ListState(XElement? Style, string? StyleName, int Level, OdtCounter Counter)
    {
        /// <summary>The item still waits for its first paragraph, which gets the number.</summary>
        public bool Pending { get; set; }

        public int? Start { get; init; }
    }

    private OdtLevel?[] Levels(XElement? style)
    {
        if (style is null)
        {
            return new OdtLevel?[OdtLevel.Most];
        }

        return _levels.TryGetValue(style, out var known) ? known : _levels[style] = OdtLevel.Read(style);
    }

    private void List(XElement list, Sink sink, ListState? outer, int depth)
    {
        var name = list.Attr("style-name") ?? outer?.StyleName;
        var style = _styles.List(name);
        OdtCounter? counter = outer?.Counter;
        if (counter is null)
        {
            if (list.Attr("continue-list") is { } id)
            {
                counter = _countersById.GetValueOrDefault(id);
            }
            else if (list.Attr("continue-numbering") == "true")
            {
                counter = _countersByStyle.GetValueOrDefault(name ?? string.Empty);
            }

            counter ??= new OdtCounter(++_lists);
        }

        if (list.Attributes().FirstOrDefault(a => a.Name == XNamespace.Xml + "id")?.Value is { } own)
        {
            _countersById[own] = counter;
        }

        _countersByStyle[name ?? string.Empty] = counter;
        var level = outer is null ? 0 : Math.Min(outer.Level + 1, OdtLevel.Most - 1);
        foreach (var item in list.Elements().Where(e => e.Name.LocalName is "list-item" or "list-header"))
        {
            var (itemName, itemStyle) = (name, style);
            if (item.Attr("style-override") is { } other && _styles.List(other) is { } found)
            {
                (itemName, itemStyle) = (other, found);
            }

            var state = new ListState(itemStyle, itemName, level, counter)
            {
                Pending = item.Name.LocalName == "list-item",
                Start = item.Attr("start-value") is { } start ? Math.Clamp(WordXml.Whole(start, 1), 0, 1_000_000) : null,
            };
            Walk(item, sink, state, depth + 1);
        }
    }

    private void Numbered(XElement element, Sink sink, int depth)
    {
        var name = element.Attr("style-name");
        var id = element.Attr("list-id") ?? name ?? string.Empty;
        if (!_countersById.TryGetValue(id, out var counter))
        {
            _countersById[id] = counter = new OdtCounter(++_lists);
        }

        var level = Math.Clamp(WordXml.Whole(element.Attr("level"), 1) - 1, 0, OdtLevel.Most - 1);
        Walk(element, sink, new ListState(_styles.List(name), name, level, counter) { Pending = true, Start = element.Attr("start-value") is { } start ? WordXml.Whole(start, 1) : null }, depth + 1);
    }

    private byte[]? PictureBytes(string? target)
    {
        if (target is null || target.Contains("://", StringComparison.Ordinal) || target.StartsWith("../", StringComparison.Ordinal))
        {
            return null;
        }

        var name = ZipGuard.Resolve(string.Empty, target);
        if (!_pictures.TryGetValue(name, out var bytes))
        {
            _pictures[name] = bytes = _zip.Has(name) ? _zip.Bytes(name) : null;
        }

        return bytes is { Length: > 0 } ? bytes : null;
    }
}
