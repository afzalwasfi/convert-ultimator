using System.Xml.Linq;
using ConvertUltimator.Core.Converters.Documents.Layout.Shapes;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Slides.Pptx;

/// <summary>An element and the part it stands in, which its pictures count from.</summary>
/// <param name="Holder">What the colour "phClr" stands for in it.</param>
internal readonly record struct Source(XElement? Element, Part Part, SKColor? Holder = null);

/// <summary>Reads fills, lines and shadows.</summary>
internal sealed class Paints(Package package, Theme theme)
{
    private static readonly string[] Fills = ["noFill", "solidFill", "gradFill", "blipFill", "pattFill", "grpFill"];

    private readonly Dictionary<(string Name, SKColor A, SKColor B), byte[]> _recoloured = [];

    public Theme Theme { get; } = theme;

    /// <summary>The first of the elements that says something about its fill decides, even if it says "none".</summary>
    /// <param name="group">What "as the group" stands for.</param>
    public Paint? Fill(IEnumerable<Source> sources, Paint? group = null)
    {
        foreach (var source in sources)
        {
            if (source.Element?.Elements().FirstOrDefault(e => Fills.Contains(e.Name.LocalName)) is { } fill)
            {
                return One(source with { Element = fill }, group);
            }
        }

        return null;
    }

    /// <param name="source">The element of the fill itself, such as solidFill.</param>
    public Paint? One(Source source, Paint? group = null)
    {
        var fill = source.Element;
        switch (fill?.Name.LocalName)
        {
            case "solidFill":
                return Theme.Color(fill, source.Holder) is { } color ? new SolidPaint(color) : null;
            case "gradFill":
                return Gradient(source);
            case "blipFill":
                return Picture(source);
            case "pattFill":
                return new PatternPaint(fill.Text("prst") ?? "pct50", Theme.Color(fill.Kid("fgClr"), source.Holder) ?? SKColors.Black, Theme.Color(fill.Kid("bgClr"), source.Holder) ?? SKColors.White);
            case "grpFill":
                return group;
            default:
                return null;
        }
    }

    /// <summary>Each part of a line's look comes from the first element that has it.</summary>
    public Pen? Line(IReadOnlyList<Source> sources)
    {
        var there = sources.Where(s => s.Element is not null).ToList();
        var paint = Fill(there);
        if (paint is null || ShapePainter.Plain(paint) is not { } color)
        {
            return null;
        }

        var width = there.Select(s => s.Element.Points("w")).FirstOrDefault(w => w is not null) ?? 0.75f;
        var pen = new Pen(Math.Max(0, width), color) { Gradient = paint as GradientPaint };
        foreach (var s in there)
        {
            if (s.Element.Kid("prstDash") is { } preset)
            {
                pen = pen with { Dashes = Dashes(preset.Text("val")) };
                break;
            }

            if (s.Element.Kid("custDash") is { } custom)
            {
                pen = pen with { Dashes = [.. custom.Kids("ds").Take(20).SelectMany(d => new[] { d.Part("d") ?? 1, d.Part("sp") ?? 1 })] };
                break;
            }
        }

        var cap = there.Select(s => s.Element.Text("cap")).FirstOrDefault(c => c is not null);
        var join = there.Select(s => s.Element!.Elements().FirstOrDefault(e => e.Name.LocalName is "round" or "bevel" or "miter")?.Name.LocalName).FirstOrDefault(j => j is not null);
        return pen with
        {
            Cap = cap switch { "rnd" => SKStrokeCap.Round, "sq" => SKStrokeCap.Square, _ => SKStrokeCap.Butt },
            Join = join switch { "miter" => SKStrokeJoin.Miter, "bevel" => SKStrokeJoin.Bevel, _ => SKStrokeJoin.Round },
            Start = End("headEnd"),
            End = End("tailEnd"),
        };

        Arrow? End(string name)
        {
            var end = there.Select(s => s.Element.Kid(name)).FirstOrDefault(e => e is not null);
            var kind = end.Text("type") switch { "triangle" => ArrowKind.Triangle, "stealth" => ArrowKind.Stealth, "diamond" => ArrowKind.Diamond, "oval" => ArrowKind.Oval, "arrow" => ArrowKind.Open, _ => ArrowKind.None };
            return kind == ArrowKind.None ? null : new Arrow(kind, Times(end.Text("w")), Times(end.Text("len")));
        }

        static float Times(string? size) => size switch { "sm" => 2, "lg" => 5, _ => 3 };
    }

    public Shadow? Shadow(IEnumerable<Source> sources)
    {
        foreach (var source in sources)
        {
            if (source.Element.Kid("effectLst") is { } effects)
            {
                // The first list decides, also when it is empty. Shadows that are bent or stretched would look worse than none.
                if (effects.Kid("outerShdw") is not { } shadow || (shadow.Part("sy") ?? 1) is < 0.9f or > 1.1f || shadow.Whole("kx") is not (null or 0) || Theme.Color(shadow, source.Holder) is not { } color)
                {
                    return null;
                }

                var angle = shadow.Angle("dir") * MathF.PI / 180;
                var far = shadow.Points("dist") ?? 0;
                return new Shadow(color, far * MathF.Cos(angle), far * MathF.Sin(angle), Math.Clamp(shadow.Points("blurRad") ?? 0, 0, 100));
            }
        }

        return null;
    }

