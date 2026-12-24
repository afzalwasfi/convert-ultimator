using System.Xml.Linq;
using ConvertUltimator.Core.Converters.Documents.Layout.Shapes;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Slides.Odp;

/// <summary>The outlines of OpenDocument shapes.</summary>
internal static class OdfForms
{
    private const int MostSteps = 200_000;
    private const float ToHundredths = 2540 / 72f;

    /// <summary>A shape that is described by formulas, as LibreOffice has most of its shapes.</summary>
    /// <param name="upright">Its text must not turn with a shape that is upside down.</param>
    public static (Outline Outline, bool FlipX, bool FlipY) Custom(XElement? geometry, SKSize size, bool upright)
    {
        if (geometry is null)
        {
            return (Outline.Box, false, false);
        }

        var (flipX, flipY) = (geometry.Get("draw:mirror-horizontal") == "true", geometry.Get("draw:mirror-vertical") == "true");
        if (!(flipY && upright) && Preset(geometry, size) is { } preset)
        {
            return (preset, flipX, flipY);
        }

        return (Drawn(geometry, size, flipX, flipY), false, false);
    }

    /// <summary>Those that Office has too keep their name, so they can be written that way again.</summary>
    private static PresetOutline? Preset(XElement geometry, SKSize size)
    {
        var type = geometry.Get("draw:type") ?? string.Empty;
        var changes = Odf.Numbers(geometry.Get("draw:modifiers"));
        switch (type)
        {
            case "rectangle":
                return new PresetOutline("rect");
            case "ellipse":
                return new PresetOutline("ellipse");
            case "round-rectangle" when Odf.Numbers(geometry.Get("svg:viewBox")) is [_, _, 21600, 21600]:
                return new PresetOutline("roundRect", new Dictionary<string, double> { ["adj"] = Math.Clamp(changes.FirstOrDefault(3600), 0, 10800) / 21600 * 100_000 });
            case ['o', 'o', 'x', 'm', 'l', '-', .. var name] when PresetForms.Has(name) && size is { Width: > 0, Height: > 0 }:
                var usual = PresetForms.Usual(name);
                if (changes.Count == 0 || usual.Count == 0)
                {
                    return new PresetOutline(name);
                }

                return usual.Count == changes.Count ? new PresetOutline(name, usual.Zip(changes).ToDictionary(p => p.First.Name, p => p.Second, StringComparer.Ordinal)) : null;
            default:
                return null;
        }
    }

    private static PathOutline Drawn(XElement geometry, SKSize size, bool flipX, bool flipY)
    {
        double wide = Math.Max(size.Width, 0.01) * ToHundredths, high = Math.Max(size.Height, 0.01) * ToHundredths;
        var view = Odf.Numbers(geometry.Get("svg:viewBox"));
        var (left, top) = view.Count == 4 ? (view[0], view[1]) : (0, 0);
        var (width, height) = (view.Count == 4 && view[2] > 0 ? view[2] : wide, view.Count == 4 && view[3] > 0 ? view[3] : high);
        var sums = new OdfSums(geometry, wide, high, left, top, width, height);

        // Each part of a shape out of an Office file can count in a size of its own.
        var parts = Odf.Numbers(geometry.Get("drawooo:sub-view-size"));

        // Shapes with stretch points keep the form of their corners when they get wider or higher.
        double keepX = Odf.Number(geometry.Get("draw:path-stretchpoint-x")) ?? 0, keepY = Odf.Number(geometry.Get("draw:path-stretchpoint-y")) ?? 0;
        double moreX = 0, moreY = 0;
        if (keepX > 0 && wide / width > high / height)
        {
            moreX = (wide * height / high) - width;
        }
        else if (keepY > 0 && high / height > wide / width)
        {
            moreY = (high * width / wide) - height;
        }

        SKPoint Map(double x, double y)
        {
            x = x - left + (moreX > 0 && x > keepX ? moreX : 0);
            y = y - top + (moreY > 0 && y > keepY ? moreY : 0);
            var point = new SKPoint((float)(x / (width + moreX) * size.Width), (float)(y / (height + moreY) * size.Height));
            return new SKPoint(flipX ? size.Width - point.X : point.X, flipY ? size.Height - point.Y : point.Y);
        }

        SKRect? text = null;
        if ((geometry.Get("draw:text-areas") ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries) is { Length: >= 4 } areas && size is { Width: > 0, Height: > 0 })
        {
            var (a, b) = (Map(sums[areas[0]], sums[areas[1]]), Map(sums[areas[2]], sums[areas[3]]));
            var area = new SKRect(Math.Min(a.X, b.X) / size.Width, Math.Min(a.Y, b.Y) / size.Height, Math.Max(a.X, b.X) / size.Width, Math.Max(a.Y, b.Y) / size.Height);
            text = area is { Width: > 0, Height: > 0 } ? area : null;
        }

        SKPoint Own(int part, double x, double y) => (part * 2) + 1 < parts.Count && parts[part * 2] > 0 && parts[(part * 2) + 1] > 0
            ? Map(left + (x / parts[part * 2] * width), top + (y / parts[(part * 2) + 1] * height))
            : Map(x, y);

        return new PathOutline(Paths(geometry.Get("drawooo:enhanced-path") ?? geometry.Get("draw:enhanced-path") ?? string.Empty, sums, size, Own)) { TextArea = text };
    }

