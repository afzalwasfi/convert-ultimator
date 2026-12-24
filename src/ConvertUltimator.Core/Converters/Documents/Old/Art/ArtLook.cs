using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Layout.Shapes;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Old.Art;

/// <summary>Turns the settings of old shapes into fills, lines and forms.</summary>
/// <param name="pictures">Where fills and lines get their pictures and patterns from.</param>
/// <param name="scheme">The colours that a file gives by their number only, such as the eight of a slide.</param>
internal sealed class ArtLook(ArtPictures pictures, Func<int, SKColor?>? scheme = null)
{
    private const long MostToned = 40_000_000;

    /// <summary>Colours of the Windows desktop, as they are on nearly every computer.</summary>
    private static readonly SKColor[] Desktop =
    [
        new(0xC8, 0xC8, 0xC8), new(0, 0, 0), new(0x99, 0xB4, 0xD1), new(0xBF, 0xCD, 0xDB), new(0xF0, 0xF0, 0xF0), new(0xFF, 0xFF, 0xFF), new(0x64, 0x64, 0x64), new(0, 0, 0), new(0, 0, 0), new(0, 0, 0),
        new(0xB4, 0xB4, 0xB4), new(0xF4, 0xF7, 0xFC), new(0xAB, 0xAB, 0xAB), new(0x33, 0x99, 0xFF), new(0xFF, 0xFF, 0xFF), new(0xF0, 0xF0, 0xF0), new(0xA0, 0xA0, 0xA0), new(0x6D, 0x6D, 0x6D), new(0, 0, 0),
        new(0, 0, 0), new(0xFF, 0xFF, 0xFF), new(0x69, 0x69, 0x69), new(0xE3, 0xE3, 0xE3), new(0, 0, 0), new(0xFF, 0xFF, 0xE1),
    ];

    /// <summary>For shapes that are filled with whatever is behind the whole slide.</summary>
    public Paint? Behind { get; set; }

    public SKColor? Color(uint value, ArtSettings? own = null) => Color(value, own, 0);

    private SKColor? Color(uint value, ArtSettings? own, int depth)
    {
        var flags = value >> 24;
        if ((flags & 0x10) != 0)
        {
            return Relative(value, own, depth);
        }

        if ((flags & 0x08) != 0)
        {
            return scheme?.Invoke((int)(value & 0xFF));
        }

        return (flags & 0x01) != 0 ? scheme?.Invoke((int)(value & 0xFFFF)) : new SKColor((byte)value, (byte)(value >> 8), (byte)(value >> 16));
    }

    /// <summary>A colour of the desktop, or another one of the shape made lighter or darker.</summary>
    private SKColor? Relative(uint value, ArtSettings? own, int depth)
    {
        var index = (int)(value & 0xFF);
        SKColor? color = null;
        if (index >= 0xF0)
        {
            if (own is null || depth > 4)
            {
                return null;
            }

            var name = index switch { 0xF0 => 0x181, 0xF1 => own.Is(0x1FF, 3, true) ? 0x1C0 : 0x181, 0xF2 => 0x1C0, 0xF3 => 0x201, 0xF5 => 0x183, 0xF6 => 0x1C2, 0xF7 => own.Is(0x1BF, 4, true) ? 0x181 : 0x1C0, _ => 0x181 };
            color = Color(own.Get(name) ?? (name is 0x1C0 ? 0u : name == 0x201 ? 0x808080u : 0xFFFFFFu), own, depth + 1);
        }
        else if (index < Desktop.Length)
        {
            color = Desktop[index];
        }

        if (color is not { } c)
        {
            return null;
        }

        var by = (int)((value >> 16) & 0xFF);
        byte Each(byte part) => (byte)Math.Clamp(((value >> 8) & 15) switch
        {
            1 => part * by / 255,
            2 => 255 - ((255 - part) * by / 255),
            3 => part + by,
            4 => part - by,
            5 => by - part,
            6 => part < by ? 0 : 255,
            _ => part,
        }, 0, 255);
        c = new SKColor(Each(c.Red), Each(c.Green), Each(c.Blue));
        if ((value & 0x8000) != 0)
        {
            var gray = (byte)(((c.Red * 77) + (c.Green * 151) + (c.Blue * 28)) >> 8);
            c = new SKColor(gray, gray, gray);
        }

        if ((value & 0x2000) != 0)
        {
            c = new SKColor((byte)(255 - c.Red), (byte)(255 - c.Green), (byte)(255 - c.Blue));
        }

        return (value & 0x4000) != 0 ? new SKColor((byte)(c.Red ^ 128), (byte)(c.Green ^ 128), (byte)(c.Blue ^ 128)) : c;
    }

