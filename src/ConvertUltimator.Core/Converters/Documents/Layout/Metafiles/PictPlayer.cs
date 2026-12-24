using System.Buffers.Binary;
using System.Numerics;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Layout;

/// <summary>Plays the drawings of old Macs (PICT), as Apple describes them in "Imaging With QuickDraw". Office files made on a Mac are full of them.</summary>
internal static class PictPlayer
{
    /// <param name="Start">Where the version stands. Files have 512 empty bytes first, pictures inside documents have none.</param>
    /// <param name="Space">What the box is in the numbers of the orders. Newer pictures can be finer than their size says.</param>
    public sealed record Head(int Start, SKRect Box, SKRect Space, bool IsWide);

    public static Head? Read(byte[] bytes)
    {
        foreach (var start in new[] { 0, 512 })
        {
            if (bytes.Length < start + 14)
            {
                return null;
            }

            var view = new Big(bytes.AsSpan(start));
            var box = view.Box(2);
            var wide = view.U32(10) == 0x001102FF;
            if (box.Width > 0 && box.Height > 0 && (wide || view.U16(10) == 0x1101))
            {
                var space = box;
                if (wide && view.Bytes.Length >= 40 && view.U16(14) == 0x0C00 && view.U16(16) == 0xFFFE && view.Box(28) is { Width: > 0, Height: > 0 } fine)
                {
                    space = fine;
                }

                return new Head(start + (wide ? 14 : 12), box, space, wide);
            }
        }

        return null;
    }

