using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;

namespace ConvertUltimator.Core.Converters.Documents.TextFiles;

/// <summary>Writes a Word document with real headings, lists, tables and links, so it can be edited, searched and navigated like one made by hand.</summary>
internal sealed class DocxWriter
{
    private const string W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private const string R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string Wp = "http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing";
    private const string A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private const string Pic = "http://schemas.openxmlformats.org/drawingml/2006/picture";

    /// <summary>A4 with 2.54 cm margins, in twentieths of a point.</summary>
    private const int TextWidth = 9026;

    private const int TextWidthPixels = 601;

    private readonly XmlWriter _xml;
    private readonly CancellationToken _ct;
    private readonly Dictionary<string, string> _links = [];
    private readonly List<(string Id, Picture Picture)> _pictures = [];
    private readonly Dictionary<byte[], string> _pictureIds = new(ReferenceEqualityComparer.Instance as IEqualityComparer<byte[]>);
    private readonly List<int> _starts = [];
    private readonly HashSet<string> _marks = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _known;
    private int _drawings;

    private DocxWriter(XmlWriter xml, Document document, CancellationToken ct)
    {
        _xml = xml;
        _ct = ct;
        _known = [.. Ids(document.Blocks)];
    }

    private readonly record struct Place(int Width, string? Style = null, int Number = 0, int Level = 0, bool Continues = false, int Indent = 0, bool Header = false, Align Align = Align.None);

    public static void Write(Document document, string path, string title, CancellationToken ct)
    {
        using var file = File.Create(path);
        using var zip = new ZipArchive(file, ZipArchiveMode.Create);
        DocxWriter writer;
        var settings = new XmlWriterSettings { Encoding = new UTF8Encoding(false), CheckCharacters = false };

        // Only one part can be open at a time, so the text comes first and what it turned out to need after it.
        using (var part = zip.CreateEntry("word/document.xml", CompressionLevel.Optimal).Open())
        using (var xml = XmlWriter.Create(part, settings))
        {
            writer = new DocxWriter(xml, document, ct);
            writer.WriteBody(document);
        }

        foreach (var (id, picture) in writer._pictures)
        {
            using var part = zip.CreateEntry($"word/media/{id}{Pictures.Extension(picture)}", CompressionLevel.NoCompression).Open();
            part.Write(picture.Bytes);
        }

        Add("word/styles.xml", Styles(DocumentText.Language(document)));
        Add("word/numbering.xml", writer.Numbering());
        Add("word/settings.xml", $"""<w:settings xmlns:w="{W}"><w:defaultTabStop w:val="720"/><w:compat><w:compatSetting w:name="compatibilityMode" w:uri="http://schemas.microsoft.com/office/word" w:val="15"/></w:compat></w:settings>""");
        var links = new StringBuilder();
        links.Append(CultureInfo.InvariantCulture, $"""<Relationship Id="styles" Type="{R}/styles" Target="styles.xml"/><Relationship Id="numbering" Type="{R}/numbering" Target="numbering.xml"/><Relationship Id="settings" Type="{R}/settings" Target="settings.xml"/>""");
        foreach (var (id, picture) in writer._pictures)
        {
            links.Append(CultureInfo.InvariantCulture, $"""<Relationship Id="{id}" Type="{R}/image" Target="media/{id}{Pictures.Extension(picture)}"/>""");
        }

        foreach (var (target, id) in writer._links)
        {
            links.Append(CultureInfo.InvariantCulture, $"""<Relationship Id="{id}" Type="{R}/hyperlink" Target="{HtmlWriter.Escape(target)}" TargetMode="External"/>""");
        }

        Add("word/_rels/document.xml.rels", $"""<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">{links}</Relationships>""");
        Add("docProps/core.xml", $"""
            <cp:coreProperties xmlns:cp="http://schemas.openxmlformats.org/package/2006/metadata/core-properties" xmlns:dc="http://purl.org/dc/elements/1.1/" xmlns:dcterms="http://purl.org/dc/terms/" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance"><dc:title>{HtmlWriter.Escape(DocumentText.TitleOf(document, title))}</dc:title><dc:creator>{HtmlWriter.Escape(document.Author ?? string.Empty)}</dc:creator><dcterms:created xsi:type="dcterms:W3CDTF">{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ssZ}</dcterms:created></cp:coreProperties>
            """);
        Add("_rels/.rels", $"""<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="r1" Type="{R}/officeDocument" Target="word/document.xml"/><Relationship Id="r2" Type="http://schemas.openxmlformats.org/package/2006/relationships/metadata/core-properties" Target="docProps/core.xml"/></Relationships>""");
        const string kind = "application/vnd.openxmlformats-officedocument.wordprocessingml";
        Add("[Content_Types].xml", $"""<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Default Extension="png" ContentType="image/png"/><Default Extension="jpg" ContentType="image/jpeg"/><Default Extension="gif" ContentType="image/gif"/><Override PartName="/word/document.xml" ContentType="{kind}.document.main+xml"/><Override PartName="/word/styles.xml" ContentType="{kind}.styles+xml"/><Override PartName="/word/numbering.xml" ContentType="{kind}.numbering+xml"/><Override PartName="/word/settings.xml" ContentType="{kind}.settings+xml"/><Override PartName="/docProps/core.xml" ContentType="application/vnd.openxmlformats-package.core-properties+xml"/></Types>""");

        void Add(string name, string text)
        {
            using var part = new StreamWriter(zip.CreateEntry(name, CompressionLevel.Optimal).Open(), new UTF8Encoding(false));
            part.Write("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n");
            part.Write(text);
        }
    }