    private static List<OutlinePath> Paths(string text, OdfSums sums, SKSize size, Func<int, double, double, SKPoint> map)
    {
        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var paths = new List<OutlinePath>();
        var draw = new PathDrawer();
        bool filled = true, stroked = true;
        var tone = 0f;
        var at = 0;

        var part = 0;
        void End()
        {
            if (draw.Steps.Count > 0)
            {
                paths.Add(new OutlinePath([.. draw.Steps.Select(s => s with { A = map(part, s.A.X, s.A.Y), B = map(part, s.B.X, s.B.Y), C = map(part, s.C.X, s.C.Y) })], Math.Max(size.Width, 0.001f), Math.Max(size.Height, 0.001f)) { Filled = filled, Stroked = stroked, Tone = tone });
            }

            (draw, filled, stroked, tone) = (new PathDrawer(), true, true, 0);
            part++;
        }

        static bool IsCommand(string word) => word is [>= 'A' and <= 'Z'];
        while (at < words.Length)
        {
            var command = words[at++];
            switch (command)
            {
                case "N": End(); continue;
                case "Z": draw.Close(); continue;
                case "F": filled = false; continue;
                case "S": stroked = false; continue;
                case "H": tone = -0.4f; continue;
                case "I": tone = -0.2f; continue;
                case "J": tone = 0.4f; continue;
                case "K": tone = 0.2f; continue;
            }

            var needs = command switch { "M" or "L" or "X" or "Y" => 2, "Q" or "G" => 4, "C" or "T" or "U" => 6, "A" or "B" or "V" or "W" => 8, _ => 0 };
            var sideways = command == "X";
            while (needs > 0 && at + needs <= words.Length && !IsCommand(words[at]) && draw.Steps.Count < MostSteps)
            {
                var v = new float[needs];
                for (var i = 0; i < needs; i++)
                {
                    v[i] = (float)sums[words[at++]];
                }

                Step(draw, command, v, sideways);
                sideways = !sideways;
                command = command == "M" ? "L" : command;
            }

            // Values that belong to nothing.
            while (at < words.Length && !IsCommand(words[at]))
            {
                at++;
            }
        }

        End();
        return paths;
    }

