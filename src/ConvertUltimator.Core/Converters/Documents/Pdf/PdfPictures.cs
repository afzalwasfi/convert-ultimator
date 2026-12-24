using ConvertUltimator.Core.Formats;
using ImageMagick;
using PDFtoImage;
using PDFtoImage.Exceptions;
using SkiaSharp;

// PDFium comes with the app for Windows and Linux, the only systems it runs on.
#pragma warning disable CA1416

namespace ConvertUltimator.Core.Converters.Documents.Pdf;

/// <summary>Draws pages with PDFium, the reader inside Chrome.</summary>
internal static class PdfPictures
{
    /// <summary>PDFium may only be used by one thread in the whole program. Everything that draws a PDF has to hold this.</summary>
    public static readonly Lock Pdfium = new();

    private const int DefaultDpi = 150;
    private const long MaxPixels = 60_000_000;

    /// <summary>The largest side a WebP can have.</summary>
    private const int MaxSide = 16_000;

    private static T Draw<T>(Func<T> draw)
    {
        try
        {
            lock (Pdfium)
            {
                return draw();
            }
        }
        catch (PdfPasswordProtectedException ex)
        {
            throw new ConversionException(PdfSource.PasswordNeeded, ex);
        }
        catch (PdfException ex)
        {
            throw new ConversionException(PdfSource.Damaged, ex);
        }
    }

