using System.Text;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Layout;

/// <param name="Width">In the drawing's own units; 0 for the thinnest line.</param>
/// <param name="Style">0 full, 1 dashes, 2 dots, 3 and 4 both, 5 nothing, 7 own dashes, 8 every other dot.</param>
internal sealed record GdiPen(int Style, float Width, SKColor Color, SKStrokeCap Cap = SKStrokeCap.Round, SKStrokeJoin Join = SKStrokeJoin.Round, bool Thin = false, float[]? Dashes = null)
{
    public static readonly GdiPen None = new(5, 0, SKColors.Black);
}

/// <param name="Style">0 full, 1 nothing, 2 lines, 3 a pattern.</param>
internal sealed record GdiBrush(int Style, SKColor Color, int Hatch = 0, Raster? Pattern = null)
{
    public static readonly GdiBrush None = new(1, SKColors.Black);
}

/// <param name="Height">Below zero the size of the letters, above it the height of a line.</param>
/// <param name="Slant">Tenths of a degree, against the clock.</param>
internal sealed record GdiFont(string Name, float Height, float Width, float Slant, bool Bold, bool Italic, bool Underline, bool Strike, int Charset)
{
    public static readonly GdiFont System = new("Arial", -12, 0, 0, false, false, false, false, 0);
}

/// <summary>What Windows calls a device context: the drawing orders that WMF and EMF files have in common, and the settings they work with.</summary>
internal sealed class Gdi
{
    private readonly Ink _ink;
    private readonly SKMatrix _paper;
    private readonly SKPath? _edge;
    private readonly Stack<State> _saved = new();
    private State _now = new();
    private SKPathBuilder? _path;
    private bool _open;
    private (int Step, SKPath Shape, GdiBrush Brush, SKPath? Clip, float Strength)? _veil;
    private SKPath? _done;

    /// <param name="paper">Turns dots of the device into points on the page.</param>
    /// <param name="edge">Nothing is drawn outside of it.</param>
    public Gdi(Ink ink, SKMatrix paper, SKPath? edge)
    {
        _ink = ink;
        _paper = paper;
        _edge = edge;
        _ink.Clip = edge;
        _now.Clip = edge;
    }

    public State Now => _now;

    /// <summary>Dots of the device for one millimetre.</summary>
    public SKPoint Fine { get; init; } = new(96 / 25.4f, 96 / 25.4f);

    public SKMatrix World { get => _now.World; set => _now.World = value; }

    internal sealed class State
    {
        public int Mode { get; set; } = 1;

        public SKPoint Window { get; set; }

        public SKPoint WindowSize { get; set; } = new(1, 1);

        public SKPoint View { get; set; }

        public SKPoint ViewSize { get; set; } = new(1, 1);

        public SKMatrix World { get; set; } = SKMatrix.Identity;

        public GdiPen Pen { get; set; } = new(0, 0, SKColors.Black, Thin: true);

        public GdiBrush Brush { get; set; } = new(0, SKColors.White);

        public GdiFont Font { get; set; } = GdiFont.System;

        public uint[] Palette { get; set; } = [];

        public SKColor TextColor { get; set; } = SKColors.Black;

        public SKColor Back { get; set; } = SKColors.White;

        public bool Opaque { get; set; } = true;

        public bool Winding { get; set; }

        public int Mix { get; set; } = 13;

        public int Align { get; set; }

        public SKPoint At { get; set; }

        public bool Clockwise { get; set; }

        public float Miter { get; set; } = 10;

        public float LetterGap { get; set; }

        public float SpaceGap { get; set; }

        public SKPath? Clip { get; set; }

        public State Copy() => (State)MemberwiseClone();
    }

    public void Save()
    {
        if (_saved.Count < 1000)
        {
            _saved.Push(_now.Copy());
        }
    }

    /// <param name="which">Below zero counts back, above zero is the number of the state.</param>
    public void Restore(int which)
    {
        var steps = which < 0 ? -which : which == 0 ? 0 : _saved.Count - which + 1;
        if (steps < 1 || steps > _saved.Count)
        {
            return;
        }

        for (var i = 0; i < steps; i++)
        {
            _now = _saved.Pop();
        }

        _ink.Clip = _now.Clip;
    }

    public SKColor Color(uint value)
    {
        if (value >> 24 == 1 && (int)(value & 0xFFFF) is var index && index < _now.Palette.Length)
        {
            return new SKColor(_now.Palette[index]);
        }

        return new SKColor((byte)value, (byte)(value >> 8), (byte)(value >> 16));
    }

