using System.Globalization;
using System.IO.Compression;
using System.Text;
using ConvertUltimator.Core;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Sheets;
using ConvertUltimator.Core.Converters.Documents.Tables;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using SkiaSharp;
using UglyToad.PdfPig;

namespace ConvertUltimator.Tests;

/// <summary>Workbooks in all three formats: written by the app, read back, and printed.</summary>
public sealed class SheetsTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("cu-sheets-").FullName;

    private static CancellationToken Stop => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    public static TheoryData<string> Formats => ["xlsx", "ods", "xls"];

    private string Save(Workbook book, string format, string name = "book")
    {
        var path = Path.Combine(_folder, $"{name}.{format}");
        _ = format switch
        {
            "xlsx" => XlsxBookWriter.Write(book, path, Stop),
            "xls" => XlsBookWriter.Write(book, path, Stop),
            _ => Ods(),
        };
        return path;

        string? Ods()
        {
            OdsBookWriter.Write(book, path, Stop);
            return null;
        }
    }

    private static Workbook Open(string path)
    {
        var book = Path.GetExtension(path) switch { ".xlsx" => XlsxBook.Read(path, Stop), ".xls" => XlsBook.Read(path, Stop), _ => OdsBook.Read(path, Stop) };
        book.Culture = CultureInfo.InvariantCulture;
        return book;
    }

    private List<string> Print(Workbook book)
    {
        var path = Path.Combine(_folder, "out.pdf");
        SheetPrinter.WritePdf(book, path, "out", null, Stop);
        using var pdf = PdfDocument.Open(path);
        return [.. pdf.GetPages().Select(p => string.Join(' ', p.GetWords().Select(w => w.Text)))];
    }

    private static Workbook New(params string[] sheets)
    {
        var book = new Workbook { Culture = CultureInfo.InvariantCulture };
        book.Sheets.AddRange(sheets.Select(s => new WorkSheet(s)));
        return book;
    }

    private static void Put(WorkSheet sheet, int row, int column, object? value, int style = 0, string? formula = null) => sheet.Row(row).Set(value switch
    {
        double number => new SheetCell(column, style, CellKind.Number, number, null, formula),
        int number => new SheetCell(column, style, CellKind.Number, number, null, formula),
        bool flag => new SheetCell(column, style, CellKind.Flag, flag ? 1 : 0, null, formula),
        string text when text.StartsWith('#') => new SheetCell(column, style, CellKind.Error, 0, text, formula),
        null => new SheetCell(column, style),
        _ => new SheetCell(column, style, CellKind.Text, 0, value, formula),
    });

    /// <summary>Something of everything the formats have in common.</summary>
    private static Workbook Rich()
    {
        var book = New("Sales 2026", "Other's");
        var sheet = book.Sheets[0];
        var title = book.Style(CellStyle.Default with
        {
            Font = Look.Default with { Bold = true, Size = 16, Color = new SKColor(0xC0, 0x20, 0x10) }, Fill = new SKColor(0xFF, 0xF2, 0xCC), Across = Across.Center,
            Bottom = new CellLine(LineKind.Double, new SKColor(0x20, 0x40, 0x80)),
        });
        var money = book.Style(CellStyle.Default with { Format = "#,##0.00" });
        var date = book.Style(CellStyle.Default with { Format = "yyyy-mm-dd" });
        var share = book.Style(CellStyle.Default with { Format = "0.0%", Font = Look.Default with { Italic = true, Underline = true } });
        var wrapped = book.Style(CellStyle.Default with { Wrap = true, Upright = Upright.Top, Turn = 45 });
        Put(sheet, 0, 0, "Sales of the year", title);
        Put(sheet, 0, 1, null, title);
        Put(sheet, 0, 2, null, title);
        sheet.Merges.Add(new CellArea(0, 0, 0, 2));
        Put(sheet, 1, 0, "März & <Zürich> 東京 😀");
        Put(sheet, 1, 1, 1234.5, money);
        Put(sheet, 1, 2, 46380, date);
        Put(sheet, 2, 0, -0.125, share);
        Put(sheet, 2, 1, 2469.0, money, "B2*2");
        Put(sheet, 2, 2, true, 0, "SUM(B2:B3)>10");
        Put(sheet, 3, 0, "#DIV/0!", 0, "1/0");
        Put(sheet, 3, 1, "yes", 0, "IF(AND(B2>1,'Other''s'!$A$1=7),\"yes\",\"no\")");
        Put(sheet, 3, 2, 7, 0, "SUM('Other''s'!A:A)");
        Put(sheet, 4, 0, "two\nlines", wrapped);
        Put(sheet, 4, 1, new RichText([new RichPart("plain ", null), new RichPart("bold", Look.Default with { Bold = true })]));
        Put(sheet, 4, 2, 1e-7);
        Put(book.Sheets[1], 0, 0, 7);
        sheet.Columns.Add(new ColumnRun(0, 0, 150, false, 0));
        sheet.Columns.Add(new ColumnRun(1, 2, 80, false, 0));
        sheet.Columns.Add(new ColumnRun(3, 4, 60, true, 0));
        sheet.Row(1).Height = 30;
        sheet.Links.Add((new CellArea(1, 0, 1, 0), "https://example.com/a?b=c"));
        sheet.Rules.Add(new Rule(RuleKind.Compare, [new CellArea(1, 1, 3, 1)], 1) { Operator = "greaterThan", Formulas = ["2000"], Patch = new StylePatch { Fill = new SKColor(0xFF, 0, 0) } });
        sheet.Print = new PrintSettings { Landscape = true, DirectionKnown = true, TitleRows = (0, 1), Header = "&CTop words", Footer = "&RPage &P", Areas = [new CellArea(0, 0, 4, 2)] };
        sheet.FrozenRows = 2;
        using var surface = SKSurface.Create(new SKImageInfo(40, 20));
        surface.Canvas.Clear(SKColors.Teal);
        using var image = surface.Snapshot();
        var png = image.Encode(SKEncodedImageFormat.Png, 100).ToArray();
        sheet.Items.Add(new PictureItem(new Anchor(1, 1, 10, 5, 60, 30), Drawing.Load(png)!, png));
        return book;
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void Workbooks_come_back_as_they_were(string format)
    {
        var book = Open(Save(Rich(), format));

        Assert.Equal(["Sales 2026", "Other's"], book.Sheets.Select(s => s.Name));
        var sheet = book.Sheets[0];
        Assert.Equal("Sales of the year", sheet.Cell(0, 0)!.Value.Text);
        Assert.Equal("März & <Zürich> 東京 😀", sheet.Cell(1, 0)!.Value.Text);
        Assert.Equal(1234.5, sheet.Cell(1, 1)!.Value.Number);
        Assert.Equal("2026-12-24", Shown(1, 2));
        Assert.Equal("1,234.50", Shown(1, 1));
        Assert.Equal("-12.5%", Shown(2, 0));
        Assert.Equal(CellKind.Flag, sheet.Cell(2, 2)!.Value.Kind);
        Assert.Equal("#DIV/0!", sheet.Cell(3, 0)!.Value.Text);
        Assert.Equal("yes", sheet.Cell(3, 1)!.Value.Text);
        Assert.Equal("two\nlines", sheet.Cell(4, 0)!.Value.Text);
        Assert.Equal("plain bold", sheet.Cell(4, 1)!.Value.Text);
        Assert.Equal("bold", string.Concat(sheet.Cell(4, 1)!.Value.Rich!.Parts.Where(p => p.Look?.Bold == true).Select(p => p.Text)));
        Assert.Equal(1e-7, sheet.Cell(4, 2)!.Value.Number, 1e-15);

        Assert.Equal("B2*2", sheet.Cell(2, 1)!.Value.Formula);
        Assert.Equal("SUM(B2:B3)>10", sheet.Cell(2, 2)!.Value.Formula);
        Assert.Equal("1/0", sheet.Cell(3, 0)!.Value.Formula);
        Assert.Equal("IF(AND(B2>1,'Other''s'!$A$1=7),\"yes\",\"no\")", sheet.Cell(3, 1)!.Value.Formula);
        Assert.Equal("SUM('Other''s'!A:A)", sheet.Cell(3, 2)!.Value.Formula);

        var title = book.StyleAt(sheet.Cell(0, 0)!.Value.Style);
        Assert.True(title.Font.Bold);
        Assert.Equal(16, title.Font.Size);
        Assert.Equal(new SKColor(0xC0, 0x20, 0x10), title.Font.Color);
        Assert.Equal(new SKColor(0xFF, 0xF2, 0xCC), title.Fill);
        Assert.Equal(Across.Center, title.Across);
        Assert.Equal(new CellLine(LineKind.Double, new SKColor(0x20, 0x40, 0x80)), title.Bottom);
        var wrapped = book.StyleAt(sheet.Cell(4, 0)!.Value.Style);
        Assert.True(wrapped is { Wrap: true, Upright: Upright.Top, Turn: 45 });

        Assert.Equal([new CellArea(0, 0, 0, 2)], sheet.Merges);
        Assert.Equal(150, sheet.WidthOf(0), 1f);
        Assert.Equal(0, sheet.WidthOf(3));
        Assert.Equal(30, sheet.Find(1)!.Height);
        Assert.Contains(sheet.Links, l => l.Target.StartsWith("https://example.com/a?b=c", StringComparison.Ordinal));
        var rule = Assert.Single(sheet.Rules);
        Assert.Equal((RuleKind.Compare, "greaterThan", new SKColor(0xFF, 0, 0)), (rule.Kind, rule.Operator, rule.Patch!.Fill!.Value));
        Assert.True(sheet.Print is { Landscape: true, TitleRows: (0, 1) });
        Assert.Contains("Top words", sheet.Print.Header, StringComparison.Ordinal);
        Assert.Equal([new CellArea(0, 0, 4, 2)], sheet.Print.Areas);
        Assert.Equal(2, sheet.FrozenRows);
        var picture = Assert.IsType<PictureItem>(Assert.Single(sheet.Items));
        var place = new SheetSizes(book, sheet, Stop).Place(picture.Anchor);
        Assert.Equal(60, place.Width, 1.5f);
        Assert.Equal(30, place.Height, 1.5f);

        string Shown(int row, int column) => book.Show(sheet.Cell(row, column)!.Value, book.StyleAt(sheet.Cell(row, column)!.Value.Style).Format).Text;
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void Printing_shows_what_the_file_asks_for(string format)
    {
        var pages = Print(Open(Save(Rich(), format)));

        Assert.Equal(2, pages.Count);
        Assert.All((string[])["Top words", "Sales of the year", "1,234.50", "2026-12-24", "-12.5%", "#DIV/0!", "Page 1", "2,469.00"], w => Assert.Contains(w, pages[0], StringComparison.Ordinal));
        Assert.Equal("7", pages[1]);
    }

    [Fact]
    public void Excel_files_follow_the_rules_of_the_format()
    {
        using var package = SpreadsheetDocument.Open(Save(Rich(), "xlsx"), false);
        Assert.Empty(new OpenXmlValidator(FileFormatVersions.Microsoft365).Validate(package, Stop).Select(e => $"{e.Part?.Uri} {e.Path?.XPath}: {e.Description}"));
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void Titles_come_back_on_every_page(string format)
    {
        var book = New("Long");
        var sheet = book.Sheets[0];
        sheet.Print = sheet.Print with { TitleRows = (0, 0) };
        Put(sheet, 0, 0, "Heading");
        for (var r = 1; r < 200; r++)
        {
            Put(sheet, r, 0, r);
        }

        var pages = Print(Open(Save(book, format)));

        Assert.InRange(pages.Count, 3, 6);
        Assert.All(pages, p => Assert.StartsWith("Heading", p, StringComparison.Ordinal));
        Assert.EndsWith("199", pages[^1], StringComparison.Ordinal);
    }

    [Fact]
    public void Wide_sheets_get_smaller_and_turn_only_when_nothing_is_said()
    {
        Assert.Equal((1, true), Lay(10, new PrintSettings()));
        Assert.Equal(1, Lay(7, new PrintSettings { DirectionKnown = true }).Pages);
        Assert.Equal((2, false), Lay(10, new PrintSettings { DirectionKnown = true }));
        Assert.Equal((1, false), Lay(10, new PrintSettings { DirectionKnown = true, Fit = true }));

        static (int Pages, bool Turned) Lay(int columns, PrintSettings print)
        {
            var book = New("Wide");
            var sheet = book.Sheets[0];
            sheet.Print = print;
            sheet.Columns.Add(new ColumnRun(0, columns - 1, 96, false, 0));
            for (var c = 0; c < columns; c++)
            {
                Put(sheet, 0, c, "Column " + c);
            }

            var pages = SheetPrinter.Pages(book, "x", Stop);
            return (pages.Count, pages[0].Width > pages[0].Height);
        }
    }

    [Fact]
    public void Old_files_hold_long_and_many_texts()
    {
        var book = New("Texts");
        for (var r = 0; r < 3000; r++)
        {
            Put(book.Sheets[0], r, 0, new string((char)(r % 3 == 0 ? 0x416 : 'a'), r % 50) + r);
        }

        var text = string.Concat(Enumerable.Range(0, 9000).Select(i => i + "é"));
        text = text[..32_000];
        Put(book.Sheets[0], 3000, 0, text);
        Put(book.Sheets[0], 3001, 0, text + "Ж", 0, "A3001&\"Ж\"");

        var sheet = Open(Save(book, "xls")).Sheets[0];

        Assert.Equal(book.Sheets[0].Rows.Select(r => r.Cells[0].Text), sheet.Rows.Select(r => r.Cells[0].Text));
        Assert.Equal("A3001&\"Ж\"", sheet.Cell(3001, 0)!.Value.Formula);
    }

    [Fact]
    public void Sheets_too_large_for_old_files_go_on_in_more_sheets()
    {
        var book = New("Big");
        Put(book.Sheets[0], 0, 0, "first");
        Put(book.Sheets[0], 65_536, 0, "down");
        Put(book.Sheets[0], 5, 256, "right");
        var path = Path.Combine(_folder, "big.xls");

        var note = XlsBookWriter.Write(book, path, Stop);
        var read = Open(path);

        Assert.Contains("65,536 rows", note, StringComparison.Ordinal);
        Assert.Equal(["Big", "Big (2)", "Big (3)"], read.Sheets.Select(s => s.Name));
        Assert.Equal(["first", "down", "right"], read.Sheets.Select(s => s.Rows.SelectMany(r => r.Cells).Single(c => c.Kind == CellKind.Text).Text));
    }

    [Theory]
    [InlineData("-A1^2%")]
    [InlineData("(A1+$B$2)*C$3-$D4")]
    [InlineData("VLOOKUP(A1,$B$1:$C$9,2,FALSE)")]
    [InlineData("SUMPRODUCT((A1:A9>1)*{1;2;3})")]
    [InlineData("INDEX((A1:B2,C3:D4),1,,2)")]
    [InlineData("SUM(A1:B9 B2:C3)&\"a\"\"b\"")]
    [InlineData("IF(ISERROR(A1),#N/A,1.5E+300)")]
    [InlineData("COUNTIF(3:4,\">=\"&TODAY())")]
    [InlineData("{SUM(IF(A1:A9>1,B1:B9))}")]
    public void Formulas_survive_old_files(string formula)
    {
        var book = New("Sheet1");
        Put(book.Sheets[0], 20, 5, 1, 0, formula);

        Assert.Equal(formula, Open(Save(book, "xls")).Sheets[0].Cell(20, 5)!.Value.Formula);
    }

    [Fact]
    public void Formulas_old_files_do_not_know_keep_their_result()
    {
        var book = New("Sheet1");
        Put(book.Sheets[0], 0, 0, 42, 0, "IFERROR(1/0,42)");
        var path = Path.Combine(_folder, "new.xls");

        Assert.Contains("only their results", XlsBookWriter.Write(book, path, Stop), StringComparison.Ordinal);
        Assert.True(Open(path).Sheets[0].Cell(0, 0) is { Number: 42, Formula: null });
    }

    /// <summary>The records of Excel 95, where text has one byte for each letter and there is no list of shared texts.</summary>
    [Fact]
    public void Excel_95_files_can_be_read()
    {
        var file = new BiffWriter();
        file.Record(0x809, 0x500, 5, 0, 0);
        file.Record(0x42, 1252);
        file.Start(0x31).U16(240).U16(0).U16(8).U16(700).U16(0).U8(0).U8(0).U8(0).U8(0).U8(5).Put("Arial"u8).End();
        file.Start(0xE0).U16(0).U16(4).U16(1).U8(0x20).U8(0).U32(0).U32(0).End();
        file.Start(0x85);
        var place = file.Length;
        file.U32(0).U16(0).U8(4).Put("Old1"u8).End();
        file.Record(0x0A);
        file.Fix(place, file.Length);
        file.Record(0x809, 0x500, 0x10, 0, 0);
        file.Start(0x204).U16(0).U16(0).U16(0).U16(5).Put([(byte)'G', 0xFC, (byte)'n', (byte)'t', (byte)'!']).End();
        file.Start(0x203).U16(1).U16(0).U16(0).Real(1234.5).End();

        // =A2*2, where a place takes three bytes.
        file.Start(0x06).U16(2).U16(0).U16(0).Real(2469).U16(0).U32(0).U16(8).U8(0x44).U16(0xC001).U8(0).U8(0x1E).U16(2).U8(0x05).End();
        file.Record(0x0A);
        var path = Path.Combine(_folder, "old.xls");
        File.WriteAllBytes(path, file.Bytes.ToArray());

        var book = Open(path);

        Assert.Equal("Old1", Assert.Single(book.Sheets).Name);
        Assert.Equal("Günt!", book.Sheets[0].Cell(0, 0)!.Value.Text);
        Assert.Equal("A2*2", book.Sheets[0].Cell(2, 0)!.Value.Formula);
        Assert.Equal("Günt! 1,234.50 2,469.00", Assert.Single(Print(book)));
    }

    [Fact]
    public void Charts_of_old_files_are_drawn()
    {
        var file = new BiffWriter();
        file.Record(0x809, 0x600, 5, 0, 0, 0, 0, 0, 0);
        file.Start(0x31).U16(200).U16(0).U16(0x7FFF).U16(400).U16(0).U32(0).Name("Arial").End();
        file.Start(0x85);
        var place = file.Length;
        file.U32(0).U8(0).U8(2).Name("Chart1").End();
        file.Record(0x0A);
        file.Fix(place, file.Length);
        file.Record(0x809, 0x600, 0x20, 0, 0, 0, 0, 0, 0);
        file.Record(0x1002, 0, 0, 0, 0, 0, 0, 0, 0);
        file.Record(0x1033);
        file.Record(0x1003, 1, 1, 3, 3, 1, 0);
        file.Record(0x1033);
        file.Start(0x100D).U16(0).Name("Fruit").End();
        file.Record(0x1045, 0);
        file.Record(0x1034);
        file.Record(0x1041, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        file.Record(0x1033);
        file.Record(0x101D, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        file.Record(0x101D, 1, 0, 0, 0, 0, 0, 0, 0, 0);
        file.Record(0x1014, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        file.Record(0x1033);
        file.Record(0x1017, 0, 150, 0);
        file.Start(0x1015).Zeros(16).U8(3).U8(1).U16(0).End();
        file.Record(0x1034);
        file.Record(0x1034);
        file.Record(0x1034);
        file.Record(0x1065, 1);
        for (var i = 0; i < 3; i++)
        {
            file.Start(0x203).U16(i).U16(0).U16(0).Real((i + 1) * 100).End();
        }

        file.Record(0x1065, 2);
        foreach (var (name, i) in ((string[])["Apples", "Pears", "Plums"]).Select((n, i) => (n, i)))
        {
            file.Start(0x204).U16(i).U16(0).U16(0).Name(name, true).End();
        }

        file.Record(0x0A);
        var path = Path.Combine(_folder, "chart.xls");
        File.WriteAllBytes(path, file.Bytes.ToArray());

        var page = Assert.Single(Print(Open(path)));

        Assert.All((string[])["Fruit", "Apples", "Pears", "Plums", "300"], w => Assert.Contains(w, page, StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void Damaged_files_end_in_a_plain_message(string format)
    {
        var whole = File.ReadAllBytes(Save(Rich(), format));
        var chance = new Random(7);
        for (var i = 0; i < 40; i++)
        {
            var bytes = whole.ToArray();
            if (i % 2 == 0)
            {
                bytes = bytes[..chance.Next(bytes.Length)];
            }
            else
            {
                for (var n = 0; n < 10; n++)
                {
                    bytes[chance.Next(bytes.Length)] = (byte)chance.Next(256);
                }
            }

            var path = Path.Combine(_folder, "damaged." + format);
            File.WriteAllBytes(path, bytes);
            try
            {
                SheetPrinter.Pages(Open(path), "x", Stop);
            }
            catch (ConversionException ex)
            {
                Assert.EndsWith(".", ex.Message, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void Looks_kept_in_two_versions_are_counted_once()
    {
        var path = Save(Rich(), "xlsx");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
        {
            var entry = zip.GetEntry("xl/styles.xml")!;
            string xml;
            using (var reader = new StreamReader(entry.Open()))
            {
                xml = reader.ReadToEnd();
            }

            // As Hancom Office writes them.
            var at = xml.IndexOf("<font>", StringComparison.Ordinal);
            var end = xml.IndexOf("</font>", at, StringComparison.Ordinal) + 7;
            var font = xml[at..end];
            xml = xml[..at] + $"<mc:AlternateContent xmlns:mc=\"http://schemas.openxmlformats.org/markup-compatibility/2006\"><mc:Choice Requires=\"hs\">{font}</mc:Choice><mc:Fallback>{font}</mc:Fallback></mc:AlternateContent>" + xml[end..];
            entry.Delete();
            using var writer = new StreamWriter(zip.CreateEntry("xl/styles.xml").Open());
            writer.Write(xml);
        }

        var book = Open(path);
        Assert.True(book.StyleAt(book.Sheets[0].Cell(0, 0)!.Value.Style).Font is { Bold: true, Size: 16 });
    }

    [Fact]
    public void Csv_becomes_a_table_on_pages()
    {
        var path = Path.Combine(_folder, "table.csv");
        File.WriteAllText(path, "Name,Amount\n" + string.Concat(Enumerable.Range(1, 120).Select(i => $"\"Person, {i}\",{i}.50\n")), new UTF8Encoding(false));
        var output = Path.Combine(_folder, "table.pdf");

        SheetTables.WritePdf(path, false, output, "table", null, Stop);

        using var pdf = PdfDocument.Open(output);
        var pages = pdf.GetPages().Select(p => string.Join(' ', p.GetWords().Select(w => w.Text))).ToList();
        Assert.InRange(pages.Count, 2, 4);
        Assert.All(pages, p => Assert.StartsWith("Name Amount", p, StringComparison.Ordinal));
        Assert.Contains("Person, 120 120.50", pages[^1], StringComparison.Ordinal);
        Assert.Contains($"1 / {pages.Count}", pages[0], StringComparison.Ordinal);
    }

    [Fact]
    public void Empty_tables_are_refused()
    {
        var path = Path.Combine(_folder, "empty.csv");
        File.WriteAllText(path, "\n");
        Assert.Throws<ConversionException>(() => SheetTables.WritePdf(path, false, Path.Combine(_folder, "empty.pdf"), "empty", null, Stop));
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void Plain_tables_say_the_same_for_every_format(string format)
    {
        var plain = XlsxReader.Read(Save(Rich(), "xlsx", "plain"), Stop);
        var tables = SheetTables.Read(Open(Save(Rich(), format)), Stop);

        Assert.Equal(plain.Select(s => s.Name), tables.Select(s => s.Name));
        Assert.Equal(plain.SelectMany(s => s.Rows).Select(r => string.Join('|', r)), tables.SelectMany(s => s.Rows).Select(r => string.Join('|', r)));
    }
}
