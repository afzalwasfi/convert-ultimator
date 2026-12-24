using ImageMagick;

namespace ConvertUltimator.Core.Converters.Documents.TextFiles;

/// <summary>Recognises pictures by their first bytes; what a file says about them is not trusted.</summary>
internal static class Pictures
{
    // Every use of the picture library in documents starts by asking this class what a picture is.
    static Pictures() => Images.MagickSetup.Ensure();

    private const int MostBytes = 64 << 20;
    private const long MostPixels = 200_000_000;

    public static Picture? Read(byte[] bytes, int width = 0, string alt = "", string? link = null)
    {
        if (bytes.Length > MostBytes || Format(bytes) is not { } format)
        {
            return null;
        }

        try
        {
            var info = new MagickImageInfo(bytes, new MagickReadSettings { Format = format });
            return info.Width == 0 || info.Height == 0 || (long)info.Width * info.Height > MostPixels
                ? null
                : new Picture(bytes, format.ToString().ToLowerInvariant(), (int)info.Width, (int)info.Height, width, alt, link);
        }
        catch (MagickException)
        {
            return null;
        }
    }

    /// <summary>Only plain pictures: formats that can hold scripts or point to other files are left out.</summary>
    public static MagickFormat? Format(ReadOnlySpan<byte> bytes) =>
        bytes.StartsWith((ReadOnlySpan<byte>)[0x89, (byte)'P', (byte)'N', (byte)'G']) ? MagickFormat.Png
        : bytes.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]) ? MagickFormat.Jpeg
        : bytes.StartsWith("GIF8"u8) ? MagickFormat.Gif
        : bytes.StartsWith("BM"u8) ? MagickFormat.Bmp
        : bytes.Length > 12 && bytes.StartsWith("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8) ? MagickFormat.WebP
        : bytes.StartsWith((ReadOnlySpan<byte>)[(byte)'I', (byte)'I', 42, 0]) || bytes.StartsWith((ReadOnlySpan<byte>)[(byte)'M', (byte)'M', 0, 42]) ? MagickFormat.Tiff
        : null;

    /// <summary>"data:image/png;base64,..."</summary>
    public static byte[]? FromDataUri(string source)
    {
        var comma = source.IndexOf(',');
        if (comma < 0 || comma > 200 || !source.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) || !source.AsSpan(0, comma).Contains(";base64", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var text = source[(comma + 1)..];
        var bytes = new byte[(text.Length / 4 * 3) + 3];
        return Convert.TryFromBase64String(text.Contains('%') ? Uri.UnescapeDataString(text) : text, bytes, out var written) ? bytes[..written] : null;
    }

    public static string MediaType(Picture picture) => "image/" + picture.Type;

    /// <summary>The picture in a form every reader of Word files and e-books knows.</summary>
    public static Picture Common(Picture picture)
    {
        if (picture.Type is "png" or "jpeg" or "gif")
        {
            return picture;
        }

        using var image = new MagickImage(picture.Bytes, new MagickReadSettings { Format = Format(picture.Bytes) ?? MagickFormat.Png });
        return picture with { Bytes = image.ToByteArray(MagickFormat.Png), Type = "png" };
    }

    public static string Extension(Picture picture) => picture.Type == "jpeg" ? ".jpg" : "." + picture.Type;
}
