using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.TextFiles;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Sheets;

/// <summary>Writes a workbook as Excel 2007 and later have it. Shapes and most charts become pictures.</summary>
internal sealed class XlsxBookWriter
{
    private const string X = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private const string D = "http://schemas.openxmlformats.org/drawingml/2006/spreadsheetDrawing";
    private const string C = "http://schemas.openxmlformats.org/drawingml/2006/chart";
    private const string Package = "http://schemas.openxmlformats.org/package/2006/";
    private const string Kind = "application/vnd.openxmlformats-officedocument.";
    private const int MostStyles = 65_000;
    private const int MostLinks = 60_000;
    private const int MostHeader = 255;

    private static readonly HashSet<string> Known = ["png", "jpeg", "gif", "bmp", "tiff", "emf", "wmf"];

    private readonly Workbook _book;
    private readonly ZipArchive _zip;
    private readonly CancellationToken _ct;
    private readonly List<string> _names;
    private readonly int _digit;
    private readonly Dictionary<object, int> _texts = [];
    private readonly List<object> _list = [];
    private readonly List<StylePatch> _patches = [];
    private readonly Dictionary<byte[], string> _media = [];
    private readonly StringBuilder _types = new();
    private int _drawings;
    private int _charts;
    private long _used;
    private bool _cut;

    private XlsxBookWriter(Workbook book, ZipArchive zip, CancellationToken ct)
    {
        _book = book;
        _zip = zip;
        _ct = ct;
        _names = SheetSaving.Names(book);
        _digit = CellUnits.Digit(book.Styles[0].Font);
    }

    /// <returns>Something the user should know, or null.</returns>
    public static string? Write(Workbook book, string path, CancellationToken ct)
    {
        if (book.Sheets.Count == 0)
        {
            throw new ConversionException("This workbook has no sheets.");
        }

        using var file = File.Create(path);
        using var zip = new ZipArchive(file, ZipArchiveMode.Create);
        return new XlsxBookWriter(book, zip, ct).All();
    }

    private string? All()
    {
        for (var i = 0; i < _book.Sheets.Count; i++)
        {
            _ct.ThrowIfCancellationRequested();
            Sheet(_book.Sheets[i], i);
        }

        Shared();
        var codes = new Dictionary<string, int>(StringComparer.Ordinal);
        Add("xl/styles.xml", xml => Styles(xml, codes));
        Add("xl/workbook.xml", Book);
        var sheets = Enumerable.Range(1, _book.Sheets.Count).Select(n => ($"s{n}", "worksheet", $"worksheets/sheet{n}.xml"));
        Links("xl/_rels/workbook.xml.rels", [.. sheets, ("styles", "styles", "styles.xml"), ("texts", "sharedStrings", "sharedStrings.xml"), .. _charts > 0 && _book.Theme is not null ? [("theme", "theme", "theme/theme1.xml")] : Array.Empty<(string, string, string)>()]);
        if (_charts > 0 && _book.Theme is { } theme)
        {
            Put("xl/theme/theme1.xml", theme);
            Type("xl/theme/theme1.xml", "theme+xml");
        }

        Add("docProps/core.xml", xml =>
        {
            xml.WriteStartElement("cp", "coreProperties", Package + "metadata/core-properties");
            if (_book.Title is { Length: > 0 } title)
            {
                xml.WriteElementString("dc", "title", "http://purl.org/dc/elements/1.1/", DocumentText.Clean(title));
            }

            if (_book.Author is { Length: > 0 } author)
            {
                xml.WriteElementString("dc", "creator", "http://purl.org/dc/elements/1.1/", DocumentText.Clean(author));
            }

            xml.WriteEndElement();
        });
        Links("_rels/.rels", [("r1", "officeDocument", "xl/workbook.xml"), ("r2", Package + "relationships/metadata/core-properties", "docProps/core.xml")]);
        Type("xl/workbook.xml", "spreadsheetml.sheet.main+xml");
        Type("xl/styles.xml", "spreadsheetml.styles+xml");
        Type("xl/sharedStrings.xml", "spreadsheetml.sharedStrings+xml");
        Add("[Content_Types].xml", xml =>
        {
            const string types = Package + "content-types";
            xml.WriteStartElement("Types", types);
            xml.WriteRaw($"""<Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/>""");
            foreach (var type in _media.Values.Select(m => Path.GetExtension(m)[1..]).Distinct())
            {
                xml.WriteRaw($"<Default Extension=\"{type}\" ContentType=\"image/{(type is "emf" or "wmf" ? "x-" + type : type)}\"/>");
            }

            xml.WriteRaw($"<Override PartName=\"/docProps/core.xml\" ContentType=\"application/vnd.openxmlformats-package.core-properties+xml\"/>");
            xml.WriteRaw(_types.ToString());
            xml.WriteEndElement();
        });
        return _cut ? "Some cells were longer than Excel allows and were cut." : null;
    }

    private void Add(string name, Action<XmlWriter> write)
    {
        using var part = _zip.CreateEntry(name, CompressionLevel.Fastest).Open();
        using var xml = XmlWriter.Create(part, new XmlWriterSettings { Encoding = new UTF8Encoding(false), CheckCharacters = false });
        xml.WriteStartDocument(true);
        write(xml);
        xml.WriteEndDocument();
    }

    private void Put(string name, byte[] bytes)
    {
        using var part = _zip.CreateEntry(name, CompressionLevel.Fastest).Open();
        part.Write(bytes);
    }

    private void Type(string name, string type) => _types.Append(CultureInfo.InvariantCulture, $"<Override PartName=\"/{name}\" ContentType=\"{Kind}{type}\"/>");

    private void Links(string name, IEnumerable<(string Id, string Type, string Target)> links) => Add(name, xml =>
    {
        xml.WriteStartElement("Relationships", Package + "relationships");
        foreach (var (id, type, target) in links)
        {
            xml.WriteStartElement("Relationship");
            xml.WriteAttributeString("Id", id);
            xml.WriteAttributeString("Type", type.Contains('/') ? type : R + "/" + type);
            xml.WriteAttributeString("Target", target);
            if (type == "hyperlink")
            {
                xml.WriteAttributeString("TargetMode", "External");
            }

            xml.WriteEndElement();
        }

        xml.WriteEndElement();
    });

