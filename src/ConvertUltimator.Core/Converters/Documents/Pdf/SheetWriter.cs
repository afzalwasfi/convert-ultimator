using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;

namespace ConvertUltimator.Core.Converters.Documents.Pdf;

/// <summary>Writes the tables of a PDF as a workbook with a sheet for each, or as CSV files.</summary>
internal static partial class SheetWriter
{
    [GeneratedRegex(@"^-?(0|[1-9]\d{0,2}(,\d{3})+|[1-9]\d{0,14})(\.\d{1,10})?%?$")]
    private static partial Regex Number();

    public static List<string> WriteCsv(IReadOnlyList<Table> tables, string output, string folder, CancellationToken ct)
    {
        var paths = new List<string>();
        for (var t = 0; t < tables.Count; t++)
        {
            ct.ThrowIfCancellationRequested();
            var path = tables.Count == 1 ? output : Path.Combine(folder, $"{t + 1:D5}.csv");

            // The mark at the start makes Excel read the letters correctly.
            using var file = new StreamWriter(path, false, new UTF8Encoding(true)) { NewLine = "\r\n" };
            foreach (var row in tables[t].Rows)
            {
                var cells = new string[tables[t].Widths.Count];
                Array.Fill(cells, string.Empty);
                foreach (var cell in row.Cells)
                {
                    cells[cell.Column] = cell.Text;
                }

                file.WriteLine(string.Join(',', cells.Select(c => c.AsSpan().ContainsAny("\",\n\r") ? '"' + c.Replace("\"", "\"\"", StringComparison.Ordinal) + '"' : c)));
            }

            paths.Add(path);
        }

        return paths;
    }

    public static void WriteXlsx(IReadOnlyList<Table> tables, string path, CancellationToken ct)
    {
        using var file = SpreadsheetDocument.Create(path, SpreadsheetDocumentType.Workbook);
        var book = file.AddWorkbookPart();
        book.Workbook = new Workbook();
        book.AddNewPart<WorkbookStylesPart>().Stylesheet = Styles();
        var sheets = book.Workbook.AppendChild(new DocumentFormat.OpenXml.Spreadsheet.Sheets());
        for (var t = 0; t < tables.Count; t++)
        {
            ct.ThrowIfCancellationRequested();
            var part = book.AddNewPart<WorksheetPart>();
            part.Worksheet = SheetOf(tables[t]);
            sheets.AppendChild(new Sheet { Id = book.GetIdOfPart(part), SheetId = (uint)(t + 1), Name = $"Table {t + 1}" });
        }
    }

    private static Stylesheet Styles()
    {
        // Whole and broken numbers with and without thousands, percentages; each plain and bold.
        var formats = new CellFormats();
        foreach (var number in new uint[] { 0, 3, 4, 10, 2 })
        {
            foreach (var font in new uint[] { 0, 1 })
            {
                formats.AppendChild(new CellFormat { NumberFormatId = number, FontId = font, FillId = 0, BorderId = 0, FormatId = 0, ApplyNumberFormat = number > 0, ApplyFont = font > 0, ApplyAlignment = true, Alignment = new Alignment { WrapText = number == 0, Vertical = VerticalAlignmentValues.Top } });
            }
        }

        static Font Letters(bool bold)
        {
            var font = new Font();
            if (bold)
            {
                font.AppendChild(new Bold());
            }

            font.AppendChild(new FontSize { Val = 11 });
            font.AppendChild(new FontName { Val = "Calibri" });
            return font;
        }

        return new Stylesheet(
            new Fonts(Letters(false), Letters(true)),
            new Fills(new Fill(new PatternFill { PatternType = PatternValues.None }), new Fill(new PatternFill { PatternType = PatternValues.Gray125 })),
            new Borders(new Border(new LeftBorder(), new RightBorder(), new TopBorder(), new BottomBorder(), new DiagonalBorder())),
            new CellStyleFormats(new CellFormat { NumberFormatId = 0, FontId = 0, FillId = 0, BorderId = 0 }),
            formats,
            new CellStyles(new CellStyle { Name = "Normal", FormatId = 0, BuiltinId = 0 }));
    }

    private static Worksheet SheetOf(Table table)
    {
        var data = new SheetData();
        var merges = new MergeCells();
        var longest = new int[table.Widths.Count];
        for (var r = 0; r < table.Rows.Count; r++)
        {
            var row = new Row { RowIndex = (uint)(r + 1) };
            foreach (var cell in table.Rows[r].Cells)
            {
                var text = cell.Text;
                if (text.Length == 0)
                {
                    continue;
                }

                if (cell.ColumnSpan == 1)
                {
                    longest[cell.Column] = Math.Max(longest[cell.Column], text.Split('\n').Max(l => l.Length));
                }

                var bold = cell.Content.TrueForAll(p => p.IsBold) ? 1u : 0;
                var made = new Cell { CellReference = Name(cell.Column, r) };
                if (ToNumber(text) is var (value, format))
                {
                    made.CellValue = new CellValue(value.ToString("R", CultureInfo.InvariantCulture));
                    made.StyleIndex = (format * 2) + bold;
                }
                else
                {
                    made.DataType = CellValues.InlineString;
                    made.InlineString = new InlineString(new Text(text.Length > 32_767 ? text[..32_767] : text) { Space = SpaceProcessingModeValues.Preserve });
                    made.StyleIndex = bold;
                }

                row.AppendChild(made);
            }

            foreach (var cell in table.Rows[r].Cells.Where(c => c.RowSpan > 0 && (c.RowSpan > 1 || c.ColumnSpan > 1)))
            {
                merges.AppendChild(new MergeCell { Reference = $"{Name(cell.Column, r)}:{Name(cell.Column + cell.ColumnSpan - 1, Math.Min(table.Rows.Count, r + cell.RowSpan) - 1)}" });
            }

            data.AppendChild(row);
        }

        var view = new SheetView { WorkbookViewId = 0, RightToLeft = table.Rtl ? true : null };
        if (table.HeaderRows > 0)
        {
            view.AppendChild(new Pane { VerticalSplit = table.HeaderRows, TopLeftCell = Name(0, table.HeaderRows), ActivePane = PaneValues.BottomLeft, State = PaneStateValues.Frozen });
        }

        var sheet = new Worksheet(
            new SheetViews(view),
            new Columns(longest.Select((n, i) => new Column { Min = (uint)(i + 1), Max = (uint)(i + 1), Width = Math.Clamp(n + 3, 6, 60), CustomWidth = true })),
            data);
        if (merges.HasChildren)
        {
            sheet.AppendChild(merges);
        }

        return sheet;
    }

    private static string Name(int column, int row)
    {
        var letters = string.Empty;
        for (var c = column + 1; c > 0; c = (c - 1) / 26)
        {
            letters = (char)('A' + ((c - 1) % 26)) + letters;
        }

        return letters + (row + 1).ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Numbers become numbers; "007" and phone numbers stay text.</summary>
    internal static (double Value, uint Format)? ToNumber(string text)
    {
        var clean = text.Trim().Replace('\u2212', '-');
        if (clean.Length > 24 || !Number().IsMatch(clean))
        {
            return null;
        }

        var percent = clean[^1] == '%';
        if (!double.TryParse(clean.TrimEnd('%'), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var value) || clean.Count(char.IsAsciiDigit) > 15)
        {
            return null;
        }

        var point = clean.Contains('.', StringComparison.Ordinal);
        return percent ? (value / 100, 3) : clean.Contains(',', StringComparison.Ordinal) ? (value, point ? 2u : 1) : (value, clean.Length > 3 && clean[^3] == '.' ? 4u : 0);
    }
}
