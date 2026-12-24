using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Layout.Charts;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Sheets;

/// <summary>Reads an Excel workbook with all that can be seen of it. Formulas keep the result Excel stored.</summary>
internal sealed class XlsxBook
{
    private const long MostCells = 20_000_000;

    private readonly ZipGuard _zip;
    private readonly CancellationToken _ct;
    private readonly Workbook _book = new();
    private readonly ThemeColors _theme;
    private readonly XlsxStyles _styles;
    private readonly List<int> _formats = [];
    private readonly List<object> _shared = [];
    private readonly List<(WorkSheet Sheet, string Part)> _later = [];
    private long _budget = MostCells;

    private XlsxBook(ZipGuard zip, string main, XElement root, CancellationToken ct)
    {
        _zip = zip;
        _ct = ct;
        var links = Links(main);
        var theme = Target("/theme") ?? ZipGuard.Resolve(main, "theme/theme1.xml");
        _theme = new ThemeColors(zip.Xml(theme)?.Root);
        _book.Theme = zip.Has(theme) ? zip.Bytes(theme) : null;
        _styles = new XlsxStyles(zip.Xml(Target("/styles") ?? ZipGuard.Resolve(main, "styles.xml"))?.Root, _theme);
        _book.Digit = CellUnits.Digit(_styles.Usual);
        _book.Usual(_styles.Cells.Count > 0 ? _styles.Cells[0] : CellStyle.Default with { Font = _styles.Usual });
        _formats.AddRange(_styles.Cells.Select(_book.Style));
        _book.From1904 = XlsxStyles.Flag(XlsxStyles.Child(root, "workbookPr"), "date1904") == true;
        Shared(Target("/sharedStrings") ?? ZipGuard.Resolve(main, "sharedStrings.xml"));

        foreach (var sheet in XlsxStyles.Child(root, "sheets")?.Elements() ?? [])
        {
            var id = sheet.Attributes().FirstOrDefault(a => a.Name.LocalName == "id" && a.Name.Namespace != XNamespace.None)?.Value;
            var made = new WorkSheet((string?)sheet.Attribute("name") ?? "Sheet") { Hidden = (string?)sheet.Attribute("state") is "hidden" or "veryHidden" };
            _book.Sheets.Add(made);
            if (id is not null && links.TryGetValue(id, out var link) && zip.Has(link.Target))
            {
                if (link.Type.EndsWith("/chartsheet", StringComparison.Ordinal))
                {
                    ReadChartSheet(made, link.Target);
                }
                else if (link.Type.EndsWith("/worksheet", StringComparison.Ordinal))
                {
                    ReadSheet(made, link.Target);
                }
                else
                {
                    made.Hidden = true;
                }
            }
        }

        foreach (var name in XlsxStyles.Child(root, "definedNames")?.Elements() ?? [])
        {
            if ((string?)name.Attribute("name") is { } called)
            {
                _book.Names.Add(new DefinedName(called, name.Value, XlsxStyles.Int(name, "localSheetId"), XlsxStyles.Flag(name, "hidden") == true));
            }
        }

        PrintNames.Apply(_book);

        // Charts may show cells of sheets that come later.
        foreach (var (sheet, part) in _later)
        {
            ReadDrawing(sheet, part);
        }

        var about = zip.Xml("docProps/core.xml")?.Root;
        _book.Title = XlsxStyles.Child(about, "title")?.Value;
        _book.Author = XlsxStyles.Child(about, "creator")?.Value;

        string? Target(string type) => links.Values.FirstOrDefault(l => l.Type.EndsWith(type, StringComparison.Ordinal)).Target;
    }

    public static Workbook Read(string path, CancellationToken ct)
    {
        using var zip = new ZipGuard(path);
        try
        {
            var main = zip.Xml("_rels/.rels")?.Root?.Elements().FirstOrDefault(e => ((string?)e.Attribute("Type"))?.EndsWith("/officeDocument", StringComparison.Ordinal) == true)?.Attribute("Target")?.Value;
            var book = main is null ? "xl/workbook.xml" : ZipGuard.Resolve(string.Empty, main);
            if (zip.Xml(book)?.Root is not { } root)
            {
                throw new ConversionException("This Excel workbook is damaged: its list of sheets is missing.");
            }

            return new XlsxBook(zip, book, root, ct)._book;
        }
        catch (Exception ex) when (ex is XmlException or InvalidDataException or FormatException or OverflowException)
        {
            throw new ConversionException("This Excel workbook is damaged and can't be read.", ex);
        }
    }