    private static void Step(PathDrawer draw, string command, float[] v, bool sideways)
    {
        const float Round = 0.5522847f;
        switch (command)
        {
            case "M": draw.Move(v[0], v[1]); break;
            case "L": draw.Line(v[0], v[1]); break;
            case "C": draw.Curve(new SKPoint(v[0], v[1]), new SKPoint(v[2], v[3]), new SKPoint(v[4], v[5])); break;
            case "Q": draw.Quad(new SKPoint(v[0], v[1]), new SKPoint(v[2], v[3])); break;
            case "G": draw.Arc(v[0], v[1], v[2] / 360 * Sums.Circle, v[3] / 360 * Sums.Circle); break;
            case "X" or "Y":
                // A quarter of an ellipse that sets out sideways or up and down.
                var from = draw.At;
                var (dx, dy) = (v[0] - from.X, v[1] - from.Y);
                var to = new SKPoint(v[0], v[1]);
                draw.Curve(
                    sideways ? new SKPoint(from.X + (Round * dx), from.Y) : new SKPoint(from.X, from.Y + (Round * dy)),
                    sideways ? new SKPoint(to.X, to.Y - (Round * dy)) : new SKPoint(to.X - (Round * dx), to.Y),
                    to);
                break;
            case "T" or "U":
                var (start, sweep) = (v[4] * Math.PI / 180, (v[5] - v[4]) * Math.PI / 180);
                sweep = Math.Abs(sweep) >= 2 * Math.PI ? 2 * Math.PI : sweep < 0 ? sweep + (2 * Math.PI) : sweep;
                Begin(draw, command == "U", v[0] + (Math.Cos(start) * v[2]), v[1] + (Math.Sin(start) * v[3]));
                draw.ArcByAngle(v[0], v[1], v[2], v[3], start, sweep);
                break;
            default:
                double cx = (v[0] + v[2]) / 2, cy = (v[1] + v[3]) / 2, rx = Math.Abs(v[2] - v[0]) / 2, ry = Math.Abs(v[3] - v[1]) / 2;
                if (rx == 0 || ry == 0)
                {
                    break;
                }

                double a = Math.Atan2((v[5] - cy) / ry, (v[4] - cx) / rx), b = Math.Atan2((v[7] - cy) / ry, (v[6] - cx) / rx);
                var clockwise = command is "V" or "W";
                var way = clockwise ? b - a : a - b;
                way = way <= 1e-9 ? way + (2 * Math.PI) : way;
                Begin(draw, command is "B" or "V", cx + (Math.Cos(a) * rx), cy + (Math.Sin(a) * ry));
                draw.ArcByAngle(cx, cy, rx, ry, a, clockwise ? way : -way);
                break;
        }
    }

    private static void Begin(PathDrawer draw, bool apart, double x, double y)
    {
        if (apart || draw.Steps.Count == 0)
        {
            draw.Move((float)x, (float)y);
        }
        else
        {
            draw.Line((float)x, (float)y);
        }
    }

    /// <summary>A path in the words of SVG, in a box of its own that is stretched over the shape.</summary>

    public static PathOutline? Svg(string? path, string? viewBox, bool filled, out SKRect reach)
    {
        reach = default;
        using var parsed = string.IsNullOrWhiteSpace(path) ? null : SKPath.ParseSvgPathData(path);
        if (parsed is null || parsed.VerbCount is 0 or > MostSteps)
        {
            return null;
        }

        var view = Odf.Numbers(viewBox);
        reach = parsed.TightBounds;
        var box = view.Count == 4 ? SKRect.Create((float)view[0], (float)view[1], (float)view[2], (float)view[3]) : reach;
        return new PathOutline([Steps(parsed, box, filled)]);
    }

    public static PathOutline Points(string? points, string? viewBox, bool closed)
    {
        var numbers = Odf.Numbers(points);
        var view = Odf.Numbers(viewBox);
        var box = view.Count == 4 ? SKRect.Create((float)view[0], (float)view[1], (float)view[2], (float)view[3]) : default;
        var steps = new List<Step>();
        for (var i = 0; i + 1 < numbers.Count && steps.Count < MostSteps; i += 2)
        {
            var (x, y) = ((float)numbers[i] - box.Left, (float)numbers[i + 1] - box.Top);
            steps.Add(i == 0 ? Layout.Shapes.Step.Move(x, y) : Layout.Shapes.Step.Line(x, y));
        }

        if (closed)
        {
            steps.Add(Layout.Shapes.Step.Close());
        }

        return new PathOutline([new OutlinePath(steps, box.Width, box.Height) { Filled = closed }]);
    }

