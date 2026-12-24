using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Layout.Shapes;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Old.Art;

/// <summary>WordArt: words whose letters are stretched and bent to fill a shape.</summary>
internal static class ArtWords
{
    private const int MostLetters = 2000;
    private const float Size = 100;

    /// <summary>The words of a shape, or null when it has none of this kind.</summary>
    public static string? Of(ArtShape shape) => shape.Type is >= 136 and <= 175 || shape.Settings.Is(0xFF, 14, false) ? shape.Settings.Text(0xC0) : null;

    /// <summary>The outlines of the letters as the form of a shape of this size.</summary>
    public static PathOutline? Outline(ArtShape shape, string words, float width, float height)
    {
        if (!(width > 0) || !(height > 0))
        {
            return null;
        }

        var own = shape.Settings;
        words = words.Length > MostLetters ? words[..MostLetters] : words;
        var lines = words.Replace("\r\n", "\n", StringComparison.Ordinal).Split(['\r', '\n', '\v'], StringSplitOptions.RemoveEmptyEntries);
        var face = FontBook.Find(own.Text(0xC5) ?? "Arial Black", own.Is(0xFF, 5, false), own.Is(0xFF, 4, false));
        using var font = new SKFont(face, Size);
        var spacing = Math.Clamp(own.Fixed(0xC4, 1), 0, 5);
        var paths = new List<(SKPath Path, float Width)>();
        var steps = new List<Step>();
        try
        {
            foreach (var line in lines)
            {
                var x = 0f;
                var path = Paths.Make(
                    p =>
                    {
                        foreach (var rune in line.EnumerateRunes())
                        {
                            var glyph = font.GetGlyph(rune.Value);
                            using var letter = font.GetGlyphPath(glyph);
                            if (letter is not null)
                            {
                                p.AddPath(letter, x, 0);
                            }

                            x += font.GetGlyphWidths([glyph])[0] * spacing;
                        }
                    },
                    null,
                    SKPathFillType.Winding);
                paths.Add((path, Math.Max(1, x)));
            }

            if (paths.Count == 0 || paths.All(p => p.Path.IsEmpty))
            {
                return null;
            }

            // Every line is as wide as the shape when they are stretched, or as the widest one otherwise.
            var most = paths.Max(p => p.Width);
            var side = own.Get(0xC2, 1);
            var high = font.Spacing;
            using var all = Paths.Make(
                p =>
                {
                    for (var i = 0; i < paths.Count; i++)
                    {
                        var (path, wide) = paths[i];
                        var room = most - wide;
                        var stretch = side == 0 ? most / wide : 1;
                        var left = side switch { 1 => room / 2, 3 => room, _ => 0 };
                        using var moved = path.Moved(SKMatrix.CreateScaleTranslation(stretch, 1, left, i * high));
                        p.AddPath(moved);
                    }
                },
                null,
                SKPathFillType.Winding);
            var bounds = all.TightBounds;
            if (!(bounds.Width > 0) || !(bounds.Height > 0))
            {
                return null;
            }

            using var unit = all.Moved(SKMatrix.CreateTranslation(-bounds.Left, -bounds.Top).PostConcat(SKMatrix.CreateScale(1 / bounds.Width, 1 / bounds.Height)));
            steps = ArtForms.Steps(unit);
        }
        finally
        {
            foreach (var (path, _) in paths)
            {
                path.Dispose();
            }
        }

        if (Bend(shape) is { } bend)
        {
            steps = Bent(steps, bend);
        }

        return new PathOutline([new OutlinePath(steps, 1, 1)]);
    }

