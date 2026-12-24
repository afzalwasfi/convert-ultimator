using System.Globalization;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Layout.Shapes;

/// <summary>The lines of a shape worked out for one size, in points from its top left corner.</summary>
/// <param name="Text">Where text goes, before its padding.</param>
internal sealed record Form(IReadOnlyList<FormPath> Paths, SKRect Text)
{
    public static Form Of(Outline outline, float width, float height)
    {
        width = Fine(width);
        height = Fine(height);
        switch (outline)
        {
            case PresetOutline preset when PresetForms.Make(preset.Name, preset.Adjust, width, height) is { } made:
                return made;
            case PathOutline drawn:
                var area = drawn.TextArea is { } t ? new SKRect(t.Left * width, t.Top * height, t.Right * width, t.Bottom * height) : new SKRect(0, 0, width, height);
                return new Form([.. drawn.Paths.Select(p => Stretch(p, width, height))], area);
            default:
                return new Form([new FormPath([Step.Move(0, 0), Step.Line(width, 0), Step.Line(width, height), Step.Line(0, height), Step.Close()])], new SKRect(0, 0, width, height));
        }
    }

    public Form Moved(bool turned, bool flipX, bool flipY, float width, float height)
    {
        SKPoint Map(SKPoint p)
        {
            var (x, y) = turned ? (p.Y, p.X) : (p.X, p.Y);
            return new SKPoint(flipX ? width - x : x, flipY ? height - y : y);
        }

        var a = Map(new SKPoint(Text.Left, Text.Top));
        var b = Map(new SKPoint(Text.Right, Text.Bottom));
        return new Form([.. Paths.Select(p => p.Map(Map))], new SKRect(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y)));
    }

    private static float Fine(float size) => float.IsFinite(size) ? Math.Clamp(size, 0, 100_000) : 0;

    private static FormPath Stretch(OutlinePath path, float width, float height)
    {
        var points = path.Steps.Where(s => s.Kind != StepKind.Close).SelectMany(s => s.Kind == StepKind.Curve ? new[] { s.A, s.B, s.C } : [s.A]).ToList();
        var wide = path.Width > 0 ? path.Width : points.Select(p => p.X).DefaultIfEmpty(0).Max();
        var high = path.Height > 0 ? path.Height : points.Select(p => p.Y).DefaultIfEmpty(0).Max();
        var (sx, sy) = (wide > 0 ? width / wide : 0, high > 0 ? height / high : 0);
        return new FormPath(path.Steps, path.Filled, path.Stroked, path.Tone).Map(p => new SKPoint(p.X * sx, p.Y * sy));
    }
}

/// <param name="Union">Parts that lie over each other become one.</param>
internal sealed record FormPath(IReadOnlyList<Step> Steps, bool Filled = true, bool Stroked = true, float Tone = 0, bool Union = false)
{
    public FormPath Map(Func<SKPoint, SKPoint> map) => this with { Steps = [.. Steps.Select(s => s with { A = map(s.A), B = map(s.B), C = map(s.C) })] };

    /// <summary>The caller disposes it.</summary>
    public SKPath Path()
    {
        using var builder = new SKPathBuilder();
        var open = false;
        foreach (var step in Steps)
        {
            if (step.Kind is StepKind.Line or StepKind.Curve && !open)
            {
                builder.MoveTo(0, 0);
            }

            open = step.Kind != StepKind.Close || open;
            switch (step.Kind)
            {
                case StepKind.Move: builder.MoveTo(step.A); break;
                case StepKind.Line: builder.LineTo(step.A); break;
                case StepKind.Curve: builder.CubicTo(step.A, step.B, step.C); break;
                case StepKind.Close when open: builder.Close(); break;
            }
        }

        // Parts inside other parts are holes, whichever way round they were drawn.
        builder.FillType = Union ? SKPathFillType.Winding : SKPathFillType.EvenOdd;
        var path = builder.Detach();
        if (Union && path.Simplify() is { } simple)
        {
            path.Dispose();
            return simple;
        }

        return path;
    }
}

