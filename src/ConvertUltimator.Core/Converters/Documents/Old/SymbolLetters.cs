namespace ConvertUltimator.Core.Converters.Documents.Old;

/// <summary>Old files write bullets, arrows and Greek letters as ordinary bytes in fonts of signs. This gives the real letter, which any font and program can show.</summary>
internal static class SymbolLetters
{
    // From 0x20 on; a space where there is no letter for it.
    private const string Symbol =
        " !∀#∃%&∋()∗+,−./0123456789:;<=>?≅ΑΒΧΔΕΦΓΗΙϑΚΛΜΝΟΠΘΡΣΤΥςΩ"
        + "ΞΨΖ[∴]⊥_‾αβχδεφγηιϕκλμνοπθρστυϖωξψζ{|}∼                 "
        + "                €ϒ′≤⁄∞ƒ♣♦♥♠↔←↑→↓°±″≥×∝∂•÷≠≡≈…│─↵ℵℑℜ℘⊗⊕∅∩"
        + "∪⊃⊇⊄⊂⊆∈∉∠∇®©™∏√⋅¬∧∨⇔⇐⇑⇒⇓◊⟨®©™∑⎛⎜⎝⎡⎢⎣⎧⎨⎩⎪ ⟩∫⌠⎮⌡⎞⎟⎠⎤⎥⎦⎫⎬⎭";

    private const string Wingdings =
        " ✏✂✁    ☎✆✉           ⌛⌨       ✍ ✌   ☜☞☝☟✋☺ ☹ ☠⚐ ✈☼ ❄ ✞ "
        + "✠✡☪☯ॐ☸♈♉♊♋♌♍♎♏♐♑♒♓&&●❍■□□❑❒⬧⧫◆❖⬥⌧⍓⌘❀✿❝❞ ⓪①②③④⑤⑥⑦⑧⑨⑩⓿❶❷❸❹"
        + "❺❻❼❽❾❿        ·•▪○○○◉◎ ▪◻ ✦★✶✴✹✵     ✪✰                 "
        + "             ⌫⌦ ➢   ➲  ←→↑↓↖↗↙↘←➔↑↓↖↗↙↘⇦⇨⇧⇩⬄⇳⬁⬀⬃⬂▭▫✗✔☒☑";

    /// <returns>Null for a font that isn't one of signs, or a sign without a letter.</returns>
    public static char? Find(string? font, char letter)
    {
        if (font is null || (letter is < ' ' or > '\u00FF' && letter is < '\uF020' or > '\uF0FF'))
        {
            return null;
        }

        if (IsDingbats(font))
        {
            return Dingbat(letter & 0xFF);
        }

        var at = (letter & 0xFF) - 0x20;
        var table = font.StartsWith("Symbol", StringComparison.OrdinalIgnoreCase) ? Symbol
            : font.Equals("Wingdings", StringComparison.OrdinalIgnoreCase) ? Wingdings
            : null;
        if (table is null)
        {
            return font.Equals("Wingdings 2", StringComparison.OrdinalIgnoreCase) ? (letter & 0xFF) switch
            {
                0x4F or 0x51 => '✗',
                0x50 => '✓',
                0x52 or 0x53 => '☑',
                0x54 or 0x55 => '☒',
                0x97 or 0x98 => '●',
                0xA3 => '□',
                0xA2 => '■',
                _ => null,
            }

            // Letters up there exist only in the font itself; most are bullets.
            : letter >= '\uF020' ? '•' : null;
        }

        return at >= 0 && at < table.Length && (table[at] != ' ' || at == 0) ? table[at] : null;
    }

    public static bool IsDingbats(string font) => font.Contains("Dingbats", StringComparison.OrdinalIgnoreCase) || font.Equals("Monotype Sorts", StringComparison.OrdinalIgnoreCase);

    /// <summary>The signs of Zapf Dingbats, which Unicode has in the same order but for the ones it knew before.</summary>
    public static char? Dingbat(int code) => code switch
    {
        0x20 => ' ',
        0x25 => '\u260E',
        0x2A => '\u261B',
        0x2B => '\u261E',
        0x48 => '\u2605',
        0x6C => '\u25CF',
        0x6E => '\u25A0',
        0x73 => '\u25B2',
        0x74 => '\u25BC',
        0x75 => '\u25C6',
        0x77 => '\u25D7',
        >= 0x21 and <= 0x7E => (char)(0x2701 + code - 0x21),
        0xA8 => '\u2663',
        0xA9 => '\u2666',
        0xAA => '\u2665',
        0xAB => '\u2660',
        >= 0xA1 and <= 0xA7 => (char)(0x2761 + code - 0xA1),
        >= 0xAC and <= 0xB5 => (char)(0x2460 + code - 0xAC),
        >= 0xB6 and <= 0xD3 => (char)(0x2776 + code - 0xB6),
        0xD5 => '\u2192',
        0xD6 => '\u2194',
        0xD7 => '\u2195',
        0xD4 or (>= 0xD8 and <= 0xEF) or (>= 0xF1 and <= 0xFE) => (char)(0x2794 + code - 0xD4),
        _ => null,
    };

    public static bool IsSigns(string? font) => font is not null && (font.StartsWith("Symbol", StringComparison.OrdinalIgnoreCase) || font.StartsWith("Wingdings", StringComparison.OrdinalIgnoreCase)
        || font.StartsWith("Webdings", StringComparison.OrdinalIgnoreCase) || IsDingbats(font));
}
