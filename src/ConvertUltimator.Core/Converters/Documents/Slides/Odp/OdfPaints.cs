using System.Xml.Linq;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Layout.Shapes;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Slides.Odp;

/// <summary>Reads fills, lines, shadows and pictures of OpenDocument files.</summary>
internal sealed class OdfPaints(ZipGuard zip, OdfStyles styles)
{
    private readonly Dictionary<string, byte[]?> _files = new(StringComparer.Ordinal);

    /// <summary>A picture inside the file. Those elsewhere are never opened.</summary>
    public byte[]? File(XElement? element)
    {
        if (element.One("office:binary-data") is { } data)
        {
            var text = data.Value;
            var bytes = new byte[(text.Length / 4 * 3) + 3];
            return Convert.TryFromBase64String(text, bytes, out var count) ? bytes[..count] : null;
        }

        var name = element.Get("xlink:href");
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }

        name = name.StartsWith("./", StringComparison.Ordinal) ? name[2..] : name;
        if (!_files.TryGetValue(name, out var file))
        {
            file = zip.Has(name) ? zip.Bytes(name) : zip.Has(Uri.UnescapeDataString(name)) ? zip.Bytes(Uri.UnescapeDataString(name)) : null;
            _files[name] = file;
        }

        return file;
    }

    /// <param name="usual">Whether shapes that say nothing about it have a fill.</param>
    public Paint? Fill(StyleChain look, bool usual, string group = "graphic-properties")
    {
        string? Get(string name) => look.Get(group, name);
        var color = Odf.Color(Get("draw:fill-color")) ?? new SKColor(0x72, 0x9F, 0xCF);
        var opacity = Math.Clamp(Odf.Percent(Get("draw:opacity")) ?? 1, 0, 1);
        switch (Get("draw:fill") ?? (usual ? "solid" : "none"))
        {
            case "solid":
                return Fade(styles.Named("opacity", Get("draw:opacity-name")), new SolidPaint(color.WithAlpha((byte)Math.Round(opacity * 255))));
            case "gradient" when styles.Named("gradient", Get("draw:fill-gradient-name")) is { } gradient:
                var made = Gradient(gradient, Stops(gradient));
                return Fade(styles.Named("opacity", Get("draw:opacity-name")), opacity < 1 ? made with { Stops = [.. made.Stops.Select(s => s with { Color = Faint(s.Color, opacity) })] } : made);
            case "hatch" when styles.Named("hatch", Get("draw:fill-hatch-name")) is { } hatch:
                return Hatch(hatch, Get("draw:fill-hatch-solid") == "true" ? color : SKColors.Transparent);
            case "bitmap" when File(styles.Named("fill-image", Get("draw:fill-image-name"))) is { Length: > 0 } bytes:
                return Bitmap(bytes, Get, opacity);
            default:
                return null;
        }
    }

    public Pen? Line(StyleChain look, bool usual, string group = "graphic-properties")
    {
        string? Get(string name) => look.Get(group, name);
        var kind = Get("draw:stroke") ?? (usual ? "solid" : "none");
        if (kind == "none")
        {
            return null;
        }

        var opacity = Odf.Percent(Get("svg:stroke-opacity")) ?? (float)(Odf.Number(Get("svg:stroke-opacity")) ?? 1);
        var width = Math.Clamp(Odf.Length(Get("svg:stroke-width")) ?? 0, 0, 1000);
        var color = Faint(Odf.Color(Get("svg:stroke-color")) ?? new SKColor(0x34, 0x65, 0xA4), Math.Clamp(opacity, 0, 1));
        var cap = Get("svg:stroke-linecap") switch { "round" => SKStrokeCap.Round, "square" => SKStrokeCap.Square, _ => SKStrokeCap.Butt };
        return new Pen(width, color)
        {
            Dashes = kind == "dash" ? Dashes(styles.Named("stroke-dash", Get("draw:stroke-dash")), width, cap == SKStrokeCap.Butt ? 0 : 1) : [],
            Cap = cap,
            Join = Get("draw:stroke-linejoin") switch { "miter" => SKStrokeJoin.Miter, "bevel" => SKStrokeJoin.Bevel, _ => SKStrokeJoin.Round },
            Start = Head("start"),
            End = Head("end"),
        };

        Arrow? Head(string end)
        {
            var name = Get("draw:marker-" + end);
            if (string.IsNullOrEmpty(name))
            {
                return null;
            }

            var marker = styles.Named("marker", name);
            var wide = Math.Clamp((Odf.Length(Get("draw:marker-" + end + "-width")) ?? (width * 3)) / Math.Max(width, ShapePainter.ArrowUnit), 1, 20);
            var view = Odf.Numbers(marker.Get("svg:viewBox"));
            var tall = view is [_, _, > 0, > 0] ? (float)Math.Clamp(view[3] / view[2], 0.3, 3) : 1;
            return new Arrow(ArrowOf(name), wide, wide * tall);
        }
    }

    public Shadow? Shadow(StyleChain look)
    {
        if (look.Graphic("draw:shadow") != "visible")
        {
            return null;
        }

        var color = Faint(Odf.Color(look.Graphic("draw:shadow-color")) ?? SKColors.Gray, Math.Clamp(Odf.Percent(look.Graphic("draw:shadow-opacity")) ?? 1, 0, 1));
        return new Shadow(color, Odf.Length(look.Graphic("draw:shadow-offset-x")) ?? 0, Odf.Length(look.Graphic("draw:shadow-offset-y")) ?? 0, Math.Clamp(Odf.Length(look.Graphic("loext:shadow-blur")) ?? 0, 0, 100));
    }

    public static SKColor Faint(SKColor color, float opacity) => color.WithAlpha((byte)Math.Round(color.Alpha * opacity));

    private static ArrowKind ArrowOf(string name) => name switch
    {
        _ when Has(name, "circle") || Has(name, "oval") => ArrowKind.Oval,
        _ when Has(name, "diamond") || Has(name, "square") => ArrowKind.Diamond,
        _ when Has(name, "stealth") || Has(name, "concave") => ArrowKind.Stealth,
        _ when Has(name, "open") || Has(name, "line_20_arrow") => ArrowKind.Open,
        _ => ArrowKind.Triangle,
    };

    private static bool Has(string text, string part) => text.Contains(part, StringComparison.OrdinalIgnoreCase);

    /// <summary>Lengths are given outright, or as parts of the line's width.</summary>
    /// <param name="ends">What round or square ends add to each dash. These files don't count them.</param>
    private static List<float> Dashes(XElement? dash, float width, float ends)
    {
        if (dash is null)
        {
            return [3, 3];
        }

        var unit = Math.Max(width, 0.25f);
        float Of(string? text, float usual) => Odf.Percent(text) ?? (Odf.Length(text) is { } length ? length / unit : usual);
        var gap = Math.Clamp(Of(dash.Get("draw:distance"), 1), 0.1f, 1000) - ends;
        var all = new List<float>();
        foreach (var kind in new[] { "draw:dots1", "draw:dots2" })
        {
            // Dots without a length are as long as the line is wide.
            var length = Math.Clamp(Of(dash.Get(kind + "-length"), 1), 0.01f, 1000) + ends;
            for (var i = 0; i < Math.Clamp(Odf.Number(dash.Get(kind)) ?? 0, 0, 10); i++)
            {
                all.AddRange([length, gap]);
            }
        }

        return all;
    }

    private static List<GradientStop> Stops(XElement gradient)
    {
        var stops = gradient.All("loext:gradient-stop").Take(100)
            .Select(s => (At: (float)Math.Clamp(Odf.Number(s.Get("svg:offset")) ?? 0, 0, 1), Color: Odf.Color(s.Get("loext:color-value"))))
            .Where(s => s.Color is not null).Select(s => new GradientStop(s.At, s.Color!.Value)).OrderBy(s => s.At).ToList();
        if (stops.Count >= 2)
        {
            return stops;
        }

        SKColor End(string name)
        {
            var color = Odf.Color(gradient.Get($"draw:{name}-color")) ?? SKColors.Black;
            return ShapePainter.Mix(SKColors.Black, color, Math.Clamp(Odf.Percent(gradient.Get($"draw:{name}-intensity")) ?? 1, 0, 1));
        }

        return [new GradientStop(0, End("start")), new GradientStop(1, End("end"))];
    }

    /// <summary>The first colour is at the top, or outside for the round kinds.</summary>
    private static GradientPaint Gradient(XElement gradient, List<GradientStop> stops)
    {
        var border = Math.Clamp(Odf.Percent(gradient.Get("draw:border")) ?? 0, 0, 0.99f);
        if (border > 0)
        {
            stops = [new GradientStop(0, stops[0].Color), .. stops.Select(s => s with { At = border + (s.At * (1 - border)) })];
        }

        var angle = Odf.Angle(gradient.Get("draw:angle")) ?? 0;
        var middle = new SKPoint(Math.Clamp(Odf.Percent(gradient.Get("draw:cx")) ?? 0.5f, 0, 1), Math.Clamp(Odf.Percent(gradient.Get("draw:cy")) ?? 0.5f, 0, 1));
        List<GradientStop> Inside() => [.. stops.Select(s => s with { At = 1 - s.At }).Reverse()];
        return gradient.Get("draw:style") switch
        {
            "axial" => new GradientPaint([.. stops.Select(s => s with { At = (1 - s.At) / 2 }).Reverse(), .. stops.Select(s => s with { At = 0.5f + (s.At / 2) })]) { Angle = Turned(90 - angle) },
            "radial" or "ellipsoid" => new GradientPaint(Inside()) { Kind = GradientKind.Circle, Middle = middle },
            "square" or "rectangular" => new GradientPaint(Inside()) { Kind = GradientKind.Rectangle, Middle = middle },
            _ => new GradientPaint(stops) { Angle = Turned(90 - angle) },
        };
    }

    private static float Turned(float angle) => ((angle % 360) + 360) % 360;

    /// <summary>Makes a fill see-through in the way a gradient of opacity says.</summary>
    private static Paint Fade(XElement? opacity, Paint paint)
    {
        if (opacity is null)
        {
            return paint;
        }

        static SKColor Grey(float part) => new((byte)Math.Round(part * 255), 0, 0);
        var stops = opacity.All("loext:opacity-stop").Take(100).Select(s => new GradientStop((float)Math.Clamp(Odf.Number(s.Get("svg:offset")) ?? 0, 0, 1), Grey((float)Math.Clamp(Odf.Number(s.Get("svg:stop-opacity")) ?? 1, 0, 1)))).OrderBy(s => s.At).ToList();
        if (stops.Count < 2)
        {
            stops = [new GradientStop(0, Grey(Math.Clamp(Odf.Percent(opacity.Get("draw:start")) ?? 1, 0, 1))), new GradientStop(1, Grey(Math.Clamp(Odf.Percent(opacity.Get("draw:end")) ?? 1, 0, 1)))];
        }

        var veil = Gradient(opacity, stops);
        if (paint is SolidPaint solid)
        {
            return veil with { Stops = [.. veil.Stops.Select(s => s with { Color = solid.Color.WithAlpha(s.Color.Red) })] };
        }

        if (paint is not GradientPaint colors)
        {
            return paint;
        }

        if (colors.Kind == veil.Kind && Math.Abs(colors.Angle - veil.Angle) < 0.5f)
        {
            var places = colors.Stops.Concat(veil.Stops).Select(s => s.At).Distinct().Order();
            return colors with { Stops = [.. places.Select(at => new GradientStop(at, At(colors.Stops, at).WithAlpha(At(veil.Stops, at).Red)))] };
        }

        // Two gradients that go different ways can't be told in one; the mean is close.
        var mean = (byte)veil.Stops.Average(s => s.Color.Red);
        return colors with { Stops = [.. colors.Stops.Select(s => s with { Color = s.Color.WithAlpha(mean) })] };
    }

    private static SKColor At(IReadOnlyList<GradientStop> stops, float at)
    {
        var next = stops.FirstOrDefault(s => s.At >= at, stops[^1]);
        var last = stops.LastOrDefault(s => s.At <= at, stops[0]);
        return next.At <= last.At ? next.Color : ShapePainter.Mix(last.Color, next.Color, (at - last.At) / (next.At - last.At));
    }

    /// <summary>Lines at a distance, shown as the closest pattern of Office.</summary>
    private static PatternPaint Hatch(XElement hatch, SKColor back)
    {
        var angle = Turned(Odf.Angle(hatch.Get("draw:rotation")) ?? 0) % 180;
        var wide = (Odf.Length(hatch.Get("draw:distance")) ?? 0) > 4;
        var crossed = hatch.Get("draw:style") is "double" or "triple";
        var level = angle is < 22.5f or > 157.5f;
        var upright = angle is > 67.5f and < 112.5f;
        var name = (crossed, level || upright) switch
        {
            (true, true) => wide ? "lgGrid" : "smGrid",
            (true, false) => "openDmnd",
            (false, true) => (wide, upright) switch { (true, true) => "vert", (true, false) => "horz", (false, true) => "narVert", _ => "narHorz" },
            _ => angle < 90 ? (wide ? "wdUpDiag" : "ltUpDiag") : (wide ? "wdDnDiag" : "ltDnDiag"),
        };
        return new PatternPaint(name, Odf.Color(hatch.Get("draw:color")) ?? SKColors.Black, back);
    }

    private static PicturePaint Bitmap(byte[] bytes, Func<string, string?> get, float opacity)
    {
        var paint = new PicturePaint(bytes) { Opacity = opacity };
        var repeat = get("style:repeat") ?? "repeat";
        if (repeat == "stretch" || ShapePainter.Picture(bytes) is not { Width: > 0, Height: > 0 } picture)
        {
            return paint;
        }

        float Scale(string name, float own) => Odf.Length(get(name)) is { } size and > 0 ? size / own : 1;
        var corner = get("draw:fill-image-ref-point") ?? "center";
        return paint with
        {
            Tile = true,
            ScaleX = Scale("draw:fill-image-width", picture.Width),
            ScaleY = Scale("draw:fill-image-height", picture.Height),
            OffsetX = (Odf.Percent(get("draw:fill-image-ref-point-x")) ?? 0) * picture.Width * Scale("draw:fill-image-width", picture.Width),
            OffsetY = (Odf.Percent(get("draw:fill-image-ref-point-y")) ?? 0) * picture.Height * Scale("draw:fill-image-height", picture.Height),
            AlignX = corner.EndsWith("left", StringComparison.Ordinal) ? 0 : corner.EndsWith("right", StringComparison.Ordinal) ? 1 : 0.5f,
            AlignY = corner.StartsWith("top", StringComparison.Ordinal) ? 0 : corner.StartsWith("bottom", StringComparison.Ordinal) ? 1 : 0.5f,
        };
    }
}
