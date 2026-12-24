using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using ConvertUltimator.Core;
using ConvertUltimator.Core.Converters.Documents;
using ConvertUltimator.Core.Converters.Documents.Office;
using ConvertUltimator.Core.Engine;
using ConvertUltimator.Core.Formats;
using ConvertUltimator.Core.Infrastructure;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using ImageMagick;
using SkiaSharp;
using UglyToad.PdfPig;

namespace ConvertUltimator.Tests;

/// <summary>
/// Every pair is converted once, all at the same time as the app would do it, because each start of LibreOffice takes seconds.
/// The tests then look at the results.
/// </summary>
public sealed class OfficeRuns : IAsyncDisposable
{
    public const string Missing = "LibreOffice is not installed. Set CU_TEST_SOFFICE to the full path of soffice.";

    private static readonly string[] Pictures = ["jpg", "png", "webp", "tiff", "bmp", "gif", "avif"];

    /// <summary>Everything the converter should offer, written down apart from it so that nothing goes missing unnoticed.</summary>
    public static readonly IReadOnlyList<(string From, string To)> Pairs =
    [
        .. All(["txt", "md", "html", "epub"], ["pdf", "doc", "odt", "rtf"]),
        .. All(["docx"], ["pdf", "doc", "odt", "rtf", .. Pictures]),
        .. All(["doc", "odt", "rtf"], ["pdf", "docx", "doc", "odt", "rtf", "txt", "html", "md", "epub"]),
        .. All(["csv", "tsv"], ["pdf", "xls", "ods"]),
        .. All(["xlsx"], ["pdf", "xls", "ods"]),
        .. All(["xls", "ods"], ["pdf", "xlsx", "xls", "ods", "csv", "tsv", "html", "md"]),
        .. All(["pptx", "ppt", "odp"], ["pdf", "pptx", "ppt", "odp"]),
        .. All(["pptx"], Pictures),
        ("ppt", "png"), ("odp", "png"), ("doc", "png"), ("odt", "jpg"), ("rtf", "png"), ("txt", "png"), ("md", "png"), ("html", "png"), ("epub", "png"),
    ];

    private readonly ConcurrentDictionary<(string, string), Task<ConversionOutput>> _runs = new();
    private readonly ConcurrentDictionary<(string, string), Task<string>> _readable = new();
    private readonly ConcurrentDictionary<string, Task<string>> _sources = new();
    private readonly List<LibreOfficeConverter> _converters = [];

    public OfficeRuns()
    {
        Program = Environment.GetEnvironmentVariable("CU_TEST_SOFFICE") is { Length: > 0 } path && File.Exists(path) ? new OfficeProgram(path, []) : OfficeLocator.Find();

        // Kept between runs, like the app keeps its own: a first start takes far longer.
        Data = Path.Combine(Path.GetTempPath(), "cu-office-test");
        _converters.Add(New("a"));
        _converters.Add(New("b"));
        if (Program is not null)
        {
            // The sources first, so that everything with the same target can go together.
            var sources = Task.WhenAll(Pairs.Select(p => p.From).Distinct().Select(Source));
            foreach (var pair in Pairs)
            {
                _runs[pair] = Task.Run(async () =>
                {
                    await sources;
                    return await RunAsync(pair.From, pair.To);
                });
            }

            // doc and xls can only be read back with LibreOffice, so that is done together as well.
            foreach (var (old, modern) in new[] { ("doc", "docx"), ("xls", "xlsx") })
            {
                var made = Pairs.Where(p => p.To == old).Select(p => (p.From, Run: _runs[p])).ToList();
                foreach (var (source, run) in made)
                {
                    _readable[(source, old)] = Task.Run(async () =>
                    {
                        await Task.WhenAll(made.Select(m => m.Run));
                        return (await OfficeSamples.Convert(_converters[1], (await run).Outputs[0], modern, Folder, ct: CancellationToken.None)).Outputs[0];
                    });
                }
            }
        }
    }