    private static IEnumerable<string> Ids(IEnumerable<Block> blocks) => blocks.SelectMany(b => b switch
    {
        Heading { Id: { } id } => [id],
        Paragraph { Id: { } id } => [id],
        Quote q => Ids(q.Content),
        ListBlock l => l.Items.SelectMany(Ids),
        Table t => t.Rows.SelectMany(r => r).SelectMany(c => Ids(c.Content)),
        _ => Enumerable.Empty<string>(),
    });

    private void WriteBody(Document document)
    {
        _xml.WriteStartDocument(true);
        _xml.WriteStartElement("w", "document", W);
        _xml.WriteAttributeString("xmlns", "r", null, R);
        Start("body");
        Blocks(document.Blocks, new Place(TextWidth));
        Start("sectPr");
        Empty("pgSz", ("w", "11906"), ("h", "16838"));
        Empty("pgMar", ("top", "1440"), ("right", "1440"), ("bottom", "1440"), ("left", "1440"), ("header", "708"), ("footer", "708"), ("gutter", "0"));
        End();
        End();
        End();
        _xml.WriteEndDocument();
    }

    private void Start(string name) => _xml.WriteStartElement("w", name, W);

    private void End() => _xml.WriteEndElement();

    private void Empty(string name, params ReadOnlySpan<(string Name, string Value)> attributes)
    {
        Start(name);
        foreach (var (attribute, value) in attributes)
        {
            _xml.WriteAttributeString("w", attribute, W, value);
        }

        End();
    }

    private static string Text(int number) => number.ToString(CultureInfo.InvariantCulture);

    private void Blocks(IEnumerable<Block> blocks, Place place)
    {
        foreach (var block in blocks)
        {
            _ct.ThrowIfCancellationRequested();
            Write(block, place);

            // The number belongs to the first paragraph of an item only.
            place = place with { Continues = place.Number > 0 };
        }
    }

