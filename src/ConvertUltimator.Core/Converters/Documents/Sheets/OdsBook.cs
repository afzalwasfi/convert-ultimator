using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Office;
using static ConvertUltimator.Core.Converters.Documents.Sheets.OdsStyles;

namespace ConvertUltimator.Core.Converters.Documents.Sheets;

/// <summary>Reads an OpenDocument spreadsheet with all that can be seen of it. Formulas keep the result that was stored.</summary>
internal sealed class OdsBook
{
    private const long MostCells = 20_000_000;

    /// <summary>Empty cells and rows are repeated up to the end of the sheet; more than this many mean the rest of it.</summary>
    private const int Rest = 1000;

    private readonly ZipGuard _zip;
    private readonly CancellationToken _ct;
    private readonly Workbook _book = new();
    private readonly OdsStyles _styles = new();
    private readonly Dictionary<string, int> _cells = [];
    private readonly Dictionary<string, List<CellArea>> _mapped = [];
    private readonly List<(WorkSheet Sheet, XElement Shape, int Row, int Column)> _later = [];
    private long _budget = MostCells;

    private OdsBook(ZipGuard zip, CancellationToken ct)
    {
        _zip = zip;
        _ct = ct;
        _styles.Add(zip.Xml("styles.xml")?.Root);
        using (var xml = zip.XmlReader("content.xml"))
        {
            xml.MoveToContent();
            var more = xml.Read();
            while (more)
            {
                if (xml.NodeType == XmlNodeType.Element && xml.LocalName is "font-face-decls" or "automatic-styles")
                {
                    _styles.Add(new XElement("root", XNode.ReadFrom(xml)));
                    more = !xml.EOF;
                }
                else if (xml.NodeType == XmlNodeType.Element && xml.LocalName == "spreadsheet")
                {
                    Start();
                    Body(xml);
                    break;
                }
                else
                {
                    // The body and whatever else has to be gone into.
                    more = xml.Read();
                }
            }
        }

        if (_book.Sheets.Count == 0)
        {
            throw new ConversionException("This file has no sheets in it, so it is not a spreadsheet or it is damaged.");
        }

        View(zip.Xml("settings.xml")?.Root);
        PrintNames.Apply(_book);
        foreach (var (sheet, shape, row, column) in _later)
        {
            OdsDrawings.Read(shape, sheet, row, column, _styles, _zip, _book);
        }

        foreach (var sheet in _book.Sheets)
        {
            var layers = sheet.Items.OrderBy(i => i.Layer).ToList();
            sheet.Items.Clear();
            sheet.Items.AddRange(layers);
        }

        var about = zip.Xml("meta.xml")?.Root?.Elements().FirstOrDefault();
        _book.Title = Child(about, "title")?.Value;
        _book.Author = Child(about, "creator")?.Value ?? Child(about, "initial-creator")?.Value;
    }

    public static Workbook Read(string path, CancellationToken ct)
    {
        using var zip = new ZipGuard(path);
        try
        {
            if (!zip.Has("content.xml"))
            {
                throw new ConversionException("This file is not a spreadsheet, or it is damaged.");
            }

            if (zip.Xml("META-INF/manifest.xml")?.Descendants().Any(e => e.Name.LocalName == "encryption-data") == true)
            {
                throw new ConversionException(PasswordCheck.Message);
            }

            return new OdsBook(zip, ct)._book;
        }
        catch (Exception ex) when (ex is XmlException or InvalidDataException or FormatException or OverflowException)
        {
            throw new ConversionException("This spreadsheet is damaged and can't be read.", ex);
        }
    }

    private void Start()
    {
        var usual = _styles.Cell(_styles.Look("table-cell", "Default"));
        _book.Digit = CellUnits.Digit(usual.Font);
        _book.Usual(usual);
    }

    private int Style(string? name)
    {
        if (name is null)
        {
            return 0;
        }

        if (!_cells.TryGetValue(name, out var at))
        {
            _cells[name] = at = _book.Style(_styles.Cell(_styles.Look("table-cell", name)));
        }

        return at;
    }

    private void Body(XmlReader xml)
    {
        var depth = xml.Depth;
        var more = xml.Read();
        while (more && xml.Depth > depth)
        {
            if (xml.NodeType != XmlNodeType.Element)
            {
                more = xml.Read();
            }
            else if (xml.LocalName == "table")
            {
                Table(xml);
                more = xml.Read();
            }
            else if (xml.LocalName is "named-expressions")
            {
                Names((XElement)XNode.ReadFrom(xml), null);
                more = !xml.EOF;
            }
            else
            {
                xml.Skip();
                more = !xml.EOF;
            }
        }
    }

