using System.Text;
using System.Text.RegularExpressions;
using ConvertUltimator.Core;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using DocumentFormat.OpenXml.Wordprocessing;
using ImageMagick;
using SkiaSharp;

namespace ConvertUltimator.Tests;

/// <summary>PDF to Word: the result has to be a document somebody could have typed.</summary>
public sealed partial class PdfLayoutTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("cu-pdf-").FullName;

    public PdfLayoutTests() => PdfFixture.NeedsFont("Arial");

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    private static string Plain(string text) => Spaces().Replace(text, " ").Trim();

    /// <summary>What was found in a Word file, after checking that it is valid and has no text boxes.</summary>
    private sealed class Doc : IDisposable
    {
        private readonly WordprocessingDocument _file;

        public Doc(string path)
        {
            _file = WordprocessingDocument.Open(path, false);
            var errors = new OpenXmlValidator(FileFormatVersions.Microsoft365).Validate(_file, TestContext.Current.CancellationToken).Select(e => $"{e.Description} at {e.Path?.XPath}").ToList();
            Assert.Empty(errors);
            Main = _file.MainDocumentPart!;
            var xml = Body.OuterXml;
            Assert.DoesNotContain("txbxContent", xml, StringComparison.Ordinal);
            Assert.DoesNotContain("framePr", xml, StringComparison.Ordinal);
            Assert.DoesNotContain("urn:schemas-microsoft-com:vml", xml, StringComparison.Ordinal);
        }

        public MainDocumentPart Main { get; }

        public Body Body => Main.Document!.Body!;

        public List<Paragraph> Paragraphs => [.. Body.Elements<Paragraph>().Where(p => p.InnerText.Trim().Length > 0)];

        public List<Table> Tables => [.. Body.Elements<Table>()];

        public string Text => Plain(string.Join(' ', Body.Descendants<Paragraph>().Select(TextOf)));

        public List<string> Headings(int level) => [.. Paragraphs.Where(p => p.ParagraphProperties?.ParagraphStyleId?.Val?.Value == "Heading" + level).Select(TextOf)];

        public Paragraph With(string text) => Assert.Single(Body.Descendants<Paragraph>(), p => p.InnerText.Contains(text, StringComparison.Ordinal));

        public string HeadersAndFooters => string.Join('|', Main.HeaderParts.Select(h => h.Header!.InnerText).Concat(Main.FooterParts.Select(f => f.Footer!.InnerText)));

        public void Dispose() => _file.Dispose();
    }

    private static string TextOf(Paragraph p) => Plain(string.Concat(p.Descendants().Select(e => e switch { Text t => t.Text, TabChar or Break => " ", _ => string.Empty })));

    private async Task<Doc> WordAsync(PdfFixture pdf)
    {
        using (pdf)
        {
            return await WordAsync(pdf.Save(_folder));
        }
    }

    private async Task<Doc> WordAsync(string path) =>
        new((await PdfFixture.ConvertAsync(_folder, [path], "docx", ct: TestContext.Current.CancellationToken)).Path);

    private static string Rows(Table table) => string.Join('\n', table.Elements<TableRow>().Select(r => string.Join('|', r.Elements<TableCell>().Select(c => Plain(c.InnerText)))));

    // ---- Paragraphs ----

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public async Task Lines_become_paragraphs_with_exactly_the_same_text(int align)
    {
        string[] source = [PdfFixture.Prose(1, 90), PdfFixture.Prose(2, 70), PdfFixture.Prose(3, 110)];
        var pdf = new PdfFixture();
        foreach (var text in source)
        {
            pdf.Paragraph(text, align: align);
        }

        using var doc = await WordAsync(pdf);
        Assert.Equal(source, doc.Paragraphs.Select(TextOf));
        Assert.All(doc.Paragraphs, p => Assert.Equal(align == 3, p.ParagraphProperties?.Justification?.Val?.Value == JustificationValues.Both));
        Assert.Empty(doc.Body.Descendants<Break>());
        Assert.Empty(doc.Tables);
    }

    [Fact]
    public async Task Paragraphs_without_a_gap_are_told_apart_by_their_first_line()
    {
        string[] source = [PdfFixture.Prose(4, 50), PdfFixture.Prose(5, 50), PdfFixture.Prose(6, 50)];
        var pdf = new PdfFixture();
        foreach (var text in source)
        {
            // The first line starts further in, and nothing else shows where a paragraph begins.
            var words = text.Split(' ');
            var count = 0;
            while (PdfFixture.Width(string.Join(' ', words[..(count + 1)]), PdfFixture.Font()) < PdfFixture.Right - PdfFixture.Left - 20)
            {
                count++;
            }

            pdf.Paragraph(string.Join(' ', words[..count]), PdfFixture.Left + 20, after: 0);
            pdf.Paragraph(string.Join(' ', words[count..]), after: 0);
        }

        using var doc = await WordAsync(pdf);
        Assert.Equal(source, doc.Paragraphs.Select(TextOf));
        Assert.All(doc.Paragraphs, p => Assert.InRange(int.Parse(p.ParagraphProperties!.Indentation!.FirstLine!.Value!, null), 340, 460));
    }

    [Fact]
    public async Task Words_split_at_the_end_of_a_line_are_joined_but_real_hyphens_stay()
    {
        var pdf = new PdfFixture();
        pdf.At(72, pdf.Y += 13.2f, "Our transportation department keeps the well-known rules. Each is kept here for up to");
        pdf.At(72, pdf.Y += 13.2f, "a year, and it is the same for all of the people who work with transpor-");
        pdf.At(72, pdf.Y += 13.2f, "tation plans, because everybody has to know how these things are well-");
        pdf.At(72, pdf.Y += 13.2f, "known to all of us.");
        using var doc = await WordAsync(pdf);
        Assert.Contains("work with transportation plans", doc.Text, StringComparison.Ordinal);
        Assert.Contains("are well-known to all", doc.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Looks_of_the_text_are_kept()
    {
        var pdf = new PdfFixture();
        pdf.Paragraph(PdfFixture.Prose(7, 80));
        var x = PdfFixture.Left;
        pdf.Y += 14;
        foreach (var (text, font, color) in new[] { ("Some ", PdfFixture.Font(), SKColors.Black), ("heavy ", PdfFixture.Font(bold: true), SKColors.Black), ("slanted ", PdfFixture.Font(italic: true), SKColors.Black), ("red ", PdfFixture.Font(), new SKColor(200, 0, 0)), ("serif", PdfFixture.Font(family: "Times New Roman"), SKColors.Black) })
        {
            pdf.At(x, pdf.Y, text, font, color);
            x += PdfFixture.Width(text, font);
        }

        pdf.Y += 20;
        pdf.Paragraph("In the middle", align: 1).Paragraph("On the right", align: 2).Paragraph(PdfFixture.Prose(8, 80));
        using var doc = await WordAsync(pdf);
        Assert.Equal("Some heavy slanted red serif", TextOf(doc.With("heavy")));
        RunProperties Look(string word) => Assert.Single(doc.Body.Descendants<Run>(), r => r.InnerText.Trim() == word).RunProperties!;
        Assert.NotNull(Look("heavy").Bold);
        Assert.Null(Look("heavy").Italic);
        Assert.NotNull(Look("slanted").Italic);
        Assert.Equal("C80000", Look("red").Color!.Val!.Value, ignoreCase: true);
        Assert.Contains(Look("serif").RunFonts!.Ascii!.Value, new[] { "Times New Roman", "Liberation Serif" });
        Assert.Equal(JustificationValues.Center, doc.With("In the middle").ParagraphProperties!.Justification!.Val!.Value);
        Assert.Equal(JustificationValues.Right, doc.With("On the right").ParagraphProperties!.Justification!.Val!.Value);
        Assert.Equal("22", doc.Main.StyleDefinitionsPart!.Styles!.Descendants<RunPropertiesDefault>().Single().Descendants<FontSize>().Single().Val!.Value);
    }

    [Fact]
    public async Task Large_text_becomes_real_headings()
    {
        var pdf = new PdfFixture().Heading("The whole story", 24);
        for (var i = 1; i <= 3; i++)
        {
            pdf.Heading($"Part number {i}", 16).Paragraph(PdfFixture.Prose(10 + i)).Heading($"Detail {i}", 13).Paragraph(PdfFixture.Prose(20 + i));
        }

        using var doc = await WordAsync(pdf);
        Assert.Equal(["The whole story"], doc.Headings(1));
        Assert.Equal(["Part number 1", "Part number 2", "Part number 3"], doc.Headings(2));
        Assert.Equal(["Detail 1", "Detail 2", "Detail 3"], doc.Headings(3));
        Assert.Equal(13, doc.Paragraphs.Count);
    }

    // ---- Lists ----

    [Fact]
    public async Task Lists_are_real_lists()
    {
        var pdf = new PdfFixture().Paragraph(PdfFixture.Prose(30));
        string[] points = ["First point of the list", PdfFixture.Prose(31, 40), "Last point"];
        foreach (var point in points)
        {
            pdf.At(80, pdf.Y + 13.2f, "•");
            pdf.Paragraph(point, 98, after: 3);
        }

        pdf.Paragraph(PdfFixture.Prose(32));
        for (var i = 1; i <= 11; i++)
        {
            pdf.At(80, pdf.Y + 13.2f, $"{i}.");
            pdf.Paragraph($"Step {i} of the work", 102, after: 3);
        }

        using var doc = await WordAsync(pdf);
        var items = doc.Paragraphs.Where(p => p.ParagraphProperties?.NumberingProperties is not null).ToList();
        Assert.Equal([.. points, .. Enumerable.Range(1, 11).Select(i => $"Step {i} of the work")], items.Select(TextOf));
        Assert.Equal([3, 11], items.GroupBy(p => p.ParagraphProperties!.NumberingProperties!.NumberingId!.Val!.Value).Select(g => g.Count()));
        var kinds = items.Select(p => p.ParagraphProperties!.NumberingProperties!.NumberingId!.Val!.Value).Distinct().Select(id =>
        {
            var numbering = doc.Main.NumberingDefinitionsPart!.Numbering!;
            var used = numbering.Elements<NumberingInstance>().Single(n => n.NumberID!.Value == id).AbstractNumId!.Val!.Value;
            return numbering.Elements<AbstractNum>().Single(a => a.AbstractNumberId!.Value == used).Elements<Level>().First().NumberingFormat!.Val!.Value;
        });
        Assert.Equal([NumberFormatValues.Bullet, NumberFormatValues.Decimal], kinds);
        Assert.Equal(16, doc.Paragraphs.Count);
    }

    // ---- Tables ----

    private static readonly string[][] Prices = [["Fruit", "Count", "Price"], ["Apples", "12", "3.50"], ["Pears", "7", "2.25"], ["Plums", "140", "11.00"]];

    [Fact]
    public async Task Ruled_table_becomes_a_real_table()
    {
        using var doc = await WordAsync(new PdfFixture().Paragraph(PdfFixture.Prose(40)).Table(Prices, [150, 80, 80]).Paragraph(PdfFixture.Prose(41)));
        var table = Assert.Single(doc.Tables);
        Assert.Equal(string.Join('\n', Prices.Select(r => string.Join('|', r))), Rows(table));
        Assert.Equal(2, doc.Paragraphs.Count);
        Assert.Equal([3000, 1600, 1600], table.GetFirstChild<TableGrid>()!.Elements<GridColumn>().Select(c => (int)Math.Round(int.Parse(c.Width!.Value!, null) / 100.0) * 100));
    }

    [Fact]
    public async Task Merged_cells_stay_merged()
    {
        var pdf = new PdfFixture().Paragraph(PdfFixture.Prose(42));
        var y = pdf.Y;
        foreach (var (x0, y0, x1, y1) in new[] { (72, 0, 372, 0), (72, 20, 372, 20), (172, 40, 372, 40), (72, 60, 372, 60), (72, 0, 72, 60), (372, 0, 372, 60), (172, 20, 172, 60), (272, 20, 272, 60) })
        {
            pdf.Line(x0, y + y0, x1, y + y1);
        }

        pdf.At(76, y + 14, "Whole width").At(76, y + 34, "Tall").At(176, y + 34, "a").At(276, y + 34, "b").At(176, y + 54, "c").At(276, y + 54, "d");
        using var doc = await WordAsync(pdf);
        var rows = Assert.Single(doc.Tables).Elements<TableRow>().Select(r => r.Elements<TableCell>().ToList()).ToList();
        Assert.Equal([1, 3, 3], rows.Select(r => r.Count));
        Assert.Equal(3, rows[0][0].TableCellProperties!.GridSpan!.Val!.Value);
        Assert.Equal(MergedCellValues.Restart, rows[1][0].TableCellProperties!.VerticalMerge!.Val!.Value);
        Assert.NotNull(rows[2][0].TableCellProperties!.VerticalMerge);
        Assert.Equal(["c", "d"], rows[2].Skip(1).Select(c => c.InnerText));
    }

    [Fact]
    public async Task Clear_table_without_lines_is_found()
    {
        string[][] rows = [["Name", "Town", "Amount"], .. Enumerable.Range(1, 7).Select(i => new[] { $"Person {i}", i % 2 == 0 ? "Lahore" : "Berlin", $"{i * 125}.00" })];
        using var doc = await WordAsync(new PdfFixture().Paragraph(PdfFixture.Prose(43)).Table(rows, [160, 140, 100], lines: false).Paragraph(PdfFixture.Prose(44)));
        Assert.Equal(string.Join('\n', rows.Select(r => string.Join('|', r))), Rows(Assert.Single(doc.Tables)));
        Assert.Equal(2, doc.Paragraphs.Count);
    }

    [Fact]
    public async Task Table_that_goes_on_overleaf_is_one_table()
    {
        var pdf = new PdfFixture();
        string[] Row(int i) => [$"Row {i}", $"{i}"];
        pdf.Table([["Name", "Number"], .. Enumerable.Range(1, 34).Select(Row)], [200, 100]);
        pdf.NewPage().Table([["Name", "Number"], .. Enumerable.Range(35, 10).Select(Row)], [200, 100]).Paragraph(PdfFixture.Prose(45));
        using var doc = await WordAsync(pdf);
        Assert.Equal(string.Join('\n', ["Name|Number", .. Enumerable.Range(1, 44).Select(i => $"Row {i}|{i}")]), Rows(Assert.Single(doc.Tables)));
        Assert.Single(doc.Tables[0].Descendants<TableHeader>());
    }

    // ---- Columns ----

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Columns_are_read_one_after_the_other_and_become_word_columns(int columns)
    {
        var pdf = new PdfFixture().Heading("Across the page", 20);
        var (top, width) = (pdf.Y, (PdfFixture.Right - PdfFixture.Left - (20 * (columns - 1))) / columns);
        var source = new List<string>();
        for (var c = 0; c < columns; c++)
        {
            pdf.Y = top;
            for (var i = 0; i < 4; i++)
            {
                source.Add(PdfFixture.Prose(50 + (c * 10) + i, 48));
                pdf.Paragraph(source[^1], PdfFixture.Left + (c * (width + 20)), PdfFixture.Left + (c * (width + 20)) + width, PdfFixture.Font(10));
            }
        }

        using var doc = await WordAsync(pdf);
        Assert.Equal(["Across the page", .. source], doc.Paragraphs.Select(TextOf));
        var section = Assert.Single(doc.Body.Descendants<SectionProperties>(), s => s.GetFirstChild<Columns>()?.ColumnCount?.Value > 1);
        Assert.Equal(columns, section.GetFirstChild<Columns>()!.ColumnCount!.Value);
        Assert.Empty(doc.Tables);
    }

    // ---- Pages ----

    [Fact]
    public async Task Repeated_headers_and_page_numbers_leave_the_text()
    {
        var pdf = new PdfFixture();
        var source = new List<string>();
        for (var i = 1; i <= 4; i++)
        {
            if (i > 1)
            {
                pdf.NewPage();
            }

            pdf.At(72, 40, "Yearly report of the garden club", PdfFixture.Font(9)).At(280, 810, $"Page {i} of 4", PdfFixture.Font(9));
            for (var p = 0; p < 3; p++)
            {
                source.Add(PdfFixture.Prose((i * 100) + p));
                pdf.Paragraph(source[^1]);
            }
        }

        using var doc = await WordAsync(pdf);
        Assert.Equal(source, doc.Paragraphs.Select(TextOf));
        Assert.Contains("Yearly report of the garden club", doc.HeadersAndFooters, StringComparison.Ordinal);
        var fields = string.Concat(doc.Main.FooterParts.Select(f => f.Footer!.OuterXml));
        Assert.Contains(" PAGE ", fields, StringComparison.Ordinal);
        Assert.Contains("NUMPAGES", fields, StringComparison.Ordinal);
        Assert.Equal(3, doc.Body.Descendants<PageBreakBefore>().Count());
    }

    [Fact]
    public async Task Paragraph_that_goes_on_overleaf_is_one_paragraph()
    {
        var pdf = new PdfFixture();
        for (var i = 0; i < 9; i++)
        {
            pdf.Paragraph(PdfFixture.Prose(200 + i, 75));
        }

        var text = PdfFixture.Prose(210, 120);
        var words = text.Split(' ');
        var cut = 0;
        while (PdfFixture.Width(string.Join(' ', words[..(cut + 1)]), PdfFixture.Font()) < PdfFixture.Right - PdfFixture.Left)
        {
            cut++;
        }

        pdf.Y = 742;
        pdf.Paragraph(string.Join(' ', words[..cut]));
        pdf.NewPage().Paragraph(string.Join(' ', words[cut..])).Paragraph(PdfFixture.Prose(211));
        using var doc = await WordAsync(pdf);
        Assert.Equal(11, doc.Paragraphs.Count);
        Assert.Equal(text, TextOf(doc.Paragraphs[9]));
    }

    [Fact]
    public async Task Page_sizes_and_directions_are_kept()
    {
        var pdf = new PdfFixture().Paragraph(PdfFixture.Prose(60)).Paragraph(PdfFixture.Prose(61));
        pdf.NewPage(842, 595).Paragraph(PdfFixture.Prose(62), right: 770).Paragraph(PdfFixture.Prose(63), right: 770);
        using var doc = await WordAsync(pdf);
        var sizes = doc.Body.Descendants<PageSize>().ToList();
        Assert.Equal([(595, 842), (842, 595)], sizes.Select(s => ((int)Math.Round(s.Width!.Value / 20.0), (int)Math.Round(s.Height!.Value / 20.0))));
        Assert.Equal(PageOrientationValues.Landscape, sizes[1].Orient!.Value);
        Assert.All(doc.Body.Descendants<PageMargin>(), m => Assert.InRange((int)m.Left!.Value, 1400, 1480));
    }

    [Theory]
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    public async Task Turned_pages_are_read_upright(int turn)
    {
        // The text lies turned on the paper, and the page says how to hold it.
        var (matrix, box) = turn switch { 90 => ("0 1 -1 0 842 0", "0 0 842 595"), 180 => ("-1 0 0 -1 595 842", "0 0 595 842"), _ => ("0 -1 1 0 0 595", "0 0 842 595") };
        var content = $"q {matrix} cm BT /F1 12 Tf 14 TL 72 760 Td (The first line of this page is about as wide as the text can ever be on such a) Tj T* (sheet of paper.) Tj 0 -40 Td (And here is the next one.) Tj ET Q";
        var path = PdfFixture.Raw(_folder, "turned.pdf",
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            $"<< /Type /Page /Parent 2 0 R /MediaBox [{box}] /Rotate {turn} /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>",
            $"<< /Length {content.Length} >>\nstream\n{content}\nendstream",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
        using var doc = await WordAsync(path);
        Assert.Equal(["The first line of this page is about as wide as the text can ever be on such a sheet of paper.", "And here is the next one."], doc.Paragraphs.Select(TextOf));
        Assert.Equal((11900u, 16840u), (doc.Body.Descendants<PageSize>().Single().Width!.Value, doc.Body.Descendants<PageSize>().Single().Height!.Value));
    }

    // ---- Pictures, links, notes, forms ----

    [Fact]
    public async Task Pictures_and_links_are_in_their_place()
    {
        var png = Path.Combine(_folder, "p.png");
        using (var image = new MagickImage(MagickColors.SeaGreen, 300, 150))
        {
            await image.WriteAsync(png, TestContext.Current.CancellationToken);
        }

        var pdf = new PdfFixture().Paragraph("Above the picture there is a paragraph with enough words to fill more than one line of the page, as usual.");
        pdf.Picture(png, 72, pdf.Y, 200, 100);
        pdf.Y += 110;
        pdf.At(72, pdf.Y + 13.2f, "Read more on our site today");
        var (from, to) = (72 + PdfFixture.Width("Read more on ", PdfFixture.Font()), 72 + PdfFixture.Width("Read more on our site", PdfFixture.Font()));
        pdf.Canvas.DrawUrlAnnotation(new SKRect(from, pdf.Y + 3, to, pdf.Y + 16), "https://example.org/a?b=1&c=2").Dispose();
        using var doc = await WordAsync(pdf);
        Assert.Contains("Above", doc.Body.ChildElements[0].InnerText, StringComparison.Ordinal);
        var extent = Assert.Single(doc.Body.ChildElements[1].Descendants<DocumentFormat.OpenXml.Drawing.Wordprocessing.Extent>());
        Assert.Equal((200, 100), ((int)Math.Round(extent.Cx!.Value / 12700.0), (int)Math.Round(extent.Cy!.Value / 12700.0)));
        using (var stream = Assert.Single(doc.Main.ImageParts).GetStream())
        using (var image = new MagickImage(stream))
        {
            Assert.Equal((300u, 150u), (image.Width, image.Height));
            Assert.InRange(image.GetPixels().GetPixel(100, 70).ToColor()!.G, MagickColors.SeaGreen.G - 4, MagickColors.SeaGreen.G + 4);
        }

        var link = Assert.Single(doc.Body.Descendants<Hyperlink>());
        Assert.Equal("our site", link.InnerText.Trim());
        Assert.Equal("https://example.org/a?b=1&c=2", doc.Main.HyperlinkRelationships.Single(r => r.Id == link.Id).Uri.OriginalString);
    }

    [Fact]
    public async Task Notes_at_the_foot_of_the_page_become_footnotes()
    {
        var pdf = new PdfFixture();
        for (var i = 0; i < 4; i++)
        {
            pdf.Paragraph(PdfFixture.Prose(70 + i));
        }

        var start = "The number was counted twice";
        pdf.At(72, pdf.Y + 13, start).At(72 + PdfFixture.Width(start, PdfFixture.Font()), pdf.Y + 9, "1", PdfFixture.Font(6.5f)).At(72 + PdfFixture.Width(start, PdfFixture.Font()) + 4, pdf.Y + 13, " by the club.");
        pdf.Line(72, 740, 220, 740);
        pdf.At(72, 751, "1", PdfFixture.Font(5.5f)).At(77, 754, "Once in spring and once in autumn.", PdfFixture.Font(9));
        using var doc = await WordAsync(pdf);
        Assert.Single(doc.Body.Descendants<FootnoteReference>());
        Assert.Contains("Once in spring and once in autumn.", doc.Main.FootnotesPart!.Footnotes!.InnerText, StringComparison.Ordinal);
        Assert.DoesNotContain("Once in spring", doc.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task What_was_typed_into_a_form_is_text()
    {
        const string Content = "BT /F1 12 Tf 72 700 Td (Name:) Tj ET";
        var path = PdfFixture.Raw(_folder, "form.pdf",
            "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [6 0 R] /DR << /Font << /F1 5 0 R >> >> /DA (/F1 12 Tf 0 g) >> >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> /Annots [6 0 R] >>",
            $"<< /Length {Content.Length} >>\nstream\n{Content}\nendstream",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
            "<< /Type /Annot /Subtype /Widget /FT /Tx /T (name) /V (Grace Hopper) /Rect [130 695 350 715] /DA (/F1 12 Tf 0 g) /P 3 0 R /F 4 >>");
        using var doc = await WordAsync(path);
        Assert.Equal("Name: Grace Hopper", doc.Text);
    }

    [Fact]
    public async Task Scanned_page_stays_a_picture()
    {
        var path = Scan(_folder);
        var (output, word) = await PdfFixture.ConvertAsync(_folder, [path], "docx", ct: TestContext.Current.CancellationToken);
        using var doc = new Doc(word);
        Assert.Single(doc.Main.ImageParts);
        Assert.Single(doc.Body.Descendants<Drawing>());
        Assert.Equal("Scanned pages stay pictures, because they have no text to read.", output.Note);
        Assert.Contains("Typed page", doc.Text, StringComparison.Ordinal);
    }

    /// <summary>A page that is only a picture, and one with text.</summary>
    internal static string Scan(string folder, bool text = true)
    {
        var jpg = Path.Combine(folder, "scan.jpg");
        using (var image = new MagickImage(MagickColors.Beige, 800, 1130))
        {
            image.Write(jpg);
        }

        using var pdf = new PdfFixture();
        pdf.Picture(jpg, 0, 0, 595, 842);
        if (text)
        {
            pdf.NewPage().Paragraph("Typed page with some words.");
        }

        return pdf.Save(folder, "scan.pdf");
    }

    // ---- Other scripts ----

    [Theory]
    [InlineData("السلام عليكم يا صديقي العزيز", "ar")]
    [InlineData("یہ اردو کا ایک جملہ ہے", "ur")]
    [InlineData("שלום לכולם וברוכים הבאים", "he")]
    public async Task Right_to_left_text_keeps_its_order(string text, string language)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Needs a font with Arabic and Hebrew letters.");
        var font = PdfFixture.Font(14);
        var pdf = new PdfFixture();

        // Once letter by letter from the right, as browsers do it, and once as one piece from the left, as offices do.
        var x = PdfFixture.Right;
        foreach (var letter in text)
        {
            x -= PdfFixture.Width(letter.ToString(), font);
            pdf.At(x, 100, letter.ToString(), font);
        }

        var turned = new string([.. text.Reverse()]);
        pdf.At(PdfFixture.Right - PdfFixture.Width(turned, font), 160, turned, font);
        pdf.At(PdfFixture.Right - PdfFixture.Width("(2024) ", font) - PdfFixture.Width(turned, font), 220, turned, font).At(PdfFixture.Right - PdfFixture.Width("(2024)", font), 220, "(2024)", font);
        using var doc = await WordAsync(pdf);
        Assert.Equal([text, text, "(2024) " + text], doc.Paragraphs.Select(TextOf));
        Assert.All(doc.Paragraphs, p =>
        {
            Assert.NotNull(p.ParagraphProperties!.BiDi);
            Assert.Contains(p.Descendants<RightToLeftText>(), _ => true);
            Assert.StartsWith(language, p.Descendants<Languages>().First().Bidi!.Value, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task Asian_text_is_joined_without_spaces()
    {
        PdfFixture.NeedsFont("Microsoft YaHei");
        var font = PdfFixture.Font(12, family: "Microsoft YaHei");
        const string Text = "今天天气很好我们一起去公园散步看花然后回家吃饭晚上再看一本有意思的书明天早上还要去学校上课所以不能睡得太晚这样身体才会更加健康大家都很高兴";
        var pdf = new PdfFixture();
        for (var i = 0; i < Text.Length; i += 30)
        {
            pdf.At(72, 100 + (i / 30 * 20), Text[i..Math.Min(i + 30, Text.Length)], font);
        }

        using var doc = await WordAsync(pdf);
        Assert.Equal(Text, TextOf(Assert.Single(doc.Paragraphs)));
        Assert.Contains(doc.Body.Descendants<RunFonts>().Concat(doc.Main.StyleDefinitionsPart!.Styles!.Descendants<RunFonts>()), f => f.EastAsia is not null);
    }
}