/// <summary>Reads the short form of a path: "M x y L x y C x y x y x y Q x y x y A width height start sweep Z".</summary>
internal static class PathWords
{
    public static FormPath Read(string text, Sums sums)
    {
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var draw = new PathDrawer();
        bool filled = true, stroked = true, union = false;
        var tone = 0f;
        float sx = 1, sy = 1;
        var at = 0;
        double Next() => sums.Work(words[at++]);
        float X() => (float)Next() * sx;
        float Y() => (float)Next() * sy;
        while (at < words.Length)
        {
            var word = words[at++];
            switch (word)
            {
                case "nofill": filled = false; break;
                case "nostroke": stroked = false; break;
                case "union": union = true; break;
                case "light": tone = 0.2f; break;
                case "lighter": tone = 0.4f; break;
                case "dark": tone = -0.2f; break;
                case "darker": tone = -0.4f; break;
                case "M": draw.Move(X(), Y()); break;
                case "L": draw.Line(X(), Y()); break;
                case "C": draw.Curve(new SKPoint(X(), Y()), new SKPoint(X(), Y()), new SKPoint(X(), Y())); break;
                case "Q": draw.Quad(new SKPoint(X(), Y()), new SKPoint(X(), Y())); break;
                case "A": draw.Arc((float)Next(), (float)Next(), Next(), Next(), sx, sy); break;
                case "Z": draw.Close(); break;
                case "STAR": Star(draw, sums, (int)Next(), Next(), Next(), Next()); break;
                case "GEAR": Gear(draw, sums, (int)Next(), Next(), Next()); break;
                default:
                    var size = word["size:".Length..].Split(',');
                    sx = (float)(sums["w"] / double.Parse(size[0], CultureInfo.InvariantCulture));
                    sy = (float)(sums["h"] / double.Parse(size[1], CultureInfo.InvariantCulture));
                    break;
            }
        }

        return new FormPath(draw.Steps, filled, stroked, tone, union);
    }

    private static void Star(PathDrawer draw, Sums sums, int points, double wide, double innerWide, double innerHigh)
    {
        var (cx, cy) = (sums["hc"], sums["vc"]);
        for (var i = 0; i < points * 2; i++)
        {
            var angle = (i * Math.PI / points) - (Math.PI / 2);
            var (rx, ry) = i % 2 == 0 ? (wide, cy) : (innerWide, innerHigh);
            Point(draw, i == 0, cx + (Math.Cos(angle) * rx), cy + (Math.Sin(angle) * ry));
        }

        draw.Close();
    }

    private static void Gear(PathDrawer draw, Sums sums, int teeth, double high, double slant)
    {
        var (cx, cy) = (sums["hc"], sums["vc"]);
        var (rx, ry) = (cx - high, cy - high);
        var foot = Math.PI / teeth * 0.58;
        for (var i = 0; i < teeth; i++)
        {
            var angle = (i * 2 * Math.PI / teeth) - (Math.PI / 2);
            var (ax, ay) = (Math.Cos(angle), Math.Sin(angle));
            var half = Math.Max(0, (Math.Min(rx, ry) * Math.Sin(foot)) - slant);
            Point(draw, i == 0, cx + (Math.Cos(angle - foot) * rx), cy + (Math.Sin(angle - foot) * ry));
            Point(draw, false, cx + (ax * cx) + (ay * half), cy + (ay * cy) - (ax * half));
            Point(draw, false, cx + (ax * cx) - (ay * half), cy + (ay * cy) + (ax * half));
            Point(draw, false, cx + (Math.Cos(angle + foot) * rx), cy + (Math.Sin(angle + foot) * ry));
            var start = Sums.Seen(rx, ry, angle + foot);
            var end = Sums.Seen(rx, ry, angle + (2 * Math.PI / teeth) - foot);
            draw.Arc((float)rx, (float)ry, start, (end - start + (2 * Sums.Circle)) % Sums.Circle);
        }

        draw.Close();
    }

