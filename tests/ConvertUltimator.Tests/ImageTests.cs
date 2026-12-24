using System.Net;
using System.Net.Sockets;
using System.Text;
using ConvertUltimator.Core;
using ConvertUltimator.Core.Converters.Images;
using ConvertUltimator.Core.Engine;
using ConvertUltimator.Core.Formats;
using ImageMagick;
using UglyToad.PdfPig;

namespace ConvertUltimator.Tests;

public sealed class ImageTests : IDisposable
{
    private static readonly string[] From = ["jpg", "png", "webp", "avif", "heic", "gif", "bmp", "tiff", "ico", "svg", "psd", "jxl", "jp2", "tga", "raw"];
    private static readonly string[] To = ["jpg", "png", "webp", "avif", "gif", "bmp", "tiff", "ico", "jxl", "jp2", "tga"];
    private static readonly ConvertOptions Plain = new();

    private readonly string _folder = Directory.CreateTempSubdirectory("cu-image-").FullName;
    private readonly ImageConverter _converter = new(NullAppLog.Instance);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public static TheoryData<string, string> Pairs()
    {
        var data = new TheoryData<string, string>();
        foreach (var from in From)
        {
            foreach (var to in To.Where(to => to != from).Append("pdf"))
            {
                data.Add(from, to);
            }
        }

        return data;
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string Put(string name, byte[] data)
    {
        var path = Path.Combine(_folder, name);
        File.WriteAllBytes(path, data);
        return path;
    }

    private async Task<ConversionOutput> Convert(string[] inputs, string to, ConvertOptions? options = null, CancellationToken? ct = null)
    {
        var work = Directory.CreateDirectory(Path.Combine(_folder, Guid.NewGuid().ToString("N"))).FullName;
        var format = FileFormats.Get(to);
        var request = new ConversionRequest(inputs, FileFormats.OfFile(inputs[0])!, format, Path.Combine(work, "result" + format.Extension), work, options ?? Plain);
        return await _converter.ConvertAsync(request, new Progress<double>(), ct ?? Token);
    }

    private async Task<byte[]> One(byte[] data, string from, string to, ConvertOptions? options = null) =>
        await File.ReadAllBytesAsync(Assert.Single((await Convert([Put($"in{Guid.NewGuid():N}.{from}", data)], to, options)).Outputs), Token);

    private static MagickImage Read(byte[] data, string format) => new(data, new MagickReadSettings { Format = ImageSamples.Coder(format) });

    private static (int R, int G, int B) Pixel(IMagickImage<byte> image, double x, double y)
    {
        using var copy = image.Clone();
        copy.ColorSpace = ColorSpace.sRGB;
        using var pixels = copy.GetPixels();
        var colour = pixels.GetPixel((int)(x * image.Width), (int)(y * image.Height)).ToColor()!;
        return (colour.R, colour.G, colour.B);
    }

    private static void Near((int R, int G, int B) expected, (int R, int G, int B) actual, int tolerance = 12) =>
        Assert.True(Math.Abs(expected.R - actual.R) <= tolerance && Math.Abs(expected.G - actual.G) <= tolerance && Math.Abs(expected.B - actual.B) <= tolerance, $"Expected {expected}, got {actual}.");

    /// <summary>The quarters, numbered from the top left, where each should be.</summary>
    private static void Quarters(IMagickImage<byte> image, int tolerance = 12, params int[] order)
    {
        order = order.Length == 0 ? [0, 1, 2, 3] : order;
        for (var i = 0; i < 4; i++)
        {
            Near(ImageSamples.Quarters[order[i]], Pixel(image, i % 2 == 0 ? 0.25 : 0.75, i < 2 ? 0.25 : 0.75), tolerance);
        }
    }

    /// <summary>Draws a page with a different engine, as a PDF reader would.</summary>
    private static MagickImage Draw(byte[] pdf, int page = 0)
    {
#pragma warning disable CA1416 // Runs on Windows and Linux.
        using var bitmap = PDFtoImage.Conversion.ToImage(pdf, page: page, options: new PDFtoImage.RenderOptions(Dpi: 72));
#pragma warning restore CA1416
        using var png = bitmap.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        return new MagickImage(png.ToArray(), new MagickReadSettings { Format = MagickFormat.Png });
    }

    [Theory]
    [MemberData(nameof(Pairs))]
    public async Task Every_format_becomes_every_other(string from, string to)
    {
        Assert.True(_converter.Score(FileFormats.Get(from), FileFormats.Get(to), Plain) > 0);
        var result = await One(ImageSamples.File(from), from, to);
        var (width, height) = from == "raw" ? (256u, 192u) : (128u, 96u);
        if (to == "pdf")
        {
            using var page = Draw(result);
            Assert.Equal(width * 0.75, page.Width, 1.0);
            Quarters(page, 20);
            return;
        }

        using var frames = new MagickImageCollection(result, new MagickReadSettings { Format = ImageSamples.Coder(to) });
        var image = frames.MaxBy(f => f.Width)!;
        if (to == "ico")
        {
            // On a clear square.
            var side = from == "raw" ? 256u : 128u;
            Assert.Equal((side, side), (image.Width, image.Height));
            image.Crop(side, side * 3 / 4, Gravity.Center);
            image.ResetPage();
        }

        Assert.Equal((width, height), (image.Width, image.Height));
        Quarters(image, 20);
    }

    [Fact]
    public void Scores_nothing_it_cannot_do()
    {
        int Score(string from, string to, ConvertOptions? options = null) => _converter.Score(FileFormats.Get(from), FileFormats.Get(to), options ?? Plain);
        Assert.Equal(0, Score("jpg", "heic") + Score("jpg", "svg") + Score("jpg", "psd") + Score("jpg", "raw") + Score("jpg", "docx") + Score("pdf", "jpg") + Score("mp4", "gif"));
        foreach (var same in To)
        {
            Assert.Equal(0, Score(same, same));
            Assert.True(Score(same, same, new(Compress: true)) > 0 && Score(same, same, new(Resize: ResizeMode.Percent, Width: 50)) > 0);
        }
    }

    [Theory]
    [InlineData("jpg")]
    [InlineData("png")]
    [InlineData("webp")]
    [InlineData("avif")]
    [InlineData("gif")]
    [InlineData("bmp")]
    [InlineData("tiff")]
    [InlineData("ico")]
    [InlineData("jxl")]
    [InlineData("jp2")]
    [InlineData("tga")]
    public async Task Same_format_is_resized_and_compressed(string format)
    {
        using var small = Read(await One(ImageSamples.File(format), format, format, new(Resize: ResizeMode.Percent, Width: 50)), format);
        if (format != "ico")
        {
            Assert.Equal((64u, 48u), (small.Width, small.Height));
            Quarters(small, 25);
        }

        using var frames = new MagickImageCollection(await One(ImageSamples.File(format), format, format, new(Compress: true)), new MagickReadSettings { Format = ImageSamples.Coder(format) });
        var again = frames.MaxBy(f => f.Width)!;
        if (format == "ico")
        {
            again.Crop(128, 96, Gravity.Center);
            again.ResetPage();
        }

        Assert.Equal((128u, 96u), (again.Width, again.Height));
        Quarters(again, 25);
    }

    [Theory]
    [InlineData(ResizeMode.Percent, 50, 0, 64, 48)]
    [InlineData(ResizeMode.Percent, 200, 0, 256, 192)]
    [InlineData(ResizeMode.Fit, 64, 64, 64, 48)]
    [InlineData(ResizeMode.Fit, 0, 24, 32, 24)]
    [InlineData(ResizeMode.Fit, 32, 0, 32, 24)]
    [InlineData(ResizeMode.Fit, 1000, 1000, 128, 96)]
    [InlineData(ResizeMode.Fill, 50, 50, 50, 50)]
    [InlineData(ResizeMode.Fill, 300, 40, 300, 40)]
    public async Task Resizes_as_promised(ResizeMode mode, int width, int height, uint expectedWidth, uint expectedHeight)
    {
        foreach (var from in new[] { "jpg", "png", "svg", "heic" })
        {
            using var image = Read(await One(ImageSamples.File(from), from, "png", new(Resize: mode, Width: width, Height: height)), "png");
            Assert.Equal((expectedWidth, expectedHeight), (image.Width, image.Height));

            // Cropped from the middle, so all four colours stay in place.
            Quarters(image, 25);
        }
    }

    [Theory]
    [InlineData(300, 200, false)]
    [InlineData(1100, 733, false)]
    [InlineData(61, 700, false)]
    [InlineData(333, 222, true)]
    [InlineData(1, 1, false)]
    public void Fast_resizing_looks_like_the_library(int width, int height, bool alpha)
    {
        using var ours = ImageSamples.Photo(600, 400);
        if (alpha)
        {
            ours.Alpha(AlphaAction.Set);
            ours.Evaluate(Channels.Alpha, new MagickGeometry(100, 100, 200, 200), EvaluateOperator.Set, 0);
        }

        using var theirs = ours.Clone();
        theirs.Resize(new MagickGeometry((uint)width, (uint)height) { IgnoreAspectRatio = true });
        PictureResizer.Resize(ours, width, height, Token);
        Assert.Equal(((uint)width, (uint)height), (ours.Width, ours.Height));
        Assert.InRange(ours.Compare(theirs, ErrorMetric.RootMeanSquared), 0, 0.01);
    }

    [Fact]
    public void Fast_resizing_keeps_grey_profiles_and_timing()
    {
        using var image = ImageSamples.Photo(200, 100);
        image.ColorSpace = ColorSpace.Gray;
        image.SetProfile(new ExifProfile([.. "Exif\0\0"u8, .. "II*\0"u8, 8, 0, 0, 0, 0, 0, 0, 0, 0, 0]));
        image.AnimationDelay = 7;
        image.Comment = "note";
        using var theirs = image.Clone();
        theirs.Resize(100, 50);
        PictureResizer.Resize(image, 100, 50, Token);
        Assert.Equal((ColorSpace.Gray, 7u, "note"), (image.ColorSpace, image.AnimationDelay, image.Comment));
        Assert.NotEmpty(image.ProfileNames);
        Assert.InRange(image.Compare(theirs, ErrorMetric.RootMeanSquared), 0, 0.01);
    }

    [Fact]
    public async Task Size_of_zero_is_refused() =>
        await Assert.ThrowsAsync<ConversionException>(() => One(ImageSamples.File("png"), "png", "jpg", new(Resize: ResizeMode.Fill, Width: 10)));

    public static TheoryData<int, int[]> Turns => new()
    {
        { 1, [0, 1, 2, 3] }, { 2, [1, 0, 3, 2] }, { 3, [3, 2, 1, 0] }, { 4, [2, 3, 0, 1] },
        { 5, [0, 2, 1, 3] }, { 6, [2, 0, 3, 1] }, { 7, [3, 1, 2, 0] }, { 8, [1, 3, 0, 2] },
    };

    private static byte[] Turned(int orientation)
    {
        using var image = ImageSamples.Picture();
        var exif = new ExifProfile();
        exif.SetValue(ExifTag.Orientation, (ushort)orientation);
        exif.SetValue(ExifTag.Make, "SECRETCAMERA");
        image.SetProfile(exif);
        image.Orientation = (Orientation)orientation;
        image.Quality = 95;
        return image.ToByteArray(MagickFormat.Jpeg);
    }

    [Theory]
    [MemberData(nameof(Turns))]
    public async Task Photos_are_upright_everywhere(int orientation, int[] order)
    {
        var photo = Turned(orientation);
        var (width, height) = orientation > 4 ? (96u, 128u) : (128u, 96u);
        foreach (var to in new[] { "png", "webp", "jpg" })
        {
            foreach (var clean in new[] { false, true })
            {
                var data = await One(photo, "jpg", to, new(Compress: to == "jpg", RemoveMetadata: clean));
                using var image = Read(data, to);
                Assert.Equal((width, height), (image.Width, image.Height));
                Assert.True(image.Orientation is Orientation.Undefined or Orientation.TopLeft);
                Quarters(image, 25, order);
                Assert.Equal(!clean, data.AsSpan().IndexOf("SECRETCAMERA"u8) >= 0);
                Assert.True(image.GetExifProfile()?.GetValue(ExifTag.Orientation)?.Value is null or 1);
            }
        }

        // Read at a smaller size, which works on the picture as stored.
        using (var small = Read(await One(photo, "jpg", "png", new(Resize: ResizeMode.Fill, Width: 20, Height: 30)), "png"))
        {
            Assert.Equal((20u, 30u), (small.Width, small.Height));
            Quarters(small, 25, order);
        }

        // In a PDF the file itself is turned by the page.
        var pdf = await One(photo, "jpg", "pdf");
        Assert.True(pdf.AsSpan().IndexOf(photo) > 0);
        using var page = Draw(pdf);
        Assert.Equal(orientation > 4, page.Height > page.Width);
        Quarters(page, 25, order);
    }

    [Fact]
    public async Task Turned_heic_and_raw_are_not_turned_twice()
    {
        var heic = System.Convert.FromBase64String(ImageSamples.TurnedHeic);
        var jpg = await One(heic, "heic", "jpg");
        using var image = Read(jpg, "jpg");
        Assert.Equal((96u, 128u), (image.Width, image.Height));
        Assert.True(image.GetExifProfile()?.GetValue(ExifTag.Orientation)?.Value is null or 1);
        Quarters(image, 25, 2, 0, 3, 1);
        using var raw = Read(await One(ImageSamples.Dng(6), "raw", "png"), "png");
        Assert.Equal((192u, 256u), (raw.Width, raw.Height));
        Quarters(raw, 25, 2, 0, 3, 1);
    }

    [Fact]
    public async Task Clear_parts_become_white_or_stay_clear()
    {
        MagickSetup.Ensure();
        using var clear = new MagickImage(MagickColors.Transparent, 64, 64);
        var png = clear.ToByteArray(MagickFormat.Png);
        foreach (var to in new[] { "jpg", "bmp" })
        {
            using var flat = Read(await One(png, "png", to), to);
            Near((255, 255, 255), Pixel(flat, 0.5, 0.5));
        }

        using var page = Draw(await One(png, "png", "pdf"));
        Near((255, 255, 255), Pixel(page, 0.5, 0.5));
        foreach (var to in new[] { "webp", "avif", "gif", "tiff", "ico", "jxl", "tga" })
        {
            using var kept = Read(await One(png, "png", to), to);
            using var pixels = kept.GetPixels();
            Assert.Equal(0, pixels.GetPixel(8, 8).ToColor()!.A);
        }
    }

    [Fact]
    public async Task Colours_look_the_same_from_cmyk_and_wide_profiles()
    {
        using var wide = ImageSamples.Picture();
        wide.SetProfile(ColorProfiles.AdobeRGB1998);
        var png = wide.ToByteArray(MagickFormat.Png);
        using (var kept = Read(await One(png, "png", "jpg"), "jpg"))
        {
            Assert.Contains("Adobe", kept.GetColorProfile()!.Description);
        }

        // Half-strong green in the wide space is a stronger green in the normal one.
        using var muted = new MagickImage(new MagickColor(100, 150, 100), 64, 64);
        muted.SetProfile(ColorProfiles.AdobeRGB1998);
        png = muted.ToByteArray(MagickFormat.Png);
        foreach (var (to, clean) in new[] { ("bmp", false), ("gif", false), ("jpg", true), ("webp", true) })
        {
            using var turned = Read(await One(png, "png", to, new(RemoveMetadata: clean)), to);
            Assert.Null(turned.GetColorProfile());
            var (r, _, _) = Pixel(turned, 0.5, 0.5);
            Assert.InRange(r, 65, 92);
        }

        using var print = ImageSamples.Picture();
        print.TransformColorSpace(ColorProfiles.SRGB, ColorProfiles.USWebCoatedSWOP);
        print.Quality = 95;
        var cmyk = print.ToByteArray(MagickFormat.Jpeg);
        foreach (var to in new[] { "png", "jpg", "webp", "pdf" })
        {
            var data = await One(cmyk, "jpg", to, new(Compress: to == "jpg"));
            using var screen = to == "pdf" ? Draw(data) : Read(data, to);
            Assert.NotEqual(ColorSpace.CMYK, screen.ColorSpace);
            Near((237, 28, 36), Pixel(screen, 0.25, 0.25), 25);
        }
    }

    private static byte[] Animation(string format)
    {
        MagickSetup.Ensure();
        using var frames = new MagickImageCollection();
        foreach (var colour in new[] { MagickColors.Red, MagickColors.Lime, MagickColors.Blue })
        {
            frames.Add(new MagickImage(colour, 80, 60) { AnimationDelay = 20, AnimationTicksPerSecond = 100 });
        }

        frames[0].AnimationIterations = 3;
        return frames.ToByteArray(ImageSamples.Coder(format));
    }

    [Theory]
    [InlineData("gif", "webp", false)]
    [InlineData("webp", "gif", false)]
    [InlineData("gif", "gif", true)]
    [InlineData("webp", "webp", true)]
    public async Task Animations_keep_moving(string from, string to, bool compress)
    {
        var result = await One(Animation(from), from, to, new(Compress: compress, Resize: ResizeMode.Percent, Width: 50));
        using var frames = new MagickImageCollection(result, new MagickReadSettings { Format = ImageSamples.Coder(to) });
        frames.Coalesce();
        Assert.Equal(3, frames.Count);
        Assert.Equal(3u, frames[0].AnimationIterations);
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal((40u, 30u), (frames[i].Width, frames[i].Height));
            Assert.Equal(0.2, (double)frames[i].AnimationDelay / frames[i].AnimationTicksPerSecond, 0.001);
            Near(new[] { (255, 0, 0), (0, 255, 0), (0, 0, 255) }[i], Pixel(frames[i], 0.5, 0.5), 15);
        }
    }

