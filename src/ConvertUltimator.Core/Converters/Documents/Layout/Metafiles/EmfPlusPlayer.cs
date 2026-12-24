using System.Text;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Layout;

/// <summary>Plays the orders of GDI+ that newer programs put into EMF files, as Microsoft describes them in MS-EMFPLUS.</summary>
internal sealed class EmfPlusPlayer
{
    /// <summary>"EMF+" at the start of a comment.</summary>
    public const uint Mark = 0x2B464D45;

    private const int MostDepth = 30;

    private readonly Ink _ink;
    private readonly SKMatrix _paper;
    private readonly SKPath? _edge;

    private readonly Dictionary<int, object> _things = [];
    private readonly Dictionary<uint, (SKMatrix World, SKMatrix Page, SKPath? Clip)> _saved = [];
    private SKMatrix _world = SKMatrix.Identity;
    private SKMatrix _page = SKMatrix.Identity;
    private SKPath? _clip;
    private float _inch = 96;
    private List<byte>? _part;
    private int _partOf;

    /// <param name="paper">Turns dots of the device into points on the page.</param>
    /// <param name="edge">Nothing is drawn outside of it.</param>
    public EmfPlusPlayer(Ink ink, SKMatrix paper, SKPath? edge)
    {
        _ink = ink;
        _paper = paper;
        _edge = _clip = edge;
    }

    /// <summary>The next orders are plain EMF ones, until GDI+ goes on.</summary>
    public bool Older { get; private set; }

    /// <summary>A pen, with everything that this app draws of it.</summary>
    private sealed record Pen(float Width, int Unit, Paint Paint, float[]? Dashes, float Phase, SKStrokeCap Cap, SKStrokeJoin Join, float Miter, int Start, int End);

    /// <param name="Shade">Made when the place on the page is known.</param>
    private sealed record Paint(SKColor Color, Func<SKMatrix, SKShader?>? Shade = null, (int Style, SKColor Back)? Hatch = null);

    private sealed record Face(string Name, float Size, int Unit, int Style);

    private sealed record Format(int Flags, int Along, int Down, float Lead);

    private sealed record Image(Raster? Picture, byte[]? Drawing);

    /// <param name="Path">Null for everything.</param>
    private sealed record Area(SKPath? Path);

    private SKMatrix Whole => _paper.PreConcat(_page).PreConcat(_world);

    private static float Scale(SKMatrix m) => MathF.Sqrt(Math.Abs((m.ScaleX * m.ScaleY) - (m.SkewX * m.SkewY)));