    private Dictionary<string, (string Type, string Target, bool Outside)> Links(string part) =>
        (_zip.Xml(ZipGuard.Resolve(part, "_rels/" + part[(part.LastIndexOf('/') + 1)..] + ".rels"))?.Root?.Elements() ?? [])
            .Where(e => e.Attribute("Id") is not null && e.Attribute("Target") is not null)
            .GroupBy(e => e.Attribute("Id")!.Value)
            .ToDictionary(g => g.Key, g =>
            {
                var target = g.First().Attribute("Target")!.Value;
                var outside = (string?)g.First().Attribute("TargetMode") == "External";
                return ((string?)g.First().Attribute("Type") ?? string.Empty, outside ? target : ZipGuard.Resolve(part, target), outside);
            });

    private static string? LinkId(XElement? element, string name = "id") => element?.Attributes().FirstOrDefault(a => a.Name.LocalName == name && a.Name.Namespace != XNamespace.None)?.Value;

    private void ReadSheet(WorkSheet sheet, string part)
    {
        var links = Links(part);
        sheet.DefaultWidth = CellUnits.DefaultPoints(8, _book.Digit);
        sheet.DefaultHeight = CellUnits.LineHeight(_styles.Usual);
        using var xml = _zip.XmlReader(part);
        xml.MoveToContent();
        var more = xml.Read();
        while (more)
        {
            _ct.ThrowIfCancellationRequested();
            if (xml.NodeType != XmlNodeType.Element)
            {
                more = xml.Read();
                continue;
            }

            if (xml.LocalName == "sheetData")
            {
                ReadRows(sheet, xml);
                more = xml.Read();
            }
            else if (xml.LocalName is "sheetPr" or "sheetViews" or "sheetFormatPr" or "cols" or "mergeCells" or "conditionalFormatting" or "hyperlinks" or "printOptions" or "pageMargins" or "pageSetup" or "headerFooter" or "rowBreaks" or "colBreaks" or "drawing" or "tableParts")
            {
                Setting(sheet, (XElement)XNode.ReadFrom(xml), links);
                more = !xml.EOF;
            }
            else
            {
                xml.Skip();
                more = !xml.EOF;
            }
        }

        sheet.Tidy();
    }