    [Fact]
    public async Task Animation_to_a_still_says_so()
    {
        var output = await Convert([Put("a.gif", Animation("gif"))], "jpg");
        Assert.Contains("first picture", output.Note);
        using var image = Read(await File.ReadAllBytesAsync(Assert.Single(output.Outputs), Token), "jpg");
        Near((255, 0, 0), Pixel(image, 0.5, 0.5));
    }

    [Fact]
    public async Task Pages_of_a_tiff_are_all_kept()
    {
        MagickSetup.Ensure();
        using var pages = new MagickImageCollection
        {
            new MagickImage(MagickColors.Red, 60, 40), new MagickImage(MagickColors.Lime, 30, 50), new MagickImage(MagickColors.Blue, 20, 20),
        };
        var path = Put("scan.tiff", pages.ToByteArray(MagickFormat.Tiff));
        var separate = await Convert([path], "png");
        Assert.Equal(3, separate.Outputs.Count);
        using (var second = Read(await File.ReadAllBytesAsync(separate.Outputs[1], Token), "png"))
        {
            Assert.Equal((30u, 50u), (second.Width, second.Height));
            Near((0, 255, 0), Pixel(second, 0.5, 0.5));
        }

        using (var together = new MagickImageCollection(await File.ReadAllBytesAsync(Assert.Single((await Convert([path], "tiff", new(Resize: ResizeMode.Percent, Width: 50))).Outputs), Token)))
        {
            Assert.Equal([30u, 15u, 10u], together.Select(p => p.Width));
        }

        using var pdf = PdfDocument.Open(Assert.Single((await Convert([path], "pdf")).Outputs));
        Assert.Equal([45.0, 22.5, 15.0], pdf.GetPages().Select(p => p.Width));
    }

