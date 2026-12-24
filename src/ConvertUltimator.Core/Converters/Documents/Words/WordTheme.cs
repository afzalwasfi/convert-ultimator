using System.Globalization;
using System.Xml.Linq;
using ConvertUltimator.Core.Converters.Documents.Layout.Charts;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Words;

/// <summary>The fonts and colours that a document's design gives names to.</summary>
internal sealed class WordTheme
{
    private readonly Dictionary<string, SKColor> _colors = [];
    private readonly Dictionary<string, string> _fonts = [];
    private readonly XElement? _formats;

    /// <param name="settings">Can swap light and dark, and names the languages that decide which fonts are meant.</param>
    public WordTheme(XElement? theme, XElement? settings)
    {
        ForCharts = new ThemeColors(theme);
        var parts = theme.Child("themeElements");
        foreach (var color in parts.Child("clrScheme")?.Elements() ?? [])
        {
            if ((WordXml.Hex(color.Child("srgbClr").Attr("val")) ?? WordXml.Hex(color.Child("sysClr").Attr("lastClr"))) is { } found)
            {
                _colors[color.Name.LocalName] = found;
            }
        }

        var languages = settings.Child("themeFontLang");
        foreach (var (kind, name) in new[] { ("majorFont", "major"), ("minorFont", "minor") })
        {
            var font = parts.Path("fontScheme", kind);
            Add(name + "HAnsi", font.Child("latin").Attr("typeface"));
            Add(name + "Ascii", font.Child("latin").Attr("typeface"));
            Add(name + "EastAsia", Named(font.Child("ea").Attr("typeface")) ?? ForScript(font, EastAsian(languages.Attr("eastAsia"))));
            Add(name + "Bidi", Named(font.Child("cs").Attr("typeface")) ?? ForScript(font, Complex(languages.Attr("bidi"))));
        }

        foreach (var (from, to) in new[] { ("bg1", "lt1"), ("tx1", "dk1"), ("bg2", "lt2"), ("tx2", "dk2") })
        {
            var mapped = settings.Child("clrSchemeMapping").Attr(from switch { "bg1" => "bg1", "tx1" => "t1", "bg2" => "bg2", _ => "t2" });
            var target = mapped switch { "dark1" => "dk1", "light1" => "lt1", "dark2" => "dk2", "light2" => "lt2", { } other when _colors.ContainsKey(other) => other, _ => to };
            if (_colors.TryGetValue(target, out var color))
            {
                _colors[from] = color;
            }
        }

        _formats = parts.Child("fmtScheme");

        void Add(string name, string? font)
        {
            if (Named(font) is { } known)
            {
                _fonts[name] = known;
            }
        }
    }

    /// <summary>The same design for the reader of charts.</summary>
    public ThemeColors ForCharts { get; }

    public string? Font(string? name) => name is null ? null : _fonts.GetValueOrDefault(name);

    /// <summary>"accent1", or as WordprocessingML writes it: "dark1", "text1", "hyperlink".</summary>
    public SKColor? Color(string? name) => name is null ? null : _colors.TryGetValue(
        name switch
        {
            "dark1" => "dk1",
            "light1" => "lt1",
            "dark2" => "dk2",
            "light2" => "lt2",
            "text1" => "tx1",
            "text2" => "tx2",
            "background1" => "bg1",
            "background2" => "bg2",
            "hyperlink" => "hlink",
            "followedHyperlink" => "folHlink",
            _ => name,
        },
        out var color) ? color : null;