    // Places

    /// <summary>From the drawing's own units to dots of the device.</summary>
    private SKMatrix Page()
    {
        var s = _now;
        float x, y;
        switch (s.Mode)
        {
            case 2 or 3 or 4 or 5 or 6:
                var unit = s.Mode switch { 2 => 0.1f, 3 => 0.01f, 4 => 0.254f, 5 => 0.0254f, _ => 25.4f / 1440 };
                x = unit * Fine.X;
                y = -unit * Fine.Y;
                break;
            case 7 or 8:
                x = s.ViewSize.X / (s.WindowSize.X == 0 ? 1 : s.WindowSize.X);
                y = s.ViewSize.Y / (s.WindowSize.Y == 0 ? 1 : s.WindowSize.Y);
                if (s.Mode == 7 && x != 0 && y != 0)
                {
                    var both = Math.Min(Math.Abs(x), Math.Abs(y));
                    x = both * Math.Sign(x);
                    y = both * Math.Sign(y);
                }

                break;
            default:
                x = y = 1;
                break;
        }

        return new SKMatrix(x, 0, s.View.X - (s.Window.X * x), 0, y, s.View.Y - (s.Window.Y * y), 0, 0, 1);
    }

    /// <summary>From the drawing's own units to points on the page.</summary>
    private SKMatrix Whole() => _paper.PreConcat(Page()).PreConcat(_now.World);

    private static float Scale(SKMatrix m) => MathF.Sqrt(Math.Abs((m.ScaleX * m.ScaleY) - (m.SkewX * m.SkewY)));

    // Shapes

    public void MoveTo(SKPoint at)
    {
        _now.At = at;
        _open = false;
    }

    /// <param name="curved">Three points for each part: two that pull, and the end.</param>
    /// <param name="goOn">Starts at the current position and moves it.</param>
    public void Line(ReadOnlySpan<SKPoint> points, bool curved = false, bool goOn = false)
    {
        if (points.Length == 0)
        {
            return;
        }

        var m = Whole();
        var path = _path ?? new SKPathBuilder();
        if (!goOn)
        {
            path.MoveTo(m.MapPoint(points[0]));
            points = points[1..];
        }
        else if (_path is null || !_open)
        {
            path.MoveTo(m.MapPoint(_now.At));
        }

        if (curved)
        {
            for (var i = 0; i + 2 < points.Length; i += 3)
            {
                path.CubicTo(m.MapPoint(points[i]), m.MapPoint(points[i + 1]), m.MapPoint(points[i + 2]));
            }
        }
        else
        {
            foreach (var point in points)
            {
                path.LineTo(m.MapPoint(point));
            }
        }

        if (goOn)
        {
            _now.At = points[^1];
            _open = true;
        }

        if (_path is null)
        {
            Outline(path.Detach());
            path.Dispose();
        }
    }

    public void Polygon(ReadOnlySpan<SKPoint> points)
    {
        if (points.Length < 2)
        {
            return;
        }

        using var path = new SKPathBuilder();
        AddPolygon(path, points);
        Paint(path.Detach());
    }

    /// <param name="counts">How many points each part has.</param>
    public void Polygons(ReadOnlySpan<SKPoint> points, ReadOnlySpan<int> counts, bool closed)
    {
        using var builder = new SKPathBuilder();
        foreach (var count in counts)
        {
            var part = points[..count];
            points = points[count..];
            if (part.Length < 2)
            {
                continue;
            }

            if (closed)
            {
                AddPolygon(builder, part);
            }
            else
            {
                var m = Whole();
                builder.MoveTo(m.MapPoint(part[0]));
                foreach (var point in part[1..])
                {
                    builder.LineTo(m.MapPoint(point));
                }
            }
        }

        var path = builder.Detach();
        if (closed)
        {
            Paint(path);
        }
        else if (_path is not null)
        {
            _path.AddPath(path);
        }
        else
        {
            Outline(path);
        }
    }

    private void AddPolygon(SKPathBuilder path, ReadOnlySpan<SKPoint> points)
    {
        var m = Whole();
        path.MoveTo(m.MapPoint(points[0]));
        foreach (var point in points[1..])
        {
            path.LineTo(m.MapPoint(point));
        }

        path.Close();
    }

    public void Rectangle(SKRect area) => Paint(Shape(area, (path, box) => path.AddRect(box)));

    public void RoundRectangle(SKRect area, float width, float height) => Paint(Shape(area, (path, box) => path.AddRoundRect(box, Math.Abs(width) / 2, Math.Abs(height) / 2)));