    [Fact]
    public async Task Pages_keep_their_shape_when_scaled_to_fit()
    {
        using var pages = new MagickImageCollection { ImageSamples.Photo(300, 200), ImageSamples.Photo(100, 400) };
        var result = await One(pages.ToByteArray(MagickFormat.Tiff), "tiff", "tiff", new(TargetBytes: 60_000));
        Assert.InRange(result.Length, 1, 60_000);
        using var read = new MagickImageCollection(result);
        Assert.Equal([1.5, 0.25], read.Select(p => Math.Round((double)p.Width / p.Height, 1) is 1.5 ? 1.5 : Math.Round((double)p.Width / p.Height * 20) / 20));
    }

    [Theory]
    [InlineData("jpg")]
    [InlineData("png")]
    [InlineData("webp")]
    [InlineData("heic")]
    [InlineData("tiff")]
    [InlineData("raw")]
    public async Task A_cut_off_file_is_not_passed_off_as_good(string format)
    {
        using var photo = ImageSamples.Photo(400, 300);
        var whole = format is "heic" or "raw" ? ImageSamples.File(format) : photo.ToByteArray(ImageSamples.Coder(format));
        foreach (var to in new[] { "png", "pdf" })
        {
            if (format != to)
            {
                // What is left of a JPEG can be saved, with a word about it. The rest fails.
                ConversionOutput? output = null;
                var error = await Record.ExceptionAsync(async () => output = await Convert([Put($"cut.{format}", whole[..(whole.Length / 2)])], to));
                Assert.True(format == "jpg" ? output?.Note?.Contains("missing") == true : error is not null);
            }
        }
    }

