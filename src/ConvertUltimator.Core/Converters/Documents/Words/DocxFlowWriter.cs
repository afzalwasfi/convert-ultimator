using System.Globalization;
using System.IO.Compression;
using System.Text;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.TextFiles;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Words;

/// <summary>Writes a Word document that can be edited: with styles, lists that count, tables, headers and notes.</summary>
internal sealed partial class DocxFlowWriter
{
    private const string Names = "xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\" "
        + "xmlns:mc=\"http://schemas.openxmlformats.org/markup-compatibility/2006\" xmlns:wp=\"http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing\" xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" "
        + "xmlns:pic=\"http://schemas.openxmlformats.org/drawingml/2006/picture\" xmlns:wps=\"http://schemas.microsoft.com/office/word/2010/wordprocessingShape\" xmlns:wpg=\"http://schemas.microsoft.com/office/word/2010/wordprocessingGroup\"";

    private const string Links = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string Kind = "application/vnd.openxmlformats-officedocument.wordprocessingml";
    private const int MostDepth = 40;

    /// <summary>One file in the package while it is written. Pictures and links count for each file on its own.</summary>
    private sealed class Part(string name, string kind)
    {
        public string Name { get; } = name;

        public string Kind { get; } = kind;

        public StringBuilder Text { get; } = new();

        public List<(string Id, string Type, string Target, bool External)> Links { get; } = [];

        public string Link(string type, string target, bool external = false)
        {
            foreach (var known in Links)
            {
                if (known.Target == target && known.Type == type)
                {
                    return known.Id;
                }
            }

            var id = "rId" + (Links.Count + 1).ToString(CultureInfo.InvariantCulture);
            Links.Add((id, type, target, external));
            return id;
        }
    }

    private sealed record NumberUse(int Id, int Plan, int Level, int? Start);

    private readonly Flow _flow;
    private readonly CancellationToken _ct;
    private readonly DocxLooks _looks;
    private readonly ListBook _lists;
    private readonly List<NumberUse> _numbers = [];
    private readonly Dictionary<ListPlan, int> _numberOf = new(ReferenceEqualityComparer.Instance as IEqualityComparer<ListPlan>);
    private readonly Dictionary<FlowParts.Stored, string> _media = new(ReferenceEqualityComparer.Instance as IEqualityComparer<FlowParts.Stored>);
    private readonly Dictionary<string, string> _media2 = [];
    private readonly HashSet<string> _marks = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _known;
    private readonly List<Part> _parts = [];
    private readonly Part _main = new("word/document.xml", ".document.main+xml");
    private readonly Part _foot = new("word/footnotes.xml", ".footnotes+xml");
    private readonly Part _end = new("word/endnotes.xml", ".endnotes+xml");
    private readonly NumberKind _footKind;
    private readonly NumberKind _endKind;
    private Part _part;
    private int _drawings;

    /// <summary>The width there is for a table.</summary>
    private float _room;
    private int _footCount;
    private int _endCount;
    private bool _inBox;
    private bool _inNote;

    private StringBuilder Out => _part.Text;

    private DocxFlowWriter(Flow flow, CancellationToken ct)
    {
        _flow = flow;
        _ct = ct;
        _looks = new DocxLooks(flow);
        _lists = new ListBook(flow);
        _part = _main;
        var all = FlowParts.Paragraphs(flow).ToList();
        _known = [.. all.SelectMany(p => p.Names)];
        var notes = all.SelectMany(p => p.Pieces).OfType<NotePiece>().ToList();
        _footKind = KindOf([.. notes.Where(n => !n.AtEnd).Select(n => n.Mark)], NumberKind.Decimal);
        _endKind = KindOf([.. notes.Where(n => n.AtEnd).Select(n => n.Mark)], NumberKind.LowerRoman);
    }

    internal static NumberKind KindOf(List<string> marks, NumberKind usual)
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

    public static void Write(Flow flow, string path, string title, CancellationToken ct)
    {
        var writer = new DocxFlowWriter(flow, ct);
        writer.Body();
        using var file = File.Create(path);
        using var zip = new ZipArchive(file, ZipArchiveMode.Create);
        writer.Pack(zip, title);
    }

    // The package.