    public void Ellipse(SKRect area) => Paint(Shape(area, (path, box) => path.AddOval(box)));

    private SKPath Shape(SKRect area, Action<SKPathBuilder, SKRect> add) => Paths.Make(path => add(path, area.Standardized), Whole());

    /// <param name="kind">0 only the line, 1 a slice from the middle, 2 closed by a straight line, 3 a line that goes on from the current position.</param>
    public void Arc(SKRect area, SKPoint from, SKPoint to, int kind)
    {
        // Against the clock as it is seen, so the direction depends on whether the units grow upwards.
        area = area.Standardized;
        if (area.Width <= 0 || area.Height <= 0)
        {
            return;
        }

        var m = Whole();
        var mirrored = (m.ScaleX * m.ScaleY) - (m.SkewX * m.SkewY) < 0;
        var start = Angle(from);
        var sweep = Angle(to) - start;
        var positive = _now.Clockwise != mirrored;
        if (positive && sweep <= 0)
        {
            sweep += 360;
        }
        else if (!positive && sweep >= 0)
        {
            sweep -= 360;
        }

        Bow(area, start, sweep, kind);

        float Angle(SKPoint p) => MathF.Atan2((p.Y - area.MidY) / area.Height, (p.X - area.MidX) / area.Width) * 180 / MathF.PI;
    }

    public void Bow(SKRect area, float start, float sweep, int kind)
    {
        var path = Paths.Make(
            p =>
            {
                if (kind == 3)
                {
                    p.MoveTo(_now.At);
                    p.ArcTo(area, start, Math.Clamp(sweep, -359.9f, 359.9f), false);
                    return;
                }

                if (Math.Abs(sweep) >= 360)
                {
                    p.AddOval(area);
                    return;
                }

                if (kind == 1)
                {
                    p.MoveTo(area.MidX, area.MidY);
                }

                p.ArcTo(area, start, sweep, kind != 1);
                if (kind != 0)
                {
                    p.Close();
                }
            },
            Whole());
        if (kind == 3)
        {
            var (sin, cos) = MathF.SinCos((start + sweep) * MathF.PI / 180);
            _now.At = new SKPoint(area.MidX + (cos * area.Width / 2), area.MidY + (sin * area.Height / 2));
        }

        if (kind is 1 or 2)
        {
            Paint(path);
        }
        else if (_path is not null)
        {
            if (kind == 3 && _open)
            {
                _path.AddPath(path, SKPathAddMode.Extend);
            }
            else
            {
                _path.AddPath(path);
            }

            _open = kind == 3;
        }
        else
        {
            Outline(path);
        }
    }

    public void Dot(SKPoint at, SKColor color)
    {
        var place = _paper.MapPoint(Page().PreConcat(_now.World).MapPoint(at));
        _ink.Fill(Paths.Box(SKRect.Create(place.X, place.Y, Scale(_paper), Scale(_paper))), new Filling(color));
    }

    /// <summary>A rectangle that goes from one colour to another.</summary>
    public void Fade(SKRect area, SKColor from, SKColor to, bool down)
    {
        var m = Whole();
        var shade = SKShader.CreateLinearGradient(m.MapPoint(area.Left, area.Top), down ? m.MapPoint(area.Left, area.Bottom) : m.MapPoint(area.Right, area.Top), [from, to], SKShaderTileMode.Clamp);
        _ink.Fill(Shape(area, (path, box) => path.AddRect(box)), new Filling(from, shade));
    }

    /// <summary>A triangle with a colour in each corner, cut into small ones of one colour each.</summary>
    public void Triangle((SKPoint Place, SKColor Color) a, (SKPoint Place, SKColor Color) b, (SKPoint Place, SKColor Color) c, int depth = 3)
    {
        if (depth == 0 || (a.Color == b.Color && b.Color == c.Color))
        {
            var m = Whole();
            var path = Paths.Make(p => p.AddPoly([m.MapPoint(a.Place), m.MapPoint(b.Place), m.MapPoint(c.Place)]));
            _ink.Fill(path, new Filling(new SKColor((byte)((a.Color.Red + b.Color.Red + c.Color.Red) / 3), (byte)((a.Color.Green + b.Color.Green + c.Color.Green) / 3), (byte)((a.Color.Blue + b.Color.Blue + c.Color.Blue) / 3))));
            return;
        }

        var (ab, bc, ca) = (Half(a, b), Half(b, c), Half(c, a));
        Triangle(a, ab, ca, depth - 1);
        Triangle(ab, b, bc, depth - 1);
        Triangle(ca, bc, c, depth - 1);
        Triangle(ab, bc, ca, depth - 1);

        static (SKPoint, SKColor) Half((SKPoint Place, SKColor Color) one, (SKPoint Place, SKColor Color) two) =>
            (new SKPoint((one.Place.X + two.Place.X) / 2, (one.Place.Y + two.Place.Y) / 2), new SKColor((byte)((one.Color.Red + two.Color.Red) / 2), (byte)((one.Color.Green + two.Color.Green) / 2), (byte)((one.Color.Blue + two.Color.Blue) / 2)));
    }