    [Fact]
    public async Task Icon_has_every_size()
    {
        using var photo = ImageSamples.Picture(600, 450);
        using var icon = new MagickImageCollection(await One(photo.ToByteArray(MagickFormat.Png), "png", "ico"), new MagickReadSettings { Format = MagickFormat.Ico });
        Assert.Equal([16u, 24u, 32u, 48u, 64u, 128u, 256u], icon.Select(i => i.Width).Order());
        Assert.All(icon, i => Assert.Equal(i.Width, i.Height));
    }

    [Theory]
    [InlineData("jpg", 0.75)]
    [InlineData("webp", 0.85)]
    [InlineData("avif", 0.85)]
    [InlineData("jxl", 0.85)]
    [InlineData("jp2", 0.85)]
    public async Task Compressing_a_photo_is_smaller_and_still_looks_good(string format, double ratio)
    {
        using var photo = ImageSamples.Photo(900, 600);
        photo.Quality = 95;
        var original = photo.ToByteArray(ImageSamples.Coder(format));
        var small = await One(original, format, format, new(Compress: true));
        Assert.True(small.Length < original.Length * ratio, $"{original.Length} to {small.Length}");
        using var image = Read(small, format);
        Assert.True(image.Compare(photo, ErrorMetric.RootMeanSquared) < 0.03);
    }

