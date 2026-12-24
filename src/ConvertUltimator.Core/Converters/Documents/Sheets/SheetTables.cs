using System.Globalization;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Tables;
using ConvertUltimator.Core.Converters.Documents.TextFiles;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Sheets;

/// <summary>Between workbooks with looks and plain tables of text.</summary>
internal static class SheetTables
{
    private const long MostCells = 30_000_000;

    /// <summary>How many rows are looked at to find out how wide the columns are.</summary>
    private const int Looked = 3000;

    private const float Size = 9;
    private const float Room = 10;
    private const float Widest = 260;
    private const float Narrowest = 60;

    private static readonly CellLine Thin = new(LineKind.Thin, new SKColor(0xD0, 0xD4, 0xDA));

    /// <summary>What the cells say, for CSV, web pages and Markdown. Written like the ones from <see cref="XlsxReader"/>.</summary>
    public static List<Sheet> Read(Workbook book, CancellationToken ct)
    {
        var formats = book.Styles.ConvertAll(s => ShownNumber.Of(s.Format));
        var sheets = new List<Sheet>();
        var budget = MostCells;
        foreach (var sheet in book.Sheets)
        {
            var rows = new List<string[]>();
            var guarded = new HashSet<(int, int)>();
            foreach (var row in sheet.Rows)
            {
                ct.ThrowIfCancellationRequested();
                var last = row.Cells.FindLastIndex(c => c.Kind is not CellKind.Empty && !(c.Kind == CellKind.Text && c.Text.Length == 0));
                if (last < 0)
                {
                    continue;
                }

                var cells = new string[row.Cells[last].Column + 1];
                budget -= cells.Length;
                if (budget < 0)
                {
                    throw new ConversionException("This workbook has too many cells to convert at once.");
                }

                Array.Fill(cells, string.Empty);
                foreach (var cell in row.Cells.Take(last + 1))
                {
                    var text = cell.Kind switch
                    {
                        CellKind.Number => formats[cell.Style < formats.Count ? cell.Style : 0].Show(cell.Number, book.From1904),
                        CellKind.Flag => cell.Number != 0 ? "TRUE" : "FALSE",
                        CellKind.Empty => string.Empty,
                        _ => cell.Text,
                    };
                    cells[cell.Column] = text;
                    if (cell.Kind == CellKind.Text && DelimitedText.IsRisky(text))
                    {
                        guarded.Add((row.Index, cell.Column));
                    }
                }

                while (rows.Count < row.Index)
                {
                    rows.Add([]);
                }

                rows.Add(cells);
            }

            sheets.Add(new Sheet(sheet.Name, rows, guarded));
        }

        // Empty sheets come with every new workbook.
        var used = sheets.Where(s => s.Rows.Count > 0).ToList();
        return used.Count > 0 ? used : [.. sheets.Take(1)];
    }

    /// <summary>A CSV or TSV file as a table on pages: the first row on top of every page, thin lines, and numbers on the right.</summary>
    public static void WritePdf(string path, bool tabs, string output, string name, IProgress<double>? progress, CancellationToken ct)
    {
        var text = TextFile.Read(path);
        var rows = new List<string[]>();
        foreach (var row in DelimitedText.Rows(text, DelimitedText.Detect(text, tabs)))
        {
            ct.ThrowIfCancellationRequested();
            rows.Add(row);
        }

        SheetPrinter.WritePdf(Table(rows, name, ct), output, name, progress, ct);
    }