    // Paths that are put together before they are used

    public void BeginPath()
    {
        _path = new SKPathBuilder();
        _open = false;
        _done = null;
    }

    public void CloseFigure()
    {
        _path?.Close();
        _open = false;
    }

    public void EndPath()
    {
        _done = _path?.Detach();
        _path = null;
        _open = false;
    }

    public void DropPath() => (_path, _done, _open) = (null, null, false);

    public void UsePath(bool fill, bool line)
    {
        var path = _done ?? _path?.Detach();
        DropPath();
        if (path is null)
        {
            return;
        }

        if (fill)
        {
            Inside(path);
        }

        if (line)
        {
            Outline(path);
        }
    }

    public void ClipToPath(int mode)
    {
        var path = _done ?? _path?.Detach();
        DropPath();
        if (path is not null)
        {
            Clip(path.Filled(Rule), mode);
        }
    }

    // Clipping

    /// <param name="mode">1 both, 2 either, 3 one of them, 4 without this, 5 only this.</param>
    public void Clip(SKPath area, int mode)
    {
        var old = _now.Clip;
        _ink.Spend(200 + ((old?.PointCount ?? 0) * 4) + (area.PointCount * 4));
        SKPath? made;
        if (mode == 5)
        {
            made = _edge is null ? area : area.Op(_edge, SKPathOp.Intersect);
        }
        else if (old is null && mode == 1)
        {
            made = area;
        }
        else
        {
            using var all = Paths.Box(new SKRect(-100_000, -100_000, 100_000, 100_000));
            made = (old ?? all).Op(area, mode switch { 1 => SKPathOp.Intersect, 2 => SKPathOp.Union, 3 => SKPathOp.Xor, _ => SKPathOp.Difference });
            if (mode is 2 or 3 && _edge is not null)
            {
                made = made?.Op(_edge, SKPathOp.Intersect);
            }
        }

        // A clip that could not be worked out must not hide the picture.
        SetClip(made ?? old);
    }

    public void ClipRectangle(SKRect area, bool without) => Clip(Shape(area, (path, box) => path.AddRect(box)), without ? 4 : 1);

    public void NoClip() => SetClip(_edge);

    public void MoveClip(float x, float y)
    {
        if (_now.Clip is { } clip && !ReferenceEquals(clip, _edge))
        {
            var by = Whole().MapVector(x, y);
            SetClip(clip.Moved(SKMatrix.CreateTranslation(by.X, by.Y)));
        }
    }

    private SKPathFillType Rule => _now.Winding ? SKPathFillType.Winding : SKPathFillType.EvenOdd;

    private void SetClip(SKPath? clip) => _ink.Clip = _now.Clip = clip;

    /// <summary>A region is a list of rectangles, in dots of the device or in the drawing's own units.</summary>
    public SKPath Region(ReadOnlySpan<SKRect> parts, bool device)
    {
        // One after the other would be slow, and they never overlap.
        _ink.Spend(parts.Length * 4);
        using var builder = new SKPathBuilder();
        foreach (var part in parts)
        {
            builder.AddRect(part);
        }

        using var path = builder.Detach();
        return path.Moved(device ? _paper : Whole());
    }

    // Colours

    /// <summary>Fills a region or a path that is already in points.</summary>
    public void Inside(SKPath path, GdiBrush? with = null)
    {
        var brush = with ?? _now.Brush;
        if (brush.Style == 1 || Mixed(brush.Color) is not { } look)
        {
            return;
        }

        path = path.Filled(Rule);
        switch (brush)
        {
            case { Style: 2 }:
                if (_now.Opaque && Mixed(_now.Back) is { } under)
                {
                    _ink.Fill(path, under);
                }

                _ink.Hatch(path, brush.Hatch, look, 8 * Scale(_paper));
                break;
            case { Style: 3, Pattern: { } pattern }:
                Tile(path, pattern, look.Mode);
                break;
            default:
                _ink.Fill(path, look);
                break;
        }
    }

