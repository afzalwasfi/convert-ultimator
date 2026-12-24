using System.Net;
using System.Net.Sockets;
using ConvertUltimator.Core;
using ConvertUltimator.Core.Converters.Documents;
using ConvertUltimator.Core.Converters.Documents.Office;
using ConvertUltimator.Core.Formats;
using DocumentFormat.OpenXml.Packaging;
using ImageMagick;
using SkiaSharp;
using UglyToad.PdfPig;

namespace ConvertUltimator.Tests;

/// <summary>Every pair, in a few classes that run side by side.</summary>
public sealed class DocumentPairTests : OfficeTestBase
{
    public static TheoryData<string, string> Pairs() => [.. Offered.Where(p => p.From is "doc" or "docx" or "odt" or "rtf")];

    [Theory]
    [MemberData(nameof(Pairs))]
    public Task Every_pair_keeps_its_contents(string from, string to) => Check(from, to);
}

public sealed class TextPairTests : OfficeTestBase
{
    public static TheoryData<string, string> Pairs() => [.. Offered.Where(p => p.From is "txt" or "md" or "html" or "epub")];

    [Theory]
    [MemberData(nameof(Pairs))]
    public Task Every_pair_keeps_its_contents(string from, string to) => Check(from, to);
}

public sealed class TableAndSlidePairTests : OfficeTestBase
{
    public static TheoryData<string, string> Pairs() => [.. Offered.Where(p => FileFormats.Get(p.From).Group is FormatGroup.Spreadsheet or FormatGroup.Presentation)];

    [Theory]
    [MemberData(nameof(Pairs))]
    public Task Every_pair_keeps_its_contents(string from, string to) => Check(from, to);
}

/// <summary>Word, Excel, PowerPoint and OpenDocument files, all through the app's own engine.</summary>
public abstract class OfficeTestBase : IDisposable
{
    private static readonly string[] Pictures = ["jpg", "png", "webp", "tiff"];

    /// <summary>Everything the converter should offer, written down apart from it so that nothing goes missing unnoticed.</summary>
    protected static readonly IReadOnlyList<(string From, string To)> Offered =
    [
        .. All(["txt", "md", "html", "epub"], ["pdf", "odt", "rtf", .. Pictures]),
        .. All(["docx"], ["pdf", "odt", "rtf", .. Pictures]),
        .. All(["doc", "odt", "rtf"], ["pdf", "docx", "odt", "rtf", "txt", "html", "md", "epub", .. Pictures]),
        .. All(["csv", "tsv", "xlsx"], ["pdf", "xls", "ods"]),
        .. All(["xls", "ods"], ["pdf", "xlsx", "xls", "ods", "csv", "tsv", "html", "md"]),
        .. All(["pptx", "ppt", "odp"], ["pdf", "pptx", "odp", .. Pictures]),
    ];

    private protected static readonly OfficeConverter Office = new(NullAppLog.Instance);

