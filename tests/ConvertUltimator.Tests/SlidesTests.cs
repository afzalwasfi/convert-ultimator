using System.IO.Compression;
using System.Text;
using ConvertUltimator.Core;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Layout.Shapes;
using ConvertUltimator.Core.Converters.Documents.Slides;
using ConvertUltimator.Core.Converters.Documents.Slides.Odp;
using ConvertUltimator.Core.Converters.Documents.Slides.Pptx;
using ConvertUltimator.Core.Converters.Documents.TextFiles;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using SkiaSharp;
using UglyToad.PdfPig;
using Side = ConvertUltimator.Core.Converters.Documents.Layout.Side;

namespace ConvertUltimator.Tests;

/// <summary>PowerPoint and OpenDocument presentations: read, drawn and written.</summary>
public sealed class SlidesTests : IDisposable
{
    private const string A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private const string P = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private const string R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

    private readonly string _folder = Directory.CreateTempSubdirectory("cu-slides").FullName;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        Directory.Delete(_folder, true);
        GC.SuppressFinalize(this);
    }

    [Fact]
    public void Text_takes_its_look_from_layout_master_and_theme()
    {
        var deck = PptxReader.Read(Pptx(
            Sp("title", null, "<a:r><a:t>The title</a:t></a:r>", ""),
            Sp("body", 1, "<a:pPr lvl=\"1\"/><a:r><a:t>Inner </a:t></a:r><a:r><a:rPr sz=\"1000\" i=\"1\"><a:solidFill><a:srgbClr val=\"00FF00\"><a:alpha val=\"50000\"/></a:srgbClr></a:solidFill></a:rPr><a:t>own</a:t></a:r>", "")), Token);

        var shapes = deck.Slides[0].Items.OfType<SlideShape>().ToList();
        var title = Assert.IsType<TextPiece>(Assert.Single(shapes[0].Text!.Paragraphs[0].Pieces));
        Assert.Equal((SlideRole.Title, "The title", 40f, true, "Georgia"), (shapes[0].Role, title.Text, title.Look.Size, title.Look.Bold, title.Look.Font));

        // Accent 1 is 4080C0; the master asks for half of its light.
        Assert.Equal(new SKColor(0x20, 0x40, 0x60), title.Look.Color);
        Assert.Equal(SKRect.Create(72, 36, 576, 72), shapes[0].Place);

        var body = shapes[1].Text!.Paragraphs[0];
        Assert.Equal((1, 54f, -18f, "–"), (body.Level, body.Setting.Left, body.Setting.First, body.List!.Text));
        var (inner, own) = ((TextPiece)body.Pieces[0], (TextPiece)body.Pieces[1]);
        Assert.Equal((24f, SKColors.Black, "Verdana"), (inner.Look.Size, inner.Look.Color, inner.Look.Font));
        Assert.Equal((10f, true, new SKColor(0, 255, 0, 128)), (own.Look.Size, own.Look.Italic, own.Look.Color));
    }

    [Fact]
    public void Things_on_the_master_are_behind_and_its_empty_places_are_not()
    {
        var slide = PptxReader.Read(Pptx(Sp(null, null, "<a:r><a:t>Mine</a:t></a:r>", Box(0, 0, 100, 20))), Token).Slides[0];
        Assert.Equal("Master box", Assert.Single(slide.Behind).Name);
        Assert.Equal(new SKColor(0xEE, 0xEE, 0xFF), Assert.IsType<SolidPaint>(slide.Background).Color);
    }

    [Fact]
    public void Groups_scale_what_is_in_them()
    {
        var inner = Sp(null, null, "<a:r><a:t>In</a:t></a:r>", Box(10, 10, 20, 20));
        var group = $"<p:grpSp><p:nvGrpSpPr><p:cNvPr id=\"9\" name=\"G\"/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr><p:grpSpPr><a:xfrm rot=\"5400000\"><a:off x=\"{Emu(100)}\" y=\"{Emu(100)}\"/><a:ext cx=\"{Emu(200)}\" cy=\"{Emu(100)}\"/><a:chOff x=\"0\" y=\"0\"/><a:chExt cx=\"{Emu(100)}\" cy=\"{Emu(50)}\"/></a:xfrm></p:grpSpPr>{inner}</p:grpSp>";
        var slide = PptxReader.Read(Pptx(group), Token).Slides[0];
        var found = Assert.IsType<SlideGroup>(Assert.Single(slide.Items));
        Assert.Equal(SKRect.Create(120, 120, 40, 40), found.Items[0].Place);

        // Turned to the right around the middle of the group, at 200, 150.
        var flat = Assert.Single(DeckPages.Flat(slide.Items));
        Assert.Equal((90f, 210f, 90f), (flat.Turn, MathF.Round(flat.Place.MidX), MathF.Round(flat.Place.MidY)));
    }

    [Fact]
    public void Lists_count_and_shrunk_text_is_smaller()
    {
        const string Auto = "<a:pPr><a:buAutoNum type=\"alphaLcParenR\" startAt=\"2\"/></a:pPr>";
        var body = $"<p:txBody><a:bodyPr><a:normAutofit fontScale=\"50000\" lnSpcReduction=\"10000\"/></a:bodyPr><a:p>{Auto}<a:r><a:rPr sz=\"2000\"/><a:t>One</a:t></a:r></a:p><a:p>{Auto}<a:r><a:t>Two</a:t></a:r></a:p></p:txBody>";
        var shape = $"<p:sp><p:nvSpPr><p:cNvPr id=\"5\" name=\"L\"/><p:cNvSpPr/><p:nvPr/></p:nvSpPr><p:spPr>{Box(0, 0, 200, 100)}</p:spPr>{body}</p:sp>";
        var text = Assert.IsType<SlideShape>(PptxReader.Read(Pptx(shape), Token).Slides[0].Items[0]).Text!;
        Assert.Equal(["b)", "c)"], text.Paragraphs.Select(p => p.List!.Text));
        Assert.Equal(10, ((TextPiece)text.Paragraphs[0].Pieces[0]).Look.Size);
        Assert.Equal((TextFit.Shrink, 0.9f), (text.Fit, MathF.Round(text.Paragraphs[0].Setting.Line, 3)));
    }

    [Fact]
    public void Each_shown_slide_becomes_a_page_with_its_words()
    {
        var output = Path.Combine(_folder, "out.pdf");
        DeckPages.WritePdf(Sample(), output, null, Token);
        using var pdf = PdfDocument.Open(output);
        Assert.Equal(2, pdf.NumberOfPages);
        var page = pdf.GetPage(1);
        Assert.Equal((720, 540), ((int)page.Width, (int)page.Height));
        var words = string.Concat(page.Letters.Select(l => l.Value)).Replace(" ", string.Empty, StringComparison.Ordinal);
        Assert.All(["Bigtitle", "Firstpoint", "Cellone", "Behindit"], w => Assert.Contains(w, words, StringComparison.Ordinal));
        Assert.DoesNotContain(pdf.GetPages(), p => p.Text.Contains("secret", StringComparison.Ordinal));
        Assert.Equal("Sample deck", pdf.Information.Title);
    }

    [Theory]
    [InlineData("pptx")]
    [InlineData("odp")]
    public void Written_files_hold_all_that_was_there(string format)
    {
        var path = Write(Sample(), format);
        if (format == "pptx")
        {
            AssertValid(path);
        }

        var deck = format == "pptx" ? PptxReader.Read(path, Token) : OdpReader.Read(path, Token);
        Assert.Equal((720f, 540f, "Sample deck", "Some One", "en-GB"), (deck.Width, deck.Height, deck.Title, deck.Author, deck.Language));
        Assert.Equal([false, true, false], deck.Slides.Select(s => s.Hidden));
        Assert.Equal("Say this\nand that", deck.Slides[0].Notes);
        var slide = deck.Slides[0];
        Assert.Equal(["Behind it"], slide.Behind.OfType<SlideShape>().Select(Words));
        Assert.Equal(new SKColor(0xFA, 0xFA, 0xD2), Assert.IsType<SolidPaint>(slide.Background).Color);

        var shapes = slide.Items.OfType<SlideShape>().ToList();
        var title = shapes.Single(s => s.Role == SlideRole.Title);
        Assert.Equal("Big title", Words(title));
        Near(new SKRect(50, 30, 670, 90), title.Place);

        var body = shapes.Single(s => s.Role == SlideRole.Body).Text!.Paragraphs;
        Assert.Equal(["First point", "Inside  it", "Step three", "Step four", "Plain\tend"], body.Select(p => string.Concat(p.Pieces.Select(x => x is TextPiece t ? t.Text : "\t"))));
        Assert.Equal(["•", "–", "3.", "4.", null], body.Select(p => p.List?.Text));
        Assert.Equal([0, 1, 0, 0, 0], body.Select(p => p.Level));
        Assert.Equal((36f, -18f), (MathF.Round(body[0].Setting.Left, 1), MathF.Round(body[0].Setting.First, 1)));
        var look = ((TextPiece)body[0].Pieces[0]).Look;
        Assert.Equal((20f, true, true, true, new SKColor(0xC0, 0, 0), "Verdana", "https://example.org/a"), (look.Size, look.Bold, look.Italic, look.Underline, look.Color, look.Font, look.Link));

        var arrow = shapes.Single(s => s.Name == "Arrow");
        Assert.Equal(("rightArrow", 30f, true), (Assert.IsType<PresetOutline>(arrow.Outline).Name, MathF.Round(arrow.Turn, 1), arrow.FlipX));
        Near(new SKRect(400, 100, 500, 150), arrow.Place);
        Assert.Equal(40_000, ((PresetOutline)arrow.Outline).Adjust!["adj1"]);
        var gradient = Assert.IsType<GradientPaint>(arrow.Fill);
        Assert.Equal((45f, 3), (MathF.Round(gradient.Angle), gradient.Stops.Count));
        Assert.Equal((new SKColor(255, 0, 0, 128), new SKColor(0, 0, 255)), (gradient.Stops[0].Color, gradient.Stops[^1].Color));
        Assert.Equal(("#slide3", "Turns right"), (arrow.Link, arrow.Alt));
        Assert.Equal((3f, 4f, 5f), (MathF.Round(arrow.Shadow!.X, 1), MathF.Round(arrow.Shadow.Y, 1), MathF.Round(arrow.Shadow.Blur, 1)));

        var line = shapes.Single(s => s.Name == "Way");
        Near(new SKRect(300, 200, 360, 240), line.Place);
        Assert.Equal((2f, ArrowKind.Oval, ArrowKind.Triangle), (MathF.Round(line.Line!.Width, 1), line.Line.Start!.Kind, line.Line.End!.Kind));
        Assert.Equal(new[] { 4f, 3f }, line.Line.Dashes);

        var own = shapes.Single(s => s.Name == "Own form");
        var path0 = Assert.IsType<PathOutline>(own.Outline).Paths[0];
        Assert.Equal([StepKind.Move, StepKind.Line, StepKind.Curve, StepKind.Close], path0.Steps.Select(s => s.Kind));
        Assert.Equal(0.5f, path0.Steps[1].A.X / path0.Width, 0.01f);
        Assert.Equal((90f, Side.Center), (own.Text!.Turn, own.Text.At));

        var group = Assert.Single(slide.Items.OfType<SlideGroup>());
        Assert.Equal(2, DeckPages.Flat([group]).Count());
        var picture = Assert.Single(slide.Items.OfType<SlidePicture>());
        Assert.Equal("A red box", picture.Alt);
        Near(new SKRect(600, 100, 660, 140), picture.Place);

        var table = Assert.Single(slide.Items.OfType<SlideTable>());
        Assert.Equal([100f, 60f, 40f], table.Columns.Select(c => MathF.Round(c, 1)));
        Assert.Equal((2, 1, "Cell one"), (table.Rows[0].Cells[0].Columns, table.Rows[0].Cells[0].Rows, Words(table.Rows[0].Cells[0].Text!)));
        Assert.True(table.Rows[0].Cells[1].Covered);
        Assert.Equal((2, true), (table.Rows[0].Cells[2].Rows, table.Rows[1].Cells[2].Covered));
        Assert.Equal((new SolidPaint(new SKColor(0xDD, 0xEE, 0xFF)), 1.5f), (table.Rows[0].Cells[0].Fill, MathF.Round(table.Rows[0].Cells[0].Border.Bottom.Width, 1)));
        Assert.Equal("Third", Words(Assert.IsType<SlideShape>(deck.Slides[2].Items[0])));
    }

    [Fact]
    public void Slides_that_look_the_same_behind_share_a_layout()
    {
        var path = Write(new Deck(720, 540, [.. Enumerable.Range(1, 5).Select(n => new Slide([Said("Number " + n)]) { Behind = [Said("Foot"), Said(n.ToString(System.Globalization.CultureInfo.InvariantCulture)) with { Role = SlideRole.Number }] })]), "pptx");
        AssertValid(path);
        using (var zip = ZipFile.OpenRead(path))
        {
            Assert.Single(zip.Entries, e => e.FullName.StartsWith("ppt/slideLayouts/slideLayout", StringComparison.Ordinal));
        }

        // The number is a field, so each slide still shows its own.
        Assert.Equal(["1", "2", "3", "4", "5"], PptxReader.Read(path, Token).Slides.Select(s => Words((SlideShape)s.Behind[1])));
    }

    [Theory]
    [InlineData("pptx")]
    [InlineData("odp")]
    public void Pictures_that_other_programs_do_not_know_are_drawn(string format)
    {
        var svg = Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"40\" height=\"20\"><rect width=\"40\" height=\"20\" fill=\"#00FF00\"/></svg>");
        var place = SKRect.Create(10, 10, 80, 40);
        var chart = new SlideChart(place, "Sales", (page, area) => page.Fill(area, SKColors.Blue)) { Words = ["Sales", "North"] };
        var broken = new SlidePicture(place, [1, 2, 3]) { Alt = "Lost picture" };
        var path = Write(new Deck(720, 540, [new Slide([new SlidePicture(place, svg), chart, broken])]), format);
        var items = (format == "pptx" ? PptxReader.Read(path, Token) : OdpReader.Read(path, Token)).Slides[0].Items;

        Assert.Equal(new SKColor(0, 255, 0), Dot(Assert.IsType<SlidePicture>(items[0]).Bytes));
        var drawn = Assert.IsType<SlidePicture>(items[1]);
        Assert.Equal((SKColors.Blue, "Sales, North"), (Dot(drawn.Bytes), drawn.Alt));
        Assert.Equal("Lost picture", Words(Assert.IsType<SlideShape>(items[2])));
    }

    [Theory]
    [InlineData("")]
    [InlineData("pptx")]
    [InlineData("odp")]
    public void Round_dots_stay_apart(string format)
    {
        // Dots of 10 points with gaps of 10, as PowerPoint counts them: round ends belong to the dash.
        var line = new SlideShape(new SKRect(100, 100, 300, 100)) { Outline = new PresetOutline("line"), Line = new Pen(10, SKColors.Black) { Cap = SKStrokeCap.Round, Dashes = [1, 1] } };
        var deck = new Deck(720, 540, [new Slide([line])]);
        if (format.Length > 0)
        {
            var path = Write(deck, format);
            deck = format == "pptx" ? PptxReader.Read(path, Token) : OdpReader.Read(path, Token);
            Assert.Equal([1f, 1f], ((SlideShape)deck.Slides[0].Items[0]).Line!.Dashes.Select(d => MathF.Round(d, 1)));
        }

        using var seen = new SKBitmap(720, 540);
        using var canvas = new SKCanvas(seen);
        canvas.Clear(SKColors.White);
        DeckPages.Make(deck, Token)[0].Draw(canvas, new Dictionary<SKTypeface, SKTypeface>());
        canvas.Flush();
        Assert.All(new[] { 120, 160, 200 }, x => Assert.True(seen.GetPixel(x, 100).Red < 50, "No dot."));
        Assert.All(new[] { 130, 170, 210 }, x => Assert.True(seen.GetPixel(x, 100).Red > 200, "No gap."));
    }

    [Fact]
    public void Cropped_pictures_keep_only_what_is_seen_in_OpenDocument()
    {
        using var bitmap = new SKBitmap(100, 50);
        bitmap.Erase(SKColors.Red);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.DrawRect(50, 0, 50, 50, new SKPaint { Color = SKColors.Blue });
        }

        var path = Write(new Deck(720, 540, [new Slide([new SlidePicture(SKRect.Create(0, 0, 50, 50), Png(bitmap)) { Crop = new SKRect(0.5f, 0, 0, 0) }])]), "odp");
        using var seen = SKBitmap.Decode(((SlidePicture)OdpReader.Read(path, Token).Slides[0].Items[0]).Bytes);
        Assert.Equal((50, 50, SKColors.Blue), (seen.Width, seen.Height, seen.GetPixel(2, 25)));
    }

    [Fact]
    public void OpenDocument_shapes_get_styles_from_their_parents_and_forms_from_their_formulas()
    {
        var deck = OdpReader.Read(Odp("""
            <draw:custom-shape draw:style-name="g1" svg:x="1in" svg:y="1in" svg:width="2in" svg:height="1in"><text:p text:style-name="p1">Two  <text:span text:style-name="t1">words</text:span><text:s text:c="2"/>end</text:p>
              <draw:enhanced-geometry svg:viewBox="0 0 200 100" draw:type="mine" draw:modifiers="50" draw:enhanced-path="M 0 0 L ?half 0 200 100 Z N"><draw:equation draw:name="half" draw:formula="$0 *2"/></draw:enhanced-geometry></draw:custom-shape>
            <draw:frame presentation:class="title" presentation:placeholder="true" svg:x="0in" svg:y="0in" svg:width="1in" svg:height="1in"><draw:text-box/></draw:frame>
            """), Token);
        Assert.Equal((720f, 540f), (deck.Width, deck.Height));
        var shape = Assert.IsType<SlideShape>(Assert.Single(deck.Slides[0].Items));
        Assert.Equal(new SKRect(72, 72, 216, 144), shape.Place);

        // The colour is that of the parent, the line its own.
        Assert.Equal(new SolidPaint(new SKColor(0x11, 0x22, 0x33)), shape.Fill);
        Assert.Equal((3f, new SKColor(0xFF, 0, 0)), (shape.Line!.Width, shape.Line.Color));
        var steps = Assert.IsType<PathOutline>(shape.Outline).Paths[0];
        Assert.Equal(0.5f, steps.Steps[1].A.X / steps.Width, 0.001f);

        var text = shape.Text!.Paragraphs[0].Pieces.OfType<TextPiece>().ToList();
        Assert.Equal("Two words  end", string.Concat(text.Select(t => t.Text)));
        Assert.Equal("words", Assert.Single(text, t => t.Look.Bold).Text);
        Assert.All(text, t => Assert.Equal(30, t.Look.Size));
        Assert.Equal(["On the master"], deck.Slides[0].Behind.OfType<SlideShape>().Select(Words));
    }

    [Fact]
    public void The_words_become_a_document()
    {
        var document = SlideWords.ToDocument(Sample(), Token);
        Assert.Equal("Big title", DocumentText.Plain(Assert.Single(document.Blocks.OfType<Heading>()).Content));
        var text = Markdown.Write(document);
        Assert.All(["# Big title", "First point", "  - Inside", "3. Step three", "4. Step four", "| Cell one", "![A red box](", "Third"], w => Assert.Contains(w, text, StringComparison.Ordinal));
        Assert.DoesNotContain("secret", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Behind it", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Say this", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Every_ready_made_shape_can_be_drawn_and_written()
    {
        var names = PresetForms.Names.ToList();
        Assert.True(names.Count > 180);
        foreach (var (w, h) in new[] { (100f, 40f), (0f, 0f), (1f, 5000f) })
        {
            foreach (var name in names)
            {
                var form = Form.Of(new PresetOutline(name), w, h);
                Assert.NotEmpty(form.Paths);
                Assert.All(form.Paths.SelectMany(p => p.Steps), s => Assert.True(float.IsFinite(s.A.X + s.A.Y + s.B.X + s.B.Y + s.C.X + s.C.Y), name));
            }
        }

        var deck = new Deck(720, 540, [new Slide([.. names.Select((n, i) => new SlideShape(SKRect.Create(i % 20 * 36, i / 20 * 36, 30, 30)) { Name = n, Outline = new PresetOutline(n), Line = new Pen(1, SKColors.Black) })])]);
        var path = Write(deck, "pptx");
        AssertValid(path);
        Assert.Equal(names, PptxReader.Read(path, Token).Slides[0].Items.OfType<SlideShape>().Select(s => ((PresetOutline)s.Outline).Name));
    }

    [Theory]
    [InlineData("pptx")]
    [InlineData("odp")]
    public void Damaged_files_end_in_a_plain_message(string format)
    {
        var good = File.ReadAllBytes(Write(Sample(), format));
        Deck Read(string path) => format == "pptx" ? PptxReader.Read(path, Token) : OdpReader.Read(path, Token);
        var path = Path.Combine(_folder, "bad." + format);
        foreach (var bytes in new[] { [], good[..100], good[..(good.Length / 2)], Encoding.UTF8.GetBytes("no zip at all") })
        {
            File.WriteAllBytes(path, bytes);
            Assert.ThrowsAny<ConversionException>(() => Read(path));
        }

        // Each part in turn is cut off, empty, or has nonsense for its numbers.
        var random = new Random(5);
        List<string> parts;
        using (var zip = new ZipArchive(new MemoryStream(good)))
        {
            parts = [.. zip.Entries.Select(e => e.FullName).Where(n => n.EndsWith(".xml", StringComparison.Ordinal) || n.EndsWith(".rels", StringComparison.Ordinal))];
        }

        foreach (var part in parts)
        {
            foreach (var change in new Func<string, string>[]
            {
                s => s[..(s.Length / 2)],
                _ => "<x/>",
                s => System.Text.RegularExpressions.Regex.Replace(s, "\"-?[0-9.]+(pt|%)?\"", m => random.Next(6) switch { 0 => "\"-99999999999999\"", 1 => "\"NaN\"", 2 => "\"1e300\"", 3 => "\"\"", 4 => "\"9999999\"", _ => m.Value }),
            })
            {
                File.WriteAllBytes(path, Changed(good, part, change));
                try
                {
                    DeckPages.Make(Read(path), Token);
                }
                catch (ConversionException ex)
                {
                    Assert.EndsWith(".", ex.Message, StringComparison.Ordinal);
                }
            }
        }
    }

    [Theory]
    [InlineData("pptx")]
    [InlineData("odp")]
    public void Groups_without_end_do_no_harm(string format)
    {
        // Very deep files are refused; what is still read must not fail either.
        Assert.Contains("nested", Assert.Throws<ConversionException>(() => Open(3000)).Message, StringComparison.Ordinal);
        Assert.Empty(Open(100).Slides[0].Items);

        Deck Open(int deep)
        {
            var (open, close) = format == "pptx" ? ("<p:grpSp><p:grpSpPr/>", "</p:grpSp>") : ("<draw:g>", "</draw:g>");
            var nested = string.Concat(Enumerable.Repeat(open, deep)) + string.Concat(Enumerable.Repeat(close, deep));
            return format == "pptx" ? PptxReader.Read(Pptx(nested), Token) : OdpReader.Read(Odp(nested), Token);
        }
    }

    [Fact]
    public void Stopping_works_everywhere()
    {
        var stopped = new CancellationToken(true);
        var (pptx, odp) = (Write(Sample(), "pptx"), Write(Sample(), "odp"));
        var output = Path.Combine(_folder, "never");
        foreach (var action in new Action[]
        {
            () => PptxReader.Read(pptx, stopped), () => OdpReader.Read(odp, stopped), () => PptxWriter.Write(Sample(), output, stopped), () => OdpWriter.Write(Sample(), output, stopped),
            () => DeckPages.WritePdf(Sample(), output, null, stopped), () => SlideWords.ToDocument(Sample(), stopped),
        })
        {
            Assert.ThrowsAny<OperationCanceledException>(action);
        }
    }

    /// <summary>One of everything.</summary>
    private static Deck Sample()
    {
        var look = new Look { Font = "Verdana", Size = 20, Color = new SKColor(0x22, 0x22, 0x22) };
        SlideParagraph Point(string text, string mark, int level, bool ordered = false, int number = 0, Look? own = null) => new([new TextPiece(text, own ?? look)])
        {
            Level = level, End = look, List = new ListMark(mark, look, 0, level, ordered, number), Setting = new Setting { LetterHeight = 1.2f, Left = 36 * (level + 1), First = -18 },
        };
        var first = look with { Bold = true, Italic = true, Underline = true, Color = new SKColor(0xC0, 0, 0), Link = "https://example.org/a" };
        var body = new SlideShape(new SKRect(50, 110, 290, 400))
        {
            Role = SlideRole.Body,
            Text = new SlideText([Point("First point", "•", 0, own: first), Point("Inside  it", "–", 1), Point("Step three", "3.", 0, true, 3), Point("Step four", "4.", 0, true, 4), new SlideParagraph([new TextPiece("Plain", look), new TabPiece(look), new TextPiece("end", look)]) { End = look }]),
        };
        var arrow = new SlideShape(new SKRect(400, 100, 500, 150))
        {
            Name = "Arrow", Alt = "Turns right", Link = "#slide3", Turn = 30, FlipX = true, Line = new Pen(1, SKColors.Black), Shadow = new Shadow(new SKColor(0, 0, 0, 100), 3, 4, 5),
            Outline = new PresetOutline("rightArrow", new Dictionary<string, double> { ["adj1"] = 40_000, ["adj2"] = 50_000 }),
            Fill = new GradientPaint([new GradientStop(0, new SKColor(255, 0, 0, 128)), new GradientStop(0.5f, SKColors.White), new GradientStop(1, SKColors.Blue)]) { Angle = 45 },
        };
        var way = new SlideShape(new SKRect(300, 200, 360, 240)) { Name = "Way", Outline = new PresetOutline("line"), Line = new Pen(2, SKColors.Green) { Dashes = [4, 3], Start = new Arrow(ArrowKind.Oval), End = new Arrow(ArrowKind.Triangle) } };
        var own = new SlideShape(new SKRect(400, 200, 500, 300))
        {
            Name = "Own form", Fill = new PatternPaint("dkUpDiag", SKColors.Red, SKColors.Yellow),
            Outline = new PathOutline([new OutlinePath([Step.Move(0, 0), Step.Line(5, 0), Step.Curve(new SKPoint(10, 0), new SKPoint(10, 5), new SKPoint(10, 10)), Step.Close()], 10, 10)]),
            Text = Said("Sideways").Text! with { Turn = 90, At = Side.Center },
        };
        var group = new SlideGroup(new SKRect(300, 300, 380, 340), [Said("Left") with { Place = new SKRect(300, 300, 340, 340) }, Said("Right") with { Place = new SKRect(340, 300, 380, 340), Fill = new SolidPaint(SKColors.Orange) }]) { Turn = 15 };
        var edge = Edges.All(new Edge(1.5f, SKColors.Navy));
        SlideCell Cell(string text) => new() { Text = Said(text).Text, Border = edge };
        var table = new SlideTable(new SKRect(400, 320, 600, 400), [100, 60, 40],
        [
            new SlideRow(40, [Cell("Cell one") with { Columns = 2, Fill = new SolidPaint(new SKColor(0xDD, 0xEE, 0xFF)) }, new SlideCell { Covered = true }, Cell("Tall") with { Rows = 2 }]),
            new SlideRow(40, [Cell("Two"), Cell("Three"), new SlideCell { Covered = true }]),
        ]);
        using var bitmap = new SKBitmap(60, 40);
        bitmap.Erase(SKColors.Red);
        var slide = new Slide([Said("Big title") with { Role = SlideRole.Title, Place = new SKRect(50, 30, 670, 90) }, body, arrow, way, own, group, new SlidePicture(new SKRect(600, 100, 660, 140), Png(bitmap)) { Alt = "A red box" }, table])
        {
            Background = new SolidPaint(new SKColor(0xFA, 0xFA, 0xD2)), Notes = "Say this\nand that", Behind = [Said("Behind it") with { Place = new SKRect(50, 500, 300, 530) }],
        };
        return new Deck(720, 540, [slide, new Slide([Said("secret")]) { Hidden = true }, new Slide([Said("Third")])]) { Title = "Sample deck", Author = "Some One", Language = "en-GB" };
    }

    private static SlideShape Said(string text) => new(new SKRect(50, 50, 350, 90)) { Text = new SlideText([new SlideParagraph([new TextPiece(text, new Look { Font = "Verdana", Size = 14 })])]) };

    private static string Words(SlideShape shape) => shape.Text is null ? string.Empty : Words(shape.Text);

    private static string Words(SlideText text) => string.Join('\n', text.Paragraphs.Select(p => string.Concat(p.Pieces.OfType<TextPiece>().Select(t => t.Text))));

    private static void Near(SKRect expected, SKRect found) => Assert.True(Math.Abs(expected.Left - found.Left) + Math.Abs(expected.Top - found.Top) + Math.Abs(expected.Right - found.Right) + Math.Abs(expected.Bottom - found.Bottom) < 0.5f, $"{found} is not {expected}");

    private static byte[] Png(SKBitmap bitmap)
    {
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static SKColor Dot(byte[] picture)
    {
        using var bitmap = SKBitmap.Decode(picture);
        return bitmap.GetPixel(bitmap.Width / 2, bitmap.Height / 2);
    }

    private string Write(Deck deck, string format)
    {
        var path = Path.Combine(_folder, $"{Guid.NewGuid():N}.{format}");
        if (format == "pptx")
        {
            PptxWriter.Write(deck, path, Token);
        }
        else
        {
            OdpWriter.Write(deck, path, Token);
        }

        return path;
    }

    private static void AssertValid(string path)
    {
        using var document = PresentationDocument.Open(path, false);
        Assert.Empty(new OpenXmlValidator(FileFormatVersions.Microsoft365).Validate(document, Token).Select(e => $"{e.Part?.Uri} {e.Path?.XPath}: {e.Description}"));
    }

    private static byte[] Changed(byte[] file, string part, Func<string, string> change)
    {
        using var stream = new MemoryStream();
        stream.Write(file);
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Update, true))
        {
            var entry = zip.GetEntry(part)!;
            string text;
            using (var reader = new StreamReader(entry.Open()))
            {
                text = reader.ReadToEnd();
            }

            entry.Delete();
            using var writer = new StreamWriter(zip.CreateEntry(part).Open());
            writer.Write(change(text));
        }

        return stream.ToArray();
    }

    private static long Emu(float points) => (long)(points * 12700);

    private static string Box(float x, float y, float w, float h) => $"<a:xfrm><a:off x=\"{Emu(x)}\" y=\"{Emu(y)}\"/><a:ext cx=\"{Emu(w)}\" cy=\"{Emu(h)}\"/></a:xfrm>";

    private static string Sp(string? holder, int? index, string paragraph, string look) =>
        $"<p:sp><p:nvSpPr><p:cNvPr id=\"4\" name=\"S\"/><p:cNvSpPr/><p:nvPr>{(holder is null ? string.Empty : $"<p:ph type=\"{holder}\"{(index is null ? string.Empty : $" idx=\"{index}\"")}/>")}</p:nvPr></p:nvSpPr><p:spPr>{look}</p:spPr><p:txBody><a:bodyPr/><a:p>{paragraph}</a:p></p:txBody></p:sp>";

    /// <summary>A file with one slide, whose look comes from its layout, master, theme and presentation.</summary>
    private string Pptx(params string[] shapes)
    {
        static string Tree(string content) => $"<p:spTree><p:nvGrpSpPr><p:cNvPr id=\"1\" name=\"\"/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr><p:grpSpPr/>{content}</p:spTree>";
        const string Spaces = $"xmlns:a=\"{A}\" xmlns:p=\"{P}\" xmlns:r=\"{R}\"";
        static string Links(params string[] targets) => $"<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">{string.Concat(targets.Select((t, i) => $"<Relationship Id=\"r{i + 1}\" Type=\"{R}/{t.Split('=')[0]}\" Target=\"{t.Split('=')[1]}\"/>"))}</Relationships>";
        const string Level = "<a:defRPr sz=\"2400\"><a:solidFill><a:schemeClr val=\"tx1\"/></a:solidFill><a:latin typeface=\"+mn-lt\"/></a:defRPr>";
        return Zip("in.pptx",
            ("_rels/.rels", Links("officeDocument=ppt/presentation.xml")),
            ("ppt/presentation.xml", $"<p:presentation {Spaces}><p:sldIdLst><p:sldId id=\"256\" r:id=\"r1\"/></p:sldIdLst><p:sldSz cx=\"9144000\" cy=\"6858000\"/></p:presentation>"),
            ("ppt/_rels/presentation.xml.rels", Links("slide=slides/slide1.xml")),
            ("ppt/slides/slide1.xml", $"<p:sld {Spaces}><p:cSld>{Tree(string.Concat(shapes))}</p:cSld></p:sld>"),
            ("ppt/slides/_rels/slide1.xml.rels", Links("slideLayout=../slideLayouts/slideLayout1.xml")),
            ("ppt/slideLayouts/slideLayout1.xml", $"<p:sldLayout {Spaces}><p:cSld>{Tree(Sp("title", null, "<a:r><a:t>Click</a:t></a:r>", Box(72, 36, 576, 72)))}</p:cSld></p:sldLayout>"),
            ("ppt/slideLayouts/_rels/slideLayout1.xml.rels", Links("slideMaster=../slideMasters/slideMaster1.xml")),
            ("ppt/slideMasters/slideMaster1.xml", $"""
                <p:sldMaster {Spaces}><p:cSld><p:bg><p:bgPr><a:solidFill><a:srgbClr val="EEEEFF"/></a:solidFill><a:effectLst/></p:bgPr></p:bg>{Tree(Sp("body", 1, "<a:r><a:t>Click</a:t></a:r>", Box(72, 120, 576, 300))
                + $"<p:sp><p:nvSpPr><p:cNvPr id=\"8\" name=\"Master box\"/><p:cNvSpPr/><p:nvPr/></p:nvSpPr><p:spPr>{Box(0, 0, 720, 20)}<a:prstGeom prst=\"rect\"/></p:spPr></p:sp>")}</p:cSld>
                <p:clrMap bg1="lt1" tx1="dk1" bg2="lt2" tx2="dk2" accent1="accent1" accent2="accent2" accent3="accent3" accent4="accent4" accent5="accent5" accent6="accent6" hlink="hlink" folHlink="folHlink"/>
                <p:txStyles><p:titleStyle><a:lvl1pPr><a:defRPr sz="4000" b="1"><a:solidFill><a:schemeClr val="accent1"><a:lumMod val="50000"/></a:schemeClr></a:solidFill><a:latin typeface="+mj-lt"/></a:defRPr></a:lvl1pPr></p:titleStyle>
                <p:bodyStyle><a:lvl1pPr marL="457200" indent="-457200"><a:buChar char="•"/>{Level}</a:lvl1pPr><a:lvl2pPr marL="685800" indent="-228600"><a:buChar char="–"/>{Level}</a:lvl2pPr></p:bodyStyle></p:txStyles></p:sldMaster>
                """),
            ("ppt/slideMasters/_rels/slideMaster1.xml.rels", Links("theme=../theme/theme1.xml")),
            ("ppt/theme/theme1.xml", $"<a:theme xmlns:a=\"{A}\"><a:themeElements><a:clrScheme name=\"x\"><a:dk1><a:sysClr val=\"windowText\" lastClr=\"000000\"/></a:dk1><a:lt1><a:srgbClr val=\"FFFFFF\"/></a:lt1><a:accent1><a:srgbClr val=\"4080C0\"/></a:accent1></a:clrScheme><a:fontScheme name=\"x\"><a:majorFont><a:latin typeface=\"Georgia\"/></a:majorFont><a:minorFont><a:latin typeface=\"Verdana\"/></a:minorFont></a:fontScheme></a:themeElements></a:theme>"));
    }

    private string Odp(string shapes)
    {
        var spaces = string.Join(' ', Odf.Spaces.Select(s => $"xmlns:{s.Key}=\"{s.Value}\""));
        return Zip("in.odp",
            ("content.xml", $"""
                <office:document-content {spaces}><office:automatic-styles>
                <style:style style:name="g1" style:family="graphic" style:parent-style-name="base"><style:graphic-properties draw:stroke="solid" svg:stroke-width="3pt" svg:stroke-color="#ff0000"/></style:style>
                <style:style style:name="p1" style:family="paragraph"><style:text-properties fo:font-size="30pt"/></style:style>
                <style:style style:name="t1" style:family="text"><style:text-properties fo:font-weight="bold"/></style:style>
                </office:automatic-styles><office:body><office:presentation><draw:page draw:name="one" draw:master-page-name="M">{shapes}</draw:page></office:presentation></office:body></office:document-content>
                """),
            ("styles.xml", $"""
                <office:document-styles {spaces}><office:styles><style:style style:name="base" style:family="graphic"><style:graphic-properties draw:stroke="none" draw:fill="solid" draw:fill-color="#112233"/></style:style></office:styles>
                <office:automatic-styles><style:page-layout style:name="L"><style:page-layout-properties fo:page-width="10in" fo:page-height="7.5in"/></style:page-layout></office:automatic-styles>
                <office:master-styles><style:master-page style:name="M" style:page-layout-name="L"><draw:frame svg:x="1in" svg:y="6in" svg:width="3in" svg:height="1in"><draw:text-box><text:p>On the master</text:p></draw:text-box></draw:frame>
                <draw:frame presentation:class="title" svg:x="1in" svg:y="0in" svg:width="3in" svg:height="1in"><draw:text-box><text:p>Click here</text:p></draw:text-box></draw:frame></style:master-page></office:master-styles></office:document-styles>
                """));
    }

    private string Zip(string name, params (string Name, string Text)[] parts)
    {
        var path = Path.Combine(_folder, name);
        File.Delete(path);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (part, text) in parts)
        {
            using var writer = new StreamWriter(zip.CreateEntry(part).Open());
            writer.Write(text);
        }

        return path;
    }
}
