using System.Buffers.Binary;
using System.Text;
using ConvertUltimator.Core.Converters.Images;
using ImageMagick;

namespace ConvertUltimator.Tests;

/// <summary>
/// Pictures made in code. All show the same four quarters, red and green above blue and yellow,
/// so a wrong rotation, crop or colour shows in a few pixels.
/// </summary>
internal static class ImageSamples
{
    public static readonly (int R, int G, int B)[] Quarters = [(255, 0, 0), (0, 255, 0), (0, 0, 255), (255, 255, 0)];

    /// <summary>128 x 96, made with x265 and wrapped by hand, because the library can't write HEIC.</summary>
    private const string Heic = "AAAAGGZ0eXBoZWljAAAAAG1pZjFoZWljAAABQW1ldGEAAAAAAAAAIWhkbHIAAAAAAAAAAHBpY3QAAAAAAAAAAAAAAAAAAAAADnBpdG0AAAAAAAEAAAAeaWxvYwAAAABEAAABAAEAAAABAAABYQAAAKEAAAAjaWluZgAAAAAAAQAAABVpbmZlAgAAAAABAABodmMxAAAAAMVpcHJwAAAAp2lwY28AAAB4aHZjQwEBYAAAAJAAAAAAAB7wAPz9+PgAAA8DoAABABhAAQwB//8BYAAAAwCQAAADAAADAB6VmAmhAAEAK0IBAQFgAAADAJAAAAMAAAMAHqAQIGFllZpJMrm4EBAIIAAAAwAgAAADAyGiAAEAB0QBwXK0IkAAAAAUaXNwZQAAAAAAAACAAAAAYAAAABNjb2xybmNseAABAA0AAYAAAAAWaXBtYQAAAAAAAAABAAEDgQIDAAAAqW1kYXQAAACdKAGvCeAjNfH/+/uD/+FB2X5KjzvRMcJznmLNVVIoyJHHKef66/rkssm9Rnn85oyI/Z/6ZkH6Rd/a807KeMGWDiBOCL+vYfyIe//lxj/+uSZBuj48zLcYLzkvtEO/WOu9kYanjPUHo/V3vnzRGTSQFCXmEw2h44ibhzkOKnakkbV07HTn2Q5yY3nicwAKbwLCQl4qUt53pJHizTVVgA==";

    /// <summary>The same with a turn of 90 degrees to the right, stated both in the picture and, as phones do, again in EXIF.</summary>
    public const string TurnedHeic = "AAAAGGZ0eXBoZWljAAAAAG1pZjFoZWljAAABiG1ldGEAAAAAAAAAIWhkbHIAAAAAAAAAAHBpY3QAAAAAAAAAAAAAAAAAAAAADnBpdG0AAAAAAAEAAAAsaWxvYwAAAABEAAACAAEAAAABAAABqAAAAKEAAgAAAAEAAAJJAAAAJAAAADhpaW5mAAAAAAACAAAAFWluZmUCAAAAAAEAAGh2YzEAAAAAFWluZmUCAAABAAIAAEV4aWYAAAAAGmlyZWYAAAAAAAAADmNkc2MAAgABAAEAAADPaXBycAAAALBpcGNvAAAAeGh2Y0MBAWAAAACQAAAAAAAe8AD8/fj4AAAPA6AAAQAYQAEMAf//AWAAAAMAkAAAAwAAAwAelZgJoQABACtCAQEBYAAAAwCQAAADAAADAB6gECBhZZWaSTK5uBAQCCAAAAMAIAAAAwMhogABAAdEAcFytCJAAAAAFGlzcGUAAAAAAAAAgAAAAGAAAAATY29scm5jbHgAAQANAAGAAAAACWlyb3QDAAAAF2lwbWEAAAAAAAAAAQABBIECA4QAAADNbWRhdAAAAJ0oAa8J4CM18f/7+4P/4UHZfkqPO9ExwnOeYs1VUijIkccp5/rr+uSyyb1GefzmjIj9n/pmQfpF39rzTsp4wZYOIE4Iv69h/Ih7/+XGP/65JkG6PjzMtxgvOS+0Q79Y672RhqeM9Qej9Xe+fNEZNJAUJeYTDaHjiJuHOQ4qdqSRtXTsdOfZDnJjeeJzAApvAsJCXipS3nekkeLNNVWAAAAAAEV4aWYAAElJKgAIAAAAAQASAQMAAQAAAAYAAAAAAAAA";