    private void Setting(WorkSheet sheet, XElement e, Dictionary<string, (string Type, string Target, bool Outside)> links)
    {
        switch (e.Name.LocalName)
        {
            case "sheetPr":
                sheet.Tab = _styles.Color(XlsxStyles.Child(e, "tabColor"));
                sheet.Print = sheet.Print with { Fit = XlsxStyles.Flag(XlsxStyles.Child(e, "pageSetUpPr"), "fitToPage") == true };
                break;
            case "sheetViews":
                var view = e.Elements().FirstOrDefault();
                sheet.Gridlines = XlsxStyles.Flag(view, "showGridLines") ?? true;
                sheet.ShowZeros = XlsxStyles.Flag(view, "showZeros") ?? true;
                sheet.RightToLeft = XlsxStyles.Flag(view, "rightToLeft") ?? false;
                if (XlsxStyles.Child(view, "pane") is { } pane && (string?)pane.Attribute("state") is "frozen" or "frozenSplit")
                {
                    sheet.FrozenColumns = (int)Math.Clamp(XlsxStyles.Real(pane, "xSplit") ?? 0, 0, WorkSheet.MostColumns);
                    sheet.FrozenRows = (int)Math.Clamp(XlsxStyles.Real(pane, "ySplit") ?? 0, 0, WorkSheet.MostRows);
                }

                break;
            case "sheetFormatPr":
                sheet.DefaultWidth = XlsxStyles.Real(e, "defaultColWidth") is { } wide ? CellUnits.Points(wide, _book.Digit) : CellUnits.DefaultPoints(XlsxStyles.Int(e, "baseColWidth") ?? 8, _book.Digit);
                sheet.DefaultHeight = (float)Math.Clamp(XlsxStyles.Real(e, "defaultRowHeight") ?? sheet.DefaultHeight, 0, 409);
                sheet.FixedHeight = XlsxStyles.Flag(e, "customHeight") == true;
                sheet.RowsHidden = XlsxStyles.Flag(e, "zeroHeight") == true;
                break;
            case "cols":
                foreach (var c in e.Elements())
                {
                    if (XlsxStyles.Int(c, "min") is { } min and > 0 && XlsxStyles.Int(c, "max") is { } max)
                    {
                        sheet.Columns.Add(new ColumnRun(min - 1, max - 1, XlsxStyles.Real(c, "width") is { } width ? CellUnits.Points(width, _book.Digit) : null, XlsxStyles.Flag(c, "hidden") == true, Format((string?)c.Attribute("style"))));
                    }
                }

                break;
            case "mergeCells":
                sheet.Merges.AddRange(e.Elements().Select(m => CellUnits.Area((string?)m.Attribute("ref"))).OfType<CellArea>());
                break;
            case "conditionalFormatting":
                XlsxRules.Read(e, sheet, _styles);
                break;
            case "hyperlinks":
                foreach (var link in e.Elements())
                {
                    var place = (string?)link.Attribute("location");
                    var target = LinkId(link) is { } id && links.TryGetValue(id, out var outside) ? outside.Target + (place is null ? string.Empty : "#" + place) : place is null ? null : "#" + place;
                    if (target is not null && CellUnits.Area((string?)link.Attribute("ref")) is { } area)
                    {
                        sheet.Links.Add((area, target));
                    }
                }

                break;
            case "printOptions":
                sheet.Print = sheet.Print with
                {
                    CenterAcross = XlsxStyles.Flag(e, "horizontalCentered") == true,
                    CenterDown = XlsxStyles.Flag(e, "verticalCentered") == true,
                    Gridlines = XlsxStyles.Flag(e, "gridLines") == true,
                    Headings = XlsxStyles.Flag(e, "headings") == true,
                };
                break;
            case "pageMargins":
                sheet.Print = sheet.Print with { Left = Inches("left", 0.7), Right = Inches("right", 0.7), Top = Inches("top", 0.75), Bottom = Inches("bottom", 0.75), HeaderAt = Inches("header", 0.3), FooterAt = Inches("footer", 0.3) };
                break;
            case "pageSetup":
                sheet.Print = PageSetup(e, sheet.Print);
                break;
            case "headerFooter":
                sheet.Print = sheet.Print with
                {
                    EvenDiffers = XlsxStyles.Flag(e, "differentOddEven") == true,
                    FirstDiffers = XlsxStyles.Flag(e, "differentFirst") == true,
                    HeaderScales = XlsxStyles.Flag(e, "scaleWithDoc") ?? true,
                    Header = XlsxStyles.Child(e, "oddHeader")?.Value,
                    Footer = XlsxStyles.Child(e, "oddFooter")?.Value,
                    EvenHeader = XlsxStyles.Child(e, "evenHeader")?.Value,
                    EvenFooter = XlsxStyles.Child(e, "evenFooter")?.Value,
                    FirstHeader = XlsxStyles.Child(e, "firstHeader")?.Value,
                    FirstFooter = XlsxStyles.Child(e, "firstFooter")?.Value,
                };
                break;
            case "rowBreaks":
                sheet.Print = sheet.Print with { RowBreaks = [.. Breaks()] };
                break;
            case "colBreaks":
                sheet.Print = sheet.Print with { ColumnBreaks = [.. Breaks()] };
                break;
            case "drawing" when LinkId(e) is { } drawing && links.TryGetValue(drawing, out var part) && !part.Outside:
                _later.Add((sheet, part.Target));
                break;
            case "tableParts":
                foreach (var table in e.Elements())
                {
                    if (LinkId(table) is { } id && links.TryGetValue(id, out var where) && !where.Outside && _zip.Xml(where.Target)?.Root is { } root)
                    {
                        ReadTable(sheet, root);
                    }
                }

                break;
        }

        float Inches(string name, double usual) => (float)Math.Clamp((XlsxStyles.Real(e, name) ?? usual) * 72, 0, 2000);

        IEnumerable<int> Breaks() => e.Elements().Select(b => XlsxStyles.Int(b, "id") ?? 0).Where(b => b > 0).Take(100_000).Distinct().Order();
    }

