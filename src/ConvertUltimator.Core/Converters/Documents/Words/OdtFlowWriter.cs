using System.Globalization;
using System.IO.Compression;
using System.Text;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.TextFiles;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Words;

/// <summary>Writes an OpenDocument text that can be edited: with styles, lists that count, tables, headers and notes.</summary>
internal sealed partial class OdtFlowWriter
{
    private const string Names = "xmlns:office=\"urn:oasis:names:tc:opendocument:xmlns:office:1.0\" xmlns:style=\"urn:oasis:names:tc:opendocument:xmlns:style:1.0\" xmlns:text=\"urn:oasis:names:tc:opendocument:xmlns:text:1.0\" "
        + "xmlns:table=\"urn:oasis:names:tc:opendocument:xmlns:table:1.0\" xmlns:draw=\"urn:oasis:names:tc:opendocument:xmlns:drawing:1.0\" xmlns:fo=\"urn:oasis:names:tc:opendocument:xmlns:xsl-fo-compatible:1.0\" xmlns:xlink=\"http://www.w3.org/1999/xlink\" "
        + "xmlns:dc=\"http://purl.org/dc/elements/1.1/\" xmlns:meta=\"urn:oasis:names:tc:opendocument:xmlns:meta:1.0\" xmlns:svg=\"urn:oasis:names:tc:opendocument:xmlns:svg-compatible:1.0\" xmlns:config=\"urn:oasis:names:tc:opendocument:xmlns:config:1.0\" "
        + "xmlns:ooo=\"http://openoffice.org/2004/office\" xmlns:loext=\"urn:org:documentfoundation:names:experimental:office:xmlns:loext:1.0\" office:version=\"1.3\"";

    private const int MostDepth = 40;

    private readonly Flow _flow;
    private readonly CancellationToken _ct;
    private readonly OdtLooks _looks;
    private readonly ListBook _lists;
    private readonly OdtPool _content = new(string.Empty);
    private readonly OdtPool _pages = new("M");
    private readonly StringBuilder _layouts = new();
    private readonly StringBuilder _masters = new();
    private readonly StringBuilder _named = new();
    private readonly HashSet<ListPlan> _shown = new(ReferenceEqualityComparer.Instance as IEqualityComparer<ListPlan>);
    private readonly Dictionary<FlowParts.Stored, string> _media = new(ReferenceEqualityComparer.Instance as IEqualityComparer<FlowParts.Stored>);
    private readonly Dictionary<string, (string Name, FlowParts.Stored Stored)> _files = [];
    private readonly HashSet<string> _marks = [];

    /// <summary>Names of a paragraph that is not there any more; the next one gets them.</summary>
    private readonly List<string> _waiting = [];
    private StringBuilder _out = new();
    private int _masterCount;
    private int _drawings;
    private int _footCount;
    private int _endCount;
    private bool _inNote;

    /// <summary>The width there is for a table.</summary>
    private float _room;

    private Look? _footMark;
    private Look? _endMark;

    /// <summary>What the next paragraph or table has to start: a page, a column or another kind of page.</summary>
    private string _break = string.Empty;
    private string _master = string.Empty;

    private OdtFlowWriter(Flow flow, CancellationToken ct)
    {
        _flow = flow;
        _ct = ct;
        _looks = new OdtLooks(flow) { Pool = _content };
        _lists = new ListBook(flow);
    }

    public static void Write(Flow flow, string path, string title, CancellationToken ct)
    {
        var writer = new OdtFlowWriter(flow, ct);
        writer.Body();
        using var file = File.Create(path);
        using var zip = new ZipArchive(file, ZipArchiveMode.Create);
        writer.Pack(zip, title);
    }

    // The package.