    public static void Play(byte[] bytes, Head head, Ink ink, SKRect area, SKPath? edge)
    {
        try
        {
            new Player(bytes, head, ink, area, edge).Play();
        }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or OverflowException or InvalidDataException or TooMuchInkException)
        {
            // Without the length of each order nothing after a damaged one can be found.
        }
    }

    /// <summary>Macs write the larger half of a number first.</summary>
    private readonly ref struct Big(ReadOnlySpan<byte> bytes)
    {
        public ReadOnlySpan<byte> Bytes { get; } = bytes;

        public byte U8(int at) => Bytes.Slice(at, 1)[0];

        public short I16(int at) => BinaryPrimitives.ReadInt16BigEndian(Bytes.Slice(at, 2));

        public ushort U16(int at) => BinaryPrimitives.ReadUInt16BigEndian(Bytes.Slice(at, 2));

        public uint U32(int at) => BinaryPrimitives.ReadUInt32BigEndian(Bytes.Slice(at, 4));

        /// <summary>Points and boxes have their vertical part first.</summary>
        public SKPoint Point(int at) => new(I16(at + 2), I16(at));

        public SKRect Box(int at) => new(I16(at + 2), I16(at), I16(at + 6), I16(at + 4));

        public SKColor Color(int at) => new((byte)(U16(at) >> 8), (byte)(U16(at + 2) >> 8), (byte)(U16(at + 4) >> 8));
    }

    private sealed class Player
    {
        private readonly byte[] _bytes;
        private readonly Head _head;
        private readonly Ink _ink;
        private readonly SKPath? _edge;
        private readonly Dictionary<int, string> _fonts = [];
        private SKMatrix _paper;
        private int _at;
        private SKPoint _pen;
        private SKPoint _penSize = new(1, 1);
        private SKPoint _text;
        private SKPoint _oval;
        private ulong _penPattern = ulong.MaxValue;
        private ulong _fillPattern = ulong.MaxValue;
        private ulong _backPattern;
        private SKColor? _penColor;
        private SKColor? _fillColor;
        private SKColor? _backColor;
        private SKColor _fore = SKColors.Black;
        private SKColor _back = SKColors.White;
        private int _penMode = 8;
        private int _font;
        private int _face;
        private float _size = 12;
        private float _stretch = 1;
        private float _turn;
        private SKPoint _middle;
        private SKRect _rect;
        private SKRect _round;
        private SKRect _ellipse;
        private SKRect _bow;
        private SKPath? _polygon;
        private SKPath? _region;

        public Player(byte[] bytes, Head head, Ink ink, SKRect area, SKPath? edge)
        {
            (_bytes, _head, _ink, _edge, _at) = (bytes, head, ink, edge, head.Start);
            _paper = SKMatrix.CreateTranslation(-head.Space.Left, -head.Space.Top).PostConcat(SKMatrix.CreateScale(area.Width / head.Space.Width, area.Height / head.Space.Height)).PostConcat(SKMatrix.CreateTranslation(area.Left, area.Top));
            ink.Clip = edge;
        }

        private Big Here => new(_bytes.AsSpan(_at));

        private float Scale => MathF.Sqrt(Math.Abs(_paper.ScaleX * _paper.ScaleY));

        public void Play()
        {
            while (_at + 1 < _bytes.Length)
            {
                int order;
                if (_head.IsWide)
                {
                    _at += (_at - _head.Start) & 1;
                    order = Here.U16(0);
                    _at += 2;
                }
                else
                {
                    order = Here.U8(0);
                    _at++;
                }

                if (order == 0xFF)
                {
                    return;
                }

                _ink.Spend(5);
                var length = Do(order);
                _at = checked(_at + length);
            }
        }

        /// <returns>How many bytes the order has.</returns>
        private int Do(int order)
        {
            var v = Here;
            switch (order)
            {
                case 0x01:
                    var length = v.U16(0);
                    var region = length <= 10 ? Path(p => p.AddRect(Here.Box(2))) : Region(v.Bytes[..length]);
                    _ink.Clip = _edge is null ? region : _edge.Op(region, SKPathOp.Intersect) ?? _edge;
                    return length;
                case 0x02:
                    (_backPattern, _backColor) = (Pattern(v, 0), null);
                    return 8;
                case 0x03:
                    _font = v.U16(0);
                    return 2;
                case 0x04:
                    _face = v.U8(0);
                    return 1;
                case 0x07:
                    _penSize = v.Point(0);
                    return 4;
                case 0x08:
                    _penMode = v.U16(0);
                    return 2;
                case 0x09:
                    (_penPattern, _penColor) = (Pattern(v, 0), null);
                    return 8;
                case 0x0A:
                    (_fillPattern, _fillColor) = (Pattern(v, 0), null);
                    return 8;
                case 0x0B:
                    _oval = v.Point(0);
                    return 4;
                case 0x0C:
                    _paper = SKMatrix.CreateTranslation(-v.I16(0), -v.I16(2)).PostConcat(_paper);
                    return 4;
                case 0x0D:
                    _size = Math.Clamp((int)v.U16(0), 1, 2000);
                    return 2;
                case 0x0E:
                    _fore = Old(v.U32(0));
                    return 4;
                case 0x0F:
                    _back = Old(v.U32(0));
                    return 4;
                case 0x10:
                    // How much wider the letters are than high.
                    float up = v.I16(0) / (float)Math.Max((short)1, v.I16(4)), across = v.I16(2) / (float)Math.Max((short)1, v.I16(6));
                    _stretch = up > 0 && across > 0 ? Math.Clamp(across / up, 0.2f, 5) : 1;
                    return 8;
                case 0x12:
                    return Dots(out _backPattern, out _backColor);
                case 0x13:
                    return Dots(out _penPattern, out _penColor);
                case 0x14:
                    return Dots(out _fillPattern, out _fillColor);
                case 0x1A:
                    _fore = v.Color(0);
                    return 6;
                case 0x1B:
                    _back = v.Color(0);
                    return 6;
                case 0x20:
                    _pen = v.Point(0);
                    Line(v.Point(4));
                    return 8;
                case 0x21:
                    Line(v.Point(0));
                    return 4;
                case 0x22:
                    _pen = v.Point(0);
                    Line(_pen + new SKPoint((sbyte)v.U8(4), (sbyte)v.U8(5)));
                    return 6;
                case 0x23:
                    Line(_pen + new SKPoint((sbyte)v.U8(0), (sbyte)v.U8(1)));
                    return 2;
                case 0x28:
                    _text = v.Point(0);
                    return 4 + Text(v, 4);
                case 0x29:
                    _text.X += v.U8(0);
                    return 1 + Text(v, 1);
                case 0x2A:
                    _text.Y += v.U8(0);
                    return 1 + Text(v, 1);
                case 0x2B:
                    _text += new SKPoint(v.U8(0), v.U8(1));
                    return 2 + Text(v, 2);
                case 0x2C:
                    var many = v.U16(0);
                    if (many >= 3 && _fonts.Count < 10_000)
                    {
                        _fonts[v.U16(2)] = CodePages.Get(10000).GetString(v.Bytes.Slice(5, Math.Min(v.U8(4), many - 3)));
                    }

                    return 2 + many;
                case >= 0x30 and <= 0x34:
                    _rect = v.Box(0);
                    Paint(order & 7, Path(p => p.AddRect(_rect)));
                    return 8;
                case >= 0x38 and <= 0x3C:
                    Paint(order & 7, Path(p => p.AddRect(_rect)));
                    return 0;
                case >= 0x40 and <= 0x44:
                    _round = v.Box(0);
                    Paint(order & 7, Path(p => p.AddRoundRect(_round, _oval.X / 2, _oval.Y / 2)));
                    return 8;
                case >= 0x48 and <= 0x4C:
                    Paint(order & 7, Path(p => p.AddRoundRect(_round, _oval.X / 2, _oval.Y / 2)));
                    return 0;
                case >= 0x50 and <= 0x54:
                    _ellipse = v.Box(0);
                    Paint(order & 7, Path(p => p.AddOval(_ellipse)));
                    return 8;
                case >= 0x58 and <= 0x5C:
                    Paint(order & 7, Path(p => p.AddOval(_ellipse)));
                    return 0;
                case >= 0x60 and <= 0x64:
                    _bow = v.Box(0);
                    Bow(order & 7, v.I16(8), v.I16(10));
                    return 12;
                case >= 0x68 and <= 0x6C:
                    Bow(order & 7, v.I16(0), v.I16(2));
                    return 4;
                case >= 0x70 and <= 0x74:
                    _polygon = Polygon(v);
                    Paint(order & 7, _polygon);
                    return Math.Max(2, (int)v.U16(0));
                case >= 0x78 and <= 0x7C when _polygon is not null:
                    Paint(order & 7, _polygon);
                    return 0;
                case >= 0x80 and <= 0x84:
                    _region = Region(v.Bytes[..v.U16(0)]);
                    Paint(order & 7, _region);
                    return Math.Max(2, (int)v.U16(0));
                case >= 0x88 and <= 0x8C when _region is not null:
                    Paint(order & 7, _region);
                    return 0;
                case 0x90 or 0x91 or 0x98 or 0x99 or 0x9A or 0x9B:
                    return Picture(order);
                case 0xA0:
                    // 151 ends turned text.
                    _turn = v.U16(0) == 151 ? 0 : _turn;
                    return 2;
                case 0xA1:
                    Comment(v.U16(0), v.Bytes.Slice(4, v.U16(2)));
                    return 4 + v.U16(2);
                case 0x8200:
                    Photo(v.Bytes.Slice(4, (int)Math.Min(v.U32(0), int.MaxValue)));
                    return checked((int)v.U32(0) + 4);
                default:
                    return Length(order, v);
            }
        }

        private static int Length(int order, Big v) => order switch
        {
            0x04 or 0x11 => 1,
            0x05 or 0x08 or 0x15 or 0x16 => 2,
            0x06 => 4,
            0x1D or 0x1F => 6,
            >= 0x24 and <= 0x2F => 2 + v.U16(0),
            >= 0x35 and <= 0x37 or >= 0x45 and <= 0x47 or >= 0x55 and <= 0x57 => 8,
            >= 0x65 and <= 0x67 => 12,
            >= 0x6D and <= 0x6F => 4,
            >= 0x75 and <= 0x77 or >= 0x85 and <= 0x87 or >= 0x92 and <= 0x97 or >= 0x9C and <= 0x9F or >= 0xA2 and <= 0xAF => 2 + v.U16(0),
            >= 0xD0 and <= 0xFE => checked((int)v.U32(0) + 4),
            0x0C00 => 24,
            >= 0x0100 and <= 0x7FFF => (order >> 8) * 2,
            >= 0x8100 => checked((int)v.U32(0) + 4),
            _ => 0,
        };

        private static ulong Pattern(Big v, int at) => ((ulong)v.U32(at) << 32) | v.U32(at + 4);

        private static SKColor Old(uint number) => number switch
        {
            30 => SKColors.White,
            205 => new SKColor(0xDD, 0x08, 0x06),
            341 => new SKColor(0x00, 0x80, 0x11),
            409 => new SKColor(0x00, 0x00, 0xD4),
            273 => new SKColor(0x02, 0xAB, 0xEA),
            137 => new SKColor(0xF2, 0x08, 0x84),
            69 => new SKColor(0xFC, 0xF3, 0x05),
            _ => SKColors.Black,
        };

        private SKPath Path(Action<SKPathBuilder> add) => Paths.Make(add, _paper);

        /// <summary>A pattern of 8 by 8 dots in the two colours looks like the shade in between.</summary>
        private SKColor Shade(ulong pattern, SKColor? own)
        {
            if (own is { } color)
            {
                return color;
            }

            var part = BitOperations.PopCount(pattern) / 64f;
            byte Mix(byte a, byte b) => (byte)((a * part) + (b * (1 - part)));
            return new SKColor(Mix(_fore.Red, _back.Red), Mix(_fore.Green, _back.Green), Mix(_fore.Blue, _back.Blue));
        }

        private void Line(SKPoint to)
        {
            // The pen hangs below and to the right of its place.
            var half = new SKPoint(_penSize.X / 2, _penSize.Y / 2);
            var (from, end) = (_pen + half, to + half);
            _pen = to;
            if (_penSize.X <= 0 || _penSize.Y <= 0 || IsHidden)
            {
                return;
            }

            _ink.Line(Path(p =>
            {
                p.MoveTo(from);
                p.LineTo(end);
            }), Pen());
        }

        /// <summary>A pen that only adds black can't be seen with an empty pattern.</summary>
        private bool IsHidden => _penPattern == 0 && _penColor is null && (_penMode & 7) is 1 or 2 or 3;

        private Stroke Pen()
        {
            var width = Math.Max(0.1f, Math.Max(_penSize.X, _penSize.Y) * Scale);
            return new Stroke(width, Shade(_penPattern, _penColor), null, SKStrokeCap.Square);
        }

        /// <param name="how">0 for the outline, 1 filled with the pen, 2 wiped, 3 inverted, 4 filled with the pattern for filling.</param>
        private void Paint(int how, SKPath path)
        {
            switch (how)
            {
                case 0 when _penSize.X > 0 && _penSize.Y > 0 && !IsHidden:
                    // The line is inside the shape.
                    var pen = Pen();
                    var box = path.Bounds;
                    var (w, h) = (Math.Max(0.01f, box.Width - pen.Width), Math.Max(0.01f, box.Height - pen.Width));
                    var inside = box.Width > 0 && box.Height > 0
                        ? path.Moved(SKMatrix.CreateTranslation(-box.MidX, -box.MidY).PostConcat(SKMatrix.CreateScale(w / box.Width, h / box.Height)).PostConcat(SKMatrix.CreateTranslation(box.MidX, box.MidY)))
                        : path;
                    _ink.Line(inside, pen);
                    break;
                case 1 when !IsHidden:
                    _ink.Fill(path, new Filling(Shade(_penPattern, _penColor)));
                    break;
                case 2:
                    _ink.Fill(path, new Filling(Shade(_backPattern, _backColor)));
                    break;
                case 3:
                    _ink.Fill(path, new Filling(SKColors.White, null, SKBlendMode.Difference));
                    break;
                case 4:
                    _ink.Fill(path, new Filling(Shade(_fillPattern, _fillColor)));
                    break;
            }
        }

        /// <summary>Angles start at the top and go clockwise.</summary>
        private void Bow(int how, int start, int sweep) => Paint(how, Path(p =>
        {
            if (how == 0)
            {
                p.AddArc(_bow, start - 90, sweep);
                return;
            }

            p.MoveTo(_bow.MidX, _bow.MidY);
            p.ArcTo(_bow, start - 90, sweep, false);
            p.Close();
        }));

        private SKPath Polygon(Big v)
        {
            var count = (v.U16(0) - 10) / 4;
            var points = new SKPoint[Math.Max(0, count)];
            for (var i = 0; i < points.Length; i++)
            {
                points[i] = v.Point(10 + (i * 4));
            }

            _ink.Spend(points.Length);
            return Path(p =>
            {
                for (var i = 0; i < points.Length; i++)
                {
                    if (i == 0)
                    {
                        p.MoveTo(points[i]);
                    }
                    else
                    {
                        p.LineTo(points[i]);
                    }
                }
            });
        }

        /// <summary>A region lists for some rows where its inside starts and ends; the rows between are like the one before.</summary>
        private SKPath Region(ReadOnlySpan<byte> bytes)
        {
            var v = new Big(bytes);
            var boxes = new List<SKRect>();
            if (bytes.Length <= 10)
            {
                var box = v.Box(2);
                return Path(p => p.AddRect(box));
            }

            var edges = new SortedSet<int>();
            var last = 0;
            for (var at = 10; at + 2 <= bytes.Length;)
            {
                int row = v.I16(at);
                at += 2;
                if (row == 0x7FFF)
                {
                    break;
                }

                var pairs = edges.ToArray();
                _ink.Spend(pairs.Length + 1);
                for (var i = 0; i + 1 < pairs.Length; i += 2)
                {
                    boxes.Add(new SKRect(pairs[i], last, pairs[i + 1], row));
                }

                last = row;
                for (; v.I16(at) != 0x7FFF; at += 2)
                {
                    // An edge that is named again ends there.
                    int x = v.I16(at);
                    if (!edges.Add(x))
                    {
                        edges.Remove(x);
                    }
                }

                at += 2;
            }

            return Path(p =>
            {
                foreach (var box in boxes)
                {
                    p.AddRect(box);
                }
            }).Filled(SKPathFillType.Winding);
        }

        private int Text(Big v, int at)
        {
            var count = v.U8(at);
            var text = CodePages.Get(10000).GetString(v.Bytes.Slice(at + 1, count));
            var name = _fonts.TryGetValue(_font, out var own) ? own : _font switch { 0 => "Arial", 2 or 20 => "Times New Roman", 4 or 22 => "Courier New", 3 or 21 => "Arial", 23 => "Symbol", _ => "Arial" };
            name = name is "Helvetica" or "Geneva" or "Chicago" ? "Arial" : name is "Times" or "New York" ? "Times New Roman" : name is "Courier" or "Monaco" ? "Courier New" : name;
            var signs = SymbolFonts.Is(name);
            if (signs)
            {
                text = CodePages.Get(1252).GetString(v.Bytes.Slice(at + 1, count));
            }

            var place = _paper.MapPoint(_text);
            var size = _size * Math.Abs(_paper.ScaleY);
            if (string.IsNullOrWhiteSpace(text) || !(size is > 0.01f and < 5000))
            {
                return 1 + count;
            }

            var look = new LetterLook(name, size, _fore, (_face & 1) != 0, (_face & 2) != 0, (_face & 4) != 0, false, _stretch * Math.Abs(_paper.ScaleX / _paper.ScaleY), signs);
            var letters = new Letters(text, look);
            _ink.Ready((text.Length * 10) + 50);
            if (_turn != 0)
            {
                var middle = _paper.MapPoint(_text + _middle);
                _ink.Page.Save(SKMatrix.CreateRotationDegrees(_turn, middle.X, middle.Y));
            }

            letters.Draw(_ink.Page, place.X, place.Y);
            if (_turn != 0)
            {
                _ink.Page.Restore();
            }

            return 1 + count;
        }

        private void Comment(int kind, ReadOnlySpan<byte> bytes)
        {
            var v = new Big(bytes);
            if (kind == 150 && bytes.Length >= 4)
            {
                // Text that is turned, in degrees clockwise.
                _turn = v.I16(2) % 360;
                _middle = default;
            }
            else if (kind == 154 && bytes.Length >= 8)
            {
                _middle = new SKPoint((int)v.U32(4) / 65536f, (int)v.U32(0) / 65536f);
            }
        }

        /// <summary>A pattern in colours. Its average is used, like for the others.</summary>
        private int Dots(out ulong pattern, out SKColor? color)
        {
            var v = Here;
            pattern = Pattern(v, 2);
            color = null;
            if (v.U16(0) == 2)
            {
                color = v.Color(10);
                return 16;
            }

            var at = 10;
            var picture = Map(ref at, false, null, out _, out _, out _);
            if (picture is { Dots.Length: > 0 })
            {
                long r = 0, g = 0, b = 0;
                foreach (var dot in picture.Dots)
                {
                    r += (dot >> 16) & 255;
                    g += (dot >> 8) & 255;
                    b += dot & 255;
                }

                var count = picture.Dots.Length;
                color = new SKColor((byte)(r / count), (byte)(g / count), (byte)(b / count));
            }

            return at;
        }

        private int Picture(int order)
        {
            var at = 0;
            var picture = Map(ref at, true, order, out var from, out var to, out var mode);
            if (picture is null || to.Width <= 0 || to.Height <= 0 || from.Width <= 0 || from.Height <= 0)
            {
                return at;
            }

            // Only the dark dots of a two-colour picture are drawn in this mode, and it is what most programs use for text.
            if ((mode & 7) == 1 || mode == 36)
            {
                picture = picture.Map(d => (d & 0xFFFFFF) == 0xFFFFFF ? 0 : d | 0xFF000000, true);
            }

            var place = SKMatrix.CreateTranslation(-from.Left, -from.Top).PostConcat(SKMatrix.CreateScale(to.Width / from.Width, to.Height / from.Height)).PostConcat(SKMatrix.CreateTranslation(to.Left, to.Top)).PostConcat(_paper);
            var clip = _ink.Clip;
            var box = Path(p => p.AddRect(to));
            _ink.Clip = clip is null ? box : clip.Op(box, SKPathOp.Intersect) ?? clip;
            _ink.Picture(picture, place);
            _ink.Clip = clip;
            return at;
        }

        /// <param name="order">Which order it belongs to, or null for a pattern, which has only the dots.</param>
        private Raster? Map(ref int at, bool isPicture, int? order, out SKRect from, out SKRect to, out int mode)
        {
            var v = Here;
            (from, to, mode) = (default, default, 0);
            var direct = order is 0x9A or 0x9B;
            at += direct ? 4 : 0;
            var row = v.U16(at);
            var isMap = !isPicture || direct || (row & 0x8000) != 0;
            row &= 0x3FFF;
            var bounds = v.Box(at + 2);
            at += 10;
            int packing = 0, depth = 1, parts = 1;
            uint[] colors = [Whole(_back), Whole(_fore)];
            if (isMap)
            {
                (packing, depth, parts) = (v.U16(at + 2), v.U16(at + 18), v.U16(at + 20));
                at += 36;
                if (!direct)
                {
                    colors = new uint[256];
                    Array.Fill(colors, 0xFF000000);
                    var (flags, last) = (v.U16(at + 4), v.U16(at + 6));
                    at += 8;
                    for (var i = 0; i <= last; i++, at += 8)
                    {
                        colors[((flags & 0x8000) != 0 ? i : v.U16(at)) & 255] = Whole(v.Color(at + 2));
                    }
                }
            }

            if (isPicture)
            {
                (from, to, mode) = (v.Box(at), v.Box(at + 8), v.U16(at + 16));
                from.Offset(-bounds.Left, -bounds.Top);
                at += 18;
                at += order is 0x91 or 0x99 or 0x9B ? Math.Max((ushort)2, v.U16(at)) : 0;
            }

            var (width, height) = ((int)bounds.Width, (int)bounds.Height);
            var dots = new uint[Raster.Size(width, height)];
            _ink.Spend(dots.Length / 50);
            var packed = row >= 8 && packing != 1 && order is not (0x90 or 0x91);
            var line = new byte[Math.Max(row, (width * (direct ? 4 : 1)) + 8)];
            for (var y = 0; y < height; y++)
            {
                ReadOnlySpan<byte> data;
                if (packed && packing == 2)
                {
                    data = v.Bytes.Slice(at, width * 3);
                    at += width * 3;
                }
                else if (packed)
                {
                    var length = row > 250 ? v.U16(at) : v.U8(at);
                    at += row > 250 ? 2 : 1;
                    Unpack(v.Bytes.Slice(at, length), line, depth == 16);
                    at += length;
                    data = line;
                }
                else
                {
                    data = v.Bytes.Slice(at, row);
                    at += row;
                }

                var target = dots.AsSpan(y * width, width);
                for (var x = 0; x < width; x++)
                {
                    target[x] = depth switch
                    {
                        16 => Small(BinaryPrimitives.ReadUInt16BigEndian(data[(x * 2)..])),
                        32 when !packed => 0xFF000000 | (BinaryPrimitives.ReadUInt32BigEndian(data[(x * 4)..]) & 0xFFFFFF),
                        32 when packing == 2 => 0xFF000000 | ((uint)data[x * 3] << 16) | ((uint)data[(x * 3) + 1] << 8) | data[(x * 3) + 2],

                        // Each row has all of its reds first, then the greens and the blues.
                        32 => 0xFF000000 | ((uint)data[x + ((parts - 3) * width)] << 16) | ((uint)data[x + ((parts - 2) * width)] << 8) | data[x + ((parts - 1) * width)],
                        1 or 2 or 4 or 8 => colors[(data[x * depth / 8] >> (8 - depth - (x * depth % 8))) & ((1 << depth) - 1)],
                        _ => throw new InvalidDataException(),
                    };
                }
            }

            return new Raster(width, height, dots, false, depth == 1);
        }

        private static uint Whole(SKColor color) => 0xFF000000 | ((uint)color.Red << 16) | ((uint)color.Green << 8) | color.Blue;

        private static uint Small(int dot)
        {
            static uint Wide(int part) => (uint)((part & 31) * 255 / 31);
            return 0xFF000000 | (Wide(dot >> 10) << 16) | (Wide(dot >> 5) << 8) | Wide(dot);
        }

        /// <summary>Runs of the same byte, or of the same two, are stored once.</summary>
        private static void Unpack(ReadOnlySpan<byte> packed, Span<byte> line, bool pairs)
        {
            line.Clear();
            var unit = pairs ? 2 : 1;
            for (int at = 0, to = 0; at < packed.Length && to < line.Length;)
            {
                int head = (sbyte)packed[at++];
                if (head >= 0)
                {
                    var many = Math.Min((head + 1) * unit, Math.Min(packed.Length - at, line.Length - to));
                    packed.Slice(at, many).CopyTo(line[to..]);
                    at += many;
                    to += many;
                }
                else if (head != -128)
                {
                    for (var i = (1 - head) * unit; i > 0 && to < line.Length && at + unit <= packed.Length; i--, to++)
                    {
                        line[to] = packed[at + (((1 - head) * unit - i) % unit)];
                    }

                    at += unit;
                }
            }
        }

        /// <summary>QuickTime pictures: a matrix and more in front, and then usually a plain JPEG.</summary>
        private void Photo(ReadOnlySpan<byte> bytes)
        {
            var start = bytes.IndexOf((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]);
            if (start < 0 || Raster.Decode(bytes[start..]) is not { } picture)
            {
                return;
            }

            // The numbers of the matrix have 16 bits after the point, those of its last column 30.
            float Part(int index) => (int)new Big(_bytes.AsSpan(_at + 4)).U32(2 + (index * 4)) / 65536f;
            var matrix = new SKMatrix(Part(0), Part(3), Part(6), Part(1), Part(4), Part(7), 0, 0, 1);
            _ink.Picture(picture, matrix.PostConcat(_paper));
        }
    }
}
