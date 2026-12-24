using System.Globalization;
using System.Xml.Linq;
using ConvertUltimator.Core.Converters.Documents.Layout.Shapes;
using ConvertUltimator.Core.Converters.Documents.TextFiles;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Slides.Pptx;

/// <summary>The names and small elements that all parts of a written PowerPoint file use.</summary>
internal static class Dml
{
    public const string Office = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

    public static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    public static readonly XNamespace P = "http://schemas.openxmlformats.org/presentationml/2006/main";
    public static readonly XNamespace R = Office;

    public static XAttribute At(XName name, string value) => new(name, DocumentText.Clean(value));

    public static XAttribute At(XName name, long value) => new(name, value.ToString(CultureInfo.InvariantCulture));

    public static XAttribute? Flag(XName name, bool value) => value ? new XAttribute(name, "1") : null;

    /// <summary>Points in the unit of these files, within what programs can count.</summary>
    public static long Emu(float points) => float.IsFinite(points) ? (long)Math.Round(Math.Clamp(points, -160_000, 160_000) * 12700.0) : 0;

    public static long Within(double value, long least, long most) => double.IsFinite(value) ? (long)Math.Clamp(Math.Round(value), least, most) : least;

    public static long Angle(float degrees) => float.IsFinite(degrees) ? (long)Math.Round((((degrees % 360) + 360) % 360) * 60000.0) % 21_600_000 : 0;

    public static XElement Color(SKColor color) => new(A + "srgbClr",
        At("val", $"{color.Red:X2}{color.Green:X2}{color.Blue:X2}"),
        color.Alpha == 255 ? null : new XElement(A + "alpha", At("val", (long)Math.Round(color.Alpha / 255.0 * 100_000))));

    public static XElement Solid(SKColor color) => new(A + "solidFill", Color(color));
}

/// <summary>The files a part points to.</summary>
internal sealed class PartLinks
{
    private readonly List<(string Kind, string Target, bool Outside)> _links = [];

    /// <returns>The id to use in the part.</returns>
    public string Add(string kind, string target, bool outside = false)
    {
        var link = (kind, target, outside);
        var at = _links.IndexOf(link);
        if (at < 0)
        {
            at = _links.Count;
            _links.Add(link);
        }

        return "rId" + (at + 1).ToString(CultureInfo.InvariantCulture);
    }

    public XElement Write()
    {
        XNamespace space = "http://schemas.openxmlformats.org/package/2006/relationships";
        return new XElement(space + "Relationships", _links.Select((l, i) => new XElement(space + "Relationship",
            new XAttribute("Id", "rId" + (i + 1).ToString(CultureInfo.InvariantCulture)),
            new XAttribute("Type", (l.Kind == "metadata/core-properties" ? "http://schemas.openxmlformats.org/package/2006/relationships/" : Dml.Office + "/") + l.Kind),
            new XAttribute("Target", l.Target),
            l.Outside ? new XAttribute("TargetMode", "External") : null)));
    }
}

/// <summary>Writes fills, lines, shadows and forms.</summary>
internal sealed class PptxPaints(SlideMedia media, PartLinks links)
{
    private static readonly string[] DashNames = ["dot", "sysDot", "dash", "sysDash", "lgDash", "dashDot", "sysDashDot", "sysDashDotDot", "lgDashDot", "lgDashDotDot"];

    private static readonly HashSet<string> PatternNames =
    [
        "pct5", "pct10", "pct20", "pct25", "pct30", "pct40", "pct50", "pct60", "pct70", "pct75", "pct80", "pct90", "horz", "vert", "ltHorz", "ltVert", "dkHorz", "dkVert", "narHorz", "narVert", "dashHorz", "dashVert", "cross",
        "dnDiag", "upDiag", "ltDnDiag", "ltUpDiag", "dkDnDiag", "dkUpDiag", "wdDnDiag", "wdUpDiag", "dashDnDiag", "dashUpDiag", "diagCross", "smCheck", "lgCheck", "smGrid", "lgGrid", "dotGrid", "smConfetti", "lgConfetti",
        "horzBrick", "diagBrick", "solidDmnd", "openDmnd", "dotDmnd", "plaid", "sphere", "weave", "divot", "shingle", "wave", "trellis", "zigZag",
    ];