    [Fact]
    public async Task Compressing_a_png_uses_a_palette_only_when_it_does_not_show()
    {
        // Colours that 256 can't stand in for: kept exactly.
        using var photo = ImageSamples.Photo(700, 500);
        using (var same = Read(await One(photo.ToByteArray(MagickFormat.Png), "png", "png", new(Compress: true)), "png"))
        {
            Assert.Equal(0, same.Compare(photo, ErrorMetric.RootMeanSquared));
        }

        // Shades of one colour: thousands of combinations with grain, but 256 are plenty.
        using var soft = ImageSamples.Photo(700, 500);
        soft.Evaluate(Channels.Green, EvaluateOperator.Multiply, 0.1);
        soft.Evaluate(Channels.Blue, EvaluateOperator.Multiply, 0.1);
        var original = soft.ToByteArray(MagickFormat.Png);
        var small = await One(original, "png", "png", new(Compress: true));
        Assert.True(small.Length < original.Length * 0.7, $"{original.Length} to {small.Length}");
        using (var reduced = Read(small, "png"))
        {
            Assert.Equal(ClassType.Pseudo, reduced.ClassType);
            Assert.InRange(reduced.Compare(soft, ErrorMetric.RootMeanSquared), 0.0001, 0.021);
        }

        using var drawing = Read(await One(ImageSamples.File("svg"), "svg", "png", new(Compress: true)), "png");
        Quarters(drawing, 0);
    }

    [Theory]
    [InlineData("jpg", 60_000, false)]
    [InlineData("webp", 30_000, false)]
    [InlineData("avif", 30_000, false)]
    [InlineData("jpg", 5_000, true)]
    [InlineData("webp", 3_000, true)]
    [InlineData("png", 60_000, true)]
    [InlineData("jxl", 20_000, false)]
    [InlineData("jp2", 20_000, false)]
    [InlineData("pdf", 40_000, false)]
    public async Task Ends_below_the_wanted_size(string to, int target, bool shrinks)
    {
        using var photo = ImageSamples.Photo(900, 600);
        photo.Quality = 95;
        var output = await Convert([Put("p.jpg", photo.ToByteArray(MagickFormat.Jpeg))], to, new(Compress: true, TargetBytes: target));
        var length = new FileInfo(output.Outputs[0]).Length;
        Assert.InRange(length, shrinks ? 1 : target / 2, target);
        Assert.Equal(shrinks, output.Note?.Contains("scaled down") == true);
        if (to != "pdf")
        {
            using var image = Read(await File.ReadAllBytesAsync(output.Outputs[0], Token), to);
            Assert.Equal(shrinks, image.Width < 900);
        }
    }

