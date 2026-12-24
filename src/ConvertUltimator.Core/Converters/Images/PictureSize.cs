namespace ConvertUltimator.Core.Converters.Images;

/// <summary>The size a picture gets. "Cover" is what it is scaled to; the result is cut from its middle.</summary>
internal readonly record struct PictureSize(int Width, int Height, int CoverWidth, int CoverHeight, bool Changes)
{
    public static PictureSize For(int width, int height, ConvertOptions options)
    {
        switch (options.Resize)
        {
            case ResizeMode.Percent when options.Width > 0:
                return Scaled(options.Width / 100.0);

            case ResizeMode.Fit:
                var x = options.Width > 0 ? (double)options.Width / width : double.MaxValue;
                var y = options.Height > 0 ? (double)options.Height / height : double.MaxValue;
                return Scaled(Math.Min(1, Math.Min(x, y)));

            case ResizeMode.Fill when options is { Width: > 0, Height: > 0 }:
                var cover = Math.Max((double)options.Width / width, (double)options.Height / height);
                return new PictureSize(
                    options.Width,
                    options.Height,
                    Math.Max(options.Width, Round(width * cover)),
                    Math.Max(options.Height, Round(height * cover)),
                    options.Width != width || options.Height != height);

            case ResizeMode.None:
                return Scaled(1);

            default:
                throw new ConversionException("Choose a width and a height above zero.");
        }

        PictureSize Scaled(double scale)
        {
            var (w, h) = (Round(width * scale), Round(height * scale));
            return new PictureSize(w, h, w, h, w != width || h != height);
        }
    }

    private static int Round(double value) => (int)Math.Clamp(Math.Round(value), 1, int.MaxValue);
}