    /// <summary>A star or a shape with equal sides.</summary>
    public static PathOutline Regular(int corners, bool concave, float sharpness)
    {
        corners = Math.Clamp(corners, 3, 1000);
        var steps = new List<Step>();
        var count = concave ? corners * 2 : corners;
        for (var i = 0; i < count; i++)
        {
            var (sin, cos) = Math.SinCos((i * 2 * Math.PI / count) - (Math.PI / 2));
            var far = concave && i % 2 == 1 ? Math.Clamp(1 - sharpness, 0, 1) : 1;
            var (x, y) = ((float)(500 + (cos * far * 500)), (float)(500 + (sin * far * 500)));
            steps.Add(i == 0 ? Layout.Shapes.Step.Move(x, y) : Layout.Shapes.Step.Line(x, y));
        }

        return new PathOutline([new OutlinePath([.. steps, Layout.Shapes.Step.Close()], 1000, 1000)]);
    }

    /// <summary>Part of an ellipse: "section" is a slice of cake, "cut" is cut off straight and "arc" is only the line.</summary>
    public static PathOutline Round(string kind, float start, float end)
    {
        // The angles go against the clock.
        var sweep = end - start;
        sweep = sweep <= 0 ? sweep + 360 : sweep;
        var draw = new PathDrawer();
        var from = -start * Math.PI / 180;
        draw.Move((float)(500 + (Math.Cos(from) * 500)), (float)(500 + (Math.Sin(from) * 500)));
        draw.ArcByAngle(500, 500, 500, 500, from, -sweep * Math.PI / 180);
        if (kind == "section")
        {
            draw.Line(500, 500);
        }

        if (kind != "arc")
        {
            draw.Close();
        }

        return new PathOutline([new OutlinePath(draw.Steps, 1000, 1000) { Filled = kind != "arc" }]);
    }

    private static OutlinePath Steps(SKPath path, SKRect box, bool filled)
    {
        var steps = new List<Step>();
        using var parts = path.CreateRawIterator();
        var p = new SKPoint[4];
        SKPoint P(SKPoint point) => new(point.X - box.Left, point.Y - box.Top);
        void Quad(SKPoint from, SKPoint by, SKPoint to) => steps.Add(Layout.Shapes.Step.Curve(
            P(new SKPoint(from.X + ((by.X - from.X) * 2 / 3), from.Y + ((by.Y - from.Y) * 2 / 3))),
            P(new SKPoint(to.X + ((by.X - to.X) * 2 / 3), to.Y + ((by.Y - to.Y) * 2 / 3))),
            P(to)));
        for (var verb = parts.Next(p); verb != SKPathVerb.Done; verb = parts.Next(p))
        {
            switch (verb)
            {
                case SKPathVerb.Move: steps.Add(Layout.Shapes.Step.Move(P(p[0]).X, P(p[0]).Y)); break;
                case SKPathVerb.Line: steps.Add(Layout.Shapes.Step.Line(P(p[1]).X, P(p[1]).Y)); break;
                case SKPathVerb.Quad: Quad(p[0], p[1], p[2]); break;
                case SKPathVerb.Conic:
                    var quads = SKPath.ConvertConicToQuads(p[0], p[1], p[2], parts.ConicWeight(), 2);
                    for (var i = 0; i + 2 < quads.Length; i += 2)
                    {
                        Quad(quads[i], quads[i + 1], quads[i + 2]);
                    }

                    break;
                case SKPathVerb.Cubic: steps.Add(Layout.Shapes.Step.Curve(P(p[1]), P(p[2]), P(p[3]))); break;
                case SKPathVerb.Close: steps.Add(Layout.Shapes.Step.Close()); break;
            }
        }

        return new OutlinePath(steps, Math.Max(box.Width, 0.001f), Math.Max(box.Height, 0.001f)) { Filled = filled };
    }
}