    public string? Picture(byte[] bytes) => media.Add(bytes) is { } file ? Picture(file) : null;

    public string Picture(MediaFile file) => links.Add("image", "../media/" + file.FileName);

    public XElement Fill(Paint? paint)
    {
        switch (paint)
        {
            case SolidPaint solid:
                return Dml.Solid(solid.Color);
            case GradientPaint gradient when gradient.Stops.Count > 0:
                return Gradient(gradient);
            case PatternPaint pattern:
                return new XElement(Dml.A + "pattFill", Dml.At("prst", PatternNames.Contains(pattern.Name) ? pattern.Name : "pct50"),
                    new XElement(Dml.A + "fgClr", Dml.Color(pattern.Fore)), new XElement(Dml.A + "bgClr", Dml.Color(pattern.Back)));
            case PicturePaint picture when Picture(picture.Bytes) is { } id:
                return new XElement(Dml.A + "blipFill", Dml.At("rotWithShape", 1), Blip(id, picture.Opacity), Rectangle("srcRect", picture.Crop), picture.Tile ? Tile(picture) : new XElement(Dml.A + "stretch", Rectangle("fillRect", picture.Inset)));
            default:
                return new XElement(Dml.A + "noFill");
        }
    }

    public static XElement Blip(string id, float opacity) => new(Dml.A + "blip", Dml.At(Dml.R + "embed", id), opacity < 1 ? new XElement(Dml.A + "alphaModFix", Dml.At("amt", Part(Math.Clamp(opacity, 0, 1)))) : null);

    public static XElement Rectangle(string name, SKRect parts) => new(Dml.A + name,
        parts.Left == 0 ? null : Dml.At("l", Part(parts.Left)), parts.Top == 0 ? null : Dml.At("t", Part(parts.Top)), parts.Right == 0 ? null : Dml.At("r", Part(parts.Right)), parts.Bottom == 0 ? null : Dml.At("b", Part(parts.Bottom)));

    private static long Part(double part) => Dml.Within(part * 100_000, -100_000_000, 100_000_000);

    private static XElement Tile(PicturePaint picture) => new(Dml.A + "tile",
        Dml.At("tx", Dml.Emu(picture.OffsetX)), Dml.At("ty", Dml.Emu(picture.OffsetY)), Dml.At("sx", Part(picture.ScaleX)), Dml.At("sy", Part(picture.ScaleY)),
        Dml.At("flip", (picture.MirrorX, picture.MirrorY) switch { (true, true) => "xy", (true, false) => "x", (false, true) => "y", _ => "none" }),
        Dml.At("algn", (picture.AlignX, picture.AlignY) switch
        {
            (0.5f, 0.5f) => "ctr",
            (var x, 0.5f) => x < 0.5f ? "l" : "r",
            (0.5f, var y) => y < 0.5f ? "t" : "b",
            var (x, y) => (y < 0.5f ? "t" : "b") + (x < 0.5f ? "l" : "r"),
        }));

    private static XElement Gradient(GradientPaint gradient)
    {
        // At least two colours are needed.
        var stops = gradient.Stops.Count == 1 ? [gradient.Stops[0] with { At = 0 }, gradient.Stops[0] with { At = 1 }] : gradient.Stops;
        var list = new XElement(Dml.A + "gsLst", stops.Select(s => new XElement(Dml.A + "gs", Dml.At("pos", Part(Math.Clamp(s.At, 0, 1))), Dml.Color(s.Color))));
        var way = gradient.Kind == GradientKind.Linear
            ? new XElement(Dml.A + "lin", Dml.At("ang", Dml.Angle(gradient.Angle)), Dml.At("scaled", gradient.Scaled ? 1 : 0))
            : new XElement(Dml.A + "path", Dml.At("path", gradient.Kind == GradientKind.Circle ? "circle" : "rect"), Rectangle("fillToRect", new SKRect(gradient.Middle.X, gradient.Middle.Y, 1 - gradient.Middle.X, 1 - gradient.Middle.Y)));
        return new XElement(Dml.A + "gradFill", Dml.At("rotWithShape", 1), list, way);
    }