    /// <summary>The colour an element asks for with val and themeColor attributes.</summary>
    /// <param name="prefix">"" for w:color, "themeFill" for the fill of w:shd.</param>
    public SKColor? Of(XElement? element, string value = "val", string theme = "themeColor", string tint = "themeTint", string shade = "themeShade")
    {
        if (Color(element.Attr(theme)) is not { } color)
        {
            return WordXml.Hex(element.Attr(value));
        }

        if (Part(element.Attr(shade)) is { } darker)
        {
            color.ToHsl(out var h, out var s, out var l);
            color = SKColor.FromHsl(h, s, l * darker);
        }

        if (Part(element.Attr(tint)) is { } lighter)
        {
            color.ToHsl(out var h, out var s, out var l);
            color = SKColor.FromHsl(h, s, (l * lighter) + (100 * (1 - lighter)));
        }

        return color;

        static float? Part(string? hex) => int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var n) ? Math.Clamp(n / 255f, 0, 1) : null;
    }

    /// <summary>A DrawingML colour with its changes.</summary>
    /// <param name="own">What "phClr" stands for.</param>
    public SKColor? Drawn(XElement? parent, SKColor? own = null)
    {
        var element = parent?.Elements().FirstOrDefault(e => e.Name.LocalName.EndsWith("Clr", StringComparison.Ordinal));
        var value = element.Attr("val");
        var found = element?.Name.LocalName switch
        {
            "srgbClr" => WordXml.Hex(value),
            "sysClr" => WordXml.Hex(element.Attr("lastClr")) ?? (value == "window" ? SKColors.White : SKColors.Black),
            "schemeClr" => value == "phClr" ? own : Color(value),
            "prstClr" => value is not null && Presets.TryGetValue(value, out var preset) ? preset : SKColors.Black,
            "scrgbClr" => new SKColor(Linear(element.Attr("r")), Linear(element.Attr("g")), Linear(element.Attr("b"))),
            _ => null,
        };
        if (found is not { } color)
        {
            return null;
        }

        foreach (var change in element!.Elements())
        {
            var part = WordXml.Whole(change.Attr("val")) / 100_000f;
            color.ToHsl(out var h, out var s, out var l);
            color = change.Name.LocalName switch
            {
                "alpha" => color.WithAlpha((byte)Math.Clamp(part * 255, 0, 255)),
                "lumMod" => SKColor.FromHsl(h, s, Math.Clamp(l * part, 0, 100), color.Alpha),
                "lumOff" => SKColor.FromHsl(h, s, Math.Clamp(l + (100 * part), 0, 100), color.Alpha),
                "satMod" => SKColor.FromHsl(h, Math.Clamp(s * part, 0, 100), l, color.Alpha),
                "shade" => WordXml.Blend(color, SKColors.Black, part).WithAlpha(color.Alpha),
                "tint" => WordXml.Blend(color, SKColors.White, part).WithAlpha(color.Alpha),
                _ => color,
            };
        }

        return color;

        static byte Linear(string? text)
        {
            var part = Math.Clamp(WordXml.Whole(text) / 100_000f, 0, 1);
            return (byte)(255 * (part <= 0.0031308f ? part * 12.92f : (1.055f * MathF.Pow(part, 1 / 2.4f)) - 0.055f));
        }
    }

    /// <summary>The fill of a shape, or what is most like it: the middle of a gradient.</summary>
    public SKColor? Fill(XElement? properties, SKColor? own = null)
    {
        foreach (var e in properties?.Elements() ?? [])
        {
            switch (e.Name.LocalName)
            {
                case "solidFill":
                    return Drawn(e, own);
                case "gradFill":
                    var stops = e.Child("gsLst").Children("gs").Select(g => Drawn(g, own)).OfType<SKColor>().ToList();
                    return stops.Count == 0 ? own : stops[stops.Count / 2];
                case "pattFill":
                    return Drawn(e.Child("fgClr"), own) is { } fore && Drawn(e.Child("bgClr"), own) is { } back ? WordXml.Blend(fore, back, 0.4f) : null;
            }
        }

        return null;
    }

    /// <summary>The line of a style number, as shapes refer to it.</summary>
    public XElement? Line(int index) => index <= 0 ? null : _formats.Child("lnStyleLst").Children("ln").ElementAtOrDefault(Math.Min(index, 3) - 1);

    public XElement? Filling(int index) => index <= 0 || index > 999 ? null : _formats.Child("fillStyleLst")?.Elements().ElementAtOrDefault(Math.Min(index, 3) - 1);

    public static SKColor? Preset(string name) => Presets.TryGetValue(name, out var color) ? color : null;

    private static string? Named(string? font) => string.IsNullOrWhiteSpace(font) ? null : font;

    private static string? ForScript(XElement? font, string? script) => script is null ? null : Named(font.Children("font").FirstOrDefault(f => f.Attr("script") == script).Attr("typeface"));

    private static string? EastAsian(string? language) => language switch
    {
        null => null,
        _ when language.StartsWith("ja", StringComparison.OrdinalIgnoreCase) => "Jpan",
        _ when language.StartsWith("ko", StringComparison.OrdinalIgnoreCase) => "Hang",
        "zh-TW" or "zh-HK" or "zh-MO" => "Hant",
        _ when language.StartsWith("zh", StringComparison.OrdinalIgnoreCase) => "Hans",
        _ => null,
    };

    private static string? Complex(string? language) => language?.Split('-')[0] switch
    {
        null => "Arab",
        "he" => "Hebr",
        "th" => "Thai",
        "hi" or "mr" or "ne" => "Deva",
        "bn" => "Beng",
        "ta" => "Taml",
        _ => "Arab",
    };

    private static readonly Dictionary<string, SKColor> Presets = typeof(SKColors).GetFields().Where(f => f.FieldType == typeof(SKColor))
        .ToDictionary(f => f.Name, f => (SKColor)f.GetValue(null)!, StringComparer.OrdinalIgnoreCase);
}