    [Fact]
    public async Task A_gif_does_not_grow_when_made_smaller()
    {
        // A still scene with one moving dot, stored as usual: only the changes.
        using var scene = ImageSamples.Photo(320, 200);
        using var dot = new MagickImage(MagickColors.Red, 30, 30);
        using var frames = new MagickImageCollection();
        for (var i = 0; i < 8; i++)
        {
            var frame = scene.Clone();
            frame.Composite(dot, 10 + (i * 30), 80, CompositeOperator.Over);
            frame.AnimationDelay = 10;
            frames.Add(frame);
        }

        frames.Quantize(new QuantizeSettings { Colors = 256 });
        frames.OptimizePlus();
        var original = frames.ToByteArray(MagickFormat.Gif);
        var small = await One(original, "gif", "gif", new(Compress: true));
        var half = await One(original, "gif", "gif", new(Resize: ResizeMode.Percent, Width: 50));
        Assert.True(small.Length < original.Length * 0.85 && half.Length < original.Length * 0.6, $"{original.Length} to {small.Length} and {half.Length}");
        using var read = new MagickImageCollection(small, new MagickReadSettings { Format = MagickFormat.Gif });
        read.Coalesce();
        Assert.Equal(8, read.Count);
        Assert.InRange(read[5].Compare(scene, ErrorMetric.RootMeanSquared), 0, 0.12);
        Near((255, 0, 0), Pixel(read[5], 175 / 320.0, 95 / 200.0), 30);
    }

    [Theory]
    [InlineData("webp", 12_000)]
    [InlineData("gif", 25_000)]
    public async Task An_animation_ends_below_the_wanted_size(string to, int target)
    {
        using var frames = new MagickImageCollection(Enumerable.Range(0, 4).Select(i => ImageSamples.Photo(240, 160, i)));
        foreach (var frame in frames)
        {
            frame.AnimationDelay = 10;
        }

        var result = await One(frames.ToByteArray(MagickFormat.Gif), "gif", to, new(TargetBytes: target));
        Assert.InRange(result.Length, 1, target);
        using var read = new MagickImageCollection(result, new MagickReadSettings { Format = ImageSamples.Coder(to) });
        Assert.Equal(4, read.Count);
        Assert.Equal(0.1, (double)read[1].AnimationDelay / read[1].AnimationTicksPerSecond, 0.001);
    }

    [Fact]
    public async Task Works_through_the_queue()
    {
        var files = From.Select(f => Put("q." + f, ImageSamples.File(f))).ToList();
        var last = new System.Collections.Concurrent.ConcurrentDictionary<string, JobReport>();
        var output = Path.Combine(_folder, "out");
        await new ConversionEngine([_converter], NullAppLog.Instance, Path.Combine(_folder, "temp")).RunAsync(
            [.. files.Select(f => new SourceFile(f, FileFormats.OfFile(f)!, new FileInfo(f).Length))],
            FileFormats.Get("webp"),
            new(Resize: ResizeMode.Fit, Width: 40),
            new OutputPlace(output),
            r => last[r.File.Path] = r,
            Token);
        Assert.All(last.Values, r => Assert.True(r.Stage == JobStage.Done, $"{r.File.Path}: {r.Message}"));
        Assert.Equal(From.Length, Directory.GetFiles(output).Length);
    }

    [Fact]
    public async Task Photos_go_into_one_pdf_in_order_and_untouched()
    {
        using var first = ImageSamples.Photo(400, 300, 1);
        var jpeg = first.ToByteArray(MagickFormat.Jpeg);
        var files = new List<string> { Put("1.jpg", jpeg) };
        foreach (var format in new[] { "png", "heic", "svg", "raw", "psd" })
        {
            files.Add(Put("2." + format, ImageSamples.File(format)));
        }

        var output = await Convert([.. files], "pdf", new(MergeIntoOne: true));
        var data = await File.ReadAllBytesAsync(Assert.Single(output.Outputs), Token);
        Assert.True(data.AsSpan().IndexOf(jpeg) > 0);
        using (var pdf = PdfDocument.Open(data))
        {
            Assert.Equal(6, pdf.NumberOfPages);
            Assert.All(pdf.GetPages(), p => Assert.Single(p.GetImages()));
        }

        for (var page = 1; page < 6; page++)
        {
            using var drawn = Draw(data, page);
            Quarters(drawn, 20);
        }
    }

    [Fact]
    public async Task Details_are_removed_from_a_pdf_without_touching_the_picture()
    {
        var photo = Turned(6);
        var pdf = await One(photo, "jpg", "pdf", new(RemoveMetadata: true));
        Assert.True(pdf.AsSpan().IndexOf("SECRETCAMERA"u8) < 0 && photo.AsSpan().IndexOf("SECRETCAMERA"u8) > 0);
        Assert.True(pdf.AsSpan().IndexOf(photo.AsSpan(photo.Length - 300)) > 0);
        using var page = Draw(pdf);
        Quarters(page, 25, 2, 0, 3, 1);
    }

    [Fact]
    public async Task A_bad_file_in_a_pdf_is_named()
    {
        var bad = Put("broken.png", ImageSamples.File("png")[..60]);
        var error = await Assert.ThrowsAsync<ConversionException>(() => Convert([Put("a.png", ImageSamples.File("png")), bad], "pdf", new(MergeIntoOne: true)));
        Assert.StartsWith("broken.png", error.Message);
        await Assert.ThrowsAsync<ConversionException>(() => Convert([bad, bad], "jpg", new(MergeIntoOne: true)));
    }

