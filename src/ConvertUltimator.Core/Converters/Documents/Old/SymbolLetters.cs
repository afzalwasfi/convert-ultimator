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
            : Words.SignFonts.Read(((char)(0xF000 | (letter & 0xFF))).ToString(), font) is [var sign] && Words.SignFonts.Is(font) && sign != '•' ? sign : null;
        }

        return at >= 0 && at < table.Length && (table[at] != ' ' || at == 0) ? table[at] : null;
    }

    public static bool IsSigns(string? font) => font is not null && (font.StartsWith("Symbol", StringComparison.OrdinalIgnoreCase) || font.StartsWith("Wingdings", StringComparison.OrdinalIgnoreCase)
        || font.StartsWith("Webdings", StringComparison.OrdinalIgnoreCase) || font.Contains("Dingbats", StringComparison.OrdinalIgnoreCase) || font.Equals("Monotype Sorts", StringComparison.OrdinalIgnoreCase));
}