    private static PrintSettings PageSetup(XElement e, PrintSettings print)
    {
        // A size this app doesn't know is written out in millimetres or inches by newer versions.
        var paper = PaperSizes.Get(XlsxStyles.Int(e, "paperSize") ?? 1);
        return print with
        {
            Width = paper?.Width ?? print.Width,
            Height = paper?.Height ?? print.Height,
            Landscape = (string?)e.Attribute("orientation") == "landscape",
            DirectionKnown = (string?)e.Attribute("orientation") is "landscape" or "portrait",
            Scale = Math.Clamp(XlsxStyles.Int(e, "scale") is { } scale and > 0 ? scale : 100, 10, 400) / 100f,
            FitWide = XlsxStyles.Int(e, "fitToWidth") ?? 1,
            FitTall = XlsxStyles.Int(e, "fitToHeight") ?? 1,
            OverFirst = (string?)e.Attribute("pageOrder") == "overThenDown",
            FirstPage = XlsxStyles.Flag(e, "useFirstPageNumber") == true ? XlsxStyles.Int(e, "firstPageNumber") : null,
        };
    }

    private int Format(string? number) => int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var at) && at < _formats.Count ? _formats[at] : 0;

    private void ReadRows(WorkSheet sheet, XmlReader xml)
    {
        if (xml.IsEmptyElement)
        {
            return;
        }

        var depth = xml.Depth;
        var masters = new Dictionary<string, (int Row, int Column, string Formula)>();
        SheetRow? row = null;
        var number = -1;
        while (xml.Read() && xml.Depth > depth)
        {
            if (xml.NodeType != XmlNodeType.Element)
            {
                continue;
            }

            if (xml.LocalName == "row")
            {
                _ct.ThrowIfCancellationRequested();
                number = int.TryParse(xml.GetAttribute("r"), NumberStyles.None, CultureInfo.InvariantCulture, out var r) && r is > 0 and <= WorkSheet.MostRows ? r - 1 : number + 1;
                if (number >= WorkSheet.MostRows)
                {
                    throw new ConversionException("This workbook has more rows than Excel allows, so it may be damaged.");
                }

                row = sheet.Row(number);
                if (float.TryParse(xml.GetAttribute("ht"), NumberStyles.Float, CultureInfo.InvariantCulture, out var height))
                {
                    row.Height = Math.Clamp(height, 0, 409.5f);
                }

                row.Hidden = xml.GetAttribute("hidden") is "1" or "true";
                row.Style = xml.GetAttribute("customFormat") is "1" or "true" ? Format(xml.GetAttribute("s")) : -1;
            }
            else if (xml.LocalName == "c" && row is not null)
            {
                var column = Column(xml.GetAttribute("r")) is var c and >= 0 ? c : row.Cells.Count == 0 ? 0 : row.Cells[^1].Column + 1;
                if (column >= WorkSheet.MostColumns)
                {
                    throw new ConversionException("This workbook has more columns than Excel allows, so it may be damaged.");
                }

                if (--_budget < 0)
                {
                    throw new ConversionException("This workbook has too many cells to convert at once.");
                }

                var type = xml.GetAttribute("t");
                var style = Format(xml.GetAttribute("s"));
                row.Set(Cell(xml, number, column, style, type, masters));
            }
        }
    }

    /// <summary>The cell the reader is at; it ends on the cell's end tag.</summary>
    private SheetCell Cell(XmlReader xml, int row, int column, int style, string? type, Dictionary<string, (int Row, int Column, string Formula)> masters)
    {
        string? value = null, formula = null;
        object? inline = null;
        if (!xml.IsEmptyElement)
        {
            var depth = xml.Depth;
            var more = xml.Read();
            while (more && xml.Depth > depth)
            {
                if (xml.NodeType != XmlNodeType.Element)
                {
                    more = xml.Read();
                }
                else if (xml.LocalName == "v")
                {
                    value = xml.ReadElementContentAsString();
                }
                else if (xml.LocalName == "is")
                {
                    inline = Words((XElement)XNode.ReadFrom(xml));
                }
                else if (xml.LocalName == "f")
                {
                    var (kind, group, area) = (xml.GetAttribute("t"), xml.GetAttribute("si"), xml.GetAttribute("ref"));
                    formula = xml.ReadElementContentAsString();
                    if (kind == "shared" && group is not null)
                    {
                        if (formula.Length > 0)
                        {
                            masters.TryAdd(group, (row, column, formula));
                        }
                        else if (masters.TryGetValue(group, out var master))
                        {
                            formula = FormulaText.Move(master.Formula, row - master.Row, column - master.Column);
                        }
                    }

                    if (kind == "array" && formula.Length > 0)
                    {
                        // One formula for many cells can't be kept in one of them.
                        formula = area is null || CellUnits.Area(area) is not { } all || (all.Row == all.LastRow && all.Column == all.LastColumn) ? "{" + formula + "}" : string.Empty;
                    }

                    // What-if tables have no formula that can be written down.
                    formula = kind == "dataTable" || formula.Length == 0 ? null : formula;
                }
                else
                {
                    xml.Skip();
                }
            }
        }

        if (type == "inlineStr")
        {
            inline ??= value ?? string.Empty;
            return inline is "" ? new SheetCell(column, style, Formula: formula) : new SheetCell(column, style, CellKind.Text, Content: inline, Formula: formula);
        }

        if (string.IsNullOrEmpty(value))
        {
            return new SheetCell(column, style, type == "str" && formula is not null ? CellKind.Text : CellKind.Empty, Formula: formula);
        }

        switch (type)
        {
            case "s":
                return int.TryParse(value, NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite, CultureInfo.InvariantCulture, out var at) && at >= 0 && at < _shared.Count
                    ? new SheetCell(column, style, _shared[at] is "" ? CellKind.Empty : CellKind.Text, Content: _shared[at], Formula: formula) : new SheetCell(column, style);
            case "str":
                return new SheetCell(column, style, CellKind.Text, Content: Unescape(value), Formula: formula);
            case "e":
                return new SheetCell(column, style, CellKind.Error, Content: value, Formula: formula);
            case "b":
                return new SheetCell(column, style, CellKind.Flag, value is "1" or "true" ? 1 : 0, Formula: formula);
            case "d" when DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var date):
                return new SheetCell(column, style, CellKind.Number, (date - new DateTime(1899, 12, 30)).TotalDays - (_book.From1904 ? 1462 : 0), Formula: formula);
            default:
                return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number)
                    ? new SheetCell(column, style, CellKind.Number, number, Formula: formula) : new SheetCell(column, style, CellKind.Text, Content: value, Formula: formula);
        }
    }

    private void Shared(string part)
    {
        if (!_zip.Has(part))
        {
            return;
        }

        using var xml = _zip.XmlReader(part);
        xml.MoveToContent();
        var more = xml.Read();
        while (more)
        {
            if (xml.NodeType == XmlNodeType.Element && xml.LocalName == "si")
            {
                if (_shared.Count % 1000 == 0)
                {
                    _ct.ThrowIfCancellationRequested();
                }

                _shared.Add(Words((XElement)XNode.ReadFrom(xml)));
                more = !xml.EOF;
            }
            else
            {
                more = xml.Read();
            }
        }
    }

    /// <returns>A string, or rich text when parts of it look different.</returns>
    private object Words(XElement holder)
    {
        var runs = holder.Elements().Where(e => e.Name.LocalName == "r").ToList();
        if (runs.Count == 0)
        {
            return Unescape(string.Concat(holder.Elements().Where(e => e.Name.LocalName == "t").Select(t => t.Value)));
        }

        var parts = new List<RichPart>();
        foreach (var run in runs)
        {
            var text = Unescape(string.Concat(run.Elements().Where(e => e.Name.LocalName == "t").Select(t => t.Value)));
            if (text.Length > 0)
            {
                parts.Add(new RichPart(text, XlsxStyles.Child(run, "rPr") is { } look ? _styles.Font(look, _styles.Usual with { Bold = false, Italic = false, Underline = false, Strike = false }) : null));
            }
        }

        return parts.TrueForAll(p => p.Look is null) ? string.Concat(parts.Select(p => p.Text)) : new RichText(parts);
    }

    /// <summary>Excel writes characters XML can't hold as _x000D_.</summary>
    private static string Unescape(string text) => (text.Contains("_x", StringComparison.Ordinal) ? XmlConvert.DecodeName(text) : text).Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    /// <summary>"BC12" is column 54.</summary>
    private static int Column(string? reference)
    {
        var column = 0;
        foreach (var c in reference ?? string.Empty)
        {
            if (c is < 'A' or > 'Z' || column > WorkSheet.MostColumns)
            {
                break;
            }

            column = (column * 26) + (c - 'A' + 1);
        }

        return column - 1;
    }

    private void ReadTable(WorkSheet sheet, XElement root)
    {
        if (CellUnits.Area((string?)root.Attribute("ref")) is not { } area)
        {
            return;
        }

        var info = XlsxStyles.Child(root, "tableStyleInfo");
        var table = new StyledTable(area, (string?)info?.Attribute("name"), (XlsxStyles.Int(root, "headerRowCount") ?? 1) > 0, (XlsxStyles.Int(root, "totalsRowCount") ?? 0) > 0,
            XlsxStyles.Flag(info, "showRowStripes") == true, XlsxStyles.Flag(info, "showColumnStripes") == true, XlsxStyles.Flag(info, "showFirstColumn") == true, XlsxStyles.Flag(info, "showLastColumn") == true)
        {
            Name = (string?)root.Attribute("displayName") ?? (string?)root.Attribute("name"),
            Columns = [.. XlsxStyles.Child(root, "tableColumns")?.Elements().Select(c => Unescape((string?)c.Attribute("name") ?? string.Empty)) ?? []],
        };
        sheet.Tables.Add(table);
        TableLooks.Apply(_book, sheet, table, _theme, _styles);
    }

    private void ReadChartSheet(WorkSheet sheet, string part)
    {
        var links = Links(part);
        sheet.Print = sheet.Print with { Landscape = true };
        foreach (var e in _zip.Xml(part)?.Root?.Elements() ?? [])
        {
            if (e.Name.LocalName is "pageMargins" or "pageSetup" or "headerFooter")
            {
                Setting(sheet, e, links);
            }
            else if (e.Name.LocalName == "drawing" && LinkId(e) is { } id && links.TryGetValue(id, out var drawing))
            {
                ReadDrawing(sheet, drawing.Target);
            }
        }

        // The chart fills the page.
        var (width, height) = sheet.Print.Landscape ? (sheet.Print.Height, sheet.Print.Width) : (sheet.Print.Width, sheet.Print.Height);
        for (var i = 0; i < sheet.Items.Count; i++)
        {
            sheet.Items[i] = sheet.Items[i] with { Anchor = new Anchor(-1, -1, 0, 0, Math.Max(50, width - sheet.Print.Left - sheet.Print.Right - 1), Math.Max(50, height - sheet.Print.Top - sheet.Print.Bottom - 1)) };
        }
    }

    private void ReadDrawing(WorkSheet sheet, string part)
    {
        if (_zip.Xml(part)?.Root is { } root)
        {
            var links = Links(part);
            XlsxDrawings.Read(root, sheet, _theme, id => links.TryGetValue(id, out var link) && !link.Outside && _zip.Has(link.Target) ? _zip.Bytes(link.Target) : null, id => links.TryGetValue(id, out var link) && !link.Outside ? _zip.Xml(link.Target)?.Root : null, formula => ChartCells.Find(_book, formula));
        }
    }
}

