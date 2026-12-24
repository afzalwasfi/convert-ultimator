using ConvertUltimator.Core.Converters.Documents.Layout;
using SkiaSharp;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;

namespace ConvertUltimator.Tests;

public sealed class LayoutTests : IDisposable
{
    private const string Words = "The quick brown fox jumps over the lazy dog while the committee reads the report. ";
    private readonly string _folder = Directory.CreateTempSubdirectory("cu-layout-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static TextPiece Text(string text) => new(text, Look.Default);

    private static string Many(int count) => string.Concat(Enumerable.Repeat(Words, count));

    private static FlowParagraph Paragraph(string text) => new([Text(text)]) { After = 8 };

    private static FlowCell Cell(string text) => new([new FlowParagraph([Text(text)])]) { Border = Edges.All(new Edge(0.5f, SKColors.Black)) };

    private PdfDocument Write(params Section[] sections)
    {
        var path = Path.Combine(_folder, Guid.NewGuid() + ".pdf");
        PdfPress.Write(FlowPages.Lay(new Flow(sections), null, TestContext.Current.CancellationToken), path, "Test", null, null, TestContext.Current.CancellationToken);
        return PdfDocument.Open(path);
    }

    private static string Letters(Page page) => string.Concat(page.Letters.Select(l => l.Value)).Replace(" ", string.Empty, StringComparison.Ordinal);

    [Fact]
    public void Lines_fill_the_width_and_never_pass_it()
    {
        var lines = new SetText([Text(Many(10))], Setting.Default with { Side = Side.Justify }).Lines(300);
        Assert.True(lines.Count > 5);
        Assert.All(lines, l => Assert.InRange(l.Left + l.Width, 0, 300.1f));
        Assert.All(lines.SkipLast(1), l => Assert.InRange(l.Width, 299.5f, 300.5f));
        Assert.True(lines[^1].Width < 299);
    }

    [Fact]
    public void Every_letter_is_on_exactly_one_line()
    {
        foreach (var text in new[] { Many(4), "یہ اردو کا ایک نمونہ ہے جس میں Convert 2026 جیسے الفاظ بھی ہیں اور یہ سطر لمبی ہے", "日本語のテキストは、単語の間に空白がありません。どこでも改行できます。", new string('x', 500), "a\nb\n", "\n", string.Empty, "tab\there" })
        {
            var at = 0;
            foreach (var line in new SetText([Text(text)], Setting.Default).Lines(120))
            {
                Assert.Equal(at, line.Start);
                Assert.True(line.End > line.Start || line.Last);
                Assert.True(line.Height > 5);
                at = line.End;
            }

            Assert.Equal(text.EnumerateRunes().Count(), at);
        }
    }

    [Fact]
    public void Right_to_left_text_starts_at_the_right()
    {
        var line = new SetText([Text("سلام دنیا")], Setting.Default with { RightToLeft = true }).Next(0, 400);
        Assert.InRange(line.Left + line.Width, 399.5f, 400.5f);
    }

    [Fact]
    public void Punctuation_never_starts_a_japanese_line()
    {
        const string text = "日本語、日本語、日本語、日本語、日本語、日本語。日本語、日本語。";
        for (var width = 40; width < 120; width += 7)
        {
            Assert.All(new SetText([Text(text)], Setting.Default).Lines(width).Skip(1), l => Assert.DoesNotContain(text[l.Start], "、。"));
        }
    }

    [Fact]
    public void A_table_goes_on_over_pages_with_its_heading_and_loses_nothing()
    {
        var rows = new List<FlowRow> { new([Cell("HEADING"), Cell("TEXT")]) { Header = true } };
        rows.AddRange(Enumerable.Range(1, 90).Select(i => new FlowRow([Cell($"row{i}."), Cell(i == 40 ? Many(60) + "THEEND" : Words)])));
        using var pdf = Write(new Section([new FlowTable([100, 350], rows)]));
        var pages = pdf.GetPages().Select(Letters).ToList();
        Assert.True(pages.Count > 3);
        Assert.All(pages, p => Assert.Contains("HEADING", p, StringComparison.Ordinal));
        var all = string.Concat(pages);
        Assert.All(Enumerable.Range(1, 90), i => Assert.Single(System.Text.RegularExpressions.Regex.Matches(all, $@"(?<!\d)row{i}\.")));
        Assert.Contains("THEEND", all, StringComparison.Ordinal);
        Assert.Equal(60 + 89, all.Split("quickbrown").Length - 1);
    }

    [Fact]
    public void A_heading_is_never_left_alone_at_the_bottom()
    {
        for (var lines = 30; lines < 62; lines++)
        {
            var blocks = Enumerable.Range(0, lines).Select(i => (FlowBlock)new FlowParagraph([Text("line")])).Append(new FlowParagraph([Text("HEADING")]) { KeepWithNext = true }).Append(Paragraph("AFTER " + Many(3)));
            using var pdf = Write(new Section([.. blocks]));
            var page = pdf.GetPages().Select(Letters).Single(p => p.Contains("HEADING", StringComparison.Ordinal));
            Assert.Contains("AFTER", page, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Notes_stand_on_the_page_of_their_number()
    {
        var blocks = Enumerable.Range(1, 60).Select(i => (FlowBlock)new FlowParagraph([Text($"place{i}. {Words}"), new NotePiece("*", Look.Default, [Paragraph($"note{i}.")])]) { After = 8 }).ToList();
        using var pdf = Write(new Section(blocks));
        var pages = pdf.GetPages().Select(Letters).ToList();
        Assert.True(pages.Count > 1);
        Assert.All(Enumerable.Range(1, 60), i => Assert.Contains($"note{i}.", Assert.Single(pages, p => p.Contains($"place{i}.", StringComparison.Ordinal)), StringComparison.Ordinal));
    }

    [Fact]
    public void Headers_count_pages_and_sections_change_the_paper()
    {
        IReadOnlyList<FlowBlock> footer = [new FlowParagraph([Text("page"), new PagePiece(Look.Default), Text("of"), new PagePiece(Look.Default, Total: true)])];
        using var pdf = Write(
            new Section([Paragraph("one"), new FlowParagraph([Text("two")]) { NewPage = true }]) { Footer = footer },
            new Section([Paragraph("three")]) { Footer = footer, PageWidth = 800, PageHeight = 400, Numbers = NumberKind.LowerRoman });
        var pages = pdf.GetPages().ToList();
        Assert.Equal(["onepage1of3", "twopage2of3", "threepageiiiof3"], pages.Select(Letters));
        Assert.Equal((800, 400), (Math.Round(pages[2].Width), Math.Round(pages[2].Height)));
    }

    [Fact]
    public void Page_numbers_in_tables_count_too()
    {
        // In a table in a table, which is laid out only once when nothing in it changes.
        FlowTable Around(IReadOnlyList<FlowBlock> blocks) => new([200], [new([new FlowCell(blocks)])]);
        IReadOnlyList<FlowBlock> footer = [Around([Around([new FlowParagraph([new PagePiece(Look.Default), Text("/"), new PagePiece(Look.Default, Total: true)])])])];
        using var pdf = Write(new Section([Paragraph("one"), new FlowParagraph([Text("two")]) { NewPage = true }, new FlowParagraph([Text("three")]) { NewPage = true }]) { Header = footer, Footer = footer });
        Assert.Equal(["1/3one1/3", "2/3two2/3", "3/3three3/3"], pdf.GetPages().Select(Letters));
    }

    [Fact]
    public void Text_can_start_outside_the_margin()
    {
        var out40 = new FlowParagraph([Text("Outside")]) { Setting = Setting.Default with { Left = -40 } };
        using var pdf = Write(new Section([out40, new FlowParagraph([new FloatPiece(50, 300) { X = 300, Wrap = Wrap.Around }, Text("beside")]) { Setting = out40.Setting }]) { Left = 72 });
        Assert.Equal(2, pdf.GetPage(1).Letters.Count(l => l.StartBaseLine.X is > 30 and < 33.5));
    }

    [Fact]
    public void A_blank_last_line_gets_no_page_of_its_own()
    {
        var line = new SetText([Text("x")], Setting.Default).Next(0, 300).Height;
        Section Of(FlowBlock last) => new([.. Enumerable.Range(0, 5).Select(_ => Paragraph("text") with { After = 0 }), last]) { PageHeight = 144 + (line * 5.7f), Top = 72, Bottom = 72 };
        using var blank = Write(Of(new FlowParagraph([new TabPiece(Look.Default), Text(" ")])));
        Assert.Equal(1, blank.NumberOfPages);
        using var seen = Write(Of(new FlowParagraph([Text("seen")])));
        Assert.Equal(2, seen.NumberOfPages);
    }

    [Fact]
    public void A_coloured_line_before_a_page_break_is_drawn()
    {
        var band = new FlowParagraph([new NewPagePiece()]) { Shade = SKColors.Red };
        static int Dark(FlowBlock band) => FlowPages.Lay(new Flow([new Section([Paragraph("one"), band, Paragraph("two")])]), null, TestContext.Current.CancellationToken) is [var first, _] ? Red(first) : -1;
        static int Red(DrawnPage page)
        {
            using var bitmap = new SKBitmap((int)page.Width, (int)page.Height);
            using var canvas = new SKCanvas(bitmap);
            canvas.Clear(SKColors.White);
            page.Draw(canvas, new Dictionary<SKTypeface, SKTypeface>());
            return bitmap.Pixels.Count(p => p == SKColors.Red);
        }

        Assert.True(Dark(band) > 1000);
        Assert.Equal(0, Dark(band with { Shade = null }));
    }

    [Fact]
    public void Pictures_side_by_side_in_a_header_dont_push_each_other()
    {
        var picture = new PicturePiece([], 100, 30, string.Empty);
        Section Of(float x) => new([Paragraph("body")]) { Header = [new FlowParagraph([new FloatPiece(100, 130) { X = x, Wrap = Wrap.Above }, picture])], HeaderAt = 36, Top = 72 };
        double Top(float x)
        {
            using var pdf = Write(Of(x));
            return pdf.GetPage(1).Height - pdf.GetPage(1).Letters[0].StartBaseLine.Y;
        }

        Assert.InRange(Top(300), 72, 90);
        Assert.True(Top(50) > 150);
    }

    [Fact]
    public void Text_goes_around_a_box()
    {
        var box = new FloatPiece(200, 80) { X = 0, Y = 0, Wrap = Wrap.Around, Fill = SKColors.Red };
        using var pdf = Write(new Section([new FlowParagraph([box, Text(Many(12))])]));
        var page = pdf.GetPage(1);
        var top = page.Height - 72;
        Assert.All(page.Letters.Where(l => l.StartBaseLine.Y > top - 80), l => Assert.True(l.StartBaseLine.X >= 271));
        Assert.Contains(page.Letters, l => l.StartBaseLine.Y < top - 95 && l.StartBaseLine.X < 80);
    }

    [Fact]
    public void Impossible_sizes_still_end()
    {
        var big = new FlowTable([5, 5], [new([Cell(Many(30)), Cell("x")]) { Exact = true, Height = 5000 }, new([Cell(Many(3)), Cell("y")]) { KeepTogether = true }]);
        using var pdf = Write(new Section([Paragraph("x"), big, new FlowParagraph([new FloatPiece(9000, 9000) { Wrap = Wrap.Above }, new FloatPiece(300, 9000) { Wrap = Wrap.Around }, Text("after")])]) { PageWidth = 100, PageHeight = 90, Left = 70, Right = 70, Top = 80, Bottom = 80 });
        Assert.InRange(pdf.NumberOfPages, 1, 2000);
    }

    [Fact]
    public void Fonts_carry_only_the_letters_in_use()
    {
        var path = Path.Combine(_folder, "small.pdf");
        PdfPress.Write(FlowPages.Lay(new Flow([new Section([Paragraph("Only a few letters, café, 日本語")])]), null, TestContext.Current.CancellationToken), path, null, null, null, TestContext.Current.CancellationToken);
        Assert.InRange(new FileInfo(path).Length, 1000, 120_000);
        using var pdf = PdfDocument.Open(path);
        Assert.Contains("café", string.Concat(pdf.GetPage(1).Letters.Select(l => l.Value)), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Nowhere Gothic Book", "Arial")]
    [InlineData("Nowhere Book", "Arial")]
    [InlineData("Century Nowhere Gothic", "Arial")]
    [InlineData("Nowhere Garamond", "Times New Roman")]
    [InlineData("Bookman Nowhere", "Times New Roman")]
    public void A_missing_font_gets_one_of_its_kind(string missing, string kind) =>
        Assert.Equal(FontBook.Find(kind).FamilyName, FontBook.Find(missing).FamilyName);

    [Fact]
    public void Common_office_fonts_have_a_stand_in_everywhere()
    {
        var expected = OperatingSystem.IsWindows() ? "Calibri Cambria Arial Times New Roman Courier New" : "Carlito Caladea Liberation Sans Liberation Serif Liberation Mono";
        var found = new[] { "Calibri", "Cambria", "Arial", "Times New Roman", "Courier New" }.Select(f => FontBook.Find(f)).ToList();
        if (OperatingSystem.IsWindows() || !FontBook.Has("Calibri"))
        {
            Assert.All(found, f => Assert.Contains(f.FamilyName, expected, StringComparison.Ordinal));
        }

        Assert.All(new[] { "Calibri", "Arial", "Times New Roman" }, f => Assert.True(FontBook.Find(f, bold: true, italic: true) is { IsBold: true, IsItalic: true }));

        // The same line breaks on both systems.
        Assert.Equal([16, 31, 44, 54, 70, 82], new SetText([Text(Words)], Setting.Default).Lines(80).Select(l => l.End).Take(6));
    }

    [Fact]
    public void Many_documents_at_once_come_out_the_same()
    {
        var flow = new Flow([new Section([Paragraph(Many(20)), Paragraph("یہ اردو کا ایک نمونہ ہے 2026"), Paragraph("日本語のテキスト")])]);
        var made = new string[24];
        Parallel.For(0, made.Length, new ParallelOptions { MaxDegreeOfParallelism = 6 }, i =>
        {
            var path = Path.Combine(_folder, i + ".pdf");
            PdfPress.Write(FlowPages.Lay(flow), path, null, null, null, CancellationToken.None);
            using var pdf = PdfDocument.Open(path);
            made[i] = string.Concat(pdf.GetPages().SelectMany(p => p.Letters).Select(l => $"{l.Value}{l.StartBaseLine.X:0.0},{l.StartBaseLine.Y:0.0};"));
        });
        Assert.Single(made.Distinct());
    }
}
