using System.Globalization;
using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;
using ConvertUltimator.Core.Formats;
using ImageMagick;

namespace ConvertUltimator.Core.Converters.Images;

/// <summary>A picture file in memory: what it really is, and its size, known without decoding it.</summary>
internal sealed partial class PictureSource
{
    public const uint MaxSide = 100_000;

    private const string TooLarge = "This picture is too large to open on this computer.";

    private PictureSource(byte[] data, MagickFormat coder)
    {
        Data = data;
        Coder = coder;
    }

    public byte[] Data { get; }

    public MagickFormat Coder { get; }

    /// <summary>Upright size, after the camera's rotation note is applied.</summary>
    public int Width { get; private set; }

    public int Height { get; private set; }

    public int Frames { get; private set; } = 1;

    /// <summary>The best picture inside: the biggest size of an icon, otherwise the first.</summary>
    public int Main { get; private set; }

    public Orientation Orientation { get; private set; }

    /// <summary>The quality a JPEG was saved with.</summary>
    public int Quality { get; private set; }

    /// <summary>The library reads these without a word and leaves the rest grey, so the user has to be told.</summary>
    public string? Warning => Coder == MagickFormat.Jpeg && JpegFile.WithoutDetails(Data) is null
        ? "The end of this file is missing, so a part of the picture may be blank."
        : null;

    public bool IsAnimation => Frames > 1 && Coder is (MagickFormat.Gif or MagickFormat.WebP);

    public bool HasPages => Frames > 1 && Coder == MagickFormat.Tiff;

    private bool Sideways => Orientation is Orientation.LeftTop or Orientation.RightTop or Orientation.RightBottom or Orientation.LeftBottom;

    public static PictureSource Open(string path)
    {
        var length = new FileInfo(path).Length;
        if (length == 0)
        {
            throw new ConversionException("The file is empty.");
        }

        if (length > Math.Min(MagickSetup.Budget / 2, Array.MaxLength))
        {
            throw new ConversionException(TooLarge);
        }

        // Read here rather than by the library: it gives names such as "msl:x" or "x[0]" a special meaning.
        var data = File.ReadAllBytes(path);
        var coder = Recognise(data, FileFormats.OfFile(path)?.Id)
            ?? throw new ConversionException("This file is damaged or is not a picture.");
        var source = new PictureSource(coder == MagickFormat.Svg ? PrepareSvg(data) : data, coder);
        source.Measure();
        return source;
    }

    /// <summary>A drawing that came out of a document.</summary>
    internal static PictureSource OpenSvg(byte[] data)
    {
        var source = new PictureSource(PrepareSvg(data), MagickFormat.Svg);
        source.Measure();
        return source;
    }