    private void Tile(SKPath path, Raster pattern, SKBlendMode mode)
    {
        // Two colours in turn were a way to get a third one on old screens. On paper that is just the third colour.
        var first = pattern.Dots[0];
        long red = 0, green = 0, blue = 0;
        var changes = 0;
        foreach (var dot in pattern.Dots)
        {
            red += (dot >> 16) & 255;
            green += (dot >> 8) & 255;
            blue += dot & 255;
            changes += dot == first ? 0 : 1;
        }

        var n = pattern.Dots.Length;
        if (changes == 0 || (n <= 64 && Mesh(pattern)))
        {
            _ink.Fill(path, new Filling(new SKColor((byte)(red / n), (byte)(green / n), (byte)(blue / n)), Mode: mode));
            return;
        }

        var scale = Math.Clamp(Scale(_paper), 0.25f, 1);
        var box = path.Bounds;
        _ink.Spend(n / 10);
        var shade = SKShader.CreateImage(pattern.Image, SKShaderTileMode.Repeat, SKShaderTileMode.Repeat, new SKSamplingOptions(SKFilterMode.Nearest), new SKMatrix(scale, 0, box.Left, 0, scale, box.Top, 0, 0, 1));
        _ink.Fill(path, new Filling(SKColors.Black, shade, mode));
    }