    public void Play(ByteView v)
    {
        Older = false;
        _ink.Clip = _clip;
        for (var at = 0; at + 12 <= v.Length;)
        {
            int kind = v.U16(at), flags = v.U16(at + 2), size = v.I32(at + 4), length = v.I32(at + 8);
            if (size < 12 || at + (long)size > v.Length)
            {
                return;
            }

            _ink.Spend(5);
            try
            {
                Do(kind, flags, v.Part(at + 12, Math.Clamp(length, 0, size - 12)));
            }
            catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or OverflowException)
            {
                // One damaged order doesn't spoil the others.
            }

            at += size;
        }
    }

    private void Do(int kind, int flags, ByteView v)
    {
        var id = flags & 0xFF;
        switch (kind)
        {
            case 0x4001:
                _inch = v.Length >= 16 && v.I32(8) is > 0 and < 10_000 and var dots ? dots : 96;
                break;
            case 0x4004:
                Older = true;
                break;
            case 0x4008:
                Keep(flags, v);
                break;
            case 0x4009:
                if (new SKColor(v.U32(0)) is { Alpha: > 0 } color)
                {
                    _ink.Fill(Paths.Box(_edge?.Bounds ?? new SKRect(0, 0, _ink.Page.Width, _ink.Page.Height)), new Filling(color));
                }

                break;
            case 0x400A:
                foreach (var box in Boxes(v, 8, v.I32(4), flags))
                {
                    Fill(Shape(p => p.AddRect(box)), Brush(flags, v.U32(0)));
                }

                break;
            case 0x400B:
                foreach (var box in Boxes(v, 4, v.I32(0), flags))
                {
                    Line(Shape(p => p.AddRect(box)), id);
                }

                break;
            case 0x400C:
                var corners = Points(v, 8, v.I32(4), flags);
                Fill(Shape(p => p.AddPoly(corners, true)), Brush(flags, v.U32(0)));
                break;
            case 0x400D:
                var line = Points(v, 4, v.I32(0), flags);
                Line(Shape(p => p.AddPoly(line, (flags & 0x2000) != 0)), id);
                break;
            case 0x400E:
                var egg = Box(v, 4, flags);
                Fill(Shape(p => p.AddOval(egg)), Brush(flags, v.U32(0)));
                break;
            case 0x400F:
                var ring = Box(v, 0, flags);
                Line(Shape(p => p.AddOval(ring)), id);
                break;
            case 0x4010:
                Fill(Bow(Box(v, 12, flags), v.F32(4), v.F32(8), true), Brush(flags, v.U32(0)));
                break;
            case 0x4011 or 0x4012:
                Line(Bow(Box(v, 8, flags), v.F32(0), v.F32(4), kind == 0x4011), id);
                break;
            case 0x4013:
                if (_things.GetValueOrDefault(id) is Area area)
                {
                    Fill((area.Path ?? Everything()).Moved(Whole), Brush(flags, v.U32(0)));
                }

                break;
            case 0x4014:
                if (_things.GetValueOrDefault(id) is SKPath inside)
                {
                    Fill(Shape(p => p.AddPath(inside), inside.FillType), Brush(flags, v.U32(0)));
                }

                break;
            case 0x4015:
                if (_things.GetValueOrDefault(id) is SKPath along)
                {
                    Line(Shape(p => p.AddPath(along)), v.I32(0));
                }

                break;
            case 0x4016:
                Fill(Curve(Points(v, 12, v.I32(8), flags), v.F32(4), true), Brush(flags, v.U32(0)));
                break;
            case 0x4017:
                Line(Curve(Points(v, 8, v.I32(4), flags), v.F32(0), true), id);
                break;
            case 0x4018:
                Line(Curve(Points(v, 16, v.I32(12), flags), v.F32(0), false, v.I32(4), v.I32(8)), id);
                break;
            case 0x4019:
                var bends = Points(v, 4, v.I32(0), flags);
                Line(Shape(p =>
                {
                    p.MoveTo(bends[0]);
                    for (var i = 1; i + 2 < bends.Length; i += 3)
                    {
                        p.CubicTo(bends[i], bends[i + 1], bends[i + 2]);
                    }
                }), id);
                break;
            case 0x401A:
                var to = Box(v, 24, flags);
                Draw(id, v, [to.Location, new SKPoint(to.Right, to.Top), new SKPoint(to.Left, to.Bottom)]);
                break;
            case 0x401B:
                Draw(id, v, Points(v, 28, v.I32(24), flags));
                break;
            case 0x401C:
                Write(id, flags, v);
                break;
            case 0x4036:
                WriteGlyphs(id, flags, v);
                break;
            case 0x4025 or 0x4028:
                Save(v.U32(0));
                break;
            case 0x4026 or 0x4029:
                if (_saved.TryGetValue(v.U32(0), out var old))
                {
                    (_world, _page, _clip) = old;
                    _ink.Clip = _clip;
                }

                break;
            case 0x4027:
                Save(v.U32(32));
                SKRect target = Box(v, 0, 0), source = Box(v, 16, 0);
                if (source.Width != 0 && source.Height != 0)
                {
                    var unit = Unit(id);
                    _world = _world.PreConcat(SKMatrix.CreateTranslation(target.Left, target.Top)).PreConcat(SKMatrix.CreateScale(target.Width / (source.Width * unit), target.Height / (source.Height * unit))).PreConcat(SKMatrix.CreateTranslation(-source.Left * unit, -source.Top * unit));
                }

                break;
            case 0x402A:
                _world = Matrix(v, 0);
                break;
            case 0x402B:
                _world = SKMatrix.Identity;
                break;
            case 0x402C:
                Turn(flags, Matrix(v, 0));
                break;
            case 0x402D:
                Turn(flags, SKMatrix.CreateTranslation(v.F32(0), v.F32(4)));
                break;
            case 0x402E:
                Turn(flags, SKMatrix.CreateScale(v.F32(0), v.F32(4)));
                break;
            case 0x402F:
                Turn(flags, SKMatrix.CreateRotationDegrees(v.F32(0)));
                break;
            case 0x4030:
                var zoom = Unit(id) * (v.F32(0) is > 0 and var s ? s : 1);
                _page = SKMatrix.CreateScale(zoom, zoom);
                break;
            case 0x4031:
                _ink.Clip = _clip = _edge;
                break;
            case 0x4032:
                var hole = Box(v, 0, 0);
                Clip(Shape(p => p.AddRect(hole)), flags >> 8 & 15);
                break;
            case 0x4033:
                if (_things.GetValueOrDefault(id) is SKPath cut)
                {
                    Clip(Shape(p => p.AddPath(cut), cut.FillType), flags >> 8 & 15);
                }

                break;
            case 0x4034:
                if (_things.GetValueOrDefault(id) is Area part)
                {
                    Clip((part.Path ?? Everything()).Moved(Whole), flags >> 8 & 15);
                }

                break;
            case 0x4035:
                if (_clip is not null && !ReferenceEquals(_clip, _edge))
                {
                    var by = Whole.MapVector(v.F32(0), v.F32(4));
                    _ink.Clip = _clip = _clip.Moved(SKMatrix.CreateTranslation(by.X, by.Y));
                }

                break;
        }
    }

    // Places

    private float Unit(int unit) => unit switch { 3 => _inch / 72, 4 => _inch, 5 => _inch / 300, 6 => _inch / 25.4f, _ => 1 };

    private void Turn(int flags, SKMatrix by) => _world = (flags & 0x2000) != 0 ? _world.PostConcat(by) : _world.PreConcat(by);

    private void Save(uint index)
    {
        if (_saved.Count < 5000 || _saved.ContainsKey(index))
        {
            _saved[index] = (_world, _page, _clip);
        }
    }

    private void Clip(SKPath area, int mode)
    {
        _ink.Spend(200 + ((_clip?.PointCount ?? 0) * 4) + (area.PointCount * 4));
        if (mode == 0)
        {
            _clip = _edge is null ? area : area.Op(_edge, SKPathOp.Intersect) ?? area;
        }
        else
        {
            using var all = Everything();
            var made = (_clip ?? all).Op(area, mode switch { 1 => SKPathOp.Intersect, 2 => SKPathOp.Union, 3 => SKPathOp.Xor, 4 => SKPathOp.Difference, _ => SKPathOp.ReverseDifference });
            _clip = (_edge is null || mode is 1 or 4 ? made : made?.Op(_edge, SKPathOp.Intersect)) ?? _clip;
        }

        _ink.Clip = _clip;
    }

    private static SKPath Everything() => Paths.Box(new SKRect(-100_000, -100_000, 100_000, 100_000));

    private static SKMatrix Matrix(ByteView v, int at) => new(v.F32(at), v.F32(at + 8), v.F32(at + 16), v.F32(at + 4), v.F32(at + 12), v.F32(at + 20), 0, 0, 1);

    private static SKRect Box(ByteView v, int at, int flags) => (flags & 0x4000) != 0
        ? SKRect.Create(v.I16(at), v.I16(at + 2), v.I16(at + 4), v.I16(at + 6))
        : SKRect.Create(v.F32(at), v.F32(at + 4), v.F32(at + 8), v.F32(at + 12));

    private static SKRect[] Boxes(ByteView v, int at, int count, int flags)
    {
        var size = (flags & 0x4000) != 0 ? 8 : 16;
        var boxes = new SKRect[count >= 0 && at + ((long)count * size) <= v.Length ? count : throw new ArgumentOutOfRangeException(nameof(count))];
        for (var i = 0; i < boxes.Length; i++)
        {
            boxes[i] = Box(v, at + (i * size), flags);
        }

        return boxes;
    }

    private static SKPoint[] Points(ByteView v, int at, int count, int flags) => Points(v, ref at, count, flags);

    private static SKPoint[] Points(ByteView v, ref int at, int count, int flags)
    {
        var size = (flags & 0x800) != 0 ? 2 : (flags & 0x4000) != 0 ? 4 : 8;
        var points = new SKPoint[count >= 0 && at + ((long)count * size) <= v.Length ? count : throw new ArgumentOutOfRangeException(nameof(count))];
        float x = 0, y = 0;
        for (var i = 0; i < count; i++)
        {
            switch (size)
            {
                case 2:
                    // Each one is the distance from the last, in as few bytes as possible.
                    x += Small(v, ref at);
                    y += Small(v, ref at);
                    points[i] = new SKPoint(x, y);
                    break;
                case 4:
                    points[i] = new SKPoint(v.I16(at), v.I16(at + 2));
                    at += 4;
                    break;
                default:
                    points[i] = new SKPoint(v.F32(at), v.F32(at + 4));
                    at += 8;
                    break;
            }
        }

        return points;
    }

    private static int Small(ByteView v, ref int at)
    {
        int first = v.U8(at++);
        if ((first & 0x80) == 0)
        {
            return (first ^ 0x40) - 0x40;
        }

        var value = ((first & 0x7F) << 8) | v.U8(at++);
        return (value ^ 0x4000) - 0x4000;
    }

    // Shapes

    private SKPath Shape(Action<SKPathBuilder> add, SKPathFillType fill = SKPathFillType.EvenOdd) => Paths.Make(add, Whole, fill);

    private SKPath Bow(SKRect box, float start, float sweep, bool slice) => Shape(p =>
    {
        if (Math.Abs(sweep) >= 360)
        {
            p.AddOval(box);
            return;
        }

        // The angles are those one sees, not those of a circle that was squeezed.
        float from = Even(start), to = Even(start + sweep);
        if (slice)
        {
            p.MoveTo(box.MidX, box.MidY);
        }

        p.ArcTo(box, from, to - from, !slice);
        if (slice)
        {
            p.Close();
        }

        float Even(float angle)
        {
            if (box.Width == box.Height || box.Width == 0 || box.Height == 0)
            {
                return angle;
            }

            var whole = MathF.Floor(angle / 360) * 360;
            var (sin, cos) = MathF.SinCos((angle - whole) * MathF.PI / 180);
            var even = MathF.Atan2(sin / box.Height, cos / box.Width) * 180 / MathF.PI;
            return whole + (even < 0 ? even + 360 : even);
        }
    });

    /// <summary>A line that bends through its points.</summary>
    private SKPath Curve(SKPoint[] points, float tension, bool closed, int first = 0, int parts = -1) => Shape(p =>
    {
        var n = points.Length;
        if (n < 2)
        {
            return;
        }

        parts = parts < 0 ? closed ? n : n - 1 : parts;
        p.MoveTo(points[first]);
        for (var i = first; i < first + parts && (closed || i + 1 < n); i++)
        {
            SKPoint a = At(i), b = At(i + 1), before = Slope(i), after = Slope(i + 1);
            p.CubicTo(a.X + before.X, a.Y + before.Y, b.X - after.X, b.Y - after.Y, b.X, b.Y);
        }

        if (closed)
        {
            p.Close();
        }

        SKPoint At(int i) => closed ? points[((i % n) + n) % n] : points[Math.Clamp(i, 0, n - 1)];

        SKPoint Slope(int i)
        {
            SKPoint a = At(i - 1), b = At(i + 1);
            return new SKPoint((b.X - a.X) * tension / 3, (b.Y - a.Y) * tension / 3);
        }
    });

    private Paint? Brush(int flags, uint value) => (flags & 0x8000) != 0 ? new Paint(new SKColor(value)) : _things.GetValueOrDefault((int)value) as Paint;

    private void Fill(SKPath path, Paint? paint)
    {
        if (paint is null)
        {
            return;
        }

        if (paint.Hatch is { } hatch)
        {
            if (hatch.Back.Alpha > 0)
            {
                _ink.Fill(path, new Filling(hatch.Back));
            }

            // Plain lines are drawn as lines; the others are made of dots.
            var step = 8 * Scale(_paper);
            var (kind, gap) = hatch.Style switch { >= 0 and <= 5 => (hatch.Style, step), 18 => (2, step / 2), 19 => (3, step / 2), 24 => (1, step / 2), 25 => (0, step / 2), 48 => (4, step / 2), _ => (-1, 0f) };
            if (kind >= 0)
            {
                _ink.Hatch(path, kind, new Filling(paint.Color), gap);
                return;
            }

            _ink.Fill(path, new Filling(paint.Color, EmfPlusHatch.Shade(hatch.Style, paint.Color, Math.Clamp(Scale(_paper), 0.3f, 1))));
            return;
        }

        var shade = paint.Shade?.Invoke(Whole);
        if (shade is not null || paint.Color.Alpha > 0)
        {
            _ink.Fill(path, new Filling(shade is null ? paint.Color : SKColors.Black, shade));
        }
    }

    private void Line(SKPath path, int pen)
    {
        if (_things.GetValueOrDefault(pen) is not Pen look)
        {
            return;
        }

        var unit = look.Unit == 0 ? Scale(Whole) : Unit(look.Unit) * Scale(_paper);
        var dot = Scale(_paper);
        var width = Math.Max(look.Width * unit, Math.Clamp(dot, 0.25f, 0.75f));
        var shade = look.Paint.Shade?.Invoke(Whole);
        _ink.Line(path, new Stroke(width, look.Paint.Color, look.Dashes is null ? null : [.. look.Dashes.Select(d => d * width)], look.Cap, look.Join, look.Miter, look.Phase * width, shade));
        if ((look.Start | look.End) >= 0x10 && path.PointCount is > 1 and < 100_000)
        {
            var points = path.Points;
            Tip(points[0], points.Skip(1).FirstOrDefault(p => p != points[0], points[0]), look.Start);
            Tip(points[^1], points.Reverse().Skip(1).FirstOrDefault(p => p != points[^1], points[^1]), look.End);
        }

        void Tip(SKPoint end, SKPoint before, int cap)
        {
            var by = end - before;
            var length = by.Length;
            if (cap < 0x11 || length <= 0)
            {
                return;
            }

            var (x, y) = (by.X / length, by.Y / length);
            var size = width * 2;
            using var tip = new SKPathBuilder();
            switch (cap)
            {
                case 0x12:
                    tip.AddCircle(end.X, end.Y, size / 2);
                    break;
                case 0x11 or 0x13:
                    var turn = cap == 0x11 ? 0.7071f : 1;
                    var (a, b) = cap == 0x11 ? (0.7071f * (x + y), 0.7071f * (y - x)) : (x, y);
                    var r = size / 2 / turn;
                    tip.AddPoly([new(end.X + (a * r), end.Y + (b * r)), new(end.X - (b * r), end.Y + (a * r)), new(end.X - (a * r), end.Y - (b * r)), new(end.X + (b * r), end.Y - (a * r))]);
                    break;
                default:
                    tip.AddPoly([new(end.X + (x * width), end.Y + (y * width)), new(end.X - (x * width) - (y * width), end.Y - (y * width) + (x * width)), new(end.X - (x * width) + (y * width), end.Y - (y * width) - (x * width))]);
                    break;
            }

            _ink.Fill(tip.Detach(), new Filling(look.Paint.Color));
        }
    }

    // Pictures

    /// <param name="corners">Where the top left, the top right and the bottom left go.</param>
    private void Draw(int id, ByteView v, SKPoint[] corners)
    {
        if (_things.GetValueOrDefault(id) is not Image image || corners.Length < 3)
        {
            return;
        }

        var from = Box(v, 8, 0);
        if (from.Width == 0 || from.Height == 0)
        {
            return;
        }

        SKPoint a = corners[0], b = corners[1], c = corners[2];
        var place = Whole.PreConcat(new SKMatrix((b.X - a.X) / from.Width, (c.X - a.X) / from.Height, a.X, (b.Y - a.Y) / from.Width, (c.Y - a.Y) / from.Height, a.Y, 0, 0, 1));
        if (image.Picture is { } picture)
        {
            var used = SKRect.Intersect(from.Standardized, new SKRect(0, 0, picture.Width, picture.Height));
            int left = (int)used.Left, top = (int)used.Top, width = (int)MathF.Ceiling(used.Right) - left, height = (int)MathF.Ceiling(used.Bottom) - top;
            if (width > 0 && height > 0)
            {
                _ink.Picture(picture.Cut(left, top, width, height), place.PreConcat(SKMatrix.CreateTranslation(left - from.Left, top - from.Top)));
            }
        }
        else if (image.Drawing is { } bytes && Metafile.Load(bytes, 1) is { } drawing)
        {
            _ink.Ready(1000);
            _ink.Page.Save(place);
            drawing.Draw(_ink.Page, new SKRect(0, 0, from.Width, from.Height));
            _ink.Page.Restore();
        }
    }

    // Letters

    private void Write(int id, int flags, ByteView v)
    {
        if (_things.GetValueOrDefault(id) is not Face font || Brush(flags, v.U32(0)) is not { } paint)
        {
            return;
        }

        var format = _things.GetValueOrDefault(v.I32(4)) as Format ?? new Format(0, 0, 0, 1 / 6f);
        var count = v.Count(8, 28, 2);
        var box = Box(v, 12, 0);
        var text = Encoding.Unicode.GetString(v.Bytes.Slice(28, count * 2)).Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        _ink.Ready((count * 10) + 50);

        // The page is set up so that only size is left to the letters; turning and slanting is not.
        var m = Whole;
        var scale = Scale(m);
        if (!(scale > 0))
        {
            return;
        }

        var size = font.Size * (font.Unit is 0 or 2 ? 1 : Unit(font.Unit)) * scale;
        if (!(size is > 0.01f and < 5000))
        {
            return;
        }

        var right = (format.Flags & 1) != 0;
        var look = new Look { Font = font.Name, Size = size, Color = paint.Color, Bold = (font.Style & 1) != 0, Italic = (font.Style & 2) != 0, Underline = (font.Style & 4) != 0, Strike = (font.Style & 8) != 0 };
        var free = box.Width <= 0;
        var setting = new Setting { RightToLeft = right, Wrap = !free && (format.Flags & 0x1000) == 0, Side = format.Along switch { 1 => Side.Center, 2 => right ? Side.Left : Side.Right, _ => right ? Side.Right : Side.Left } };

        // GDI+ mostly leaves a sixth of the size free on both sides.
        var gap = size * format.Lead;
        var width = free ? 0 : Math.Max(1, (box.Width * scale) - (2 * gap));
        var y = box.Top * scale;
        var lines = new List<SetLine>();
        foreach (var part in text.Split('\n'))
        {
            var set = new SetText([new TextPiece(part, look)], setting, look);
            lines.AddRange(set.Lines(free ? 100_000 : width));
        }

        if (box.Height > 0)
        {
            var spare = (box.Height * scale) - lines.Sum(l => l.Height);
            y += format.Down switch { 1 => spare / 2, 2 => spare, _ => 0 };
        }
        else
        {
            y -= format.Down switch { 1 => lines.Sum(l => l.Height) / 2, 2 => lines.Sum(l => l.Height), _ => 0 };
        }

        _ink.Page.Save(m.PreConcat(SKMatrix.CreateScale(1 / scale, 1 / scale)));
        foreach (var line in lines)
        {
            var x = free ? format.Along switch { 1 => -line.Left - (line.Width / 2), 2 => -line.Left - line.Width - gap, _ => gap - line.Left } : gap;
            line.Draw(_ink.Page, (box.Left * scale) + x, y);
            y += line.Height;
        }

        _ink.Page.Restore();
    }

    private void WriteGlyphs(int id, int flags, ByteView v)
    {
        if (_things.GetValueOrDefault(id) is not Face font || Brush(flags, v.U32(0)) is not { } paint)
        {
            return;
        }

        int options = v.I32(4), count = v.Count(12, 16, 10), places = 16 + (count * 2);
        if (count == 0)
        {
            return;
        }

        var m = Whole;
        if (v.I32(8) != 0)
        {
            m = m.PreConcat(Matrix(v, places + (count * 8)));
        }

        var scale = Scale(m);
        var size = font.Size * (font.Unit is 0 or 2 ? 1 : Unit(font.Unit)) * scale;
        if (!(size is > 0.01f and < 5000))
        {
            return;
        }

        var codes = new ushort[count];
        var points = new SKPoint[count];
        var start = new SKPoint(v.F32(places), v.F32(places + 4));
        for (var i = 0; i < count; i++)
        {
            codes[i] = v.U16(16 + (i * 2));
            points[i] = new SKPoint((v.F32(places + (i * 8)) - start.X) * scale, (v.F32(places + 4 + (i * 8)) - start.Y) * scale);
        }

        var look = new LetterLook(font.Name, size, paint.Color, (font.Style & 1) != 0, (font.Style & 2) != 0, (font.Style & 4) != 0, (font.Style & 8) != 0, Signs: SymbolFonts.Is(font.Name));
        var together = (options & 4) != 0;
        _ink.Ready((count * 10) + 50);
        _ink.Page.Save(m.PreConcat(SKMatrix.CreateScale(1 / scale, 1 / scale)));
        if ((options & 1) != 0)
        {
            float[]? steps = null;
            if (!together)
            {
                steps = new float[count];
                for (var i = 0; i + 1 < count; i++)
                {
                    steps[i] = points[i + 1].X - points[i].X;
                }

                steps[^1] = size / 2;
            }

            new Letters(new string(Array.ConvertAll(codes, c => (char)c)), look, steps, fit: false).Draw(_ink.Page, start.X * scale, start.Y * scale);
        }
        else
        {
            if (together)
            {
                using var ruler = new SKFont(FontBook.Find(look.Font, look.Bold, look.Italic), size) { LinearMetrics = true, Hinting = SKFontHinting.None };
                points = ruler.GetGlyphPositions(codes);
            }

            new Letters(codes, points, points[^1].X, look).Draw(_ink.Page, start.X * scale, start.Y * scale);
        }

        _ink.Page.Restore();
    }

    // Things that later orders name by number

    private void Keep(int flags, ByteView v)
    {
        var key = flags & 0x7FFF;
        if ((flags & 0x8000) != 0)
        {
            // Large ones come in parts, each with the size of the whole.
            if (_part is null || _partOf != key)
            {
                _part = [];
                _partOf = key;
            }

            _ink.Spend(v.Length / 100);
            _part.AddRange(v.Bytes[4..]);
            if (_part.Count < v.I32(0))
            {
                return;
            }

            var whole = _part.ToArray();
            _part = null;
            Keep(key, new ByteView(whole));
            return;
        }

        if (_part is not null && _partOf == key)
        {
            var whole = _part.Concat(v.Bytes.ToArray()).ToArray();
            _part = null;
            Keep(key, new ByteView(whole));
            return;
        }

        object? thing = (key >> 8) switch
        {
            1 => ReadBrush(v),
            2 => ReadPen(v),
            3 => ReadPath(v),
            4 => new Area(ReadRegion(v)),
            5 => ReadImage(v),
            6 => new Face(Encoding.Unicode.GetString(v.Bytes.Slice(24, v.Count(20, 24, 2) * 2)), v.F32(4), v.I32(8), v.I32(12)),
            7 => new Format(v.I32(4), v.I32(12), v.I32(16), Math.Clamp(v.F32(36), 0, 1)),
            _ => null,
        };
        _things.Remove(key & 0xFF);
        if (thing is not null)
        {
            _things[key & 0xFF] = thing;
        }
    }

    private Paint ReadBrush(ByteView v)
    {
        switch (v.I32(4))
        {
            case 0:
                return new Paint(new SKColor(v.U32(8)));
            case 1:
                return new Paint(new SKColor(v.U32(12)), null, (v.I32(8), new SKColor(v.U32(16))));
            case 2:
                var turned = (v.I32(8) & 2) != 0;
                var own = turned ? Matrix(v, 16) : SKMatrix.Identity;
                var image = ReadImage(v.From(turned ? 40 : 16));
                var wrap = v.I32(12);
                return image?.Picture is not { } tile ? new Paint(SKColors.Transparent) : new Paint(SKColors.Black, m => SKShader.CreateImage(tile.Image, wrap switch { 1 or 3 => SKShaderTileMode.Mirror, 4 => SKShaderTileMode.Decal, _ => SKShaderTileMode.Repeat }, wrap switch { 2 or 3 => SKShaderTileMode.Mirror, 4 => SKShaderTileMode.Decal, _ => SKShaderTileMode.Repeat }, new SKSamplingOptions(SKFilterMode.Linear), m.PreConcat(own)));
            case 3:
                return ReadStar(v);
            case 4:
                return ReadGradient(v);
            default:
                throw new ArgumentOutOfRangeException(nameof(v));
        }
    }

    private static Paint ReadGradient(ByteView v)
    {
        int flags = v.I32(8), at = 48;
        var mode = v.I32(12) switch { 0 => SKShaderTileMode.Repeat, 4 => SKShaderTileMode.Clamp, _ => SKShaderTileMode.Mirror };
        var box = Box(v, 16, 0);
        SKColor first = new(v.U32(32)), last = new(v.U32(36));
        var own = SKMatrix.Identity;
        if ((flags & 2) != 0)
        {
            own = Matrix(v, at);
            at += 24;
        }

        var (colors, places) = Steps(v, at, flags, first, last);
        return new Paint(first, m => SKShader.CreateLinearGradient(new SKPoint(box.Left, 0), new SKPoint(box.Right, 0), colors, places, mode, m.PreConcat(own)));
    }

    /// <summary>The colours on the way: given one by one, or as shares of the last colour.</summary>
    private static (SKColor[] Colors, float[]? Places) Steps(ByteView v, int at, int flags, SKColor first, SKColor last)
    {
        if ((flags & 0x1C) == 0)
        {
            return ([first, last], null);
        }

        var count = v.Count(at, at + 4, 8);
        if (count < 2)
        {
            return ([first, last], null);
        }

        var places = new float[count];
        var colors = new SKColor[count];
        for (var i = 0; i < count; i++)
        {
            places[i] = Math.Clamp(v.F32(at + 4 + (i * 4)), i == 0 ? 0 : places[i - 1], 1);
            var second = at + 4 + (count * 4) + (i * 4);
            colors[i] = (flags & 4) != 0 ? new SKColor(v.U32(second)) : Mix(first, last, Math.Clamp(v.F32(second), 0, 1));
        }

        return (colors, places);
    }

    private static SKColor Mix(SKColor a, SKColor b, float share) => new(
        (byte)(a.Red + ((b.Red - a.Red) * share)), (byte)(a.Green + ((b.Green - a.Green) * share)), (byte)(a.Blue + ((b.Blue - a.Blue) * share)), (byte)(a.Alpha + ((b.Alpha - a.Alpha) * share)));

    /// <summary>A gradient from the middle to the edge of a shape. Drawn as a round one that fits the shape.</summary>
    private static Paint ReadStar(ByteView v)
    {
        int flags = v.I32(8), count = v.Count(28, 32, 4), at = 32 + (count * 4);
        var middle = new SKColor(v.U32(16));
        var center = new SKPoint(v.F32(20), v.F32(24));
        long red = 0, green = 0, blue = 0, alpha = 0;
        for (var i = 0; i < count; i++)
        {
            var c = new SKColor(v.U32(32 + (i * 4)));
            (red, green, blue, alpha) = (red + c.Red, green + c.Green, blue + c.Blue, alpha + c.Alpha);
        }

        var n = Math.Max(1, count);
        var rim = new SKColor((byte)(red / n), (byte)(green / n), (byte)(blue / n), (byte)(alpha / n));
        SKRect box;
        if ((flags & 1) != 0)
        {
            var size = v.I32(at);
            box = ReadPath(v.Part(at + 4, size)).Bounds;
            at += 4 + size;
        }
        else
        {
            var length = v.I32(at);
            var points = Points(v, at + 4, length, 0);
            box = new SKRect(points.Min(p => p.X), points.Min(p => p.Y), points.Max(p => p.X), points.Max(p => p.Y));
            at += 4 + (length * 8);
        }

        var own = SKMatrix.Identity;
        if ((flags & 2) != 0)
        {
            own = Matrix(v, at);
            at += 24;
        }

        // Here the way goes from the edge inwards.
        var (colors, places) = Steps(v, at, flags, rim, middle);
        Array.Reverse(colors);
        if (places is not null)
        {
            Array.Reverse(places);
            places = [.. places.Select(p => 1 - p)];
        }

        if (box.Width <= 0 || box.Height <= 0)
        {
            return new Paint(middle);
        }

        var squeeze = SKMatrix.CreateScale(1, box.Height / box.Width, center.X, center.Y);
        return new Paint(middle, m => SKShader.CreateRadialGradient(center, box.Width / 2, colors, places, SKShaderTileMode.Clamp, m.PreConcat(own).PreConcat(squeeze)));
    }

    private Pen ReadPen(ByteView v)
    {
        int flags = v.I32(8), unit = v.I32(12), at = 20;
        var width = v.F32(16);
        int start = 0, end = 0, join = 0, style = 0;
        float miter = 10, phase = 0;
        float[]? dashes = null;
        if ((flags & 1) != 0)
        {
            at += 24;
        }

        int Next(ByteView view)
        {
            var value = view.I32(at);
            at += 4;
            return value;
        }

        start = (flags & 2) != 0 ? Next(v) : 0;
        end = (flags & 4) != 0 ? Next(v) : 0;
        join = (flags & 8) != 0 ? Next(v) : 0;
        if ((flags & 0x10) != 0)
        {
            miter = v.F32(at);
            at += 4;
        }

        style = (flags & 0x20) != 0 ? Next(v) : 0;
        at += (flags & 0x40) != 0 ? 4 : 0;
        if ((flags & 0x80) != 0)
        {
            phase = v.F32(at);
            at += 4;
        }

        if ((flags & 0x100) != 0)
        {
            var count = v.Count(at, at + 4, 4);
            dashes = count is > 0 and <= 64 ? new float[count] : null;
            for (var i = 0; i < count; i++)
            {
                if (dashes is not null)
                {
                    dashes[i] = v.F32(at + 4 + (i * 4));
                }
            }

            dashes = dashes is { } d && d.Length % 2 == 1 ? [.. d, .. d] : dashes;
            at += 4 + (count * 4);
        }

        at += (flags & 0x200) != 0 ? 4 : 0;
        at += (flags & 0x400) != 0 ? 4 + (v.Count(at, at + 4, 4) * 4) : 0;
        if ((flags & 0x800) != 0)
        {
            start = 0xF0;
            at += 4 + v.Count(at, at + 4, 1);
        }

        if ((flags & 0x1000) != 0)
        {
            end = 0xF0;
            at += 4 + v.Count(at, at + 4, 1);
        }

        dashes ??= style switch { 1 => [3, 1], 2 => [1, 1], 3 => [3, 1, 1, 1], 4 => [3, 1, 1, 1, 1, 1], _ => null };
        var cap = start == end && start is 1 or 2 ? start == 1 ? SKStrokeCap.Square : SKStrokeCap.Round : SKStrokeCap.Butt;
        return new Pen(width, unit, ReadBrush(v.From(at)), dashes, phase, cap, join switch { 1 => SKStrokeJoin.Bevel, 2 => SKStrokeJoin.Round, _ => SKStrokeJoin.Miter }, miter, start, end);
    }

    private static SKPath ReadPath(ByteView v)
    {
        int count = v.I32(4), flags = v.I32(8), at = 12;
        var points = Points(v, ref at, count, flags);
        var kinds = new byte[count];
        if ((flags & 0x1000) != 0)
        {
            for (var i = 0; i < count; at += 2)
            {
                for (var run = v.U8(at) & 0x3F; run > 0 && i < count; run--)
                {
                    kinds[i++] = v.U8(at + 1);
                }

                if ((v.U8(at) & 0x3F) == 0)
                {
                    break;
                }
            }
        }
        else
        {
            v.Bytes.Slice(at, count).CopyTo(kinds);
        }

        using var path = new SKPathBuilder { FillType = (flags & 0x2000) != 0 ? SKPathFillType.Winding : SKPathFillType.EvenOdd };
        for (var i = 0; i < count; i++)
        {
            switch (kinds[i] & 7)
            {
                case 0:
                    path.MoveTo(points[i]);
                    break;
                case 3 when i + 2 < count:
                    path.CubicTo(points[i], points[i + 1], points[i + 2]);
                    i += 2;
                    break;
                default:
                    path.LineTo(points[i]);
                    break;
            }

            if ((kinds[i] & 0x80) != 0)
            {
                path.Close();
            }
        }

        return path.Detach();
    }

    /// <returns>Null for everything.</returns>
    private SKPath? ReadRegion(ByteView v)
    {
        var at = 8;
        return Node(v, ref at, 0);
    }

    private SKPath? Node(ByteView v, ref int at, int depth)
    {
        if (depth > MostDepth)
        {
            throw new ArgumentOutOfRangeException(nameof(depth));
        }

        var kind = v.U32(at);
        at += 4;
        switch (kind)
        {
            case 0x10000000:
                at += 16;
                return Paths.Box(Box(v, at - 16, 0));
            case 0x10000001:
                var size = v.I32(at);
                var path = ReadPath(v.Part(at + 4, size));
                at += 4 + size;
                return path;
            case 0x10000002:
                return new SKPath();
            case 0x10000003:
                return null;
            case >= 1 and <= 5:
                var one = Node(v, ref at, depth + 1) ?? Everything();
                var two = Node(v, ref at, depth + 1) ?? Everything();
                _ink.Spend((one.PointCount + two.PointCount) * 4L);
                return one.Op(two, kind switch { 1 => SKPathOp.Intersect, 2 => SKPathOp.Union, 3 => SKPathOp.Xor, 4 => SKPathOp.Difference, _ => SKPathOp.ReverseDifference }) ?? one;
            default:
                throw new ArgumentOutOfRangeException(nameof(v));
        }
    }

    private Image? ReadImage(ByteView v)
    {
        _ink.Spend(v.Length / 50);
        if (v.I32(4) == 2)
        {
            return new Image(null, v.Bytes.Slice(16, Math.Min(v.I32(12), v.Length - 16)).ToArray());
        }

        if (v.I32(4) != 1)
        {
            return null;
        }

        int width = v.I32(8), height = v.I32(12), stride = v.I32(16), format = v.I32(20);
        var data = v.From(28);
        if (v.I32(24) == 1)
        {
            return Raster.Decode(data.Bytes) is { } decoded ? new Image(decoded, null) : null;
        }

        var dots = new uint[Raster.Size(width, height)];
        _ink.Spend(dots.Length / 50);
        var depth = (format >> 8) & 0xFF;
        var table = new uint[256];
        if ((format & 0x10000) != 0)
        {
            var count = Math.Min(256, v.I32(32));
            for (var i = 0; i < count; i++)
            {
                table[i] = data.U32(8 + (i * 4));
            }

            data = data.From(8 + (count * 4));
        }

        var alpha = (format & 0x40000) != 0 || (format & 0x10000) != 0;
        for (var y = 0; y < height; y++)
        {
            var row = stride < 0 ? data.From((height - 1 - y) * -stride) : data.From(y * stride);
            for (var x = 0; x < width; x++)
            {
                var dot = depth switch
                {
                    1 => table[(row.U8(x / 8) >> (7 - (x % 8))) & 1],
                    4 => table[(row.U8(x / 2) >> (x % 2 == 0 ? 4 : 0)) & 15],
                    8 => table[row.U8(x)],
                    16 => Two(row.U16(x * 2), format),
                    24 => 0xFF000000 | ((uint)row.U8((x * 3) + 2) << 16) | ((uint)row.U8((x * 3) + 1) << 8) | row.U8(x * 3),
                    32 => alpha ? row.U32(x * 4) : row.U32(x * 4) | 0xFF000000,
                    48 => 0xFF000000 | ((uint)row.U8((x * 6) + 5) << 16) | ((uint)row.U8((x * 6) + 3) << 8) | row.U8((x * 6) + 1),
                    64 => ((uint)row.U8((x * 8) + 7) << 24) | ((uint)row.U8((x * 8) + 5) << 16) | ((uint)row.U8((x * 8) + 3) << 8) | row.U8((x * 8) + 1),
                    _ => throw new ArgumentOutOfRangeException(nameof(v)),
                };
                dots[(y * width) + x] = (format & 0x80000) != 0 ? Raster.Whole(dot) : dot;
            }
        }

        return new Image(new Raster(width, height, dots, alpha), null);

        static uint Two(uint dot, int format) => (format & 0xFF) == 6
            ? 0xFF000000 | ((dot >> 11) * 255 / 31 << 16) | (((dot >> 5) & 63) * 255 / 63 << 8) | ((dot & 31) * 255 / 31)
            : ((format & 0x40000) != 0 && dot < 0x8000 ? 0 : 0xFF000000) | (((dot >> 10) & 31) * 255 / 31 << 16) | (((dot >> 5) & 31) * 255 / 31 << 8) | ((dot & 31) * 255 / 31);
    }
}