    public OfficeProgram? Program { get; }

    public string Data { get; }

    public string Folder { get; } = Directory.CreateTempSubdirectory("cu-office-").FullName;

    public Task<ConversionOutput> this[string from, string to] => _runs[(from, to)];

    /// <summary>The result, or for doc and xls the same in a format that tests can read.</summary>
    public async Task<string> Readable(string from, string to) => _readable.TryGetValue((from, to), out var read) ? await read : (await this[from, to]).Outputs[0];

    public LibreOfficeConverter Main => _converters[0];

    public LibreOfficeConverter New(string name) => new(new ProcessRunner(), NullAppLog.Instance, () => Program, Path.Combine(Data, name));

    public async ValueTask DisposeAsync()
    {
        foreach (var converter in _converters)
        {
            await converter.DisposeAsync();
        }

        Directory.Delete(Folder, recursive: true);
    }

    private static IEnumerable<(string, string)> All(string[] sources, string[] targets) => from f in sources from t in targets where f != t select (f, t);

    /// <summary>One converter for each kind of target, so both have about the same to do.</summary>
    private LibreOfficeConverter For(string to) => _converters[to is "pdf" or "doc" or "xls" or "ppt" or "ods" ? 0 : 1];

    private async Task<ConversionOutput> RunAsync(string from, string to) =>
        await OfficeSamples.Convert(For(to), await Source(from), to, Folder, ct: CancellationToken.None);

    public Task<string> Source(string format) => _sources.GetOrAdd(format, async f =>
    {
        var text = new TextConverter(NullAppLog.Instance);
        var path = Path.Combine(Directory.CreateDirectory(Path.Combine(Folder, "source " + f)).FullName, "-sample 1." + f);
        async Task<string> Make(IConverter with, string from)
        {
            File.Move((await OfficeSamples.Convert(with, await Source(from), f, Folder, ct: CancellationToken.None)).Outputs[0], path);
            return path;
        }

        switch (f)
        {
            case "md": return OfficeSamples.Write(Path.GetDirectoryName(path)!, "-sample 1.md", OfficeSamples.Markdown);
            case "csv": return OfficeSamples.Write(Path.GetDirectoryName(path)!, "-sample 1.csv", $"Fruit,Code,Price\r\nApples,00123,1.50\r\n{OfficeSamples.Arabic},{OfficeSamples.Chinese},2026-12-24\r\n");
            case "xlsx": return OfficeSamples.Workbook(path, ("First", $"""<row r="1"><c r="A1" t="s"><v>0</v></c><c r="B1" t="inlineStr"><is><t>Code</t></is></c></row><row r="2"><c r="A2" t="s"><v>1</v></c><c r="B2" t="inlineStr"><is><t>00123</t></is></c><c r="C2"><v>1.5</v></c></row><row r="3"><c r="A3" t="inlineStr"><is><t>{OfficeSamples.Arabic}</t></is></c><c r="B3" t="inlineStr"><is><t>{OfficeSamples.Chinese}</t></is></c><c r="C3" s="1"><v>46380</v></c></row>"""));
            case "pptx": return OfficeSamples.Slides(path);
            case "txt" or "html" or "docx" or "epub": return await Make(text, "md");
            case "tsv": return await Make(text, "csv");
            case "rtf": return OfficeSamples.Rtf(path);
            case "odt" or "ods" or "odp": return OfficeSamples.Open(path);

            // Only these three need LibreOffice to be made.
            case "doc": return await Make(_converters[0], "docx");
            case "xls": return await Make(_converters[0], "xlsx");
            default: return await Make(_converters[1], "pptx");
        }
    });
}