    private void Pack(ZipArchive zip, string title)
    {
        _main.Link("styles", "styles.xml");
        _main.Link("numbering", "numbering.xml");
        _main.Link("settings", "settings.xml");
        var types = new StringBuilder();
        foreach (var part in _parts.Prepend(_main))
        {
            _ct.ThrowIfCancellationRequested();
            Add(part.Name, part.Text);
            types.Append(CultureInfo.InvariantCulture, $"<Override PartName=\"/{part.Name}\" ContentType=\"{Kind}{part.Kind}\"/>");
            if (part.Links.Count > 0)
            {
                var links = new StringBuilder("<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">");
                foreach (var (id, type, target, external) in part.Links)
                {
                    links.Append(CultureInfo.InvariantCulture, $"<Relationship Id=\"{id}\" Type=\"{Links}/{type}\" Target=\"{Escape(target)}\"{(external ? " TargetMode=\"External\"" : string.Empty)}/>");
                }

                Add($"word/_rels/{part.Name[5..]}.rels", links.Append("</Relationships>"));
            }
        }

        foreach (var (stored, name) in _media.DistinctBy(m => m.Value))
        {
            using var picture = zip.CreateEntry("word/" + name, stored.Extension is ".png" or ".jpg" or ".gif" ? CompressionLevel.NoCompression : CompressionLevel.Optimal).Open();
            picture.Write(stored.Bytes);
        }

        Add("word/styles.xml", _looks.Styles(_flow.Language, Names));
        Add("word/numbering.xml", Numbers());
        Add("word/settings.xml", Settings());
        Add("docProps/core.xml", new StringBuilder().Append(CultureInfo.InvariantCulture, $"""
            <cp:coreProperties xmlns:cp="http://schemas.openxmlformats.org/package/2006/metadata/core-properties" xmlns:dc="http://purl.org/dc/elements/1.1/" xmlns:dcterms="http://purl.org/dc/terms/" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance"><dc:title>{Escape(_flow.Title ?? title)}</dc:title><dc:creator>{Escape(_flow.Author ?? string.Empty)}</dc:creator><dcterms:created xsi:type="dcterms:W3CDTF">{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ssZ}</dcterms:created></cp:coreProperties>
            """));
        Add("_rels/.rels", new StringBuilder($"<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"r1\" Type=\"{Links}/officeDocument\" Target=\"word/document.xml\"/><Relationship Id=\"r2\" Type=\"http://schemas.openxmlformats.org/package/2006/relationships/metadata/core-properties\" Target=\"docProps/core.xml\"/></Relationships>"));
        Add("[Content_Types].xml", new StringBuilder("<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/>"
            + "<Default Extension=\"png\" ContentType=\"image/png\"/><Default Extension=\"jpg\" ContentType=\"image/jpeg\"/><Default Extension=\"gif\" ContentType=\"image/gif\"/><Default Extension=\"wmf\" ContentType=\"image/x-wmf\"/><Default Extension=\"emf\" ContentType=\"image/x-emf\"/>")
            .Append(types)
            .Append(CultureInfo.InvariantCulture, $"<Override PartName=\"/word/styles.xml\" ContentType=\"{Kind}.styles+xml\"/><Override PartName=\"/word/numbering.xml\" ContentType=\"{Kind}.numbering+xml\"/><Override PartName=\"/word/settings.xml\" ContentType=\"{Kind}.settings+xml\"/>")
            .Append("<Override PartName=\"/docProps/core.xml\" ContentType=\"application/vnd.openxmlformats-package.core-properties+xml\"/></Types>"));

        void Add(string name, StringBuilder text)
        {
            using var part = new StreamWriter(zip.CreateEntry(name, CompressionLevel.Optimal).Open(), new UTF8Encoding(false));
            part.Write("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n");
            part.Write(text);
        }
    }

    private StringBuilder Settings()
    {
        var text = new StringBuilder($"<w:settings {Names}>");
        if (_flow.Paper is not null)
        {
            text.Append("<w:displayBackgroundShape/>");
        }

        text.Append(CultureInfo.InvariantCulture, $"<w:defaultTabStop w:val=\"{Math.Clamp(Twips(_flow.DefaultTab), 20, 31680)}\"/>");
        if (_flow.EvenAndOdd)
        {
            text.Append("<w:evenAndOddHeaders/>");
        }

        if (_parts.Contains(_foot))
        {
            text.Append("<w:footnotePr><w:footnote w:id=\"-1\"/><w:footnote w:id=\"0\"/></w:footnotePr>");
        }

        if (_parts.Contains(_end))
        {
            text.Append("<w:endnotePr><w:endnote w:id=\"-1\"/><w:endnote w:id=\"0\"/></w:endnotePr>");
        }

        text.Append("<w:compat>");
        if (!_flow.LargerGap)
        {
            text.Append("<w:doNotUseHTMLParagraphAutoSpacing/>");
        }

        return text.Append("<w:compatSetting w:name=\"compatibilityMode\" w:uri=\"http://schemas.microsoft.com/office/word\" w:val=\"15\"/></w:compat></w:settings>");
    }