    [Fact]
    public async Task A_drawing_cannot_read_files_or_the_network()
    {
        MagickSetup.Ensure();
        using var canary = new MagickImage(MagickColors.Magenta, 50, 50);
        var png = canary.ToByteArray(MagickFormat.Png);
        var place = Put("canary.png", png).Replace('\\', '/');
        Put("part.svg", Encoding.UTF8.GetBytes("<svg xmlns='http://www.w3.org/2000/svg'><rect id='a' width='100' height='100' fill='#ff00ff'/></svg>"));
        Put("look.css", "rect { fill: #f0f }"u8.ToArray());
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var web = $"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}";
        var folder = Path.GetDirectoryName(place)!.Replace('\\', '/');
        var tricks = new List<string>
        {
            $"<style>@import url('{web}/a.css'); @import url('look.css'); @import url('file:///{folder}/look.css');</style><rect width='100' height='100' fill='none'/>",
            $"<xi:include xmlns:xi='http://www.w3.org/2001/XInclude' href='part.svg'/><xi:include xmlns:xi='http://www.w3.org/2001/XInclude' href='file:///{folder}/part.svg'/>",
            $"<use xlink:href='file:///{folder}/part.svg#a'/><use xlink:href='part.svg#a'/>",
            $"<use xmlns:x='http://www.w3.org/1999/xlink' x:href = \"file:///{folder}/part.svg#a\"/><use xlink:href='&#102;ile:///{folder}/part.svg#a'/><use\nxlink:href\n=\n'\n file:///{folder}/part.svg#a'/>",
            $"<filter id='f' x='0' y='0' width='1' height='1'><feImage xlink:href='file:///{place}'/></filter><rect width='100' height='100' filter='url(#f)'/>",
            $"<rect width='100' height='100' fill='url(file:///{folder}/part.svg#a) none'/>",
        };
        foreach (var import in new[] { "@IMPORT", "&#64;import", "&#x0040;im&#112;ort", "@\\69mport", "@im\\70 ort" })
        {
            tricks.Add($"<style>{import} url('file:///{folder}/look.css'); {import} 'file://{folder}/look.css';</style><rect width='100' height='100' fill='none'/>");
        }

        foreach (var link in new[] { "canary.png", place, $"file:///{place}", $"{web}/a.png", $"msl:{place}", $"@{place}", $"png:{place}" })
        {
            tricks.Add($"<image xlink:href='{link}' width='100' height='100'/>");
            tricks.Add($"<image href='{link}' width='100' height='100'/>");
        }

        string Drawing(string body) => $"<svg xmlns='http://www.w3.org/2000/svg' xmlns:xlink='http://www.w3.org/1999/xlink' width='100' height='100'>{body}</svg>";
        var drawings = tricks.Select(t => Encoding.UTF8.GetBytes(Drawing(t))).ToList();
        var plain = Drawing("<rect width='100' height='100' fill='none'/>");
        var split = "<style>&at;import url('file:///" + folder + "/look.css'); @&im; url('file:///" + folder + "/look.css');</style><rect width='100' height='100' fill='none'/>";
        drawings.Add(Encoding.UTF8.GetBytes($"<?xml-stylesheet type='text/css' href='file:///{folder}/look.css'?>{plain}"));
        drawings.Add(Encoding.UTF8.GetBytes($"<!DOCTYPE svg [<!ENTITY at '@'><!ENTITY im 'import'>]>{Drawing(split)}"));
        drawings.Add(Encoding.UTF8.GetBytes($"<!DOCTYPE svg [<!ATTLIST use xlink:href CDATA 'file:///{folder}/part.svg#a'>]>{Drawing("<use/>")}"));
        drawings.Add(Encoding.UTF8.GetBytes($"<!DOCTYPE svg [<!ENTITY u \"<use xlink:href='file:///{folder}/part.svg#a'/>\">]>{Drawing("&u;")}"));
        drawings.Add([.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes("<?xml version='1.0' encoding='UTF-16'?>" + Drawing(tricks[0]))]);
        foreach (var drawing in drawings)
        {
            var trick = Encoding.UTF8.GetString(drawing);
            using var image = Read(await One(drawing, "svg", "png"), "png");
            using var pixels = image.GetPixels();
            var seen = pixels.GetPixel(50, 50).ToColor()!;

            // Everything outside is magenta. A shape whose colour was refused may be black.
            Assert.True(seen.A == 0 || (seen.R < 50 && seen.B < 50), $"{seen} from {trick}");
        }

        Assert.False(server.Pending(), "It went to the network.");

        // Links to a part of the same drawing go on working.
        using var part = Read(await One(Encoding.UTF8.GetBytes(Drawing("<defs><linearGradient id='g'><stop offset='0' stop-color='#ff00ff'/></linearGradient><rect id='a' width='100' height='100' fill='url(#g)'/></defs><use xlink:href='#a'/>")), "svg", "png"), "png");
        Near((255, 0, 255), Pixel(part, 0.5, 0.5));

        // The same picture inside the file is fine, which also shows that the checks above can fail.
        using var inside = Read(await One(Encoding.UTF8.GetBytes(Drawing($"<image xlink:href='data:image/png;base64,{System.Convert.ToBase64String(png)}' width='100' height='100'/>")), "svg", "png"), "png");
        Near((255, 0, 255), Pixel(inside, 0.5, 0.5));
    }

