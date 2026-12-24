using System.Globalization;
using System.Xml.Linq;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Layout.Charts;

/// <summary>The colours an Office file names instead of writing them out, and the ways it changes them.</summary>
internal sealed class ThemeColors
{
    /// <summary>In the order spreadsheets number them.</summary>
    private static readonly string[] Order = ["lt1", "dk1", "lt2", "dk2", "accent1", "accent2", "accent3", "accent4", "accent5", "accent6", "hlink", "folHlink"];

    private readonly Dictionary<string, SKColor> _colors = new(StringComparer.Ordinal)
    {
        ["lt1"] = SKColors.White, ["dk1"] = SKColors.Black, ["lt2"] = new(0xEE, 0xEC, 0xE1), ["dk2"] = new(0x1F, 0x49, 0x7D),
        ["accent1"] = new(0x4F, 0x81, 0xBD), ["accent2"] = new(0xC0, 0x50, 0x4D), ["accent3"] = new(0x9B, 0xBB, 0x59),
        ["accent4"] = new(0x80, 0x64, 0xA2), ["accent5"] = new(0x4B, 0xAC, 0xC6), ["accent6"] = new(0xF7, 0x96, 0x46),
        ["hlink"] = SKColors.Blue, ["folHlink"] = new(0x80, 0, 0x80),
    };

    /// <summary>The colours of Office 2007 to 2010.</summary>
    public ThemeColors()
    {
    }

    /// <param name="theme">The root of a theme part, or null for the usual colours.</param>
    public ThemeColors(XElement? theme)
    {
        foreach (var color in theme?.Descendants().FirstOrDefault(e => e.Name.LocalName == "clrScheme")?.Elements() ?? [])
        {
            var value = color.Elements().FirstOrDefault();
            if (Hex((string?)value?.Attribute("lastClr") ?? (string?)value?.Attribute("val")) is { } read)
            {
                _colors[color.Name.LocalName] = read;
            }
        }

        var fonts = theme?.Descendants().FirstOrDefault(e => e.Name.LocalName == "fontScheme");
        Heading = Face("majorFont");
        Body = Face("minorFont");

        string? Face(string kind) => (string?)fonts?.Elements().FirstOrDefault(e => e.Name.LocalName == kind)?.Elements().FirstOrDefault(e => e.Name.LocalName == "latin")?.Attribute("typeface") is { Length: > 0 } name ? name : null;
    }

    public string? Heading { get; }

    public string? Body { get; }

    /// <summary>Other names for a colour, as a slide master or document sets them: bg1 is lt1 and so on.</summary>
    public Dictionary<string, string> Map { get; } = new(StringComparer.Ordinal) { ["bg1"] = "lt1", ["tx1"] = "dk1", ["bg2"] = "lt2", ["tx2"] = "dk2" };

    public SKColor? this[string name] => _colors.TryGetValue(Map.GetValueOrDefault(name, name), out var color) ? color : null;

    /// <param name="number">As in spreadsheets: 0 is the paper, 1 the text, 4 to 9 the accents.</param>
    public SKColor? this[int number] => number >= 0 && number < Order.Length ? _colors[Order[number]] : null;

    public void Set(string name, SKColor color) => _colors[name] = color;

    /// <summary>"+mn-lt" stands for the body font of the theme.</summary>
    public string? Font(string? name) => name is null || !name.StartsWith('+') ? name : name.StartsWith("+mj", StringComparison.Ordinal) ? Heading : Body;

    /// <summary>The first colour in an element such as a:solidFill, or the element itself.</summary>
    /// <param name="own">What "phClr" stands for.</param>
    public SKColor? Read(XElement? holder, SKColor? own = null)
    {
        var element = holder is null ? null : IsColor(holder) ? holder : holder.Elements().FirstOrDefault(IsColor);
        if (element is null)
        {
            return null;
        }

        var name = (string?)element.Attribute("val") ?? string.Empty;
        var color = element.Name.LocalName switch
        {
            "srgbClr" => Hex(name),
            "sysClr" => Hex((string?)element.Attribute("lastClr")) ?? (name == "window" ? SKColors.White : SKColors.Black),
            "schemeClr" => name == "phClr" ? own : this[name],
            "scrgbClr" => new SKColor(Linear("r"), Linear("g"), Linear("b")),
            "hslClr" => FromHsl(Number(element, "hue") / 21_600_000, Number(element, "sat") / 100_000, Number(element, "lum") / 100_000, 255),
            _ => Preset(name),
        };
        return color is { } found ? element.Elements().Aggregate(found, Change) : null;

        byte Linear(string channel) => (byte)Math.Clamp(Math.Pow(Number(element, channel) / 100_000, 1 / 2.2) * 255, 0, 255);
    }

    /// <summary>Lighter for a positive number and darker for a negative one, as spreadsheets write it.</summary>
    public static SKColor Tint(SKColor color, double tint)
    {
        if (tint == 0)
        {
            return color;
        }

        var (h, s, l) = ToHsl(color);
        tint = Math.Clamp(tint, -1, 1);
        return FromHsl(h, s, tint < 0 ? l * (1 + tint) : (l * (1 - tint)) + tint, color.Alpha);
    }