    private void Names(XElement holder, int? sheet)
    {
        foreach (var name in holder.Elements())
        {
            var called = Get(name, "name");
            var formula = name.Name.LocalName == "named-range" ? OpenFormula.Place(Get(name, "cell-range-address") ?? string.Empty) : OpenFormula.ToExcel("=" + (Get(name, "expression") ?? string.Empty).Split('=').Last());
            if (called is not null && formula is not null && !called.StartsWith('_'))
            {
                _book.Names.Add(new DefinedName(called, formula, sheet, false));
            }
        }
    }

    private static string? At(XmlReader xml, string name)
    {
        string? found = null;
        if (xml.MoveToFirstAttribute())
        {
            do
            {
                if (xml.LocalName == name && xml.Prefix != "xmlns")
                {
                    found = xml.Value;
                    break;
                }
            }
            while (xml.MoveToNextAttribute());
            xml.MoveToElement();
        }

        return found;
    }

    private void Table(XmlReader xml)
    {
        var sheet = new WorkSheet(At(xml, "name") ?? "Sheet" + (_book.Sheets.Count + 1).ToString(CultureInfo.InvariantCulture));
        var style = At(xml, "style-name");
        var ranges = At(xml, "print-ranges");
        _book.Sheets.Add(sheet);
        var look = _styles.Look("table", style);
        sheet.Hidden = look["own/display"] == "false";
        sheet.RightToLeft = look["own/writing-mode"] == "rl-tb";
        sheet.Tab = Color(look["own/tab-color"]);
        sheet.DefaultWidth = 64;
        sheet.DefaultHeight = CellUnits.LineHeight(_book.StyleAt(0).Font);
        sheet.Print = OdsPages.Read(_styles, _styles.Master(style), sheet.Print) with
        {
            Areas = [.. OpenFormula.Split(ranges).Select(OpenFormula.Area).Where(a => a is not null).Select(a => a!.Value.Area)],
        };
        if (xml.IsEmptyElement)
        {
            return;
        }

        var state = new State(sheet);
        _mapped.Clear();
        var depth = xml.Depth;
        var more = xml.Read();
        while (more && xml.Depth > depth)
        {
            _ct.ThrowIfCancellationRequested();
            if (xml.NodeType == XmlNodeType.EndElement)
            {
                if (xml.LocalName == "table-header-rows" && state.Row > state.HeaderRow)
                {
                    sheet.Print = sheet.Print with { TitleRows = (state.HeaderRow, state.Row - 1) };
                }
                else if (xml.LocalName == "table-header-columns" && state.Column > state.HeaderColumn)
                {
                    sheet.Print = sheet.Print with { TitleColumns = (state.HeaderColumn, state.Column - 1) };
                }

                more = xml.Read();
                continue;
            }

            if (xml.NodeType != XmlNodeType.Element)
            {
                more = xml.Read();
                continue;
            }

            switch (xml.LocalName)
            {
                case "table-row":
                    Row(xml, state);
                    more = xml.Read();
                    break;
                case "table-column":
                    Column(xml, state);
                    more = xml.Read();
                    break;
                case "table-header-rows":
                    state.HeaderRow = state.Row;
                    more = xml.Read();
                    break;
                case "table-header-columns":
                    state.HeaderColumn = state.Column;
                    more = xml.Read();
                    break;
                case "table-rows" or "table-columns" or "table-row-group" or "table-column-group":
                    more = xml.Read();
                    break;
                case "shapes":
                    foreach (var shape in ((XElement)XNode.ReadFrom(xml)).Elements())
                    {
                        _later.Add((sheet, shape, -1, -1));
                    }

                    more = !xml.EOF;
                    break;
                case "named-expressions":
                    Names((XElement)XNode.ReadFrom(xml), _book.Sheets.Count - 1);
                    more = !xml.EOF;
                    break;
                case "conditional-formats":
                    OdsRules.Read((XElement)XNode.ReadFrom(xml), sheet, _styles);
                    more = !xml.EOF;
                    break;
                default:
                    xml.Skip();
                    more = !xml.EOF;
                    break;
            }
        }

        sheet.Print = sheet.Print with { RowBreaks = [.. state.RowBreaks], ColumnBreaks = [.. state.ColumnBreaks] };
        if (sheet.Rules.Count == 0)
        {
            // Other programs than LibreOffice write rules into the styles.
            foreach (var (name, areas) in _mapped)
            {
                OdsRules.Read(_styles.Conditions(name), areas, sheet, _styles);
            }
        }

        sheet.Tidy();
    }