    protected string Folder { get; } = Directory.CreateTempSubdirectory("cu-office-").FullName;

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        Directory.Delete(Folder, recursive: true);
        GC.SuppressFinalize(this);
    }

    private static IEnumerable<(string, string)> All(string[] sources, string[] targets) => from f in sources from t in targets where f != t select (f, t);

    protected async Task<string> Source(string format)
    {
        var text = new TextConverter(NullAppLog.Instance);
        var path = Path.Combine(Directory.CreateDirectory(Path.Combine(Folder, "source " + format)).FullName, "-sample 1." + format);
        async Task<string> Make(string from)
        {
            File.Move((await OfficeSamples.Convert(text, await Source(from), format, Folder)).Outputs[0], path);
            return path;
        }

        switch (format)
        {
            case "md": return OfficeSamples.Write(Path.GetDirectoryName(path)!, "-sample 1.md", OfficeSamples.Markdown);
            case "csv": return OfficeSamples.Write(Path.GetDirectoryName(path)!, "-sample 1.csv", $"Fruit,Code,Price\r\nApples,00123,1.50\r\n{OfficeSamples.Arabic},{OfficeSamples.Chinese},2026-12-24\r\n");
            case "xlsx": return OfficeSamples.Workbook(path, ("First", $"""<row r="1"><c r="A1" t="s"><v>0</v></c><c r="B1" t="inlineStr"><is><t>Code</t></is></c></row><row r="2"><c r="A2" t="s"><v>1</v></c><c r="B2" t="inlineStr"><is><t>00123</t></is></c><c r="C2"><v>1.5</v></c></row><row r="3"><c r="A3" t="inlineStr"><is><t>{OfficeSamples.Arabic}</t></is></c><c r="B3" t="inlineStr"><is><t>{OfficeSamples.Chinese}</t></is></c><c r="C3" s="1"><v>46380</v></c></row>"""));
            case "pptx": return OfficeSamples.Slides(path);
            case "txt" or "html" or "docx" or "epub": return await Make("md");
            case "tsv": return await Make("csv");
            case "rtf": return OfficeSamples.Rtf(path);
            case "odt" or "ods" or "odp": return OfficeSamples.Open(path);

            // The app doesn't write these, so another program made them once from the same samples.
            default:
                File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Office", "sample." + format), path);
                return path;
        }
    }

    protected async Task Check(string from, string to)
    {
        var made = await OfficeSamples.Convert(Office, await Source(from), to, Folder);
        Assert.All(made.Outputs, o => Assert.Equal("." + to, Path.GetExtension(o)));
        var kind = FileFormats.Get(from).Group;
        if (FileFormats.Get(to).Group == FormatGroup.Image)
        {
            Assert.Equal(kind == FormatGroup.Presentation ? 2 : 1, kind == FormatGroup.Presentation ? made.Outputs.Count : Math.Min(1, made.Outputs.Count));
            using var picture = new MagickImage(OfficeSamples.Bytes(made.Outputs[0]));
            Assert.Equal(FileFormats.Get(to).Id, picture.Format switch { MagickFormat.Jpeg => "jpg", var f => f.ToString().ToLowerInvariant() });
            if (kind == FormatGroup.Presentation)
            {
                // Both samples are 13.33 inches wide.
                Assert.Equal((2000u, 1125u), (picture.Width, picture.Height));
                using var pixels = picture.GetPixels();
                var blue = pixels.GetPixel(20, 900).ToColor()!;
                Assert.True(blue.B > 150 && blue.R < 80, blue.ToString());
            }
            else
            {
                Assert.InRange(picture.Width, 1200u, 1300u);
                Assert.True(picture.TotalColors > 10);
            }

            return;
        }

        var (words, count) = await Words(made.Outputs[0]);
        string[] expected = kind switch
        {
            FormatGroup.Presentation => ["Opening slide", "Closing"],
            FormatGroup.Spreadsheet => ["Fruit", "Apples", "00123", "1.5", OfficeSamples.Chinese, "24"],
            _ => ["Quarterly report", "bold words", "Nested point", "Second chapter", "Wise words", "Apples", "1.50", "indented();", OfficeSamples.Chinese],
        };
        Assert.All(expected, w => Assert.Contains(w, words, StringComparison.Ordinal));

        // A PDF holds the drawn shapes of Arabic letters, in the order they are drawn.
        if (to != "pdf")
        {
            Assert.Contains(OfficeSamples.Arabic, words, StringComparison.Ordinal);
            Assert.True(kind != FormatGroup.Document || words.Contains(OfficeSamples.Urdu, StringComparison.Ordinal));
        }

        Assert.True(kind != FormatGroup.Presentation || count == 2);
    }

    /// <summary>The text of any result: PDF with PdfPig, the rest by going back through formats that have their own tests.</summary>
    protected async Task<(string Text, int Pages)> Words(string path)
    {
        var format = Path.GetExtension(path)[1..];
        if (format == "pdf")
        {
            using var pdf = PdfDocument.Open(path);

            // With and without spaces: Chinese has none, but its wide letters look as if they had.
            return (string.Join('\n', pdf.GetPages().SelectMany(p => new[] { string.Join(' ', p.GetWords().Select(w => w.Text)), string.Concat(p.Letters.Select(l => l.Value.Trim())) })), pdf.NumberOfPages);
        }

        var text = new TextConverter(NullAppLog.Instance);
        switch (format)
        {
            case "txt" or "html" or "md" or "csv" or "tsv":
                var plain = await File.ReadAllTextAsync(path, Ct);
                return (format == "html" ? WebUtility.HtmlDecode(plain.Replace("&nbsp;", " ", StringComparison.Ordinal)) : plain, 1);
            case "docx" or "epub":
                return await Words((await OfficeSamples.Convert(text, path, "txt", Folder)).Outputs[0]);
            case "xlsx":
                return await Words((await OfficeSamples.Convert(text, path, "tsv", Folder)).Outputs[0]);
            case "xls":
                return await Words((await OfficeSamples.Convert(Office, path, "tsv", Folder)).Outputs[0]);
            case "pptx":
                using (var slides = PresentationDocument.Open(path, false))
                {
                    var all = slides.PresentationPart!.SlideParts.ToList();
                    return (string.Join('\n', all.Select(s => s.Slide!.InnerText)), all.Count);
                }

            case "odt" or "ods" or "odp":
                var xml = System.Xml.Linq.XDocument.Parse(OfficeSamples.Part(path, "content.xml"));
                return (string.Join('\n', xml.Descendants().Where(e => e.Name.LocalName is "p" or "h").Select(e => string.Concat(e.DescendantNodes().Select(n => n switch
                {
                    System.Xml.Linq.XText t => t.Value,
                    System.Xml.Linq.XElement { Name.LocalName: "s" } => " ",
                    _ => string.Empty,
                })))), xml.Descendants().Count(e => e.Name.LocalName == "page"));
            case "rtf":
                return (Rtf(await File.ReadAllTextAsync(path, Ct)), 1);
            default:
                throw new ArgumentException(format, nameof(path));
        }
    }

    private static string Rtf(string rtf)
    {
        var text = System.Text.RegularExpressions.Regex.Replace(rtf, @"\\u(-?\d+)\s?((\\'[0-9a-f]{2})+|\?)?", m => ((char)(short)int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)).ToString());
        text = System.Text.RegularExpressions.Regex.Replace(text, @"\\'([0-9a-f]{2})", m => ((char)Convert.ToByte(m.Groups[1].Value, 16)).ToString());
        return System.Text.RegularExpressions.Regex.Replace(text, @"\\[a-z]+-?\d* ?|[{}\r\n]", string.Empty);
    }
}