    private void Book(XmlWriter xml)
    {
        xml.WriteStartElement("workbook", X);
        xml.WriteAttributeString("xmlns", "r", null, R);
        xml.WriteStartElement("workbookPr");
        Set(xml, "date1904", _book.From1904);
        xml.WriteEndElement();
        var first = _book.Sheets.FindIndex(s => !s.Hidden);
        xml.WriteStartElement("bookViews");
        xml.WriteStartElement("workbookView");
        Set(xml, "activeTab", Math.Max(0, first), 0);
        xml.WriteEndElement();
        xml.WriteEndElement();
        xml.WriteStartElement("sheets");
        for (var i = 0; i < _names.Count; i++)
        {
            xml.WriteStartElement("sheet");
            xml.WriteAttributeString("name", _names[i]);
            xml.WriteAttributeString("sheetId", Text(i + 1));

            // Excel doesn't open a workbook in which nothing can be seen.
            if (_book.Sheets[i].Hidden && first >= 0)
            {
                xml.WriteAttributeString("state", "hidden");
            }

            xml.WriteAttributeString("id", R, $"s{i + 1}");
            xml.WriteEndElement();
        }

        xml.WriteEndElement();
        var names = AllNames().ToList();
        if (names.Count > 0)
        {
            xml.WriteStartElement("definedNames");
            foreach (var name in names)
            {
                xml.WriteStartElement("definedName");
                xml.WriteAttributeString("name", name.Name);
                if (name.Sheet is { } sheet)
                {
                    xml.WriteAttributeString("localSheetId", Text(sheet));
                }

                Set(xml, "hidden", name.Hidden);
                xml.WriteString(name.Formula);
                xml.WriteEndElement();
            }

            xml.WriteEndElement();
        }

        xml.WriteEndElement();
    }

    private IEnumerable<DefinedName> AllNames()
    {
        for (var i = 0; i < _book.Sheets.Count; i++)
        {
            var print = _book.Sheets[i].Print;
            var sheet = OpenFormula.Quote(_names[i]) + "!";
            if (print.Areas.Count > 0)
            {
                yield return new DefinedName(PrintNames.Area, Short(string.Join(',', print.Areas.Select(a => sheet + Fixed(a)))), i, false);
            }

            var titles = new List<string>();
            if (print.TitleColumns is { } columns)
            {
                titles.Add($"{sheet}${CellUnits.ColumnName(columns.First)}:${CellUnits.ColumnName(columns.Last)}");
            }

            if (print.TitleRows is { } rows)
            {
                titles.Add($"{sheet}${rows.First + 1}:${rows.Last + 1}");
            }

            if (titles.Count > 0)
            {
                yield return new DefinedName(PrintNames.Titles, string.Join(',', titles), i, false);
            }
        }

        var taken = new HashSet<(string, int?)>();
        foreach (var name in _book.Names)
        {
            if (FormulaTree.IsName(name.Name) && !name.Name.StartsWith("_xl", StringComparison.OrdinalIgnoreCase) && (name.Sheet is null || name.Sheet < _book.Sheets.Count)
                && FormulaTree.Read(name.Formula, _book, _book.Sheets[name.Sheet ?? 0], 0) is { } node && taken.Add((name.Name.ToUpperInvariant(), name.Sheet)))
            {
                yield return name with { Formula = FormulaTree.Write(node, NewName) };
            }
        }

        static string Short(string areas) => areas.Length <= 8000 ? areas : areas[..areas.LastIndexOf(',', 8000)];

        static string Fixed(CellArea a) => $"${CellUnits.ColumnName(a.Column)}${a.Row + 1}:${CellUnits.ColumnName(a.LastColumn)}${a.LastRow + 1}";
    }

    private string NewName(string sheet) => _book.Sheets.FindIndex(s => s.Name.Equals(sheet, StringComparison.OrdinalIgnoreCase)) is var at and >= 0 ? _names[at] : sheet;

    private void Sheet(WorkSheet sheet, int number)
    {
        var part = $"xl/worksheets/sheet{number + 1}.xml";
        Type(part, "spreadsheetml.worksheet+xml");
        var links = new List<(string, string, string)>();
        var drawing = sheet.Items.Count > 0 ? Drawing(sheet) : null;
        Add(part, xml =>
        {
            xml.WriteStartElement("worksheet", X);
            xml.WriteAttributeString("xmlns", "r", null, R);
            Start(xml, sheet, number);
            Rows(xml, sheet);
            if (sheet.Merges.Count > 0)
            {
                xml.WriteStartElement("mergeCells");
                foreach (var merge in Apart(sheet.Merges))
                {
                    xml.WriteStartElement("mergeCell");
                    xml.WriteAttributeString("ref", CellUnits.Name(merge));
                    xml.WriteEndElement();
                }

                xml.WriteEndElement();
            }

            Rules(xml, sheet);
            Hyperlinks(xml, sheet, links);
            Print(xml, sheet.Print);
            if (drawing is not null)
            {
                links.Add(("drawing", "drawing", $"../drawings/{drawing}"));
                xml.WriteStartElement("drawing");
                xml.WriteAttributeString("id", R, "drawing");
                xml.WriteEndElement();
            }

            xml.WriteEndElement();
        });
        if (links.Count > 0)
        {
            Links($"xl/worksheets/_rels/sheet{number + 1}.xml.rels", links);
        }
    }

    /// <summary>Excel calls a file damaged when joined cells overlap.</summary>
    internal static IEnumerable<CellArea> Apart(List<CellArea> merges)
    {
        // From the top, only the ones that still reach the row can be in the way.
        var open = new List<CellArea>();
        foreach (var merge in merges.OrderBy(m => m.Row).ThenBy(m => m.Column))
        {
            open.RemoveAll(m => m.LastRow < merge.Row);
            if (!open.Exists(m => m.Meets(merge)))
            {
                open.Add(merge);
                yield return merge;
            }
        }
    }

