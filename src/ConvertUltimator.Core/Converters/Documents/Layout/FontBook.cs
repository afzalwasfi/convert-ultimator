using System.Collections.Concurrent;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Layout;

/// <summary>Finds the font a document asks for, or the one that takes up the same room when it isn't on this computer.</summary>
internal static class FontBook
{
    public const string Default = "Calibri";

    /// <summary>The first of each list that exists is used. Fonts next to each other have letters of the same width, so lines end where they did.</summary>
    private static readonly Dictionary<string, string[]> Stand = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Calibri"] = ["Carlito"],
        ["Calibri Light"] = ["Calibri", "Carlito"],
        ["Carlito"] = ["Calibri"],
        ["Cambria"] = ["Caladea"],
        ["Cambria Math"] = ["Cambria", "Caladea"],
        ["Caladea"] = ["Cambria"],
        ["Arial"] = ["Liberation Sans", "Arimo", "Helvetica"],
        ["Helvetica"] = ["Arial", "Liberation Sans", "Arimo"],
        ["Liberation Sans"] = ["Arial", "Arimo"],
        ["Liberation Sans Narrow"] = ["Arial Narrow"],
        ["Times New Roman"] = ["Liberation Serif", "Tinos"],
        ["Times"] = ["Times New Roman", "Liberation Serif", "Tinos"],
        ["Liberation Serif"] = ["Times New Roman", "Tinos"],
        ["Courier New"] = ["Liberation Mono", "Cousine"],
        ["Courier"] = ["Courier New", "Liberation Mono", "Cousine"],
        ["Liberation Mono"] = ["Courier New", "Cousine"],
        ["Consolas"] = ["Inconsolata", "DejaVu Sans Mono", "Liberation Mono"],
        ["Aptos"] = ["Segoe UI", "Calibri", "Carlito"],
        ["Aptos Display"] = ["Aptos", "Segoe UI", "Calibri", "Carlito"],
        ["Segoe UI"] = ["Selawik", "Open Sans", "Noto Sans"],
        ["Georgia"] = ["Gelasio"],
        ["Garamond"] = ["EB Garamond"],
        ["Open Sans"] = ["Segoe UI", "Noto Sans"],
        ["Verdana"] = ["DejaVu Sans"],
        ["Tahoma"] = ["Verdana", "DejaVu Sans"],
    };

    private static readonly (string Word, int Weight, int Width)[] Weights =
    [
        (" Thin", 100, 5), (" ExtraLight", 200, 5), (" SemiLight", 350, 5), (" Light", 300, 5), (" Medium", 500, 5), (" SemiBold", 600, 5), (" Demi", 600, 5), (" ExtraBold", 800, 5), (" Black", 900, 5), (" Heavy", 900, 5), (" Narrow", 400, 3), (" Condensed", 400, 3),
    ];

    private static readonly string[] Serifs = ["Times New Roman", "Liberation Serif", "Tinos", "DejaVu Serif", "Noto Serif"];
    private static readonly string[] Monos = ["Courier New", "Liberation Mono", "Cousine", "DejaVu Sans Mono", "Noto Sans Mono"];
    private static readonly string[] Sans = ["Arial", "Liberation Sans", "Calibri", "Carlito", "DejaVu Sans", "Noto Sans"];

    private static readonly Lazy<Dictionary<string, string>> Installed = new(() =>
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in SKFontManager.Default.FontFamilies)
        {
            names[name] = name;
        }

        return names;
    });

    private static readonly Dictionary<(string Family, bool Bold, bool Italic), SKTypeface> Shipped = LoadShipped();
    private static readonly ConcurrentDictionary<(string Family, bool Bold, bool Italic), SKTypeface> Found = new();

    private const int MostSuggested = 2000;

    /// <summary>What documents say to use when a font is missing.</summary>
    private static readonly ConcurrentDictionary<string, string> Suggested = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Remembers another font, or a common one of the same kind, for a font that isn't on this computer. Has to be called before the font is looked for.</summary>
    public static void Suggest(string family, string other)
    {
        family = Clean(family);
        if (!Has(family) && !Stand.ContainsKey(family) && Suggested.Count < MostSuggested)
        {
            Suggested.TryAdd(family, other);
        }
    }

    /// <summary>Never null. Ask the result whether it is bold: some fonts have no bold of their own.</summary>
    public static SKTypeface Find(string? family, bool bold = false, bool italic = false) =>
        Found.GetOrAdd((string.IsNullOrWhiteSpace(family) ? Default : Clean(family), bold, italic), Search);

    public static bool Has(string family) => Installed.Value.ContainsKey(family) || Shipped.ContainsKey((family.ToUpperInvariant(), false, false));

    /// <summary>Whether another font on this computer has letters of the same width.</summary>
    public static bool HasStandIn(string family) => Stand.TryGetValue(family, out var others) && others.Any(Has);

    /// <summary>"Arial,Bold", "@SimSun" and "Arial;Helvetica" are all ways files write a name.</summary>
    private static string Clean(string family) => family.Split(',', ';')[0].Trim().Trim('"', '\'').TrimStart('@') is { Length: > 0 } name ? name : Default;

    private static SKTypeface Search((string Family, bool Bold, bool Italic) wanted)
    {
        if (Weighted(wanted.Family, wanted.Italic) is { } weighted)
        {
            return weighted;
        }

        foreach (var name in Names(wanted.Family))
        {
            if (Shipped.TryGetValue((name.ToUpperInvariant(), wanted.Bold, wanted.Italic), out var shipped) && !Installed.Value.ContainsKey(name))
            {
                return shipped;
            }

            if (Installed.Value.TryGetValue(name, out var real))
            {
                var style = new SKFontStyle(wanted.Bold ? SKFontStyleWeight.Bold : SKFontStyleWeight.Normal, SKFontStyleWidth.Normal, wanted.Italic ? SKFontStyleSlant.Italic : SKFontStyleSlant.Upright);
                if (SKTypeface.FromFamilyName(real, style) is { } face)
                {
                    return face;
                }
            }
        }

        return SKTypeface.Default;
    }

    /// <summary>Windows lists "Calibri Light" and "Arial Black" as weights of Calibri and Arial, not as families.</summary>
    private static SKTypeface? Weighted(string family, bool italic)
    {
        if (Installed.Value.ContainsKey(family))
        {
            return null;
        }

        foreach (var (word, weight, width) in Weights)
        {
            if (family.EndsWith(word, StringComparison.OrdinalIgnoreCase) && Installed.Value.TryGetValue(family[..^word.Length], out var real))
            {
                var face = SKTypeface.FromFamilyName(real, new SKFontStyle(weight, width, italic ? SKFontStyleSlant.Italic : SKFontStyleSlant.Upright));
                if (face is not null && Math.Abs(face.FontWeight - weight) <= 60 && Math.Abs(face.FontWidth - width) <= 1)
                {
                    return face;
                }

                face?.Dispose();
            }
        }

        return null;
    }

    private static IEnumerable<string> Names(string family)
    {
        yield return family;
        foreach (var other in Stand.GetValueOrDefault(family, []))
        {
            yield return other;
        }

        if (Suggested.TryGetValue(family, out var suggested))
        {
            yield return suggested;
            foreach (var other in Stand.GetValueOrDefault(suggested, []))
            {
                yield return other;
            }
        }

        // "Roboto Medium" is a weight of Roboto.
        foreach (var weight in new[] { " Light", " Medium", " SemiBold", " Semibold", " Black", " Thin", " Regular", " MT", " Std", " Pro", " LT", " PS" })
        {
            if (family.EndsWith(weight, StringComparison.OrdinalIgnoreCase))
            {
                yield return family[..^weight.Length];
            }
        }

        var kind = LooksMono(family) ? Monos : LooksSerif(family) ? Serifs : Sans;
        foreach (var name in kind.Concat(Sans))
        {
            yield return name;
        }
    }

    private static bool LooksMono(string family) => Any(family, "mono", "code", "courier", "console", "typewriter", "terminal", "fixed");

    private static bool LooksSerif(string family) => !Any(family, "sans", "gothic", "grotesk") &&
        Any(family, "serif", "roman", "times", "garamond", "georgia", "bookman", "bookerly", "palatino", "century", "minion", "caslon", "baskerville", "bodoni", "didot", "antiqua", "schoolbook", "charter", "merriweather", "playfair", "lora");

    private static bool Any(string text, params string[] parts) => parts.Any(p => text.Contains(p, StringComparison.OrdinalIgnoreCase));

    /// <summary>The Linux packages bring their own fonts, because the common Windows ones are missing there.</summary>
    private static Dictionary<(string Family, bool Bold, bool Italic), SKTypeface> LoadShipped()
    {
        var all = new Dictionary<(string Family, bool Bold, bool Italic), SKTypeface>();
        var folder = Path.Combine(AppContext.BaseDirectory, "fonts");
        if (Directory.Exists(folder))
        {
            foreach (var file in Directory.EnumerateFiles(folder, "*.ttf").Order(StringComparer.Ordinal))
            {
                if (SKTypeface.FromFile(file) is { } face)
                {
                    all.TryAdd((face.FamilyName.ToUpperInvariant(), face.IsBold, face.IsItalic), face);
                }
            }
        }

        return all;
    }
}