    private StringBuilder Numbers()
    {
        var text = new StringBuilder($"<w:numbering {Names}>");
        foreach (var plan in _lists.Plans)
        {
            text.Append(CultureInfo.InvariantCulture, $"<w:abstractNum w:abstractNumId=\"{plan.Id}\"><w:multiLevelType w:val=\"hybridMultilevel\"/>");
            for (var i = 0; i < ListPlan.Most; i++)
            {
                var level = plan.Levels[i];
                text.Append(CultureInfo.InvariantCulture, $"<w:lvl w:ilvl=\"{i}\"><w:start w:val=\"{Math.Max(0, level?.Start ?? plan.Before[i] ?? 1)}\"/>");
                if (level is null)
                {
                    text.Append(CultureInfo.InvariantCulture, $"<w:numFmt w:val=\"decimal\"/><w:lvlText w:val=\"%{i + 1}.\"/><w:lvlJc w:val=\"left\"/><w:pPr><w:ind w:left=\"{720 * (i + 1)}\" w:hanging=\"360\"/></w:pPr></w:lvl>");
                    continue;
                }

                var pattern = string.Concat(level.Pattern.Select(p => p.Level < 0 ? "%" + (-p.Level).ToString(CultureInfo.InvariantCulture) : p.Text));
                text.Append(CultureInfo.InvariantCulture, $"<w:numFmt w:val=\"{(level.Ordered ? KindName(level.Kind) : "bullet")}\"/>");
                text.Append(level.Follow switch { ListFollow.Space => "<w:suff w:val=\"space\"/>", ListFollow.Nothing => "<w:suff w:val=\"nothing\"/>", _ => string.Empty });
                text.Append(CultureInfo.InvariantCulture, $"<w:lvlText w:val=\"{Escape(pattern)}\"/><w:lvlJc w:val=\"{level.Side switch { Side.Center => "center", Side.Right => "right", _ => "left" }}\"/>");
                text.Append("<w:pPr>").Append(DocxLooks.Indent(level.Left, 0, level.First)).Append("</w:pPr>");
                text.Append(DocxLooks.Difference("w:rPr", DocxLooks.Letters(level.Look), DocxLooks.Letters(FlowParts.Plain(level.Beside)))).Append("</w:lvl>");
            }

            text.Append("</w:abstractNum>");
        }

        foreach (var number in _numbers)
        {
            text.Append(CultureInfo.InvariantCulture, $"<w:num w:numId=\"{number.Id}\"><w:abstractNumId w:val=\"{number.Plan}\"/>");
            if (number.Start is { } start)
            {
                text.Append(CultureInfo.InvariantCulture, $"<w:lvlOverride w:ilvl=\"{number.Level}\"><w:startOverride w:val=\"{Math.Max(0, start)}\"/></w:lvlOverride>");
            }

            text.Append("</w:num>");
        }

        return text.Append("</w:numbering>");
    }

    private static string KindName(NumberKind kind) => kind switch
    {
        NumberKind.LowerRoman => "lowerRoman",
        NumberKind.UpperRoman => "upperRoman",
        NumberKind.LowerLetter => "lowerLetter",
        NumberKind.UpperLetter => "upperLetter",
        _ => "decimal",
    };

    private static string Escape(string text) => HtmlWriter.Escape(DocumentText.Clean(text));

    private static int Twips(float points) => (int)Math.Round(Math.Clamp(points, -1584, 1584) * 20);

    // Sections.

    private void Body()
    {
        Out.Append("<w:document ").Append(Names).Append('>');
        if (_flow.Paper is { } paper)
        {
            Out.Append(CultureInfo.InvariantCulture, $"<w:background w:color=\"{DocxLooks.Hex(paper)}\"/>");
        }

        Out.Append("<w:body>");
        var sections = _flow.Sections.Count == 0 ? [new Section([])] : _flow.Sections;
        for (var i = 0; i < sections.Count; i++)
        {
            var section = FlowParts.WithRoom(sections[i], _flow.LargerGap, _ct);
            var properties = SectionOf(section, i > 0 ? sections[i - 1] : null);
            var last = i == sections.Count - 1;
            _room = FlowParts.RoomOf(section);
            var blocks = section.Blocks;
            if (!last && (blocks.Count == 0 || blocks[^1] is not FlowParagraph))
            {
                blocks = [.. blocks, Small()];
            }

            Blocks(blocks, last ? null : properties, 0);
            if (last)
            {
                if (blocks.Count == 0 || blocks[^1] is FlowTable)
                {
                    Paragraph(Small(), null, 0);
                }

                Out.Append(properties);
            }
        }

        Out.Append("</w:body></w:document>");
        foreach (var (part, name) in new[] { (_foot, "footnote"), (_end, "endnote") })
        {
            if (part.Text.Length > 0)
            {
                part.Text.Insert(0, $"<w:{name}s {Names}><w:{name} w:type=\"separator\" w:id=\"-1\"><w:p><w:r><w:separator/></w:r></w:p></w:{name}><w:{name} w:type=\"continuationSeparator\" w:id=\"0\"><w:p><w:r><w:continuationSeparator/></w:r></w:p></w:{name}>");
                part.Text.Append($"</w:{name}s>");
                _parts.Add(part);
                _main.Link(name + "s", name + "s.xml");
            }
        }
    }