    /// <summary>Goes by the content, since pictures often have the wrong extension, and by the name only for formats without a mark.</summary>
    internal static MagickFormat? Recognise(ReadOnlySpan<byte> data, string? extension)
    {
        if (data.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]))
        {
            return MagickFormat.Jpeg;
        }

        if (data.StartsWith((ReadOnlySpan<byte>)[0x89, (byte)'P', (byte)'N', (byte)'G']))
        {
            return MagickFormat.Png;
        }

        if (data.StartsWith("GIF8"u8))
        {
            return MagickFormat.Gif;
        }

        if (data.Length > 12 && data.StartsWith("RIFF"u8) && data[8..].StartsWith("WEBP"u8))
        {
            return MagickFormat.WebP;
        }

        if (data.StartsWith("8BPS"u8))
        {
            return MagickFormat.Psd;
        }

        if (data.StartsWith((ReadOnlySpan<byte>)[0xFF, 0x0A]) || data.StartsWith((ReadOnlySpan<byte>)[0, 0, 0, 12, (byte)'J', (byte)'X', (byte)'L', (byte)' ']))
        {
            return MagickFormat.Jxl;
        }

        if (data.StartsWith((ReadOnlySpan<byte>)[0, 0, 0, 12, (byte)'j', (byte)'P']))
        {
            return MagickFormat.Jp2;
        }

        if (data.StartsWith((ReadOnlySpan<byte>)[0xFF, 0x4F, 0xFF, 0x51]))
        {
            return MagickFormat.J2k;
        }

        if (data.Length > 16 && data[4..].StartsWith("ftyp"u8))
        {
            var brands = data[8..(int)Math.Clamp(BinaryPrimitives.ReadUInt32BigEndian(data), 16, (uint)Math.Min(data.Length, 256))];
            return brands.StartsWith("crx "u8) ? MagickFormat.Dng
                : brands.IndexOf("avif"u8) >= 0 || brands.IndexOf("avis"u8) >= 0 ? MagickFormat.Avif
                : brands.IndexOf("hei"u8) >= 0 || brands.IndexOf("hev"u8) >= 0 || brands.IndexOf("mif1"u8) >= 0 ? MagickFormat.Heic
                : null;
        }

        // Most camera RAW files are TIFFs inside, so here the name decides.
        if (extension == "raw")
        {
            return MagickFormat.Dng;
        }

        if (data.StartsWith("II*\0"u8) || data.StartsWith("MM\0*"u8) || data.StartsWith("II+\0"u8) || data.StartsWith("MM\0+"u8))
        {
            return MagickFormat.Tiff;
        }

        if (data.StartsWith("BM"u8))
        {
            return MagickFormat.Bmp;
        }

        if (data.StartsWith((ReadOnlySpan<byte>)[0, 0, 1, 0]) && extension != "tga")
        {
            return MagickFormat.Ico;
        }

        return extension == "svg" ? MagickFormat.Svg : extension == "tga" ? MagickFormat.Tga : null;
    }

    /// <summary>This SVG reader knows only the older "xlink:href" spelling of links inside the drawing.</summary>
    private static byte[] PrepareSvg(byte[] data)
    {
        data = WithoutOutsideLinks(data);
        if (data.AsSpan().IndexOf(" href="u8) < 0 || data.AsSpan().IndexOf("xlink:href"u8) >= 0)
        {
            return data;
        }

        var text = PlainLink().Replace(Encoding.UTF8.GetString(data), " xlink:href=");
        return Encoding.UTF8.GetBytes(text.Contains("xmlns:xlink", StringComparison.Ordinal)
            ? text
            : SvgStart().Replace(text, "$0 xmlns:xlink=\"http://www.w3.org/1999/xlink\"", 1));
    }

    /// <summary>On Linux the reader opens files that a drawing names, even from other folders. A drawing may only use what it holds itself.</summary>
    private static byte[] WithoutOutsideLinks(byte[] data)
    {
        if (data is [0xFF, 0xFE, ..] or [0xFE, 0xFF, ..])
        {
            var wide = (data[0] == 0xFF ? Encoding.Unicode : Encoding.BigEndianUnicode).GetString(data, 2, data.Length - 2);
            data = Encoding.UTF8.GetBytes(Declaration().Replace(wide, string.Empty, 1));
        }

        // Latin-1 gives every byte back unchanged, whatever the real encoding is.
        var text = Encoding.Latin1.GetString(data);
        var clean = CharacterCode().Replace(text, m =>
        {
            var hex = m.Groups["hex"];
            return int.TryParse(hex.Success ? hex.Value : m.Groups["ten"].Value, hex.Success ? NumberStyles.HexNumber : NumberStyles.None, CultureInfo.InvariantCulture, out var code)
                && (code is '@' or '\\' || (code < 128 && char.IsAsciiLetter((char)code)))
                ? ((char)code).ToString()
                : m.Value;
        });
        clean = SheetImport().Replace(SheetLink().Replace(clean, string.Empty), "@-");
        clean = OutsideLink().Replace(DefaultValues().Replace(clean, string.Empty), "$1$2#$2");
        clean = OutsideAddress().Replace(clean, "url(#)");
        return ReferenceEquals(clean, text) || clean == text ? data : Encoding.Latin1.GetBytes(clean);
    }

    [GeneratedRegex(@"^\s*<\?xml\s[^>]*\?>")]
    private static partial Regex Declaration();

    [GeneratedRegex(@"&#(?:[xX]0*(?<hex>[0-9a-fA-F]{1,6})|0*(?<ten>[0-9]{1,7}));")]
    private static partial Regex CharacterCode();

    [GeneratedRegex(@"<\?xml-stylesheet.*?(?:\?>|$)", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex SheetLink();

    /// <summary>Any link that is not to a place in the drawing or to a picture written inside it.</summary>
    [GeneratedRegex(@"(\bhref\s*=\s*)([""'])(?!\s*(?:\#|data:))[^""']*\2", RegexOptions.IgnoreCase)]
    private static partial Regex OutsideLink();

    [GeneratedRegex(@"url\(\s*(?:&quot;|&apos;|[""'])?(?!\s*(?:&quot;|&apos;|[""'\#]|data:))[^)]*\)", RegexOptions.IgnoreCase)]
    private static partial Regex OutsideAddress();

    /// <summary>Links can also be given to every element of a kind at once.</summary>
    [GeneratedRegex(@"<!ATTLIST[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex DefaultValues();

    /// <summary>Also when letters are written as codes, or come from an entity.</summary>
    [GeneratedRegex(@"@(?=import|[a-z]{0,6}[\\&""'])", RegexOptions.IgnoreCase)]
    private static partial Regex SheetImport();

    [GeneratedRegex(@"\shref=")]
    private static partial Regex PlainLink();

    [GeneratedRegex(@"<svg(?=[\s>])")]
    private static partial Regex SvgStart();

    private void Measure()
    {
        // The library calls such a PNG damaged, which it is not.
        if (Coder == MagickFormat.Png && Data.Length > 24
            && Math.Max(BinaryPrimitives.ReadUInt32BigEndian(Data.AsSpan(16)), BinaryPrimitives.ReadUInt32BigEndian(Data.AsSpan(20))) > MaxSide)
        {
            throw new ConversionException(TooLarge);
        }

        if (Coder is MagickFormat.Gif or MagickFormat.WebP or MagickFormat.Tiff or MagickFormat.Ico)
        {
            using var frames = new MagickImageCollection();
            frames.Ping(Data, Settings());
            Frames = frames.Count;
            Main = Coder == MagickFormat.Ico ? Enumerable.Range(0, Frames).MaxBy(i => frames[i].Width) : 0;

            // Frames of a GIF can be smaller than its canvas.
            (Width, Height) = Coder == MagickFormat.Gif && frames[0].Page is { Width: > 0, Height: > 0 } canvas
                ? ((int)canvas.Width, (int)canvas.Height)
                : ((int)frames.Max(f => f.Width), (int)frames.Max(f => f.Height));
            Orientation = frames[Main].Orientation;
        }
        else
        {
            using var image = new MagickImage();
            var settings = Settings();
            settings.FrameIndex = 0;
            settings.FrameCount = 1;
            image.Ping(Data, settings);
            (Width, Height, Quality) = ((int)image.Width, (int)image.Height, (int)image.Quality);
            Orientation = image.Orientation;
        }

        if (Coder is MagickFormat.Heic or MagickFormat.Avif)
        {
            // The reader has already turned these; the note is only a leftover.
            Orientation = Orientation.TopLeft;
        }

        if (Sideways)
        {
            (Width, Height) = (Height, Width);
        }
    }

    /// <summary>Memory needed to work on it. Fails when that is more than this computer should give.</summary>
    public long Reserve(PictureSize size, bool everything)
    {
        // Pictures that are only made smaller are often also read smaller, but count the worst case.
        var pixels = Math.Max((long)Width * Height * (everything ? Frames : 1), (long)size.CoverWidth * size.CoverHeight * (everything ? Frames : 1));
        if (Coder == MagickFormat.Jpeg)
        {
            var shrink = Math.Clamp(Math.Min(Width / Math.Max(1, size.CoverWidth), Height / Math.Max(1, size.CoverHeight)), 1, 8);
            pixels = Math.Max(pixels / (shrink * shrink), (long)size.CoverWidth * size.CoverHeight);
        }

        if (pixels * 8 > MagickSetup.Budget || size.CoverWidth > MaxSide || size.CoverHeight > MaxSide)
        {
            throw new ConversionException(TooLarge);
        }

        // Decoded copy, a second one while resizing, and the encoder's own.
        return (pixels * 16) + Data.Length;
    }

    /// <summary>Decodes one picture (or page), upright.</summary>
    public IMagickImage<byte> Read(int frame, PictureSize size)
    {
        var settings = Settings();
        settings.FrameIndex = (uint)frame;
        settings.FrameCount = 1;
        if (size.Changes && Coder == MagickFormat.Jpeg)
        {
            // Lets the decoder skip detail that would be thrown away anyway.
            settings.SetDefine(MagickFormat.Jpeg, "size", Sideways ? $"{size.CoverHeight}x{size.CoverWidth}" : $"{size.CoverWidth}x{size.CoverHeight}");
        }
        else if (size.Changes && Coder == MagickFormat.Svg)
        {
            // Drawn at the wanted size, so it stays sharp.
            settings.Density = new Density(96.0 * Math.Max((double)size.CoverWidth / Width, (double)size.CoverHeight / Height));
        }

        IMagickImage<byte> image = Coder == MagickFormat.Gif ? FirstOfGif(settings) : new MagickImage(Data, settings);
        try
        {
            if (Coder is MagickFormat.Heic or MagickFormat.Avif)
            {
                image.Orientation = Orientation.TopLeft;
            }
            else
            {
                image.AutoOrient();
            }

            image.ResetPage();
            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    private IMagickImage<byte> FirstOfGif(MagickReadSettings settings)
    {
        // The first frame may cover only a part of the canvas.
        using var frames = new MagickImageCollection(Data, settings);
        frames.Coalesce();
        return frames[0].Clone();
    }

    /// <summary>Decodes everything: a whole animation as full frames, or every size of an icon.</summary>
    public MagickImageCollection ReadAll()
    {
        var frames = new MagickImageCollection(Data, Settings());
        if (IsAnimation || Coder == MagickFormat.Gif)
        {
            frames.Coalesce();
        }

        return frames;
    }

    private MagickReadSettings Settings()
    {
        var settings = new MagickReadSettings { Format = Coder };
        if (Coder == MagickFormat.Svg)
        {
            settings.BackgroundColor = MagickColors.Transparent;
        }
        else if (Coder == MagickFormat.Dng)
        {
            settings.SetDefine(MagickFormat.Dng, "use-camera-wb", "true");
        }

        return settings;
    }
}
