using System.Text;
using System.Text.RegularExpressions;

namespace ConvertUltimator.Core.Converters.Documents.Pdf;

/// <summary>Turns the names fonts have inside a PDF ("BAAAAA+TimesNewRomanPS-BoldMT") into the ones Word knows.</summary>
internal static partial class FontNames
{
    private static readonly Dictionary<string, string> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Arial"] = "Arial", ["Helvetica"] = "Arial", ["HelveticaNeue"] = "Arial", ["ArialNarrow"] = "Arial Narrow", ["ArialUnicode"] = "Arial Unicode MS",
        ["Times"] = "Times New Roman", ["TimesNewRoman"] = "Times New Roman", ["Courier"] = "Courier New", ["CourierNew"] = "Courier New", ["CourierStd"] = "Courier New",
        ["SegoeUI"] = "Segoe UI", ["SegoeUISymbol"] = "Segoe UI Symbol", ["TrebuchetMS"] = "Trebuchet MS", ["ComicSansMS"] = "Comic Sans MS", ["MicrosoftYaHei"] = "Microsoft YaHei", ["MicrosoftJhengHei"] = "Microsoft JhengHei",
        ["MSGothic"] = "MS Gothic", ["MSPGothic"] = "MS PGothic", ["MSMincho"] = "MS Mincho", ["MSPMincho"] = "MS PMincho", ["SimSun"] = "SimSun", ["NSimSun"] = "NSimSun", ["SimHei"] = "SimHei", ["PMingLiU"] = "PMingLiU", ["MingLiU"] = "MingLiU",
        ["DejaVuSans"] = "DejaVu Sans", ["DejaVuSerif"] = "DejaVu Serif", ["DejaVuSansMono"] = "DejaVu Sans Mono", ["JetBrainsMono"] = "JetBrains Mono",
    };

    [GeneratedRegex("^[A-Z]{6}\\+")]
    private static partial Regex Subset();

    [GeneratedRegex("(?<=[a-z])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])")]
    private static partial Regex Words();

    /// <summary>The fonts of TeX, which Word doesn't have.</summary>
    [GeneratedRegex("^(CM|SF|LM|EC)(R|BX|B|TI|SL|TT|SS|SSBX|CSC|BXTI|MI|SY|EX|RM|Roman|Sans|Mono|MathItalic)[A-Z]*\\d+", RegexOptions.IgnoreCase)]
    private static partial Regex Tex();

    public static (string Name, bool Bold, bool Italic) Parse(string raw)
    {
        var name = Subset().Replace(raw, string.Empty);
        var bold = Has(name, "bold") || Has(name, "black") || Has(name, "heavy") || Has(name, "demi");
        var italic = Has(name, "italic") || Has(name, "oblique") || name.EndsWith("-It", StringComparison.Ordinal);
        if (Tex().Match(name) is { Success: true } tex)
        {
            var kind = tex.Groups[2].Value.ToUpperInvariant();
            var family = kind.Contains("TT", StringComparison.Ordinal) || kind == "MONO" ? "Courier New" : kind.StartsWith("SS", StringComparison.Ordinal) || kind == "SANS" ? "Arial" : "Times New Roman";
            return (family, bold || kind.Contains('B', StringComparison.Ordinal), italic || kind.EndsWith("TI", StringComparison.Ordinal) || kind is "SL" or "MI");
        }

        // "MS-Gothic" is a family; "Arial-BoldMT" and "Arial,Bold" are a family and a style.
        var cut = name.IndexOfAny([',', '-', '_'], name.StartsWith("MS-", StringComparison.Ordinal) ? 3 : 0);
        var bare = (cut > 1 ? name[..cut] : name).Replace("-", string.Empty, StringComparison.Ordinal);
        foreach (var end in (ReadOnlySpan<string>)["PSMT", "PS", "MT", "Std", "Pro"])
        {
            if (bare.Length > end.Length + 2 && bare.EndsWith(end, StringComparison.Ordinal))
            {
                bare = bare[..^end.Length];
            }
        }

        var clean = new StringBuilder();
        foreach (var c in bare)
        {
            if (char.IsLetterOrDigit(c) || c is ' ')
            {
                clean.Append(c);
            }
        }

        bare = clean.ToString().Trim();
        if (bare.Length is 0 or > 31 || !char.IsLetter(bare[0]))
        {
            return ("Arial", bold, italic);
        }

        var known = Known.GetValueOrDefault(bare.Replace(" ", string.Empty, StringComparison.Ordinal));
        return (known ?? (bare.Contains(' ', StringComparison.Ordinal) ? bare : Words().Replace(bare, " ")), bold, italic);
    }

    public static bool IsSymbol(string font) => Has(font, "symbol") || Has(font, "wingding") || Has(font, "dingbat") || Has(font, "webding");

    public static bool IsMono(string font) => Has(font, "courier") || Has(font, "mono") || Has(font, "consol") || Has(font, "menlo");

    /// <summary>Normal line height as a part of the font size.</summary>
    public static double LineRatio(string font) => font switch
    {
        "Arial" or "Times New Roman" or "Liberation Sans" or "Liberation Serif" => 1.15,
        "Calibri" or "Cambria" or "Carlito" => 1.22,
        "Georgia" or "Courier New" => 1.135,
        "Verdana" or "Tahoma" => 1.21,
        "Segoe UI" => 1.33,
        "MS Gothic" or "MS Mincho" or "MS PGothic" or "MS PMincho" => 1.0,

        // Word adds three tenths to the lines of Chinese and Korean fonts.
        "SimSun" or "NSimSun" or "SimHei" or "PMingLiU" or "MingLiU" => 1.48,
        "Malgun Gothic" or "Microsoft YaHei" or "Microsoft JhengHei" => 1.72,
        _ => 1.17,
    };

    private static bool Has(string text, string part) => text.Contains(part, StringComparison.OrdinalIgnoreCase);
}