    /// <summary>A paragraph that Word needs at some places and nobody should see.</summary>
    private static FlowParagraph Small() => new([]) { Setting = Setting.Default with { Rule = LineRule.Exact, Line = 1 }, End = Look.Default with { Size = 1 } };

    private string SectionOf(Section s, Section? before)
    {
        var text = new StringBuilder("<w:sectPr>");
        Story("header", "even", s.EvenHeader, before?.EvenHeader);
        Story("header", "default", s.Header, before?.Header);
        Story("footer", "even", s.EvenFooter, before?.EvenFooter);
        Story("footer", "default", s.Footer, before?.Footer);
        Story("header", "first", s.FirstHeader, before?.FirstHeader);
        Story("footer", "first", s.FirstFooter, before?.FirstFooter);
        if (_footKind != NumberKind.Decimal)
        {
            text.Append($"<w:footnotePr><w:numFmt w:val=\"{KindName(_footKind)}\"/></w:footnotePr>");
        }

        if (_endKind != NumberKind.LowerRoman)
        {
            text.Append($"<w:endnotePr><w:numFmt w:val=\"{KindName(_endKind)}\"/></w:endnotePr>");
        }

        text.Append(s.Start switch
        {
            SectionStart.SamePage => "<w:type w:val=\"continuous\"/>",
            SectionStart.NewColumn => "<w:type w:val=\"nextColumn\"/>",
            SectionStart.EvenPage => "<w:type w:val=\"evenPage\"/>",
            SectionStart.OddPage => "<w:type w:val=\"oddPage\"/>",
            _ => "<w:type w:val=\"nextPage\"/>",
        });
        text.Append(CultureInfo.InvariantCulture, $"<w:pgSz w:w=\"{Twips(s.PageWidth)}\" w:h=\"{Twips(s.PageHeight)}\"{(s.PageWidth > s.PageHeight ? " w:orient=\"landscape\"" : string.Empty)}/>");
        text.Append(CultureInfo.InvariantCulture, $"<w:pgMar w:top=\"{Twips(s.Top)}\" w:right=\"{Math.Max(0, Twips(s.Right))}\" w:bottom=\"{Twips(s.Bottom)}\" w:left=\"{Math.Max(0, Twips(s.Left))}\" w:header=\"{Math.Max(0, Twips(s.HeaderAt))}\" w:footer=\"{Math.Max(0, Twips(s.FooterAt))}\" w:gutter=\"0\"/>");
        if (s.Border is { } border)
        {
            // A distance can't be more than 31 points, so it counts from whichever is near.
            var fromPage = new[] { border.Top, border.Right, border.Bottom, border.Left }.All(e => e.Width <= 0 || e.Space <= 31);
            string Line(string name, Edge edge, float margin) => DocxLooks.Line(name, fromPage ? edge : edge with { Space = Math.Max(0, Math.Abs(margin) - edge.Space - edge.Width) });
            text.Append($"<w:pgBorders w:offsetFrom=\"{(fromPage ? "page" : "text")}\">").Append(Line("top", border.Top, s.Top)).Append(Line("left", border.Left, s.Left)).Append(Line("bottom", border.Bottom, s.Bottom)).Append(Line("right", border.Right, s.Right)).Append("</w:pgBorders>");
        }