    private void Start(XmlWriter xml, WorkSheet sheet, int number)
    {
        xml.WriteStartElement("sheetPr");
        if (sheet.Tab is { } tab)
        {
            Color(xml, "tabColor", tab);
        }

        if (sheet.Print.Fit)
        {
            xml.WriteStartElement("pageSetUpPr");
            xml.WriteAttributeString("fitToPage", "1");
            xml.WriteEndElement();
        }

        xml.WriteEndElement();
        xml.WriteStartElement("sheetViews");
        xml.WriteStartElement("sheetView");
        if (!sheet.Gridlines)
        {
            xml.WriteAttributeString("showGridLines", "0");
        }

        if (!sheet.ShowZeros)
        {
            xml.WriteAttributeString("showZeros", "0");
        }

        Set(xml, "rightToLeft", sheet.RightToLeft);
        Set(xml, "tabSelected", number == Math.Max(0, _book.Sheets.FindIndex(s => !s.Hidden)));
        xml.WriteAttributeString("workbookViewId", "0");
        int across = Math.Min(sheet.FrozenColumns, WorkSheet.MostColumns - 1), down = Math.Min(sheet.FrozenRows, WorkSheet.MostRows - 1);
        if (across > 0 || down > 0)
        {
            xml.WriteStartElement("pane");
            Set(xml, "xSplit", across, 0);
            Set(xml, "ySplit", down, 0);
            xml.WriteAttributeString("topLeftCell", CellUnits.Name(down, across));
            xml.WriteAttributeString("activePane", across > 0 && down > 0 ? "bottomRight" : across > 0 ? "topRight" : "bottomLeft");
            xml.WriteAttributeString("state", "frozen");
            xml.WriteEndElement();
        }

        xml.WriteEndElement();
        xml.WriteEndElement();
        xml.WriteStartElement("sheetFormatPr");
        xml.WriteAttributeString("defaultColWidth", Text(CellUnits.Characters(sheet.DefaultWidth, _digit)));
        if (sheet.FixedHeight)
        {
            xml.WriteAttributeString("customHeight", "1");
        }

        xml.WriteAttributeString("defaultRowHeight", Text(Math.Round(sheet.DefaultHeight, 2)));
        Set(xml, "zeroHeight", sheet.RowsHidden);
        xml.WriteEndElement();
        if (sheet.Columns.Count > 0)
        {
            xml.WriteStartElement("cols");
            foreach (var run in sheet.Columns)
            {
                xml.WriteStartElement("col");
                xml.WriteAttributeString("min", Text(run.First + 1));
                xml.WriteAttributeString("max", Text(run.Last + 1));
                xml.WriteAttributeString("width", Text(CellUnits.Characters(run.Width ?? sheet.DefaultWidth, _digit)));
                Set(xml, "style", Style(run.Style), 0);
                Set(xml, "hidden", run.Hidden);
                Set(xml, "customWidth", run.Width is not null);
                xml.WriteEndElement();
            }

            xml.WriteEndElement();
        }
    }

    private static int Style(int style) => style is > 0 and < MostStyles ? style : 0;

    private void Rows(XmlWriter xml, WorkSheet sheet)
    {
        xml.WriteStartElement("sheetData");
        foreach (var row in sheet.Rows)
        {
            if (row.Index % 256 == 0)
            {
                _ct.ThrowIfCancellationRequested();
            }

            xml.WriteStartElement("row");
            xml.WriteAttributeString("r", Text(row.Index + 1));
            if (row.Style > 0)
            {
                xml.WriteAttributeString("s", Text(Style(row.Style)));
                xml.WriteAttributeString("customFormat", "1");
            }

            if (row.Height is { } height)
            {
                xml.WriteAttributeString("ht", Text(Math.Round(Math.Min(height, 409), 2)));
                xml.WriteAttributeString("customHeight", "1");
            }

            Set(xml, "hidden", row.Hidden);
            foreach (var cell in row.Cells)
            {
                Cell(xml, sheet, row.Index, cell);
            }

            xml.WriteEndElement();
        }

        xml.WriteEndElement();
    }

    private void Cell(XmlWriter xml, WorkSheet sheet, int row, in SheetCell cell)
    {
        var node = SheetSaving.Formula(cell.Formula, _book, sheet, row, out var list);
        xml.WriteStartElement("c");
        var name = CellUnits.Name(row, cell.Column);
        xml.WriteAttributeString("r", name);
        if (cell.Style > 0)
        {
            xml.WriteAttributeString("s", Text(Style(cell.Style)));
        }

        var type = cell.Kind switch { CellKind.Text => node is null ? "s" : "str", CellKind.Flag => "b", CellKind.Error => "e", _ => null };
        if (type is not null)
        {
            xml.WriteAttributeString("t", type);
        }

        if (node is not null)
        {
            xml.WriteStartElement("f");
            if (list)
            {
                xml.WriteAttributeString("t", "array");
                xml.WriteAttributeString("ref", name);
            }

            xml.WriteString(Escape(FormulaTree.Write(node, NewName)));
            xml.WriteEndElement();
        }

        switch (cell.Kind)
        {
            case CellKind.Number when double.IsFinite(cell.Number): xml.WriteElementString("v", cell.Number.ToString("R", CultureInfo.InvariantCulture)); break;
            case CellKind.Flag: xml.WriteElementString("v", cell.Number != 0 ? "1" : "0"); break;
            case CellKind.Error: xml.WriteElementString("v", cell.Text is "#NULL!" or "#DIV/0!" or "#VALUE!" or "#REF!" or "#NAME?" or "#NUM!" or "#N/A" or "#GETTING_DATA" ? cell.Text : "#VALUE!"); break;
            case CellKind.Text when node is null:
                _used++;
                var content = cell.Content ?? string.Empty;
                if (!_texts.TryGetValue(content, out var at))
                {
                    _texts[content] = at = _list.Count;
                    _list.Add(content);
                }

                xml.WriteElementString("v", Text(at));
                break;
            case CellKind.Text: xml.WriteElementString("v", Escape(Cut(cell.Text))); break;
        }

        xml.WriteEndElement();
    }

    private string Cut(string text)
    {
        _cut |= text.Length > SheetSaving.MostLetters;
        return SheetSaving.Short(text, SheetSaving.MostLetters);
    }