/// <summary>Print areas and repeated rows are kept as names.</summary>
internal static class PrintNames
{
    public const string Area = "_xlnm.Print_Area";
    public const string Titles = "_xlnm.Print_Titles";

    public static void Apply(Workbook book)
    {
        foreach (var name in book.Names.Where(n => n.Sheet is { } at && at < book.Sheets.Count))
        {
            var sheet = book.Sheets[name.Sheet!.Value];
            if (name.Name.Equals(Area, StringComparison.OrdinalIgnoreCase))
            {
                sheet.Print = sheet.Print with { Areas = [.. Areas(name.Formula)] };
            }
            else if (name.Name.Equals(Titles, StringComparison.OrdinalIgnoreCase))
            {
                foreach (var area in Areas(name.Formula))
                {
                    sheet.Print = area.Column == 0 && area.LastColumn >= 255 ? sheet.Print with { TitleRows = (area.Row, area.LastRow) }
                        : area.Row == 0 && area.LastRow >= 65535 ? sheet.Print with { TitleColumns = (area.Column, area.LastColumn) } : sheet.Print;
                }
            }
        }
    }

    /// <summary>'My sheet'!$A$1:$F$20,'My sheet'!$H$1:$J$4</summary>
    public static IEnumerable<CellArea> Areas(string formula)
    {
        var part = new StringBuilder();
        var quoted = false;
        foreach (var c in formula + ",")
        {
            quoted ^= c == '\'';
            if (c != ',' || quoted)
            {
                part.Append(c);
                continue;
            }

            var text = part.ToString();
            part.Clear();
            if (CellUnits.Area(text.AsSpan(text.LastIndexOf('!') + 1)) is { } area)
            {
                yield return area;
            }
        }
    }
}