public sealed class OfficeTests : OfficeTestBase
{
    [Fact]
    public void Offers_exactly_the_pairs_that_are_tested()
    {
        var offered = from f in FileFormats.All from t in FileFormats.All where Office.Score(f, t, new ConvertOptions()) > 0 select (f.Id, t.Id);
        Assert.Equal(Offered.Order(), offered.Order());
    }

    [Fact]
    public async Task A_link_in_a_document_is_never_followed()
    {
        using var web = new TcpListener(IPAddress.Loopback, 0);
        web.Start();
        var local = Path.Combine(Folder, "secret.png");
        await File.WriteAllBytesAsync(local, OfficeSamples.Photo(300, 200, MagickFormat.Png), Ct);
        string Page(string link) => $"<html><body background=\"{link}\"><p>hello</p><img src=\"{link}\" width=300 height=200></body></html>";
        var links = new[] { $"http://127.0.0.1:{((IPEndPoint)web.LocalEndpoint).Port}/a.png", new Uri(local).AbsoluteUri, local };
        foreach (var (link, i) in links.Select((l, i) => (l, i)))
        {
            foreach (var name in new[] { $"{i}.html", $"{i}.doc" })
            {
                var pdf = (await OfficeSamples.Convert(Office, OfficeSamples.Write(Folder, name, Page(link)), "pdf", Folder)).Outputs[0];
                Assert.Contains("hello", (await Words(pdf)).Text, StringComparison.Ordinal);
                using var picture = SKBitmap.Decode(await File.ReadAllBytesAsync((await OfficeSamples.Convert(new PdfConverter(NullAppLog.Instance), pdf, "png", Folder)).Outputs[0], Ct));
                Assert.DoesNotContain(picture.Pixels, p => p.Red > 180 && p.Green < 90 && p.Blue < 90);
            }
        }

        Assert.False(web.Pending());
    }