    /// <summary>A workbook that prints the rows as a clean table.</summary>
    public static Workbook Table(IReadOnlyList<string[]> rows, string name, CancellationToken ct)
    {
        var columns = rows.Count == 0 ? 0 : rows.Max(r => r.Length);
        if (columns == 0 || rows.All(r => r.All(string.IsNullOrWhiteSpace)))
        {
            throw new ConversionException("There is nothing in this table.");
        }

        if (columns > WorkSheet.MostColumns || rows.Count > WorkSheet.MostRows)
        {
            throw new ConversionException("This table is too large to be put on pages.");
        }

        var look = new Look { Size = Size, Color = new SKColor(0x1F, 0x24, 0x2B) };
        var plain = new CellStyle { Font = look, Upright = Upright.Top, Across = Across.Left, Wrap = true, Left = Thin, Right = Thin, Top = Thin, Bottom = Thin };
        var book = new Workbook { Title = name };
        book.Usual(plain);
        book.Digit = CellUnits.Digit(look);
        var number = book.Style(plain with { Across = Across.Right, Wrap = false });
        var header = book.Style(plain with { Font = look with { Bold = true }, Fill = new SKColor(0xEE, 0xF1, 0xF5) });
        var numbers = Enumerable.Range(0, columns).Select(c => rows.Skip(1).Take(Looked).Select(r => c < r.Length ? r[c] : string.Empty).Where(t => t.Length > 0).Take(200).ToList() is { Count: > 0 } some && some.All(IsNumber)).ToArray();
        var headed = book.Style(plain with { Font = look with { Bold = true }, Fill = new SKColor(0xEE, 0xF1, 0xF5), Across = Across.Right });

        // One row has no header, and a first row with numbers in it is one like the others.
        var top = rows.Count > 1 && rows[0].All(t => !IsNumber(t));
        var widths = Widths(rows, columns, look, top, out var landscape);
        var sheet = new WorkSheet(name)
        {
            DefaultHeight = CellUnits.LineHeight(look),
            Print = new PrintSettings
            {
                TitleRows = top ? (0, 0) : null, Footer = "&C&P / &N", Left = 36, Right = 36, Top = 42, Bottom = 48, FooterAt = 24, Landscape = landscape, DirectionKnown = true,
                Fit = widths.Sum() is var all && all <= (landscape ? PrintSettings.A4Height : PrintSettings.A4Width) / 0.6f, FitWide = 1, FitTall = 0,
            },
        };
        book.Sheets.Add(sheet);
        for (var c = 0; c < columns; c++)
        {
            sheet.Columns.Add(new ColumnRun(c, c, widths[c], false, 0));
        }

        for (var r = 0; r < rows.Count; r++)
        {
            ct.ThrowIfCancellationRequested();
            var row = new SheetRow(r);
            for (var c = 0; c < columns; c++)
            {
                var text = c < rows[r].Length ? rows[r][c].ReplaceLineEndings("\n") : string.Empty;
                var style = r == 0 && top ? numbers[c] ? headed : header : numbers[c] && IsNumber(text) ? number : 0;
                row.Cells.Add(text.Length == 0 ? new SheetCell(c, style) : new SheetCell(c, style, CellKind.Text, Content: text));
            }

            sheet.Rows.Add(row);
        }

        return book;
    }

    /// <summary>As wide as their words, but long texts go on in the next line when the table wouldn't fit on the paper.</summary>
    private static float[] Widths(IReadOnlyList<string[]> rows, int columns, Look look, bool top, out bool landscape)
    {
        using var font = new SKFont(FontBook.Find(look.Font, false, false), look.Size);
        using var bold = new SKFont(FontBook.Find(look.Font, true, false), look.Size);
        var wanted = new float[columns];
        var longest = new int[columns];
        for (var r = 0; r < rows.Count; r++)
        {
            for (var c = 0; c < rows[r].Length; c++)
            {
                // Far down only what is longer than anything before is worth measuring.
                var text = rows[r][c];
                if (text.Length == 0 || (r > Looked && text.Length <= longest[c]))
                {
                    continue;
                }

                longest[c] = Math.Max(longest[c], text.Length);
                foreach (var line in text.AsSpan().EnumerateLines())
                {
                    wanted[c] = Math.Max(wanted[c], (r == 0 && top ? bold : font).MeasureText(line.Length > 200 ? line[..200] : line) + Room);
                }
            }
        }

        var most = Widest;
        wanted = [.. wanted.Select(w => Math.Clamp(w, 24, most))];
        float page = PrintSettings.A4Width - 72, side = PrintSettings.A4Height - 72;
        landscape = wanted.Sum() > page * 1.1f;
        for (; most > Narrowest && wanted.Sum(w => Math.Min(w, most)) > (landscape ? side : page) / 0.8f; most -= 10)
        {
        }

        return [.. wanted.Select(w => Math.Min(w, most))];
    }

    private static bool IsNumber(string text) => text.Length is > 0 and < 40 && (char.IsAsciiDigit(text[^1]) || text[^1] is '%' or ')')
        && double.TryParse(text.TrimEnd('%'), NumberStyles.Number | NumberStyles.AllowExponent | NumberStyles.AllowParentheses, CultureInfo.InvariantCulture, out _);
}
