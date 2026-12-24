using System.Xml.Linq;
using ConvertUltimator.Core.Converters.Documents.Layout.Charts;
using ConvertUltimator.Core.Converters.Documents.Layout.Shapes;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Slides.Pptx;

/// <summary>The colours, fonts and ready-made fills of a theme, as one slide sees them.</summary>
internal sealed class Theme
{
    private static readonly Dictionary<string, string> UsualMap = new(StringComparer.Ordinal) { ["bg1"] = "lt1", ["tx1"] = "dk1", ["bg2"] = "lt2", ["tx2"] = "dk2" };

    private readonly Dictionary<string, SKColor> _colors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _map;
    private readonly XElement? _fonts;
    private readonly XElement? _formats;

    /// <param name="map">Which theme colour stands for text, background and so on.</param>
    public Theme(Part? part, XElement? map, XElement? ownColors = null)
    {
        Part = part;
        var elements = part?.Root.Kid("themeElements") ?? part?.Root;
        _fonts = elements.Kid("fontScheme");
        _formats = elements.Kid("fmtScheme");
        _map = map?.Attributes().Where(a => !a.IsNamespaceDeclaration).ToDictionary(a => a.Name.LocalName, a => a.Value, StringComparer.Ordinal) ?? UsualMap;
        foreach (var color in (ownColors ?? elements.Kid("clrScheme"))?.Elements() ?? [])
        {
            if (Color(color) is { } value)
            {
                _colors[color.Name.LocalName] = value;
            }
        }

        _colors.TryAdd("dk1", SKColors.Black);
        _colors.TryAdd("lt1", SKColors.White);
    }

    public Part? Part { get; }

    /// <summary>The same colours and fonts for charts.</summary>
    public ThemeColors ForCharts()
    {
        var colors = new ThemeColors(Part?.Root);
        foreach (var (name, color) in _colors)
        {
            colors.Set(name, color);
        }

        foreach (var (name, stands) in _map)
        {
            colors.Map[name] = stands;
        }

        return colors;
    }

    /// <summary>The fill, line or effect with this number in the theme. Numbers from 1001 are backgrounds.</summary>
    public XElement? Format(string list, int number)
    {
        if (list == "fillStyleLst" && number > 1000)
        {
            (list, number) = ("bgFillStyleLst", number - 1000);
        }

        return number < 1 ? null : _formats.Kid(list)?.Elements().ElementAtOrDefault(number - 1);
    }

    /// <summary>"+mj-lt" and the like stand for fonts of the theme.</summary>
    /// <param name="script">Four letters such as "Jpan", for the font of a language.</param>
    public string? Font(string? name, string? script = null)
    {
        if (name is not ['+', 'm', var weight, '-', ..])
        {
            return string.IsNullOrWhiteSpace(name) ? null : name;
        }

        var fonts = _fonts.Kid(weight == 'j' ? "majorFont" : "minorFont");
        var face = fonts.Kid(name[4..] switch { "ea" => "ea", "cs" => "cs", _ => "latin" }).Text("typeface");
        if (string.IsNullOrWhiteSpace(face) && script is not null)
        {
            face = fonts.Kids("font").FirstOrDefault(f => f.Text("script") == script).Text("typeface");
        }

        return string.IsNullOrWhiteSpace(face) || face.StartsWith('+') ? null : face;
    }

    public SKColor? Named(string? name, SKColor? holder = null) => name switch
    {
        null => null,
        "phClr" => holder,
        _ => _colors.TryGetValue(_map.GetValueOrDefault(name) ?? UsualMap.GetValueOrDefault(name, name), out var color) ? color : null,
    };

    /// <summary>The colour in an element such as solidFill.</summary>
    /// <param name="holder">What "phClr" stands for.</param>
    public SKColor? Color(XElement? parent, SKColor? holder = null)
    {
        foreach (var element in parent?.Elements() ?? [])
        {
            SKColor? color = element.Name.LocalName switch
            {
                "srgbClr" => Hex(element.Text("val")),
                "schemeClr" => Named(element.Text("val"), holder),
                "sysClr" => Hex(element.Text("lastClr")) ?? (element.Text("val")?.Contains("indow", StringComparison.Ordinal) == true && element.Text("val")?.Contains("Text", StringComparison.Ordinal) == false ? SKColors.White : SKColors.Black),
                "prstClr" => ColorChange.Preset(element.Text("val")),
                "scrgbClr" => ColorChange.Linear(element.Part("r") ?? 0, element.Part("g") ?? 0, element.Part("b") ?? 0),
                "hslClr" => ColorChange.Hsl(element.Angle("hue") / 360, element.Part("sat") ?? 0, element.Part("lum") ?? 0),
                _ => null,
            };
            if (color is { } found)
            {
                return ColorChange.Apply(found, element.Elements());
            }
        }

        return null;
    }

    public static SKColor? Hex(string? text) => text is { Length: 6 } && uint.TryParse(text, System.Globalization.NumberStyles.HexNumber, null, out var value) ? new SKColor(0xFF000000 | value) : null;
}

