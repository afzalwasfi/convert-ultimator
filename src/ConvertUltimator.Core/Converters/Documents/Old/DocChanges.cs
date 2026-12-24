using ConvertUltimator.Core.Converters.Documents.Layout;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Old;

/// <summary>Goes through a list of changes to formatting: a number that says what changes, and the new value.</summary>
internal ref struct DocChanges(ReadOnlySpan<byte> bytes)
{
    private ReadOnlySpan<byte> _left = bytes;

    public ushort Code { get; private set; }

    public ReadOnlySpan<byte> Value { get; private set; }

    public readonly bool On => Value.Length > 0 && Value[0] != 0;

    public readonly int Number => Value.Length switch
    {
        0 => 0,
        1 => Value[0],
        2 or 3 => Value.I16(0),
        _ => Value.I32(0),
    };

    public bool Next()
    {
        if (_left.Length < 2)
        {
            return false;
        }

        Code = _left.U16(0);
        var skip = 2;
        var length = (Code >> 13) switch
        {
            0 or 1 => 1,
            2 or 4 or 5 => 2,
            3 => 4,
            7 => 3,
            _ => -1,
        };
        if (length < 0)
        {
            if (Code == 0xD608)
            {
                (length, skip) = (Math.Max(0, _left.U16(2) - 1), 4);
            }
            else if (Code == 0xC615 && _left.U8(2) == 255)
            {
                var gone = _left.U8(3);
                length = 2 + (gone * 4) + (_left.U8(4 + (gone * 4)) * 3);
                skip = 3;
            }
            else
            {
                (length, skip) = (_left.U8(2), 3);
            }
        }

        Value = _left.Part(skip, length);
        _left = skip + length >= _left.Length ? default : _left[(skip + length)..];
        return Value.Length == length;
    }
}

/// <summary>Word 6 and 95 say the same things with shorter numbers. This writes their lists of changes the way Word 97 does.</summary>
internal static class OldChanges
{
    private static readonly Dictionary<int, (int Size, ushort Code)> Known = new()
    {
        [2] = (2, 0x4600), [3] = (-1, 0), [4] = (1, 0x2602), [5] = (1, 0x2403), [6] = (1, 0), [7] = (1, 0x2405), [8] = (1, 0x2406), [9] = (1, 0x2407), [10] = (1, 0), [11] = (1, 0),
        [12] = (-1, 0xC63E), [13] = (1, 0x25FF), [14] = (1, 0), [15] = (-1, 0xC60D), [16] = (2, 0x840E), [17] = (2, 0x840F), [18] = (2, 0x4610), [19] = (2, 0x8411), [20] = (4, 0x6412),
        [21] = (2, 0xA413), [22] = (2, 0xA414), [23] = (-1, 0xC615), [24] = (1, 0x2416), [25] = (1, 0x2417), [26] = (2, 0x8418), [27] = (2, 0x8419), [28] = (2, 0x841A), [29] = (1, 0x261B),
        [30] = (2, 0), [31] = (2, 0), [32] = (2, 0), [33] = (2, 0), [34] = (2, 0), [35] = (2, 0), [36] = (2, 0), [37] = (1, 0x2423), [38] = (2, 0x6424), [39] = (2, 0x6425),
        [40] = (2, 0x6426), [41] = (2, 0x6427), [42] = (2, 0), [43] = (2, 0), [44] = (1, 0), [45] = (2, 0x442B), [46] = (2, 0x442C), [47] = (2, 0x442D), [48] = (2, 0x842E), [49] = (2, 0x842F),
        [50] = (1, 0), [51] = (1, 0x2431), [52] = (-1, 0),
        [65] = (1, 0x0800), [66] = (1, 0x0801), [67] = (1, 0x0802), [68] = (-1, 0x6A03), [69] = (2, 0), [70] = (4, 0), [71] = (1, 0x0806), [72] = (2, 0), [73] = (3, 0), [74] = (-1, 0x6A09),
        [75] = (1, 0x080A), [77] = (1, 0x2A0C), [80] = (2, 0x4A30), [81] = (-1, 0), [82] = (-1, 0), [83] = (0, 0x2A33), [85] = (1, 0x0835), [86] = (1, 0x0836), [87] = (1, 0x0837),
        [88] = (1, 0x0838), [89] = (1, 0x0839), [90] = (1, 0x083A), [91] = (1, 0x083B), [92] = (1, 0x083C), [93] = (2, 0x4A4F), [94] = (1, 0x2A3E), [95] = (3, 0), [96] = (2, 0x8840),
        [97] = (2, 0), [98] = (1, 0x2A42), [99] = (2, 0x4A43), [100] = (1, 0), [101] = (2, 0x4845), [102] = (1, 0), [103] = (-1, 0), [104] = (1, 0x2A48), [105] = (-1, 0), [106] = (-1, 0),
        [107] = (2, 0), [108] = (-1, 0), [109] = (2, 0), [110] = (2, 0), [117] = (1, 0x0855), [118] = (1, 0x0856), [119] = (1, 0), [120] = (-1, 0), [121] = (2, 0), [122] = (2, 0), [123] = (2, 0), [124] = (2, 0),
        [131] = (1, 0), [132] = (1, 0), [133] = (-1, 0), [136] = (3, 0xF203), [137] = (3, 0xF204), [138] = (1, 0x3005), [139] = (1, 0), [140] = (2, 0), [141] = (2, 0), [142] = (1, 0x3009),
        [143] = (1, 0x300A), [144] = (2, 0x500B), [145] = (2, 0x900C), [146] = (1, 0), [147] = (1, 0x300E), [148] = (2, 0), [149] = (2, 0), [150] = (1, 0x3011), [151] = (1, 0), [152] = (1, 0),
        [153] = (1, 0), [154] = (2, 0), [155] = (2, 0), [156] = (2, 0xB017), [157] = (2, 0xB018), [158] = (1, 0x3019), [159] = (1, 0), [160] = (2, 0), [161] = (2, 0x501C), [162] = (1, 0),
        [163] = (1, 0), [164] = (2, 0xB01F), [165] = (2, 0xB020), [166] = (2, 0xB021), [167] = (2, 0xB022), [168] = (2, 0x9023), [169] = (2, 0x9024), [170] = (2, 0xB025), [171] = (2, 0),
        [182] = (2, 0x5400), [183] = (2, 0x9601), [184] = (2, 0x9602), [185] = (1, 0x3403), [186] = (1, 0x3404), [187] = (12, 0xD605), [188] = (-1, 0), [189] = (2, 0x9407), [190] = (-2, 0xD608),
        [191] = (-1, 0xD609), [192] = (4, 0), [193] = (5, 0xD620), [194] = (4, 0x7621), [195] = (2, 0x5622), [196] = (4, 0x7623), [197] = (2, 0x5624), [198] = (2, 0x5625), [199] = (5, 0), [200] = (4, 0xD62D),
    };