public sealed class LibreOfficeTests(OfficeRuns runs) : IClassFixture<OfficeRuns>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string, string> Pairs() => [.. OfficeRuns.Pairs];

    private void Need() => Assert.SkipWhen(runs.Program is null, OfficeRuns.Missing);

    [Theory]
    [MemberData(nameof(Pairs))]
    public async Task Every_pair_keeps_its_contents(string from, string to)
    {
        Need();
        var made = await runs[from, to].WaitAsync(Ct);
        Assert.All(made.Outputs, o => Assert.Equal("." + to, Path.GetExtension(o)));
        Assert.True(to is not ("doc" or "xls" or "ppt") || (await File.ReadAllBytesAsync(made.Outputs[0], Ct))[0] == 0xD0);
        var kind = FileFormats.Get(from).Group;
        if (FileFormats.Get(to).Group == FormatGroup.Image)
        {
            Assert.Equal(kind == FormatGroup.Presentation ? 2 : 1, kind == FormatGroup.Presentation ? made.Outputs.Count : Math.Min(1, made.Outputs.Count));
            using var picture = new MagickImage(made.Outputs[0]);
            Assert.Equal(FileFormats.Get(to).Id, picture.Format switch { MagickFormat.Jpeg => "jpg", MagickFormat.Bmp3 => "bmp", var f => f.ToString().ToLowerInvariant() });
            if (kind == FormatGroup.Presentation)
            {
                Assert.Equal((1920u, 1080u), (picture.Width, picture.Height));
                using var pixels = picture.GetPixels();
                var blue = pixels.GetPixel(20, 1000).ToColor()!;
                Assert.True(blue.B > 150 && blue.R < 80, blue.ToString());
            }
            else
            {
                Assert.InRange(picture.Width, 1200u, 1300u);
                Assert.True(picture.TotalColors > 10);
            }

            return;
        }

        var (words, count) = await Words(await runs.Readable(from, to).WaitAsync(Ct));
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

    [Fact]
    public void Offers_exactly_the_pairs_that_are_tested()
    {
        var converter = new LibreOfficeConverter(new ProcessRunner(), NullAppLog.Instance, () => null);
        string[] pictures = ["jpg", "png", "webp", "tiff", "bmp", "gif", "avif"];
        var offered = from f in FileFormats.All from t in FileFormats.All where converter.Score(f, t, new ConvertOptions()) > 0 select (f.Id, t.Id);
        Assert.Equal(OfficeRuns.Pairs.Where(p => !pictures.Contains(p.To)).Order(), offered.Where(p => !pictures.Contains(p.Item2)).Order());
        Assert.Equal(11 * pictures.Length, offered.Count(p => pictures.Contains(p.Item2)));
    }

    /// <summary>The text of any result: PDF with PdfPig, the rest by going back through formats that have their own tests.</summary>
    private async Task<(string Text, int Pages)> Words(string path)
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
                return await Words((await OfficeSamples.Convert(text, path, "txt", runs.Folder)).Outputs[0]);
            case "xlsx":
                return await Words((await OfficeSamples.Convert(text, path, "tsv", runs.Folder)).Outputs[0]);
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
            case "ppt":
                // Its text is stored as it is, in UTF-16 or single bytes.
                var bytes = await File.ReadAllBytesAsync(path, Ct);
                return (Encoding.Unicode.GetString(bytes) + Encoding.Unicode.GetString(bytes.AsSpan(1..^1)) + Encoding.Latin1.GetString(bytes), 2);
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

    [Fact]
    public async Task A_link_in_a_document_is_never_followed()
    {
        Need();
        using var web = new TcpListener(IPAddress.Loopback, 0);
        web.Start();
        var visits = 0;
        _ = Task.Run(
            async () =>
            {
                while (true)
                {
                    using var visitor = await web.AcceptTcpClientAsync(Ct);
                    Interlocked.Increment(ref visits);
                }
            },
            Ct);
        var folder = Directory.CreateDirectory(Path.Combine(runs.Folder, "links")).FullName;
        var address = $"http://127.0.0.1:{((IPEndPoint)web.LocalEndpoint).Port}/a.png";
        var local = Path.Combine(folder, "secret.png");
        await File.WriteAllBytesAsync(local, OfficeSamples.Photo(300, 200, MagickFormat.Png), Ct);
        string Page(string link) => $"<html><body background=\"{link}\"><p>hello</p><img src=\"{link}\" width=300 height=200></body></html>";
        var http = OfficeSamples.Write(folder, "web.html", Page(address));

        // A web page under a Word name goes to LibreOffice as it is.
        var word = OfficeSamples.Write(folder, "web.doc", Page(address));
        var file = OfficeSamples.Write(folder, "file.doc", Page(new Uri(local).AbsoluteUri));
        var made = await Task.WhenAll(new[] { http, word, file }.Select(p => OfficeSamples.Convert(runs.Main, p, "pdf", runs.Folder)));
        Assert.Equal(0, visits);
        foreach (var output in made.Select(m => m.Outputs[0]))
        {
            Assert.Contains("hello", (await Words(output)).Text, StringComparison.Ordinal);

            // The picture is red; LibreOffice's own replacement isn't.
            var shot = PagePictures.Draw(output, FileFormats.Get("png"), Directory.CreateDirectory(Path.Combine(folder, Guid.NewGuid().ToString("N"))).FullName, false, new ConvertOptions(), new Progress<double>(), Ct)[0];
            using var picture = SKBitmap.Decode(shot);
            Assert.DoesNotContain(picture.Pixels, p => p.Red > 180 && p.Green < 90 && p.Blue < 90);
        }

        // The same page does fetch its background with an ordinary profile, so this test would notice.
        var open = Directory.CreateDirectory(Path.Combine(runs.Data, "open")).FullName;
        await new ProcessRunner().RunAsync(runs.Program!.FileName, [.. runs.Program.Prefix, "-env:UserInstallation=" + new Uri(open).AbsoluteUri, "--headless", "--norestore", "--convert-to", "pdf", "--outdir", folder, word], TimeSpan.FromSeconds(60), Ct);
        Assert.True(visits > 0, "The check itself no longer works.");
    }

    [Fact]
    public async Task One_bad_file_does_not_spoil_the_others()
    {
        Need();
        var folder = Directory.CreateDirectory(Path.Combine(runs.Folder, "bad")).FullName;
        var locked = Path.Combine(folder, "locked.docx");
        await File.WriteAllBytesAsync(locked, Compound("EncryptedPackage", new byte[5000]), Ct);
        var broken = Path.Combine(folder, "broken.odt");
        await File.WriteAllBytesAsync(broken, [.. "PK\x3\x4"u8, .. new byte[500]], Ct);
        var empty = Path.Combine(folder, "empty.doc");
        await File.WriteAllBytesAsync(empty, Compound("Nothing", new byte[5000]), Ct);
        var good = await runs.Source("docx");
        var results = await Task.WhenAll(new[] { locked, good, broken, empty, good }.Select(async p =>
        {
            try
            {
                return (await OfficeSamples.Convert(runs.Main, p, "pdf", runs.Folder)).Outputs.Single();
            }
            catch (ConversionException ex)
            {
                return ex.Message;
            }
        }));
        Assert.Contains("password", results[0], StringComparison.Ordinal);
        Assert.Contains("damaged", results[2], StringComparison.Ordinal);
        Assert.Contains("damaged", results[3], StringComparison.Ordinal);
        Assert.All(new[] { results[1], results[4] }, r => Assert.True(File.Exists(r), r));
    }

    [Fact]
    public async Task Stopping_leaves_no_LibreOffice_running()
    {
        Need();
        var before = Ours();
        await using var converter = runs.New("stopped");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var work = OfficeSamples.Convert(converter, await runs.Source("docx"), "pdf", runs.Folder, ct: stop.Token);
        for (var i = 0; i < 100 && Ours() <= before; i++)
        {
            await Task.Delay(50, Ct);
        }

        Assert.True(Ours() > before, "LibreOffice did not start.");
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work);
        await converter.DisposeAsync();
        Assert.Empty(Directory.GetDirectories(Path.Combine(runs.Data, "stopped", "1"), "job-*"));

        // The profile can be used again at once.
        Assert.True(File.Exists((await OfficeSamples.Convert(runs.New("stopped"), await runs.Source("docx"), "pdf", runs.Folder)).Outputs[0]));

        int Ours() => Directory.Exists(Path.Combine(runs.Data, "stopped", "1")) && Directory.GetDirectories(Path.Combine(runs.Data, "stopped", "1"), "job-*").Length > 0 ? 1 : 0;
    }

    [Fact]
    public async Task Slides_can_be_made_smaller_and_cropped()
    {
        Need();
        var source = await runs.Source("pptx");
        var fit = await OfficeSamples.Convert(runs.Main, source, "jpg", runs.Folder, new ConvertOptions(Resize: ResizeMode.Fit, Width: 800));
        var fill = await OfficeSamples.Convert(runs.Main, source, "png", runs.Folder, new ConvertOptions(Resize: ResizeMode.Fill, Width: 500, Height: 500));
        var (a, b) = (new MagickImageInfo(fit.Outputs[0]), new MagickImageInfo(fill.Outputs[0]));
        Assert.Equal((800u, 450u, 500u, 500u), (a.Width, a.Height, b.Width, b.Height));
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
                await File.WriteAllBytesAsync(path, Compound(locked || stream is "WordDocument" or "Workbook" ? stream : "Other", content), Ct);
                Assert.Equal(locked, PasswordCheck.IsLocked(path));
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // Without a real LibreOffice

    /// <summary>Behaves like soffice: writes a line and a file for each input.</summary>
    private sealed class FakeOffice(Func<string, int, bool> works) : IProcessRunner
    {
        public ConcurrentQueue<IReadOnlyList<string>> Calls { get; } = [];

        public Func<CancellationToken, Task> Between { get; init; } = _ => Task.CompletedTask;

        public async Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct, string? workingDirectory = null, Encoding? outputEncoding = null, Action<string>? onOutput = null)
        {
            Calls.Enqueue(arguments);
            var at = arguments.ToList().IndexOf("--outdir");
            var output = arguments[at + 1];
            var extension = arguments[at - 1].Split(':')[0];
            foreach (var input in arguments.Skip(at + 2))
            {
                var text = await File.ReadAllTextAsync(input, ct);
                await Between(ct);
                if (!works(text, Calls.Count))
                {
                    return new ProcessResult(unchecked((int)0xC0000005), string.Empty, string.Empty);
                }

                var made = Path.Combine(output, Path.GetFileNameWithoutExtension(input) + "." + extension);
                var line = $"convert {input} as a Writer document -> {made} using filter : x\n";
                onOutput?.Invoke(line[..20]);
                onOutput?.Invoke(line[20..]);
                await File.WriteAllTextAsync(made, text + " made", ct);
            }

            return new ProcessResult(0, string.Empty, string.Empty);
        }
    }

    private static async Task<string[]> RunQueue(FakeOffice office, string[] texts, TimeSpan? patience = null)
    {
        var folder = Directory.CreateTempSubdirectory("cu-queue-").FullName;
        try
        {
            await using var queue = new OfficeQueue(office, NullAppLog.Instance, Path.Combine(folder, "data")) { Patience = patience ?? TimeSpan.FromMinutes(1) };
            return await Task.WhenAll(texts.Select(async (text, i) =>
            {
                var input = OfficeSamples.Write(folder, $"{i}.docx", text);
                var output = Path.Combine(folder, $"{i}.pdf");
                try
                {
                    await queue.ConvertAsync(new OfficeProgram("soffice", []), input, "docx", "pdf", output, new Progress<double>(), Ct);
                    return await File.ReadAllTextAsync(output, Ct);
                }
                catch (Exception ex) when (ex is OfficeRefusedException or ConversionException)
                {
                    return ex.GetType().Name;
                }
            }));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Theory]
    [InlineData(20, 1)]
    [InlineData(60, 2)]
    public async Task Files_that_arrive_together_share_a_start(int files, int starts)
    {
        var office = new FakeOffice((_, _) => true);
        var texts = Enumerable.Range(0, files).Select(i => $"file {i}").ToArray();
        Assert.Equal(texts.Select(t => t + " made"), await RunQueue(office, texts));
        Assert.Equal(starts, office.Calls.Count);
    }

    [Fact]
    public async Task A_crash_costs_only_the_file_that_caused_it()
    {
        var office = new FakeOffice((text, _) => text != "bad");
        Assert.Equal(["a made", "b made", nameof(OfficeRefusedException), "c made", "d made"], await RunQueue(office, ["a", "b", "bad", "c", "d"]));
    }

    [Fact]
    public async Task A_crash_that_does_not_come_back_costs_nothing()
    {
        var office = new FakeOffice((text, call) => text != "b" || call > 1);
        Assert.Equal(["a made", "b made", "c made"], await RunQueue(office, ["a", "b", "c"]));
    }

    [Fact]
    public async Task A_file_that_hangs_is_given_up()
    {
        FakeOffice office = null!;
        office = new FakeOffice((_, _) => true) { Between = ct => office.Calls.Last().Any(a => a.EndsWith("0000.docx", StringComparison.Ordinal) && File.ReadAllText(a) == "slow") ? Task.Delay(Timeout.Infinite, ct) : Task.CompletedTask };
        Assert.Equal([nameof(ConversionException), "b made", "c made"], await RunQueue(office, ["slow", "b", "c"], TimeSpan.FromMilliseconds(300)));
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(unchecked((int)0x8A15010C), "declined")]
    [InlineData(unchecked((int)0x800704C7), "declined")]
    [InlineData(unchecked((int)0x8A150008), "internet")]
    [InlineData(5, "code 0x00000005")]
    public async Task Installing_says_what_went_wrong(int code, string? words)
    {
        var runner = new FakeWinget(code);
        var progress = new List<double>();
        var install = OfficeInstaller.InstallAsync(runner, @"C:\winget.exe", new Direct(progress.Add), Ct);
        if (words is null)
        {
            await install;
            Assert.Equal([0.4, 1], progress);
        }
        else
        {
            Assert.Contains(words, (await Assert.ThrowsAsync<ConversionException>(() => install)).Message, StringComparison.Ordinal);
        }

        Assert.Equal(["install", "--id", "TheDocumentFoundation.LibreOffice", "-e"], runner.Arguments!.Take(4));
    }

    private sealed class Direct(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }

    private sealed class FakeWinget(int code) : IProcessRunner
    {
        public IReadOnlyList<string>? Arguments { get; private set; }

        public Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct, string? workingDirectory = null, Encoding? outputEncoding = null, Action<string>? onOutput = null)
        {
            Arguments = arguments;
            onOutput?.Invoke("  \u2588\u2588  175 MB / 350 MB");
            return Task.FromResult(new ProcessResult(code, string.Empty, string.Empty));
        }
    }

    [Fact]
    public async Task Without_LibreOffice_it_asks_for_it()
    {
        await using var converter = new LibreOfficeConverter(new ProcessRunner(), NullAppLog.Instance, () => null);
        Assert.Equal("LibreOffice", converter.NeedsSetup!.Name);
        Assert.Equal(OperatingSystem.IsWindows(), converter.NeedsSetup.InstallAsync is not null);
    }

    /// <summary>Not a check but a measurement; the engine is used as the app does. Set CU_TEST_SPEED to run it.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(20)]
    [InlineData(60)]
    [InlineData(200)]
    public async Task Speed(int files)
    {
        Need();
        Assert.SkipWhen(Environment.GetEnvironmentVariable("CU_TEST_SPEED") is null, "Set CU_TEST_SPEED to measure.");
        var folder = Directory.CreateDirectory(Path.Combine(runs.Folder, $"speed{files}")).FullName;
        await Task.WhenAll(OfficeRuns.Pairs.Select(p => runs[p.From, p.To]));
        var text = OfficeSamples.Write(folder, "a.txt", string.Join("\n\n", Enumerable.Range(0, 60).Select(i => $"Paragraph {i}, some words to lay out on the page.")));
        var docx = (await OfficeSamples.Convert(new TextConverter(NullAppLog.Instance), text, "docx", folder)).Outputs[0];
        var sources = Enumerable.Range(0, files).Select(i =>
        {
            var path = Path.Combine(folder, $"{i}.docx");
            File.Copy(docx, path);
            return new SourceFile(path, FileFormats.Get("docx"), new FileInfo(path).Length);
        }).ToList();
        foreach (var round in new[] { 1, 2 })
        {
            var done = 0;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            await new ConversionEngine([runs.Main], NullAppLog.Instance, Path.Combine(folder, "temp")).RunAsync(sources, FileFormats.Get("pdf"), new ConvertOptions(), new OutputPlace(Path.Combine(folder, "out" + round)), r => Interlocked.Add(ref done, r.Stage == JobStage.Done ? 1 : 0), Ct);
            Assert.Equal(files, done);
            TestContext.Current.SendDiagnosticMessage($"{files} files: {watch.Elapsed.TotalSeconds:0.0} s, {watch.Elapsed.TotalSeconds / files:0.00} s each");
            await File.AppendAllTextAsync(Path.Combine(runs.Data, "speed.txt"), $"{files} files: {watch.Elapsed.TotalSeconds:0.0} s, {watch.Elapsed.TotalSeconds / files:0.00} s each\n", Ct);
        }
    }

    /// <summary>The old Office container with one stream in it.</summary>
    internal static byte[] Compound(string name, byte[] content)
    {
        var sectors = (content.Length + 511) / 512;
        var file = new byte[512 * (3 + sectors)];
        ((ReadOnlySpan<byte>)[0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1]).CopyTo(file);
        void U32(int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(at), value);
        file[30] = 9;
        file[32] = 6;
        U32(44, 1);
        U32(48, 1);
        U32(56, 4096);
        U32(60, 0xFFFFFFFE);
        U32(68, 0xFFFFFFFE);
        file.AsSpan(76, 436).Fill(0xFF);
        U32(76, 0);

        // Sector 0 is the table of chains, 1 the folder, the rest the stream.
        file.AsSpan(512, 512).Fill(0xFF);
        U32(512, 0xFFFFFFFD);
        U32(516, 0xFFFFFFFE);
        for (var i = 0; i < sectors; i++)
        {
            U32(520 + (i * 4), i == sectors - 1 ? 0xFFFFFFFE : (uint)(i + 3));
        }

        void Entry(int at, string title, byte kind, uint child, uint start, uint size)
        {
            Encoding.Unicode.GetBytes(title).CopyTo(file, at);
            BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(at + 64), (ushort)((title.Length + 1) * 2));
            file[at + 66] = kind;
            file[at + 67] = 1;
            U32(at + 68, 0xFFFFFFFF);
            U32(at + 72, 0xFFFFFFFF);
            U32(at + 76, child);
            U32(at + 116, start);
            U32(at + 120, size);
        }

        Entry(1024, "Root Entry", 5, 1, 0xFFFFFFFE, 0);
        Entry(1152, name, 2, 0xFFFFFFFF, 2, (uint)content.Length);
        content.CopyTo(file, 1536);
        return file;
    }
}