    private SKColor Named(ArtSettings own, int name, uint usual, int opacity)
    {
        var color = Color(own.Get(name) ?? usual, own) ?? Color(usual) ?? SKColors.Black;
        var clear = opacity == 0 ? 1 : Math.Clamp(own.Fixed(opacity, 1), 0, 1);
        return clear < 1 ? color.WithAlpha((byte)MathF.Round(clear * 255)) : color;
    }

    /// <param name="usual">Whether shapes that say nothing are filled.</param>
    public Paint? Fill(ArtSettings own, bool usual = true)
    {
        if (!own.Is(0x1BF, 4, usual))
        {
            return null;
        }

        var color = Named(own, 0x181, 0xFFFFFF, 0x182);
        var kind = own.Get(0x180, 0);
        switch (kind)
        {
            case 1 when pictures.Get(own.Get(0x186, 0)) is { } dots:
                return Pattern(dots, color, Named(own, 0x183, 0xFFFFFF, 0x182)) ?? new SolidPaint(color);
            case 2 when pictures.Get(own.Get(0x186, 0)) is { } tile:
                return new PicturePaint(tile) { Tile = true, Opacity = Math.Clamp(own.Fixed(0x182, 1), 0, 1) };
            case 3 when pictures.Get(own.Get(0x186, 0)) is { } picture:
                return new PicturePaint(picture) { Opacity = Math.Clamp(own.Fixed(0x182, 1), 0, 1) };
            case >= 4 and <= 8:
                return Gradient(own, kind, color, Named(own, 0x183, 0xFFFFFF, 0x184));
            case 9:
                return Behind;
            default:
                return new SolidPaint(color);
        }
    }

    /// <summary>
    /// A gradient goes from the second colour to the first, or there and back when its focus is in between:
    /// at the focus is the second colour, at the ends the first. Below zero the two change places.
    /// </summary>
    private GradientPaint Gradient(ArtSettings own, int kind, SKColor first, SKColor second)
    {
        var focus = Math.Clamp(own.Get(0x18C, 0), -100, 100) / 100f;
        var stops = new List<GradientStop>();
        var (count, size, items) = own.List(0x197);
        if (size == 8)
        {
            var view = new ByteView(items.Span);
            for (var i = 0; i < Math.Min(count, 200); i++)
            {
                var color = Color(view.U32(i * 8), own) ?? first;
                stops.Add(new GradientStop(Math.Clamp(view.I32((i * 8) + 4) / 65536f, 0, 1), color.WithAlpha(first.Alpha)));
            }

            stops.Sort((a, b) => a.At.CompareTo(b.At));
        }

        if (stops.Count < 2)
        {
            stops = [new GradientStop(0, first), new GradientStop(1, second)];
        }

        if (focus < 0)
        {
            focus = -focus;
            stops = [.. stops.Select(s => s with { At = 1 - s.At }).Reverse()];
        }

        var all = new List<GradientStop>();
        if (focus > 0)
        {
            all.AddRange(stops.Select(s => s with { At = s.At * focus }));
        }

        if (focus < 1)
        {
            all.AddRange(stops.AsEnumerable().Reverse().Select(s => s with { At = 1 - (s.At * (1 - focus)) }));
        }

        if (kind is 5 or 6 or 8)
        {
            var middle = kind == 5
                ? new SKPoint(Math.Clamp((own.Fixed(0x18D, 0) + own.Fixed(0x18F, 0)) / 2, 0, 1), Math.Clamp((own.Fixed(0x18E, 0) + own.Fixed(0x190, 0)) / 2, 0, 1))
                : new SKPoint(0.5f, 0.5f);
            return new GradientPaint(all) { Kind = GradientKind.Rectangle, Middle = middle };
        }

        return new GradientPaint(all) { Angle = (((90 + own.Fixed(0x18B, 0)) % 360) + 360) % 360, Scaled = true };
    }

