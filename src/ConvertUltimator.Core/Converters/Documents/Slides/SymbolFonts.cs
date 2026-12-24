using System.Text;
using ConvertUltimator.Core.Converters.Documents.Layout;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Slides;

/// <summary>Letters of picture fonts such as Wingdings, as the signs they show. Those fonts are only on Windows, and their letters mean nothing in a PDF or another file.</summary>
internal static class SymbolFonts
{
    private static readonly Dictionary<int, string> Wingdings = new()
    {
        [0x21] = "✏", [0x22] = "✂", [0x28] = "☎", [0x2A] = "✉", [0x36] = "⌛", [0x3F] = "✍", [0x41] = "✌", [0x43] = "👍", [0x44] = "👎", [0x45] = "☜", [0x46] = "☞", [0x47] = "☝", [0x48] = "☟",
        [0x4A] = "☺", [0x4B] = "😐", [0x4C] = "☹", [0x4E] = "☠", [0x51] = "✈", [0x52] = "☼", [0x54] = "❄", [0x58] = "✠", [0x59] = "✡", [0x5A] = "☪",
        [0x6C] = "●", [0x6D] = "❍", [0x6E] = "■", [0x6F] = "□", [0x70] = "◻", [0x71] = "❑", [0x72] = "❒", [0x73] = "⬧", [0x74] = "⧫", [0x75] = "◆", [0x76] = "❖", [0x77] = "⬥", [0x78] = "⌧",
        [0x7B] = "❀", [0x7D] = "❝", [0x7E] = "❞", [0x80] = "⓪", [0x81] = "①", [0x82] = "②", [0x83] = "③", [0x84] = "④", [0x85] = "⑤", [0x86] = "⑥", [0x87] = "⑦", [0x88] = "⑧", [0x89] = "⑨", [0x8A] = "⑩",
        [0x8C] = "❶", [0x8D] = "❷", [0x8E] = "❸", [0x8F] = "❹", [0x90] = "❺", [0x91] = "❻", [0x92] = "❼", [0x93] = "❽", [0x94] = "❾", [0x95] = "❿",
        [0x9E] = "·", [0x9F] = "•", [0xA0] = "▪", [0xA1] = "○", [0xA4] = "◉", [0xA5] = "◎", [0xA7] = "▪", [0xA8] = "◻", [0xAA] = "✦", [0xAB] = "★", [0xAC] = "✶", [0xAD] = "✴", [0xAE] = "✹", [0xAF] = "✵",
        [0xD5] = "⌫", [0xD8] = "➢", [0xDC] = "➲", [0xDF] = "←", [0xE0] = "→", [0xE1] = "↑", [0xE2] = "↓", [0xE3] = "↖", [0xE4] = "↗", [0xE5] = "↙", [0xE6] = "↘", [0xE8] = "➔",
        [0xEF] = "⇦", [0xF0] = "⇨", [0xF1] = "⇧", [0xF2] = "⇩", [0xF3] = "⬄", [0xF4] = "⇳", [0xFB] = "✗", [0xFC] = "✓", [0xFD] = "☒", [0xFE] = "☑",
    };

    private static readonly Dictionary<int, string> Wingdings2 = new()
    {
        [0x4F] = "✗", [0x50] = "✓", [0x51] = "☒", [0x52] = "☑", [0x54] = "☒", [0x95] = "•", [0x96] = "●", [0x97] = "●", [0x98] = "●", [0x99] = "○", [0x9A] = "○", [0x9E] = "⦿", [0x9F] = "▪", [0xA0] = "▪", [0xA1] = "■", [0xA2] = "■", [0xA3] = "□", [0xAE] = "◆", [0xF5] = "✦", [0xF6] = "✶",
    };

    private static readonly Dictionary<int, string> Wingdings3 = new()
    {
        [0x66] = "←", [0x67] = "→", [0x68] = "↑", [0x69] = "↓", [0x70] = "▲", [0x71] = "▼", [0x72] = "△", [0x73] = "▽", [0x74] = "◀", [0x75] = "▶", [0x76] = "◁", [0x77] = "▷", [0x7B] = "◀", [0x7D] = "▶", [0x84] = "▶",
    };

    private static readonly Dictionary<int, string> Webdings = new()
    {
        [0x33] = "◀", [0x34] = "▶", [0x35] = "▲", [0x36] = "▼", [0x3D] = "◼", [0x59] = "♥", [0x61] = "✓", [0x63] = "□", [0x67] = "■", [0x6E] = "●", [0x72] = "✗", [0x79] = "⛔",
    };

    /// <summary>Greek letters and signs of the font Symbol, from 0x41 on.</summary>
    private static readonly Dictionary<int, string> Symbol = MakeSymbol();