    [Theory]
    [InlineData("page.xls", "<html><body><table><tr><th rowspan=2>Fruit</th><th>Code</th></tr><tr><td>Apples</td></tr></table></body></html>", "csv", "Fruit,Code")]
    [InlineData("tabs.xls", "Fruit\tCode\nApples\t00123\n", "csv", "Apples,00123")]
    [InlineData("page.doc", "<html><body><p>Fruit <b>Apples</b></p></body></html>", "txt", "Fruit Apples")]
    [InlineData("rich.doc", "{\\rtf1\\ansi Fruit \\b Apples\\b0\\par}", "txt", "Fruit Apples")]
    [InlineData("plain.doc", "Fruit Apples", "txt", "Fruit Apples")]
    public async Task What_is_inside_counts_and_not_the_name(string name, string content, string to, string expected)
    {
        var made = await OfficeSamples.Convert(Office, OfficeSamples.Write(Folder, name, content), to, Folder);
        Assert.Contains(expected, await File.ReadAllTextAsync(made.Outputs[0], Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Signs_of_old_fonts_become_letters_that_every_program_shows()
    {
        const string rtf = "{\\rtf1\\ansi{\\fonttbl{\\f0 Arial;}{\\f1\\fcharset2 Monotype Sorts;}{\\f2\\fcharset2 Wingdings;}}{\\f1 3}{\\f2\\'fc} Fruit\\par}";
        var made = await OfficeSamples.Convert(Office, OfficeSamples.Write(Folder, "signs.rtf", rtf), "txt", Folder);
        Assert.Contains("\u2713\u2714 Fruit", await File.ReadAllTextAsync(made.Outputs[0], Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Newer_files_under_an_older_name_are_read()
    {
        foreach (var (real, name) in new[] { ("docx", "a.doc"), ("xlsx", "a.xls"), ("pptx", "a.ppt") })
        {
            var path = Path.Combine(Folder, name);
            File.Copy(await Source(real), path);
            Assert.True(new FileInfo((await OfficeSamples.Convert(Office, path, "pdf", Folder)).Outputs[0]).Length > 1000);
        }
    }

    [Fact]
    public async Task Files_that_cannot_be_read_say_why()
    {
        async Task<string> Why(string name, byte[] content)
        {
            var path = Path.Combine(Folder, name);
            await File.WriteAllBytesAsync(path, content, Ct);
            return (await Assert.ThrowsAsync<ConversionException>(() => OfficeSamples.Convert(Office, path, "pdf", Folder))).Message;
        }

        Assert.Contains("password", await Why("locked.docx", OfficeSamples.Compound("EncryptedPackage", new byte[5000])), StringComparison.Ordinal);
        foreach (var format in new[] { "doc", "docx", "odt", "xls", "xlsx", "ods", "ppt", "pptx", "odp" })
        {
            Assert.Contains("damaged", await Why("zip." + format, [.. "PK\x3\x4"u8, .. new byte[500]]), StringComparison.Ordinal);
            Assert.Contains("damaged", await Why("compound." + format, OfficeSamples.Compound("Nothing", new byte[5000])), StringComparison.Ordinal);
            Assert.Contains("damaged", await Why("picture." + format, OfficeSamples.Photo(30, 30, MagickFormat.Png)), StringComparison.Ordinal);
            Assert.Contains("damaged", await Why("empty." + format, []), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Slides_can_be_made_smaller_and_cropped()
    {
        var source = await Source("pptx");
        var fit = await OfficeSamples.Convert(Office, source, "jpg", Folder, new ConvertOptions(Resize: ResizeMode.Fit, Width: 800, Quality: 60));
        var fill = await OfficeSamples.Convert(Office, source, "png", Folder, new ConvertOptions(Resize: ResizeMode.Fill, Width: 500, Height: 500));
        var (a, b) = (new MagickImageInfo(OfficeSamples.Bytes(fit.Outputs[0])), new MagickImageInfo(OfficeSamples.Bytes(fill.Outputs[0])));
        Assert.Equal((800u, 450u, 500u, 500u), (a.Width, a.Height, b.Width, b.Height));
    }

    [Fact]
    public async Task A_smaller_PDF_has_smaller_pictures_and_the_same_words()
    {
        var folder = Directory.CreateDirectory(Path.Combine(Folder, "smaller")).FullName;
        var photo = Convert.ToBase64String(OfficeSamples.Noise(1600, 1000, SKEncodedImageFormat.Jpeg));
        var source = OfficeSamples.Write(folder, "a.md", $"# Quarterly report\n\n![x](data:image/jpeg;base64,{photo})");
        async Task<string> Pdf(string from, ConvertOptions options) => (await OfficeSamples.Convert(Office, from, "pdf", folder, options)).Outputs[0];
        var made = await Task.WhenAll(
            Pdf(source, new ConvertOptions()),
            Pdf(source, new ConvertOptions(Compress: true)),
            Pdf(source, new ConvertOptions(Quality: 30)),
            Pdf(await Source("xlsx"), new ConvertOptions(Compress: true)),
            Pdf(await Source("pptx"), new ConvertOptions(Compress: true)));
        string[] words = ["Quarterly report", "Quarterly report", "Quarterly report", "Apples", "Opening slide"];
        for (var i = 0; i < made.Length; i++)
        {
            Assert.Contains(words[i], (await Words(made[i])).Text, StringComparison.Ordinal);
        }

        var sizes = made.Take(3).Select(m => new FileInfo(m).Length).ToList();
        Assert.True(sizes[1] < sizes[0] * 0.8 && sizes[2] < sizes[0] * 0.8, string.Join(", ", sizes));
    }

    [Theory]
    [InlineData("WordDocument", "locked.doc")]
    [InlineData("Workbook", "locked.xls")]
    [InlineData("EncryptedSummary", "locked.ppt")]
    [InlineData("EncryptedPackage", "locked.xlsx")]
    public async Task Sees_passwords(string stream, string name)
    {
        var folder = Directory.CreateTempSubdirectory("cu-pass-").FullName;
        try
        {
            foreach (var locked in new[] { true, false })
            {
                var content = new byte[5000];
                if (stream == "WordDocument")
                {
                    content[11] = locked ? (byte)1 : (byte)0;
                }
                else if (stream == "Workbook")
                {
                    ((ReadOnlySpan<byte>)[9, 8, 2, 0, 0, 0, locked ? (byte)0x2F : (byte)0x42, 0, 2, 0, 0, 0, 10, 0]).CopyTo(content);
                }

                var path = Path.Combine(folder, name);
                await File.WriteAllBytesAsync(path, OfficeSamples.Compound(locked || stream is "WordDocument" or "Workbook" ? stream : "Other", content), Ct);
                Assert.Equal(locked, PasswordCheck.IsLocked(path));
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
