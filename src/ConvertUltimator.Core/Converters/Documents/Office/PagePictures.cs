using ConvertUltimator.Core.Formats;
using ImageMagick;
using PDFtoImage;
using SkiaSharp;

// PDFium is there for Windows and Linux, the only systems this app is made for.
#pragma warning disable CA1416

namespace ConvertUltimator.Core.Converters.Documents.Office;

/// <summary>Draws every page of a PDF that LibreOffice made.</summary>
internal static class PagePictures
{
    /// <summary>Slides are for screens: as wide as a full HD one.</summary>
    private const int SlideWidth = 1920;

    private const int PageDpi = 150;
    private const int LongestSide = 10_000;

    public static List<string> Draw(string pdf, FileFormat to, string folder, bool slides, ConvertOptions options, IProgress<double> progress, CancellationToken ct)
    {
        using var file = File.OpenRead(pdf);
        List<System.Drawing.SizeF> sizes;
        lock (PdfiumLock.Gate)
        {
            sizes = [.. Conversion.GetPageSizes(file, leaveOpen: true)];
        }

        var made = new List<string>();
        if (sizes.Count == 0)
        {
            return made;
        }

        // Pages normally share one size; the first decides for all.
        var (width, height) = Size(sizes[0], slides, options);
        file.Position = 0;
        using var pages = Conversion.ToImages(file, leaveOpen: true, options: new RenderOptions(Width: width, Height: height, WithAspectRatio: false, BackgroundColor: SKColors.White)).GetEnumerator();
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                SKBitmap page;
                lock (PdfiumLock.Gate)
                {
                    if (!pages.MoveNext())
                    {
                        return made;
                    }

                    page = pages.Current;
                }

                using (page)
                {
                    var path = Path.Combine(folder, $"page-{made.Count + 1}{to.Extension}");
                    Save(page, path, to, options);
                    made.Add(path);
                }

                progress.Report((double)made.Count / sizes.Count);
            }
        }
        finally
        {
            lock (PdfiumLock.Gate)
            {
                pages.Dispose();
            }
        }
    }

    private static (int Width, int Height) Size(System.Drawing.SizeF points, bool slides, ConvertOptions options)
    {
        var scale = slides ? SlideWidth / points.Width : PageDpi / 72d;
        scale = options.Resize switch
        {
            ResizeMode.Percent => scale * Math.Clamp(options.Width, 1, 1000) / 100,
            ResizeMode.Fit => Math.Min(scale, Math.Min(Side(options.Width) / points.Width, Side(options.Height) / points.Height)),

            // Just large enough to cover it; the rest is cut off when saving.
            ResizeMode.Fill => Math.Max(Side(options.Width, points.Width) / points.Width, Side(options.Height, points.Height) / points.Height),
            _ => scale,
        };
        scale = Math.Min(scale, LongestSide / (double)Math.Max(points.Width, points.Height));
        return (Math.Max(1, (int)Math.Round(points.Width * scale)), Math.Max(1, (int)Math.Round(points.Height * scale)));

        static double Side(int wanted, double other = double.MaxValue) => wanted > 0 ? wanted : other;
    }

    private static void Save(SKBitmap page, string path, FileFormat to, ConvertOptions options)
    {
        using var cut = options is { Resize: ResizeMode.Fill, Width: > 0, Height: > 0 } ? Middle(page, Math.Min(options.Width, page.Width), Math.Min(options.Height, page.Height)) : null;
        var picture = cut ?? page;
        var quality = options.Quality ?? (options.Compress ? 75 : 90);
        SKEncodedImageFormat? direct = to.Id switch
        {
            "jpg" => SKEncodedImageFormat.Jpeg,
            "png" => SKEncodedImageFormat.Png,
            "webp" => SKEncodedImageFormat.Webp,
            _ => null,
        };
        using var output = File.Create(path);
        if (direct is { } format)
        {
            picture.Encode(output, format, Math.Clamp(quality, 1, 100));
            return;
        }

        using var pixels = new MemoryStream();
        picture.Encode(pixels, SKEncodedImageFormat.Png, 100);
        pixels.Position = 0;
        using var image = new MagickImage(pixels, MagickFormat.Png);
        image.Quality = (uint)Math.Clamp(quality, 1, 100);
        if (to.Id == "tiff")
        {
            image.Settings.Compression = CompressionMethod.LZW;
        }

        image.Write(output, to.Id switch
        {
            "tiff" => MagickFormat.Tiff,
            "bmp" => MagickFormat.Bmp3,
            "gif" => MagickFormat.Gif,
            "avif" => MagickFormat.Avif,
            _ => throw new ArgumentException(to.Id),
        });
    }

    private static SKBitmap Middle(SKBitmap page, int width, int height)
    {
        var left = (page.Width - width) / 2;
        var top = (page.Height - height) / 2;
        using var part = new SKBitmap();
        page.ExtractSubset(part, SKRectI.Create(left, top, width, height));
        return part.Copy();
    }
}
