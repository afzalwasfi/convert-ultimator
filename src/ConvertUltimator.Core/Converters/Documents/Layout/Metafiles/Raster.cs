using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Layout;

/// <summary>A picture made of dots, as 32-bit colours. Windows drawings hold them as device independent bitmaps (DIB).</summary>
/// <param name="Dots">0xAARRGGBB, from the top row down, colours not multiplied with alpha.</param>
internal sealed record Raster(int Width, int Height, uint[] Dots, bool Clear = false, bool TwoColors = false)
{
    public const long MostDots = 64_000_000;

    private SKImage? _image;

    public static long Size(long width, long height) =>
        width is > 0 and <= 100_000 && height is > 0 and <= 100_000 && width * height <= MostDots ? width * height : throw new ArgumentOutOfRangeException(nameof(width));

    /// <param name="info">A bitmap header with its colour table, or the whole DIB when <paramref name="bits"/> is empty.</param>
    /// <param name="palette">For bitmaps whose colour table points into the palette that is selected.</param>
    /// <param name="selected">The palette in use, for bitmaps that leave out their colour table.</param>
    /// <param name="two">The colours of the two values in a pattern that has none of its own.</param>
    public static Raster FromDib(ReadOnlySpan<byte> info, ReadOnlySpan<byte> bits, uint[]? palette = null, (uint Zero, uint One)? two = null, uint[]? selected = null)
    {
        var head = new ByteView(info);
        var size = head.I32(0);
        var core = size == 12;
        long width = core ? head.U16(4) : head.I32(4);
        long tall = core ? head.U16(6) : head.I32(8);
        var depth = head.U16(core ? 10 : 14);
        var packing = core ? 0 : head.I32(16);
        var fromTop = tall < 0;
        var height = Math.Abs(tall);
        var used = core || size < 36 ? 0 : head.I32(32);

        if (packing is 4 or 5)
        {
            return Decode(bits.IsEmpty ? info[size..] : bits) ?? throw new ArgumentOutOfRangeException(nameof(info));
        }

        var count = (int)Size(width, height);
        var colors = depth <= 8 ? Math.Clamp(used == 0 ? 1 << depth : used, 0, 256) : 0;
        var at = size;
        uint red = 0x7C00, green = 0x03E0, blue = 0x001F, alpha = 0;
        if (depth == 32)
        {
            (red, green, blue) = (0xFF0000, 0xFF00, 0xFF);
        }

        if (packing is 3 or 6)
        {
            (red, green, blue) = (head.U32(40), head.U32(44), head.U32(48));
            alpha = size >= 56 ? head.U32(52) : 0;
            at = Math.Max(size, 52);
        }

        var table = new uint[256];
        var room = ((width * depth) + 31) / 32 * 4 * height;
        if (selected is { Length: > 0 } && bits.IsEmpty && packing == 0 && info.Length < at + (colors * (palette is null ? 4 : 2)) + room && info.Length >= at + room)
        {
            selected.AsSpan(0, Math.Min(256, selected.Length)).CopyTo(table);
            colors = 0;
        }

        for (var i = 0; i < colors; i++)
        {
            if (palette is not null)
            {
                var index = head.U16(at);
                table[i] = index < palette.Length ? palette[index] : 0xFF000000;
                at += 2;
            }
            else
            {
                table[i] = 0xFF000000 | ((uint)head.U8(at + 2) << 16) | ((uint)head.U8(at + 1) << 8) | head.U8(at);
                at += core ? 3 : 4;
            }
        }

        if (two is { } pair && depth == 1)
        {
            (table[0], table[1]) = pair;
        }

        if (bits.IsEmpty)
        {
            bits = info[(depth > 8 && packing == 0 ? at + (Math.Clamp(used, 0, 256) * 4) : at)..];
        }

        var dots = new uint[count];
        if (packing is 1 or 2)
        {
            Unpack(bits, (int)width, (int)height, packing == 2, table, dots);
            return new Raster((int)width, (int)height, dots);
        }

        var stride = ((width * depth) + 31) / 32 * 4;
        var clear = false;
        for (var y = 0; y < height; y++)
        {
            var from = y * stride;
            if (from + (((width * depth) + 7) / 8) > bits.Length)
            {
                // Cut off: what is there is shown.
                if (y == 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(bits));
                }

                break;
            }

            var row = bits[(int)from..];
            var line = dots.AsSpan((int)((fromTop ? y : height - 1 - y) * width), (int)width);
            switch (depth)
            {
                case 1:
                    for (var x = 0; x < line.Length; x++)
                    {
                        line[x] = table[(row[x >> 3] >> (7 - (x & 7))) & 1];
                    }

                    break;
                case 4:
                    for (var x = 0; x < line.Length; x++)
                    {
                        line[x] = table[(row[x >> 1] >> ((x & 1) == 0 ? 4 : 0)) & 15];
                    }

                    break;
                case 8:
                    for (var x = 0; x < line.Length; x++)
                    {
                        line[x] = table[row[x]];
                    }

                    break;
                case 16:
                    for (var x = 0; x < line.Length; x++)
                    {
                        var value = BinaryPrimitives.ReadUInt16LittleEndian(row[(x * 2)..]);
                        line[x] = 0xFF000000 | (Part(value, red) << 16) | (Part(value, green) << 8) | Part(value, blue);
                    }

                    break;
                case 24:
                    for (var x = 0; x < line.Length; x++)
                    {
                        line[x] = 0xFF000000 | ((uint)row[(x * 3) + 2] << 16) | ((uint)row[(x * 3) + 1] << 8) | row[x * 3];
                    }

                    break;
                case 32:
                    for (var x = 0; x < line.Length; x++)
                    {
                        var value = BinaryPrimitives.ReadUInt32LittleEndian(row[(x * 4)..]);
                        var opaque = alpha == 0 ? value >> 24 : Part(value, alpha);
                        clear |= opaque != 0;
                        line[x] = red == 0xFF0000 && green == 0xFF00 && blue == 0xFF
                            ? (value & 0xFFFFFF) | (opaque << 24)
                            : (opaque << 24) | (Part(value, red) << 16) | (Part(value, green) << 8) | Part(value, blue);
                    }

                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(info));
            }
        }

        // The fourth byte is mostly unused; who draws the picture says whether it counts.
        return new Raster((int)width, (int)height, dots, clear, depth == 1);
    }

    /// <summary>PNG, JPEG and the like.</summary>
    public static Raster? Decode(ReadOnlySpan<byte> bytes)
    {
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data);
        if (codec is null)
        {
            return null;
        }

        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
        var dots = new uint[Size(info.Width, info.Height)];
        var pin = GCHandle.Alloc(dots, GCHandleType.Pinned);
        try
        {
            return codec.GetPixels(info, pin.AddrOfPinnedObject()) is SKCodecResult.Success or SKCodecResult.IncompleteInput
                ? new Raster(info.Width, info.Height, dots, codec.Info.AlphaType != SKAlphaType.Opaque)
                : null;
        }
        finally
        {
            pin.Free();
        }
    }

    public Raster Opaque()
    {
        if (!Clear && Dots.All(d => d >= 0xFF000000))
        {
            return this;
        }

        var dots = new uint[Dots.Length];
        for (var i = 0; i < dots.Length; i++)
        {
            dots[i] = Dots[i] | 0xFF000000;
        }

        return new Raster(Width, Height, dots, false, TwoColors);
    }

    public Raster Map(Func<uint, uint> change, bool clear)
    {
        var dots = new uint[Dots.Length];
        for (var i = 0; i < dots.Length; i++)
        {
            dots[i] = change(Dots[i]);
        }

        return new Raster(Width, Height, dots, clear);
    }

    /// <summary>The part of the picture that is really drawn; what lies outside of it is left out.</summary>
    public Raster Cut(int x, int y, int width, int height)
    {
        if (x == 0 && y == 0 && width == Width && height == Height)
        {
            return this;
        }

        var dots = new uint[Size(width, height)];
        for (var row = 0; row < height; row++)
        {
            Dots.AsSpan(((y + row) * Width) + x, width).CopyTo(dots.AsSpan(row * width));
        }

        return new Raster(width, height, dots, Clear, TwoColors);
    }

    public static uint Light(uint dot) => (((dot >> 16) & 255) * 77 + ((dot >> 8) & 255) * 151 + (dot & 255) * 28) >> 8;

    /// <summary>Colours that were multiplied with their transparency get their full strength back.</summary>
    public static uint Whole(uint dot)
    {
        var alpha = dot >> 24;
        return alpha is 0 or 255 ? dot : (alpha << 24) | (Math.Min(255, ((dot >> 16) & 255) * 255 / alpha) << 16) | (Math.Min(255, ((dot >> 8) & 255) * 255 / alpha) << 8) | Math.Min(255, (dot & 255) * 255 / alpha);
    }

    public SKImage Image => _image ??= Make();

    private SKImage Make() =>
        SKImage.FromPixelCopy(new SKImageInfo(Width, Height, SKColorType.Bgra8888, Clear ? SKAlphaType.Unpremul : SKAlphaType.Opaque), MemoryMarshal.AsBytes(Dots.AsSpan()));

    private static uint Part(uint value, uint mask)
    {
        if (mask == 0)
        {
            return 0;
        }

        var down = BitOperations.TrailingZeroCount(mask);
        var most = mask >> down;
        return (uint)((ulong)((value & mask) >> down) * 255 / most);
    }

    /// <summary>Run lengths: pairs of count and value, with marks for the end of a row, the end, and jumps.</summary>
    private static void Unpack(ReadOnlySpan<byte> bits, int width, int height, bool four, uint[] table, uint[] dots)
    {
        Array.Fill(dots, table[0]);
        int x = 0, y = height - 1, at = 0;
        void Put(uint color, uint[] into)
        {
            if (x < width && y >= 0)
            {
                into[(y * width) + x] = color;
            }

            x++;
        }

        while (at + 1 < bits.Length && y >= 0)
        {
            int count = bits[at], value = bits[at + 1];
            at += 2;
            if (count > 0)
            {
                for (var i = 0; i < count; i++)
                {
                    Put(table[four ? (i & 1) == 0 ? value >> 4 : value & 15 : value], dots);
                }
            }
            else if (value == 0)
            {
                x = 0;
                y--;
            }
            else if (value == 1)
            {
                return;
            }
            else if (value == 2)
            {
                if (at + 1 >= bits.Length)
                {
                    return;
                }

                x += bits[at];
                y -= bits[at + 1];
                at += 2;
            }
            else
            {
                var bytes = four ? (value + 1) / 2 : value;
                for (var i = 0; i < value && at + (four ? i / 2 : i) < bits.Length; i++)
                {
                    int one = bits[at + (four ? i / 2 : i)];
                    Put(table[four ? (i & 1) == 0 ? one >> 4 : one & 15 : one], dots);
                }

                at += (bytes + 1) & ~1;
            }
        }
    }
}
