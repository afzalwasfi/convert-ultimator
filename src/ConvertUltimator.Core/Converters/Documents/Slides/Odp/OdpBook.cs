using System.Globalization;
using System.Xml.Linq;
using ConvertUltimator.Core.Converters.Documents.Layout.Shapes;
using ConvertUltimator.Core.Converters.Documents.TextFiles;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Slides.Odp;

/// <summary>Makes elements and values of OpenDocument files.</summary>
internal static class Out
{
    /// <summary>Null values are left out.</summary>
    public static XElement E(string name, params object?[] content) => new(Odf.Name(name), content);

    public static XAttribute? At(string name, string? value) => value is null ? null : new XAttribute(Odf.Name(name), DocumentText.Clean(value));

    public static string Points(double points) => (double.IsFinite(points) ? Math.Clamp(points, -160_000, 160_000) : 0).ToString("0.###", CultureInfo.InvariantCulture) + "pt";

    public static string Percent(double part) => ((double.IsFinite(part) ? Math.Clamp(part, -1000, 1000) : 0) * 100).ToString("0.##", CultureInfo.InvariantCulture) + "%";

    public static string Number(double number) => (double.IsFinite(number) ? number : 0).ToString("0.######", CultureInfo.InvariantCulture);

    public static string Color(SKColor color) => $"#{color.Red:x2}{color.Green:x2}{color.Blue:x2}";
}

/// <summary>The styles of one file, each written only once. In OpenDocument every look has a name.</summary>
internal sealed class StyleShelf(string prefix)
{
    private readonly Dictionary<string, string> _names = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _counts = new(StringComparer.Ordinal);
    private readonly List<XElement> _styles = [];

    public IReadOnlyList<XElement> Styles => _styles;

    /// <summary>A style of a family such as "graphic" or "text".</summary>
    public string Style(string family, string start, params object?[] content) => Keep(Out.E("style:style", Out.At("style:family", family), content), "style:name", start);

    /// <param name="attribute">What holds the name.</param>
    public string Keep(XElement style, string attribute, string start)
    {
        var key = style.ToString(SaveOptions.DisableFormatting);
        if (!_names.TryGetValue(key, out var name))
        {
            _counts[start] = _counts.GetValueOrDefault(start) + 1;
            _names[key] = name = prefix + start + _counts[start].ToString(CultureInfo.InvariantCulture);
            style.SetAttributeValue(Odf.Name(attribute), name);
            _styles.Add(style);
        }

        return name;
    }
}

/// <summary>Writes fills, lines and shadows as values of a style.</summary>
/// <param name="common">For gradients, pictures and arrow heads, which slides and master pages share.</param>
internal sealed class OdpPaints(StyleShelf common, SlideMedia media)
{
    public IEnumerable<XAttribute?> Fill(Paint? paint)
    {
        switch (paint)
        {
            case SolidPaint solid:
                return [Out.At("draw:fill", "solid"), Out.At("draw:fill-color", Out.Color(solid.Color)), solid.Color.Alpha == 255 ? null : Out.At("draw:opacity", Out.Percent(solid.Color.Alpha / 255.0))];
            case GradientPaint { Stops.Count: 1 } one:
                return Fill(new SolidPaint(one.Stops[0].Color));
            case GradientPaint { Stops.Count: > 1 } gradient:
                return Gradient(gradient);
            case PatternPaint pattern:
                return Tiled(Pattern(pattern), 6, 6, new PicturePaint([]) { Tile = true });
            case PicturePaint picture:
                return Picture(picture);
            default:
                return [Out.At("draw:fill", "none")];
        }
    }