        if (s.FirstNumber is not null || s.Numbers != NumberKind.Decimal)
        {
            text.Append(CultureInfo.InvariantCulture, $"<w:pgNumType w:fmt=\"{KindName(s.Numbers)}\"{(s.FirstNumber is { } first ? $" w:start=\"{Math.Max(0, first)}\"" : string.Empty)}/>");
        }

        if (s.Columns.Count > 1)
        {
            var line = s.ColumnLine ? " w:sep=\"1\"" : string.Empty;
            var same = s.Columns.All(c => Math.Abs(c.Width - s.Columns[0].Width) < 0.5f && Math.Abs(c.Gap - s.Columns[0].Gap) < 0.5f);
            text.Append(CultureInfo.InvariantCulture, $"<w:cols w:num=\"{s.Columns.Count}\" w:space=\"{Math.Max(0, Twips(s.Columns[0].Gap))}\"{line}");
            if (same)
            {
                text.Append("/>");
            }
            else
            {
                text.Append(" w:equalWidth=\"0\">");
                foreach (var (width, gap) in s.Columns)
                {
                    text.Append(CultureInfo.InvariantCulture, $"<w:col w:w=\"{Math.Max(1, Twips(width))}\" w:space=\"{Math.Max(0, Twips(gap))}\"/>");
                }

                text.Append("</w:cols>");
            }
        }

        if (s.FirstIsDifferent)
        {
            text.Append("<w:titlePg/>");
        }

        if (s.RightToLeft)
        {
            text.Append("<w:bidi/>");
        }

        return text.Append("</w:sectPr>").ToString();

        void Story(string kind, string type, IReadOnlyList<FlowBlock>? blocks, IReadOnlyList<FlowBlock>? known)
        {
            // Without one of its own a section goes on with the one before.
            if (ReferenceEquals(blocks, known))
            {
                return;
            }

            var part = new Part($"word/{kind}{_parts.Count + 1}.xml", $".{kind}+xml");
            _parts.Add(part);
            var name = kind == "header" ? "hdr" : "ftr";
            var outside = _part;
            _part = part;
            Out.Append(CultureInfo.InvariantCulture, $"<w:{name} {Names}>");
            Blocks(blocks is { Count: > 0 } ? blocks : [new FlowParagraph([])], null, 0);
            if (blocks is [.., FlowTable])
            {
                Paragraph(Small(), null, 0);
            }

            Out.Append($"</w:{name}>");
            _part = outside;
            text.Append(CultureInfo.InvariantCulture, $"<w:{kind}Reference w:type=\"{type}\" r:id=\"{_main.Link(kind, part.Name[5..])}\"/>");
        }
    }

    // Blocks.

    /// <param name="section">The look of the pages, which stands in the last paragraph.</param>
    private void Blocks(IReadOnlyList<FlowBlock> blocks, string? section, int depth)
    {
        if (depth > MostDepth)
        {
            return;
        }

        for (var i = 0; i < blocks.Count; i++)
        {
            _ct.ThrowIfCancellationRequested();
            switch (blocks[i])
            {
                case FlowParagraph paragraph:
                    Paragraph(paragraph, i == blocks.Count - 1 ? section : null, depth);
                    break;
                case FlowTable { Rows.Count: > 0 } table:
                    Table(table, depth);
                    if (i + 1 < blocks.Count && blocks[i + 1] is FlowTable)
                    {
                        // Or Word would make one table of the two.
                        Paragraph(Small(), null, depth);
                    }

                    break;
            }
        }
    }

    private void Paragraph(FlowParagraph paragraph, string? section, int depth)
    {
        var use = _lists.Find(paragraph);
        var style = _looks.Find(paragraph);
        var pieces = paragraph.Pieces;
        if (use is null && paragraph.List is { Text.Length: > 0 } mark)
        {
            // Not a number that a list can count; it stays as it is written.
            pieces = [new TextPiece(mark.Text, mark.Look), .. mark.Follow switch { ListFollow.Tab => new Piece[] { new TabPiece(mark.Look) }, ListFollow.Space => [new TextPiece(" ", mark.Look)], _ => [] }, .. pieces];
        }

        Out.Append("<w:p><w:pPr>");
        var numbers = use is null ? null : $"<w:numPr><w:ilvl w:val=\"{use.Level}\"/><w:numId w:val=\"{NumberOf(use)}\"/></w:numPr>";
        var level = use?.Plan.Levels[use.Level];
        var indent = level is null ? null : DocxLooks.Indent(level.Left, 0, level.First);
        _looks.Paragraph(Out, paragraph, style, numbers, indent);
        Out.Append(DocxLooks.Difference("w:rPr", DocxLooks.Letters(FlowParts.Plain(paragraph.End)), style.Letters));
        Out.Append(section).Append("</w:pPr>");

        foreach (var name in paragraph.Names)
        {
            var place = Mark(name);
            if (_marks.Add(place))
            {
                Out.Append(CultureInfo.InvariantCulture, $"<w:bookmarkStart w:id=\"{_marks.Count}\" w:name=\"{place}\"/><w:bookmarkEnd w:id=\"{_marks.Count}\"/>");
            }
        }

        var after = new List<FlowBlock>();
        string? open = null;
        foreach (var piece in pieces)
        {
            var link = piece switch { TextPiece t => t.Look.Link, TabPiece t => t.Look.Link, PagePiece p => p.Look.Link, PicturePiece p => p.Link, _ => null };
            if (link != open)
            {
                Out.Append(open is null ? string.Empty : "</w:hyperlink>");
                open = link is not null && Link(link) ? link : null;
            }

            Write(piece, style, after, depth);
        }

        Out.Append(open is null ? string.Empty : "</w:hyperlink>").Append("</w:p>");
        if (after.Count > 0)
        {
            // A box can't stand in a box in Word, so what is in it follows.
            Blocks(after, null, depth + 1);
        }
    }

    private int NumberOf(ListUse use)
    {
        if (use.Restart is null && _numberOf.TryGetValue(use.Plan, out var known))
        {
            return known;
        }

        _numbers.Add(new NumberUse(_numbers.Count + 1, use.Plan.Id, use.Level, use.Restart));
        return _numberOf[use.Plan] = _numbers.Count;
    }

    /// <summary>Bookmark names: letters, digits and _, 40 at most, and no digit first.</summary>
    internal static string Mark(string id)
    {
        var name = string.Concat(id.Where(c => char.IsLetterOrDigit(c) || c == '_'));
        name = name.Length == 0 || !(char.IsLetter(name[0]) || name[0] == '_') || name.Length != id.Length ? "_" + name : name;
        return name.Length <= 40 && name.Length >= id.Length ? name : name[..Math.Min(31, name.Length)] + "_" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(id)))[..8];
    }

    private bool Link(string link)
    {
        if (link.StartsWith('#'))
        {
            if (!_known.Contains(link[1..]))
            {
                return false;
            }

            Out.Append(CultureInfo.InvariantCulture, $"<w:hyperlink w:anchor=\"{Mark(link[1..])}\">");
            return true;
        }

        // Word calls the whole file damaged when one address isn't valid.
        if (!Uri.TryCreate(link, UriKind.Absolute, out var address) || !Uri.IsWellFormedUriString(address.AbsoluteUri, UriKind.Absolute))
        {
            return false;
        }

        Out.Append(CultureInfo.InvariantCulture, $"<w:hyperlink r:id=\"{_part.Link("hyperlink", address.AbsoluteUri, external: true)}\">");
        return true;
    }

    private void Write(Piece piece, DocxLooks.Style style, List<FlowBlock> after, int depth)
    {
        switch (piece)
        {
            case TextPiece text:
                Run(text.Look, style, text.Text);
                break;
            case TabPiece tab:
                Run(tab.Look, style, "\t");
                break;
            case LinePiece line:
                Run(line.Look, style, "\n");
                break;
            case PagePiece page:
                var format = page.Kind switch { null => string.Empty, NumberKind.LowerRoman => " \\* roman", NumberKind.UpperRoman => " \\* ROMAN", NumberKind.LowerLetter => " \\* alphabetic", NumberKind.UpperLetter => " \\* ALPHABETIC", _ => " \\* Arabic" };
                Out.Append(CultureInfo.InvariantCulture, $"<w:fldSimple w:instr=\" {(page.Total ? "NUMPAGES" : "PAGE")}{format} \">");
                Run(page.Look, style, "1");
                Out.Append("</w:fldSimple>");
                break;
            case NewPagePiece:
                Out.Append("<w:r><w:br w:type=\"page\"/></w:r>");
                break;
            case NewColumnPiece:
                Out.Append("<w:r><w:br w:type=\"column\"/></w:r>");
                break;
            case NotePiece note:
                Note(note, style, depth);
                break;
            case PicturePiece picture:
                Draw(new FloatPiece(picture.Width, picture.Height) { Picture = picture, InLine = true, Turn = picture.Turn, Padding = default }, depth);
                break;
            case FloatPiece box when _inBox || _inNote:
                if (box.Picture is { } inside)
                {
                    Draw(new FloatPiece(box.Width, box.Height) { Picture = inside, InLine = true, Turn = box.Turn, Padding = default }, depth);
                }

                after.AddRange(box.Blocks.Concat(box.Parts.SelectMany(p => p.Blocks)));
                break;
            case FloatPiece box:
                Draw(box, depth);
                break;
        }
    }

    private void Run(Look look, DocxLooks.Style style, string text)
    {
        text = DocumentText.Clean(text);
        if (text.Length == 0)
        {
            return;
        }

        Out.Append("<w:r>").Append(DocxLooks.Difference("w:rPr", DocxLooks.Letters(FlowParts.Plain(look)), style.Letters, DocumentText.IsRightToLeft(text)));
        var from = 0;
        for (var i = 0; i <= text.Length; i++)
        {
            if (i < text.Length && text[i] is not ('\t' or '\n' or '\u00AD' or '\u2011'))
            {
                continue;
            }

            if (i > from)
            {
                Out.Append("<w:t xml:space=\"preserve\">").Append(HtmlWriter.Escape(text[from..i])).Append("</w:t>");
            }

            if (i < text.Length)
            {
                Out.Append(text[i] switch { '\t' => "<w:tab/>", '\n' => "<w:br/>", '\u00AD' => "<w:softHyphen/>", _ => "<w:noBreakHyphen/>" });
            }

            from = i + 1;
        }

        Out.Append("</w:r>");
    }

    private void Note(NotePiece note, DocxLooks.Style style, int depth)
    {
        if (_inNote || _part != _main || depth > MostDepth)
        {
            // Notes can only stand in the text itself; elsewhere the mark stays, and what it says follows it.
            Run(note.Look, style, note.Mark);
            foreach (var paragraph in FlowParts.Paragraphs(note.Blocks, 0))
            {
                Run(paragraph.End, style, " (" + string.Concat(paragraph.Pieces.OfType<TextPiece>().Select(t => t.Text)) + ")");
            }

            return;
        }

        var (part, name, kind) = note.AtEnd ? (_end, "endnote", _endKind) : (_foot, "footnote", _footKind);
        var number = note.AtEnd ? ++_endCount : ++_footCount;
        var own = note.Mark == Numbering.Text(number, kind);
        Out.Append("<w:r>").Append(DocxLooks.Difference("w:rPr", DocxLooks.Letters(FlowParts.Plain(note.Look)), style.Letters));
        Out.Append(CultureInfo.InvariantCulture, $"<w:{name}Reference{(own ? string.Empty : " w:customMarkFollows=\"1\"")} w:id=\"{number}\"/>");
        if (!own && note.Mark.Length > 0)
        {
            Out.Append("<w:t>").Append(Escape(note.Mark)).Append("</w:t>");
        }

        Out.Append("</w:r>");
        var (outside, box) = (_part, _inBox);
        (_part, _inNote, _inBox) = (part, true, false);
        Out.Append(CultureInfo.InvariantCulture, $"<w:{name} w:id=\"{number}\">");
        var blocks = note.Blocks.Count == 0 || note.Blocks[^1] is FlowTable ? [.. note.Blocks, Small()] : note.Blocks;
        var from = Out.Length;
        Blocks(blocks, null, depth + 1);
        if (own && blocks[0] is FlowParagraph { Pieces: [TextPiece first, ..] } && first.Text.StartsWith(note.Mark, StringComparison.Ordinal))
        {
            // The number at the start counts by itself.
            var text = "<w:t xml:space=\"preserve\">" + HtmlWriter.Escape(first.Text) + "</w:t>";
            var at = Out.ToString(from, Math.Min(Out.Length - from, 20_000)).IndexOf(text, StringComparison.Ordinal);
            if (at >= 0)
            {
                var rest = first.Text[note.Mark.Length..];
                Out.Remove(from + at, text.Length).Insert(from + at, $"<w:{name}Ref/>" + (rest.Length > 0 ? "<w:t xml:space=\"preserve\">" + HtmlWriter.Escape(rest) + "</w:t>" : string.Empty));
            }
        }

        Out.Append($"</w:{name}>");
        (_part, _inNote, _inBox) = (outside, false, box);
    }

    // Tables.

    private void Table(FlowTable table, int depth)
    {
        if (table.Columns.Count == 0 || table.Columns.Any(c => c <= 0))
        {
            table = FlowParts.WithWidths(table, _room, _flow.LargerGap, _ct);
        }

        Out.Append("<w:tbl><w:tblPr>");
        if (table.Float is { } place)
        {
            Out.Append(CultureInfo.InvariantCulture, $"<w:tblpPr w:leftFromText=\"{Math.Max(0, Twips(place.Away.Left))}\" w:rightFromText=\"{Math.Max(0, Twips(place.Away.Right))}\" w:topFromText=\"{Math.Max(0, Twips(place.Away.Top))}\" w:bottomFromText=\"{Math.Max(0, Twips(place.Away.Bottom))}\"");
            Out.Append(CultureInfo.InvariantCulture, $" w:vertAnchor=\"{place.DownFrom switch { Reference.Page => "page", Reference.Margin => "margin", _ => "text" }}\" w:horzAnchor=\"{place.AcrossFrom switch { Reference.Page => "page", Reference.Margin => "margin", _ => "text" }}\"");
            Out.Append(place.Across is { } side ? $" w:tblpXSpec=\"{side switch { Side.Center => "center", Side.Right => "right", _ => "left" }}\"" : string.Create(CultureInfo.InvariantCulture, $" w:tblpX=\"{Twips(place.X)}\""));
            Out.Append(place.Down is { } down && place.DownFrom != Reference.Paragraph ? $" w:tblpYSpec=\"{down switch { Side.Center => "center", Side.Right => "bottom", _ => "top" }}\"" : string.Create(CultureInfo.InvariantCulture, $" w:tblpY=\"{(Twips(place.Y) == 0 ? 1 : Twips(place.Y))}\"")).Append("/>");
        }

        if (table.RightToLeft)
        {
            Out.Append("<w:bidiVisual/>");
        }

        Out.Append(CultureInfo.InvariantCulture, $"<w:tblW w:w=\"{Math.Max(0, Twips(table.Columns.Sum()))}\" w:type=\"dxa\"/>");
        if (table.Side is Side.Center or Side.Right)
        {
            Out.Append(CultureInfo.InvariantCulture, $"<w:jc w:val=\"{(table.Side == Side.Center ? "center" : "right")}\"/>");
        }

        if (table.Gap > 0)
        {
            Out.Append(CultureInfo.InvariantCulture, $"<w:tblCellSpacing w:w=\"{Twips(table.Gap / 2)}\" w:type=\"dxa\"/>");
        }

        if (table.Side is not (Side.Center or Side.Right) && table.Indent != 0)
        {
            Out.Append(CultureInfo.InvariantCulture, $"<w:tblInd w:w=\"{Twips(table.Indent)}\" w:type=\"dxa\"/>");
        }

        Out.Append(CultureInfo.InvariantCulture, $"<w:tblLayout w:type=\"{(table.Fit ? "autofit" : "fixed")}\"/><w:tblCellMar><w:left w:w=\"0\" w:type=\"dxa\"/><w:right w:w=\"0\" w:type=\"dxa\"/></w:tblCellMar></w:tblPr><w:tblGrid>");
        foreach (var width in table.Columns)
        {
            Out.Append(CultureInfo.InvariantCulture, $"<w:gridCol w:w=\"{Math.Max(1, Twips(width))}\"/>");
        }

        Out.Append("</w:tblGrid>");
        var above = new Dictionary<int, FlowCell>();
        foreach (var row in table.Rows)
        {
            _ct.ThrowIfCancellationRequested();
            Out.Append("<w:tr>");
            var about = new StringBuilder();
            if (row.Skip > 0)
            {
                about.Append(CultureInfo.InvariantCulture, $"<w:gridBefore w:val=\"{row.Skip}\"/>");
            }

            about.Append(row.KeepTogether ? "<w:cantSplit/>" : string.Empty);
            if (row.Height > 0)
            {
                about.Append(CultureInfo.InvariantCulture, $"<w:trHeight w:val=\"{Twips(row.Height)}\" w:hRule=\"{(row.Exact ? "exact" : "atLeast")}\"/>");
            }

            about.Append(row.Header ? "<w:tblHeader/>" : string.Empty);
            Out.Append(about.Length > 0 ? $"<w:trPr>{about}</w:trPr>" : string.Empty);
            var at = row.Skip;
            foreach (var cell in row.Cells)
            {
                var look = cell.Covered && above.TryGetValue(at, out var start) ? start : cell;
                Cell(cell, look, table.Columns.Skip(at).Take(cell.Columns).Sum(), depth);
                if (!cell.Covered)
                {
                    above[at] = cell;
                }

                at += Math.Max(1, cell.Columns);
            }

            if (row.Cells.Count == 0)
            {
                Cell(new FlowCell([]), new FlowCell([]), table.Columns.Sum(), depth);
            }

            Out.Append("</w:tr>");
        }

        Out.Append("</w:tbl>");
    }

    /// <param name="look">The cell itself, or the one above that goes on in it.</param>
    private void Cell(FlowCell cell, FlowCell look, float width, int depth)
    {
        Out.Append(CultureInfo.InvariantCulture, $"<w:tc><w:tcPr><w:tcW w:w=\"{Math.Max(1, Twips(width))}\" w:type=\"dxa\"/>");
        if (cell.Columns > 1)
        {
            Out.Append(CultureInfo.InvariantCulture, $"<w:gridSpan w:val=\"{cell.Columns}\"/>");
        }

        Out.Append(cell.Covered ? "<w:vMerge/>" : cell.Rows > 1 ? "<w:vMerge w:val=\"restart\"/>" : string.Empty);
        var b = look.Border;
        if (b != Edges.None)
        {
            Out.Append("<w:tcBorders>").Append(DocxLooks.Line("top", b.Top)).Append(DocxLooks.Line("left", b.Left)).Append(DocxLooks.Line("bottom", b.Bottom)).Append(DocxLooks.Line("right", b.Right)).Append("</w:tcBorders>");
        }

        if (look.Shade is { } shade)
        {
            Out.Append(CultureInfo.InvariantCulture, $"<w:shd w:val=\"clear\" w:color=\"auto\" w:fill=\"{DocxLooks.Hex(shade)}\"/>");
        }

        var p = look.Padding;
        Out.Append(CultureInfo.InvariantCulture, $"<w:tcMar><w:top w:w=\"{Math.Max(0, Twips(p.Top))}\" w:type=\"dxa\"/><w:left w:w=\"{Math.Max(0, Twips(p.Left))}\" w:type=\"dxa\"/><w:bottom w:w=\"{Math.Max(0, Twips(p.Bottom))}\" w:type=\"dxa\"/><w:right w:w=\"{Math.Max(0, Twips(p.Right))}\" w:type=\"dxa\"/></w:tcMar>");
        Out.Append(look.Turn switch { 90 => "<w:textDirection w:val=\"tbRl\"/>", 270 => "<w:textDirection w:val=\"btLr\"/>", _ => string.Empty });
        Out.Append(look.TextAt switch { Side.Center => "<w:vAlign w:val=\"center\"/>", Side.Right => "<w:vAlign w:val=\"bottom\"/>", _ => string.Empty }).Append("</w:tcPr>");
        if (cell.Covered || depth >= MostDepth - 1)
        {
            Out.Append("<w:p/></w:tc>");
            return;
        }

        var room = _room;
        _room = width - p.Left - p.Right;
        Blocks(cell.Blocks, null, depth + 1);
        _room = room;
        if (cell.Blocks.Count == 0 || cell.Blocks[^1] is FlowTable)
        {
            Paragraph(cell.Blocks.Count == 0 ? new FlowParagraph([]) : Small(), null, depth);
        }

        Out.Append("</w:tc>");
    }
}
