using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using ConvertUltimator.Core;
using ConvertUltimator.Core.Converters.Documents;
using ConvertUltimator.Core.Formats;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using ImageMagick;
using SkiaSharp;

namespace ConvertUltimator.Tests;

public sealed class TextConverterTests : IDisposable
{
    private static readonly string[] Texts = ["txt", "md", "html", "docx", "epub"];

    private readonly string _folder = Directory.CreateTempSubdirectory("cu-text-").FullName;
    private readonly TextConverter _converter = new(NullAppLog.Instance);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    public static TheoryData<string, string> TextPairs() => [.. from f in Texts from t in Texts where f != t select (f, t)];

    private async Task<string> Convert(string input, string to, ConvertOptions? options = null) => Assert.Single((await OfficeSamples.Convert(_converter, input, to, _folder, options)).Outputs);

    private async Task<string> Sample(string format)
    {
        var source = OfficeSamples.Write(_folder, "sample.md", OfficeSamples.Markdown);
        if (format == "md")
        {
            return source;
        }

        var path = Path.Combine(_folder, "sample." + format);
        File.Copy(await Convert(source, format), path);
        return path;
    }

    private async Task<string> Words(string path) => path.EndsWith(".txt", StringComparison.Ordinal) ? await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken) : await Words(await Convert(path, "txt"));

    private static void Validate(string path)
    {
        using OpenXmlPackage package = path.EndsWith(".docx", StringComparison.Ordinal) ? WordprocessingDocument.Open(path, false) : SpreadsheetDocument.Open(path, false);
        Assert.Empty(new OpenXmlValidator(FileFormatVersions.Microsoft365).Validate(package, TestContext.Current.CancellationToken).Select(e => $"{e.Part?.Uri} {e.Path?.XPath}: {e.Description}"));
    }

    /// <summary>The rules of EPUB 3 that readers and shops really reject books for.</summary>
    private static void ValidateBook(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        Assert.Equal("mimetype", zip.Entries[0].FullName);
        Assert.Equal(zip.Entries[0].Length, zip.Entries[0].CompressedLength);
        var parts = zip.Entries.ToDictionary(e => e.FullName, e =>
        {
            using var reader = new StreamReader(e.Open());
            return reader.ReadToEnd();
        });
        Assert.Equal("application/epub+zip", parts["mimetype"]);
        XNamespace opf = "http://www.idpf.org/2007/opf";
        var book = XDocument.Parse(parts["EPUB/content.opf"]).Root!;
        var items = book.Descendants(opf + "item").ToDictionary(i => i.Attribute("id")!.Value, i => i.Attribute("href")!.Value);
        Assert.Equal(items.Values.Order(), parts.Keys.Where(k => k.StartsWith("EPUB/", StringComparison.Ordinal) && k != "EPUB/content.opf").Select(k => k[5..]).Order());
        Assert.All(book.Descendants(opf + "itemref"), i => Assert.Contains(i.Attribute("idref")!.Value, items.Keys));
        var pages = items.Values.Where(i => i.EndsWith(".xhtml", StringComparison.Ordinal)).ToDictionary(i => i, i => XDocument.Parse(parts["EPUB/" + i].Replace("<!DOCTYPE html>", string.Empty, StringComparison.Ordinal)));
        var places = pages.SelectMany(p => p.Value.Descendants().Select(e => e.Attribute("id")?.Value).OfType<string>().Select(id => $"{p.Key}#{id}")).ToList();
        Assert.Equal(places.Count, places.Distinct().Count());
        foreach (var (name, page) in pages)
        {
            foreach (var link in page.Descendants().Attributes("href").Concat(page.Descendants().Attributes("src")).Select(a => a.Value).Where(v => !v.Contains(':', StringComparison.Ordinal)))
            {
                Assert.True(link.Contains('#', StringComparison.Ordinal) ? places.Contains(link) : items.ContainsValue(link), $"{name}: {link}");
            }
        }

        XNamespace html = "http://www.w3.org/1999/xhtml";
        Assert.NotEmpty(pages["nav.xhtml"].Descendants(html + "nav").Descendants(html + "a"));
        XDocument.Parse(parts["EPUB/toc.ncx"]);
    }

    [Theory]
    [MemberData(nameof(TextPairs))]
    public async Task Every_text_pair_keeps_the_words(string from, string to)
    {
        var made = await Convert(await Sample(from), to);
        var words = await Words(made);
        Assert.All(OfficeSamples.Words, w => Assert.Contains(w, words, StringComparison.Ordinal));
        if (to == "docx")
        {
            Validate(made);
        }
        else if (to == "epub")
        {
            ValidateBook(made);
        }
    }

    [Theory]
    [InlineData("html")]
    [InlineData("docx")]
    [InlineData("epub")]
    public async Task Structure_survives_there_and_back(string through)
    {
        var back = await File.ReadAllTextAsync(await Convert(await Sample(through), "md"), TestContext.Current.CancellationToken);
        string[] expected =
        [
            "# Quarterly report", "**bold words**", "*slanted words*", "`code words`", "~~old words~~", "[a link](https://example.com/a?b=1&c=2)",
            "- First point\n  - Nested point\n- Last point", "1. Step one\n2. Step two", "## Second chapter", "> Wise words",
            "| Fruit | Price |\n| --- | ---: |\n| Apples | 1.50 |\n| Pears \\| plums | 2 |", "var x = 1 < 2;\n    indented();", "![A red box](data:image/png;base64,",
        ];
        Assert.All(expected, e => Assert.Contains(e, back, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Word_gets_real_structure()
    {
        using var word = WordprocessingDocument.Open(await Sample("docx"), false);
        var body = word.MainDocumentPart!.Document!.Body!;
        var styles = body.Descendants<DocumentFormat.OpenXml.Wordprocessing.ParagraphStyleId>().Select(s => s.Val!.Value).ToList();
        Assert.Contains("Heading1", styles);
        Assert.Contains("Heading2", styles);
        Assert.Equal(5, body.Descendants<DocumentFormat.OpenXml.Wordprocessing.NumberingProperties>().Count());
        Assert.Equal(3, body.Descendants<DocumentFormat.OpenXml.Wordprocessing.TableRow>().Count());
        Assert.Single(body.Descendants<DocumentFormat.OpenXml.Wordprocessing.BiDi>(), b => b.Parent!.Parent!.InnerText == OfficeSamples.Urdu);
        Assert.Equal("https://example.com/a?b=1&c=2", Assert.Single(word.MainDocumentPart.HyperlinkRelationships).Uri.AbsoluteUri);
        Assert.Single(word.MainDocumentPart.ImageParts);
    }

    [Fact]
    public async Task Reads_what_Word_itself_writes()
    {
        const string w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        const string r = "http://schemas.openxmlformats.org/package/2006/relationships";
        string P(string style, string text) => $"<w:p><w:pPr><w:pStyle w:val=\"{style}\"/></w:pPr><w:r><w:t>{text}</w:t></w:r></w:p>";
        var path = OfficeSamples.Zip(
            Path.Combine(_folder, "word.docx"),
            ("_rels/.rels", $"<Relationships xmlns=\"{r}\"><Relationship Id=\"a\" Type=\"x/officeDocument\" Target=\"/word/document.xml\"/></Relationships>"),
            ("word/_rels/document.xml.rels", $"<Relationships xmlns=\"{r}\"><Relationship Id=\"f\" Type=\"x\" Target=\"footnotes.xml\"/></Relationships>"),
            ("word/styles.xml", $"<w:styles xmlns:w=\"{w}\"><w:style w:type=\"paragraph\" w:styleId=\"berschrift2\"><w:name w:val=\"heading 2\"/></w:style><w:style w:type=\"paragraph\" w:styleId=\"Mine\"><w:name w:val=\"Mine\"/><w:basedOn w:val=\"berschrift2\"/></w:style></w:styles>"),
            ("word/footnotes.xml", $"<w:footnotes xmlns:w=\"{w}\"><w:footnote w:id=\"2\"><w:p><w:r><w:t>The small print</w:t></w:r></w:p></w:footnote></w:footnotes>"),
            ("word/document.xml", $"""
                <w:document xmlns:w="{w}"><w:body>{P("Mine", "Based on a heading")}
                <w:p><w:r><w:t>kept </w:t></w:r><w:del><w:r><w:delText>deleted</w:delText></w:r></w:del><w:ins><w:r><w:t>added</w:t></w:r></w:ins><w:r><w:rPr><w:vanish/></w:rPr><w:t>hidden</w:t></w:r><w:r><w:footnoteReference w:id="2"/></w:r></w:p>
                <w:p><w:r><w:fldChar w:fldCharType="begin"/></w:r><w:r><w:instrText>HYPERLINK "https://example.org/x"</w:instrText></w:r><w:r><w:fldChar w:fldCharType="separate"/></w:r><w:r><w:t>field link</w:t></w:r><w:r><w:fldChar w:fldCharType="end"/></w:r></w:p>
                <w:tbl><w:tr><w:tc><w:tcPr><w:vMerge w:val="restart"/></w:tcPr><w:p><w:r><w:t>tall</w:t></w:r></w:p></w:tc><w:tc><w:p><w:r><w:t>one</w:t></w:r></w:p></w:tc></w:tr><w:tr><w:tc><w:tcPr><w:vMerge/></w:tcPr><w:p/></w:tc><w:tc><w:p><w:r><w:t>two</w:t></w:r></w:p></w:tc></w:tr></w:tbl>
                </w:body></w:document>
                """));
        var html = await File.ReadAllTextAsync(await Convert(path, "html"), TestContext.Current.CancellationToken);
        Assert.Contains("<h2>Based on a heading</h2>", html, StringComparison.Ordinal);
        Assert.Contains("kept added<sup>[1]</sup>", html, StringComparison.Ordinal);
        Assert.Contains("<a href=\"https://example.org/x\">field link</a>", html, StringComparison.Ordinal);
        Assert.Contains("<td rowspan=\"2\">tall</td><td>one</td></tr>\n<tr><td>two</td>", html, StringComparison.Ordinal);
        Assert.Contains("The small print", html, StringComparison.Ordinal);
        Assert.DoesNotContain("deleted", html, StringComparison.Ordinal);
        Assert.DoesNotContain("hidden", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Untidy_pages_are_read_and_nothing_in_them_runs()
    {
        var path = OfficeSamples.Write(_folder, "page.html", """
            <title>Tom &amp; Jerry</title><style>.c1 { font-weight: 700 } .gone { display: none }</style><script>document.write("<p>script")</script>
            <p>one<p>two <span class=c1>strong</span><div class="gone">secret</div><br><a href="javascript:alert(1)">click</a> <a href='https://example.com'>go</a>
            <ul><li>a<li>b<ul><li>c</ul></ul><table><tr><td colspan=2>wide<tr><td>x<td>y</table>
            <img src="file:///C:/secret.png" alt="local"><img src="https://example.com/a.png" alt="remote"> 2 < 3 &copy; &#x1F600;
            """);
        var md = await File.ReadAllTextAsync(await Convert(path, "md"), TestContext.Current.CancellationToken);
        Assert.StartsWith("one\n\ntwo **strong**\n\n", md, StringComparison.Ordinal);
        Assert.Contains("click [go](https://example.com)", md, StringComparison.Ordinal);
        Assert.Contains("- a\n- b\n  - c", md, StringComparison.Ordinal);
        Assert.Contains("| wide |  |\n| --- | --- |\n| x | y |", md, StringComparison.Ordinal);
        Assert.Contains("2 \\< 3 © 😀", md, StringComparison.Ordinal);
        Assert.All(new[] { "script", "secret\n", "alert" }, w => Assert.DoesNotContain(w, md, StringComparison.Ordinal));

        var docx = await Convert(path, "docx");
        Validate(docx);
        using var word = WordprocessingDocument.Open(docx, false);
        Assert.Empty(word.MainDocumentPart!.ImageParts);
        Assert.Empty(word.MainDocumentPart.ExternalRelationships);
        Assert.Equal("Tom & Jerry", word.PackageProperties.Title);
    }

    [Theory]
    [InlineData("utf-8", "caf\u00e9 \u4f60\u597d")]
    [InlineData("utf-16", "caf\u00e9 \u4f60\u597d")]
    [InlineData("utf-16BE", "caf\u00e9 \u4f60\u597d")]
    [InlineData("windows-1252", "caf\u00e9 \u201cquoted\u201d")]
    public async Task Finds_the_encoding(string name, string text)
    {
        var encoding = CodePagesEncodingProvider.Instance.GetEncoding(name) ?? Encoding.GetEncoding(name);
        Assert.SkipWhen(name == "windows-1252" && (CodePagesEncodingProvider.Instance.GetEncoding(0)?.CodePage ?? 1252) is not (1252 or 65001), "This PC's older programs use another encoding.");
        foreach (var mark in new[] { true, false })
        {
            var path = Path.Combine(_folder, $"{mark}.txt");
            var body = string.Concat(Enumerable.Repeat("plain words ", 5)) + text;
            await File.WriteAllBytesAsync(path, [.. mark ? encoding.GetPreamble() : [], .. encoding.GetBytes(body)], TestContext.Current.CancellationToken);
            Assert.Contains(text, await File.ReadAllTextAsync(await Convert(path, "md"), TestContext.Current.CancellationToken), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Plain_text_comes_back_the_same_from_Word()
    {
        const string text = "  indented\nsecond   line\twith a tab\n\n# not a heading\n* not a list\n1. nor this\n\n<b>not bold</b> &amp;\n";
        var path = OfficeSamples.Write(_folder, "a.txt", text);
        foreach (var through in new[] { "docx", "md", "html", "epub" })
        {
            var made = Path.Combine(_folder, "b." + through);
            File.Copy(await Convert(path, through), made);
            var back = (await File.ReadAllTextAsync(await Convert(made, "txt"), TestContext.Current.CancellationToken)).ReplaceLineEndings("\n").Replace('\u00a0', ' ');

            // Markdown has no way to say "two spaces".
            string Fold(string t) => through == "md" ? string.Join('\n', t.Split('\n').Select(l => string.Join(' ', l.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries)))) : t;
            Assert.Equal(Fold(text.Trim()), Fold(back.Trim()));
        }
    }

    // Tables

    private const string Csv = "Fruit,Code,Price,Day,Phone,Note\r\nApples,00123,1.50,2026-12-24,+92 300 1234567,\"a, \"\"b\"\"\"\r\nمرحبا,12345678901234567890,-3,24/12/2026,x,=1+1\r\n你好😀,7,\"1,234.50\",2026-12-24 18:30,,\"two\r\nlines\"\r\n";

    [Theory]
    [InlineData("csv", "tsv")]
    [InlineData("tsv", "csv")]
    [InlineData("csv", "xlsx")]
    [InlineData("tsv", "xlsx")]
    [InlineData("xlsx", "csv")]
    [InlineData("xlsx", "tsv")]
    [InlineData("csv", "html")]
    [InlineData("tsv", "html")]
    [InlineData("xlsx", "html")]
    [InlineData("csv", "md")]
    [InlineData("tsv", "md")]
    [InlineData("xlsx", "md")]
    public async Task Every_table_pair_keeps_the_cells(string from, string to)
    {
        var source = OfficeSamples.Write(_folder, "table.csv", Csv);
        if (from != "csv")
        {
            var path = Path.Combine(_folder, "source." + from);
            File.Copy(await Convert(source, from), path);
            source = path;
        }

        var made = await Convert(source, to);
        if (to == "xlsx")
        {
            Validate(made);
            made = await Convert(made, "tsv");
        }

        var text = (await File.ReadAllTextAsync(made, TestContext.Current.CancellationToken)).ReplaceLineEndings("\n");
        Assert.All(new[] { "Fruit", "Apples", "00123", "1.50", "2026-12-24", "+92 300 1234567", "مرحبا", "12345678901234567890", "-3", "24/12/2026", "你好😀" }, c => Assert.Contains(c, text, StringComparison.Ordinal));
        Assert.Contains(to switch { "html" => "two<br/>\nlines", "md" => "two<br>lines", _ => "\"two\nlines\"" }, text, StringComparison.Ordinal);
        if (to is "csv")
        {
            Assert.Contains("\"a, \"\"b\"\"\"", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Numbers_and_dates_are_real_and_codes_stay_text()
    {
        using var book = SpreadsheetDocument.Open(await Convert(OfficeSamples.Write(_folder, "table.csv", Csv), "xlsx"), false);
        var cells = book.WorkbookPart!.WorksheetParts.Single().Worksheet!.Descendants<DocumentFormat.OpenXml.Spreadsheet.Cell>().ToDictionary(c => c.CellReference!.Value!);
        string Kind(string at) => cells[at].DataType?.InnerText ?? "n";
        Assert.All(new[] { "C2", "D2", "C3", "B4", "C4", "D4" }, c => Assert.Equal("n", Kind(c)));
        Assert.All(new[] { "B2", "E2", "B3", "D3", "F3" }, c => Assert.Equal("inlineStr", Kind(c)));
        Assert.Equal("1234.50", cells["C4"].CellValue!.Text);
        Assert.Equal("46380", cells["D2"].CellValue!.Text);
        Assert.Empty(book.WorkbookPart.WorksheetParts.Single().Worksheet!.Descendants<DocumentFormat.OpenXml.Spreadsheet.CellFormula>());
    }

    [Fact]
    public async Task Text_that_looks_like_a_formula_is_not_run_from_a_csv()
    {
        var path = OfficeSamples.Workbook(Path.Combine(_folder, "b.xlsx"), ("S", """<row r="1"><c r="A1" t="inlineStr"><is><t>=cmd|' /C calc'!A0</t></is></c><c r="B1" t="inlineStr"><is><t>-5 apples</t></is></c><c r="C1"><v>-5</v></c><c r="D1" t="inlineStr"><is><t>+92 300-1</t></is></c></row>"""));
        Assert.Equal("'=cmd|' /C calc'!A0,'-5 apples,-5,+92 300-1\r\n", await File.ReadAllTextAsync(await Convert(path, "csv"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Reads_what_Excel_shows()
    {
        var path = OfficeSamples.Workbook(
            Path.Combine(_folder, "b.xlsx"),
            ("First", """<row r="2"><c r="B2" t="s"><v>0</v></c><c r="C2" t="s"><v>1</v></c><c r="D2" s="1"><v>46380</v></c><c r="E2" s="2"><v>46380.5</v></c><c r="F2" s="3"><v>42</v></c><c r="G2" s="4"><v>1234.5</v></c><c r="H2" s="5"><v>0.125</v></c><c r="I2"><f>0.1+0.2</f><v>0.30000000000000004</v></c><c r="J2" t="b"><v>1</v></c><c r="K2" t="e"><v>#N/A</v></c></row>"""),
            ("Empty", string.Empty),
            ("Second", """<row r="1"><c r="A1"><v>7</v></c></row>"""));
        var result = await OfficeSamples.Convert(_converter, path, "csv", _folder);
        Assert.Equal(2, result.Outputs.Count);
        Assert.Equal("One file for each sheet: First, Second.", result.Note);
        Assert.Equal(",,,,,,,,,,\r\n,Fruit,Apples,2026-12-24,2026-12-24 12:00:00,00042,1234.50,12.50%,0.3,TRUE,#N/A\r\n", await File.ReadAllTextAsync(result.Outputs[0], TestContext.Current.CancellationToken));
        Assert.Equal("7\r\n", await File.ReadAllTextAsync(result.Outputs[1], TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("a;b;c\n1,5;2;3\n4;5;6\n", "1,5")]
    [InlineData("a\tb\tc\n1,5\t2\t3\n", "1,5")]
    [InlineData("a|b|c\n1,5|2|3\n", "1,5")]
    [InlineData("sep=;\na;b\n1,5;2\n", "1,5")]
    [InlineData("name,note\n\"x;y;z\",\"1,5\"\n", "1,5")]
    public async Task Finds_the_separator(string text, string cell)
    {
        var tsv = await File.ReadAllLinesAsync(await Convert(OfficeSamples.Write(_folder, "a.csv", text), "tsv"), TestContext.Current.CancellationToken);
        Assert.Contains(cell, tsv[1].Split('\t'));
    }

    // Hostile files

    [Fact]
    public async Task Bombs_and_outside_references_are_refused()
    {
        var bomb = Path.Combine(_folder, "bomb.docx");
        using (var zip = ZipFile.Open(bomb, ZipArchiveMode.Create))
        {
            using var part = zip.CreateEntry("word/document.xml", CompressionLevel.Optimal).Open();
            var zeros = new byte[1 << 20];
            for (var i = 0; i < 300; i++)
            {
                part.Write(zeros);
            }
        }

        Assert.Contains("far more", (await Assert.ThrowsAsync<ConversionException>(() => Convert(bomb, "txt"))).Message, StringComparison.Ordinal);

        const string w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        var secret = OfficeSamples.Write(_folder, "secret.txt", "TOPSECRET");
        var entity = OfficeSamples.Zip(
            Path.Combine(_folder, "entity.docx"),
            ("word/document.xml", $"<!DOCTYPE d [<!ENTITY x SYSTEM \"{new Uri(secret)}\">]><w:document xmlns:w=\"{w}\"><w:body><w:p><w:r><w:t>a&x;b</w:t></w:r></w:p></w:body></w:document>"));
        try
        {
            Assert.DoesNotContain("TOPSECRET", await File.ReadAllTextAsync(await Convert(entity, "txt"), TestContext.Current.CancellationToken), StringComparison.Ordinal);
        }
        catch (ConversionException)
        {
            // Refusing it is just as good.
        }

        var deep = OfficeSamples.Write(_folder, "deep.html", string.Concat(Enumerable.Repeat("<div><b><ul><li>", 50_000)) + "bottom");
        Assert.Contains("bottom", await File.ReadAllTextAsync(await Convert(deep, "txt"), TestContext.Current.CancellationToken), StringComparison.Ordinal);
        var far = OfficeSamples.Workbook(Path.Combine(_folder, "far.xlsx"), ("S", """<row r="1048576"><c r="XFD1048576"><v>1</v></c></row>"""));
        Assert.True(new FileInfo(await Convert(far, "csv")).Length < 10_000_000);
    }

    [Fact]
    public async Task Damaged_and_locked_files_get_a_clear_sentence()
    {
        var damaged = Path.Combine(_folder, "a.docx");
        await File.WriteAllBytesAsync(damaged, "PK\x3\x4 nothing"u8.ToArray(), TestContext.Current.CancellationToken);
        Assert.Contains("damaged", (await Assert.ThrowsAsync<ConversionException>(() => Convert(damaged, "txt"))).Message, StringComparison.Ordinal);
        var locked = Path.Combine(_folder, "b.docx");
        await File.WriteAllBytesAsync(locked, LibreOfficeTests.Compound("EncryptedPackage", new byte[5000]), TestContext.Current.CancellationToken);
        Assert.Contains("password", (await Assert.ThrowsAsync<ConversionException>(() => Convert(locked, "txt"))).Message, StringComparison.Ordinal);
    }

    // Making files smaller

    [Theory]
    [InlineData("docx", "word/media/a")]
    [InlineData("xlsx", "xl/media/a")]
    [InlineData("pptx", "ppt/media/a")]
    [InlineData("odt", "Pictures/a")]
    [InlineData("ods", "Pictures/a")]
    [InlineData("odp", "Pictures/a")]
    [InlineData("epub", "EPUB/images/a")]
    public async Task Compressing_shrinks_the_pictures_inside_and_nothing_else(string format, string name)
    {
        var path = Path.Combine(_folder, "big." + format);
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            foreach (var (part, bytes) in new[]
            {
                ("content.xml", Encoding.UTF8.GetBytes("<a>unchanged</a>")),
                ("mimetype", "application/x"u8.ToArray()),
                (name + ".jpg", OfficeSamples.Noise(2600, 1300, SKEncodedImageFormat.Jpeg)),
                (name + ".png", OfficeSamples.Noise(400, 300, SKEncodedImageFormat.Png)),
            })
            {
                using var entry = zip.CreateEntry(part, CompressionLevel.NoCompression).Open();
                entry.Write(bytes);
            }
        }

        var made = await Convert(path, format, new ConvertOptions(Compress: true));
        Assert.True(new FileInfo(made).Length < new FileInfo(path).Length / 2, $"{new FileInfo(path).Length} to {new FileInfo(made).Length}");
        using var result = ZipFile.OpenRead(made);
        Assert.Equal("mimetype", result.Entries[0].FullName);
        Assert.Equal(result.Entries[0].Length, result.Entries[0].CompressedLength);
        Assert.Equal(4, result.Entries.Count);
        Assert.Equal("<a>unchanged</a>", OfficeSamples.Part(made, "content.xml"));
        foreach (var (extension, kind, width) in new[] { (".jpg", MagickFormat.Jpeg, 1920u), (".png", MagickFormat.Png, 400u) })
        {
            using var picture = new MemoryStream();
            await using (var part = await result.GetEntry(name + extension)!.OpenAsync(TestContext.Current.CancellationToken))
            {
                await part.CopyToAsync(picture, TestContext.Current.CancellationToken);
            }

            picture.Position = 0;
            var info = new MagickImageInfo(picture);
            Assert.Equal((kind, width), (info.Format, info.Width));
        }

        if (format == "docx")
        {
            var target = await Convert(path, format, new ConvertOptions(Compress: true, TargetBytes: 90_000));
            Assert.InRange(new FileInfo(target).Length, 1, 90_000);
        }
    }

    [Fact]
    public async Task Compressed_office_files_stay_valid_and_can_lose_their_author()
    {
        var picture = System.Convert.ToBase64String(OfficeSamples.Noise(2400, 1200, SKEncodedImageFormat.Jpeg));
        var source = OfficeSamples.Write(_folder, "a.md", $"---\ntitle: T\nauthor: Jane Doe\n---\n\n# Hello\n\n![x](data:image/jpeg;base64,{picture})");
        var docx = Path.Combine(_folder, "a.docx");
        File.Copy(await Convert(source, "docx"), docx);
        Assert.Contains("Jane Doe", OfficeSamples.Part(docx, "docProps/core.xml"), StringComparison.Ordinal);
        var made = await Convert(docx, "docx", new ConvertOptions(Compress: true, RemoveMetadata: true));
        Validate(made);
        Assert.DoesNotContain("Jane Doe", OfficeSamples.Part(made, "docProps/core.xml"), StringComparison.Ordinal);
        Assert.Contains("Hello", await Words(made), StringComparison.Ordinal);
        Assert.True(new FileInfo(made).Length < new FileInfo(docx).Length / 2);
    }
}