    public static byte[] Translate(ReadOnlySpan<byte> bytes)
    {
        var result = new List<byte>(bytes.Length * 2);
        while (bytes.Length > 0)
        {
            if (!Known.TryGetValue(bytes[0], out var known))
            {
                break;
            }

            var skip = 1;
            var length = known.Size;
            if (length == -1)
            {
                if (bytes[0] == 23 && bytes.U8(1) == 255)
                {
                    var gone = bytes.U8(2);
                    (length, skip) = (2 + (gone * 4) + (bytes.U8(3 + (gone * 4)) * 3), 2);
                }
                else
                {
                    (length, skip) = (bytes.U8(1), 2);
                }
            }
            else if (length == -2)
            {
                (length, skip) = (Math.Max(0, bytes.U16(1) - 1), 3);
            }

            var value = bytes.Part(skip, length);
            if (known.Code != 0 && value.Length == length)
            {
                Write(result, bytes[0], known.Code, value);
            }

            bytes = skip + length >= bytes.Length ? default : bytes[(skip + length)..];
        }

        return [.. result];
    }

    private static void Write(List<byte> result, byte old, ushort code, ReadOnlySpan<byte> value)
    {
        result.Add((byte)code);
        result.Add((byte)(code >> 8));
        switch (old)
        {
            case 12 or 15 or 23 or 191:
                result.Add((byte)value.Length);
                result.AddRange(value);
                break;
            case 38 or 39 or 40 or 41:
                result.AddRange(Border(value.U16(0)));
                break;
            case 68:
                result.AddRange(value.Length >= 4 ? value[..4] : new byte[4]);
                break;
            case 74:
                // A font and one byte for the letter.
                result.AddRange([value.U8(0), value.U8(1), value.U8(2), 0xF0]);
                break;
            case 83:
                result.Add(0);
                break;
            case 187:
                result.Add(24);
                for (var i = 0; i < 6; i++)
                {
                    result.AddRange(Border(value.U16(i * 2)));
                }

                break;
            case 190:
                var cells = value.U8(0);
                var list = new List<byte>(value.Part(0, 1 + ((cells + 1) * 2)).ToArray());
                for (var i = 0; i < cells; i++)
                {
                    var cell = value.Part(1 + ((cells + 1) * 2) + (i * 10), 10);
                    if (cell.Length < 10)
                    {
                        break;
                    }

                    list.AddRange([cell[0], 0, 0, 0]);
                    for (var b = 1; b <= 4; b++)
                    {
                        list.AddRange(Border(cell.U16(b * 2)));
                    }
                }

                result.Add((byte)(list.Count + 1));
                result.Add((byte)((list.Count + 1) >> 8));
                result.AddRange(list);
                break;
            case 193:
                result.Add(7);
                result.AddRange(value[..3]);
                result.AddRange(Border(value.U16(3)));
                break;
            case 200:
                // A range of cells and a short shade, as the longer one.
                result.Add(12);
                result.AddRange(value[..2]);
                var shade = DocValues.ShortShade(value.U16(2));
                result.AddRange([0, 0, 0, 0xFF, shade?.Red ?? 0, shade?.Green ?? 0, shade?.Blue ?? 0, shade is null ? (byte)0xFF : (byte)0, 0, 0]);
                break;
            default:
                result.AddRange(value);
                break;
        }
    }