    private void Pack(ZipArchive zip, string title)
    {
        const string kind = "application/vnd.oasis.opendocument.text";

        // The first part, and never packed, so that programs can tell the kind of file from its first bytes.
        using (var type = zip.CreateEntry("mimetype", CompressionLevel.NoCompression).Open())
        {
            type.Write(Encoding.ASCII.GetBytes(kind));
        }

        // Styles name the fonts, so they are finished before the list of fonts is written.
        var styles = _looks.Styles(_flow.Language, _flow.DefaultTab).Append(_named).Append(NoteStyles());
        var fonts = _looks.Fonts();
        Add("content.xml", new StringBuilder($"<office:document-content {Names}>").Append(fonts).Append("<office:automatic-styles>").Append(_content.Text).Append("</office:automatic-styles><office:body><office:text>").Append(_out).Append("</office:text></office:body></office:document-content>"));
        Add("styles.xml", new StringBuilder($"<office:document-styles {Names}>").Append(fonts).Append("<office:styles>").Append(styles).Append("</office:styles><office:automatic-styles>").Append(_layouts).Append(_pages.Text).Append("</office:automatic-styles><office:master-styles>").Append(_masters).Append("</office:master-styles></office:document-styles>"));
        Add("settings.xml", new StringBuilder($"<office:document-settings {Names}><office:settings><config:config-item-set config:name=\"ooo:configuration-settings\">")
            .Append(Setting("AddParaTableSpacing", !_flow.LargerGap)).Append(Setting("AddParaTableSpacingAtStart", true)).Append(Setting("TabsRelativeToIndent", true)).Append(Setting("NoGapAfterNoteNumber", true)).Append(Setting("AddParaSpacingToTableCells", true)).Append(Setting("AddParaLineSpacingToTableCells", true))
            .Append(Setting("AddExternalLeading", true)).Append(Setting("AddVerticalFrameOffsets", true)).Append(Setting("PropLineSpacingShrinksFirstLine", true)).Append(Setting("CollapseEmptyCellPara", true)).Append(Setting("ContinuousEndnotes", ContinuousEndnotes()))
            .Append(Setting("UseFormerLineSpacing", false)).Append(Setting("UseFormerObjectPositioning", false)).Append(Setting("UseFormerTextWrapping", false)).Append(Setting("UseOldNumbering", false)).Append(Setting("UseOldPrinterMetrics", false))
            .Append("</config:config-item-set></office:settings></office:document-settings>"));
        Add("meta.xml", new StringBuilder(string.Create(CultureInfo.InvariantCulture, $"<office:document-meta {Names}><office:meta><meta:generator>Convert Ultimator</meta:generator><dc:title>{Escape(_flow.Title ?? title)}</dc:title><meta:initial-creator>{Escape(_flow.Author ?? string.Empty)}</meta:initial-creator><dc:creator>{Escape(_flow.Author ?? string.Empty)}</dc:creator><meta:creation-date>{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ss}</meta:creation-date></office:meta></office:document-meta>")));
        var list = new StringBuilder($"<manifest:manifest xmlns:manifest=\"urn:oasis:names:tc:opendocument:xmlns:manifest:1.0\" manifest:version=\"1.3\"><manifest:file-entry manifest:full-path=\"/\" manifest:version=\"1.3\" manifest:media-type=\"{kind}\"/>");
        foreach (var name in new[] { "content.xml", "styles.xml", "settings.xml", "meta.xml" })
        {
            list.Append($"<manifest:file-entry manifest:full-path=\"{name}\" manifest:media-type=\"text/xml\"/>");
        }

        foreach (var (name, stored) in _files.Values)
        {
            _ct.ThrowIfCancellationRequested();
            using var picture = zip.CreateEntry(name, stored.Extension is ".png" or ".jpg" or ".gif" ? CompressionLevel.NoCompression : CompressionLevel.Optimal).Open();
            picture.Write(stored.Bytes);
            list.Append($"<manifest:file-entry manifest:full-path=\"{name}\" manifest:media-type=\"{stored.Type}\"/>");
        }

        Add("META-INF/manifest.xml", list.Append("</manifest:manifest>"));

        void Add(string name, StringBuilder text)
        {
            using var part = new StreamWriter(zip.CreateEntry(name, CompressionLevel.Optimal).Open(), new UTF8Encoding(false));
            part.Write("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n");
            part.Write(text);
        }

        // LibreOffice crashes when endnotes continue after a last page in columns, so there they get their own page.
        bool ContinuousEndnotes() => _flow.Sections.Count > 0 && _flow.Sections[^1].Columns.Count < 2 && FlowParts.Paragraphs(_flow).Any(p => p.Pieces.Any(x => x is NotePiece { AtEnd: true }));

        static string Setting(string name, bool on) => $"<config:config-item config:name=\"{name}\" config:type=\"boolean\">{(on ? "true" : "false")}</config:config-item>";
    }

    /// <summary>How the numbers of notes look, in the text and in front of the note.</summary>
    private string NoteStyles()
    {
        var raised = " style:text-position=\"super 58%\"";
        string Of(Look? mark) => mark is null or { Script: Script.Super } ? raised : string.Empty;
        return "<style:style style:name=\"Internet_20_link\" style:display-name=\"Internet link\" style:family=\"text\"/>"
            + $"<style:style style:name=\"Footnote_20_anchor\" style:display-name=\"Footnote anchor\" style:family=\"text\"><style:text-properties{raised}/></style:style><style:style style:name=\"Endnote_20_anchor\" style:display-name=\"Endnote anchor\" style:family=\"text\"><style:text-properties{raised}/></style:style>"
            + $"<style:style style:name=\"Footnote_20_Symbol\" style:display-name=\"Footnote Symbol\" style:family=\"text\"><style:text-properties{Of(_footMark)}/></style:style><style:style style:name=\"Endnote_20_Symbol\" style:display-name=\"Endnote Symbol\" style:family=\"text\"><style:text-properties{Of(_endMark)}/></style:style>"
            + $"<text:notes-configuration text:note-class=\"footnote\" text:citation-style-name=\"Footnote_20_Symbol\" text:citation-body-style-name=\"Footnote_20_anchor\" style:num-format=\"{Format(_footKind)}\" text:start-value=\"0\" text:footnotes-position=\"page\" text:start-numbering-at=\"document\"/>"
            + $"<text:notes-configuration text:note-class=\"endnote\" text:citation-style-name=\"Endnote_20_Symbol\" text:citation-body-style-name=\"Endnote_20_anchor\" style:num-format=\"{Format(_endKind)}\" text:start-value=\"0\"/>";
    }