    /// <summary>RRGGBB or AARRGGBB.</summary>
    public static SKColor? Hex(string? text) => text is { Length: 6 or 8 } && uint.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value) ? new SKColor(value | 0xFF000000) : null;

    private static bool IsColor(XElement e) => e.Name.LocalName is "srgbClr" or "sysClr" or "schemeClr" or "scrgbClr" or "hslClr" or "prstClr";

    private static double Number(XElement element, string name) => double.TryParse((string?)element.Attribute(name), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : 0;

    private static SKColor Change(SKColor color, XElement change)
    {
        var part = Number(change, "val") / 100_000;
        var (h, s, l) = ToHsl(color);
        return change.Name.LocalName switch
        {
            "alpha" => color.WithAlpha((byte)Math.Clamp(part * 255, 0, 255)),
            "lumMod" => FromHsl(h, s, l * part, color.Alpha),
            "lumOff" => FromHsl(h, s, l + part, color.Alpha),
            "satMod" => FromHsl(h, s * part, l, color.Alpha),
            "satOff" => FromHsl(h, s + part, l, color.Alpha),
            "hueMod" => FromHsl(h * part, s, l, color.Alpha),
            "tint" => Mix(color, 255, part),
            "shade" => Mix(color, 0, part),
            "inv" => new SKColor((byte)(255 - color.Red), (byte)(255 - color.Green), (byte)(255 - color.Blue), color.Alpha),
            "gray" => FromHsl(h, 0, l, color.Alpha),
            _ => color,
        };
    }

    /// <summary>Mixes light, not numbers, as Office does.</summary>
    private static SKColor Mix(SKColor color, byte with, double part)
    {
        return new SKColor(One(color.Red), One(color.Green), One(color.Blue), color.Alpha);

        byte One(byte channel) => (byte)Math.Clamp(Math.Round(Dark((Light(channel / 255d) * part) + (Light(with / 255d) * (1 - part))) * 255), 0, 255);

        static double Light(double v) => v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);

        static double Dark(double v) => v <= 0.0031308 ? v * 12.92 : (1.055 * Math.Pow(v, 1 / 2.4)) - 0.055;
    }

    private static (double H, double S, double L) ToHsl(SKColor color)
    {
        double r = color.Red / 255d, g = color.Green / 255d, b = color.Blue / 255d;
        double most = Math.Max(r, Math.Max(g, b)), least = Math.Min(r, Math.Min(g, b)), l = (most + least) / 2, range = most - least;
        if (range < 1e-9)
        {
            return (0, 0, l);
        }

        var h = most == r ? ((g - b) / range) + (g < b ? 6 : 0) : most == g ? ((b - r) / range) + 2 : ((r - g) / range) + 4;
        return (h / 6, range / (1 - Math.Abs((2 * l) - 1)), l);
    }

    private static SKColor FromHsl(double h, double s, double l, byte alpha)
    {
        (h, s, l) = (h - Math.Floor(h), Math.Clamp(s, 0, 1), Math.Clamp(l, 0, 1));
        var c = (1 - Math.Abs((2 * l) - 1)) * s;
        var x = c * (1 - Math.Abs((h * 6 % 2) - 1));
        var (r, g, b) = (int)(h * 6) switch { 0 => (c, x, 0d), 1 => (x, c, 0d), 2 => (0d, c, x), 3 => (0d, x, c), 4 => (x, 0d, c), _ => (c, 0d, x) };
        var m = l - (c / 2);
        return new SKColor(Byte(r), Byte(g), Byte(b), alpha);

        byte Byte(double v) => (byte)Math.Clamp(Math.Round((v + m) * 255), 0, 255);
    }

    private static SKColor? Preset(string name) => SKColor.TryParse(name switch
    {
        "black" => "000000", "white" => "FFFFFF", "red" => "FF0000", "green" => "008000", "blue" => "0000FF", "yellow" => "FFFF00", "gray" or "grey" => "808080",
        "ltGray" or "lightGray" => "D3D3D3", "dkGray" or "darkGray" => "A9A9A9", "orange" => "FFA500", "purple" => "800080", "navy" => "000080", "teal" => "008080",
        "maroon" => "800000", "silver" => "C0C0C0", "lime" => "00FF00", "aqua" or "cyan" => "00FFFF", "magenta" or "fuchsia" => "FF00FF", "brown" => "A52A2A", "pink" => "FFC0CB", "gold" => "FFD700",
        "dkBlue" or "darkBlue" => "00008B", "ltBlue" or "lightBlue" => "ADD8E6", "dkGreen" or "darkGreen" => "006400", "ltGreen" or "lightGreen" => "90EE90", "dkRed" or "darkRed" => "8B0000",
        _ => "808080",
    }, out var color) ? color : null;
}
