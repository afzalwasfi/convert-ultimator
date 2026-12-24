using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using ConvertUltimator.Core.Converters.Documents.Layout;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Old;

/// <summary>A picture while it is read.</summary>
internal sealed class RtfPicture
{
    private const int Most = 200_000_000;
    private readonly MemoryStream _bytes = new();
    private string _kind = "";
    private int _half = -1;
    private int _wide;
    private int _high;
    private int _wideGoal;
    private int _highGoal;
    private int _scaleX = 100;
    private int _scaleY = 100;
    private int _left;
    private int _top;
    private int _right;
    private int _bottom;

    /// <summary>Settings of the shape it is, such as the words for people who can't see it.</summary>
    public RtfShape Shape { get; } = new();

    public void Word(string word, int number)
    {
        switch (word)
        {
            case "pngblip" or "jpegblip" or "emfblip" or "wmetafile" or "dibitmap" or "macpict" or "pmmetafile" or "wbitmap":
                _kind = word;
                break;
            case "picw":
                _wide = number;
                break;
            case "pich":
                _high = number;
                break;
            case "picwgoal":
                _wideGoal = number;
                break;
            case "pichgoal":
                _highGoal = number;
                break;
            case "picscalex":
                _scaleX = number;
                break;
            case "picscaley":
                _scaleY = number;
                break;
            case "piccropl":
                _left = number;
                break;
            case "piccropt":
                _top = number;
                break;
            case "piccropr":
                _right = number;
                break;
            case "piccropb":
                _bottom = number;
                break;
        }
    }

    public void Hex(ReadOnlySpan<byte> text)
    {
        foreach (var letter in text)
        {
            var value = letter switch
            {
                >= (byte)'0' and <= (byte)'9' => letter - '0',
                >= (byte)'a' and <= (byte)'f' => letter - 'a' + 10,
                >= (byte)'A' and <= (byte)'F' => letter - 'A' + 10,
                _ => -1,
            };
            if (value < 0)
            {
                continue;
            }

            if (_half < 0)
            {
                _half = value;
            }
            else
            {
                if (_bytes.Length < Most)
                {
                    _bytes.WriteByte((byte)((_half * 16) + value));
                }

                _half = -1;
            }
        }
    }

    public void Data(ReadOnlySpan<byte> data)
    {
        if (_bytes.Length + data.Length <= Most)
        {
            _bytes.Write(data);
        }
    }

    /// <summary>The picture itself, for something that has its own size.</summary>
    public byte[]? Bytes()
    {
        if (_bytes.Length < 8 || _kind is "wbitmap" or "macpict")
        {
            return null;
        }

        var bytes = _bytes.ToArray();
        return _kind == "dibitmap" ? OfficeArt.WithBmpHead(bytes) : bytes;
    }

    public PicturePiece? Build(string? link)
    {
        if (Bytes() is not { } bytes)
        {
            return null;
        }

        // Drawings give their own size in hundredths of a millimetre, pictures in dots.
        var isDrawing = _kind is "wmetafile" or "emfblip" or "pmmetafile";
        var one = isDrawing ? 1440 / 2540f : 15;
        double wide = _wideGoal > 0 ? _wideGoal : _wide * one;
        double high = _highGoal > 0 ? _highGoal : _high * one;
        if (wide <= 0 || high <= 0)
        {
            if (Drawing.Load(bytes) is not { } drawing)
            {
                return null;
            }

            (wide, high) = (drawing.Width * 20, drawing.Height * 20);
        }

        SKRect cut = default;
        if (wide > 0 && high > 0)
        {
            // What is cut off counts before the picture is made larger or smaller.
            cut = new SKRect(Part(_left, wide), Part(_top, high), Part(_right, wide), Part(_bottom, high));
            cut = cut.Left + cut.Right >= 1 || cut.Top + cut.Bottom >= 1 ? default : cut;
        }

        var width = (float)Math.Clamp(wide * (1 - cut.Left - cut.Right) * Scale(_scaleX) / 20, 0, 3168);
        var height = (float)Math.Clamp(high * (1 - cut.Top - cut.Bottom) * Scale(_scaleY) / 20, 0, 3168);
        return width > 0 && height > 0 ? new PicturePiece(bytes, width, height, Shape.Words(0x381) ?? "", cut, link, Shape.Turn) : null;
    }

