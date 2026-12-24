using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using ConvertUltimator.Core.Converters.Documents.Layout;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Old;

/// <summary>A shape of the drawing layer, with its settings by number and what is grouped in it.</summary>
internal sealed class ArtShape
{
    public int Id { get; set; }

    public int Type { get; set; }

    public bool FlipX { get; set; }

    public bool FlipY { get; set; }

    /// <summary>Where it is in its group.</summary>
    public SKRectI Place { get; set; }

    /// <summary>The numbers that the places of its parts are given in.</summary>
    public SKRectI Inside { get; set; }

    public bool IsGroup { get; set; }

    public List<ArtShape> Parts { get; } = [];

    public Dictionary<int, uint> Settings { get; } = [];

    public Dictionary<int, byte[]> Long { get; } = [];

    /// <summary>Pictures that come with the shape instead of from the list of all pictures.</summary>
    public List<byte[]?> Pictures { get; } = [];
}

/// <summary>Reads the drawing layer that all old Office files share: records inside records.</summary>
internal static class OfficeArt
{
    private const int MostNested = 12;
    private const int MostPicture = 100_000_000;
    private const int Points = 12700;

    /// <summary>Goes through the records in some bytes.</summary>
    /// <param name="each">Gets the type, the number that comes with it, and what is inside.</param>
    public static void Records(ReadOnlySpan<byte> bytes, Action<int, int, (int At, int Length)> each)
    {
        for (long at = 0; at + 8 <= bytes.Length;)
        {
            var head = bytes[(int)at..];
            var length = (int)Math.Min(head.U32(4), (uint)(head.Length - 8));
            each(head.U16(2), head.U16(0) >> 4, ((int)at + 8, length));
            at += 8L + length;
        }
    }

    public static void Shapes(byte[] bytes, int at, int length, List<ArtShape> into, int depth = 0)
    {
        if (depth > MostNested)
        {
            return;
        }

        ArtShape? group = null;
        Records(bytes.AsSpan(at, length), (type, _, part) =>
        {
            if (type == 0xF004)
            {
                var shape = Shape(bytes, at + part.At, part.Length);
                if (group is null && depth > 0)
                {
                    // The first one in a group is the group itself.
                    group = shape;
                    group.IsGroup = true;
                    into.Add(group);
                }
                else
                {
                    (group?.Parts ?? into).Add(shape);
                }
            }
            else if (type is 0xF003 or 0xF002)
            {
                var target = group?.Parts ?? into;
                if (type == 0xF003 && depth == 0)
                {
                    // The outermost group is the page.
                    var page = new List<ArtShape>();
                    Shapes(bytes, at + part.At, part.Length, page, depth + 1);
                    target.AddRange(page.Count == 1 && page[0].IsGroup ? page[0].Parts : page);
                }
                else
                {
                    Shapes(bytes, at + part.At, part.Length, target, type == 0xF002 ? 0 : depth + 1);
                }
            }
        });
    }

    public static ArtShape Shape(byte[] bytes, int at, int length)
    {
        var shape = new ArtShape();
        Records(bytes.AsSpan(at, length), (type, number, part) =>
        {
            ReadOnlySpan<byte> own = bytes.AsSpan(at + part.At, part.Length);
            switch (type)
            {
                case 0xF00A:
                    shape.Type = number;
                    shape.Id = own.I32(0);
                    shape.FlipX = (own.U32(4) & 0x40) != 0;
                    shape.FlipY = (own.U32(4) & 0x80) != 0;
                    break;
                case 0xF009:
                    shape.Inside = new SKRectI(own.I32(0), own.I32(4), own.I32(8), own.I32(12));
                    break;
                case 0xF00F:
                    shape.Place = new SKRectI(own.I32(0), own.I32(4), own.I32(8), own.I32(12));
                    break;
                case 0xF00B or 0xF121 or 0xF122:
                    Settings(shape, own, number);
                    break;
            }
        });
        return shape;
    }