    private sealed class State(WorkSheet sheet)
    {
        public WorkSheet Sheet => sheet;

        public int Row { get; set; }

        public int Column { get; set; }

        public int HeaderRow { get; set; }

        public int HeaderColumn { get; set; }

        public List<int> RowBreaks { get; } = [];

        public List<int> ColumnBreaks { get; } = [];
    }

    private static int Times(string? text, int most) => Math.Clamp(Whole(text, 1), 1, Math.Max(1, most));

    private void Column(XmlReader xml, State state)
    {
        var times = Times(At(xml, "number-columns-repeated"), WorkSheet.MostColumns - state.Column);
        if (state.Column < WorkSheet.MostColumns)
        {
            var look = _styles.Look("table-column", At(xml, "style-name"));
            var cell = At(xml, "default-cell-style-name");
            state.Sheet.Columns.Add(new ColumnRun(state.Column, state.Column + times - 1, look.Points("own/column-width") is { } width ? Math.Clamp(width, 0, 2000) : null, At(xml, "visibility") is "collapse" or "filter", Style(cell)));
            if (look["own/break-before"] == "page" && state.Column > 0)
            {
                state.ColumnBreaks.Add(state.Column);
            }

            state.Column += times;
        }

        if (!xml.IsEmptyElement)
        {
            var depth = xml.Depth;
            while (xml.Read() && xml.Depth > depth)
            {
            }
        }
    }

    private void Row(XmlReader xml, State state)
    {
        var sheet = state.Sheet;
        var times = Times(At(xml, "number-rows-repeated"), WorkSheet.MostRows - state.Row);
        var look = _styles.Look("table-row", At(xml, "style-name"));
        var height = look.Points("own/row-height");
        var hidden = At(xml, "visibility") is "collapse" or "filter";
        var usual = At(xml, "default-cell-style-name");
        if (state.Row >= WorkSheet.MostRows)
        {
            throw new ConversionException("This spreadsheet has more rows than are allowed, so it may be damaged.");
        }

        if (look["own/break-before"] == "page" && state.Row > 0)
        {
            state.RowBreaks.Add(state.Row);
        }

        var row = new SheetRow(state.Row) { Height = height is { } tall ? Math.Clamp(tall, 0, 2000) : null, Hidden = hidden, Style = usual is null ? -1 : Style(usual) };
        if (!xml.IsEmptyElement)
        {
            var depth = xml.Depth;
            var column = 0;
            var more = xml.Read();
            while (more && xml.Depth > depth)
            {
                if (xml.NodeType == XmlNodeType.Element && xml.LocalName is "table-cell" or "covered-table-cell")
                {
                    column = Cells(xml, sheet, row, column);
                    more = xml.Read();
                }
                else
                {
                    more = xml.Read();
                }
            }
        }

        var plain = row.Cells.Count == 0 && row.Style <= 0;
        if (times > Rest && row.Cells.TrueForAll(c => c.Kind == CellKind.Empty))
        {
            // The rest of the sheet, which only matters when it is hidden.
            sheet.RowsHidden |= hidden && state.Row + times >= WorkSheet.MostRows - 1;
        }
        else if (!plain || hidden || height is not null)
        {
            for (var i = 0; i < times; i++)
            {
                var made = i == 0 ? row : new SheetRow(state.Row + i) { Height = row.Height, Hidden = row.Hidden, Style = row.Style };
                if (i > 0)
                {
                    Spend(row.Cells.Count);
                    made.Cells.AddRange(row.Cells);
                }

                sheet.Rows.Add(made);
            }
        }

        state.Row += times;
    }

    private void Spend(int cells)
    {
        _budget -= cells;
        if (_budget < 0)
        {
            throw new ConversionException("This spreadsheet has too many cells to convert at once.");
        }
    }