    /// <summary>Where a point of the straight words goes. Both count from 0 to 1.</summary>
    private static Func<SKPoint, SKPoint>? Bend(ArtShape shape)
    {
        float Handle(int index, float usual) => shape.Settings.Get(0x147 + index) is { } own ? (int)own / 21600f : usual;

        // Most forms have an upper and a lower edge, and the letters stand in between.
        Func<SKPoint, SKPoint> Between(Func<float, float> top, Func<float, float> bottom) => p => new SKPoint(p.X, top(p.X) + (p.Y * (bottom(p.X) - top(p.X))));
        Func<SKPoint, SKPoint> Sides(Func<float, float> left, Func<float, float> right) => p => new SKPoint(left(p.Y) + (p.X * (right(p.Y) - left(p.Y))), p.Y);
        static float Tent(float x) => 1 - Math.Abs((2 * x) - 1);
        static float Bow(float x) => 1 - (((2 * x) - 1) * ((2 * x) - 1));
        static float Wave(float x, float times) => MathF.Sin(x * MathF.PI * 2 * times);
        switch (shape.Type)
        {
            case 137:
                var stop = Handle(0, 0.222f);
                float Edge(float x) => x < 0.25f ? stop * (1 - (4 * x)) : x > 0.75f ? stop * ((4 * x) - 3) : 0;
                return Between(Edge, x => 1 - Edge(x));
            case 138:
                var up = Handle(0, 0.5f);
                return Between(x => up * (1 - Tent(x)), _ => 1);
            case 139:
                var low = 1 - Handle(0, 0.5f);
                return Between(_ => 0, x => 1 - (low * (1 - Tent(x))));
            case 140:
                var peak = Handle(0, 0.25f);
                return Between(x => peak * (1 - Tent(x)), x => 1 - (peak * Tent(x)));
            case 141:
                var dip = 1 - Handle(0, 0.75f);
                return Between(x => dip * Tent(x), x => 1 - (dip * (1 - Tent(x))));
            case 142 or 143 or 146 or 150:
                return Round(-180, 360, 0.55f);
            case 144 or 148:
                return Round(-180, 180, shape.Type == 144 ? 0.7f : 0.5f);
            case 145 or 149:
                return Round(180, -180, shape.Type == 145 ? 0.7f : 0.5f);
            case 152:
                return Between(x => 0.45f * (1 - MathF.Sin(x * MathF.PI / 2)), x => 1 - (0.25f * MathF.Sin(x * MathF.PI)));
            case 153:
                return Between(x => 0.45f * (1 - MathF.Cos(x * MathF.PI / 2)), x => 1 - (0.25f * MathF.Sin(x * MathF.PI)));
            case 154:
                return Between(x => 0.42f * (1 - x), x => 1 - (0.25f * x));
            case 155:
                return Between(x => 0.42f * x, x => 0.75f + (0.25f * x));
            case 156:
                var wave = Handle(0, 0.13f);
                return Between(x => wave * (1 - Wave(x, 1)), x => 1 - (wave * (1 + Wave(x, 1))));
            case 157:
                var other = Handle(0, 0.13f);
                return Between(x => other * (1 + Wave(x, 1)), x => 1 - (other * (1 - Wave(x, 1))));
            case 158:
                var twice = Handle(0, 0.065f);
                return Between(x => twice * (1 - Wave(x, 2)), x => 1 - (twice * (1 + Wave(x, 2))));
            case 159:
                var again = Handle(0, 0.065f);
                return Between(x => again * (1 + Wave(x, 2)), x => 1 - (again * (1 - Wave(x, 2))));
            case 160:
                var swell = Handle(0, 0.137f);
                return Between(x => swell * (1 - Bow(x)), x => 1 - (swell * (1 - Bow(x))));
            case 161:
                var pinch = Handle(0, 0.265f);
                return Between(x => pinch * Bow(x), x => 1 - (pinch * Bow(x)));
            case 162:
                var under = 1 - Handle(0, 0.68f);
                return Between(_ => 0, x => 1 - (under * (1 - Bow(x))));
            case 163:
                var beneath = 1 - Handle(0, 0.68f);
                return Between(_ => 0, x => 1 - (beneath * Bow(x)));
            case 164:
                var above = Handle(0, 0.32f);
                return Between(x => above * (1 - Bow(x)), _ => 1);
            case 165:
                var over = Handle(0, 0.32f);
                return Between(x => over * Bow(x), _ => 1);
            case 168:
                var right = Handle(0, 0.333f);
                return Between(x => right * x, x => 1 - (right * x));
            case 169:
                var left = Handle(0, 0.333f);
                return Between(x => left * (1 - x), x => 1 - (left * (1 - x)));
            case 170:
                var top = Handle(0, 0.333f);
                return Sides(y => top * (1 - y), y => 1 - (top * (1 - y)));
            case 171:
                var bottom = Handle(0, 0.333f);
                return Sides(y => bottom * y, y => 1 - (bottom * y));
            case 172:
                var rise = Handle(0, 0.556f);
                return Between(x => rise * (1 - x), x => 1 - (rise * x));
            case 173:
                var fall = 1 - Handle(0, 0.444f);
                return Between(x => fall * x, x => 1 - (fall * (1 - x)));
            case 174:
                var can = 1 - Handle(0, 0.857f);
                return Between(x => can * (1 - Bow(x)), x => 1 - (can * Bow(x)));
            case 175:
                var tin = Handle(0, 0.143f);
                return Between(x => tin * Bow(x), x => 1 - (tin * (1 - Bow(x))));
            default:
                return null;
        }

        // On an ellipse: the feet of the letters stand on the inner one, their heads reach the outer one.
        static Func<SKPoint, SKPoint> Round(float from, float sweep, float inner) => p =>
        {
            var angle = (from + (p.X * sweep)) * MathF.PI / 180;
            var far = sweep > 0 ? 1 - (p.Y * (1 - inner)) : inner + (p.Y * (1 - inner));
            var half = Math.Abs(sweep) < 200;
            var y = MathF.Sin(angle) * far;
            return new SKPoint((1 + (MathF.Cos(angle) * far)) / 2, half ? sweep > 0 ? 1 + y : y : (1 + y) / 2);
        };
    }

    /// <summary>Straight lines have to bend as well, so everything is cut into short pieces.</summary>
    private static List<Step> Bent(List<Step> steps, Func<SKPoint, SKPoint> bend)
    {
        var result = new List<Step>();
        SKPoint last = default, start = default;
        void To(SKPoint to)
        {
            var parts = Math.Clamp((int)MathF.Ceiling(Math.Max(Math.Abs(to.X - last.X), Math.Abs(to.Y - last.Y)) / 0.02f), 1, 50);
            for (var i = 1; i <= parts; i++)
            {
                result.Add(new Step(StepKind.Line, bend(new SKPoint(last.X + ((to.X - last.X) * i / parts), last.Y + ((to.Y - last.Y) * i / parts)))));
            }

            last = to;
        }

        foreach (var step in steps)
        {
            switch (step.Kind)
            {
                case StepKind.Move:
                    result.Add(new Step(StepKind.Move, bend(step.A)));
                    last = start = step.A;
                    break;
                case StepKind.Line:
                    To(step.A);
                    break;
                case StepKind.Curve:
                    var from = last;
                    for (var i = 1; i <= 6; i++)
                    {
                        float t = i / 6f, u = 1 - t;
                        To(new SKPoint(
                            (u * u * u * from.X) + (3 * u * u * t * step.A.X) + (3 * u * t * t * step.B.X) + (t * t * t * step.C.X),
                            (u * u * u * from.Y) + (3 * u * u * t * step.A.Y) + (3 * u * t * t * step.B.Y) + (t * t * t * step.C.Y)));
                    }

                    break;
                case StepKind.Close:
                    To(start);
                    result.Add(Step.Close());
                    break;
            }
        }

        return result;
    }
}