    /// <summary>A line from side to side is written as a picture without any data.</summary>
    public FloatPiece? Rule(float room)
    {
        var own = Shape.Art.Settings;
        if (!OfficeArt.Flag(own, 0x3BF, 11, false))
        {
            return null;
        }

        var percent = own.GetValueOrDefault(0x393, 1000u);
        var width = own.GetValueOrDefault(0x396) is > 0 and < 31680 and var exact ? exact / 20f : room * (percent is > 0 and <= 1000 ? percent / 1000f : 1);
        var height = Math.Clamp(own.GetValueOrDefault(0x395, 30u), 5, 3000) / 20f;
        return OfficeArt.Float(Shape.Art, Math.Clamp(width, 1, 3168), height, _ => null, _ => []) with { InLine = true };
    }

    private static double Scale(int percent) => percent is > 0 and < 100_000 ? percent / 100.0 : 1;

    private static float Part(int cut, double whole) => (float)Math.Clamp(cut / whole, 0, 0.99);
}

/// <summary>A shape or text box while it is read. It keeps its settings under the numbers that old Word files use, so both are drawn the same way.</summary>
internal sealed class RtfShape
{
    /// <summary>The names that RTF gives to the settings of shapes.</summary>
    private static readonly Dictionary<string, int> Numbers = new()
    {
        ["rotation"] = 0x04, ["dxTextLeft"] = 0x81, ["dyTextTop"] = 0x82, ["dxTextRight"] = 0x83, ["dyTextBottom"] = 0x84, ["anchorText"] = 0x87,
        ["cropFromTop"] = 0x100, ["cropFromBottom"] = 0x101, ["cropFromLeft"] = 0x102, ["cropFromRight"] = 0x103,
        ["fillType"] = 0x180, ["fillColor"] = 0x181, ["fillOpacity"] = 0x182, ["fillBackColor"] = 0x183,
        ["lineColor"] = 0x1C0, ["lineWidth"] = 0x1CB, ["lineDashing"] = 0x1CE,
        ["dxWrapDistLeft"] = 0x384, ["dyWrapDistTop"] = 0x385, ["dxWrapDistRight"] = 0x386, ["dyWrapDistBottom"] = 0x387,
        ["posh"] = 0x38F, ["posrelh"] = 0x390, ["posv"] = 0x391, ["posrelv"] = 0x392,
        ["geoLeft"] = 0x140, ["geoTop"] = 0x141, ["geoRight"] = 0x142, ["geoBottom"] = 0x143, ["gtextSpacing"] = 0xC4,
        ["pctHR"] = 0x393, ["alignHR"] = 0x394, ["dxHeightHR"] = 0x395, ["dxWidthHR"] = 0x396,
        ["adjustValue"] = 0x147, ["adjust2Value"] = 0x148, ["adjust3Value"] = 0x149, ["adjust4Value"] = 0x14A, ["adjust5Value"] = 0x14B, ["adjust6Value"] = 0x14C, ["adjust7Value"] = 0x14D, ["adjust8Value"] = 0x14E,
    };

    /// <summary>A yes or no: the number of the setting and the bit in it.</summary>
    private static readonly Dictionary<string, (int Number, int Bit)> Flags = new()
    {
        ["fFitShapeToText"] = (0xBF, 1), ["gtextFBold"] = (0xFF, 5), ["gtextFItalic"] = (0xFF, 4), ["fGtext"] = (0xFF, 14), ["fFilled"] = (0x1BF, 4), ["fLine"] = (0x1FF, 3), ["fBehindDocument"] = (0x3BF, 5), ["fHidden"] = (0x3BF, 1), ["fHorizRule"] = (0x3BF, 11),
    };

    private int _left;
    private int _top;
    private int _right;
    private int _bottom;
    private int _wrap = 2;
    private int _across = 2;
    private int _down = 2;
    private bool _behind;
    private SKRectI _inside;
    private SKRectI _place;

    public ArtShape Art { get; } = new() { Type = 1 };

    public IReadOnlyList<FlowBlock> Blocks { get; set; } = [];

    public List<RtfShape> Parts { get; } = [];

    /// <summary>The shape behind every page.</summary>
    public bool IsPaper { get; init; }

    public float Turn => Art.Settings.TryGetValue(4, out var angle) ? (((int)angle / 65536f) % 360 + 360) % 360 : 0;

    public string? Words(int number) => Art.Long.TryGetValue(number, out var bytes) ? Encoding.Unicode.GetString(bytes) : null;

    public void Word(string word, int number)
    {
        switch (word)
        {
            case "shpleft":
                _left = number;
                break;
            case "shptop":
                _top = number;
                break;
            case "shpright":
                _right = number;
                break;
            case "shpbottom":
                _bottom = number;
                break;
            case "shpbxpage":
                _across = 1;
                break;
            case "shpbxmargin":
                _across = 0;
                break;
            case "shpbxcolumn":
                _across = 2;
                break;
            case "shpbypage":
                _down = 1;
                break;
            case "shpbymargin":
                _down = 0;
                break;
            case "shpbypara":
                _down = 2;
                break;
            case "shpwr":
                _wrap = number;
                break;
            case "shpfblwtxt":
                _behind = number != 0;
                break;
        }
    }