    private void Shared() => Add("xl/sharedStrings.xml", xml =>
    {
        xml.WriteStartElement("sst", X);
        xml.WriteAttributeString("count", Text(_used));
        xml.WriteAttributeString("uniqueCount", Text(_list.Count));
        for (var i = 0; i < _list.Count; i++)
        {
            if (i % 1000 == 0)
            {
                _ct.ThrowIfCancellationRequested();
            }

            xml.WriteStartElement("si");
            if (_list[i] is RichText rich)
            {
                var left = SheetSaving.MostLetters;
                foreach (var part in rich.Parts)
                {
                    var words = SheetSaving.Short(part.Text, Math.Max(1, left));
                    _cut |= words.Length < part.Text.Length;
                    left -= words.Length;
                    xml.WriteStartElement("r");
                    if (part.Look is { } look)
                    {
                        xml.WriteStartElement("rPr");
                        Font(xml, look, "rFont");
                        xml.WriteEndElement();
                    }

                    Words(words);
                    xml.WriteEndElement();
                    if (left <= 0)
                    {
                        break;
                    }
                }
            }
            else
            {
                Words(Cut((string)_list[i]));
            }

            xml.WriteEndElement();
        }

        xml.WriteEndElement();

        void Words(string text)
        {
            xml.WriteStartElement("t");
            if (text.Length > 0 && (char.IsWhiteSpace(text[0]) || char.IsWhiteSpace(text[^1]) || text.Contains('\n') || text.Contains("  ", StringComparison.Ordinal)))
            {
                xml.WriteAttributeString("xml", "space", null, "preserve");
            }

            xml.WriteString(Escape(text));
            xml.WriteEndElement();
        }
    });

