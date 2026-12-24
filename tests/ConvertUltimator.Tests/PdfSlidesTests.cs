using ConvertUltimator.Core;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Layout.Shapes;
using ConvertUltimator.Core.Converters.Documents.Slides;
using ConvertUltimator.Core.Converters.Documents.Slides.Pptx;
using ConvertUltimator.Core.Formats;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using ImageMagick;
using SkiaSharp;

namespace ConvertUltimator.Tests;

/// <summary>PDF pages that become slides.</summary>
public sealed class PdfSlidesTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("cu-pdf-slides-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private async Task<Deck> Make(PdfFixture pdf, ConvertOptions? options = null)
    {
        var made = await PdfFixture.ConvertAsync(_folder, [pdf.Save(_folder)], "pptx", options, Ct);
        using (var file = PresentationDocument.Open(made.Path, false))
        {
            Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(file, Ct).Select(e => e.Description));
        }

        return PptxReader.Read(made.Path, Ct);
    }

    private static List<SlideShape> Texts(Slide slide) => [.. slide.Items.OfType<SlideShape>().Where(s => s.Text is not null)];

    private static string Said(SlideShape shape) => string.Join('\n', shape.Text!.Paragraphs.Select(p => string.Concat(p.Pieces.OfType<TextPiece>().Select(t => t.Text))));

    [Fact]
    public async Task Text_can_be_edited_and_pictures_moved_where_they_were()
    {
        var photo = Path.Combine(_folder, "photo.png");
        await File.WriteAllBytesAsync(photo, OfficeSamples.Photo(300, 200, MagickFormat.Png), Ct);
        using var pdf = new PdfFixture(960, 540, "Ada Lovelace");
        pdf.Canvas.Clear(new SKColor(0x10, 0x40, 0x80));
        pdf.At(80, 90, "Fruit prices", PdfFixture.Font(40), SKColors.White);
        pdf.At(80, 180, "\u2022", PdfFixture.Font(20), SKColors.White).At(105, 180, "Apples are red", PdfFixture.Font(20), SKColors.White);
        pdf.At(80, 210, "\u2022", PdfFixture.Font(20), SKColors.White).At(105, 210, "Pears are green", PdfFixture.Font(20), SKColors.White);
        pdf.Picture(photo, 600, 200, 300, 200);
        pdf.NewPage(960, 540).At(80, 90, "Second page", PdfFixture.Font(30));

        var deck = await Make(pdf);
        Assert.Equal((960f, 540f, 2, "Ada Lovelace"), (deck.Width, deck.Height, deck.Slides.Count, deck.Author));
        var texts = Texts(deck.Slides[0]);
        var title = Assert.Single(texts, t => t.Role == SlideRole.Title);
        Assert.Equal("Fruit prices", Said(title));
        Assert.InRange(title.Place.Left, 77, 84);
        Assert.InRange(title.Place.Top, 40, 60);
        Assert.Equal(SKColors.White, title.Text!.Paragraphs[0].Pieces.OfType<TextPiece>().First().Look.Color);
        var list = Assert.Single(texts, t => t.Role != SlideRole.Title);
        Assert.Equal("Apples are red\nPears are green", Said(list));
        Assert.All(list.Text!.Paragraphs, p => Assert.Equal("\u2022", p.List?.Text));

        var picture = Assert.Single(deck.Slides[0].Items.OfType<SlidePicture>());
        Assert.True(Math.Abs(picture.Place.Left - 600) < 2 && Math.Abs(picture.Place.Width - 300) < 3, picture.Place.ToString());
        using var pixels = SKBitmap.Decode(picture.Bytes);
        Assert.True(pixels.GetPixel(pixels.Width / 2, pixels.Height / 2) is { Red: > 180, Green: < 90 });

        // Text and pictures aren't in the background a second time, so all that is left is its colour.
        Assert.Equal(new SKColor(0x10, 0x40, 0x80), Assert.IsType<SolidPaint>(deck.Slides[0].Background).Color);
        Assert.Equal("Second page", Said(Assert.Single(Texts(deck.Slides[1]))));
        Assert.Null((await Make(pdfAgain(), new ConvertOptions(RemoveMetadata: true))).Author);

        static PdfFixture pdfAgain() => new PdfFixture(300, 200, "Ada Lovelace").At(20, 50, "Hello");
    }

    [Fact]
    public async Task Text_at_an_angle_stays_part_of_the_drawing()
    {
        using var pdf = new PdfFixture(400, 300);
        pdf.At(50, 40, "Straight");
        pdf.Canvas.RotateDegrees(-45, 200, 200);
        pdf.At(180, 200, "Slanted", PdfFixture.Font(30), SKColors.Red);
        var slide = (await Make(pdf)).Slides[0];
        Assert.Equal("Straight", Said(Assert.Single(Texts(slide))));
        using var back = SKBitmap.Decode(Assert.IsType<PicturePaint>(slide.Background).Bytes);
        Assert.Contains(back.Pixels, p => p is { Red: > 200, Green: < 60, Blue: < 60 });
        Assert.DoesNotContain(back.Pixels, p => p is { Red: < 100, Green: < 100, Blue: < 100 });
    }

    [Fact]
    public async Task Cells_and_columns_get_text_boxes_of_their_own()
    {
        using var pdf = new PdfFixture();
        pdf.Table([["Fruit", "Count"], ["Apples", "12"], ["Pears", "7"]], [60, 60]);
        pdf.At(100, 300, "Left").At(140, 300, "Right").At(100, 400, "1995").At(131, 400, "1996").At(162, 400, "1997");
        var slide = (await Make(pdf)).Slides[0];
        Assert.Equal(["12", "1995", "1996", "1997", "7", "Apples", "Count", "Fruit", "Left", "Pears", "Right"], Texts(slide).Select(Said).Order(StringComparer.Ordinal));
        Assert.IsType<PicturePaint>(slide.Background);
    }

    [Fact]
    public async Task Lines_become_paragraphs_and_the_shadow_of_a_title_goes()
    {
        using var pdf = new PdfFixture(720, 540);
        pdf.At(102, 62, "Shadowed title", PdfFixture.Font(30), SKColors.LightGray).At(100, 60, "Shadowed title", PdfFixture.Font(30), SKColors.Navy);
        pdf.Y = 150;
        var prose = PdfFixture.Prose(5, 50);
        pdf.Paragraph(prose, 100, 500, PdfFixture.Font(16));
        var texts = Texts((await Make(pdf)).Slides[0]);
        Assert.Equal(["Shadowed title", prose], texts.OrderBy(t => t.Place.Top).Select(Said));
        Assert.True(texts.Single(t => Said(t) == prose).Text!.Wrap);
    }

    [Fact]
    public async Task Pages_of_other_sizes_fit_and_scans_stay_pictures()
    {
        var photo = Path.Combine(_folder, "scan.png");
        await File.WriteAllBytesAsync(photo, OfficeSamples.Noise(400, 600, SKEncodedImageFormat.Png), Ct);
        using var pdf = new PdfFixture(720, 540);
        pdf.At(50, 60, "First").NewPage(720, 540).At(50, 60, "Second");
        pdf.NewPage(540, 1080).At(60, 100, "High", PdfFixture.Font(20));
        pdf.NewPage(720, 540).Picture(photo, 0, 0, 720, 540);
        var made = await PdfFixture.ConvertAsync(_folder, [pdf.Save(_folder)], "pptx", null, Ct);
        Assert.Contains("Scanned pages stay pictures", made.Output.Note, StringComparison.Ordinal);
        var slides = PptxReader.Read(made.Path, Ct).Slides;
        var high = Assert.Single(Texts(slides[2]));
        Assert.Equal(10, high.Text!.Paragraphs[0].Pieces.OfType<TextPiece>().First().Look.Size, 0.1);
        Assert.InRange(high.Place.Left, 254, 258);
        Assert.Empty(Texts(slides[3]));
        Assert.IsType<PicturePaint>(slides[3].Background);
    }

    [Fact]
    public async Task Sideways_page_is_read_upright()
    {
        const string Text = "BT /F1 20 Tf 0 1 -1 0 100 50 Tm (Turned page) Tj ET";
        var path = PdfFixture.Raw(_folder, "turned.pdf", "<< /Type /Catalog /Pages 2 0 R >>", "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /Rotate 90 /MediaBox [0 0 400 600] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>",
            $"<< /Length {Text.Length} >>\nstream\n{Text}\nendstream", "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");
        var deck = PptxReader.Read((await PdfFixture.ConvertAsync(_folder, [path], "pptx", null, Ct)).Path, Ct);
        Assert.Equal((600f, 400f), (deck.Width, deck.Height));
        var text = Assert.Single(Texts(deck.Slides[0]));
        Assert.Equal("Turned page", Said(text));
        Assert.InRange(text.Place.Left, 48, 53);
        Assert.InRange(text.Place.Top, 78, 92);
        Assert.IsType<SolidPaint>(deck.Slides[0].Background);
    }
}