    private static void Point(PathDrawer draw, bool first, double x, double y)
    {
        if (first)
        {
            draw.Move((float)x, (float)y);
        }
        else
        {
            draw.Line((float)x, (float)y);
        }
    }
}

/// <summary>Collects the steps of a path and turns arcs into curves.</summary>
internal sealed class PathDrawer
{
    private readonly List<Step> _steps = [];
    private SKPoint _at;
    private SKPoint _start;

    public IReadOnlyList<Step> Steps => _steps;

    public SKPoint At => _at;

    public void Move(float x, float y)
    {
        _steps.Add(Step.Move(x, y));
        _start = _at = new SKPoint(x, y);
    }

    public void Line(float x, float y)
    {
        _steps.Add(Step.Line(x, y));
        _at = new SKPoint(x, y);
    }

    public void Curve(SKPoint a, SKPoint b, SKPoint to)
    {
        _steps.Add(Step.Curve(a, b, to));
        _at = to;
    }

    public void Quad(SKPoint a, SKPoint to)
    {
        var from = _at;
        Curve(new SKPoint(from.X + ((a.X - from.X) * 2 / 3), from.Y + ((a.Y - from.Y) * 2 / 3)), new SKPoint(to.X + ((a.X - to.X) * 2 / 3), to.Y + ((a.Y - to.Y) * 2 / 3)), to);
    }

    /// <summary>An arc from where the last step ended, as DrawingML has them.</summary>
    /// <param name="start">In 60000ths of a degree, as seen from the middle of the ellipse.</param>
    /// <param name="scaleX">Applied after the angles, for paths in a box of another size.</param>
    public void Arc(float radiusX, float radiusY, double start, double sweep, float scaleX = 1, float scaleY = 1)
    {
        if (!double.IsFinite(start) || !double.IsFinite(sweep) || !float.IsFinite(radiusX) || !float.IsFinite(radiusY))
        {
            return;
        }

        sweep = Math.Clamp(sweep, -Sums.Circle, Sums.Circle);
        var from = Sums.OnEllipse(radiusX, radiusY, start / Sums.Circle * 2 * Math.PI);
        var to = Sums.OnEllipse(radiusX, radiusY, (start + sweep) / Sums.Circle * 2 * Math.PI);
        double rx = radiusX * scaleX, ry = radiusY * scaleY;
        ArcByAngle(_at.X - (Math.Cos(from) * rx), _at.Y - (Math.Sin(from) * ry), rx, ry, from, to - from);
    }

    /// <summary>From one angle to another around a middle, in radians of the circle that was stretched to the ellipse.</summary>
    public void ArcByAngle(double cx, double cy, double rx, double ry, double from, double sweep)
    {
        var parts = Math.Clamp((int)Math.Ceiling(Math.Abs(sweep) / (Math.PI / 2) - 1e-6), 1, 16);
        var each = sweep / parts;
        var k = 4.0 / 3 * Math.Tan(each / 4);
        for (var i = 0; i < parts; i++)
        {
            var a = from + (i * each);
            var b = a + each;
            SKPoint P(double x, double y) => new((float)(cx + (x * rx)), (float)(cy + (y * ry)));
            Curve(P(Math.Cos(a) - (k * Math.Sin(a)), Math.Sin(a) + (k * Math.Cos(a))), P(Math.Cos(b) + (k * Math.Sin(b)), Math.Sin(b) - (k * Math.Cos(b))), P(Math.Cos(b), Math.Sin(b)));
        }
    }

    public void Close()
    {
        if (_steps.Count > 0)
        {
            _steps.Add(Step.Close());
            _at = _start;
        }
    }
}