    public void Set(string name, string value)
    {
        value = value.Trim('\r', '\n');
        if (name is "gtextUNICODE" or "gtextFont" or "wzDescription")
        {
            Art.Long[name == "gtextUNICODE" ? 0xC0 : name == "gtextFont" ? 0xC5 : 0x381] = Encoding.Unicode.GetBytes(value);
            return;
        }

        if (name is "pVerticies" or "pSegmentInfo")
        {
            Art.Long[name == "pVerticies" ? 0x145 : 0x146] = List(value);
            return;
        }

        if (!long.TryParse(value.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var wide))
        {
            return;
        }

        var number = unchecked((int)wide);
        if (Numbers.TryGetValue(name, out var setting))
        {
            Art.Settings[setting] = unchecked((uint)number);
        }
        else if (Flags.TryGetValue(name, out var flag))
        {
            var bits = Art.Settings.GetValueOrDefault(flag.Number) & ~(1u << flag.Bit);
            Art.Settings[flag.Number] = bits | (0x10000u << flag.Bit) | (number != 0 ? 1u << flag.Bit : 0);
        }
        else
        {
            switch (name)
            {
                case "shapeType":
                    Art.Type = number;
                    break;
                case "fFlipH" or "fRelFlipH":
                    Art.FlipX = number != 0;
                    break;
                case "fFlipV" or "fRelFlipV":
                    Art.FlipY = number != 0;
                    break;
                case "groupLeft":
                    _inside.Left = number;
                    break;
                case "groupTop":
                    _inside.Top = number;
                    break;
                case "groupRight":
                    _inside.Right = number;
                    break;
                case "groupBottom":
                    _inside.Bottom = number;
                    break;
                case "relLeft":
                    _place.Left = number;
                    break;
                case "relTop":
                    _place.Top = number;
                    break;
                case "relRight":
                    _place.Right = number;
                    break;
                case "relBottom":
                    _place.Bottom = number;
                    break;
            }
        }
    }

    /// <summary>Lists are written as the size of each part, how many there are, and the parts: 8;2;(0,0);(5,7).</summary>
    private static byte[] List(string value)
    {
        var numbers = new List<int>();
        foreach (var part in value.Split([';', ',', '(', ')', ' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Take(200_000))
        {
            numbers.Add(long.TryParse(part, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) ? unchecked((int)number) : 0);
        }

        if (numbers.Count < 2 || numbers[0] is not (2 or 4 or 8))
        {
            return [];
        }

        var size = numbers[0];
        var perPart = size == 2 ? 1 : 2;
        var count = Math.Min(numbers.Count - 2, 0xFFFF * perPart) / perPart;
        var bytes = new byte[6 + (count * size)];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, (ushort)count);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(2), (ushort)count);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(4), (ushort)size);
        for (var i = 0; i < count * perPart; i++)
        {
            if (size == 8)
            {
                BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(6 + (i * 4)), numbers[i + 2]);
            }
            else
            {
                BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(6 + (i * 2)), unchecked((short)numbers[i + 2]));
            }
        }

        return bytes;
    }

    public void Picture(byte[]? bytes)
    {
        if (bytes is not null)
        {
            Art.Pictures.Add(bytes);
            Art.Settings[0x104] = (uint)Art.Pictures.Count;
        }
    }

    /// <summary>Null when there is nothing to see.</summary>
    public FloatPiece? Build()
    {
        var own = Art.Settings;
        if (OfficeArt.Flag(own, 0x3BF, 1, false))
        {
            return null;
        }

        var width = Math.Clamp((_right - (long)_left) / 20f, 0, 4000);
        var height = Math.Clamp((_bottom - (long)_top) / 20f, 0, 4000);
        var texts = new Dictionary<ArtShape, IReadOnlyList<FlowBlock>>();
        Collect(texts);
        var piece = OfficeArt.Float(Art, width, height, _ => null, s => texts.GetValueOrDefault(s, []));

        // Newer settings say it better: "in the middle of the page", for instance.
        Side? Aligned(int name) => own.GetValueOrDefault(name) switch
        {
            1 or 4 => Side.Left,
            2 => Side.Center,
            3 or 5 => Side.Right,
            _ => null,
        };
        var across = own.TryGetValue(0x390, out var a) && a < 3 ? (int)a : _across;
        var down = own.TryGetValue(0x392, out var d) && d < 3 ? (int)d : _down;
        return piece with
        {
            AcrossFrom = across switch
            {
                0 => Reference.Margin,
                1 => Reference.Page,
                _ => Reference.Column,
            },
            DownFrom = down switch
            {
                0 => Reference.Margin,
                1 => Reference.Page,
                _ => Reference.Paragraph,
            },
            X = _left / 20f,
            Y = _top / 20f,
            Across = Aligned(0x38F),
            Down = Aligned(0x391),
            Wrap = _wrap switch
            {
                1 => Wrap.Above,
                3 => Wrap.None,
                _ => Wrap.Around,
            },
            Behind = _wrap == 3 && (_behind || OfficeArt.Flag(own, 0x3BF, 5, false)),
            Away = new SKRect(Distance(own, 0x384, 114300), Distance(own, 0x385, 0), Distance(own, 0x386, 114300), Distance(own, 0x387, 0)),
        };
    }

    private void Collect(Dictionary<ArtShape, IReadOnlyList<FlowBlock>> texts)
    {
        texts[Art] = Blocks;
        Art.Inside = _inside;
        Art.Place = _place;
        foreach (var part in Parts)
        {
            part.Collect(texts);
            Art.Parts.Add(part.Art);
        }
    }

    private static float Distance(Dictionary<int, uint> own, int name, int usual) => Math.Clamp((int)own.GetValueOrDefault(name, (uint)usual) / 12700f, 0, 400);
}