    private static void Settings(ArtShape shape, ReadOnlySpan<byte> own, int count)
    {
        var more = Math.Min(count * 6L, own.Length);
        for (var i = 0; i < count && (i + 1) * 6 <= own.Length; i++)
        {
            var name = own.U16(i * 6);
            var value = own.U32((i * 6) + 2);
            shape.Settings[name & 0x3FFF] = value;
            if ((name & 0x8000) != 0)
            {
                var part = own.Part(more, value);
                shape.Long[name & 0x3FFF] = part.Length <= MostPicture ? part.ToArray() : [];
                more += value;
            }
        }
    }

    /// <summary>One entry of the list of pictures, which either holds the picture or says where it is.</summary>
    public static byte[]? Entry(ReadOnlySpan<byte> entry, ReadOnlySpan<byte> elsewhere)
    {
        if (entry.Length < 36)
        {
            return null;
        }

        var inside = entry.Part(36 + entry[33], entry.Length);
        return inside.Length > 8 ? Picture(inside) : entry.U32(28) != uint.MaxValue ? Picture(elsewhere.Part(entry.U32(28), 8L + entry.U32(20))) : null;
    }

    /// <summary>The picture file in a record: with its head put back where Office leaves it out.</summary>
    public static byte[]? Picture(ReadOnlySpan<byte> record)
    {
        var type = record.U16(2);
        var number = record.U16(0) >> 4;
        var body = record.Part(8, record.U32(4));
        if (type is 0xF01A or 0xF01B or 0xF01C)
        {
            // An odd number means that a second mark of 16 bytes comes before.
            var at = (number & 1) != 0 ? 32 : 16;
            var head = body.Part(at, 34);
            var data = body.Part(at + 34, head.U32(28));
            if (head.Length < 34 || data.IsEmpty)
            {
                return null;
            }

            var whole = head[32] == 0 ? Unpack(data) : data.ToArray();
            return type == 0xF01C ? null : whole;
        }

        var skip = type switch
        {
            0xF01D or 0xF02A => number is 0x46B or 0x6E3 ? 33 : 17,
            0xF01E => number is 0x6E1 ? 33 : 17,
            0xF01F => number is 0x7A9 ? 33 : 17,
            0xF029 => number is 0x6E5 ? 33 : 17,
            _ => -1,
        };
        if (skip < 0 || body.Length <= skip)
        {
            return null;
        }

        var bytes = body[skip..].ToArray();
        return type == 0xF01F ? WithBmpHead(bytes) : bytes;
    }

    private static byte[]? Unpack(ReadOnlySpan<byte> data)
    {
        using var result = new MemoryStream();
        try
        {
            using var unpack = new ZLibStream(new MemoryStream(data.ToArray()), CompressionMode.Decompress);
            var buffer = new byte[81920];
            for (int read; (read = unpack.Read(buffer)) > 0;)
            {
                result.Write(buffer, 0, read);
                if (result.Length > MostPicture)
                {
                    return null;
                }
            }
        }
        catch (InvalidDataException)
        {
            // Whatever came out so far may still draw most of it.
        }

        return result.Length > 0 ? result.ToArray() : null;
    }