    private NumberKind _footKind = NumberKind.Decimal;
    private NumberKind _endKind = NumberKind.LowerRoman;

    private static string Escape(string text) => HtmlWriter.Escape(DocumentText.Clean(text));

    private static string Length(float points) => OdtLooks.Length(points);

    private static string Format(NumberKind kind) => kind switch { NumberKind.LowerRoman => "i", NumberKind.UpperRoman => "I", NumberKind.LowerLetter => "a", NumberKind.UpperLetter => "A", _ => "1" };

    // Pages.

    private void Body()
    {
        var notes = FlowParts.Paragraphs(_flow).SelectMany(p => p.Pieces).OfType<NotePiece>().ToList();
        _footKind = Kind([.. notes.Where(n => !n.AtEnd).Select(n => n.Mark)], NumberKind.Decimal);
        _endKind = Kind([.. notes.Where(n => n.AtEnd).Select(n => n.Mark)], NumberKind.LowerRoman);

        var sections = _flow.Sections.Count == 0 ? [new Section([])] : _flow.Sections;
        var page = sections[0];
        for (var i = 0; i < sections.Count; i++)
        {
            var section = sections[i];
            var goesOn = i > 0 && section.Start is SectionStart.SamePage or SectionStart.NewColumn && Math.Abs(section.PageWidth - page.PageWidth) < 1 && Math.Abs(section.PageHeight - page.PageHeight) < 1;

            // Columns of the page can't change on the page, those of a part of the text can.
            var wholePage = !goesOn && (i + 1 == sections.Count || sections[i + 1].Start is not (SectionStart.SamePage or SectionStart.NewColumn));
            if (!goesOn)
            {
                page = section;
                var name = Master(section, wholePage);
                _master = $" style:master-page-name=\"{name}\"";
                _break = section.FirstNumber is { } first && first > 0 ? $" style:page-number=\"{first}\"" : string.Empty;
            }

            _room = FlowParts.RoomOf(section);
            var (left, right) = (section.Left - page.Left, section.Right - page.Right);
            var part = (section.Columns.Count > 1 && !wholePage) || (goesOn && (Math.Abs(left) > 1 || Math.Abs(right) > 1));
            if (part)
            {
                var look = _content.Name("Sect", "section", null, string.Empty, $"<style:section-properties fo:margin-left=\"{Length(left)}\" fo:margin-right=\"{Length(right)}\" style:editable=\"false\">{Columns(section)}</style:section-properties>");
                _out.Append($"<text:section text:style-name=\"{look}\" text:name=\"Section{i + 1}\">");
            }

            Blocks(section.Blocks.Count == 0 ? [new FlowParagraph([])] : section.Blocks, 0);
            if (_break.Length > 0 && !part && i == sections.Count - 1)
            {
                Paragraph(new FlowParagraph([]), 0);
            }

            _out.Append(part ? "</text:section>" : string.Empty);
        }
    }

    private static NumberKind Kind(List<string> marks, NumberKind usual)
    {
        foreach (var kind in Enum.GetValues<NumberKind>())
        {
            if (marks.Count > 0 && marks.Index().All(m => m.Item == Numbering.Text(m.Index + 1, kind)))
            {
                return kind;
            }
        }

        return usual;
    }

    private static string Columns(Section section)
    {
        if (section.Columns.Count < 2)
        {
            return "<style:columns fo:column-count=\"1\" fo:column-gap=\"0pt\"/>";
        }

        var text = new StringBuilder($"<style:columns fo:column-count=\"{section.Columns.Count}\">");
        text.Append(section.ColumnLine ? "<style:column-sep style:width=\"0.5pt\" style:color=\"#000000\" style:height=\"100%\" style:vertical-align=\"top\"/>" : string.Empty);
        for (var i = 0; i < section.Columns.Count; i++)
        {
            // Each column has half of the gap on either side.
            var before = i > 0 ? section.Columns[i - 1].Gap / 2 : 0;
            var after = i + 1 < section.Columns.Count ? section.Columns[i].Gap / 2 : 0;
            text.Append(CultureInfo.InvariantCulture, $"<style:column style:rel-width=\"{Math.Max(1, (int)((section.Columns[i].Width + before + after) * 20))}*\" fo:start-indent=\"{Length(before)}\" fo:end-indent=\"{Length(after)}\"/>");
        }

        return text.Append("</style:columns>").ToString();
    }