    private void Write(Block block, Place place)
    {
        switch (block)
        {
            case Heading h:
                Paragraph(h.Content, place with { Style = "Heading" + Text(h.Level), Align = h.Align }, h.Id);
                break;
            case Paragraph p:
                Paragraph(p.Content, place with { Align = p.Align != Align.None ? p.Align : place.Align }, p.Id);
                break;
            case CodeBlock code:
                Paragraph([.. code.Code.Split('\n').SelectMany((l, i) => i == 0 ? new Inline[] { new Run(l) } : [new Break(), new Run(l)])], place with { Style = "Code", Align = Align.None }, null);
                break;
            case Rule:
                Start("p");
                Start("pPr");
                Start("pBdr");
                Empty("bottom", ("val", "single"), ("sz", "6"), ("space", "1"), ("color", "A6A6A6"));
                End();
                End();
                End();
                break;
            case Quote quote:
                Blocks(quote.Content, place with { Style = "Quote", Indent = place.Indent + 567 });
                break;
            case ListBlock list:
                var level = place.Number > 0 ? Math.Min(place.Level + 1, 8) : 0;

                // Its own number, or a second list would carry on counting where the first one ended.
                if (list.Ordered)
                {
                    _starts.Add(list.Start);
                }

                foreach (var item in list.Items)
                {
                    Blocks(item.Count == 0 ? [new Paragraph([])] : item, place with { Style = "ListParagraph", Number = list.Ordered ? _starts.Count + 1 : 1, Level = level, Continues = false });
                }

                break;
            case Table table:
                Write(table, place);
                break;
        }
    }

    private void Paragraph(IReadOnlyList<Inline> content, Place place, string? id)
    {
        var rtl = DocumentText.IsRightToLeft(content);
        Start("p");
        Start("pPr");
        if (place.Style is not null)
        {
            Empty("pStyle", ("val", place.Style));
        }

        if (place is { Number: > 0, Continues: false })
        {
            Start("numPr");
            Empty("ilvl", ("val", Text(place.Level)));
            Empty("numId", ("val", Text(place.Number)));
            End();
        }

        if (rtl)
        {
            Empty("bidi");
        }

        var indent = place.Indent + (place is { Number: > 0, Continues: true } ? 720 * (place.Level + 1) : 0);
        if (indent > 0 && place is { Number: 0 } or { Continues: true })
        {
            Empty("ind", (rtl ? "right" : "left", Text(indent)));
        }

        // Word reads "left" as the start of the line, whichever side that is.
        var align = (place.Align, rtl) switch
        {
            (Align.Center, _) => "center",
            (Align.Justify, _) => "both",
            (Align.Right, false) or (Align.Left, true) => "right",
            _ => null,
        };
        if (align is not null)
        {
            Empty("jc", ("val", align));
        }

        End();
        var mark = id is null ? null : Mark(id);
        if (mark is not null && _marks.Add(mark))
        {
            Empty("bookmarkStart", ("id", Text(_marks.Count)), ("name", mark));
            Empty("bookmarkEnd", ("id", Text(_marks.Count)));
        }

        foreach (var inline in content)
        {
            Write(inline, place, rtl);
        }

        End();
    }