    /// <returns>The next free column.</returns>
    private int Cells(XmlReader xml, WorkSheet sheet, SheetRow row, int column)
    {
        var covered = xml.LocalName == "covered-table-cell";
        var times = Times(At(xml, "number-columns-repeated"), WorkSheet.MostColumns - column);
        if (column >= WorkSheet.MostColumns)
        {
            xml.Skip();
            return column;
        }

        string? name = At(xml, "style-name"), formula = At(xml, "formula"), value = null, date = null, time = null, flag = null, words = null, kind = null;
        int wide = 1, tall = 1;
        int listed = 0;
        var error = false;
        if (xml.MoveToFirstAttribute())
        {
            do
            {
                switch (xml.LocalName)
                {
                    case "value-type":
                        error |= xml.Value == "error";
                        kind = xml.Value == "error" ? kind : kind ?? xml.Value;
                        break;
                    case "value": value = xml.Value; break;
                    case "date-value": date = xml.Value; break;
                    case "time-value": time = xml.Value; break;
                    case "boolean-value": flag = xml.Value; break;
                    case "string-value": words = xml.Value; break;
                    case "number-matrix-columns-spanned" or "number-matrix-rows-spanned": listed = Math.Max(listed, Whole(xml.Value, 1)); break;
                    case "number-columns-spanned": wide = Math.Clamp(Whole(xml.Value, 1), 1, WorkSheet.MostColumns - column); break;
                    case "number-rows-spanned": tall = Math.Clamp(Whole(xml.Value, 1), 1, WorkSheet.MostRows - row.Index); break;
                }
            }
            while (xml.MoveToNextAttribute());
            xml.MoveToElement();
        }

        // Without a style of its own a cell looks like its row or column says.
        var style = name is not null ? Style(name) : row.Style >= 0 ? row.Style : sheet.Column(column)?.Style ?? 0;
        object? shown = null;
        if (!xml.IsEmptyElement)
        {
            shown = Content(xml, sheet, row.Index, column, style);
        }

        if (wide > 1 || tall > 1)
        {
            sheet.Merges.Add(new CellArea(row.Index, column, row.Index + tall - 1, column + wide - 1));
        }

        if (covered)
        {
            shown = null;
            kind = null;
            formula = null;
        }

        var cell = new SheetCell(column, style, Formula: formula is null || listed > 1 ? null : OpenFormula.ToExcel(formula) is { } own ? listed == 1 ? "{" + own + "}" : own : null);
        cell = (error ? "error" : kind) switch
        {
            "float" or "percentage" or "currency" when Real(value) is { } number => cell with { Kind = CellKind.Number, Number = number },
            "date" when Day(date) is { } day => cell with { Kind = CellKind.Number, Number = day },
            "time" when Hours(time) is { } hours => cell with { Kind = CellKind.Number, Number = hours },
            "boolean" => cell with { Kind = CellKind.Flag, Number = flag == "true" ? 1 : 0 },
            "error" => cell with { Kind = CellKind.Error, Content = Plain(shown) is { Length: > 0 } text ? text.StartsWith("Err:", StringComparison.Ordinal) ? "#VALUE!" : text : "#VALUE!" },
            _ => (shown is null or "" ? words : shown) is { } text && text is not "" ? cell with { Kind = CellKind.Text, Content = text } : cell with { Kind = formula is null ? CellKind.Empty : CellKind.Text },
        };

        if (name is not null && _styles.Conditions(name).Any())
        {
            var areas = _mapped.TryGetValue(name, out var list) ? list : _mapped[name] = [];
            if (areas.Count > 0 && areas[^1] is var last && last.Column == column && last.LastColumn == column + times - 1 && last.LastRow == row.Index - 1)
            {
                areas[^1] = last with { LastRow = row.Index };
            }
            else if (areas.Count < 10_000)
            {
                areas.Add(new CellArea(row.Index, column, row.Index, column + times - 1));
            }
        }

        if (cell.Kind == CellKind.Empty && cell.Formula is null)
        {
            if (name is null || (style == 0 && (sheet.Column(column)?.Style ?? 0) == 0 && row.Style <= 0))
            {
                return column + times;
            }

            if (times > Rest)
            {
                // The rest of the row. Only a colour or lines would show.
                if (_book.StyleAt(style).Shows && row.Cells.Count == 0)
                {
                    row.Style = style;
                }

                return column + times;
            }
        }

        Spend(times);
        for (var i = 0; i < times; i++)
        {
            row.Set(cell with { Column = column + i });
        }

        return column + times;
    }

    private static string Plain(object? content) => content as string ?? (content as RichText)?.Text ?? string.Empty;

