using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using ConvertUltimator.Core;
using ConvertUltimator.Core.Converters.Documents;
using ConvertUltimator.Core.Converters.Documents.Pdf;
using ConvertUltimator.Core.Engine;
using ConvertUltimator.Core.Formats;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using DocumentFormat.OpenXml.Validation;
using ImageMagick;
using UglyToad.PdfPig;

namespace ConvertUltimator.Tests;

/// <summary>Everything a PDF can become, and PDFs made smaller or joined.</summary>
public sealed class PdfTests : IDisposable
{
    private static readonly string[] Formats = ["docx", "pptx", "txt", "html", "md", "rtf", "xlsx", "csv", "png", "jpg", "webp", "tiff"];
    private static readonly string[][] Prices = [["Fruit", "Count", "Price"], ["Apples, red", "12", "3.50"], ["Pears", "7", "2.25"], ["Plums", "0140", "11.00"]];

    private readonly string _folder = Directory.CreateTempSubdirectory("cu-pdf-").FullName;

    public PdfTests() => PdfFixture.NeedsFont("Arial");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    /// <summary>Two pages: a heading, text with an accent, a table; then more text.</summary>
    private string Sample(string name = "sample.pdf")
    {
        using var pdf = new PdfFixture(author: "Ada Lovelace");
        pdf.Heading("Fruit & more", 20).Paragraph("Café prices for <every> day. " + PdfFixture.Prose(1)).Table(Prices, [150, 80, 80]).Paragraph(PdfFixture.Prose(2));
        pdf.NewPage().Paragraph(PdfFixture.Prose(3)).Paragraph(PdfFixture.Prose(4));
        return pdf.Save(_folder, name);
    }

    private async Task<(ConversionOutput Output, string Path)> ConvertAsync(string to, ConvertOptions? options = null, params string[] inputs) =>
        await PdfFixture.ConvertAsync(_folder, inputs, to, options, Ct);

    private static List<string> PageTexts(string path)
    {
        using var document = PdfDocument.Open(path);
        return [.. document.GetPages().Select(p => p.Text)];
    }

    // ---- Every pair, through the engine ----

    public static TheoryData<string> Targets => [.. Formats];