    /// <summary>A pattern is a small black and white picture; black becomes the first colour and white the second.</summary>
    public static Paint? Pattern(byte[] picture, SKColor fore, SKColor back)
    {
        Raster? dots;
        try
        {
            dots = Raster.Decode(picture);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException)
        {
            return null;
        }

        if (dots is null || dots.Width is < 1 or > 64 || dots.Height is < 1 or > 64)
        {
            return null;
        }

        // Many repeats in one tile, and several pixels for each dot, keep the PDF small and the dots sharp.
        const int Sharp = 3;
        var (across, down) = (Math.Max(1, 48 / dots.Width) * dots.Width, Math.Max(1, 48 / dots.Height) * dots.Height);
        using var tile = new SKBitmap(new SKImageInfo(across * Sharp, down * Sharp, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        var dark = 0;
        for (var y = 0; y < tile.Height; y++)
        {
            for (var x = 0; x < tile.Width; x++)
            {
                var isFore = Raster.Light(dots.Dots[(y / Sharp % dots.Height * dots.Width) + (x / Sharp % dots.Width)]) < 128;
                dark += isFore ? 1 : 0;
                tile.SetPixel(x, y, isFore ? fore : back);
            }
        }

        if (dark == 0 || dark == tile.Width * tile.Height)
        {
            return new SolidPaint(dark == 0 ? back : fore);
        }

        using var file = tile.Encode(SKEncodedImageFormat.Png, 100);
        return new PicturePaint(file.ToArray()) { Tile = true, ScaleX = 1f / Sharp, ScaleY = 1f / Sharp };
    }

    /// <param name="usual">Whether shapes that say nothing have a line.</param>
    public Pen? Line(ArtSettings own, bool usual = true)
    {
        if (!own.Is(0x1FF, 3, usual))
        {
            return null;
        }

        var color = Named(own, 0x1C0, 0, 0x1C1);
        if (own.Get(0x1C4, 0) == 1 && pictures.Get(own.Get(0x1C5, 0)) is { } dots && Pattern(dots, color, Named(own, 0x1C2, 0xFFFFFF, 0)) is { } pattern)
        {
            color = pattern is SolidPaint one ? one.Color : Mixed(color, Named(own, 0x1C2, 0xFFFFFF, 0));
        }

        var width = Math.Clamp(own.Points(0x1CB, 0.75f), 0, 1584);
        return new Pen(width == 0 ? 0.25f : width, color)
        {
            Dashes = own.Get(0x1CE, 0) switch
            {
                1 => [3, 1],
                2 => [1, 1],
                3 => [3, 1, 1, 1],
                4 => [3, 1, 1, 1, 1, 1],
                5 => [1, 3],
                6 => [4, 3],
                7 => [8, 3],
                8 => [4, 3, 1, 3],
                9 => [8, 3, 1, 3],
                10 => [8, 3, 1, 3, 1, 3],
                _ => [],
            },
            Cap = own.Get(0x1D7, 2) switch { 0 => SKStrokeCap.Round, 1 => SKStrokeCap.Square, _ => SKStrokeCap.Butt },
            Join = own.Get(0x1D6, 2) switch { 0 => SKStrokeJoin.Bevel, 1 => SKStrokeJoin.Miter, _ => SKStrokeJoin.Round },
            Start = Arrow(own, 0x1D0, 0x1D2),
            End = Arrow(own, 0x1D1, 0x1D4),
        };
    }

    private static SKColor Mixed(SKColor a, SKColor b) => new((byte)((a.Red + b.Red) / 2), (byte)((a.Green + b.Green) / 2), (byte)((a.Blue + b.Blue) / 2), a.Alpha);

    private static Arrow? Arrow(ArtSettings own, int kind, int size)
    {
        var form = own.Get(kind, 0) switch
        {
            1 => ArrowKind.Triangle,
            2 => ArrowKind.Stealth,
            3 => ArrowKind.Diamond,
            4 => ArrowKind.Oval,
            5 => ArrowKind.Open,
            _ => ArrowKind.None,
        };
        static float Size(int value) => value switch { 0 => 2, 2 => 5, _ => 3 };
        return form == ArrowKind.None ? null : new Arrow(form, Size(own.Get(size, 1)), Size(own.Get(size + 1, 1)));
    }

    public Shadow? Shadow(ArtSettings own)
    {
        if (!own.Is(0x23F, 1, false))
        {
            return null;
        }

        var x = Math.Clamp(own.Points(0x205, 2), -500, 500);
        var y = Math.Clamp(own.Points(0x206, 2), -500, 500);
        return new Shadow(Named(own, 0x201, 0x808080, 0x204), x, y, Math.Clamp(own.Points(0x21C, 0), 0, 500));
    }

    /// <summary>Parts to cut off at the left, top, right and bottom.</summary>
    public static SKRect Crop(ArtSettings own)
    {
        float One(int name) => Math.Clamp(own.Fixed(name, 0), -10, 0.999f);
        var crop = new SKRect(One(0x102), One(0x100), One(0x103), One(0x101));
        return crop.Left + crop.Right >= 1 || crop.Top + crop.Bottom >= 1 ? default : crop;
    }

    /// <summary>The picture with the brightness, contrast and see-through colour that the shape gives it.</summary>
    public static byte[] Toned(byte[] picture, ArtSettings own, SKSize size)
    {
        float contrast = own.Fixed(0x108, 1), light = own.Get(0x109, 0) / 32768f;
        var clear = own.Get(0x107);
        bool gray = own.Is(0x13F, 2, false), hard = own.Is(0x13F, 1, false);
        if (contrast == 1 && light == 0 && clear is null && !gray && !hard)
        {
            return picture;
        }

        if (Metafile.Load(picture) is { } drawing)
        {
            picture = Dots(drawing, size) ?? picture;
        }

        using var data = SKData.CreateCopy(picture);
        using var codec = SKCodec.Create(data);
        if (codec is null || (long)codec.Info.Width * codec.Info.Height > MostToned)
        {
            return picture;
        }

        using var dots = SKBitmap.Decode(codec, new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        if (dots is null)
        {
            return picture;
        }

        // Contrast turns the line that says how light each part gets around its middle.
        var table = new byte[256];
        for (var i = 0; i < 256; i++)
        {
            table[i] = (byte)Math.Clamp(((((i / 255f) - 0.5f) * contrast) + 0.5f + light) * 255, 0, 255);
        }

        var pixels = dots.GetPixelSpan().ToArray();
        for (var i = 0; i + 3 < pixels.Length; i += 4)
        {
            if (clear is { } c && pixels[i] == (byte)c && pixels[i + 1] == (byte)(c >> 8) && pixels[i + 2] == (byte)(c >> 16))
            {
                pixels[i + 3] = 0;
                continue;
            }

            if (gray || hard)
            {
                var level = (byte)(((pixels[i] * 77) + (pixels[i + 1] * 151) + (pixels[i + 2] * 28)) >> 8);
                level = hard ? level < 128 ? (byte)0 : (byte)255 : level;
                pixels[i] = pixels[i + 1] = pixels[i + 2] = level;
            }

            for (var part = 0; part < 3; part++)
            {
                pixels[i + part] = table[pixels[i + part]];
            }
        }

        using var made = SKImage.FromPixelCopy(dots.Info, pixels);
        using var file = made?.Encode(SKEncodedImageFormat.Png, 100);
        return file?.ToArray() ?? picture;
    }

    /// <summary>Changing each colour of a drawing isn't possible, so a sharp picture of it is changed instead.</summary>
    private static byte[]? Dots(Drawing drawing, SKSize size)
    {
        var scale = Math.Min(4, 2400 / Math.Max(1, Math.Max(size.Width, size.Height)));
        var (width, height) = ((int)MathF.Ceiling(size.Width * scale), (int)MathF.Ceiling(size.Height * scale));
        if (width < 1 || height < 1)
        {
            return null;
        }

        var page = new DrawnPage(size.Width, size.Height);
        drawing.Draw(page, new SKRect(0, 0, size.Width, size.Height));
        using var dots = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(dots))
        {
            canvas.Clear(SKColors.Transparent);
            canvas.Scale(scale);
            page.Draw(canvas, new Dictionary<SKTypeface, SKTypeface>());
        }

        using var file = dots.Encode(SKEncodedImageFormat.Png, 100);
        return file?.ToArray();
    }
}