    /// <summary>The text of a cell, and notes, pictures and links in it. Ends on its end tag.</summary>
    private object? Content(XmlReader xml, WorkSheet sheet, int row, int column, int style)
    {
        var parts = new List<RichPart>();
        var paragraphs = 0;
        var depth = xml.Depth;
        var more = xml.Read();
        while (more && xml.Depth > depth)
        {
            if (xml.NodeType != XmlNodeType.Element)
            {
                more = xml.Read();
                continue;
            }

            if (xml.LocalName is "p" or "h")
            {
                if (paragraphs++ > 0)
                {
                    parts.Add(new RichPart("\n", null));
                }

                Words((XElement)XNode.ReadFrom(xml), parts, null, _book.StyleAt(style).Font, sheet, row, column, 0);
            }
            else if (xml.LocalName is "annotation" or "detective" or "table")
            {
                xml.Skip();
            }
            else
            {
                _later.Add((sheet, (XElement)XNode.ReadFrom(xml), row, column));
            }

            more = !xml.EOF;
        }

        return parts.TrueForAll(p => p.Look is null) ? string.Concat(parts.Select(p => p.Text)) : new RichText(parts);
    }

    private void Words(XElement holder, List<RichPart> parts, Look? look, Look usual, WorkSheet sheet, int row, int column, int depth)
    {
        foreach (var node in holder.Nodes())
        {
            if (node is XText text)
            {
                parts.Add(new RichPart(text.Value, look));
            }
            else if (node is XElement e && depth < 20)
            {
                switch (e.Name.LocalName)
                {
                    case "s":
                        parts.Add(new RichPart(new string(' ', Math.Clamp(Whole(Get(e, "c"), 1), 1, 1000)), look));
                        break;
                    case "tab":
                        parts.Add(new RichPart("\t", look));
                        break;
                    case "line-break":
                        parts.Add(new RichPart("\n", look));
                        break;
                    case "span":
                        Words(e, parts, Get(e, "style-name") is { } name ? _styles.Font(_styles.Look("text", name), look ?? usual) is var made && made != usual ? made : null : look, usual, sheet, row, column, depth + 1);
                        break;
                    case "a":
                        if (Get(e, "href") is { Length: > 0 } target)
                        {
                            target = target.StartsWith('#') && target.LastIndexOf('.') is var dot and > 0 && CellUnits.Area(target.AsSpan(dot + 1)) is not null ? target[..dot] + "!" + target[(dot + 1)..] : target;
                            sheet.Links.Add((new CellArea(row, column, row, column), target));
                        }

                        Words(e, parts, look, usual, sheet, row, column, depth + 1);
                        break;
                    case "annotation" or "note":
                        break;
                    default:
                        Words(e, parts, look, usual, sheet, row, column, depth + 1);
                        break;
                }
            }
        }
    }

    private static double? Day(string? date) => DateTime.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? (day - new DateTime(1899, 12, 30)).TotalDays is var days && days < 61 ? days - 1 : days : null;

    /// <summary>"PT12H30M05.5S" as a part of a day.</summary>
    private static double? Hours(string? time)
    {
        if (time is null || !time.Contains('T'))
        {
            return null;
        }

        var (total, from) = (0d, time.IndexOf('T') + 1);
        for (var i = from; i < time.Length; i++)
        {
            if (char.IsAsciiLetter(time[i]))
            {
                if (Real(time[from..i].Replace(',', '.')) is not { } number)
                {
                    return null;
                }

                total += number * (time[i] switch { 'H' => 3600, 'M' => 60, _ => 1 });
                from = i + 1;
            }
        }

        return (time.StartsWith('-') ? -total : total) / 86400;
    }

    /// <summary>Frozen panes and grid lines are among the settings of the window.</summary>
    private void View(XElement? settings)
    {
        foreach (var tables in settings?.Descendants().Where(e => Get(e, "name") == "Tables").Take(5) ?? [])
        {
            foreach (var entry in tables.Elements().Take(10_000))
            {
                if (_book.Sheets.Find(s => s.Name == Get(entry, "name")) is not { } sheet)
                {
                    continue;
                }

                var all = entry.Elements().Where(e => Get(e, "name") is not null).GroupBy(e => Get(e, "name")!).ToDictionary(g => g.Key, g => g.First().Value);
                if (all.GetValueOrDefault("HorizontalSplitMode") == "2")
                {
                    sheet.FrozenColumns = Math.Clamp(Whole(all.GetValueOrDefault("HorizontalSplitPosition"), 0), 0, WorkSheet.MostColumns);
                }

                if (all.GetValueOrDefault("VerticalSplitMode") == "2")
                {
                    sheet.FrozenRows = Math.Clamp(Whole(all.GetValueOrDefault("VerticalSplitPosition"), 0), 0, WorkSheet.MostRows);
                }

                sheet.Gridlines = all.GetValueOrDefault("ShowGrid") != "false";
                sheet.ShowZeros = all.GetValueOrDefault("ShowZeroValues") != "false";
            }
        }
    }
}