    private static byte[] Border(ushort old)
    {
        var width = old & 7;
        var kind = (old >> 3) & 3;
        if (kind == 0 || width == 0)
        {
            return new byte[4];
        }

        // Widths are three quarters of a point; the last two mean dots and dashes.
        var type = width == 6 ? 6 : width == 7 ? 7 : kind == 3 ? 3 : 1;
        return [(byte)(width >= 6 ? 6 : width * 6 * (kind == 2 ? 2 : 1)), (byte)type, (byte)((old >> 6) & 0x1F), (byte)((old >> 11) & 0x1F)];
    }
}

/// <summary>Colours, borders and shades as Word files write them.</summary>
internal static class DocValues
{
    private static readonly SKColor[] Colors =
    [
        SKColors.Black, new(0, 0, 0xFF), new(0, 0xFF, 0xFF), new(0, 0xFF, 0), new(0xFF, 0, 0xFF), new(0xFF, 0, 0), new(0xFF, 0xFF, 0), new(0xFF, 0xFF, 0xFF), new(0, 0, 0x80), new(0, 0x80, 0x80),
        new(0, 0x80, 0), new(0x80, 0, 0x80), new(0x80, 0, 0), new(0x80, 0x80, 0), new(0x80, 0x80, 0x80), new(0xC0, 0xC0, 0xC0),
    ];

    /// <summary>How much of the front colour each pattern shows, in thousandths.</summary>
    private static readonly int[] Patterns = [0, 1000, 50, 100, 200, 250, 300, 400, 500, 600, 700, 750, 800, 900, 500, 500, 500, 500, 750, 750, 250, 250, 250, 250, 440, 440];

    private static readonly int[] MorePatterns =
        [25, 75, 125, 150, 175, 225, 275, 325, 350, 375, 425, 450, 475, 525, 550, 575, 625, 650, 675, 725, 775, 825, 850, 875, 925, 950, 975];

    /// <summary>One of sixteen; null for automatic.</summary>
    public static SKColor? Color(int number) => number is >= 1 and <= 16 ? Colors[number - 1] : null;

    public static SKColor? Color(ReadOnlySpan<byte> value) => value.U8(3) == 0xFF || value.Length < 4 ? null : new SKColor(value[0], value[1], value[2]);

    /// <summary>Null when it says nothing, <see cref="Edge.None"/> when it says that there is no line.</summary>
    public static Edge? ShortBorder(ReadOnlySpan<byte> value)
    {
        if (value.Length < 4 || value.U32(0) == uint.MaxValue)
        {
            return null;
        }

        return Border(value[0], value[1], Color(value[2]), value[3] & 0x1F);
    }

    public static Edge? LongBorder(ReadOnlySpan<byte> value)
    {
        if (value.Length < 8 || (value.U32(0) == uint.MaxValue && value.U32(4) == uint.MaxValue))
        {
            return null;
        }

        return Border(value[4], value[5], Color(value), value[6] & 0x1F);
    }

    public static Edge Border(int width, int type, SKColor? color, int space)
    {
        if (type is 0 or 0xFF)
        {
            return Edge.None with { Space = space };
        }

        var kind = type switch
        {
            3 or (>= 10 and <= 19) or 21 => EdgeKind.Double,
            6 => EdgeKind.Dotted,
            7 or 8 or 9 or 22 or 23 => EdgeKind.Dashed,
            _ => EdgeKind.Solid,
        };
        var points = type >= 0x40 ? Math.Clamp(width, 1, 31) : Math.Max(2, width) / 8f;
        if (kind == EdgeKind.Double)
        {
            // The width is that of each line; the model wants the whole.
            points *= type is 10 or 13 or 16 or 19 ? 5 : 3;
        }

        return new Edge(Math.Min(points, 31), color ?? SKColors.Black, kind, space);
    }

    public static SKColor? ShortShade(int value) => Shade(Color(value & 0x1F), Color((value >> 5) & 0x1F), (value >> 10) & 0x3F);

    public static SKColor? LongShade(ReadOnlySpan<byte> value) => value.Length < 10 ? null : Shade(Color(value), Color(value[4..]), value.U16(8));

    /// <summary>Patterns become the even colour they look like from a distance.</summary>
    public static SKColor? Shade(SKColor? front, SKColor? back, int pattern)
    {
        if (pattern == 0 || pattern == 0xFFFF)
        {
            return back;
        }

        var part = pattern < Patterns.Length ? Patterns[pattern] : pattern is >= 0x23 and < 0x23 + 27 ? MorePatterns[pattern - 0x23] : 0;
        return Mix(front ?? SKColors.Black, back ?? SKColors.White, part);
    }

    public static SKColor Mix(SKColor front, SKColor back, int thousandths)
    {
        byte One(byte a, byte b) => (byte)(((a * thousandths) + (b * (1000 - thousandths)) + 500) / 1000);
        return new SKColor(One(front.Red, back.Red), One(front.Green, back.Green), One(front.Blue, back.Blue));
    }
}