    private string Master(Section s, bool columns)
    {
        var number = ++_masterCount;
        var name = number == 1 ? "Standard" : $"Page_20_{number}";
        var even = _flow.EvenAndOdd;
        var header = s.Header is not null || (even && s.EvenHeader is not null) || (s.FirstIsDifferent && s.FirstHeader is not null);
        var footer = s.Footer is not null || (even && s.EvenFooter is not null) || (s.FirstIsDifferent && s.FirstFooter is not null);
        var (top, bottom) = (Math.Abs(s.Top), Math.Abs(s.Bottom));
        var (above, below) = (header ? Math.Min(s.HeaderAt, top) : top, footer ? Math.Min(s.FooterAt, bottom) : bottom);
        var (left, right) = (Math.Max(0, s.Left), Math.Max(0, s.Right));
        var border = string.Empty;
        if (s.Border is { } b)
        {
            // The margin is outside the line, the distance to the text inside.
            var padding = new SKRect(Inside(ref left, b.Left), Inside(ref above, b.Top), Inside(ref right, b.Right), Inside(ref below, b.Bottom));
            border = OdtLooks.Lines(b, padding);
        }

        _layouts.Append(CultureInfo.InvariantCulture, $"<style:page-layout style:name=\"Layout{number}\"><style:page-layout-properties fo:page-width=\"{Length(s.PageWidth)}\" fo:page-height=\"{Length(s.PageHeight)}\" style:num-format=\"{Format(s.Numbers)}\" style:print-orientation=\"{(s.PageWidth > s.PageHeight ? "landscape" : "portrait")}\"");
        _layouts.Append($" fo:margin-top=\"{Length(above)}\" fo:margin-bottom=\"{Length(below)}\" fo:margin-left=\"{Length(left)}\" fo:margin-right=\"{Length(right)}\"{border} style:writing-mode=\"{(s.RightToLeft ? "rl-tb" : "lr-tb")}\"{(_flow.Paper is { } paper ? $" fo:background-color=\"{OdtLooks.Color(paper)}\"" : string.Empty)}>");
        _layouts.Append(columns ? Columns(s) : string.Empty).Append("<style:footnote-sep style:width=\"0.5pt\" style:distance-before-sep=\"3pt\" style:distance-after-sep=\"3pt\" style:line-style=\"solid\" style:adjustment=\"left\" style:rel-width=\"33%\" style:color=\"#000000\"/></style:page-layout-properties>");
        _layouts.Append(header ? Room("header", top - Math.Min(s.HeaderAt, top), s.HeaderGap, "bottom", s.Top < 0) : "<style:header-style/>").Append(footer ? Room("footer", bottom - Math.Min(s.FooterAt, bottom), s.FooterGap, "top", s.Bottom < 0) : "<style:footer-style/>").Append("</style:page-layout>");