    /// <summary>No two neighbours in a row or column are the same for long: such patterns are seen as an even colour.</summary>
    private static bool Mesh(Raster pattern)
    {
        for (var y = 0; y < pattern.Height; y++)
        {
            for (var x = 0; x < pattern.Width; x++)
            {
                var dot = pattern.Dots[(y * pattern.Width) + x];
                if (dot == pattern.Dots[(y * pattern.Width) + ((x + 1) % pattern.Width)] && dot == pattern.Dots[((y + 1) % pattern.Height * pattern.Width) + x] && dot == pattern.Dots[((y + 1) % pattern.Height * pattern.Width) + ((x + 1) % pattern.Width)])
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>How a colour is mixed with what is under it, or null when nothing changes.</summary>
    private Filling? Mixed(SKColor color) => _now.Mix switch
    {
        1 => new Filling(SKColors.Black),
        16 => new Filling(SKColors.White),
        11 => null,
        6 => new Filling(SKColors.White, Mode: SKBlendMode.Difference),
        7 => new Filling(color, Mode: SKBlendMode.Difference),
        10 => new Filling(Other(color), Mode: SKBlendMode.Difference),
        9 => new Filling(color, Mode: SKBlendMode.Multiply),
        15 => new Filling(color, Mode: SKBlendMode.Screen),
        4 => new Filling(Other(color)),
        _ => new Filling(color),
    };

    private static SKColor Other(SKColor c) => new((byte)(255 - c.Red), (byte)(255 - c.Green), (byte)(255 - c.Blue), c.Alpha);

    /// <summary>Fills a closed shape and draws its line.</summary>
    private void Paint(SKPath path)
    {
        if (_path is not null)
        {
            _path.AddPath(path);
            _open = false;
            return;
        }

        Inside(path);
        Outline(path);
    }

    /// <param name="path">In points already.</param>
    public void Outline(SKPath path)
    {
        var pen = _now.Pen;
        if (pen.Style == 5 || Mixed(pen.Color) is not { } look)
        {
            return;
        }

        var dot = Scale(_paper);
        var thin = pen.Thin || pen.Width == 0;
        var width = thin ? Math.Clamp(dot, 0.25f, 0.75f) : Math.Max(0.25f, pen.Width * Scale(Whole()));
        var unit = thin || pen.Dashes is not null ? thin ? dot : Scale(Whole()) : width;
        float[]? dashes = pen.Dashes is not null ? [.. pen.Dashes.Select(d => d * unit)] : pen.Style switch
        {
            1 => thin ? [18 * unit, 6 * unit] : [3 * unit, unit],
            2 => thin ? [3 * unit, 3 * unit] : [unit, unit],
            3 => thin ? [9 * unit, 6 * unit, 3 * unit, 6 * unit] : [3 * unit, unit, unit, unit],
            4 => thin ? [9 * unit, 3 * unit, 3 * unit, 3 * unit, 3 * unit, 3 * unit] : [3 * unit, unit, unit, unit, unit, unit],
            8 => [unit, unit],
            _ => null,
        };
        _ink.Line(path, new Stroke(width, look.Color, dashes, dashes is null ? pen.Cap : SKStrokeCap.Butt, pen.Join, _now.Miter, Mode: look.Mode));
    }

    // Pictures

    /// <summary>Copies a part of a picture, or only changes colours when the operation needs none.</summary>
    /// <param name="to">In the drawing's own units; sizes below zero turn it over.</param>
    /// <param name="from">In dots of the picture, counted from its top.</param>
    public void Blit(Raster? picture, SKPoint to, SKPoint size, SKRect from, uint operation)
    {
        var place = Whole().PreConcat(SKMatrix.CreateTranslation(to.X, to.Y));
        if (picture is null)
        {
            using var path = Paths.Box(new SKRect(0, 0, size.X, size.Y).Standardized);
            var shape = path.Moved(place);
            if (!Veil(shape, operation))
            {
                Change(shape, operation);
            }

            return;
        }

        if (Part(picture, ref to, ref size, from) is not { } part || operation == 0x00AA0029)
        {
            return;
        }

        place = Whole().PreConcat(SKMatrix.CreateTranslation(to.X, to.Y)).PreConcat(SKMatrix.CreateScale(size.X / part.Width, size.Y / part.Height));
        if (operation is 0x00E20746 or 0x00B8074A && _now.Brush.Style != 1)
        {
            // The picture only says where the brush goes.
            var color = (uint)_now.Brush.Color & 0xFFFFFF;
            var where = operation == 0x00E20746 ? 0u : 255u;
            _ink.Copy(part.Map(d => ((Raster.Light(d) ^ where) << 24) | color, true), place, 0x00CC0020);
            return;
        }

        _ink.Copy(part.Opaque(), place, operation);
    }

    /// <summary>Colours one can see through were drawn in three steps: the colour, a mesh of dots, the colour again. On paper that is a thin colour.</summary>
    private bool Veil(SKPath shape, uint operation)
    {
        var brush = _now.Brush;
        var step = _veil is { } old && SKRect.Inflate(old.Shape.Bounds, 1, 1).Contains(shape.Bounds) && ReferenceEquals(old.Clip, _now.Clip) ? old.Step : 0;
        switch (step, operation)
        {
            case (0, 0x005A0049) when brush.Style == 0:
                _ink.Ready(0);
                _veil = (1, shape, brush, _now.Clip, 0);
                Hold(() => Change(shape, operation, brush));
                return true;
            case (1, 0x00A000C9) when brush is { Style: 3, Pattern: { } mesh }:
                var first = _veil!.Value;
                _veil = first with { Step = 2, Strength = 1 - (mesh.Dots.Average(d => (float)Raster.Light(d)) / 255) };
                Hold(() =>
                {
                    Change(shape, 0x005A0049, first.Brush);
                    Change(shape, operation, brush);
                });
                return true;
            case (2, 0x005A0049) when brush.Color == _veil!.Value.Brush.Color:
                var strength = _veil.Value.Strength;
                _ink.Wait(null);
                _veil = null;
                _ink.Fill(shape, new Filling(brush.Color.WithAlpha((byte)(strength * 255))));
                return true;
            default:
                return false;
        }

        void Hold(Action draw) => _ink.Wait(() =>
        {
            _veil = null;
            draw();
        });
    }

    /// <summary>A picture whose dots have their own transparency, or with one colour that is not drawn.</summary>
    /// <param name="hidden">The colour to leave out.</param>
    public void Blend(Raster picture, SKPoint to, SKPoint size, SKRect from, float strength, uint? hidden = null)
    {
        if (Part(picture, ref to, ref size, from) is not { } part)
        {
            return;
        }

        if (hidden is { } color)
        {
            var none = (uint)Color(color) & 0xFFFFFF;
            part = part.Map(d => (d & 0xFFFFFF) == none ? 0 : d | 0xFF000000, true);
        }

        var place = Whole().PreConcat(SKMatrix.CreateTranslation(to.X, to.Y)).PreConcat(SKMatrix.CreateScale(size.X / part.Width, size.Y / part.Height));
        _ink.Picture(part, place, SKBlendMode.SrcOver, strength);
    }

    /// <summary>Cuts out what is used, and moves the target when the source reaches past the picture.</summary>
    private static Raster? Part(Raster picture, ref SKPoint to, ref SKPoint size, SKRect from)
    {
        if (size.X == 0 || size.Y == 0 || from.Width == 0 || from.Height == 0)
        {
            return null;
        }

        // A source that runs backwards turns the picture over.
        if (from.Width < 0)
        {
            to.X += size.X;
            size.X = -size.X;
        }

        if (from.Height < 0)
        {
            to.Y += size.Y;
            size.Y = -size.Y;
        }

        from = from.Standardized;
        var used = SKRect.Intersect(from, new SKRect(0, 0, picture.Width, picture.Height));
        int left = (int)used.Left, top = (int)used.Top, width = (int)MathF.Ceiling(used.Right) - left, height = (int)MathF.Ceiling(used.Bottom) - top;
        if (width <= 0 || height <= 0)
        {
            return null;
        }

        var x = size.X / from.Width;
        var y = size.Y / from.Height;
        to = new SKPoint(to.X + ((left - from.Left) * x), to.Y + ((top - from.Top) * y));
        size = new SKPoint(width * x, height * y);
        return picture.Cut(left, top, Math.Min(width, picture.Width - left), Math.Min(height, picture.Height - top));
    }

    /// <summary>Raster operations without a picture.</summary>
    /// <param name="path">In points already.</param>
    public void Change(SKPath path, uint operation, GdiBrush? with = null)
    {
        var mix = operation switch
        {
            0x00000042 => 1,
            0x00FF0062 => 16,
            0x00550009 => 6,
            0x005A0049 => 7,
            0x00A000C9 => 9,
            0x00FA0089 => 15,
            0x000F0001 => 4,
            0x00AA0029 => 11,
            _ => 13,
        };
        var old = _now.Mix;
        _now.Mix = mix;
        Inside(path, mix is 1 or 16 or 6 ? new GdiBrush(0, SKColors.Black) : with);
        _now.Mix = old;
    }

    // Letters

    /// <param name="options">2 fills the rectangle, 4 keeps the letters inside, 0x80 right to left.</param>
    /// <param name="steps">Room for each letter in the drawing's own units.</param>
    /// <param name="glyphs">The numbers of the letters in the font, when the file has them in place of text.</param>
    public void Text(SKPoint at, string text, SKRect area, int options, float[]? steps, ushort[]? glyphs = null, float stretch = 1)
    {
        var m = Whole();
        if ((options & 2) != 0)
        {
            var box = Shape(area, (path, r) => path.AddRect(r));
            _ink.Fill(box, new Filling(_now.Back));
        }

        var count = glyphs?.Length ?? text.Length;
        if (count == 0)
        {
            return;
        }

        var font = _now.Font;
        var across = m.MapVector(1, 0);
        var down = m.MapVector(0, 1);
        var wide = MathF.Sqrt((across.X * across.X) + (across.Y * across.Y));
        var tall = MathF.Sqrt((down.X * down.X) + (down.Y * down.Y));
        var face = FontBook.Find(font.Name, font.Bold, font.Italic);
        var (up, under) = Letters.Reach(face);
        var size = Math.Abs(font.Height) * tall / (font.Height > 0 ? up + under : 1);
        size = font.Height == 0 ? 10 : size;
        if (!(size is > 0.01f and < 5000))
        {
            return;
        }

        var signs = font.Charset == 2 || SymbolFonts.Is(font.Name);
        if (font.Width != 0)
        {
            // The average width of the letters is asked for; an x is about as wide.
            using var ruler = new SKFont(face, size) { LinearMetrics = true, Hinting = SKFontHinting.None };
            var usual = ruler.MeasureText("abcdefghijklmnopqrstuvwxyz ABCDEFGHIJKLMNOPQRSTUVWXYZ") / 53;
            stretch *= usual > 0 ? Math.Clamp(Math.Abs(font.Width) * wide / usual, 0.3f, 3) : 1;
            stretch = Math.Abs(stretch - 1) < 0.12f ? 1 : stretch;
        }

        var steps2 = steps is null ? null : Array.ConvertAll(steps, s => s * wide);
        if (steps2 is null && (_now.LetterGap != 0 || _now.SpaceGap != 0) && glyphs is null)
        {
            using var ruler = new SKFont(face, size) { LinearMetrics = true, Hinting = SKFontHinting.None };
            steps2 = [.. text.Select(c => (ruler.MeasureText(c.ToString()) * stretch) + (_now.LetterGap * wide) + (c == ' ' ? _now.SpaceGap * wide : 0))];
        }

        var look = new LetterLook(font.Name, size, _now.TextColor, font.Bold, font.Italic, font.Underline, font.Strike, stretch, signs);
        Letters letters;
        if (glyphs is not null)
        {
            var places = new SKPoint[glyphs.Length];
            using var ruler = new SKFont(face, size) { LinearMetrics = true, Hinting = SKFontHinting.None };
            var own = ruler.GetGlyphWidths(glyphs);
            var x = 0f;
            for (var i = 0; i < places.Length; i++)
            {
                places[i] = new SKPoint(x, 0);
                x += steps2 is not null && i < steps2.Length ? steps2[i] : own[i] * stretch;
            }

            letters = new Letters(glyphs, places, x, look);
        }
        else
        {
            letters = new Letters(text, look, steps2, (options & 0x80) != 0 || (_now.Align & 0x100) != 0);
        }

        _ink.Ready((count * 10) + 50);
        var update = (_now.Align & 1) != 0;
        var start = m.MapPoint(update ? _now.At : at);
        var turn = Turn(across) - (font.Slant * MathF.PI / 1800);
        var left = (_now.Align & 6) switch { 6 => -letters.Width / 2, 2 => -letters.Width, _ => 0f };
        var line = (_now.Align & 24) switch { 24 => 0f, 8 => -under * size, _ => up * size };
        var inside = (options & 4) != 0 && area.Width != 0 && area.Height != 0;
        var clip = _ink.Clip;
        if (inside)
        {
            var box = Shape(area, (path, r) => path.AddRect(r));
            _ink.Clip = clip is null ? box : clip.Op(box, SKPathOp.Intersect) ?? clip;
            _ink.Ready(20);
        }

        if (Math.Abs(turn) > 0.0005f)
        {
            _ink.Page.Save(SKMatrix.CreateRotation(turn, start.X, start.Y));
        }

        if (_now.Opaque && (options & 2) == 0)
        {
            _ink.Page.Fill(new SKRect(start.X + left, start.Y + line - (up * size), start.X + left + letters.Width, start.Y + line + (under * size)), _now.Back);
        }

        _ink.Reach(new SKRect(start.X + left, start.Y + line - (up * size), start.X + left + letters.Width, start.Y + line + (under * size)));
        letters.Draw(_ink.Page, start.X + left, start.Y + line);
        if (Math.Abs(turn) > 0.0005f)
        {
            _ink.Page.Restore();
        }

        if (inside)
        {
            _ink.Clip = clip;
            _ink.Ready(0);
        }

        if (update && wide > 0)
        {
            var (sin, cos) = MathF.SinCos(turn);
            var end = new SKPoint(start.X + (letters.Width * cos), start.Y + (letters.Width * sin));
            if (m.TryInvert(out var back))
            {
                _now.At = back.MapPoint(end);
            }
        }
    }

    /// <summary>Units that grow to the left or upwards turn positions, but letters stay readable. Only a real rotation turns them.</summary>
    private float Turn(SKPoint across) => Math.Abs(across.Y) >= 0.001f * Math.Abs(across.X) ? MathF.Atan2(across.Y, across.X)
        : across.X < 0 && _now.World is { ScaleX: < 0, ScaleY: < 0 } ? MathF.PI : 0;

    public static string Decode(ReadOnlySpan<byte> bytes, GdiFont font)
    {
        if (font.Charset == 2 || SymbolFonts.Is(font.Name))
        {
            return Encoding.Latin1.GetString(bytes);
        }

        return CodePages.For(font.Charset, font.Name).GetString(bytes);
    }
}

/// <summary>Old files name a character set in place of a code page.</summary>
internal static class CodePages
{
    public static Encoding For(int charset, string font = "")
    {
        var page = charset switch
        {
            77 => 10000, 128 => 932, 129 => 949, 130 => 1361, 134 => 936, 136 => 950, 161 => 1253, 162 => 1254, 163 => 1258, 177 => 1255, 178 => 1256, 186 => 1257, 204 => 1251, 222 => 874, 238 => 1250, 255 => 437,
            _ => font.EndsWith(" CE", StringComparison.Ordinal) ? 1250 : font.EndsWith(" Cyr", StringComparison.Ordinal) ? 1251 : font.EndsWith(" Greek", StringComparison.Ordinal) ? 1253 : font.EndsWith(" Tur", StringComparison.Ordinal) ? 1254 : font.EndsWith(" Baltic", StringComparison.Ordinal) ? 1257 : 1252,
        };
        return Get(page);
    }

    public static Encoding Get(int page)
    {
        try
        {
            return CodePagesEncodingProvider.Instance.GetEncoding(page) ?? Encoding.GetEncoding(page);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return CodePagesEncodingProvider.Instance.GetEncoding(1252)!;
        }
    }
}
