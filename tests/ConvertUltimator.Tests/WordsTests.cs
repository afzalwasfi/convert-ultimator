using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using ConvertUltimator.Core;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.TextFiles;
using ConvertUltimator.Core.Converters.Documents.Words;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using SkiaSharp;
using UglyToad.PdfPig;

namespace ConvertUltimator.Tests;

/// <summary>Word and OpenDocument texts to designed pages and back.</summary>
public sealed class WordsTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("cu-words-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string At(string name) => Path.Combine(_folder, name);

    private Flow Sample(string format) => format == "docx" ? DocxFlowReader.Read(WordsSamples.Docx(At("everything.docx")), Ct) : OdtFlowReader.Read(WordsSamples.Odt(At("everything.odt")), Ct);

    private Flow Docx(string body, string? styles = null) => DocxFlowReader.Read(WordsSamples.Docx(At(Guid.NewGuid() + ".docx"), body, styles), Ct);

    private Flow Odt(string body, string? styles = null) => OdtFlowReader.Read(WordsSamples.Odt(At(Guid.NewGuid() + ".odt"), body, styles), Ct);

    private Flow Through(Flow flow, string format)
    {
        var path = At(Guid.NewGuid() + "." + format);
        if (format == "docx")
        {
            DocxFlowWriter.Write(flow, path, "Sample", Ct);
            using var document = WordprocessingDocument.Open(path, false);
            Assert.Empty(new OpenXmlValidator(FileFormatVersions.Microsoft365).Validate(document, Ct).Select(e => $"{e.Part?.Uri} {e.Path?.XPath}: {e.Description}"));
            return DocxFlowReader.Read(path, Ct);
        }

        OdtFlowWriter.Write(flow, path, "Sample", Ct);
        return OdtFlowReader.Read(path, Ct);
    }

    private static string Words(FlowParagraph paragraph) => string.Concat(paragraph.Pieces.Select(p => p switch
    {
        TextPiece text => text.Text,
        TabPiece => "\t",
        LinePiece => "\n",
        PagePiece page => page.Total ? "{pages}" : "{page}",
        NotePiece note => $"[{note.Mark}]",
        _ => string.Empty,
    })).Trim();

    /// <summary>What the paragraphs say, with their numbers.</summary>
    private static List<string> Lines(IEnumerable<FlowBlock>? blocks) => [.. FlowParts.Paragraphs([.. blocks ?? []], 0).Select(p => (p.List is { } list ? list.Text + " " : string.Empty) + Words(p)).Where(t => t.Length > 0)];

    private static List<string> Lines(Flow flow) => Lines(flow.Sections.SelectMany(s => s.Blocks));

    private static FlowParagraph Find(Flow flow, string text) => FlowParts.Paragraphs(flow).First(p => Words(p).Contains(text, StringComparison.Ordinal));

    private static IEnumerable<FloatPiece> Boxes(Flow flow) => FlowParts.Paragraphs(flow).SelectMany(p => p.Pieces).OfType<FloatPiece>();

    private static FlowTable Table(Flow flow) => flow.Sections.SelectMany(s => s.Blocks).OfType<FlowTable>().First();

    private static readonly string[] Everything =
    [
        "Chapter of everything", "Styled by its parents", "Seen", "tabbed", "second line", "1. First", "Inner", "Inner again", "Between the numbers", "2. Second", "5. New count", "With a note", "Said below", "Said last", "outside link", "inside link",
        "یہ دائیں سے بائیں ہے", "Words in a box", "Left part", "Right part", "Wide head", "Tall", "Three", "Nested", "Left column", "Right column", "Lying page", "After the break",
    ];

    [Theory]
    [InlineData("docx")]
    [InlineData("odt")]
    public void Everything_in_a_file_is_read(string format)
    {
        var flow = Sample(format);
        var text = string.Join('\n', Lines(flow));
        Assert.All(Everything, e => Assert.Contains(e, text, StringComparison.Ordinal));
        Assert.DoesNotContain("HIDDEN", text, StringComparison.Ordinal);
        Assert.DoesNotContain("REMOVED", text, StringComparison.Ordinal);
        Assert.Contains("1.a) Inner", text, StringComparison.Ordinal);
        Assert.Contains("1.b) Inner again", text, StringComparison.Ordinal);

        Assert.Equal(1, Find(flow, "Chapter").Heading);
        var child = Find(flow, "Styled");
        var look = child.Pieces.OfType<TextPiece>().First().Look;
        Assert.Equal((Side.Center, true, true, 14f, new SKColor(0xC0, 0, 0)), (child.Setting.Side, look.Bold, look.Italic, look.Size, look.Color));
        Assert.True(Find(flow, "دائیں").Setting.RightToLeft);
        Assert.Contains("target", Find(flow, "outside link").Names);
        Assert.Equal(["https://example.com/?a=1&b=2", "#target"], Find(flow, "outside link").Pieces.OfType<TextPiece>().Select(t => t.Look.Link).OfType<string>().Distinct());

        var first = flow.Sections[0];
        Assert.True(first.FirstIsDifferent && flow.EvenAndOdd);
        Assert.Equal(["Usual head", "First head", "Even head"], new[] { first.Header, first.FirstHeader, first.EvenHeader }.Select(h => Lines(h).Single()));
        Assert.Equal("Page {page} of {pages}", Lines(first.Footer).Single());
        Assert.Contains(flow.Sections, s => s.PageWidth > s.PageHeight);
        Assert.Contains(flow.Sections, s => s.Columns.Count == 2);

        var table = Table(flow);
        Assert.Equal(3, table.Columns.Count);
        Assert.Equal((2, new SKColor(0xFF, 0xCC, 0)), (table.Rows[0].Cells[0].Columns, table.Rows[0].Cells[0].Shade));
        Assert.True(table.Rows[0].Header);
        Assert.Equal(2, table.Rows[1].Cells[0].Rows);
        Assert.True(table.Rows[2].Cells[0].Covered);

        Assert.Contains(Boxes(flow), b => b.Shape is not null && b.Picture!.Alt.Contains("Harvest: Plums 4, Pears 7", StringComparison.Ordinal));
        Assert.Contains(Boxes(flow), b => b.Parts.Count == 2);
        Assert.Contains(Boxes(flow), b => b.Blocks.Count > 0 && Lines(b.Blocks) is ["Words in a box"] && b.Wrap == Wrap.Around && b.Fill == new SKColor(0xDD, 0xEE, 0xFF));
    }

    [Fact]
    public void Word_equations_symbols_and_page_borders_are_read()
    {
        var flow = Sample("docx");
        var text = string.Join('\n', Lines(flow));
        Assert.Contains("a+b", text, StringComparison.Ordinal);
        Assert.Contains("√", text, StringComparison.Ordinal);
        Assert.Contains("3 May", text, StringComparison.Ordinal);
        Assert.Contains("Inside a control", text, StringComparison.Ordinal);
        Assert.Contains("Old box", text, StringComparison.Ordinal);
        Assert.Equal(new SKColor(0xAA, 0, 0), flow.Sections[0].Border!.Top.Color);
        Assert.Equal(new SKColor(0x11, 0x22, 0x33), Table(flow).Rows[0].Cells[0].Border.Top.Color);
        var symbol = Find(flow, "Seen").Pieces.OfType<TextPiece>().Single(t => t.Text.EnumerateRunes().Any(r => r.Value is 0x2713 or 0x2714 or 0xF0FC));
        Assert.NotEmpty(symbol.Text);
    }

    [Theory]
    [InlineData("docx", "docx")]
    [InlineData("docx", "odt")]
    [InlineData("odt", "docx")]
    [InlineData("odt", "odt")]
    public void Nothing_is_lost_on_the_way_through_a_file(string from, string to)
    {
        var flow = Sample(from);
        var copy = Through(flow, to);
        Assert.Equal(Lines(flow), Lines(copy));
        Assert.Equal(FlowPages.Lay(flow, null, Ct).Count, FlowPages.Lay(copy, null, Ct).Count);

        static string[] Heads(Flow f) => [.. f.Sections.Select(s => string.Join(';', new[] { s.Header, s.FirstIsDifferent ? s.FirstHeader : null, s.EvenHeader, s.Footer, s.FirstIsDifferent ? s.FirstFooter : null, s.EvenFooter }.Select(h => string.Join('|', Lines(h)))))];
        Assert.Equal(Heads(flow), Heads(copy));
        foreach (var text in new[] { "Chapter", "Styled", "New count", "دائیں" })
        {
            var (a, b) = (Find(flow, text), Find(copy, text));
            var (x, y) = (a.Pieces.OfType<TextPiece>().First().Look, b.Pieces.OfType<TextPiece>().First().Look);
            Assert.Equal((a.Heading, a.Setting.Side, a.Setting.RightToLeft, a.Setting.Left, a.Setting.First, a.Before, a.After), (b.Heading, b.Setting.Side, b.Setting.RightToLeft, b.Setting.Left, b.Setting.First, b.Before, b.After));
            Assert.Equal((x.Font, x.Size, x.Bold, x.Italic, x.Color), (y.Font, y.Size, y.Bold, y.Italic, y.Color));
        }

        var links = FlowParts.Paragraphs(copy).SelectMany(p => p.Pieces).OfType<TextPiece>().Select(t => t.Look.Link).OfType<string>().Distinct();
        Assert.Equal(["https://example.com/?a=1&b=2", "#target"], links);
        Assert.Contains("target", FlowParts.Paragraphs(copy).SelectMany(p => p.Names));
        Assert.All(Table(flow).Columns.Zip(Table(copy).Columns), c => Assert.Equal(c.First, c.Second, 0.2f));
        Assert.Equal(Table(flow).Rows[0].Cells[0].Border.Top, Table(copy).Rows[0].Cells[0].Border.Top);
        Assert.Equal(new SKColor(0xFF, 0xCC, 0), Table(copy).Rows[0].Cells[0].Shade);
        Assert.Contains(Boxes(copy), b => b.Parts.Count == 2);
        Assert.Contains(FlowParts.Paragraphs(copy).SelectMany(p => p.Pieces), p => (p is PicturePiece { Bytes.Length: > 0 } picture ? picture : (p as FloatPiece)?.Picture) is { } chart && chart.Alt.Contains("Harvest", StringComparison.Ordinal));
        Assert.Contains(copy.Sections, s => s.PageWidth > s.PageHeight);
        Assert.Contains(copy.Sections, s => s.Columns.Count == 2);
    }

    [Theory]
    [InlineData("docx")]
    [InlineData("odt")]
    public void Every_word_is_in_the_pdf(string format)
    {
        var path = At("out.pdf");
        PdfPress.Write(FlowPages.Lay(Sample(format), null, Ct), path, "Sample", null, null, Ct);
        using var pdf = PdfDocument.Open(path);
        var text = string.Concat(pdf.GetPages().SelectMany(p => p.Letters).Select(l => l.Value)).Replace(" ", string.Empty, StringComparison.Ordinal);
        Assert.All(Everything.Where(e => e[0] < 128).Append("First head").Append("Plums"), e => Assert.Contains(Regex.Replace(e, "^[0-9]\\. | ", string.Empty), text, StringComparison.Ordinal));
        Assert.Matches($"Page[1-9]of{pdf.NumberOfPages}", text);
    }

    [Theory]
    [InlineData("docx")]
    [InlineData("odt")]
    public void Simple_documents_keep_their_structure(string format)
    {
        var simple = FlowToSimple.Make(Sample(format), Ct);
        var text = Markdown.Write(simple);
        Assert.Contains("# Chapter of everything", text, StringComparison.Ordinal);
        Assert.Contains("Said below", text, StringComparison.Ordinal);
        Assert.Contains("Nested", text, StringComparison.Ordinal);

        var again = Lines(SimpleToFlow.Make(simple, Ct));
        Assert.Contains("Chapter of everything", again);
        Assert.Contains(again, l => l.StartsWith("5.", StringComparison.Ordinal) && l.EndsWith("New count", StringComparison.Ordinal));
    }

    [Fact]
    public void Styles_that_lead_in_a_circle_end()
    {
        const string circle = "<w:style w:type=\"paragraph\" w:styleId=\"A\"><w:name w:val=\"A\"/><w:basedOn w:val=\"B\"/><w:rPr><w:b/></w:rPr></w:style><w:style w:type=\"paragraph\" w:styleId=\"B\"><w:name w:val=\"B\"/><w:basedOn w:val=\"A\"/></w:style>";
        Assert.Equal(["Round"], Lines(Docx(WordsSamples.P("Round", "<w:pStyle w:val=\"A\"/>"), circle)));
        const string other = "<style:style style:name=\"A\" style:family=\"paragraph\" style:parent-style-name=\"B\"/><style:style style:name=\"B\" style:family=\"paragraph\" style:parent-style-name=\"A\"/>";
        Assert.Equal(["Round"], Lines(Odt("<text:p text:style-name=\"A\">Round</text:p>", other)));
    }

    [Theory]
    [InlineData(20)]
    [InlineData(300)]
    [InlineData(20000)]
    public void Things_inside_things_inside_things_never_crash(int depth)
    {
        string Nest(string open, string inside, string close) => new StringBuilder().Insert(0, open, depth).Append(inside).Insert(open.Length * depth + inside.Length, close, depth).ToString();
        Try(() => Docx(Nest("<w:tbl><w:tr><w:tc>", WordsSamples.P("Deep"), "</w:tc></w:tr></w:tbl>")), "Deep");
        Try(() => Docx("<w:p>" + Nest("<w:hyperlink w:anchor=\"x\">", "<w:r><w:t>Deep</w:t></w:r>", "</w:hyperlink>") + "</w:p>"), "Deep");
        Try(() => Docx("<w:p><m:oMath>" + Nest("<m:rad><m:e>", "<m:r><m:t>x</m:t></m:r>", "</m:e></m:rad>") + "</m:oMath></w:p>"));
        Try(() => Odt(Nest("<text:section>", "<text:p>Deep</text:p>", "</text:section>")), "Deep");
        Try(() => Odt(Nest("<text:list><text:list-item>", "<text:p>Deep</text:p>", "</text:list-item></text:list>")), "Deep");
        Try(() => Odt("<text:p>" + Nest("<text:span>", "Deep", "</text:span>") + "</text:p>"), "Deep");
        Try(() => Odt("<text:p>" + Nest("<draw:frame svg:width=\"3cm\"><draw:text-box><text:p>", "Deep", "</text:p></draw:text-box></draw:frame>") + "</text:p>"), "Deep");
    }

    /// <summary>Reads, lays out and writes. Only a plain message to the user may stop it.</summary>
    private void Try(Func<Flow> read, string? needed = null)
    {
        try
        {
            var flow = read();
            if (needed is not null)
            {
                Assert.Contains(needed, string.Join('\n', Lines(flow)), StringComparison.Ordinal);
            }

            FlowPages.Lay(flow, null, Ct);
            DocxFlowWriter.Write(flow, At("try.docx"), "Try", Ct);
            OdtFlowWriter.Write(flow, At("try.odt"), "Try", Ct);
            FlowToSimple.Make(flow, Ct);
        }
        catch (ConversionException ex)
        {
            Assert.EndsWith(".", ex.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("docx", 1)]
    [InlineData("docx", 2)]
    [InlineData("odt", 1)]
    [InlineData("odt", 2)]
    public void Damaged_files_end_in_a_message(string format, int seed)
    {
        var good = format == "docx" ? WordsSamples.Docx(At("good.docx")) : WordsSamples.Odt(At("good.odt"));
        Flow Read(string path) => format == "docx" ? DocxFlowReader.Read(path, Ct) : OdtFlowReader.Read(path, Ct);
        var random = new Random(seed);
        var bytes = File.ReadAllBytes(good);
        var bad = At("bad." + format);
        for (var i = 0; i < 12; i++)
        {
            File.WriteAllBytes(bad, bytes[..random.Next(bytes.Length)]);
            Assert.Throws<ConversionException>(() => Read(bad));
        }

        // Parts that open well but say strange things.
        string[] odd = ["-1", "0", "99999999999", "-2147483648", "NaN", "1e300", "", "x", "2147483647", "50%", "-3cm"];
        for (var i = 0; i < 40; i++)
        {
            File.Copy(good, bad, overwrite: true);
            using (var zip = ZipFile.Open(bad, ZipArchiveMode.Update))
            {
                var parts = zip.Entries.Where(e => e.Name.EndsWith(".xml", StringComparison.Ordinal) && e.Name != "[Content_Types].xml").ToList();
                var name = parts[random.Next(3) == 0 ? random.Next(parts.Count) : parts.FindIndex(p => p.Name is "document.xml" or "content.xml")].FullName;
                string xml;
                using (var reader = new StreamReader(zip.GetEntry(name)!.Open()))
                {
                    xml = reader.ReadToEnd();
                }

                xml = Regex.Replace(xml, "(?<= (?!xmlns)[a-z]+:?[a-zA-Z-]*=\")[^\"]*(?=\")", m => m.Value.StartsWith("http", StringComparison.Ordinal) || m.Value.StartsWith("urn", StringComparison.Ordinal) || random.Next(12) > 0 ? m.Value : odd[random.Next(odd.Length)]);
                zip.GetEntry(name)!.Delete();
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(xml);
            }

            Try(() => Read(bad));
        }
    }

    [Fact]
    public void A_note_higher_than_a_page_is_still_shown()
    {
        var text = new TextPiece("Tallnote", Look.Default);
        var tall = new FlowTable([200], [new FlowRow([new FlowCell([new FlowParagraph([text])])]) { Height = 3000, KeepTogether = true }]);
        var flow = new Flow([new Section([new FlowParagraph([new TextPiece("Before", Look.Default), new NotePiece("1", Look.Default, [tall])]), new FlowParagraph([new TextPiece("After", Look.Default)])])]);
        var pages = FlowPages.Lay(flow, null, Ct);
        Assert.InRange(pages.Count, 1, 6);
        PdfPress.Write(pages, At("tall.pdf"), null, null, null, Ct);
        using var pdf = PdfDocument.Open(At("tall.pdf"));
        var words = string.Concat(pdf.GetPages().SelectMany(p => p.Letters).Select(l => l.Value));
        Assert.All(["Before", "Tallnote", "After"], w => Assert.Contains(w, words, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("docx")]
    [InlineData("odt")]
    public void Signs_of_old_fonts_become_letters(string format)
    {
        var look = Look.Default with { Font = "Monotype Sorts" };
        var flow = new Flow([new Section([new FlowParagraph([new TextPiece("Ticked", Look.Default)]) { List = new ListMark("\uF033", look, 1, 0, false, 0, NumberKind.Decimal, ListFollow.Tab, Side.Left) }])]);
        Assert.Equal(["✓ Ticked"], Lines(Through(flow, format)));
    }

    [Theory]
    [InlineData(1, "true")]
    [InlineData(2, "false")]
    public void Endnotes_after_columns_dont_crash_the_reader(int columns, string continuous)
    {
        // LibreOffice goes down on this setting when the last page has columns.
        var note = new NotePiece("i", Look.Default, [new FlowParagraph([new TextPiece("i Said", Look.Default)])], AtEnd: true);
        var section = new Section([new FlowParagraph([new TextPiece("Text", Look.Default), note])]) { Columns = columns == 1 ? [] : [(200, 20), (200, 0)] };
        OdtFlowWriter.Write(new Flow([section]), At("c.odt"), "c", Ct);
        using var zip = System.IO.Compression.ZipFile.OpenRead(At("c.odt"));
        using var reader = new StreamReader(zip.GetEntry("settings.xml")!.Open());
        Assert.Contains($"\"ContinuousEndnotes\" config:type=\"boolean\">{continuous}<", reader.ReadToEnd(), StringComparison.Ordinal);
    }

    [Fact]
    public void Wrong_kinds_of_files_are_refused()
    {
        var text = OfficeSamples.Write(_folder, "text.docx", "Only words");
        Assert.Throws<ConversionException>(() => DocxFlowReader.Read(text, Ct));
        Assert.Throws<ConversionException>(() => OdtFlowReader.Read(text, Ct));
        Assert.Throws<ConversionException>(() => OdtFlowReader.Read(WordsSamples.Docx(At("a.docx")), Ct));
        Assert.Throws<ConversionException>(() => DocxFlowReader.Read(WordsSamples.Odt(At("a.odt")), Ct));
    }

    [Fact]
    public void Long_texts_are_quick_and_can_be_stopped()
    {
        var body = string.Concat(Enumerable.Range(1, 5000).Select(i => WordsSamples.P($"Paragraph {i} says something of a usual length, so that lines have to be broken here and there.", i % 50 == 0 ? "<w:pStyle w:val=\"Heading1\"/>" : string.Empty)));
        var path = WordsSamples.Docx(At("long.docx"), body);
        var watch = Stopwatch.StartNew();
        var flow = DocxFlowReader.Read(path, Ct);
        DocxFlowWriter.Write(flow, At("long2.docx"), "Long", Ct);
        OdtFlowWriter.Write(flow, At("long2.odt"), "Long", Ct);
        Assert.Equal(5000, Lines(OdtFlowReader.Read(At("long2.odt"), Ct)).Count);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"It took {watch.Elapsed}.");

        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => DocxFlowReader.Read(path, stop.Token));
        Assert.ThrowsAny<OperationCanceledException>(() => OdtFlowReader.Read(At("long2.odt"), stop.Token));
        Assert.ThrowsAny<OperationCanceledException>(() => DocxFlowWriter.Write(flow, At("stop.docx"), "Long", stop.Token));
        Assert.ThrowsAny<OperationCanceledException>(() => OdtFlowWriter.Write(flow, At("stop.odt"), "Long", stop.Token));
    }
}