    [Theory]
    [MemberData(nameof(Targets))]
    public async Task Pdf_becomes(string to)
    {
        var source = Sample();
        var before = SHA256.HashData(await File.ReadAllBytesAsync(source, Ct));
        var out_ = Path.Combine(_folder, "out");
        var engine = new ConversionEngine([new PdfConverter(NullAppLog.Instance)], NullAppLog.Instance, Path.Combine(_folder, "temp"));
        JobReport? last = null;
        await engine.RunAsync([new SourceFile(source, FileFormats.Get("pdf"), new FileInfo(source).Length)], FileFormats.Get(to), new ConvertOptions(), new OutputPlace(out_), r => last = r, Ct);
        Assert.True(last!.Stage == JobStage.Done, last.Message);
        Assert.Equal(before, SHA256.HashData(await File.ReadAllBytesAsync(source, Ct)));

        var files = Directory.EnumerateFiles(out_, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToList();
        if (to is "png" or "jpg" or "webp" or "tiff")
        {
            Assert.Equal(2, files.Count);
            foreach (var file in files)
            {
                using var image = new MagickImage(OfficeSamples.Bytes(file));
                Assert.InRange((int)image.Width, 1239, 1241);
                Assert.InRange((int)image.Height, 1753, 1755);
                Assert.Equal(to switch { "png" => MagickFormat.Png, "jpg" => MagickFormat.Jpeg, "webp" => MagickFormat.WebP, _ => MagickFormat.Tiff }, image.Format);

                // White paper with black letters on it.
                Assert.True(image.GetPixels().GetPixel(5, 5).ToColor()!.R > 250);
                image.Crop(new MagickGeometry(150, 150, 900, 200));
                Assert.InRange(image.Statistics().Composite().Mean, 130, 252);
            }

            return;
        }

        var path = Assert.Single(files);
        Assert.Equal("sample." + to, Path.GetFileName(path));
        if (to == "docx")
        {
            using var word = WordprocessingDocument.Open(path, false);
            Assert.Contains("Café prices for <every> day.", word.MainDocumentPart!.Document!.InnerText, StringComparison.Ordinal);
            return;
        }

        if (to == "pptx")
        {
            using var show = PresentationDocument.Open(path, false);
            Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(show, Ct).Select(e => e.Description));
            var slides = show.PresentationPart!.SlideParts.Select(s => s.Slide!.InnerText).ToList();
            Assert.Equal(2, slides.Count);
            Assert.Contains(slides, t => t.Contains("Café prices for <every> day.", StringComparison.Ordinal) && t.Contains("Apples, red", StringComparison.Ordinal));
            return;
        }

        if (to == "xlsx")
        {
            using var book = SpreadsheetDocument.Open(path, false);
            Assert.Empty(new OpenXmlValidator(FileFormatVersions.Microsoft365).Validate(book, Ct).Select(e => e.Description));
            Assert.Single(book.WorkbookPart!.Workbook!.Descendants<Sheet>());
            var cells = book.WorkbookPart.WorksheetParts.Single().Worksheet!.Descendants<Cell>().ToDictionary(c => c.CellReference!.Value!);
            Assert.Equal("Apples, red", cells["A2"].InnerText);

            // Numbers can be added up; a code that starts with a zero stays as it is.
            Assert.Equal(3.5, double.Parse(cells["C2"].CellValue!.Text, System.Globalization.CultureInfo.InvariantCulture));
            Assert.True(cells["C2"].DataType is null || cells["C2"].DataType!.Value == CellValues.Number);
            Assert.Equal("0140", cells["B4"].InnerText);
            return;
        }

        var text = await File.ReadAllTextAsync(path, Ct);
        switch (to)
        {
            case "txt":
                Assert.Contains("Fruit & more", text, StringComparison.Ordinal);
                Assert.Contains("Café prices for <every> day. " + PdfFixture.Prose(1), text, StringComparison.Ordinal);
                Assert.True(text.IndexOf(PdfFixture.Prose(2), StringComparison.Ordinal) < text.IndexOf(PdfFixture.Prose(3), StringComparison.Ordinal));
                break;
            case "html":
                Assert.StartsWith("<!DOCTYPE html>", text, StringComparison.OrdinalIgnoreCase);
                Assert.Matches("<h1[^>]*>.*Fruit &amp; more.*</h1>", text);
                Assert.Contains("Café prices for &lt;every&gt; day.", text, StringComparison.Ordinal);
                Assert.Equal(4, Regex.Count(text, "<tr"));
                break;
            case "md":
                Assert.StartsWith("# Fruit & more", text, StringComparison.Ordinal);
                Assert.Contains("| Apples, red | 12 | 3.50 |", text, StringComparison.Ordinal);
                Assert.Contains("<table>", Markdig.Markdown.ToHtml(text, Markdig.MarkdownExtensions.UsePipeTables(new Markdig.MarkdownPipelineBuilder()).Build()), StringComparison.Ordinal);
                Assert.Contains(PdfFixture.Prose(4), text, StringComparison.Ordinal);
                break;
            case "rtf":
                Assert.StartsWith(@"{\rtf1", text, StringComparison.Ordinal);
                Assert.Equal(text.Count(c => c == '{'), text.Count(c => c == '}'));
                Assert.Contains("prices for <every> day.", text, StringComparison.Ordinal);
                Assert.Contains(@"Caf\u233", text, StringComparison.Ordinal);
                Assert.Equal(4, Regex.Count(text, @"\\row\b"));
                break;
            case "csv":
                Assert.Equal("Fruit,Count,Price\r\n\"Apples, red\",12,3.50\r\nPears,7,2.25\r\nPlums,0140,11.00", text.Trim());
                break;
        }
    }