    /// <summary>Where the top and bottom of common bullets are in their own font, for letters of size 1. The rest reach from 0 to 0.73.</summary>
    private static readonly Dictionary<(string Font, int Code), (float Top, float Bottom)> Reach = new()
    {
        [("WINGDINGS", 0x6C)] = (0.66f, 0.06f), [("WINGDINGS", 0x6E)] = (0.66f, 0.06f), [("WINGDINGS", 0x73)] = (0.58f, 0.16f), [("WINGDINGS", 0x74)] = (0.78f, -0.05f), [("WINGDINGS", 0x75)] = (0.78f, -0.05f), [("WINGDINGS", 0x77)] = (0.58f, 0.16f),
        [("WINGDINGS", 0x9E)] = (0.44f, 0.28f), [("WINGDINGS", 0x9F)] = (0.52f, 0.2f), [("WINGDINGS", 0xA7)] = (0.52f, 0.2f), [("WINGDINGS", 0xF0)] = (0.67f, 0.05f), [("WINGDINGS", 0xFB)] = (0.61f, 0.14f), [("WINGDINGS", 0xFC)] = (0.77f, 0.11f),
        [("WINGDINGS 2", 0x95)] = (0.42f, 0.31f), [("WINGDINGS 2", 0x96)] = (0.47f, 0.27f), [("WINGDINGS 2", 0x97)] = (0.56f, 0.16f), [("WINGDINGS 2", 0x9F)] = (0.42f, 0.31f), [("WINGDINGS 2", 0xA0)] = (0.47f, 0.27f), [("WINGDINGS 2", 0xA1)] = (0.56f, 0.16f), [("WINGDINGS 2", 0xAE)] = (0.64f, 0.08f),
        [("WINGDINGS 3", 0x84)] = (0.69f, 0.05f), [("WEBDINGS", 0x34)] = (0.63f, 0), [("WEBDINGS", 0x3D)] = (0.59f, 0.02f), [("SYMBOL", 0xB7)] = (0.47f, 0.09f),
    };

    /// <summary>A bullet as an ordinary sign, in a size and height that make it look like the one in its own font.</summary>
    public static (string Text, Look Look) Bullet(string sign, string? font, Look look)
    {
        var plain = Plain(sign, font);
        if (plain.Length == 0 || !Rune.TryGetRuneAt(plain, 0, out var rune) || Rune.IsLetterOrDigit(rune) || Rune.IsWhiteSpace(rune))
        {
            return (plain, look);
        }

        var face = FontBook.Find(look.Font);
        using var own = new SKFont(face);
        if (!own.ContainsGlyph(rune.Value))
        {
            face = SKFontManager.Default.MatchCharacter(look.Font, rune.Value) ?? face;
        }

        using var letters = new SKFont(face, 1000) { LinearMetrics = true, Hinting = SKFontHinting.None };
        var wide = letters.GetGlyphWidths([letters.GetGlyph(rune.Value)], out var bounds)[0] / 1000;
        var (top, bottom) = (-bounds[0].Top / 1000, -bounds[0].Bottom / 1000);
        var (wantTop, wantBottom) = Reach.GetValueOrDefault((font!.Trim().ToUpperInvariant(), sign[0] & 0xFF), (0.73f, 0));
        if (top - bottom < 0.02f)
        {
            return (plain, look);
        }

        // Signs of picture fonts are hardly ever wider than high; the same one of another font can be, and would push the text away.
        var scale = Math.Clamp(Math.Min((wantTop - wantBottom) / (top - bottom), 0.9f / Math.Max(0.01f, wide)), 0.3f, 3);
        return (plain, look with { Font = face.FamilyName, Size = look.Size * scale, Rise = look.Size * (((wantTop + wantBottom) / 2) - ((top + bottom) / 2 * scale)) });
    }

    public static bool IsOne(string? font) => Table(font) is not null;

    /// <summary>The same text with ordinary letters. A sign that is not known becomes a small square or dot.</summary>
    public static string Plain(string text, string? font)
    {
        if (Table(font) is not { } table)
        {
            return text;
        }

        var plain = new StringBuilder();
        foreach (var rune in text.EnumerateRunes())
        {
            // The letters stand in a private area of Unicode, or are written as the ordinary letter on the same key.
            var code = rune.Value is >= 0xF000 and <= 0xF0FF ? rune.Value - 0xF000 : rune.Value;
            code = code switch { 0x2022 => 0x9F, 0x2013 => 0x96, 0x2014 => 0x97, 0x0152 => 0x8C, 0x017D => 0x8E, 0x0178 => 0x9F, _ => code };
            plain.Append(table.TryGetValue(code, out var sign) ? sign : rune.Value is >= 0xF000 and <= 0xF0FF ? "▪" : rune.Value > 0xFF || code <= 0x20 || table == Symbol ? rune.ToString() : "▪");
        }

        return plain.ToString();
    }

    private static Dictionary<int, string>? Table(string? font) => font?.Trim().ToUpperInvariant() switch
    {
        "WINGDINGS" => Wingdings,
        "WINGDINGS 2" => Wingdings2,
        "WINGDINGS 3" => Wingdings3,
        "WEBDINGS" => Webdings,
        "SYMBOL" => Symbol,
        _ => null,
    };

    private static Dictionary<int, string> MakeSymbol()
    {
        var table = new Dictionary<int, string>();
        void Row(int from, string signs)
        {
            foreach (var rune in signs.EnumerateRunes())
            {
                if (rune.Value != ' ')
                {
                    table[from] = rune.ToString();
                }

                from++;
            }
        }

        Row(0x22, "∀ ∃  ∋  ∗  −");
        Row(0x40, "≅ΑΒΧΔΕΦΓΗΙϑΚΛΜΝΟΠΘΡΣΤΥςΩΞΨΖ[∴]⊥_‾αβχδεφγηιϕκλμνοπθρστυϖωξψζ{|}∼");
        Row(0xA0, "€ϒ′≤⁄∞ƒ♣♦♥♠↔←↑→↓°±″≥×∝∂•÷≠≡≈…⏐⎯↵ℵℑℜ℘⊗⊕∅∩∪⊃⊇⊄⊂⊆∈∉∠∇®©™∏√⋅¬∧∨⇔⇐⇑⇒⇓◊〈®©™∑");
        Row(0xF1, "〉∫");
        table[0xB7] = "•";
        return table;
    }
}
