using System.Globalization;
using System.Text;
using System.Xml.Linq;

namespace ConvertUltimator.Core.Converters.Documents.TextFiles;

/// <summary>Reads the text, structure and pictures of a Word document. Nothing it links to is opened.</summary>
internal sealed class DocxReader
{
    /// <summary>Tables in tables in text boxes: deeper than anyone writes, and hostile files stop here.</summary>
    private const int MostDepth = 40;

    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace Mc = "http://schemas.openxmlformats.org/markup-compatibility/2006";
    private static readonly XNamespace Rel = "http://schemas.openxmlformats.org/package/2006/relationships";

    private readonly ZipGuard _zip;
    private readonly string _part;
    private readonly CancellationToken _ct;
    private readonly Dictionary<string, (string Target, bool External)> _links = [];
    private readonly Dictionary<string, ParagraphStyle> _styles = [];
    private readonly Dictionary<string, Style> _characterStyles = [];
    private readonly Dictionary<(string Number, int Level), (bool Ordered, int Start)> _lists = [];
    private readonly Dictionary<string, Picture?> _pictures = [];
    private readonly List<(string Kind, string Id)> _notes = [];

    private sealed record ParagraphStyle(int Heading, string? Number, int Level, bool Quote, bool Code, Align Align);

    private DocxReader(ZipGuard zip, CancellationToken ct)
    {
        _zip = zip;
        _ct = ct;
        _part = MainPart(zip);
    }

    public static Document Read(string path, CancellationToken ct)
    {
        using var zip = new ZipGuard(path);
        return new DocxReader(zip, ct).Read();
    }

    private static string MainPart(ZipGuard zip)
    {
        var target = zip.Xml("_rels/.rels")?.Root?.Elements().FirstOrDefault(e => ((string?)e.Attribute("Type"))?.EndsWith("/officeDocument", StringComparison.Ordinal) == true)?.Attribute("Target")?.Value;
        return target is null ? "word/document.xml" : ZipGuard.Resolve(string.Empty, target);
    }

    private Document Read()
    {
        var body = _zip.Xml(_part)?.Root is { } root ? Child(root, "body") : null;
        if (body is null)
        {
            throw new ConversionException("This Word document is damaged: its text is missing.");
        }

        foreach (var link in _zip.Xml(ZipGuard.Resolve(_part, "_rels/" + _part[(_part.LastIndexOf('/') + 1)..] + ".rels"))?.Root?.Elements(Rel + "Relationship") ?? [])
        {
            if ((string?)link.Attribute("Id") is { } id && (string?)link.Attribute("Target") is { } target)
            {
                _links[id] = (target, (string?)link.Attribute("TargetMode") == "External");
            }
        }

        ReadStyles();
        ReadLists();
        var blocks = Blocks(body, 0);
        AddNotes(blocks);

        XNamespace dc = "http://purl.org/dc/elements/1.1/";
        var about = _zip.Xml("docProps/core.xml")?.Root;
        return new Document(blocks, (string?)about?.Element(dc + "title"), (string?)about?.Element(dc + "creator"), null);
    }

    /// <summary>By local name, so that documents saved as "strict" Open XML, which has other namespaces, work too.</summary>
    private static XElement? Child(XElement? parent, string name) => parent?.Elements().FirstOrDefault(e => e.Name.LocalName == name);

    private static string? Value(XElement? parent, string name) => Attribute(Child(parent, name), "val");

    private static string? Attribute(XElement? element, string name) => element?.Attributes().FirstOrDefault(a => a.Name.LocalName == name)?.Value;

    private static bool On(XElement? properties, string name) => Child(properties, name) is { } e && Attribute(e, "val") is not ("0" or "false" or "off" or "none");