    private IEnumerable<XAttribute?> Gradient(GradientPaint gradient)
    {
        // The first colour is outside for the round kinds, the other way round than in Office. Straight ones begin at the top and turn against the clock.
        var stops = gradient.Stops.OrderBy(s => s.At).ToList();
        var straight = gradient.Kind == GradientKind.Linear;
        if (!straight)
        {
            stops = [.. stops.Select(s => s with { At = 1 - s.At }).Reverse()];
        }

        var form = new[]
        {
            Out.At("draw:style", gradient.Kind switch { GradientKind.Circle => "radial", GradientKind.Rectangle => "rectangular", _ => "linear" }),
            straight ? null : Out.At("draw:cx", Out.Percent(gradient.Middle.X)), straight ? null : Out.At("draw:cy", Out.Percent(gradient.Middle.Y)),
            Out.At("draw:angle", straight ? Out.Number(((90 - gradient.Angle) % 360 + 360) % 360) + "deg" : "0deg"), Out.At("draw:border", "0%"),
        };
        var colors = common.Keep(Out.E("draw:gradient", form,
            Out.At("draw:start-color", Out.Color(stops[0].Color)), Out.At("draw:end-color", Out.Color(stops[^1].Color)), Out.At("draw:start-intensity", "100%"), Out.At("draw:end-intensity", "100%"),
            stops.Select(s => Out.E("loext:gradient-stop", Out.At("svg:offset", Out.Number(s.At)), Out.At("loext:color-type", "rgb"), Out.At("loext:color-value", Out.Color(s.Color))))), "draw:name", "Gradient");
        yield return Out.At("draw:fill", "gradient");
        yield return Out.At("draw:fill-gradient-name", colors);
        if (stops.Any(s => s.Color.Alpha < 255))
        {
            yield return Out.At("draw:opacity-name", common.Keep(Out.E("draw:opacity", form,
                Out.At("draw:start", Out.Percent(stops[0].Color.Alpha / 255.0)), Out.At("draw:end", Out.Percent(stops[^1].Color.Alpha / 255.0)),
                stops.Select(s => Out.E("loext:opacity-stop", Out.At("svg:offset", Out.Number(s.At)), Out.At("svg:stop-opacity", Out.Number(s.Color.Alpha / 255.0))))), "draw:name", "Opacity"));
        }
    }

    private MediaFile Pattern(PatternPaint pattern) => media.Drawn(new SKSize(48, 48), (page, area) => page.Add(canvas =>
    {
        using var tile = Patterns.Tile(pattern);
        using var image = SKImage.FromBitmap(tile);
        canvas.DrawImage(image, area, new SKSamplingOptions(SKFilterMode.Nearest));
    }));

    private IEnumerable<XAttribute?> Picture(PicturePaint picture)
    {
        if (picture.Tile)
        {
            return ShapePainter.Picture(picture.Bytes) is { } own && media.Add(picture.Bytes, picture.Crop) is { } tile
                ? Tiled(tile, own.Width * Math.Abs(picture.ScaleX) * (1 - picture.Crop.Left - picture.Crop.Right), own.Height * Math.Abs(picture.ScaleY) * (1 - picture.Crop.Top - picture.Crop.Bottom), picture)
                : Fill(null);
        }

        // A picture that reaches over the edges of its shape is the same as one that is cut off.
        var (inset, crop) = (picture.Inset, picture.Crop);
        if (inset != default && 1 - inset.Left - inset.Right > 0.01f && 1 - inset.Top - inset.Bottom > 0.01f)
        {
            var (wide, high) = ((1 - crop.Left - crop.Right) / (1 - inset.Left - inset.Right), (1 - crop.Top - crop.Bottom) / (1 - inset.Top - inset.Bottom));
            crop = new SKRect(crop.Left - (inset.Left * wide), crop.Top - (inset.Top * high), crop.Right - (inset.Right * wide), crop.Bottom - (inset.Bottom * high));
        }

        return media.Add(picture.Bytes, crop) is { } file
            ? [Out.At("draw:fill", "bitmap"), Out.At("draw:fill-image-name", Image(file)), Out.At("style:repeat", "stretch"), picture.Opacity < 1 ? Out.At("draw:opacity", Out.Percent(picture.Opacity)) : null]
            : Fill(null);
    }

    private IEnumerable<XAttribute?> Tiled(MediaFile file, float width, float height, PicturePaint picture) =>
    [
        Out.At("draw:fill", "bitmap"), Out.At("draw:fill-image-name", Image(file)), Out.At("style:repeat", "repeat"),
        Out.At("draw:fill-image-width", Out.Points(width)), Out.At("draw:fill-image-height", Out.Points(height)),
        Out.At("draw:fill-image-ref-point", (picture.AlignX, picture.AlignY) switch
        {
            (0.5f, 0.5f) => "center",
            (var x, 0.5f) => x < 0.5f ? "left" : "right",
            (0.5f, var y) => y < 0.5f ? "top" : "bottom",
            var (x, y) => (y < 0.5f ? "top" : "bottom") + (x < 0.5f ? "-left" : "-right"),
        }),
        Out.At("draw:fill-image-ref-point-x", Out.Percent(width > 0 ? picture.OffsetX / width : 0)), Out.At("draw:fill-image-ref-point-y", Out.Percent(height > 0 ? picture.OffsetY / height : 0)),
        picture.Opacity < 1 ? Out.At("draw:opacity", Out.Percent(picture.Opacity)) : null,
    ];

    private string Image(MediaFile file) => common.Keep(Out.E("draw:fill-image", OdpShapes.Link("Pictures/" + file.FileName)), "draw:name", "Picture");