    public static IReadOnlyList<float> Dashes(string? name) => name switch
    {
        "dot" => [1, 3],
        "sysDot" => [1, 1],
        "dash" => [4, 3],
        "sysDash" => [3, 1],
        "lgDash" => [8, 3],
        "dashDot" => [4, 3, 1, 3],
        "sysDashDot" => [3, 1, 1, 1],
        "sysDashDotDot" => [3, 1, 1, 1, 1, 1],
        "lgDashDot" => [8, 3, 1, 3],
        "lgDashDotDot" => [8, 3, 1, 3, 1, 3],
        _ => [],
    };

    /// <summary>The crop of a picture fill.</summary>
    public static SKRect Edges(XElement? rectangle) => new(rectangle.Part("l") ?? 0, rectangle.Part("t") ?? 0, rectangle.Part("r") ?? 0, rectangle.Part("b") ?? 0);

    /// <summary>The picture of a blipFill, with its colours changed where the file asks for it.</summary>
    public (byte[] Bytes, float Opacity)? Blip(Source source)
    {
        var blip = source.Element.Kid("blip");
        var relation = source.Part.Find(blip.Relation("embed"));
        if (package.File(relation) is not { Length: > 0 } bytes)
        {
            return null;
        }

        var opacity = blip.Kid("alphaModFix") is { } faint ? Math.Clamp(faint.Part("amt") ?? 1, 0, 1) : 1;
        if (blip.Kid("duotone") is { } two && two.Elements().Take(2).Select(c => Theme.Color(new XElement("c", c), source.Holder)).ToList() is [{ } dark, { } light])
        {
            bytes = Recolour(relation!.Target, bytes, dark, light);
        }
        else if (blip.Kid("grayscl") is not null)
        {
            bytes = Recolour(relation!.Target, bytes, SKColors.Black, SKColors.White);
        }

        return (bytes, opacity);
    }

    private byte[] Recolour(string name, byte[] bytes, SKColor dark, SKColor light)
    {
        if (_recoloured.TryGetValue((name, dark, light), out var done))
        {
            return done;
        }

        // Each dot becomes a mix of two colours, by how light it was.
        var result = bytes;
        using (var image = SKBitmap.Decode(bytes))
        {
            if (image is { Width: > 0, Height: > 0 } && (long)image.Width * image.Height < 60_000_000)
            {
                const float R = 0.2126f, G = 0.7152f, B = 0.0722f;
                float[] Row(byte from, byte to) => [(to - from) / 255f * R, (to - from) / 255f * G, (to - from) / 255f * B, 0, from / 255f];
                using var filter = SKColorFilter.CreateColorMatrix([.. Row(dark.Red, light.Red), .. Row(dark.Green, light.Green), .. Row(dark.Blue, light.Blue), 0, 0, 0, 1, 0]);
                using var surface = SKSurface.Create(new SKImageInfo(image.Width, image.Height));
                using var paint = new SKPaint { ColorFilter = filter };
                surface.Canvas.Clear(SKColors.Transparent);
                surface.Canvas.DrawBitmap(image, 0, 0, SKSamplingOptions.Default, paint);
                using var snapshot = surface.Snapshot();
                using var data = image.AlphaType == SKAlphaType.Opaque ? snapshot.Encode(SKEncodedImageFormat.Jpeg, 92) : snapshot.Encode(SKEncodedImageFormat.Png, 100);
                result = data.ToArray();
            }
        }

        return _recoloured[(name, dark, light)] = result;
    }

    private GradientPaint? Gradient(Source source)
    {
        var fill = source.Element;
        var stops = fill.Kid("gsLst").Kids("gs").Take(100)
            .Select(s => (At: Math.Clamp(s.Part("pos") ?? 0, 0, 1), Color: Theme.Color(s, source.Holder)))
            .Where(s => s.Color is not null)
            .Select(s => new GradientStop(s.At, s.Color!.Value))
            .OrderBy(s => s.At)
            .ToList();
        if (stops.Count == 0)
        {
            return null;
        }

        if (fill.Kid("path") is { } path)
        {
            var to = Edges(path.Kid("fillToRect"));
            return new GradientPaint(stops)
            {
                Kind = path.Text("path") == "circle" ? GradientKind.Circle : GradientKind.Rectangle,
                Middle = new SKPoint(Math.Clamp((to.Left + 1 - to.Right) / 2, 0, 1), Math.Clamp((to.Top + 1 - to.Bottom) / 2, 0, 1)),
            };
        }

        var line = fill.Kid("lin");
        return new GradientPaint(stops) { Angle = line.Angle("ang"), Scaled = line.Flag("scaled") == true };
    }

    private PicturePaint? Picture(Source source)
    {
        if (Blip(source) is not var (bytes, opacity))
        {
            return null;
        }

        var fill = source.Element;
        var picture = new PicturePaint(bytes, Edges(fill.Kid("srcRect"))) { Opacity = opacity };
        if (fill.Kid("tile") is not { } tile)
        {
            return picture with { Inset = Edges(fill.Kid("stretch", "fillRect")) };
        }

        var corner = tile.Text("algn") ?? "tl";
        var flip = tile.Text("flip");
        return picture with
        {
            Tile = true,
            ScaleX = tile.Part("sx") ?? 1,
            ScaleY = tile.Part("sy") ?? 1,
            OffsetX = tile.Points("tx") ?? 0,
            OffsetY = tile.Points("ty") ?? 0,
            AlignX = corner is "t" or "ctr" or "b" ? 0.5f : corner.EndsWith('r') ? 1 : 0,
            AlignY = corner is "l" or "ctr" or "r" ? 0.5f : corner.StartsWith('b') ? 1 : 0,
            MirrorX = flip is "x" or "xy",
            MirrorY = flip is "y" or "xy",
        };
    }
}
