using ConvertUltimator.Core.Converters.Documents.TextFiles;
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

    private sealed class Photo(SKImage image) : Drawing
    {
        private const float PointsForPixel = 0.75f;

        public override float Width => image.Width * PointsForPixel;

        public override float Height => image.Height * PointsForPixel;

        public override void Draw(DrawnPage page, SKRect area) => page.Picture(image, area);
    }
}

/// <summary>Windows drawings (WMF and EMF): a list of drawing orders instead of dots. Common in older Office files.</summary>
internal static class Metafile
{
    public static Drawing? Load(byte[] bytes) => null;
}