    /// <summary>Characters XML can't hold are written as _x0007_, so text that looks like that has to be marked too.</summary>
    private static string Escape(string text)
    {
        text = text.Contains("_x", StringComparison.Ordinal) ? System.Text.RegularExpressions.Regex.Replace(text, "_(?=x[0-9A-Fa-f]{4}_)", "_x005F_") : text;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                i++;
            }
            else if ((c < ' ' && c is not ('\t' or '\n')) || c is '\uFFFE' or '\uFFFF' || char.IsSurrogate(c))
            {
                var fine = new StringBuilder(text, 0, i, text.Length + 16);
                for (; i < text.Length; i++)
                {
                    c = text[i];
                    if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                    {
                        fine.Append(c).Append(text[++i]);
                    }
                    else
                    {
                        _ = (c < ' ' && c is not ('\t' or '\n')) || c is '\uFFFE' or '\uFFFF' || char.IsSurrogate(c) ? fine.Append(CultureInfo.InvariantCulture, $"_x{(int)c:X4}_") : fine.Append(c);
                    }
                }

                return fine.ToString();
            }
        }

        return text;
    }

    private void Hyperlinks(XmlWriter xml, WorkSheet sheet, List<(string, string, string)> parts)
    {
        var links = new List<(CellArea Area, string? Target, string? Place)>();
        foreach (var (area, target) in sheet.Links.Take(MostLinks))
        {
            var cut = target.IndexOf('#');
            var (address, place) = cut < 0 ? (target, null) : (target[..cut], target[(cut + 1)..]);
            if (address.Length == 0 ? place is { Length: > 0 } : address.Length < 2000 && Uri.TryCreate(address, UriKind.RelativeOrAbsolute, out _) && !address.Any(char.IsControl))
            {
                links.Add((area, address.Length == 0 ? null : address.Replace(" ", "%20", StringComparison.Ordinal), place is null ? null : InBook(place)));
            }
        }

        if (links.Count == 0)
        {
            return;
        }

        xml.WriteStartElement("hyperlinks");
        foreach (var (area, target, place) in links)
        {
            xml.WriteStartElement("hyperlink");
            xml.WriteAttributeString("ref", CellUnits.Name(area));
            if (target is not null)
            {
                parts.Add(($"h{parts.Count + 1}", "hyperlink", target));
                xml.WriteAttributeString("id", R, $"h{parts.Count}");
            }

            if (place is { Length: > 0 })
            {
                xml.WriteAttributeString("location", DocumentText.Clean(place));
            }

            xml.WriteEndElement();
        }

        xml.WriteEndElement();
    }

    /// <summary>A place to jump to, with the name its sheet has now.</summary>
    private string InBook(string place)
    {
        var cut = place.LastIndexOf('!');
        return cut < 1 ? place : OpenFormula.Quote(NewName(place[..cut].Trim('\'').Replace("''", "'", StringComparison.Ordinal))) + place[cut..];
    }

    private static void Print(XmlWriter xml, PrintSettings print)
    {
        if (print.CenterAcross || print.CenterDown || print.Gridlines || print.Headings)
        {
            xml.WriteStartElement("printOptions");
            Set(xml, "horizontalCentered", print.CenterAcross);
            Set(xml, "verticalCentered", print.CenterDown);
            Set(xml, "headings", print.Headings);
            Set(xml, "gridLines", print.Gridlines);
            xml.WriteEndElement();
        }

        xml.WriteStartElement("pageMargins");
        foreach (var (name, points) in (ReadOnlySpan<(string, float)>)[("left", print.Left), ("right", print.Right), ("top", print.Top), ("bottom", print.Bottom), ("header", print.HeaderAt), ("footer", print.FooterAt)])
        {
            xml.WriteAttributeString(name, Text(Math.Round(Math.Clamp(points / 72, 0, 48), 4)));
        }

        xml.WriteEndElement();
        xml.WriteStartElement("pageSetup");
        Set(xml, "paperSize", PaperSizes.Find(print.Width, print.Height), 0);
        Set(xml, "scale", (int)Math.Clamp(Math.Round(print.Scale * 100), 10, 400), 100);
        if (print.FirstPage is { } first and >= 0)
        {
            xml.WriteAttributeString("firstPageNumber", Text(first));
        }

        Set(xml, "fitToWidth", Math.Clamp(print.FitWide, 0, 32767), 1);
        Set(xml, "fitToHeight", Math.Clamp(print.FitTall, 0, 32767), 1);
        if (print.OverFirst)
        {
            xml.WriteAttributeString("pageOrder", "overThenDown");
        }

        if (print.Landscape || print.DirectionKnown)
        {
            xml.WriteAttributeString("orientation", print.Landscape ? "landscape" : "portrait");
        }

        Set(xml, "useFirstPageNumber", print.FirstPage is >= 0);
        xml.WriteEndElement();
        if ((print.Header ?? print.Footer ?? print.EvenHeader ?? print.EvenFooter ?? print.FirstHeader ?? print.FirstFooter) is not null)
        {
            xml.WriteStartElement("headerFooter");
            Set(xml, "differentOddEven", print.EvenDiffers);
            Set(xml, "differentFirst", print.FirstDiffers);
            if (!print.HeaderScales)
            {
                xml.WriteAttributeString("scaleWithDoc", "0");
            }

            foreach (var (name, code) in (ReadOnlySpan<(string, string?)>)[("oddHeader", print.Header), ("oddFooter", print.Footer), ("evenHeader", print.EvenHeader), ("evenFooter", print.EvenFooter), ("firstHeader", print.FirstHeader), ("firstFooter", print.FirstFooter)])
            {
                if (code is { Length: > 0 })
                {
                    xml.WriteElementString(name, DocumentText.Clean(SheetSaving.Short(code, MostHeader)));
                }
            }

            xml.WriteEndElement();
        }

        Breaks("rowBreaks", print.RowBreaks, WorkSheet.MostColumns - 1);
        Breaks("colBreaks", print.ColumnBreaks, WorkSheet.MostRows - 1);

        void Breaks(string name, IReadOnlyList<int> breaks, int end)
        {
            if (breaks.Count == 0)
            {
                return;
            }

            // Excel takes no more than 1,026.
            var count = Math.Min(breaks.Count, 1026);
            xml.WriteStartElement(name);
            xml.WriteAttributeString("count", Text(count));
            xml.WriteAttributeString("manualBreakCount", Text(count));
            foreach (var at in breaks.Take(count))
            {
                xml.WriteStartElement("brk");
                xml.WriteAttributeString("id", Text(at));
                xml.WriteAttributeString("max", Text(end));
                xml.WriteAttributeString("man", "1");
                xml.WriteEndElement();
            }

            xml.WriteEndElement();
        }
    }

    private void Rules(XmlWriter xml, WorkSheet sheet)
    {
        foreach (var rule in sheet.Rules.Where(r => r.Areas.Count > 0))
        {
            var formulas = new List<string>();
            foreach (var formula in rule.Formulas)
            {
                if (FormulaTree.Read(formula, _book, sheet, rule.Row) is { } node)
                {
                    formulas.Add(FormulaTree.Write(node, NewName));
                }
            }

            var cell = CellUnits.Name(rule.Row, rule.Column);
            var words = rule.Text is { } looked ? FormulaTree.Write(new WordsNode(looked)) : null;
            var (type, made) = rule.Kind switch
            {
                RuleKind.Compare => ("cellIs", formulas),
                RuleKind.Formula => ("expression", formulas),
                RuleKind.Scale => ("colorScale", []),
                RuleKind.Bar => ("dataBar", []),
                RuleKind.Icons => ("iconSet", []),
                RuleKind.Top => ("top10", []),
                RuleKind.Average => ("aboveAverage", []),
                RuleKind.Double => ("duplicateValues", []),
                RuleKind.Unique => ("uniqueValues", []),
                RuleKind.Contains => ("containsText", words is null ? formulas : [$"NOT(ISERROR(SEARCH({words},{cell})))"]),
                RuleKind.ContainsNot => ("notContainsText", words is null ? formulas : [$"ISERROR(SEARCH({words},{cell}))"]),
                RuleKind.Begins => ("beginsWith", words is null ? formulas : [$"LEFT({cell},LEN({words}))={words}"]),
                RuleKind.Ends => ("endsWith", words is null ? formulas : [$"RIGHT({cell},LEN({words}))={words}"]),
                RuleKind.Blank => ("containsBlanks", [$"LEN(TRIM({cell}))=0"]),
                RuleKind.NotBlank => ("notContainsBlanks", [$"LEN(TRIM({cell}))>0"]),
                RuleKind.Errors => ("containsErrors", [$"ISERROR({cell})"]),
                _ => ("notContainsErrors", new List<string> { $"NOT(ISERROR({cell}))" }),
            };
            var shades = rule.Kind is RuleKind.Scale or RuleKind.Bar or RuleKind.Icons;
            if ((rule.Kind == RuleKind.Compare && formulas.Count < (rule.Operator is "between" or "notBetween" ? 2 : 1)) || (rule.Kind is RuleKind.Formula or RuleKind.Contains or RuleKind.ContainsNot or RuleKind.Begins or RuleKind.Ends && made.Count == 0)
                || (shades && rule.Points.Count < 2) || (rule.Kind == RuleKind.Scale && rule.Points.Count > 3))
            {
                continue;
            }

            xml.WriteStartElement("conditionalFormatting");
            xml.WriteAttributeString("sqref", string.Join(' ', rule.Areas.Take(500).Select(CellUnits.Name)));
            xml.WriteStartElement("cfRule");
            xml.WriteAttributeString("type", type);
            if (rule.Patch is { } patch && !shades)
            {
                _patches.Add(patch);
                xml.WriteAttributeString("dxfId", Text(_patches.Count - 1));
            }

            xml.WriteAttributeString("priority", Text(Math.Max(1, rule.Priority == int.MaxValue ? 1000 : rule.Priority)));
            Set(xml, "stopIfTrue", rule.Stop);
            if (rule.Kind == RuleKind.Average && rule.Low)
            {
                xml.WriteAttributeString("aboveAverage", "0");
            }

            if (rule.Kind == RuleKind.Top)
            {
                Set(xml, "percent", rule.Percent);
                Set(xml, "bottom", rule.Low);
            }

            var compare = rule.Kind switch { RuleKind.Compare => rule.Operator, RuleKind.Contains => "containsText", RuleKind.ContainsNot => "notContains", RuleKind.Begins => "beginsWith", RuleKind.Ends => "endsWith", _ => string.Empty };
            if (compare.Length > 0)
            {
                xml.WriteAttributeString("operator", compare);
            }

            if (rule.Text is { } text && rule.Kind is RuleKind.Contains or RuleKind.ContainsNot or RuleKind.Begins or RuleKind.Ends)
            {
                xml.WriteAttributeString("text", DocumentText.Clean(text));
            }

            if (rule.Kind == RuleKind.Top)
            {
                xml.WriteAttributeString("rank", Text(rule.Rank));
            }

            if (rule.Kind == RuleKind.Average)
            {
                Set(xml, "stdDev", rule.Deviations, 0);
                Set(xml, "equalAverage", rule.OrEqual);
            }

            foreach (var formula in made.Take(3))
            {
                xml.WriteElementString("formula", Escape(formula));
            }

            if (shades)
            {
                Shades(xml, rule, sheet);
            }

            xml.WriteEndElement();
            xml.WriteEndElement();
        }
    }

    private void Shades(XmlWriter xml, Rule rule, WorkSheet sheet)
    {
        xml.WriteStartElement(rule.Kind switch { RuleKind.Scale => "colorScale", RuleKind.Bar => "dataBar", _ => "iconSet" });
        if (rule.Kind == RuleKind.Icons)
        {
            // Newer sets are called something else here and need another part of the file.
            var set = rule.Icons is "3Arrows" or "3ArrowsGray" or "3Flags" or "3TrafficLights1" or "3TrafficLights2" or "3Signs" or "3Symbols" or "3Symbols2" or "4Arrows" or "4ArrowsGray" or "4RedToBlack" or "4Rating" or "4TrafficLights" or "5Arrows" or "5ArrowsGray" or "5Rating" or "5Quarters"
                && rule.Icons[0] - '0' == rule.Points.Count ? rule.Icons : rule.Points.Count switch { 4 => "4Arrows", 5 => "5Arrows", _ => "3TrafficLights1" };
            xml.WriteAttributeString("iconSet", set);
            Set(xml, "reverse", rule.Reverse);
        }

        if (rule.Kind != RuleKind.Scale && !rule.ShowValue)
        {
            xml.WriteAttributeString("showValue", "0");
        }

        var points = rule.Kind == RuleKind.Bar ? rule.Points.Take(2) : rule.Points.Take(5);
        foreach (var point in points)
        {
            var value = point.Value;
            if (point.Kind == PointKind.Formula)
            {
                value = value is not null && FormulaTree.Read(value, _book, sheet, rule.Row) is { } node ? FormulaTree.Write(node, NewName) : "0";
            }

            xml.WriteStartElement("cfvo");
            xml.WriteAttributeString("type", point.Kind switch { PointKind.Least => "min", PointKind.Most => "max", PointKind.Percent => "percent", PointKind.Percentile => "percentile", PointKind.Formula => "formula", _ => "num" });
            if (point.Kind is not (PointKind.Least or PointKind.Most))
            {
                xml.WriteAttributeString("val", value ?? "0");
            }

            if (rule.Kind == RuleKind.Icons && !point.OrEqual)
            {
                xml.WriteAttributeString("gte", "0");
            }

            xml.WriteEndElement();
        }

        if (rule.Kind == RuleKind.Bar)
        {
            Color(xml, "color", rule.Points[0].Color);
        }
        else if (rule.Kind == RuleKind.Scale)
        {
            foreach (var point in points)
            {
                Color(xml, "color", point.Color);
            }
        }

        xml.WriteEndElement();
    }

    /// <returns>The name of the part, or null when nothing in it could be kept.</returns>
    private string? Drawing(WorkSheet sheet)
    {
        var sizes = new SheetSizes(_book, sheet, _ct);
        var links = new List<(string, string, string)>();
        var items = new List<Action<XmlWriter, int>>();
        foreach (var item in sheet.Items.Where(IsKept))
        {
            var chart = (ChartItem)item;
            if (Chart(chart.Source!) is { } part && SheetSizes.Reach(sizes.Place(item.Anchor)) is { } place)
            {
                var id = $"c{links.Count + 1}";
                links.Add((id, "chart", $"../charts/{part}"));
                items.Add((xml, number) => Anchored(xml, SheetSaving.At(sizes, place), item.Anchor.LastRow >= 0, () => Frame(xml, id, number)));
            }
        }

        foreach (var picture in SheetSaving.Pictures(sheet, sizes, Known, IsKept, _ct))
        {
            if (!_media.TryGetValue(picture.Bytes, out var name))
            {
                _media[picture.Bytes] = name = $"image{_media.Count + 1}.{picture.Type}";
                Put("xl/media/" + name, picture.Bytes);
            }

            var id = $"p{links.Count + 1}";
            links.Add((id, "image", $"../media/{name}"));
            var light = picture with { Bytes = [] };
            items.Add((xml, number) => Anchored(xml, light.Spot, light.Moves, () => Picture(xml, light, id, number)));
        }

        if (items.Count == 0)
        {
            return null;
        }

        var drawing = $"drawing{++_drawings}.xml";
        Add("xl/drawings/" + drawing, xml =>
        {
            xml.WriteStartElement("xdr", "wsDr", D);
            xml.WriteAttributeString("xmlns", "a", null, A);
            xml.WriteAttributeString("xmlns", "r", null, R);
            for (var i = 0; i < items.Count; i++)
            {
                items[i](xml, i + 2);
            }

            xml.WriteEndElement();
        });
        Type("xl/drawings/" + drawing, "drawing+xml");
        Links($"xl/drawings/_rels/{drawing}.rels", links);
        return drawing;

        static bool IsKept(SheetItem item) => item is ChartItem { Source: not null };
    }

    /// <summary>Keeps the chart as Excel wrote it, but without the parts it had in files of their own.</summary>
    private string? Chart(byte[] source)
    {
        try
        {
            using var reader = XmlReader.Create(new MemoryStream(source), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            var root = XElement.Load(reader);
            if (root.Name != XName.Get("chartSpace", C))
            {
                return null;
            }

            foreach (var e in root.Descendants().Where(e => e.Name.LocalName is "externalData" or "userShapes" or "printSettings" or "AlternateContent" or "extLst" or "blipFill" || e.Attributes().Any(a => a.Name.NamespaceName == R)).ToList())
            {
                if (e.Parent is not null)
                {
                    e.Remove();
                }
            }

            // Places in the chart go to the sheets by their new names.
            foreach (var place in root.Descendants(XName.Get("f", C)))
            {
                place.Value = FormulaTree.Read(place.Value, _book, _book.Sheets[0], 0) is { } node ? FormulaTree.Write(node, NewName) : "#REF!";
            }

            var name = $"chart{++_charts}.xml";
            Add("xl/charts/" + name, root.WriteTo);
            Type("xl/charts/" + name, "drawingml.chart+xml");
            return name;
        }
        catch (XmlException)
        {
            return null;
        }
    }

    private static void Anchored(XmlWriter xml, Spot spot, bool moves, Action inside)
    {
        xml.WriteStartElement("xdr", moves ? "twoCellAnchor" : "oneCellAnchor", D);
        Corner("from", spot.Column, spot.X, spot.Row, spot.Y);
        if (moves)
        {
            Corner("to", spot.LastColumn, spot.LastX, spot.LastRow, spot.LastY);
        }
        else
        {
            xml.WriteStartElement("xdr", "ext", D);
            xml.WriteAttributeString("cx", Emu(spot.Width));
            xml.WriteAttributeString("cy", Emu(spot.Height));
            xml.WriteEndElement();
        }

        inside();
        xml.WriteStartElement("xdr", "clientData", D);
        xml.WriteEndElement();
        xml.WriteEndElement();

        void Corner(string name, int column, float x, int row, float y)
        {
            xml.WriteStartElement("xdr", name, D);
            xml.WriteElementString("xdr", "col", D, Text(column));
            xml.WriteElementString("xdr", "colOff", D, Emu(x));
            xml.WriteElementString("xdr", "row", D, Text(row));
            xml.WriteElementString("xdr", "rowOff", D, Emu(y));
            xml.WriteEndElement();
        }
    }

    private static string Emu(float points) => Text((long)Math.Round(points * 12700d));

    private static void Frame(XmlWriter xml, string id, int number) => xml.WriteRaw($"""<xdr:graphicFrame macro=""><xdr:nvGraphicFramePr><xdr:cNvPr id="{number}" name="Chart {number}"/><xdr:cNvGraphicFramePr/></xdr:nvGraphicFramePr><xdr:xfrm><a:off x="0" y="0"/><a:ext cx="0" cy="0"/></xdr:xfrm><a:graphic><a:graphicData uri="{C}"><c:chart xmlns:c="{C}" r:id="{id}"/></a:graphicData></a:graphic></xdr:graphicFrame>""");

    private static void Picture(XmlWriter xml, SavedPicture picture, string id, int number)
    {
        xml.WriteStartElement("xdr", "pic", D);
        xml.WriteStartElement("xdr", "nvPicPr", D);
        xml.WriteStartElement("xdr", "cNvPr", D);
        xml.WriteAttributeString("id", Text(number));
        xml.WriteAttributeString("name", $"Picture {number}");
        if (picture.Words.Length > 0)
        {
            xml.WriteAttributeString("descr", DocumentText.Clean(picture.Words));
        }

        xml.WriteEndElement();
        xml.WriteRaw("<xdr:cNvPicPr><a:picLocks noChangeAspect=\"1\"/></xdr:cNvPicPr>");
        xml.WriteEndElement();
        var crop = picture.Crop;
        xml.WriteRaw($"<xdr:blipFill><a:blip r:embed=\"{id}\"/>{(crop == default ? string.Empty : $"<a:srcRect l=\"{Part(crop.Left)}\" t=\"{Part(crop.Top)}\" r=\"{Part(crop.Right)}\" b=\"{Part(crop.Bottom)}\"/>")}<a:stretch><a:fillRect/></a:stretch></xdr:blipFill>");
        var turn = Text((long)Math.Round(((picture.Turn % 360) + 360) % 360 * 60000d));
        xml.WriteRaw($"<xdr:spPr><a:xfrm{(turn == "0" ? string.Empty : $" rot=\"{turn}\"")}><a:off x=\"0\" y=\"0\"/><a:ext cx=\"{Emu(picture.Spot.Width)}\" cy=\"{Emu(picture.Spot.Height)}\"/></a:xfrm><a:prstGeom prst=\"rect\"><a:avLst/></a:prstGeom></xdr:spPr>");
        xml.WriteEndElement();

        static string Part(float part) => Text((int)Math.Round(part * 100_000d));
    }

    private void Styles(XmlWriter xml, Dictionary<string, int> codes)
    {
        var fonts = new Dictionary<Look, int>();
        var fills = new Dictionary<SKColor, int>();
        var borders = new Dictionary<(CellLine, CellLine, CellLine, CellLine, CellLine, CellLine), int> { [default] = 0 };
        var cells = new List<(int Code, int Font, int Fill, int Border, CellStyle Style)>();
        foreach (var style in _book.Styles.Take(MostStyles))
        {
            cells.Add((Code(style.Format), At(fonts, style.Font), style.Fill is { } fill ? At(fills, fill) + 2 : 0, At(borders, (style.Left, style.Right, style.Top, style.Bottom, style.Falling, style.Rising)), style));
        }

        var patches = _patches.ConvertAll(p => p.Format is { } format ? Code(format) : -1);
        xml.WriteStartElement("styleSheet", X);
        if (codes.Count > 0)
        {
            Start("numFmts", codes.Count);
            foreach (var (code, id) in codes)
            {
                Format(code, id);
            }

            xml.WriteEndElement();
        }

        Start("fonts", fonts.Count);
        foreach (var font in fonts.Keys)
        {
            xml.WriteStartElement("font");
            Font(xml, font, "name");
            xml.WriteEndElement();
        }

        xml.WriteEndElement();
        Start("fills", fills.Count + 2);
        xml.WriteRaw("<fill><patternFill patternType=\"none\"/></fill><fill><patternFill patternType=\"gray125\"/></fill>");
        foreach (var fill in fills.Keys)
        {
            xml.WriteStartElement("fill");
            xml.WriteStartElement("patternFill");
            xml.WriteAttributeString("patternType", "solid");
            Color(xml, "fgColor", fill);
            xml.WriteEndElement();
            xml.WriteEndElement();
        }

        xml.WriteEndElement();
        Start("borders", borders.Count);
        foreach (var (left, right, top, bottom, falling, rising) in borders.Keys)
        {
            xml.WriteStartElement("border");
            Set(xml, "diagonalUp", rising.Kind != LineKind.None);
            Set(xml, "diagonalDown", falling.Kind != LineKind.None);
            Line(xml, "left", left);
            Line(xml, "right", right);
            Line(xml, "top", top);
            Line(xml, "bottom", bottom);
            Line(xml, "diagonal", falling.Kind != LineKind.None ? falling : rising);
            xml.WriteEndElement();
        }

        xml.WriteEndElement();
        xml.WriteRaw("<cellStyleXfs count=\"1\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\"/></cellStyleXfs>");
        Start("cellXfs", cells.Count);
        foreach (var (code, font, fill, border, style) in cells)
        {
            xml.WriteStartElement("xf");
            xml.WriteAttributeString("numFmtId", Text(code));
            xml.WriteAttributeString("fontId", Text(font));
            xml.WriteAttributeString("fillId", Text(fill));
            xml.WriteAttributeString("borderId", Text(border));
            xml.WriteAttributeString("xfId", "0");
            Set(xml, "applyNumberFormat", code != 0);
            Set(xml, "applyFont", font != 0);
            Set(xml, "applyFill", fill != 0);
            Set(xml, "applyBorder", border != 0);
            Align(xml, style);
            xml.WriteEndElement();
        }

        xml.WriteEndElement();
        xml.WriteRaw("<cellStyles count=\"1\"><cellStyle name=\"Normal\" xfId=\"0\" builtinId=\"0\"/></cellStyles>");
        if (_patches.Count > 0)
        {
            Start("dxfs", _patches.Count);
            for (var i = 0; i < _patches.Count; i++)
            {
                Patch(_patches[i], patches[i]);
            }

            xml.WriteEndElement();
        }

        xml.WriteEndElement();

        void Start(string name, int count)
        {
            xml.WriteStartElement(name);
            xml.WriteAttributeString("count", Text(count));
        }

        void Format(string code, int id)
        {
            xml.WriteStartElement("numFmt");
            xml.WriteAttributeString("numFmtId", Text(id));
            xml.WriteAttributeString("formatCode", DocumentText.Clean(code));
            xml.WriteEndElement();
        }

        int Code(string code)
        {
            var known = NumberCode.ToId(code);
            if (known >= 0 || code.Length is 0 or > 255)
            {
                return Math.Max(0, known);
            }

            return codes.TryGetValue(code, out var id) ? id : codes[code] = 164 + codes.Count;
        }

        void Patch(StylePatch patch, int code)
        {
            xml.WriteStartElement("dxf");
            if (patch.Bold is not null || patch.Italic is not null || patch.Underline is not null || patch.Strike is not null || patch.Color is not null)
            {
                xml.WriteStartElement("font");
                On("b", patch.Bold);
                On("i", patch.Italic);
                On("strike", patch.Strike);
                if (patch.Underline is { } under)
                {
                    xml.WriteStartElement("u");
                    xml.WriteAttributeString("val", under ? "single" : "none");
                    xml.WriteEndElement();
                }

                if (patch.Color is { } color)
                {
                    Color(xml, "color", color);
                }

                xml.WriteEndElement();
            }

            if (code >= 0)
            {
                Format(patch.Format!, code);
            }

            if (patch.Fill is { } fill)
            {
                xml.WriteStartElement("fill");
                xml.WriteStartElement("patternFill");
                xml.WriteAttributeString("patternType", "solid");
                Color(xml, "fgColor", fill);
                Color(xml, "bgColor", fill);
                xml.WriteEndElement();
                xml.WriteEndElement();
            }

            if ((patch.Left ?? patch.Right ?? patch.Top ?? patch.Bottom) is not null)
            {
                xml.WriteStartElement("border");
                foreach (var (name, line) in (ReadOnlySpan<(string, CellLine?)>)[("left", patch.Left), ("right", patch.Right), ("top", patch.Top), ("bottom", patch.Bottom)])
                {
                    if (line is { } own)
                    {
                        Line(xml, name, own);
                    }
                }

                xml.WriteEndElement();
            }

            xml.WriteEndElement();

            void On(string name, bool? on)
            {
                if (on is { } value)
                {
                    xml.WriteStartElement(name);
                    xml.WriteAttributeString("val", value ? "1" : "0");
                    xml.WriteEndElement();
                }
            }
        }

        static int At<T>(Dictionary<T, int> known, T value)
            where T : notnull => known.TryGetValue(value, out var at) ? at : known[value] = known.Count;
    }

    private static void Align(XmlWriter xml, CellStyle style)
    {
        var turn = style.Stacked ? 255 : style.Turn < 0 ? 90 - style.Turn : style.Turn;
        if (style is { Across: Across.General, Upright: Upright.Bottom, Wrap: false, Shrink: false, Indent: 0, RightToLeft: null } && turn == 0)
        {
            return;
        }

        xml.WriteAttributeString("applyAlignment", "1");
        xml.WriteStartElement("alignment");
        if (style.Across != Across.General)
        {
            xml.WriteAttributeString("horizontal", style.Across switch { Across.Left => "left", Across.Center => "center", Across.Right => "right", Across.Fill => "fill", Across.Justify => "justify", Across.CenterAcross => "centerContinuous", _ => "distributed" });
        }

        if (style.Upright != Upright.Bottom)
        {
            xml.WriteAttributeString("vertical", style.Upright switch { Upright.Top => "top", Upright.Center => "center", _ => "justify" });
        }

        Set(xml, "textRotation", Math.Clamp(turn, 0, 255), 0);
        Set(xml, "wrapText", style.Wrap);
        Set(xml, "indent", style.Indent, 0);
        Set(xml, "shrinkToFit", style.Shrink);
        if (style.RightToLeft is { } back)
        {
            xml.WriteAttributeString("readingOrder", back ? "2" : "1");
        }

        xml.WriteEndElement();
    }

    private static void Font(XmlWriter xml, Look look, string name)
    {
        On("b", look.Bold);
        On("i", look.Italic);
        On("strike", look.Strike);
        On("u", look.Underline);
        Value("vertAlign", look.Script switch { Script.Super => "superscript", Script.Sub => "subscript", _ => null });
        Value("sz", Text(Math.Round(look.Size, 2)));
        Color(xml, "color", look.Color);
        Value(name, DocumentText.Clean(SheetSaving.Short(look.Font, 31)));

        void On(string part, bool on)
        {
            if (on)
            {
                xml.WriteStartElement(part);
                xml.WriteEndElement();
            }
        }

        void Value(string part, string? value)
        {
            if (value is not null)
            {
                xml.WriteStartElement(part);
                xml.WriteAttributeString("val", value);
                xml.WriteEndElement();
            }
        }
    }

    private static void Line(XmlWriter xml, string name, CellLine line)
    {
        xml.WriteStartElement(name);
        if (line.Kind != LineKind.None)
        {
            var kind = line.Kind.ToString();
            xml.WriteAttributeString("style", char.ToLowerInvariant(kind[0]) + kind[1..]);
            Color(xml, "color", line.Color);
        }

        xml.WriteEndElement();
    }

    private static void Color(XmlWriter xml, string name, SKColor color)
    {
        xml.WriteStartElement(name);
        xml.WriteAttributeString("rgb", $"FF{color.Red:X2}{color.Green:X2}{color.Blue:X2}");
        xml.WriteEndElement();
    }

    private static void Set(XmlWriter xml, string name, bool on)
    {
        if (on)
        {
            xml.WriteAttributeString(name, "1");
        }
    }

    private static void Set(XmlWriter xml, string name, int value, int usual)
    {
        if (value != usual)
        {
            xml.WriteAttributeString(name, Text(value));
        }
    }

    private static string Text(double value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Text(long value) => value.ToString(CultureInfo.InvariantCulture);
}