/// <summary>The simpler boxes and lines of Word 6 and 95.</summary>
internal sealed class RtfOldShape
{
    private int _x;
    private int _y;
    private int _width;
    private int _height;
    private int _line = 15;
    private bool _noLine;
    private bool _noFill = true;
    private bool _behind;
    private string? _kind;
    private byte[] _lineColor = [0, 0, 0];
    private byte[] _fillColor = [255, 255, 255];
    private Reference _across = Reference.Column;
    private Reference _down = Reference.Paragraph;

    public IReadOnlyList<FlowBlock> Blocks { get; set; } = [];

    public void Word(string word, int number)
    {
        switch (word)
        {
            case "dobxpage":
                _across = Reference.Page;
                break;
            case "dobxmargin":
                _across = Reference.Margin;
                break;
            case "dobxcolumn":
                _across = Reference.Column;
                break;
            case "dobypage":
                _down = Reference.Page;
                break;
            case "dobymargin":
                _down = Reference.Margin;
                break;
            case "dobypara":
                _down = Reference.Paragraph;
                break;
            case "dptxbx" or "dprect":
                _kind = "";
                break;
            case "dpellipse":
                _kind = "ellipse";
                break;
            case "dpline":
                _kind = "line";
                break;
            case "dpx":
                _x = number;
                break;
            case "dpy":
                _y = number;
                break;
            case "dpxsize":
                _width = number;
                break;
            case "dpysize":
                _height = number;
                break;
            case "dplinew":
                _line = Math.Clamp(number, 1, 600);
                break;
            case "dplinehollow":
                _noLine = true;
                break;
            case "dpfillpat":
                _noFill = number == 0;
                break;
            case "dodhgt":
                _behind = number < 0;
                break;
            case "dplinecor":
                _lineColor[0] = (byte)number;
                break;
            case "dplinecog":
                _lineColor[1] = (byte)number;
                break;
            case "dplinecob":
                _lineColor[2] = (byte)number;
                break;
            case "dpfillbgcr":
                _fillColor[0] = (byte)number;
                break;
            case "dpfillbgcg":
                _fillColor[1] = (byte)number;
                break;
            case "dpfillbgcb":
                _fillColor[2] = (byte)number;
                break;
        }
    }

    public FloatPiece? Build() => _kind is null ? null : new FloatPiece(Math.Clamp(_width / 20f, 0, 4000), Math.Clamp(_height / 20f, 0, 4000))
    {
        X = _x / 20f,
        Y = _y / 20f,
        AcrossFrom = _across,
        DownFrom = _down,
        Wrap = Wrap.None,
        Behind = _behind,
        Preset = _kind.Length > 0 ? _kind : null,
        Line = _noLine ? null : new Edge(_line / 20f, new SKColor(_lineColor[0], _lineColor[1], _lineColor[2])),
        Fill = _noFill || _kind == "line" ? null : new SKColor(_fillColor[0], _fillColor[1], _fillColor[2]),
        Blocks = Blocks,
        Padding = new SKRect(3.6f, 3.6f, 3.6f, 3.6f),
    };
}