    public static MagickImage Picture(int width = 128, int height = 96)
    {
        MagickSetup.Ensure();
        var pixels = new byte[width * height * 3];
        for (var i = 0; i < width * height; i++)
        {
            var (r, g, b) = At(i % width, i / width, width, height);
            (pixels[i * 3], pixels[(i * 3) + 1], pixels[(i * 3) + 2]) = ((byte)r, (byte)g, (byte)b);
        }

        return FromPixels(pixels, width, height);
    }

    /// <summary>Like a photo: soft shapes with grain, so encoders have real work.</summary>
    public static MagickImage Photo(int width, int height, int seed = 1)
    {
        MagickSetup.Ensure();
        var random = new Random(seed);
        var pixels = new byte[width * height * 3];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var grain = random.Next(-6, 7);
                var at = ((y * width) + x) * 3;
                var (u, v) = ((double)x / width, (double)y / height);
                pixels[at] = Level(130 + (90 * Math.Sin((u * 9) + (v * 4) + seed)) + grain);
                pixels[at + 1] = Level(120 + (80 * Math.Sin((u * 5) - (v * 11))) + grain);
                pixels[at + 2] = Level(110 + (100 * Math.Cos((u * v * 25) + seed)) + grain);
            }
        }

        return FromPixels(pixels, width, height);

        static byte Level(double value) => (byte)Math.Clamp(value, 0, 255);
    }

    /// <summary>The four quarters as a file of any format the app can read.</summary>
    public static byte[] File(string format)
    {
        switch (format)
        {
            case "heic":
                return Convert.FromBase64String(Heic);
            case "raw":
                return Dng();
            case "psd":
                return Psd();
            case "svg":
                return Encoding.UTF8.GetBytes(
                    """<svg xmlns="http://www.w3.org/2000/svg" width="128" height="96"><path fill="#f00" d="M0 0h64v48H0z"/><path fill="#0f0" d="M64 0h64v48H64z"/><path fill="#00f" d="M0 48h64v48H0z"/><path fill="#ff0" d="M64 48h64v48H64z"/></svg>""");
            default:
                using (var image = Picture())
                {
                    image.Quality = 95;
                    return image.ToByteArray(Coder(format));
                }
        }
    }

    public static MagickFormat Coder(string format) => format switch
    {
        "jpg" => MagickFormat.Jpeg,
        "png" => MagickFormat.Png,
        "webp" => MagickFormat.WebP,
        "avif" => MagickFormat.Avif,
        "gif" => MagickFormat.Gif,
        "bmp" => MagickFormat.Bmp,
        "tiff" => MagickFormat.Tiff,
        "ico" => MagickFormat.Ico,
        "jxl" => MagickFormat.Jxl,
        "jp2" => MagickFormat.Jp2,
        "tga" => MagickFormat.Tga,
        _ => throw new ArgumentException(format),
    };

    private static (int R, int G, int B) At(int x, int y, int width, int height) => Quarters[(x >= width / 2 ? 1 : 0) + (y >= height / 2 ? 2 : 0)];

    private static MagickImage FromPixels(byte[] pixels, int width, int height)
    {
        var image = new MagickImage();
        image.ReadPixels(pixels, new PixelReadSettings((uint)width, (uint)height, StorageType.Char, PixelMapping.RGB));
        return image;
    }

    private static byte[] Psd(int width = 128, int height = 96)
    {
        var file = new List<byte>("8BPS"u8.ToArray());
        file.AddRange([0, 1, 0, 0, 0, 0, 0, 0, 0, 3, 0, 0, 0, (byte)height, 0, 0, 0, (byte)width, 0, 8, 0, 3]);
        file.AddRange(new byte[12]);
        file.AddRange([0, 0]);
        for (var channel = 0; channel < 3; channel++)
        {
            for (var i = 0; i < width * height; i++)
            {
                var (r, g, b) = At(i % width, i / width, width, height);
                file.Add((byte)(channel == 0 ? r : channel == 1 ? g : b));
            }
        }

        return [.. file];
    }

    /// <summary>A small camera negative: one colour for each pixel in a Bayer pattern, 16 bits, not compressed.</summary>
    public static byte[] Dng(int orientation = 1, int width = 256, int height = 192)
    {
        var pixels = new byte[width * height * 2];
        for (var i = 0; i < width * height; i++)
        {
            var (x, y) = (i % width, i / width);
            var (r, g, b) = At(x, y, width, height);
            var level = 1024 + (40 * (((x & 1) + (y & 1)) switch { 0 => r, 1 => g, _ => b }));
            BinaryPrimitives.WriteUInt16LittleEndian(pixels.AsSpan(i * 2), (ushort)level);
        }

        static byte[] Shorts(params int[] v) => [.. v.SelectMany(n => BitConverter.GetBytes((ushort)n))];
        static byte[] Ints(params int[] v) => [.. v.SelectMany(BitConverter.GetBytes)];
        static byte[] Fractions(params double[] v) => [.. v.SelectMany(n => Ints((int)Math.Round(n * 10000), 10000))];
        var tags = new List<(int Tag, int Type, int Count, byte[] Data)>
        {
            (254, 4, 1, Ints(0)), (256, 4, 1, Ints(width)), (257, 4, 1, Ints(height)), (258, 3, 1, Shorts(16)), (259, 3, 1, Shorts(1)),
            (262, 3, 1, Shorts(32803)), (271, 2, 5, "Test\0"u8.ToArray()), (272, 2, 9, "Test Cam\0"u8.ToArray()), (273, 4, 1, Ints(0)),
            (274, 3, 1, Shorts(orientation)), (277, 3, 1, Shorts(1)), (278, 4, 1, Ints(height)), (279, 4, 1, Ints(pixels.Length)),
            (284, 3, 1, Shorts(1)), (33421, 3, 2, Shorts(2, 2)), (33422, 1, 4, [0, 1, 1, 2]), (50706, 1, 4, [1, 4, 0, 0]), (50707, 1, 4, [1, 1, 0, 0]),
            (50708, 2, 9, "Test Cam\0"u8.ToArray()), (50714, 3, 1, Shorts(1024)), (50717, 3, 1, Shorts(11224)),
            (50721, 10, 9, Fractions(3.2406, -1.5372, -.4986, -.9689, 1.8758, .0415, .0557, -.2040, 1.0570)),
            (50728, 5, 3, Fractions(1, 1, 1)), (50778, 3, 1, Shorts(21)),
        };
        var start = 8 + 2 + (12 * tags.Count) + 4;
        var end = start + tags.Where(t => t.Data.Length > 4).Sum(t => t.Data.Length + (t.Data.Length & 1));
        var file = new List<byte>([.. "II*\0"u8, .. Ints(8), .. Shorts(tags.Count)]);
        var extra = new List<byte>();
        foreach (var (tag, type, count, data) in tags)
        {
            file.AddRange([.. Shorts(tag, type), .. Ints(count)]);
            if (data.Length > 4)
            {
                file.AddRange(Ints(start + extra.Count));
                extra.AddRange(data);
                extra.AddRange(new byte[data.Length & 1]);
            }
            else
            {
                file.AddRange(tag == 273 ? Ints(end) : [.. data, .. new byte[4 - data.Length]]);
            }
        }

        return [.. file, .. new byte[4], .. extra, .. pixels];
    }
}