    [Fact]
    public void Only_claims_what_it_can_do()
    {
        var converter = new PdfConverter(NullAppLog.Instance);
        var pdf = FileFormats.Get("pdf");
        Assert.Equal(Formats.Order(), FileFormats.All.Where(f => converter.Score(pdf, f, new ConvertOptions()) > 0).Select(f => f.Id).Order());
        Assert.All(FileFormats.All.Where(f => f != pdf), f => Assert.Equal(0, converter.Score(f, FileFormats.Get("docx"), new ConvertOptions())));
        Assert.All(new ConvertOptions[] { new(Compress: true), new(MergeIntoOne: true), new(RemoveMetadata: true), new(TargetBytes: 1) }, o => Assert.True(converter.Score(pdf, pdf, o) > 0));
    }

    // ---- Tables ----

    [Fact]
    public async Task Every_table_gets_its_own_sheet_or_file()
    {
        using var pdf = new PdfFixture();
        pdf.Table(Prices, [150, 80, 80]).Paragraph(PdfFixture.Prose(5)).Table([["Town", "People"], ["Berlin", "3,700,000"]], [100, 100]);
        var source = pdf.Save(_folder);
        var (_, xlsx) = await ConvertAsync("xlsx", null, source);
        using (var book = SpreadsheetDocument.Open(xlsx, false))
        {
            Assert.Equal(2, book.WorkbookPart!.Workbook!.Descendants<Sheet>().Count());
        }

        var (csv, _) = await ConvertAsync("csv", null, source);
        Assert.Equal(2, csv.Outputs.Count);
        Assert.Contains("Berlin,\"3,700,000\"", await File.ReadAllTextAsync(csv.Outputs[1], Ct), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("xlsx")]
    [InlineData("csv")]
    public async Task Says_when_there_is_no_table(string to)
    {
        using var pdf = new PdfFixture();
        pdf.Paragraph(PdfFixture.Prose(6)).Paragraph(PdfFixture.Prose(7));
        var error = await Assert.ThrowsAsync<ConversionException>(() => ConvertAsync(to, null, pdf.Save(_folder)));
        Assert.Equal("There is no table in this PDF to put in a spreadsheet.", error.Message);
    }

    // ---- Pictures ----

    [Theory]
    [InlineData(ResizeMode.Percent, 50, 0, 620, 877)]
    [InlineData(ResizeMode.Fit, 300, 300, 212, 300)]
    [InlineData(ResizeMode.Fill, 400, 300, 400, 300)]
    public async Task Pages_are_drawn_at_the_wanted_size(ResizeMode mode, int width, int height, int expectedWidth, int expectedHeight)
    {
        var (output, _) = await ConvertAsync("png", new ConvertOptions(Resize: mode, Width: width, Height: height), Sample());
        using var image = new MagickImage(OfficeSamples.Bytes(output.Outputs[0]));
        Assert.InRange((int)image.Width, expectedWidth - 1, expectedWidth + 1);
        Assert.InRange((int)image.Height, expectedHeight - 1, expectedHeight + 1);
    }

    [Fact]
    public async Task Quality_draws_more_detail_and_a_wanted_size_less()
    {
        var source = Sample();
        using var fine = new MagickImage(OfficeSamples.Bytes((await ConvertAsync("jpg", new ConvertOptions(Quality: 100), source)).Output.Outputs[0]));
        Assert.Equal(2480, (int)fine.Width, 2.0);
        var (small, _) = await ConvertAsync("jpg", new ConvertOptions(TargetBytes: 120_000), source);
        Assert.All(small.Outputs, o => Assert.InRange(new FileInfo(o).Length, 1000, 120_000));
    }

    // ---- PDF to PDF ----

    private string WithPhoto(string name, int seed = 1, bool text = true)
    {
        var jpg = Path.Combine(_folder, $"photo{seed}.jpg");
        var random = new Random(seed);
        var pixels = new byte[1200 * 900 * 3];
        for (var i = 0; i < pixels.Length; i++)
        {
            // Soft colours with the grain of a real camera.
            pixels[i] = (byte)(128 + (90 * Math.Sin((i % 3600 / 700.0) + (i % 3))) + random.Next(-12, 12));
        }

        using (var image = new MagickImage())
        {
            image.ReadPixels(pixels, new PixelReadSettings(1200, 900, StorageType.Char, PixelMapping.RGB));
            image.Quality = 97;
            var exif = new ExifProfile();
            exif.SetValue(ExifTag.Artist, "Secret Person");
            image.SetProfile(exif);
            image.Write(jpg);
        }

        using var pdf = new PdfFixture(author: "Ada Lovelace");
        (text ? pdf.Paragraph(PdfFixture.Prose(seed)) : pdf).Picture(jpg, 72, 300, 300, 225);
        return pdf.Save(_folder, name);
    }

    [Fact]
    public async Task Compressing_makes_pictures_smaller_and_keeps_the_text()
    {
        var source = WithPhoto("photo.pdf");
        var (_, result) = await ConvertAsync("pdf", new ConvertOptions(Compress: true), source);
        Assert.True(new FileInfo(result).Length < new FileInfo(source).Length / 2, $"{new FileInfo(source).Length} to {new FileInfo(result).Length}");
        Assert.Equal(PageTexts(source), PageTexts(result));
        using (var document = PdfDocument.Open(result))
        {
            // 300 points at 150 dots for each inch.
            Assert.Equal((625, 469), Assert.Single(document.GetPage(1).GetImages().Select(i => (i.WidthInSamples, i.HeightInSamples))));
        }

        // Chrome's reader sees the same page.
        var small = new ConvertOptions(Resize: ResizeMode.Percent, Width: 40);
        using var before = new MagickImage(OfficeSamples.Bytes((await ConvertAsync("png", small, source)).Path));
        using var after = new MagickImage(OfficeSamples.Bytes((await ConvertAsync("png", small, result)).Path));
        before.Blur(0, 2);
        after.Blur(0, 2);
        Assert.InRange(before.Compare(after, ErrorMetric.RootMeanSquared), 0, 0.03);
    }

    [Fact]
    public async Task Compressing_aims_for_the_wanted_size()
    {
        var source = WithPhoto("photo.pdf", text: false);
        var (output, result) = await ConvertAsync("pdf", new ConvertOptions(TargetBytes: 40_000), source);
        Assert.InRange(new FileInfo(result).Length, 3_000, 40_000);
        Assert.Null(output.Note);
        Assert.Contains("as small as it gets", (await ConvertAsync("pdf", new ConvertOptions(TargetBytes: 100), source)).Output.Note, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Several_become_one_in_the_order_of_the_list()
    {
        string[] sources = [WithPhoto("b.pdf", 21), Sample("a.pdf"), WithPhoto("c.pdf", 22)];
        var (_, result) = await ConvertAsync("pdf", new ConvertOptions(MergeIntoOne: true), sources);
        Assert.Equal(sources.SelectMany(PageTexts), PageTexts(result));
        var (pictures, _) = await ConvertAsync("png", null, result);
        Assert.Equal(4, pictures.Outputs.Count);
        using var last = new MagickImage(OfficeSamples.Bytes(pictures.Outputs[3]));
        using var original = new MagickImage(OfficeSamples.Bytes((await ConvertAsync("png", null, sources[2])).Path));
        Assert.Equal(0, last.Compare(original, ErrorMetric.Absolute));
        using var document = PdfDocument.Open(result);
        Assert.Equal("A test", document.Information.Title);
        Assert.True(string.IsNullOrEmpty(document.Information.Author));
    }

    [Fact]
    public async Task Joined_files_share_what_is_the_same()
    {
        string[] sources = [.. Enumerable.Range(1, 5).Select(i => Sample($"{i}.pdf"))];
        var (_, plain) = await ConvertAsync("pdf", new ConvertOptions(MergeIntoOne: true), sources);
        var (_, small) = await ConvertAsync("pdf", new ConvertOptions(MergeIntoOne: true, Compress: true), sources);
        Assert.True(new FileInfo(small).Length < new FileInfo(plain).Length / 2, $"{new FileInfo(plain).Length} to {new FileInfo(small).Length}");
        Assert.Equal(PageTexts(plain), PageTexts(small));
    }

    [Fact]
    public async Task Details_about_the_author_are_removed()
    {
        var source = WithPhoto("photo.pdf");
        Assert.Contains("Secret Person", Encoding.Latin1.GetString(await File.ReadAllBytesAsync(source, Ct)), StringComparison.Ordinal);
        var (_, result) = await ConvertAsync("pdf", new ConvertOptions(RemoveMetadata: true), source);
        var raw = Encoding.Latin1.GetString(await File.ReadAllBytesAsync(result, Ct));
        Assert.DoesNotContain("Secret Person", raw, StringComparison.Ordinal);
        using (var document = PdfDocument.Open(result))
        {
            Assert.Null(document.Information.Author);
            Assert.Null(document.Information.Title);
            Assert.False(document.TryGetXmpMetadata(out _));
        }

        Assert.Equal(PageTexts(source), PageTexts(result));
        using var word = WordprocessingDocument.Open((await ConvertAsync("docx", new ConvertOptions(RemoveMetadata: true), source)).Path, false);
        Assert.True(string.IsNullOrEmpty(word.PackageProperties.Creator));
    }

    [Fact]
    public void Every_kind_of_value_is_written_as_it_was()
    {
        const string Catalog = @"<< /Type /Catalog /Pages 2 0 R /A#20b /x#28 /S (a\)\\\r\351) /H <FEFF0041> /R -0.5 /L 12345678901 /B true /N null /E [1 [2 (x)] << /K /V >>] >>";
        var path = PdfFixture.Raw(_folder, "values.pdf", Catalog, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>", "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 99 99] >>", "(left behind by an editor)");
        var files = new PdfObjects();
        using (var document = PdfDocument.Open(path))
        {
            files.Catalog = files.Add(document, Ct).Catalog;
        }

        var result = Path.Combine(_folder, "again.pdf");
        files.Save(result, Ct);
        using var again = PdfDocument.Open(result);
        var other = new PdfObjects();
        var catalog = other.Add(again, Ct).Catalog;
        Assert.Equal(Encoding.Latin1.GetString(PdfObjects.Bytes(files.Catalog)), Encoding.Latin1.GetString(PdfObjects.Bytes(catalog)));
        Assert.Contains("/A#20b /x#28", Encoding.Latin1.GetString(PdfObjects.Bytes(catalog)), StringComparison.Ordinal);
        Assert.Equal(2, other.Items.Count);
        Assert.Equal(99, again.GetPage(1).Width);
    }

    [Fact]
    public void Strings_keep_every_byte()
    {
        var hex = Convert.ToHexString([.. Enumerable.Range(0, 256).Select(i => (byte)i)]);
        var octal = string.Concat(Enumerable.Range(0, 256).Select(i => "\\" + Convert.ToString(i, 8).PadLeft(3, '0')));
        var path = PdfFixture.Raw(_folder, "bytes.pdf", $"<< /Type /Catalog /Pages 2 0 R /H <{hex}> /S ({octal}) >>", "<< /Type /Pages /Kids [3 0 R] /Count 1 >>", "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 99 99] >>");
        var files = new PdfObjects();
        using var document = PdfDocument.Open(path);
        var written = PdfObjects.Bytes(files.Add(document, Ct).Catalog.Data["S"]);
        var expected = new List<byte>();
        foreach (var b in Enumerable.Range(0, 256).Select(i => (byte)i))
        {
            expected.AddRange(b switch { (byte)'(' or (byte)')' or (byte)'\\' => [(byte)'\\', b], (byte)'\r' => "\\r"u8.ToArray(), _ => [b] });
        }

        Assert.Equal([(byte)'(', .. expected, (byte)')'], written);
        Assert.Equal(written, PdfObjects.Bytes(files.Add(document, Ct).Catalog.Data["H"]));
    }

    [Fact]
    public async Task Compressing_what_is_small_already_saves_nothing()
    {
        var (_, small) = await ConvertAsync("pdf", new ConvertOptions(Compress: true), Sample());
        JobReport? last = null;
        var engine = new ConversionEngine([new PdfConverter(NullAppLog.Instance)], NullAppLog.Instance, Path.Combine(_folder, "temp"));
        await engine.RunAsync([new SourceFile(small, FileFormats.Get("pdf"), new FileInfo(small).Length)], null, new ConvertOptions(Compress: true), new OutputPlace(Path.Combine(_folder, "out")), r => last = r, Ct);
        Assert.Equal(JobStage.AlreadySmall, last!.Stage);
    }

    // ---- Scans ----

    [Fact]
    public async Task Scan_without_text_says_so()
    {
        var scan = PdfLayoutTests.Scan(_folder, text: false);
        Assert.Equal("This PDF has only pictures of pages and no text to read.", (await Assert.ThrowsAsync<ConversionException>(() => ConvertAsync("txt", null, scan))).Message);
        var mixed = PdfLayoutTests.Scan(_folder);
        var (output, path) = await ConvertAsync("txt", null, mixed);
        Assert.Equal("Typed page with some words.", (await File.ReadAllTextAsync(path, Ct)).Trim());
        Assert.Equal("Scanned pages are left out, because they have no text to read.", output.Note);
    }

    // ---- Passwords, broken and hostile files ----

    /// <summary>The classic 40-bit protection, written by hand.</summary>
    private string Locked(string userPassword)
    {
        const string Content = "BT /F1 12 Tf 72 700 Td (Locked but readable words) Tj ET";
        const int Rights = -44;
        byte[] padding = Convert.FromHexString("28BF4E5E4E758A4164004E56FFFA01082E2E00B6D0683E802F0CA9FE6453697A");
        byte[] Pad(string password) => [.. Encoding.Latin1.GetBytes(password).Concat(padding).Take(32)];
#pragma warning disable CA5351 // The format asks for it.
        byte[] Hash(params byte[] data) => MD5.HashData(data);
#pragma warning restore CA5351
        var id = new byte[16];
        var owner = Rc4(Hash(Pad("owner"))[..5], Pad(userPassword));
        var key = Hash([.. Pad(userPassword), .. owner, .. BitConverter.GetBytes(Rights), .. id])[..5];
        var user = Rc4(key, padding);
        var content = Encoding.Latin1.GetString(Rc4(Hash([.. key, 4, 0, 0, 0, 0])[..10], Encoding.Latin1.GetBytes(Content)));
        var path = PdfFixture.Raw(_folder, "locked.pdf",
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>",
            $"<< /Length {content.Length} >>\nstream\n{content}\nendstream",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
            $"<< /Filter /Standard /V 1 /R 2 /O <{Convert.ToHexString(owner)}> /U <{Convert.ToHexString(user)}> /P {Rights} >>");
        var text = File.ReadAllText(path, Encoding.Latin1).Replace("/Root 1 0 R", $"/Root 1 0 R /Encrypt 6 0 R /ID [<{Convert.ToHexString(id)}> <{Convert.ToHexString(id)}>]", StringComparison.Ordinal);
        File.WriteAllText(path, text, Encoding.Latin1);
        return path;

        static byte[] Rc4(byte[] key, byte[] data)
        {
            var box = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
            for (int i = 0, j = 0; i < 256; i++)
            {
                j = (j + box[i] + key[i % key.Length]) & 255;
                (box[i], box[j]) = (box[j], box[i]);
            }

            var result = new byte[data.Length];
            for (int k = 0, i = 0, j = 0; k < data.Length; k++)
            {
                i = (i + 1) & 255;
                j = (j + box[i]) & 255;
                (box[i], box[j]) = (box[j], box[i]);
                result[k] = (byte)(data[k] ^ box[(box[i] + box[j]) & 255]);
            }

            return result;
        }
    }

    [Theory]
    [InlineData("docx")]
    [InlineData("png")]
    [InlineData("pdf")]
    [InlineData("pptx")]
    public async Task Password_is_asked_for_in_plain_words(string to)
    {
        var error = await Assert.ThrowsAsync<ConversionException>(() => ConvertAsync(to, new ConvertOptions(Compress: true), Locked("secret")));
        Assert.Equal("This PDF needs a password to open. Save a copy without the password and try again.", error.Message);
    }

    [Fact]
    public async Task Pdf_that_opens_without_its_password_can_be_read_but_not_changed()
    {
        var locked = Locked(string.Empty);
        Assert.Equal("Locked but readable words", (await File.ReadAllTextAsync((await ConvertAsync("txt", null, locked)).Path, Ct)).Trim());
        var error = await Assert.ThrowsAsync<ConversionException>(() => ConvertAsync("pdf", new ConvertOptions(Compress: true), locked));
        Assert.Contains("protected against changes", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("docx", "not a pdf at all")]
    [InlineData("png", "not a pdf at all")]
    [InlineData("pdf", "not a pdf at all")]
    [InlineData("docx", "")]
    [InlineData("png", "")]
    [InlineData("pdf", "")]
    [InlineData("pptx", "not a pdf at all")]
    [InlineData("pptx", "")]
    public async Task Broken_file_gets_a_clear_sentence(string to, string content)
    {
        var path = Path.Combine(_folder, "broken.pdf");
        await File.WriteAllTextAsync(path, content, Ct);
        var error = await Assert.ThrowsAsync<ConversionException>(() => ConvertAsync(to, new ConvertOptions(Compress: true), path));
        Assert.Equal("This PDF is damaged and can't be read.", error.Message);
    }

    [Fact]
    public async Task Cut_off_files_never_crash()
    {
        var whole = await File.ReadAllBytesAsync(Sample(), Ct);
        for (var part = 1; part < 10; part++)
        {
            var path = Path.Combine(_folder, "cut.pdf");
            await File.WriteAllBytesAsync(path, whole[..(whole.Length * part / 10)], Ct);
            foreach (var to in new[] { "docx", "pptx", "png", "pdf" })
            {
                try
                {
                    await ConvertAsync(to, new ConvertOptions(Compress: true), path);
                }
                catch (ConversionException)
                {
                }
            }
        }
    }

    [Fact]
    public async Task Too_many_pages_are_refused()
    {
        var path = PdfFixture.Raw(_folder, "many.pdf", "<< /Type /Catalog /Pages 2 0 R >>", $"<< /Type /Pages /Kids [{string.Concat(Enumerable.Repeat("3 0 R ", PdfSource.MaxPages + 1))}] /Count {PdfSource.MaxPages + 1} >>", "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 99 99] >>");
        foreach (var to in new[] { "docx", "pptx", "pdf" })
        {
            Assert.Contains("more than 5000 pages", (await Assert.ThrowsAsync<ConversionException>(() => ConvertAsync(to, new ConvertOptions(Compress: true), path))).Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("docx")]
    [InlineData("pptx")]
    [InlineData("png")]
    [InlineData("pdf")]
    public async Task Stopping_is_quick(string to)
    {
        using var pdf = new PdfFixture();
        for (var i = 0; i < 150; i++)
        {
            pdf.Paragraph(PdfFixture.Prose(i, 300)).Paragraph(PdfFixture.Prose(i, 200)).NewPage();
        }

        var path = pdf.Save(_folder);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var watch = new Stopwatch();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PdfFixture.ConvertAsync(_folder, [path], to, new ConvertOptions(Compress: true), stop.Token, new StopAtOnce(stop, watch)));
        Assert.InRange(watch.ElapsedMilliseconds, 0, 3000);
    }

    /// <summary>Stops the work as soon as it reports something, so however fast the computer is, there is work left to stop.</summary>
    private sealed class StopAtOnce(CancellationTokenSource stop, Stopwatch watch) : IProgress<double>
    {
        public void Report(double value)
        {
            watch.Start();
            stop.Cancel();
        }
    }

    [Fact]
    public async Task Endless_work_ends()
    {
        var output = Path.Combine(_folder, "never.docx");
        var request = new ConversionRequest([Sample()], FileFormats.Get("pdf"), FileFormats.Get("docx"), output, _folder, new ConvertOptions());
        await Assert.ThrowsAsync<TimeoutException>(() => new PdfConverter(NullAppLog.Instance) { Limit = TimeSpan.FromTicks(1) }.ConvertAsync(request, new Progress<double>(), Ct));
    }
}