    /// <summary>One picture file for each page.</summary>
    public static async Task<ConversionOutput> SaveAsync(ConversionRequest request, IProgress<double> progress, CancellationToken ct)
    {
        var options = request.Options;
        var bytes = await File.ReadAllBytesAsync(request.Input, ct).ConfigureAwait(false);
        var sizes = await Task.Run(() => Draw(() => Conversion.GetPageSizes(bytes)), ct).WaitAsync(ct).ConfigureAwait(false);
        PdfSource.CheckPages(sizes.Count);

        var paths = Enumerable.Range(1, sizes.Count).Select(i => sizes.Count == 1 ? request.Output : Path.Combine(request.WorkFolder, $"{i:D5}{request.To.Extension}")).ToList();
        var done = 0;

        // Drawing is one at a time; packing the picture takes longer and runs beside it.
        using var room = new SemaphoreSlim(Math.Clamp(Environment.ProcessorCount / 2, 1, 4));
        var packing = new List<Task>();
        try
        {
            for (var i = 0; i < sizes.Count; i++)
            {
                await room.WaitAsync(ct).ConfigureAwait(false);
                var index = i;
                var bitmap = await Task.Run(() => Page(bytes, index, sizes[index].Width, sizes[index].Height, options), CancellationToken.None).WaitAsync(ct).ConfigureAwait(false);
                packing.Add(Task.Run(() =>
                {
                    try
                    {
                        using (bitmap)
                        {
                            Pack(bitmap, paths[index], request.To, options);
                        }

                        progress.Report((double)Interlocked.Increment(ref done) / sizes.Count);
                    }
                    finally
                    {
                        room.Release();
                    }
                }, CancellationToken.None));
            }
        }
        finally
        {
            // Nothing may still be writing when the folder is deleted.
            await Task.WhenAll(packing).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        await Task.WhenAll(packing).ConfigureAwait(false);
        return new ConversionOutput(paths);
    }

    private static SKBitmap Page(byte[] bytes, int index, double width, double height, ConvertOptions options)
    {
        var (w, h) = Pixels(width, height, options);
        var bitmap = Draw(() => Conversion.ToImage(bytes, page: index, options: new RenderOptions(Width: w, Height: h, WithAnnotations: true, WithFormFill: true, BackgroundColor: SKColors.White)));
        if (options is { Resize: ResizeMode.Fill, Width: > 0, Height: > 0 } && (bitmap.Width != options.Width || bitmap.Height != options.Height))
        {
            using (bitmap)
            {
                var (cw, ch) = (Math.Min(options.Width, bitmap.Width), Math.Min(options.Height, bitmap.Height));
                var part = new SKBitmap(cw, ch, bitmap.ColorType, bitmap.AlphaType);
                using var canvas = new SKCanvas(part);
                canvas.DrawBitmap(bitmap, -(bitmap.Width - cw) / 2, -(bitmap.Height - ch) / 2, SKSamplingOptions.Default);
                return part;
            }
        }

        return bitmap;
    }

    /// <summary>Drawn at its final size right away, which is sharper and faster than shrinking a larger picture.</summary>
    internal static (int Width, int Height) Pixels(double width, double height, ConvertOptions options)
    {
        width = Math.Clamp(double.IsFinite(width) ? width : 612, 1, 14_400);
        height = Math.Clamp(double.IsFinite(height) ? height : 792, 1, 14_400);
        var dpi = options.Quality is { } quality ? quality > 75 ? DefaultDpi + ((Math.Min(quality, 100) - 75) * 6) : quality < 40 ? 100 : DefaultDpi : DefaultDpi;
        var scale = dpi / 72.0;
        switch (options.Resize)
        {
            case ResizeMode.Percent when options.Width > 0:
                scale *= options.Width / 100.0;
                break;
            case ResizeMode.Fit:
                scale = Math.Min(scale, Math.Min(options.Width > 0 ? options.Width / width : double.MaxValue, options.Height > 0 ? options.Height / height : double.MaxValue));
                break;
            case ResizeMode.Fill when options is { Width: > 0, Height: > 0 }:
                scale = Math.Max(options.Width / width, options.Height / height);
                break;
        }

        scale = Math.Min(scale, Math.Min(Math.Sqrt(MaxPixels / (width * height)), MaxSide / Math.Max(width, height)));
        return (Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
    }

    /// <summary>For pages, this way of packing a PNG is four times as fast as the usual one and the file is smaller.</summary>
    private static SKData? Encode(SKBitmap bitmap, SKEncodedImageFormat format, int quality)
    {
        if (format != SKEncodedImageFormat.Png)
        {
            return bitmap.Encode(format, quality);
        }

        using var pixels = bitmap.PeekPixels();
        return pixels.Encode(new SKPngEncoderOptions(SKPngEncoderFilterFlags.Up, 3));
    }

    private static void Pack(SKBitmap bitmap, string path, FileFormat to, ConvertOptions options)
    {
        if (to.Id == "tiff")
        {
            Images.MagickSetup.Ensure();
            using var image = new MagickImage();
            var info = bitmap.Info.WithColorType(SKColorType.Rgba8888);
            using var rgba = bitmap.ColorType == SKColorType.Rgba8888 ? null : bitmap.Copy(SKColorType.Rgba8888);
            image.ReadPixels((rgba ?? bitmap).GetPixelSpan(), new PixelReadSettings((uint)info.Width, (uint)info.Height, StorageType.Char, PixelMapping.RGBA));
            image.Alpha(AlphaAction.Off);
            image.Density = new Density(DefaultDpi);
            image.Settings.Compression = CompressionMethod.Zip;
            // Not by path: a file that native code opens stays locked for as long as an FFmpeg started meanwhile runs.
            using var tiff = new FileStream(path, FileMode.Create, FileAccess.ReadWrite);
            image.Write(tiff, MagickFormat.Tiff);
            return;
        }

        var format = to.Id switch { "png" => SKEncodedImageFormat.Png, "webp" => SKEncodedImageFormat.Webp, _ => SKEncodedImageFormat.Jpeg };
        var quality = Math.Clamp(options.Quality ?? (options.Compress ? 75 : 90), 1, 100);
        while (true)
        {
            using var data = Encode(bitmap, format, quality) ?? throw new ConversionException("This page could not be saved as a picture.");
            if (options.TargetBytes is not { } target || data.Size <= target || format == SKEncodedImageFormat.Png || quality <= 20)
            {
                using var file = File.Create(path);
                data.SaveTo(file);
                return;
            }

            quality = Math.Max(20, quality - 15);
        }
    }

    /// <summary>Draws the pictures that could not be taken out of the file as they are.</summary>
    public static async Task FillAsync(byte[] bytes, PdfContent content, IAppLog log, IProgress<double> progress, CancellationToken ct)
    {
        var missing = content.Pages.SelectMany(p => p.Blocks.OfType<Picture>().Select(b => (Page: p, Picture: b))).Where(x => x.Picture.Data is null).ToList();
        var done = 0;
        foreach (var (page, picture) in missing)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var bitmap = await Task.Run(() => Region(bytes, page, picture, page.Turn), CancellationToken.None).WaitAsync(ct).ConfigureAwait(false);
                using var data = Encode(bitmap, picture.Kind == "jpg" ? SKEncodedImageFormat.Jpeg : SKEncodedImageFormat.Png, 85);
                picture.Data = data?.ToArray();
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
            {
                log.Warn($"Picture on page {page.Number}: {ex.Message}");
            }

            progress.Report((double)++done / missing.Count);
        }
    }

    private static SKBitmap Region(byte[] bytes, PageLayout page, Picture picture, int turn)
    {
        var dpi = (int)Math.Min(picture.Dpi, 72 * Math.Sqrt(MaxPixels / 2.0 / Math.Max(1, picture.Box.Area)));
        if (picture.WholePage)
        {
            return Draw(() => Conversion.ToImage(bytes, page: page.Number - 1, options: new RenderOptions(Dpi: dpi, WithAnnotations: true, WithFormFill: true, BackgroundColor: SKColors.White)));
        }

        // Back to how the page lies in the file.
        var b = picture.Box;
        var box = turn switch
        {
            90 => new Box(b.Top, page.Width - b.Right, b.Bottom, page.Width - b.Left),
            180 => new Box(page.Width - b.Right, page.Height - b.Bottom, page.Width - b.Left, page.Height - b.Top),
            270 => new Box(page.Height - b.Bottom, b.Left, page.Height - b.Top, b.Right),
            _ => b,
        };
        var area = new System.Drawing.RectangleF((float)box.Left, (float)box.Top, (float)box.Width, (float)box.Height);
        var bitmap = Draw(() => Conversion.ToImage(bytes, page: page.Number - 1, options: new RenderOptions(Dpi: dpi, WithAnnotations: true, BackgroundColor: SKColors.White, Bounds: area, DpiRelativeToBounds: true)));
        if (turn == 0)
        {
            return bitmap;
        }

        using (bitmap)
        {
            var turned = turn == 180 ? new SKBitmap(bitmap.Width, bitmap.Height) : new SKBitmap(bitmap.Height, bitmap.Width);
            using var canvas = new SKCanvas(turned);
            canvas.Translate(turned.Width / 2f, turned.Height / 2f);
            canvas.RotateDegrees(turn);
            canvas.DrawBitmap(bitmap, -bitmap.Width / 2f, -bitmap.Height / 2f, SKSamplingOptions.Default);
            return turned;
        }
    }
}