    [Fact]
    public async Task A_drawing_cannot_include_text_files_or_explode()
    {
        var secret = Put("secret.txt", Encoding.UTF8.GetBytes("SECRET")).Replace('\\', '/');
        var entity = $"<?xml version='1.0'?><!DOCTYPE svg [<!ENTITY x SYSTEM 'file:///{secret}'>]><svg xmlns='http://www.w3.org/2000/svg' width='300' height='100'><text x='5' y='60' font-size='40'>&x;</text></svg>";
        using (var image = Read(await One(Encoding.UTF8.GetBytes(entity), "svg", "png"), "png"))
        {
            Assert.Equal(1u, image.TotalColors);
        }

        var laughs = new StringBuilder("<?xml version='1.0'?><!DOCTYPE svg [<!ENTITY a0 'ha'>");
        for (var i = 1; i < 12; i++)
        {
            laughs.Append($"<!ENTITY a{i} '{string.Concat(Enumerable.Repeat($"&a{i - 1};", 10))}'>");
        }

        laughs.Append("]><svg xmlns='http://www.w3.org/2000/svg' width='50' height='50'><text>&a11;</text></svg>");
        var before = Environment.TickCount64;
        await Record.ExceptionAsync(() => One(Encoding.UTF8.GetBytes(laughs.ToString()), "svg", "png"));
        Assert.True(Environment.TickCount64 - before < 10_000);
    }

    [Fact]
    public async Task Drawings_have_text_and_links_inside_work()
    {
        var svg = "<svg xmlns='http://www.w3.org/2000/svg' width='100' height='100'><defs><rect id='r' width='50' height='100' fill='#f00'/></defs><use href='#r'/><text x='52' y='70' font-size='50' font-family='sans-serif'>W</text></svg>";
        using var image = Read(await One(Encoding.UTF8.GetBytes(svg), "svg", "png"), "png");
        Near((255, 0, 0), Pixel(image, 0.25, 0.5));
        image.Crop(new MagickGeometry(50, 0, 50, 100));
        Assert.True(image.TotalColors > 1, "No text.");
    }

    [Fact]
    public void Dangerous_formats_are_shut()
    {
        Assert.True(MagickSetup.Ensure());
        foreach (var format in new[] { MagickFormat.Mvg, MagickFormat.Msvg, MagickFormat.Msl, MagickFormat.Ps, MagickFormat.Pdf, MagickFormat.Eps, MagickFormat.Caption, MagickFormat.Https })
        {
            Assert.Throws<MagickPolicyErrorException>(() => { using var image = new MagickImage("<svg/>"u8.ToArray(), new MagickReadSettings { Format = format }); });
        }
    }

    [Fact]
    public async Task Goes_by_the_content_when_the_name_is_wrong()
    {
        using var image = Read(await One(ImageSamples.File("webp"), "jpg", "png"), "png");
        Quarters(image, 20);
        foreach (var fake in new[] { "<html></html>", "%PDF-1.7 not a picture", "push graphic-context" })
        {
            await Assert.ThrowsAsync<ConversionException>(() => One(Encoding.UTF8.GetBytes(fake), "png", "jpg"));
        }

        await Assert.ThrowsAsync<ConversionException>(() => One([], "png", "jpg"));
    }

    private static uint Crc(ReadOnlySpan<byte> data)
    {
        var crc = uint.MaxValue;
        foreach (var b in data)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
            }
        }

        return ~crc;
    }

    [Fact]
    public async Task Too_large_fails_in_words_and_at_once()
    {
        // Small files that claim to be enormous.
        foreach (var side in new[] { 90_000, 200_000 })
        {
            var png = ImageSamples.File("png");
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(16), side);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(20), side);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(29), Crc(png.AsSpan(12, 17)));
            var bomb = await Assert.ThrowsAsync<ConversionException>(() => One(png, "png", "jpg"));
            Assert.Contains("too large", bomb.Message);
        }

        var svg = Encoding.UTF8.GetBytes("<svg xmlns='http://www.w3.org/2000/svg' width='99000' height='99000'/>");
        Assert.Contains("too large", (await Assert.ThrowsAsync<ConversionException>(() => One(svg, "svg", "png"))).Message);
        var wide = await Assert.ThrowsAsync<ConversionException>(() => One(ImageSamples.File("svg"), "svg", "webp", new(Resize: ResizeMode.Fill, Width: 20_000, Height: 10)));
        Assert.Contains("16,383", wide.Message);
    }

    [Fact]
    public async Task Stops_at_once()
    {
        using var photo = ImageSamples.Photo(3000, 2000);
        var path = Put("big.jpg", photo.ToByteArray(MagickFormat.Jpeg));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var work = Convert([path], "avif", ct: stop.Token);
        await Task.Delay(150, Token);
        var before = Environment.TickCount64;
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work);
        Assert.True(Environment.TickCount64 - before < 500);
    }
}