        var (outside, pool, marks) = (_out, _looks.Pool, (_break, _master));
        _room = s.PageWidth - s.Left - s.Right;
        (_out, _looks.Pool, _break, _master) = (_masters, _pages, string.Empty, string.Empty);
        _out.Append($"<style:master-page style:name=\"{name}\"{(number == 1 ? string.Empty : $" style:display-name=\"Page {number}\"")} style:page-layout-name=\"Layout{number}\">");
        if (header)
        {
            Story("header", s.Header, s.EvenHeader, s.FirstHeader);
        }

        if (footer)
        {
            Story("footer", s.Footer, s.EvenFooter, s.FirstFooter);
        }

        _out.Append("</style:master-page>");
        (_out, _looks.Pool, (_break, _master)) = (outside, pool, marks);
        return name;

        static float Inside(ref float margin, Edge edge)
        {
            var all = margin;
            margin = Math.Min(all, edge.Space);
            return Math.Max(0, all - margin - edge.Width);
        }

        static string Room(string kind, float height, float gap, string side, bool still) =>
            $"<style:{kind}-style><style:header-footer-properties {(still ? "svg:height" : "fo:min-height")}=\"{Length(Math.Max(0, height))}\" fo:margin-{side}=\"{Length(gap)}\"{(gap > 0 ? " style:dynamic-spacing=\"false\"" : string.Empty)}/></style:{kind}-style>";

        void Story(string kind, IReadOnlyList<FlowBlock>? usual, IReadOnlyList<FlowBlock>? evenPages, IReadOnlyList<FlowBlock>? first)
        {
            One(kind, usual);
            if (even)
            {
                One(kind + "-left", evenPages);
            }

            if (s.FirstIsDifferent)
            {
                One(kind + "-first", first);
            }
        }

        void One(string element, IReadOnlyList<FlowBlock>? blocks)
        {
            _out.Append($"<style:{element}>");
            Blocks(blocks is { Count: > 0 } ? blocks : [new FlowParagraph([])], 0);
            _out.Append($"</style:{element}>");
        }
    }

    // Blocks and lists.

    /// <summary>The list that is open: a plan, and how many levels of it.</summary>
    private sealed class OpenList(ListPlan plan)
    {
        public ListPlan Plan { get; } = plan;

        public int Levels { get; set; }
    }

    private void Blocks(IReadOnlyList<FlowBlock> blocks, int depth)
    {
        if (depth > MostDepth)
        {
            return;
        }

        OpenList? open = null;
        foreach (var block in blocks)
        {
            _ct.ThrowIfCancellationRequested();
            var use = block is FlowParagraph { List: not null } item && _lists.Find(item) is { } found && (item.List.Ordered || new StringInfo(item.List.Text).LengthInTextElements == 1) ? found : null;
            if (open is not null && (use is null || use.Plan != open.Plan))
            {
                Close(open, 0);
                open = null;
            }

            switch (block)
            {
                case FlowParagraph paragraph when use is not null:
                    var resumed = false;
                    if (open is null)
                    {
                        open = new OpenList(use.Plan);
                        resumed = !_shown.Add(use.Plan);
                        if (!resumed)
                        {
                            Describe(use.Plan);
                        }
                    }

                    Item(open, use, paragraph, resumed);
                    Paragraph(paragraph, depth, use);
                    break;
                case FlowParagraph paragraph:
                    Paragraph(paragraph, depth);
                    break;
                case FlowTable { Rows.Count: > 0 } table:
                    Table(table, depth);
                    break;
            }
        }

        if (open is not null)
        {
            Close(open, 0);
        }
    }

    private void Close(OpenList open, int levels)
    {
        for (; open.Levels > levels; open.Levels--)
        {
            _out.Append("</text:list-item></text:list>");
        }
    }

    private void Item(OpenList open, ListUse use, FlowParagraph paragraph, bool resumed)
    {
        var start = paragraph.List!.Ordered && (use.Restart is not null || resumed) ? $" text:start-value=\"{Math.Max(0, paragraph.List.Number)}\"" : string.Empty;
        Close(open, use.Level + 1);
        if (open.Levels == use.Level + 1)
        {
            _out.Append($"</text:list-item><text:list-item{start}>");
            return;
        }

        for (; open.Levels <= use.Level; open.Levels++)
        {
            _out.Append(open.Levels == 0 ? $"<text:list text:style-name=\"List{use.Plan.Id}\"{(resumed ? " text:continue-numbering=\"true\"" : string.Empty)}>" : "<text:list>");
            _out.Append($"<text:list-item{(open.Levels == use.Level ? start : string.Empty)}>");
        }
    }

    /// <summary>The style of a list goes with the named ones, since headers and the text can both use it.</summary>
    private void Describe(ListPlan plan)
    {
        var text = new StringBuilder($"<text:list-style style:name=\"List{plan.Id}\" style:display-name=\"List {plan.Id}\">");
        for (var i = 0; i < ListPlan.Most; i++)
        {
            var level = plan.Levels[i];
            var place = new StringBuilder("<style:list-level-properties text:list-level-position-and-space-mode=\"label-alignment\"");
            place.Append(level?.Side switch { Side.Center => " fo:text-align=\"center\"", Side.Right => " fo:text-align=\"end\"", _ => string.Empty }).Append("><style:list-level-label-alignment text:label-followed-by=\"");
            var (left, first) = level is null ? (36f * (i + 1), -18f) : (level.Left, level.First);
            place.Append(level?.Follow switch { ListFollow.Space => "space", ListFollow.Nothing => "nothing", _ => "listtab" }).Append($"\"{(first < 0 ? $" text:list-tab-stop-position=\"{Length(left)}\"" : string.Empty)} fo:text-indent=\"{Length(first)}\" fo:margin-left=\"{Length(left)}\"/></style:list-level-properties>");
            if (level is null)
            {
                text.Append(CultureInfo.InvariantCulture, $"<text:list-level-style-number text:level=\"{i + 1}\" style:num-suffix=\".\" style:num-format=\"1\" text:start-value=\"{Math.Max(1, plan.Before[i] ?? 1)}\">{place}</text:list-level-style-number>");
                continue;
            }

            var letters = OdtLooks.Different(_looks.Letters(level.Look), _looks.Letters(FlowParts.Plain(level.Beside)));
            var look = string.Empty;
            if (letters.Length > 0)
            {
                look = $" text:style-name=\"ListMark{plan.Id}_{i + 1}\"";
                _named.Append($"<style:style style:name=\"ListMark{plan.Id}_{i + 1}\" style:family=\"text\"><style:text-properties{letters}/></style:style>");
            }

            if (!level.Ordered)
            {
                text.Append(CultureInfo.InvariantCulture, $"<text:list-level-style-bullet text:level=\"{i + 1}\"{look} text:bullet-char=\"{Escape(string.Concat(level.Pattern.Select(p => p.Text)))}\">{place}<style:text-properties style:font-name=\"{Escape(level.Look.Font)}\"/></text:list-level-style-bullet>");
                continue;
            }

            var numbers = level.Pattern.Count(p => p.Level < 0);
            var from = level.Pattern.Index().First(p => p.Item.Level < 0).Index;
            var to = level.Pattern.Index().Last(p => p.Item.Level < 0).Index;
            var pattern = string.Concat(level.Pattern.Select(p => p.Level < 0 ? $"%{-p.Level}%" : p.Text));
            text.Append(CultureInfo.InvariantCulture, $"<text:list-level-style-number text:level=\"{i + 1}\"{look} style:num-prefix=\"{Escape(string.Concat(level.Pattern.Take(from).Select(p => p.Text)))}\" style:num-suffix=\"{Escape(string.Concat(level.Pattern.Skip(to + 1).Select(p => p.Text)))}\" loext:num-list-format=\"{Escape(pattern)}\" style:num-format=\"{Format(level.Kind)}\"");
            text.Append(CultureInfo.InvariantCulture, $"{(numbers > 1 ? $" text:display-levels=\"{Math.Min(numbers, i + 1)}\"" : string.Empty)} text:start-value=\"{Math.Max(0, level.Start)}\">{place}</text:list-level-style-number>");
        }

        // Levels are only known once the whole text was looked at, which the plan already did.
        _named.Append(text).Append("</text:list-style>");
    }

    // Paragraphs.

    private void Paragraph(FlowParagraph paragraph, int depth, ListUse? use = null)
    {
        // A new page in the middle of a paragraph is a paragraph of its own here.
        var cut = paragraph.Pieces.ToList().FindIndex(p => p is NewPagePiece or NewColumnPiece);
        if (cut >= 0)
        {
            var isPage = paragraph.Pieces[cut] is NewPagePiece;
            var rest = paragraph.Pieces.Skip(cut + 1).ToList();
            if (cut == 0 && _break.Length == 0 && _master.Length == 0 && !paragraph.NewPage)
            {
                // The whole paragraph goes to the new page.
                _break = isPage ? " fo:break-before=\"page\"" : " fo:break-before=\"column\"";
                if (rest.Count > 0 || use is not null)
                {
                    Paragraph(paragraph with { Pieces = rest }, depth, use);
                }
                else
                {
                    _waiting.AddRange(paragraph.Names);
                }

                return;
            }

            if (cut > 0 || _break.Length > 0 || _master.Length > 0 || paragraph.NewPage)
            {
                Paragraph(paragraph with { Pieces = [.. paragraph.Pieces.Take(cut)], After = rest.Count > 0 ? 0 : paragraph.After, KeepWithNext = false }, depth, use);
            }

            _break = isPage ? " fo:break-before=\"page\"" : " fo:break-before=\"column\"";
            if (rest.Count > 0)
            {
                Paragraph(paragraph with { Pieces = rest, Before = 0, NewPage = false, List = null, Names = [], Setting = paragraph.Setting with { First = 0 } }, depth);
            }

            return;
        }

        var style = _looks.Find(paragraph);
        var level = use?.Plan.Levels[use.Level];
        var name = _looks.Paragraph(paragraph, style, _master, Break(paragraph.NewPage), level);
        var element = paragraph.Heading is > 0 and < 10 ? "h" : "p";
        _out.Append($"<text:{element} text:style-name=\"{name}\"{(element == "h" ? $" text:outline-level=\"{paragraph.Heading}\"" : string.Empty)}>");
        var names = _waiting.Count == 0 ? paragraph.Names : [.. _waiting, .. paragraph.Names];
        _waiting.Clear();
        foreach (var mark in names)
        {
            if (!mark.EndsWith("|outline", StringComparison.Ordinal) && _marks.Add(mark))
            {
                _out.Append($"<text:bookmark text:name=\"{Escape(mark)}\"/>");
            }
        }

        var pieces = paragraph.Pieces;
        if (use is null && paragraph.List is { Text.Length: > 0 } list)
        {
            pieces = [new TextPiece(list.Text, list.Look), .. list.Follow switch { ListFollow.Tab => new Piece[] { new TabPiece(list.Look) }, ListFollow.Space => [new TextPiece(" ", list.Look)], _ => [] }, .. pieces];
        }

        var line = new LineState();
        foreach (var piece in pieces)
        {
            var link = piece switch { TextPiece t => t.Look.Link, TabPiece t => t.Look.Link, PagePiece p => p.Look.Link, _ => null };
            if (link != line.Link)
            {
                _out.Append(line.Link is null ? string.Empty : "</text:a>");
                line.Link = link;
                _out.Append(link is null ? string.Empty : $"<text:a text:style-name=\"Internet_20_link\" text:visited-style-name=\"Internet_20_link\" xlink:type=\"simple\" xlink:href=\"{Escape(link)}\">");
            }

            Write(piece, style, line, depth);
        }

        _out.Append(line.Link is null ? string.Empty : "</text:a>").Append($"</text:{element}>");
    }

    /// <summary>What the paragraph or table that comes now has to start. It is used up by that.</summary>
    private string Break(bool newPage)
    {
        var text = _break.Length > 0 || _master.Length > 0 ? _break : newPage ? " fo:break-before=\"page\"" : string.Empty;
        (_break, _master) = (string.Empty, string.Empty);
        return text;
    }

    private sealed class LineState
    {
        public string? Link { get; set; }

        /// <summary>A space here would be lost: at the start, or after another one.</summary>
        public bool AfterSpace { get; set; } = true;
    }

    private void Write(Piece piece, OdtLooks.Style style, LineState line, int depth)
    {
        switch (piece)
        {
            case TextPiece text:
                Span(text.Look, style, () => Say(text.Text, line));
                break;
            case TabPiece tab:
                Span(tab.Look, style, () => Say("\t", line));
                break;
            case LinePiece next:
                Span(next.Look, style, () => Say("\n", line));
                break;
            case PagePiece page:
                line.AfterSpace = false;
                var format = page.Kind is { } kind ? $" style:num-format=\"{Format(kind)}\"" : string.Empty;
                Span(page.Look, style, () => _out.Append(page.Total ? $"<text:page-count{format}>1</text:page-count>" : $"<text:page-number{format} text:select-page=\"current\">1</text:page-number>"));
                break;
            case NotePiece note:
                line.AfterSpace = false;
                Span(note.Look with { Script = Script.None }, style, () => Note(note, depth));
                break;
            case PicturePiece picture:
                line.AfterSpace = false;
                Draw(new FloatPiece(picture.Width, picture.Height) { Picture = picture, InLine = true, Turn = picture.Turn, Padding = default }, depth);
                break;
            case FloatPiece box:
                line.AfterSpace &= !box.InLine;
                Draw(box, depth);
                break;
        }
    }

    private void Span(Look look, OdtLooks.Style style, Action write)
    {
        var name = _looks.Text(look, style);
        _out.Append(name is null ? string.Empty : $"<text:span text:style-name=\"{name}\">");
        write();
        _out.Append(name is null ? string.Empty : "</text:span>");
    }

    private void Say(string text, LineState line)
    {
        text = DocumentText.Clean(text);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            switch (c)
            {
                case '\t':
                    _out.Append("<text:tab/>");
                    line.AfterSpace = false;
                    break;
                case '\n':
                    _out.Append("<text:line-break/>");
                    line.AfterSpace = true;
                    break;
                case ' ' when !line.AfterSpace && i + 1 < text.Length:
                    _out.Append(' ');
                    line.AfterSpace = true;
                    break;
                case ' ':
                    var count = 1;
                    while (i + 1 < text.Length && text[i + 1] == ' ')
                    {
                        (i, count) = (i + 1, count + 1);
                    }

                    _out.Append(count == 1 ? "<text:s/>" : $"<text:s text:c=\"{count}\"/>");
                    line.AfterSpace = false;
                    break;
                case '&' or '<' or '>' or '"':
                    _out.Append(c switch { '&' => "&amp;", '<' => "&lt;", '>' => "&gt;", _ => "&quot;" });
                    line.AfterSpace = false;
                    break;
                case '\r':
                    break;
                default:
                    _out.Append(c);
                    line.AfterSpace = false;
                    break;
            }
        }
    }

    private void Note(NotePiece note, int depth)
    {
        if (_inNote || depth > MostDepth || _looks.Pool != _content)
        {
            // Notes can only stand in the text itself; elsewhere the mark stays, and what it says follows it.
            _out.Append(Escape(note.Mark));
            foreach (var paragraph in FlowParts.Paragraphs(note.Blocks, 0))
            {
                _out.Append(Escape(" (" + string.Concat(paragraph.Pieces.OfType<TextPiece>().Select(t => t.Text)) + ")"));
            }

            return;
        }

        var number = note.AtEnd ? ++_endCount : ++_footCount;
        var own = note.Mark == Numbering.Text(number, note.AtEnd ? _endKind : _footKind);
        var kind = note.AtEnd ? "endnote" : "footnote";
        _out.Append(CultureInfo.InvariantCulture, $"<text:note text:id=\"{(note.AtEnd ? "edn" : "ftn")}{number}\" text:note-class=\"{kind}\"><text:note-citation{(own ? string.Empty : $" text:label=\"{Escape(note.Mark)}\"")}>{Escape(note.Mark)}</text:note-citation><text:note-body>");
        IReadOnlyList<FlowBlock> blocks = note.Blocks.Count == 0 ? [new FlowParagraph([])] : note.Blocks;
        if (blocks[0] is FlowParagraph { Pieces: [TextPiece first, ..] } paragraph1 && note.Mark.Length > 0 && first.Text.StartsWith(note.Mark, StringComparison.Ordinal))
        {
            // The number at the start is written by whoever shows the note.
            if (note.AtEnd)
            {
                _endMark ??= first.Look;
            }
            else
            {
                _footMark ??= first.Look;
            }

            var rest = first.Text[note.Mark.Length..];
            blocks = [paragraph1 with { Pieces = [.. rest.Length > 0 ? [first with { Text = rest }] : Array.Empty<Piece>(), .. paragraph1.Pieces.Skip(1)] }, .. blocks.Skip(1)];
        }

        var before = (_break, _master);
        (_break, _master, _inNote) = (string.Empty, string.Empty, true);
        Blocks(blocks, depth + 1);
        ((_break, _master), _inNote) = (before, false);
        _out.Append("</text:note-body></text:note>");
    }

    // Tables.

    private void Table(FlowTable table, int depth)
    {
        if (table.Fit || table.Columns.Count == 0 || table.Columns.Any(c => c <= 0))
        {
            table = FlowParts.WithWidths(table, _room, _flow.LargerGap, _ct) with { Fit = false };
        }

        if (table.Float is { } place && depth < MostDepth)
        {
            // It stands in a box that text goes around.
            var box = place with { Width = table.Columns.Sum(), Height = 1, Grows = true, Padding = default, Blocks = [table with { Float = null, Indent = 0, Side = Side.Left }] };
            Paragraph(new FlowParagraph([box]) { Setting = Setting.Default with { Rule = LineRule.Exact, Line = 1 }, End = Look.Default with { Size = 1 } }, depth);
            return;
        }

        var width = table.Columns.Sum();
        var align = table.Side switch { Side.Center => " table:align=\"center\"", Side.Right => " table:align=\"right\"", _ => $" table:align=\"left\" fo:margin-left=\"{Length(table.Indent)}\"" };
        var master = _master;
        var look = _looks.Pool.Name("Table", "table", null, master, $"<style:table-properties style:width=\"{Length(width)}\"{align}{Break(false)} table:border-model=\"collapsing\" style:writing-mode=\"{(table.RightToLeft ? "rl-tb" : "lr-tb")}\"/>");
        _out.Append($"<table:table table:style-name=\"{look}\">");
        foreach (var column in table.Columns)
        {
            _out.Append($"<table:table-column table:style-name=\"{_looks.Pool.Name("Column", "table-column", null, string.Empty, $"<style:table-column-properties style:column-width=\"{Length(Math.Max(0.5f, column))}\"/>")}\"/>");
        }

        var headers = table.Rows.TakeWhile(r => r.Header).Count();
        headers = headers == table.Rows.Count ? 0 : headers;
        _out.Append(headers > 0 ? "<table:table-header-rows>" : string.Empty);
        for (var i = 0; i < table.Rows.Count; i++)
        {
            _ct.ThrowIfCancellationRequested();
            Row(table.Rows[i], table.Columns, depth);
            _out.Append(i + 1 == headers ? "</table:table-header-rows>" : string.Empty);
        }

        _out.Append("</table:table>");
    }

    private void Row(FlowRow row, IReadOnlyList<float> columns, int depth)
    {
        var height = row.Height <= 0 ? string.Empty : row.Exact ? $" style:row-height=\"{Length(row.Height)}\"" : $" style:min-row-height=\"{Length(row.Height)}\"";
        var look = _looks.Pool.Name("Row", "table-row", null, string.Empty, $"<style:table-row-properties{height} fo:keep-together=\"{(row.KeepTogether ? "always" : "auto")}\"/>");
        _out.Append($"<table:table-row table:style-name=\"{look}\">");
        var at = 0;
        if (row.Skip > 0)
        {
            Cell(new FlowCell([]) { Columns = row.Skip }, 0, depth);
            at = row.Skip;
        }

        foreach (var cell in row.Cells)
        {
            if (cell.Covered)
            {
                _out.Append(string.Concat(Enumerable.Repeat("<table:covered-table-cell/>", Math.Max(1, cell.Columns))));
            }
            else
            {
                Cell(cell, columns.Skip(at).Take(cell.Columns).Sum(), depth);
            }

            at += Math.Max(1, cell.Columns);
        }

        if (at < columns.Count)
        {
            Cell(new FlowCell([]) { Columns = columns.Count - at }, 0, depth);
        }

        _out.Append("</table:table-row>");
    }

    private void Cell(FlowCell cell, float width, int depth)
    {
        var place = cell.TextAt switch { Side.Center => "middle", Side.Right => "bottom", _ => "top" };
        var turn = cell.Turn switch { 90 => " style:writing-mode=\"tb-rl\"", 270 => " style:writing-mode=\"bt-lr\"", _ => string.Empty };
        var look = _looks.Pool.Name("Cell", "table-cell", null, string.Empty, $"<style:table-cell-properties style:vertical-align=\"{place}\" fo:background-color=\"{OdtLooks.Color(cell.Shade)}\"{OdtLooks.Lines(cell.Border, cell.Padding)}{turn}/>");
        _out.Append($"<table:table-cell table:style-name=\"{look}\"{(cell.Columns > 1 ? $" table:number-columns-spanned=\"{cell.Columns}\"" : string.Empty)}{(cell.Rows > 1 ? $" table:number-rows-spanned=\"{cell.Rows}\"" : string.Empty)} office:value-type=\"string\">");
        var room = _room;
        _room = width - cell.Padding.Left - cell.Padding.Right;
        Blocks(cell.Blocks.Count == 0 ? [new FlowParagraph([])] : cell.Blocks, depth + 1);
        _room = room;
        _out.Append("</table:table-cell>").Append(string.Concat(Enumerable.Repeat("<table:covered-table-cell/>", Math.Max(0, cell.Columns - 1))));
    }
}