/// <summary>"The same colour, but lighter": the changes Office makes to colours.</summary>
internal static class ColorChange
{
    public static SKColor Apply(SKColor color, IEnumerable<XElement> changes)
    {
        double alpha = color.Alpha / 255.0;
        var (r, g, b) = (color.Red / 255.0, color.Green / 255.0, color.Blue / 255.0);
        foreach (var change in changes)
        {
            double value = change.Part("val") ?? 0;
            switch (change.Name.LocalName)
            {
                case "alpha": alpha = value; break;
                case "alphaMod": alpha *= value; break;
                case "alphaOff": alpha += value; break;
                case "tint": Light(c => (c * value) + 1 - value); break;
                case "shade": Light(c => c * value); break;
                case "gray": r = g = b = (r * 0.3) + (g * 0.59) + (b * 0.11); break;
                case "inv": Light(c => 1 - c); break;
                case "gamma": Each(ToGamma); break;
                case "invGamma": Each(ToLinear); break;
                case "comp": InHsl((h, s, l) => ((h + 0.5) % 1, s, l)); break;
                case "lum": InHsl((h, s, _) => (h, s, value)); break;
                case "lumMod": InHsl((h, s, l) => (h, s, l * value)); break;
                case "lumOff": InHsl((h, s, l) => (h, s, l + value)); break;
                case "sat": InHsl((h, _, l) => (h, value, l)); break;
                case "satMod": InHsl((h, s, l) => (h, s * value, l)); break;
                case "satOff": InHsl((h, s, l) => (h, s + value, l)); break;
                case "hue": InHsl((_, s, l) => (change.Angle("val") / 360, s, l)); break;
                case "hueMod": InHsl((h, s, l) => (h * value % 1, s, l)); break;
                case "hueOff": InHsl((h, s, l) => ((h + (change.Angle("val") / 360) + 1) % 1, s, l)); break;
                case "red": r = value; break;
                case "green": g = value; break;
                case "blue": b = value; break;
                case "redMod": r *= value; break;
                case "greenMod": g *= value; break;
                case "blueMod": b *= value; break;
            }
        }

        return new SKColor(Byte(r), Byte(g), Byte(b), Byte(alpha));

        void Each(Func<double, double> change) => (r, g, b) = (change(Math.Clamp(r, 0, 1)), change(Math.Clamp(g, 0, 1)), change(Math.Clamp(b, 0, 1)));

        // Mixing with white or black happens with real amounts of light.
        void Light(Func<double, double> change) => Each(c => ToGamma(Math.Clamp(change(ToLinear(c)), 0, 1)));

        void InHsl(Func<double, double, double, (double H, double S, double L)> change)
        {
            var (h, s, l) = ToHsl(Math.Clamp(r, 0, 1), Math.Clamp(g, 0, 1), Math.Clamp(b, 0, 1));
            (h, s, l) = change(h, s, l);
            (r, g, b) = FromHsl(h, Math.Clamp(s, 0, 1), Math.Clamp(l, 0, 1));
        }
    }

    public static SKColor Linear(double r, double g, double b) => new(Byte(ToGamma(Math.Clamp(r, 0, 1))), Byte(ToGamma(Math.Clamp(g, 0, 1))), Byte(ToGamma(Math.Clamp(b, 0, 1))));

    public static SKColor Hsl(double h, double s, double l)
    {
        var (r, g, b) = FromHsl(h, Math.Clamp(s, 0, 1), Math.Clamp(l, 0, 1));
        return new SKColor(Byte(r), Byte(g), Byte(b));
    }

    /// <summary>"dkBlue" is "DarkBlue"; the rest are the names web pages use.</summary>
    public static SKColor? Preset(string? name)
    {
        if (name is null)
        {
            return null;
        }

        var full = name.StartsWith("dk", StringComparison.Ordinal) ? "Dark" + name[2..] : name.StartsWith("lt", StringComparison.Ordinal) ? "Light" + name[2..] : name.StartsWith("med", StringComparison.Ordinal) && !name.StartsWith("medium", StringComparison.Ordinal) ? "Medium" + name[3..] : name;
        var color = System.Drawing.Color.FromName(full);
        return color.IsKnownColor ? new SKColor(color.R, color.G, color.B) : null;
    }

    private static byte Byte(double value) => (byte)Math.Round(Math.Clamp(value, 0, 1) * 255);

    private static double ToLinear(double c) => c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);

    private static double ToGamma(double c) => c <= 0.0031308 ? c * 12.92 : (1.055 * Math.Pow(c, 1 / 2.4)) - 0.055;

    private static (double H, double S, double L) ToHsl(double r, double g, double b)
    {
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), l = (max + min) / 2, d = max - min;
        if (d == 0)
        {
            return (0, 0, l);
        }

        var s = l > 0.5 ? d / (2 - max - min) : d / (max + min);
        var h = max == r ? ((g - b) / d) + (g < b ? 6 : 0) : max == g ? ((b - r) / d) + 2 : ((r - g) / d) + 4;
        return (h / 6, s, l);
    }

    private static (double R, double G, double B) FromHsl(double h, double s, double l)
    {
        var q = l < 0.5 ? l * (1 + s) : l + s - (l * s);
        var p = (2 * l) - q;
        return (Channel(h + (1.0 / 3)), Channel(h), Channel(h - (1.0 / 3)));

        double Channel(double t)
        {
            t = (t + 1) % 1;
            return t < 1.0 / 6 ? p + ((q - p) * 6 * t) : t < 0.5 ? q : t < 2.0 / 3 ? p + ((q - p) * ((2.0 / 3) - t) * 6) : p;
        }
    }
}