    private void ReadStyles()
    {
        var all = (_zip.Xml(ZipGuard.Resolve(_part, "styles.xml"))?.Root?.Elements() ?? []).Where(e => e.Name.LocalName == "style" && Attribute(e, "styleId") is not null)
            .GroupBy(e => Attribute(e, "styleId")!).ToDictionary(g => g.Key, g => g.First());
        foreach (var (id, style) in all)
        {
            if (Attribute(style, "type") == "character")
            {
                _characterStyles[id] = StyleOf(Child(style, "rPr"), Style.None) | (Value(style, "name")?.Contains("code", StringComparison.OrdinalIgnoreCase) == true ? Style.Code : Style.None);
                continue;
            }

            var found = new ParagraphStyle(0, null, 0, false, false, Align.None);
            var next = style;
            for (var depth = 0; next is not null && depth < 12; depth++)
            {
                var name = Value(next, "name") ?? string.Empty;
                var properties = Child(next, "pPr");
                var heading = name.StartsWith("heading ", StringComparison.OrdinalIgnoreCase) && int.TryParse(name.AsSpan(8), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n
                    : name.Equals("Title", StringComparison.OrdinalIgnoreCase) ? 1
                    : int.TryParse(Value(properties, "outlineLvl"), NumberStyles.None, CultureInfo.InvariantCulture, out var level) && level < 9 ? level + 1 : 0;
                var numbers = Child(properties, "numPr");
                found = new ParagraphStyle(
                    found.Heading > 0 ? found.Heading : Math.Min(heading, 6),
                    found.Number ?? Value(numbers, "numId"),
                    found.Number is null && Value(numbers, "ilvl") is { } l ? Whole(l) : found.Level,
                    found.Quote || name.Contains("quote", StringComparison.OrdinalIgnoreCase),
                    found.Code || name.Contains("code", StringComparison.OrdinalIgnoreCase) || name.Equals("HTML Preformatted", StringComparison.OrdinalIgnoreCase),
                    found.Align != Align.None ? found.Align : AlignOf(properties));
                next = Value(next, "basedOn") is { } parent ? all.GetValueOrDefault(parent) : null;
            }

            _styles[id] = found;
        }
    }

    private static int Whole(string? text, int other = 0) => int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? n : other;

    private void ReadLists()
    {
        var root = _zip.Xml(ZipGuard.Resolve(_part, "numbering.xml"))?.Root;
        if (root is null)
        {
            return;
        }

        var levels = root.Elements().Where(e => e.Name.LocalName == "abstractNum" && Attribute(e, "abstractNumId") is not null)
            .GroupBy(e => Attribute(e, "abstractNumId")!).ToDictionary(g => g.Key, g => g.First().Elements().Where(e => e.Name.LocalName == "lvl").ToList());
        foreach (var number in root.Elements().Where(e => e.Name.LocalName == "num"))
        {
            if (Attribute(number, "numId") is not { } id || Value(number, "abstractNumId") is not { } from || !levels.TryGetValue(from, out var known))
            {
                continue;
            }

            foreach (var level in known)
            {
                var n = Whole(Attribute(level, "ilvl"));
                var changed = number.Elements().FirstOrDefault(e => e.Name.LocalName == "lvlOverride" && Whole(Attribute(e, "ilvl")) == n);
                _lists[(id, n)] = (Value(level, "numFmt") is not ("bullet" or "none"), Whole(Value(changed, "startOverride") ?? Value(level, "start"), 1));
            }
        }
    }

    private static Align AlignOf(XElement? properties) => Value(properties, "jc") switch
    {
        "center" => Align.Center,

        // In Word "left" means the start of the line, which is on the right in Arabic.
        "right" or "end" => On(properties, "bidi") ? Align.Left : Align.Right,
        "both" or "distribute" => Align.Justify,
        _ => Align.None,
    };

    /// <summary>A paragraph that is an item of a list.</summary>
    private sealed record Item(string Number, int Level, bool Ordered, int Start, Paragraph Paragraph) : Block;

    private List<Block> Blocks(XElement parent, int depth)
    {
        var blocks = new List<Block>();
        if (depth < MostDepth)
        {
            Collect(parent, blocks, depth);
        }

        return Joined(blocks);
    }

    private void Collect(XElement parent, List<Block> blocks, int depth)
    {
        foreach (var element in parent.Elements())
        {
            _ct.ThrowIfCancellationRequested();
            switch (element.Name.LocalName)
            {
                case "p":
                    AddParagraph(element, blocks, depth);
                    break;
                case "tbl":
                    if (Table(element, depth) is { Rows.Count: > 0 } table)
                    {
                        blocks.Add(table);
                    }

                    break;
                case "sdt" or "ins" or "customXml" or "smartTag" or "sdtContent" when depth < MostDepth:
                    Collect(element.Name.LocalName == "sdt" ? Child(element, "sdtContent") ?? element : element, blocks, depth + 1);
                    break;
            }
        }
    }

    private void AddParagraph(XElement paragraph, List<Block> blocks, int depth)
    {
        var properties = Child(paragraph, "pPr");
        var style = Value(properties, "pStyle") is { } id ? _styles.GetValueOrDefault(id) : null;
        var align = AlignOf(properties) is var own && own != Align.None ? own : style?.Align ?? Align.None;
        var line = new Line(this, depth);
        line.Read(paragraph, Style.None, null, 0);
        var content = line.Finish();
        var name = line.Bookmark;
        var numbers = Child(properties, "numPr");
        var number = Value(numbers, "numId") ?? style?.Number;
        var level = Math.Clamp(Value(numbers, "ilvl") is { } l ? Whole(l) : style?.Level ?? 0, 0, 8);
        var outline = Value(properties, "outlineLvl") is { } o && Whole(o, 9) is >= 0 and < 9 and var n ? Math.Min(n + 1, 6) : 0;
        var heading = style?.Heading > 0 ? style.Heading : outline;
        if (Child(properties, "pBdr") is not null && DocumentText.IsEmpty(content) && content.Count == 0)
        {
            blocks.Add(new Rule());
        }
        else if (DocumentText.IsEmpty(content))
        {
            // An empty line; paragraphs have space between them anyway. It still ends a block of code.
            if (style?.Code == true && blocks.LastOrDefault() is CodeBlock code)
            {
                blocks[^1] = code with { Code = code.Code + "\n" };
            }
        }
        else if (heading > 0)
        {
            blocks.Add(new Heading(heading, content, align, name));
        }
        else if (number is not (null or "0"))
        {
            var (ordered, start) = _lists.GetValueOrDefault((number, level), (false, 1));
            blocks.Add(new Item(number, level, ordered, start, new Paragraph(content, align, Id: name)));
        }
        else if (style?.Code == true)
        {
            var text = DocumentText.Plain(content);
            blocks.Add(new CodeBlock(text));
        }
        else
        {
            var plain = new Paragraph(content, align, Id: name);
            blocks.Add(style?.Quote == true ? new Quote([plain]) : plain);
        }

        blocks.AddRange(line.Boxes);
    }

    /// <summary>Word has no lists, only paragraphs with a number and a level; this builds the nesting, and joins code and quotes that belong together.</summary>
    private static List<Block> Joined(List<Block> blocks)
    {
        var result = new List<Block>();
        for (var i = 0; i < blocks.Count;)
        {
            if (blocks[i] is Item)
            {
                result.Add(List(blocks, ref i, ((Item)blocks[i]).Level));
                continue;
            }

            switch (blocks[i], result.LastOrDefault())
            {
                case (CodeBlock next, CodeBlock before) when i > 0 && blocks[i - 1] is CodeBlock:
                    result[^1] = new CodeBlock(before.Code + "\n" + next.Code);
                    break;
                case (Quote next, Quote before) when i > 0 && blocks[i - 1] is Quote:
                    result[^1] = new Quote([.. before.Content, .. next.Content]);
                    break;
                default:
                    result.Add(blocks[i]);
                    break;
            }

            i++;
        }

        return result;
    }

    private static ListBlock List(List<Block> blocks, ref int i, int level)
    {
        var first = (Item)blocks[i];
        var items = new List<IReadOnlyList<Block>>();
        while (i < blocks.Count && blocks[i] is Item item && item.Level >= level)
        {
            if (item.Level > level && items.Count > 0)
            {
                var nested = List(blocks, ref i, item.Level);
                items[^1] = [.. items[^1], nested];
                continue;
            }

            if (items.Count > 0 && (item.Ordered != first.Ordered || item.Number != first.Number))
            {
                break;
            }

            items.Add([item.Paragraph]);
            i++;
        }

        return new ListBlock(first.Ordered, Math.Max(0, first.Start), items);
    }

    private Table Table(XElement table, int depth)
    {
        var rows = new List<List<(Cell Cell, bool Continues)>>();
        var headers = new List<bool>();
        foreach (var row in Rows(table))
        {
            var cells = new List<(Cell, bool)>();
            foreach (var cell in row.Elements().SelectMany(e => e.Name.LocalName == "sdt" ? Child(e, "sdtContent")?.Elements() ?? [] : [e]).Where(e => e.Name.LocalName == "tc"))
            {
                var properties = Child(cell, "tcPr");
                var merge = Child(properties, "vMerge");
                var content = Blocks(cell, depth + 1);
                var align = content is [Paragraph { Align: not Align.None } p] ? p.Align : Align.None;
                content = align == Align.None ? content : [((Paragraph)content[0]) with { Align = Align.None }];
                cells.Add((new Cell(content, Columns: Math.Clamp(Whole(Value(properties, "gridSpan"), 1), 1, 100), Align: align), merge is not null && Attribute(merge, "val") != "restart"));
            }

            rows.Add(cells);
            headers.Add(On(Child(row, "trPr"), "tblHeader"));
        }

        // Without a repeated heading row, one that is all bold reads as one.
        if (headers.Count > 1 && !headers.Contains(true))
        {
            headers[0] = rows[0].All(c => c.Cell.Content is [Paragraph p] && p.Content.OfType<Run>().Where(r => r.Text.Trim().Length > 0) is var runs && runs.Any() && runs.All(r => r.Style.HasFlag(Style.Bold)));
        }

        var result = new List<IReadOnlyList<Cell>>();
        for (var r = 0; r < rows.Count; r++)
        {
            var line = new List<Cell>();
            var column = 0;
            foreach (var (cell, continues) in rows[r])
            {
                if (!continues || r == 0)
                {
                    var tall = 1;
                    while (r + tall < rows.Count && At(rows[r + tall], column) is { Continues: true })
                    {
                        tall++;
                    }

                    line.Add(cell with { Rows = tall, Header = headers[r] });
                }

                column += cell.Columns;
            }

            if (line.Count > 0)
            {
                result.Add(line);
            }
        }

        return new Table(result);

        static (Cell Cell, bool Continues)? At(List<(Cell Cell, bool Continues)> row, int column)
        {
            foreach (var cell in row)
            {
                if (column <= 0)
                {
                    return column == 0 ? cell : null;
                }

                column -= cell.Cell.Columns;
            }

            return null;
        }
    }

    private static IEnumerable<XElement> Rows(XElement table) => table.Elements().SelectMany(e => e.Name.LocalName switch
    {
        "tr" => [e],
        "sdt" => Child(e, "sdtContent")?.Elements().Where(x => x.Name.LocalName == "tr") ?? [],
        "ins" or "customXml" => e.Elements().Where(x => x.Name.LocalName == "tr"),
        _ => [],
    });

    private Style StyleOf(XElement? properties, Style from)
    {
        if (properties is null)
        {
            return from;
        }

        from |= Value(properties, "rStyle") is { } named ? _characterStyles.GetValueOrDefault(named) : Style.None;
        foreach (var (name, style) in new[] { ("b", Style.Bold), ("i", Style.Italic), ("u", Style.Underline), ("strike", Style.Strike), ("dstrike", Style.Strike) })
        {
            if (Child(properties, name) is not null)
            {
                from = On(properties, name) ? from | style : from & ~style;
            }
        }

        from |= Value(properties, "vertAlign") switch { "superscript" => Style.Superscript, "subscript" => Style.Subscript, _ => Style.None };
        return Attribute(Child(properties, "rFonts"), "ascii") is "Consolas" or "Courier New" or "Courier" or "Cascadia Mono" or "Menlo" or "Monaco" ? from | Style.Code : from;
    }

    private Picture? Picture(string? id, int width, string alt)
    {
        if (id is null || !_links.TryGetValue(id, out var link) || link.External)
        {
            return null;
        }

        var part = ZipGuard.Resolve(_part, link.Target);
        if (!_pictures.TryGetValue(part, out var picture))
        {
            _pictures[part] = picture = _zip.Has(part) ? Pictures.Read(_zip.Bytes(part)) : null;
        }

        return picture is null ? null : picture with { Width = width, Alt = alt };
    }

    private void AddNotes(List<Block> blocks)
    {
        if (_notes.Count == 0)
        {
            return;
        }

        var parts = new Dictionary<string, Dictionary<string, XElement>>();
        foreach (var kind in new[] { "footnote", "endnote" })
        {
            parts[kind] = (_zip.Xml(ZipGuard.Resolve(_part, kind + "s.xml"))?.Root?.Elements() ?? []).Where(e => Attribute(e, "id") is not null).GroupBy(e => Attribute(e, "id")!).ToDictionary(g => g.Key, g => g.First());
        }

        blocks.Add(new Rule());
        for (var i = 0; i < _notes.Count; i++)
        {
            var (kind, id) = _notes[i];
            var note = parts[kind].GetValueOrDefault(id) is { } element ? Blocks(element, 0) : [];
            Run mark = new($"[{i + 1}] ", Style.Superscript);
            blocks.Add(note.FirstOrDefault() is Paragraph p ? p with { Content = [mark, .. p.Content] } : new Paragraph([mark]));
            blocks.AddRange(note.Skip(1));
        }
    }

    /// <summary>The words of one paragraph.</summary>
    private sealed class Line(DocxReader reader, int depth)
    {
        private readonly List<Inline> _content = [];
        private readonly Stack<(StringBuilder Code, bool Shows, string? Link)> _fields = [];

        public string? Bookmark { get; private set; }

        /// <summary>Text boxes that hang on this paragraph.</summary>
        public List<Block> Boxes { get; } = [];

        public IReadOnlyList<Inline> Finish()
        {
            // Word splits words into many runs that look the same.
            var joined = new List<Inline>();
            var text = new StringBuilder();
            Run? last = null;
            foreach (var inline in _content)
            {
                if (inline is Run run && last is not null && run.Style == last.Style && run.Link == last.Link)
                {
                    text.Append(run.Text);
                    continue;
                }

                End();
                if (inline is Run first)
                {
                    last = first;
                    text.Append(first.Text);
                }
                else
                {
                    joined.Add(inline);
                }
            }

            End();
            return joined;

            void End()
            {
                if (last is not null)
                {
                    joined.Add(last with { Text = text.ToString() });
                    text.Clear();
                    last = null;
                }
            }
        }

        public void Read(XElement parent, Style style, string? link, int nested)
        {
            if (nested > MostDepth)
            {
                return;
            }

            foreach (var element in parent.Elements())
            {
                switch (element.Name.LocalName)
                {
                    case "r":
                        ReadRun(element, reader.StyleOf(Child(element, "rPr"), style), link, nested);
                        break;
                    case "hyperlink":
                        var target = (string?)element.Attribute(R + "id") is { } id && reader._links.TryGetValue(id, out var known) ? Safe(known.Target)
                            : Attribute(element, "anchor") is { } anchor ? "#" + anchor : null;
                        Read(element, style, target ?? link, nested + 1);
                        break;
                    case "bookmarkStart":
                        // Word's own marks for the last place edited.
                        Bookmark ??= Attribute(element, "name") is { } name && !name.StartsWith("_GoBack", StringComparison.Ordinal) ? name : null;
                        break;
                    case "fldSimple":
                        Read(element, style, LinkOf(Attribute(element, "instr") ?? string.Empty) ?? link, nested + 1);
                        break;
                    case "oMath" or "oMathPara":
                        Say(string.Concat(element.Descendants().Where(e => e.Name.LocalName == "t").Select(e => e.Value)), style | Style.Italic, link);
                        break;

                    // Deleted and moved text ("del", "moveFrom") is not part of the document any more.
                    case "ins" or "moveTo" or "smartTag" or "customXml" or "dir" or "bdo":
                        Read(element, style, link, nested + 1);
                        break;
                    case "sdt":
                        Read(Child(element, "sdtContent") ?? element, style, link, nested + 1);
                        break;
                }
            }
        }

        private static string? Safe(string target) => target.StartsWith("http", StringComparison.OrdinalIgnoreCase) || target.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) || target.StartsWith("tel:", StringComparison.OrdinalIgnoreCase) ? target : null;

        /// <summary>The address in: HYPERLINK "https://..." \o "tip"</summary>
        private static string? LinkOf(string code)
        {
            code = code.Trim();
            var parts = code.Split('"');
            return !code.StartsWith("HYPERLINK", StringComparison.OrdinalIgnoreCase) || parts.Length < 2 ? null
                : parts[0].Contains(@"\l", StringComparison.Ordinal) ? "#" + parts[1] : Safe(parts[1]);
        }

        private void Say(string text, Style style, string? link)
        {
            if (text.Length > 0)
            {
                // Links are underlined by themselves.
                _content.Add(new Run(text, link is null ? style : style & ~Style.Underline, link));
            }
        }

        private void ReadRun(XElement run, Style style, string? link, int nested)
        {
            foreach (var part in run.Elements())
            {
                switch (part.Name.LocalName)
                {
                    case "fldChar":
                        ReadField(Attribute(part, "fldCharType"));
                        continue;
                    case "instrText":
                        if (_fields.TryPeek(out var field))
                        {
                            field.Code.Append(part.Value);
                        }

                        continue;
                }

                // Between the start of a field and its result there is only code.
                if (_fields.Any(f => !f.Shows) || On(Child(run, "rPr"), "vanish"))
                {
                    continue;
                }

                var target = _fields.Select(f => f.Link).FirstOrDefault(l => l is not null) ?? link;
                switch (part.Name.LocalName)
                {
                    case "t":
                        Say(part.Value, style, target);
                        break;
                    case "tab" or "ptab":
                        Say("\t", style, target);
                        break;
                    case "noBreakHyphen":
                        Say("\u2011", style, target);
                        break;
                    case "sym":
                        if (int.TryParse(Attribute(part, "char"), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var code) && code is > 0x20 and < 0xD800)
                        {
                            Say(((char)code).ToString(), style, target);
                        }

                        break;
                    case "br" or "cr":
                        if (Attribute(part, "type") is not ("page" or "column"))
                        {
                            _content.Add(new Break());
                        }

                        break;
                    case "footnoteReference" or "endnoteReference":
                        if (Attribute(part, "id") is { } id)
                        {
                            reader._notes.Add((part.Name.LocalName[..^9], id));
                            Say($"[{reader._notes.Count}]", style | Style.Superscript, null);
                        }

                        break;
                    case "drawing" or "pict" or "object":
                        ReadDrawing(part, target, nested);
                        break;
                    case "AlternateContent":
                        var choice = part.Element(Mc + "Choice") ?? part.Element(Mc + "Fallback");
                        if (choice is not null)
                        {
                            choice.Elements().ToList().ForEach(e => ReadDrawing(e, target, nested));
                        }

                        break;
                }
            }
        }

        private void ReadField(string? type)
        {
            if (type == "begin")
            {
                _fields.Push((new StringBuilder(), false, null));
            }
            else if (_fields.TryPop(out var field) && type == "separate")
            {
                _fields.Push((field.Code, true, LinkOf(field.Code.ToString())));
            }
        }

        private void ReadDrawing(XElement drawing, string? link, int nested)
        {
            var about = drawing.Descendants().FirstOrDefault(e => e.Name.LocalName == "docPr");
            var alt = Attribute(about, "descr") ?? string.Empty;
            var size = drawing.Descendants().FirstOrDefault(e => e.Name.LocalName == "extent");
            var width = long.TryParse(Attribute(size, "cx"), NumberStyles.None, CultureInfo.InvariantCulture, out var cx) ? (int)Math.Min(cx / 9525, 10_000) : 0;
            foreach (var id in drawing.Descendants(A + "blip").Select(b => (string?)b.Attribute(R + "embed")).Concat(drawing.Descendants().Where(e => e.Name.LocalName == "imagedata").Select(e => (string?)e.Attribute(R + "id"))))
            {
                if (reader.Picture(id, width, alt) is { } picture)
                {
                    _content.Add(picture with { Link = link });
                }
            }

            foreach (var box in drawing.Descendants().Where(e => e.Name.LocalName == "txbxContent").Where(b => b.Ancestors().TakeWhile(x => x != drawing).All(x => x.Name.LocalName != "txbxContent")))
            {
                Boxes.AddRange(reader.Blocks(box, depth + nested + 1));
            }
        }
    }
}