    /// <summary>Bookmark names: letters, digits and _, 40 at most.</summary>
    private static string Mark(string id)
    {
        var name = "_" + string.Concat(id.Where(c => char.IsLetterOrDigit(c) || c == '_'));
        return name.Length <= 40 ? name : name[..31] + "_" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(id)))[..8];
    }

    private void Write(Inline inline, Place place, bool rtl)
    {
        var link = (inline as Run)?.Link ?? (inline as Picture)?.Link ?? (inline is LinkedPicture { Source: var s } && s.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? s : null);
        var linked = StartLink(link);
        switch (inline)
        {
            case Run run:
                Say(run.Text, run.Style | (place.Header ? Style.Bold : Style.None), linked, rtl);
                break;
            case Break:
                Start("r");
                Empty("br");
                End();
                break;
            case Picture picture:
                Draw(Pictures.Common(picture), place);
                break;
            case LinkedPicture picture:
                Say(picture.Alt.Length > 0 ? picture.Alt : "[picture]", Style.None, linked, rtl);
                break;
        }

        if (linked)
        {
            End();
        }
    }

    private bool StartLink(string? link)
    {
        if (link is null)
        {
            return false;
        }

        if (link.StartsWith('#'))
        {
            if (!_known.Contains(link[1..]))
            {
                return false;
            }

            Start("hyperlink");
            _xml.WriteAttributeString("w", "anchor", W, Mark(link[1..]));
            return true;
        }

        // Word calls the whole file damaged when one address isn't valid.
        if (!Uri.TryCreate(link, UriKind.RelativeOrAbsolute, out var address) || !Uri.IsWellFormedUriString(address.IsAbsoluteUri ? address.AbsoluteUri : link, UriKind.RelativeOrAbsolute))
        {
            return false;
        }

        var target = address.IsAbsoluteUri ? address.AbsoluteUri : link;
        if (!_links.TryGetValue(target, out var id))
        {
            _links[target] = id = "link" + Text(_links.Count + 1);
        }

        Start("hyperlink");
        _xml.WriteAttributeString("r", "id", R, id);
        return true;
    }

    private void Say(string text, Style style, bool linked, bool rtl)
    {
        text = DocumentText.Clean(text);
        if (text.Length == 0)
        {
            return;
        }

        Start("r");
        Start("rPr");
        if (linked)
        {
            Empty("rStyle", ("val", "Hyperlink"));
        }
        else if (style.HasFlag(Style.Code))
        {
            Empty("rStyle", ("val", "CodeText"));
        }

        // Arabic takes its weight and slant from the "complex script" twins.
        if (style.HasFlag(Style.Bold))
        {
            Empty("b");
            Empty("bCs");
        }

        if (style.HasFlag(Style.Italic))
        {
            Empty("i");
            Empty("iCs");
        }

        if (style.HasFlag(Style.Strike))
        {
            Empty("strike");
        }

        if (style.HasFlag(Style.Underline))
        {
            Empty("u", ("val", "single"));
        }

        if ((style & (Style.Superscript | Style.Subscript)) != 0)
        {
            Empty("vertAlign", ("val", style.HasFlag(Style.Superscript) ? "superscript" : "subscript"));
        }

        if (rtl && DocumentText.IsRightToLeft(text))
        {
            Empty("rtl");
        }

        End();
        var lines = text.ReplaceLineEndings("\n").Split('\t', '\n');
        for (int i = 0, at = 0; i < lines.Length; at += lines[i++].Length + 1)
        {
            if (i > 0)
            {
                Empty(text.ReplaceLineEndings("\n")[at - 1] == '\t' ? "tab" : "br");
            }

            if (lines[i].Length > 0)
            {
                Start("t");
                _xml.WriteAttributeString("xml", "space", null, "preserve");
                _xml.WriteString(lines[i]);
                End();
            }
        }

        End();
    }

    private void Draw(Picture picture, Place place)
    {
        if (!_pictureIds.TryGetValue(picture.Bytes, out var id))
        {
            _pictureIds[picture.Bytes] = id = "picture" + Text(_pictures.Count + 1);
            _pictures.Add((id, picture));
        }

        var room = Math.Max(16, (int)((long)TextWidthPixels * Math.Max(1, place.Width - place.Indent) / TextWidth));
        var (width, height) = picture.Shown(room);

        // No taller than a page.
        if (height > 900)
        {
            (width, height) = (Math.Max(1, width * 900 / height), 900);
        }

        var (cx, cy) = (Text(width * 9525), Text(height * 9525));
        var number = Text(++_drawings);
        Start("r");
        Start("drawing");
        _xml.WriteRaw($"""<wp:inline xmlns:wp="{Wp}" distT="0" distB="0" distL="0" distR="0"><wp:extent cx="{cx}" cy="{cy}"/><wp:docPr id="{number}" name="Picture {number}" descr="{HtmlWriter.Escape(picture.Alt)}"/><a:graphic xmlns:a="{A}"><a:graphicData uri="{Pic}"><pic:pic xmlns:pic="{Pic}"><pic:nvPicPr><pic:cNvPr id="{number}" name="Picture {number}"/><pic:cNvPicPr/></pic:nvPicPr><pic:blipFill><a:blip r:embed="{id}"/><a:stretch><a:fillRect/></a:stretch></pic:blipFill><pic:spPr><a:xfrm><a:off x="0" y="0"/><a:ext cx="{cx}" cy="{cy}"/></a:xfrm><a:prstGeom prst="rect"><a:avLst/></a:prstGeom></pic:spPr></pic:pic></a:graphicData></a:graphic></wp:inline>""");
        End();
        End();
    }

    private void Write(Table table, Place place)
    {
        var grid = Grid(table, out var columns);
        if (columns == 0)
        {
            return;
        }

        var width = Math.Max(400, place.Width - place.Indent);
        var widths = Widths(table, columns, width);
        var rtl = DocumentText.IsRightToLeft(DocumentText.Sample([table], 200));
        Start("tbl");
        Start("tblPr");
        Empty("tblStyle", ("val", "TableGrid"));
        if (rtl)
        {
            Empty("bidiVisual");
        }

        Empty("tblW", ("w", Text(widths.Sum())), ("type", "dxa"));
        if (place.Indent > 0)
        {
            Empty("tblInd", ("w", Text(place.Indent)), ("type", "dxa"));
        }

        Empty("tblLayout", ("type", "fixed"));
        End();
        Start("tblGrid");
        foreach (var column in widths)
        {
            Empty("gridCol", ("w", Text(column)));
        }

        End();
        for (var r = 0; r < grid.Count; r++)
        {
            Start("tr");
            Start("trPr");
            Empty("cantSplit");
            if (r == 0 && table.Rows[0].All(c => c.Header))
            {
                Empty("tblHeader");
            }

            End();
            for (var c = 0; c < columns;)
            {
                var (cell, first, wide) = grid[r][c];
                var room = widths.Skip(c).Take(wide).Sum();
                Start("tc");
                Start("tcPr");
                Empty("tcW", ("w", Text(room)), ("type", "dxa"));
                if (wide > 1)
                {
                    Empty("gridSpan", ("val", Text(wide)));
                }

                if (cell?.Rows > 1)
                {
                    Empty("vMerge", ("val", first ? "restart" : "continue"));
                }

                if (cell?.Header == true)
                {
                    Empty("shd", ("val", "clear"), ("color", "auto"), ("fill", "F2F2F2"));
                }

                End();
                if (cell is not null && first && cell.Content.Count > 0)
                {
                    Blocks(cell.Content, new Place(room - 216, "TableText", Header: cell.Header, Align: cell.Align));
                }

                // A cell has to end with a paragraph.
                if (cell is null || !first || cell.Content.Count == 0 || cell.Content[^1] is Table)
                {
                    Empty("p");
                }

                End();
                c += wide;
            }

            End();
        }

        End();

        // Or two tables in a row would become one.
        Start("p");
        Start("pPr");
        Empty("spacing", ("after", "0"), ("line", "160"), ("lineRule", "exact"));
        End();
        End();
    }

    /// <summary>Who owns each place, once cells that span rows and columns are laid out.</summary>
    private static List<(Cell? Cell, bool First, int Wide)[]> Grid(Table table, out int columns)
    {
        const int most = 63;
        var places = table.Rows.Select(_ => new Dictionary<int, (Cell Cell, bool First, int Wide)>()).ToList();
        columns = 0;
        for (var r = 0; r < table.Rows.Count; r++)
        {
            var c = 0;
            foreach (var cell in table.Rows[r])
            {
                while (places[r].ContainsKey(c))
                {
                    c++;
                }

                if (c >= most)
                {
                    break;
                }

                // Never over a cell that comes down from a row above.
                var wide = 1;
                while (wide < cell.Columns && c + wide < most && !places[r].ContainsKey(c + wide))
                {
                    wide++;
                }

                var tall = Math.Min(cell.Rows, table.Rows.Count - r);
                for (var down = 0; down < tall; down++)
                {
                    for (var over = 0; over < wide; over++)
                    {
                        places[r + down].TryAdd(c + over, (cell with { Rows = tall }, down == 0, wide));
                    }
                }

                c += wide;
                columns = Math.Max(columns, c);
            }
        }

        var count = columns;
        return [.. places.Select(p => Enumerable.Range(0, count).Select(c => p.TryGetValue(c, out var x) ? x : ((Cell?)null, false, 1)).ToArray())];
    }

    /// <summary>Columns with more text get more room, within reason.</summary>
    private static int[] Widths(Table table, int columns, int total)
    {
        var need = new double[columns];
        Array.Fill(need, 4);
        foreach (var row in table.Rows.Take(200))
        {
            var c = 0;
            foreach (var cell in row)
            {
                if (cell.Columns == 1 && c < columns)
                {
                    need[c] = Math.Max(need[c], Math.Min(45, DocumentText.Sample(cell.Content, 60).Length));
                }

                c += cell.Columns;
            }
        }

        var least = total / columns / 2;
        var spare = total - (least * columns);
        return [.. need.Select(n => least + (int)(spare * n / need.Sum()))];
    }

    private string Numbering()
    {
        var text = new StringBuilder($"""<w:numbering xmlns:w="{W}">""");
        text.Append("""<w:abstractNum w:abstractNumId="0"><w:multiLevelType w:val="hybridMultilevel"/>""");
        for (var i = 0; i < 9; i++)
        {
            text.Append(CultureInfo.InvariantCulture, $"""<w:lvl w:ilvl="{i}"><w:start w:val="1"/><w:numFmt w:val="bullet"/><w:lvlText w:val="{"\u2022\u25E6\u25AA"[i % 3]}"/><w:lvlJc w:val="left"/><w:pPr><w:ind w:left="{720 * (i + 1)}" w:hanging="360"/></w:pPr></w:lvl>""");
        }

        text.Append("""</w:abstractNum><w:abstractNum w:abstractNumId="1"><w:multiLevelType w:val="multilevel"/>""");
        for (var i = 0; i < 9; i++)
        {
            text.Append(CultureInfo.InvariantCulture, $"""<w:lvl w:ilvl="{i}"><w:start w:val="1"/><w:numFmt w:val="{(i % 3) switch { 0 => "decimal", 1 => "lowerLetter", _ => "lowerRoman" }}"/><w:lvlText w:val="%{i + 1}."/><w:lvlJc w:val="left"/><w:pPr><w:ind w:left="{720 * (i + 1)}" w:hanging="360"/></w:pPr></w:lvl>""");
        }

        text.Append("""</w:abstractNum><w:num w:numId="1"><w:abstractNumId w:val="0"/></w:num>""");
        for (var i = 0; i < _starts.Count; i++)
        {
            text.Append(CultureInfo.InvariantCulture, $"""<w:num w:numId="{i + 2}"><w:abstractNumId w:val="1"/>""");
            for (var level = 0; level < 9; level++)
            {
                text.Append(CultureInfo.InvariantCulture, $"""<w:lvlOverride w:ilvl="{level}"><w:startOverride w:val="{_starts[i]}"/></w:lvlOverride>""");
            }

            text.Append("</w:num>");
        }

        return text.Append("</w:numbering>").ToString();
    }

    private static string Styles(string language)
    {
        var headings = string.Concat(Enumerable.Range(1, 6).Select(n =>
        {
            var size = n switch { 1 => 36, 2 => 30, 3 => 26, 4 => 24, _ => 22 };
            return $"""<w:style w:type="paragraph" w:styleId="Heading{n}"><w:name w:val="heading {n}"/><w:basedOn w:val="Normal"/><w:next w:val="Normal"/><w:uiPriority w:val="9"/><w:qFormat/><w:pPr><w:keepNext/><w:keepLines/><w:spacing w:before="{(n == 1 ? 360 : 280)}" w:after="100"/><w:outlineLvl w:val="{n - 1}"/></w:pPr><w:rPr><w:b/><w:bCs/><w:color w:val="1F3864"/><w:sz w:val="{size}"/><w:szCs w:val="{size}"/></w:rPr></w:style>""";
        }));
        return $"""
            <w:styles xmlns:w="{W}"><w:docDefaults><w:rPrDefault><w:rPr><w:rFonts w:ascii="Calibri" w:hAnsi="Calibri" w:eastAsia="Microsoft YaHei" w:cs="Arial"/><w:sz w:val="22"/><w:szCs w:val="24"/><w:lang w:val="{HtmlWriter.Escape(language is "ar" or "ur" or "he" or "zh" or "ja" or "ko" ? "en-US" : language)}"{(language is "ar" or "ur" or "he" ? $" w:bidi=\"{language}\"" : language is "zh" or "ja" or "ko" ? $" w:eastAsia=\"{language}\"" : string.Empty)}/></w:rPr></w:rPrDefault><w:pPrDefault><w:pPr><w:spacing w:after="140" w:line="276" w:lineRule="auto"/></w:pPr></w:pPrDefault></w:docDefaults><w:style w:type="paragraph" w:default="1" w:styleId="Normal"><w:name w:val="Normal"/><w:qFormat/></w:style><w:style w:type="character" w:default="1" w:styleId="DefaultParagraphFont"><w:name w:val="Default Paragraph Font"/><w:uiPriority w:val="1"/><w:semiHidden/></w:style><w:style w:type="table" w:default="1" w:styleId="TableNormal"><w:name w:val="Normal Table"/><w:uiPriority w:val="99"/><w:semiHidden/><w:tblPr><w:tblInd w:w="0" w:type="dxa"/><w:tblCellMar><w:top w:w="0" w:type="dxa"/><w:left w:w="108" w:type="dxa"/><w:bottom w:w="0" w:type="dxa"/><w:right w:w="108" w:type="dxa"/></w:tblCellMar></w:tblPr></w:style>{headings}<w:style w:type="paragraph" w:styleId="ListParagraph"><w:name w:val="List Paragraph"/><w:basedOn w:val="Normal"/><w:qFormat/><w:pPr><w:spacing w:after="60"/></w:pPr></w:style><w:style w:type="paragraph" w:styleId="TableText"><w:name w:val="Table Text"/><w:basedOn w:val="Normal"/><w:pPr><w:spacing w:before="40" w:after="40" w:line="240" w:lineRule="auto"/></w:pPr></w:style><w:style w:type="paragraph" w:styleId="Quote"><w:name w:val="Quote"/><w:basedOn w:val="Normal"/><w:qFormat/><w:rPr><w:i/><w:iCs/><w:color w:val="404040"/></w:rPr></w:style><w:style w:type="paragraph" w:customStyle="1" w:styleId="Code"><w:name w:val="Code"/><w:basedOn w:val="Normal"/><w:qFormat/><w:pPr><w:shd w:val="clear" w:color="auto" w:fill="F2F2F2"/><w:spacing w:line="240" w:lineRule="auto"/></w:pPr><w:rPr><w:rFonts w:ascii="Consolas" w:hAnsi="Consolas" w:cs="Consolas"/><w:sz w:val="19"/><w:szCs w:val="19"/></w:rPr></w:style><w:style w:type="character" w:customStyle="1" w:styleId="CodeText"><w:name w:val="Code Text"/><w:rPr><w:rFonts w:ascii="Consolas" w:hAnsi="Consolas" w:cs="Consolas"/><w:shd w:val="clear" w:color="auto" w:fill="F2F2F2"/></w:rPr></w:style><w:style w:type="character" w:styleId="Hyperlink"><w:name w:val="Hyperlink"/><w:uiPriority w:val="99"/><w:rPr><w:color w:val="0563C1"/><w:u w:val="single"/></w:rPr></w:style><w:style w:type="table" w:styleId="TableGrid"><w:name w:val="Table Grid"/><w:basedOn w:val="TableNormal"/><w:tblPr><w:tblBorders><w:top w:val="single" w:sz="4" w:space="0" w:color="A6A6A6"/><w:left w:val="single" w:sz="4" w:space="0" w:color="A6A6A6"/><w:bottom w:val="single" w:sz="4" w:space="0" w:color="A6A6A6"/><w:right w:val="single" w:sz="4" w:space="0" w:color="A6A6A6"/><w:insideH w:val="single" w:sz="4" w:space="0" w:color="A6A6A6"/><w:insideV w:val="single" w:sz="4" w:space="0" w:color="A6A6A6"/></w:tblBorders></w:tblPr></w:style></w:styles>
            """;
    }
}