    public XElement Line(Pen? pen, string name = "ln")
    {
        if (pen is null)
        {
            return new XElement(Dml.A + name, new XElement(Dml.A + "noFill"));
        }

        return new XElement(Dml.A + name,
            Dml.At("w", Dml.Within(pen.Width * 12700.0, 0, 20_116_800)),
            Dml.At("cap", pen.Cap switch { SKStrokeCap.Round => "rnd", SKStrokeCap.Square => "sq", _ => "flat" }),
            pen.Gradient is { Stops.Count: > 0 } gradient ? Gradient(gradient) : Dml.Solid(pen.Color),
            Dashes(pen.Dashes),
            pen.Join switch { SKStrokeJoin.Miter => new XElement(Dml.A + "miter", Dml.At("lim", 800_000)), SKStrokeJoin.Bevel => new XElement(Dml.A + "bevel"), _ => new XElement(Dml.A + "round") },
            End("headEnd", pen.Start),
            End("tailEnd", pen.End));
    }

    private static XElement? Dashes(IReadOnlyList<float> dashes)
    {
        if (dashes.Count == 0)
        {
            return null;
        }

        if (DashNames.FirstOrDefault(n => Paints.Dashes(n).SequenceEqual(dashes)) is { } known)
        {
            return new XElement(Dml.A + "prstDash", Dml.At("val", known));
        }

        return new XElement(Dml.A + "custDash", dashes.Chunk(2).Take(20).Select(d => new XElement(Dml.A + "ds", Dml.At("d", Dml.Within(d[0] * 100_000.0, 1000, 100_000_000)), Dml.At("sp", Dml.Within((d.Length > 1 ? d[1] : d[0]) * 100_000.0, 1000, 100_000_000)))));
    }

    private static XElement? End(string name, Arrow? arrow)
    {
        static string Size(float times) => times < 2.5f ? "sm" : times < 4 ? "med" : "lg";
        return arrow is null or { Kind: ArrowKind.None } ? null : new XElement(Dml.A + name,
            Dml.At("type", arrow.Kind switch { ArrowKind.Stealth => "stealth", ArrowKind.Diamond => "diamond", ArrowKind.Oval => "oval", ArrowKind.Open => "arrow", _ => "triangle" }),
            Dml.At("w", Size(arrow.Width)), Dml.At("len", Size(arrow.Length)));
    }

    public static XElement? Shadow(Shadow? shadow) => shadow is null ? null : new XElement(Dml.A + "effectLst", new XElement(Dml.A + "outerShdw",
        Dml.At("blurRad", Dml.Within(shadow.Blur * 12700.0, 0, 27_273_042)),
        Dml.At("dist", Dml.Within(Math.Sqrt((shadow.X * shadow.X) + (shadow.Y * shadow.Y)) * 12700, 0, 27_273_042)),
        Dml.At("dir", Dml.Angle(MathF.Atan2(shadow.Y, shadow.X) * 180 / MathF.PI)),
        Dml.At("algn", "ctr"), Dml.At("rotWithShape", 0), Dml.Color(shadow.Color)));