    public IEnumerable<XAttribute?> Line(Pen? pen)
    {
        if (pen is null)
        {
            return [Out.At("draw:stroke", "none")];
        }

        return
        [
            Out.At("draw:stroke", pen.Dashes.Count > 1 ? "dash" : "solid"),
            pen.Dashes.Count > 1 ? Out.At("draw:stroke-dash", Dash(pen)) : null,
            Out.At("svg:stroke-width", Out.Points(pen.Width)), Out.At("svg:stroke-color", Out.Color(pen.Color)),
            pen.Color.Alpha == 255 ? null : Out.At("svg:stroke-opacity", Out.Percent(pen.Color.Alpha / 255.0)),
            Out.At("svg:stroke-linecap", pen.Cap switch { SKStrokeCap.Round => "round", SKStrokeCap.Square => "square", _ => "butt" }),
            Out.At("draw:stroke-linejoin", pen.Join switch { SKStrokeJoin.Miter => "miter", SKStrokeJoin.Bevel => "bevel", _ => "round" }),
            .. Head("start", pen.Start, pen.Width), .. Head("end", pen.End, pen.Width),
        ];
    }

    /// <summary>These files know dashes of two lengths with the same gap between all, and don't count round and square ends.</summary>
    private string Dash(Pen pen)
    {
        var ends = pen.Cap == SKStrokeCap.Butt ? 0 : 1;
        var parts = pen.Dashes.Chunk(2).Where(d => d.Length == 2).Select(d => new[] { Math.Max(0.01f, d[0] - ends), d[1] + ends }).ToList();
        var first = parts.TakeWhile(p => p[0] == parts[0][0]).ToList();
        var second = parts.Skip(first.Count).ToList();
        return common.Keep(Out.E("draw:stroke-dash", Out.At("draw:style", "rect"),
            Out.At("draw:dots1", Out.Number(Math.Min(10, first.Count))), Out.At("draw:dots1-length", Out.Percent(first[0][0])),
            second.Count == 0 ? null : Out.At("draw:dots2", Out.Number(Math.Min(10, second.Count))), second.Count == 0 ? null : Out.At("draw:dots2-length", Out.Percent(second[0][0])),
            Out.At("draw:distance", Out.Percent(parts.Average(p => p[1])))), "draw:name", "Dash");
    }

    private IEnumerable<XAttribute?> Head(string end, Arrow? arrow, float width)
    {
        if (arrow is null or { Kind: ArrowKind.None })
        {
            return [];
        }

        // Drawn 100 wide, pointing up.
        var high = Math.Clamp(arrow.Length / Math.Max(0.1f, arrow.Width), 0.2f, 5) * 100;
        string N(double part) => Out.Number(Math.Round(high * part));
        var (kind, form) = arrow.Kind switch
        {
            ArrowKind.Stealth => ("Stealth", $"M50 0 L100 {N(1)} L50 {N(0.6)} L0 {N(1)} Z"),
            ArrowKind.Diamond => ("Diamond", $"M50 0 L100 {N(0.5)} L50 {N(1)} L0 {N(0.5)} Z"),
            ArrowKind.Oval => ("Circle", $"M50 0 C78 0 100 {N(0.22)} 100 {N(0.5)} C100 {N(0.78)} 78 {N(1)} 50 {N(1)} C22 {N(1)} 0 {N(0.78)} 0 {N(0.5)} C0 {N(0.22)} 22 0 50 0 Z"),
            ArrowKind.Open => ("Open", $"M50 0 L100 {N(0.88)} L84 {N(1)} L58 {N(0.5)} L58 {N(1)} L42 {N(1)} L42 {N(0.5)} L16 {N(1)} L0 {N(0.88)} Z"),
            _ => ("Arrow", $"M50 0 L100 {N(1)} L0 {N(1)} Z"),
        };
        var name = common.Keep(Out.E("draw:marker", Out.At("svg:viewBox", $"0 0 100 {N(1)}"), Out.At("svg:d", form)), "draw:name", kind);
        return
        [
            Out.At("draw:marker-" + end, name), Out.At($"draw:marker-{end}-width", Out.Points(arrow.Width * Math.Max(width, ShapePainter.ArrowUnit))),
            Out.At($"draw:marker-{end}-center", arrow.Kind is ArrowKind.Diamond or ArrowKind.Oval ? "true" : "false"),
        ];
    }

    public static IEnumerable<XAttribute?> Shadow(Shadow? shadow) => shadow is null ? [Out.At("draw:shadow", "hidden")] :
    [
        Out.At("draw:shadow", "visible"), Out.At("draw:shadow-offset-x", Out.Points(shadow.X)), Out.At("draw:shadow-offset-y", Out.Points(shadow.Y)),
        Out.At("draw:shadow-color", Out.Color(shadow.Color)), Out.At("draw:shadow-opacity", Out.Percent(shadow.Color.Alpha / 255.0)), Out.At("loext:shadow-blur", Out.Points(shadow.Blur)),
    ];
}