    public static byte[]? WithBmpHead(byte[] bytes)
    {
        ReadOnlySpan<byte> dib = bytes;
        var head = dib.U32(0);
        if (dib.Length < 16 || head is < 12 or > 1000)
        {
            return bytes.Length > 2 && bytes[0] == 'B' && bytes[1] == 'M' ? bytes : null;
        }

        var bits = head == 12 ? dib.U16(10) : dib.U16(14);
        long colors = head == 12 ? (bits <= 8 ? 1 << bits : 0) : dib.U32(32) is > 0 and <= 256 and var some ? some : bits <= 8 ? 1 << bits : 0;
        var masks = head == 40 && dib.U32(16) == 3 ? 12 : 0;
        var result = new byte[14 + bytes.Length];
        result[0] = (byte)'B';
        result[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(2), result.Length);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(10), (int)Math.Min(result.Length, 14 + head + masks + (colors * (head == 12 ? 3 : 4))));
        bytes.CopyTo(result, 14);
        return result;
    }

    private static readonly Dictionary<int, string> Presets = new()
    {
        [1] = "rect", [2] = "roundRect", [3] = "ellipse", [4] = "diamond", [5] = "triangle", [6] = "rtTriangle", [7] = "parallelogram", [8] = "trapezoid", [9] = "hexagon", [10] = "octagon",
        [11] = "plus", [12] = "star5", [13] = "rightArrow", [15] = "homePlate", [16] = "cube", [19] = "arc", [20] = "line", [21] = "plaque", [22] = "can", [23] = "donut", [32] = "straightConnector1",
        [33] = "bentConnector2", [34] = "bentConnector3", [35] = "bentConnector4", [36] = "bentConnector5", [37] = "curvedConnector2", [38] = "curvedConnector3", [39] = "curvedConnector4", [40] = "curvedConnector5",
        [41] = "callout1", [42] = "callout2", [43] = "callout3", [44] = "accentCallout1", [45] = "accentCallout2", [46] = "accentCallout3", [47] = "borderCallout1", [48] = "borderCallout2", [49] = "borderCallout3",
        [53] = "ribbon", [54] = "ribbon2", [55] = "chevron", [56] = "pentagon", [57] = "noSmoking", [58] = "star8", [59] = "star16", [60] = "star32", [61] = "wedgeRectCallout", [62] = "wedgeRoundRectCallout",
        [63] = "wedgeEllipseCallout", [64] = "wave", [65] = "foldedCorner", [66] = "leftArrow", [67] = "downArrow", [68] = "upArrow", [69] = "leftRightArrow", [70] = "upDownArrow", [71] = "irregularSeal1",
        [72] = "irregularSeal2", [73] = "lightningBolt", [74] = "heart", [76] = "quadArrow", [77] = "leftArrowCallout", [78] = "rightArrowCallout", [79] = "upArrowCallout", [80] = "downArrowCallout",
        [81] = "leftRightArrowCallout", [82] = "upDownArrowCallout", [83] = "quadArrowCallout", [84] = "bevel", [85] = "leftBracket", [86] = "rightBracket", [87] = "leftBrace", [88] = "rightBrace",
        [89] = "leftUpArrow", [90] = "bentUpArrow", [91] = "bentArrow", [92] = "star24", [93] = "stripedRightArrow", [94] = "notchedRightArrow", [95] = "blockArc", [96] = "smileyFace", [97] = "verticalScroll",
        [98] = "horizontalScroll", [99] = "circularArrow", [101] = "uturnArrow", [102] = "curvedRightArrow", [103] = "curvedLeftArrow", [104] = "curvedUpArrow", [105] = "curvedDownArrow", [106] = "cloudCallout",
        [107] = "ellipseRibbon", [108] = "ellipseRibbon2", [109] = "flowChartProcess", [110] = "flowChartDecision", [111] = "flowChartInputOutput", [112] = "flowChartPredefinedProcess",
        [113] = "flowChartInternalStorage", [114] = "flowChartDocument", [115] = "flowChartMultidocument", [116] = "flowChartTerminator", [117] = "flowChartPreparation", [118] = "flowChartManualInput",
        [119] = "flowChartManualOperation", [120] = "flowChartConnector", [121] = "flowChartPunchedCard", [122] = "flowChartPunchedTape", [123] = "flowChartSummingJunction", [124] = "flowChartOr",
        [125] = "flowChartCollate", [126] = "flowChartSort", [127] = "flowChartExtract", [128] = "flowChartMerge", [130] = "flowChartOnlineStorage", [131] = "flowChartMagneticTape", [132] = "flowChartMagneticDisk",
        [133] = "flowChartMagneticDrum", [134] = "flowChartDisplay", [135] = "flowChartDelay", [176] = "flowChartAlternateProcess", [177] = "flowChartOffpageConnector", [183] = "sun", [184] = "moon",
        [185] = "bracketPair", [186] = "bracePair", [187] = "star4", [188] = "doubleWave",
    };

    public static string? Preset(int type) => Presets.GetValueOrDefault(type);

    /// <param name="picture">Gives a picture by its number in the list of all pictures.</param>
    /// <param name="text">Gives the text of a shape.</param>
    public static FloatPiece Float(ArtShape shape, float width, float height, Func<int, byte[]?> picture, Func<ArtShape, IReadOnlyList<FlowBlock>> text, int depth = 0)
    {
        var own = shape.Settings;
        var isPicture = shape.Type == 75;
        var isLine = shape.Type is 20 or (>= 32 and <= 40);
        PicturePiece? image = null;
        if (own.TryGetValue(0x104, out var index) && index > 0)
        {
            var bytes = shape.Pictures.Count > 0 ? shape.Pictures.ElementAtOrDefault((int)Math.Min(index, 1000) - 1) ?? shape.Pictures[0] : picture((int)Math.Min(index, int.MaxValue));
            image = bytes is null ? null : new PicturePiece(bytes, width, height, Words(shape, 0x381) ?? "", Crop(own));
        }

        SKColor? fill = null;
        if (!isPicture && !isLine && !shape.IsGroup && Flag(own, 0x1BF, 4, true))
        {
            var color = Color(own.GetValueOrDefault(0x181, 0xFFFFFFu)) ?? SKColors.White;
            var kind = own.GetValueOrDefault(0x180);
            if (kind is >= 4 and <= 7 && own.TryGetValue(0x183, out var other) && Color(other) is { } second)
            {
                // The middle of the two colours is closest to what a gradient looks like.
                color = DocValues.Mix(color, second, 500);
            }

            var see = own.GetValueOrDefault(0x182, 0x10000u);
            fill = see >= 0x10000 ? color : color.WithAlpha((byte)(see * 255 / 0x10000));
            if (kind is 2 or 3 && image is null && own.TryGetValue(0x186, out var filler) && filler > 0 && picture((int)Math.Min(filler, int.MaxValue)) is { } bytes)
            {
                image = new PicturePiece(bytes, width, height);
            }
        }

        Edge? line = null;
        if (!shape.IsGroup && Flag(own, 0x1FF, 3, !isPicture))
        {
            line = new Edge(Math.Clamp(own.GetValueOrDefault(0x1CB, 9525u) / (float)Points, 0.25f, 100), Color(own.GetValueOrDefault(0x1C0)) ?? SKColors.Black, own.GetValueOrDefault(0x1CE) switch
            {
                0 => EdgeKind.Solid,
                1 or 2 or 5 => EdgeKind.Dotted,
                _ => EdgeKind.Dashed,
            });
        }

        var blocks = text(shape);
        if (blocks.Count == 0 && Words(shape, 0xC0) is { Length: > 0 } art)
        {
            blocks = [Fancy(shape, art, width, height, fill)];
            (fill, line) = (null, null);
        }

        List<FloatPiece> parts = [];
        if (shape.IsGroup && depth < MostNested)
        {
            var (across, down) = (Math.Max(1, shape.Inside.Width), Math.Max(1, shape.Inside.Height));
            foreach (var part in shape.Parts)
            {
                var place = part.Place;
                var one = Float(part, Math.Abs(place.Width) * width / across, Math.Abs(place.Height) * height / down, picture, text, depth + 1);
                parts.Add(one with
                {
                    X = (Math.Min(place.Left, place.Right) - shape.Inside.Left) * width / across,
                    Y = (Math.Min(place.Top, place.Bottom) - shape.Inside.Top) * height / down,
                });
            }
        }

        var turn = own.TryGetValue(4, out var angle) ? (((int)angle / 65536f) % 360 + 360) % 360 : 0;
        return new FloatPiece(width, height)
        {
            Picture = image,
            Fill = fill,
            Line = line,
            Preset = isPicture || shape.IsGroup || shape.Type is 0 or 1 or 202 ? null : Preset(shape.Type) ?? "rect",
            FlipX = shape.FlipX,
            FlipY = shape.FlipY,
            Turn = turn,
            Blocks = blocks,
            Parts = parts,
            Padding = new SKRect(
                Room(own, 0x81, 91440),
                Room(own, 0x82, 45720),
                Room(own, 0x83, 91440),
                Room(own, 0x84, 45720)),
            TextAt = own.GetValueOrDefault(0x87) switch
            {
                1 or 4 => Side.Center,
                2 or 5 => Side.Right,
                _ => Side.Left,
            },
            Grows = blocks.Count > 0 && Flag(own, 0xBF, 1, false),
        };
    }

    private static float Room(Dictionary<int, uint> own, int name, int usual) => Math.Clamp((int)own.GetValueOrDefault(name, (uint)usual) / (float)Points, 0, 500);

    /// <summary>A yes or no lives in one bit, and another bit 16 higher says whether it counts.</summary>
    public static bool Flag(Dictionary<int, uint> own, int name, int bit, bool usual) =>
        own.TryGetValue(name, out var value) && (value & (0x10000u << bit)) != 0 ? (value & (1u << bit)) != 0 : usual;

    public static SKRect Crop(Dictionary<int, uint> own)
    {
        float One(int name) => Math.Clamp((int)own.GetValueOrDefault(name) / 65536f, 0, 0.99f);
        var crop = new SKRect(One(0x102), One(0x100), One(0x103), One(0x101));
        return crop.Left + crop.Right >= 1 || crop.Top + crop.Bottom >= 1 ? default : crop;
    }

    /// <summary>Null for colours that depend on something else, such as the colours of the system.</summary>
    public static SKColor? Color(uint value) => (value >> 24) is 0 or 2 or 4
        ? new SKColor((byte)value, (byte)(value >> 8), (byte)(value >> 16))
        : (value >> 24) == 0x10 ? ((value & 0xFF) switch
        {
            5 or 0x14 or 0x18 => SKColors.White,
            8 or 6 or 7 or 0x12 => SKColors.Black,
            0xF or 4 or 0x16 => new SKColor(0xF0, 0xF0, 0xF0),
            0x10 or 0x15 => new SKColor(0xA0, 0xA0, 0xA0),
            0xD => new SKColor(0x33, 0x99, 0xFF),
            _ => null,
        })
        : null;

    private static string? Words(ArtShape shape, int name) => shape.Long.TryGetValue(name, out var bytes) ? Encoding.Unicode.GetString(bytes).TrimEnd('\0') : null;

    /// <summary>WordArt: letters as big as their box.</summary>
    private static FlowParagraph Fancy(ArtShape shape, string text, float width, float height, SKColor? color)
    {
        var lines = text.Split(['\r', '\n', '\v'], StringSplitOptions.RemoveEmptyEntries);
        var look = new Look
        {
            Font = Words(shape, 0xC5) ?? "Arial Black",
            Size = 100,
            Color = color ?? SKColors.Black,
            Bold = Flag(shape.Settings, 0xFF, 5, false),
            Italic = Flag(shape.Settings, 0xFF, 4, false),
        };
        var widest = lines.Select(l => new SetText([new TextPiece(l, look)], Setting.Default, look).Widths().Most).DefaultIfEmpty(0).Max();
        look = look with { Size = Math.Clamp(Math.Min(widest > 0 ? 97 * width / widest : 36, height / Math.Max(1, lines.Length) / 1.25f), 4, 400) };
        var pieces = new List<Piece>();
        foreach (var line in lines)
        {
            if (pieces.Count > 0)
            {
                pieces.Add(new LinePiece(look));
            }

            pieces.Add(new TextPiece(line, look));
        }

        return new FlowParagraph(pieces) { End = look, Setting = new Setting { Side = Side.Center } };
    }
}