    public static XElement Form(Outline outline)
    {
        if (outline is PathOutline { Paths.Count: > 0 } drawn)
        {
            return Drawn(drawn);
        }

        var preset = outline as PresetOutline;
        var name = preset is not null && PresetForms.Has(preset.Name) ? preset.Name : "rect";
        var usual = PresetForms.Usual(name).Select(u => u.Name).ToHashSet(StringComparer.Ordinal);
        return new XElement(Dml.A + "prstGeom", Dml.At("prst", name), new XElement(Dml.A + "avLst",
            (preset?.Adjust ?? new Dictionary<string, double>()).Where(a => usual.Contains(a.Key)).Select(a => new XElement(Dml.A + "gd", Dml.At("name", a.Key), Dml.At("fmla", "val " + Dml.Within(a.Value, int.MinValue, int.MaxValue).ToString(CultureInfo.InvariantCulture))))));
    }

    private static XElement Drawn(PathOutline outline)
    {
        // Points are whole numbers in these files, so each path counts in small steps.
        const float Steps = 1_000_000;
        var paths = outline.Paths.Take(5000).Select(p =>
        {
            var points = p.Steps.SelectMany(s => s.Kind switch { StepKind.Close => [], StepKind.Curve => new[] { s.A, s.B, s.C }, _ => [s.A] }).ToList();
            var (wide, high) = (p.Width > 0 ? p.Width : points.Select(q => q.X).DefaultIfEmpty(0).Max(), p.Height > 0 ? p.Height : points.Select(q => q.Y).DefaultIfEmpty(0).Max());
            XElement Point(SKPoint q) => new(Dml.A + "pt",
                Dml.At("x", wide > 0 ? Dml.Within(q.X / wide * Steps, -100_000_000, 100_000_000) : 0),
                Dml.At("y", high > 0 ? Dml.Within(q.Y / high * Steps, -100_000_000, 100_000_000) : 0));
            var started = false;
            return new XElement(Dml.A + "path", Dml.At("w", wide > 0 ? (long)Steps : 0), Dml.At("h", high > 0 ? (long)Steps : 0),
                !p.Filled ? Dml.At("fill", "none") : p.Tone switch { > 0.3f => Dml.At("fill", "lighten"), > 0 => Dml.At("fill", "lightenLess"), < -0.3f => Dml.At("fill", "darken"), < 0 => Dml.At("fill", "darkenLess"), _ => null },
                p.Stroked ? null : Dml.At("stroke", 0),
                p.Steps.SelectMany(s =>
                {
                    var before = !started && s.Kind != StepKind.Move ? new XElement(Dml.A + "moveTo", Point(default)) : null;
                    started = true;
                    return new[]
                    {
                        before,
                        s.Kind switch
                        {
                            StepKind.Move => new XElement(Dml.A + "moveTo", Point(s.A)),
                            StepKind.Line => new XElement(Dml.A + "lnTo", Point(s.A)),
                            StepKind.Curve => new XElement(Dml.A + "cubicBezTo", Point(s.A), Point(s.B), Point(s.C)),
                            _ => new XElement(Dml.A + "close"),
                        },
                    };
                }));
        });

        XElement Guide(string name, string size, float part) => new(Dml.A + "gd", Dml.At("name", name), Dml.At("fmla", $"*/ {size} {Dml.Within(part * 100_000.0, -10_000_000, 10_000_000)} 100000"));
        var text = outline.TextArea;
        return new XElement(Dml.A + "custGeom",
            new XElement(Dml.A + "avLst"),
            new XElement(Dml.A + "gdLst", text is { } t ? new[] { Guide("tl", "w", t.Left), Guide("tt", "h", t.Top), Guide("tr", "w", t.Right), Guide("tb", "h", t.Bottom) } : []),
            new XElement(Dml.A + "ahLst"),
            new XElement(Dml.A + "cxnLst"),
            text is null ? new XElement(Dml.A + "rect", Dml.At("l", "0"), Dml.At("t", "0"), Dml.At("r", "r"), Dml.At("b", "b")) : new XElement(Dml.A + "rect", Dml.At("l", "tl"), Dml.At("t", "tt"), Dml.At("r", "tr"), Dml.At("b", "tb")),
            new XElement(Dml.A + "pathLst", paths));
    }
}
