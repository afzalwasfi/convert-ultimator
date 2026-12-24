using ConvertUltimator.Core.Converters.Documents.TextFiles;
using ConvertUltimator.Core.Converters.Images;
using ImageMagick;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Layout;

/// <summary>A picture out of a document, ready to be put on a page.</summary>
internal abstract class Drawing
{
    /// <summary>Its own size in points.</summary>
    public abstract float Width { get; }

    public abstract float Height { get; }

    /// <summary>Fills the area; keeping the proportions is up to the caller.</summary>
    public abstract void Draw(DrawnPage page, SKRect area);

    /// <returns>Null when it isn't a picture this app can show.</returns>
    public static Drawing? Load(byte[] bytes)
    {
        if (Metafile.Load(bytes) is { } metafile)
        {
            return metafile;
        }

        if (IsSvg(bytes))
        {
            return Svg(bytes);
        }

        if (Pictures.Read(bytes) is not { } picture)
        {
            return null;
        }

        // JPEG goes into the PDF as it is. The rest is opened here, and what this library can't open the other one can.
        using var data = SKData.CreateCopy(bytes);
        var image = SKImage.FromEncodedData(data);
        if (image is null || picture.Type is "tiff")
        {
            image?.Dispose();
            try
            {
                using var other = new MagickImage(bytes, new MagickReadSettings { Format = Pictures.Format(bytes) ?? MagickFormat.Png });
                other.AutoOrient();
                using var png = SKData.CreateCopy(other.ToByteArray(MagickFormat.Png));
                image = SKImage.FromEncodedData(png);
            }
            catch (MagickException)
            {
                return null;
            }
        }

        return image is null ? null : new Photo(image);
    }

    private static bool IsSvg(byte[] bytes)
    {
        var start = bytes.AsSpan(0, Math.Min(bytes.Length, 4096));
        return start.TrimStart("\uFEFF \t\r\n"u8) is [(byte)'<', ..] && start.IndexOf("<svg"u8) >= 0;
    }

    /// <summary>Drawn large enough to stay sharp on paper.</summary>
    private static Photo? Svg(byte[] bytes)
    {
        const int Wanted = 2000;
        try
        {
            MagickSetup.Ensure();
            var source = PictureSource.OpenSvg(bytes);
            if (source.Width < 1 || source.Height < 1)
            {
                return null;
            }

            var scale = (double)Wanted / Math.Max(source.Width, source.Height);
            var (width, height) = (Math.Max(1, (int)(source.Width * scale)), Math.Max(1, (int)(source.Height * scale)));
            using var picture = source.Read(0, new PictureSize(width, height, width, height, true));
            using var png = SKData.CreateCopy(picture.ToByteArray(MagickFormat.Png));
            return SKImage.FromEncodedData(png) is { } image ? new Photo(image, source.Width / (float)image.Width) : null;
        }
        catch (Exception ex) when (ex is MagickException or ConversionException)
        {
            return null;
        }
    }

    private sealed class Photo(SKImage image, float scale = 1) : Drawing
    {
        private const float PointsForPixel = 0.75f;

        public override float Width => image.Width * scale * PointsForPixel;

        public override float Height => image.Height * scale * PointsForPixel;

        public override void Draw(DrawnPage page, SKRect area) => page.Picture(image, area);
    }
}
