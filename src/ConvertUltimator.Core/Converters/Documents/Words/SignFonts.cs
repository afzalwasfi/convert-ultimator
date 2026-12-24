using System.Collections.Frozen;
using System.Text;

namespace ConvertUltimator.Core.Converters.Documents.Words;

/// <summary>Letters of fonts that show signs in place of letters, as the Unicode signs they look like.</summary>
internal static class SignFonts
{
    // The first page of this font became a block of Unicode, except for signs that Unicode already had.
    private static readonly FrozenDictionary<int, string> Dingbats = Map(
        (0x21, "✁ ✂ ✃ ✄ ☎ ✆ ✇ ✈ ✉ ☛ ☞ ✌ ✍ ✎ ✏ ✐ ✑ ✒ ✓ ✔ ✕ ✖ ✗ ✘ ✙ ✚ ✛ ✜ ✝ ✞ ✟ ✠ ✡ ✢ ✣ ✤ ✥ ✦ ✧ ★ ✩ ✪ ✫ ✬ ✭ ✮ ✯ ✰ ✱ ✲ ✳ ✴ ✵ ✶ ✷ ✸ ✹ ✺ ✻ ✼ ✽ ✾ ✿ ❀ ❁ ❂ ❃ ❄ ❅ ❆ ❇ ❈ ❉ ❊ ❋ ● ❍ ■ ❏ ❐ ❑ ❒ ▲ ▼ ◆ ❖ ◗ ❘ ❙ ❚ ❛ ❜ ❝ ❞"),
        (0xA1, "❡ ❢ ❣ ❤ ❥ ❦ ❧ ♣ ♦ ♥ ♠ ① ② ③ ④ ⑤ ⑥ ⑦ ⑧ ⑨ ⑩ ❶ ❷ ❸ ❹ ❺ ❻ ❼ ❽ ❾ ❿ ➀ ➁ ➂ ➃ ➄ ➅ ➆ ➇ ➈ ➉ ➊ ➋ ➌ ➍ ➎ ➏ ➐ ➑ ➒ ➓ ➔ → ↔ ↕ ➘ ➙ ➚ ➛ ➜ ➝ ➞ ➟ ➠ ➡ ➢ ➣ ➤ ➥ ➦ ➧ ➨ ➩ ➪ ➫ ➬ ➭ ➮ ➯"),
        (0xF1, "➱ ➲ ➳ ➴ ➵ ➶ ➷ ➸ ➹ ➺ ➻ ➼ ➽ ➾"));

    private static readonly FrozenDictionary<string, FrozenDictionary<int, string>> Fonts = new Dictionary<string, FrozenDictionary<int, string>>
    {
        ["Symbol"] = Map(
            (0x21, "! ∀ # ∃ % & ∋ ( ) ∗ + , − . / 0 1 2 3 4 5 6 7 8 9 : ; < = > ? ≅ Α Β Χ Δ Ε Φ Γ Η Ι ϑ Κ Λ Μ Ν Ο Π Θ Ρ Σ Τ Υ ς Ω Ξ Ψ Ζ [ ∴ ] ⊥ _ ‾ α β χ δ ε φ γ η ι ϕ κ λ μ ν ο π θ ρ σ τ υ ϖ ω ξ ψ ζ { | } ∼"),
            (0xA0, "€ ϒ ′ ≤ ⁄ ∞ ƒ ♣ ♦ ♥ ♠ ↔ ← ↑ → ↓ ° ± ″ ≥ × ∝ ∂ • ÷ ≠ ≡ ≈ … ⏐ ⎯ ↵ ℵ ℑ ℜ ℘ ⊗ ⊕ ∅ ∩ ∪ ⊃ ⊇ ⊄ ⊂ ⊆ ∈ ∉ ∠ ∇ ® © ™ ∏ √ ⋅ ¬ ∧ ∨ ⇔ ⇐ ⇑ ⇒ ⇓ ◊ 〈 ® © ™ ∑ ⎛ ⎜ ⎝ ⎡ ⎢ ⎣ ⎧ ⎨ ⎩ ⎪"),
            (0xF1, "〉 ∫ ⌠ ⎮ ⌡ ⎞ ⎟ ⎠ ⎤ ⎥ ⎦ ⎫ ⎬ ⎭")),
        ["Wingdings"] = Map(
            (0x21, "✏ ✂ ✁ 👓 🔔 📖 🕯 ☎ ✆ ✉ 📧 📪 📫 📬 📭 📁 📂 📄 📃 📑 🗄 ⏳ ⌨ 🖱 🖲 💻 🖴 💾 💾 ✇ ✍ ✍ ✌ 👌 👍 👎 ☜ ☞ ☝ ☟ 🖐 ☺ 😐 ☹ 💣 ☠ 🏳 🏱 ✈ ☼ 💧 ❄ ✝ ✞ ✟ ✠ ✡ ☪ ☯ ॐ ☸ ♈ ♉ ♊ ♋ ♌ ♍ ♎ ♏ ♐ ♑ ♒ ♓ & & ● ❍ ■ □ □ ❑ ❒ ◆ ◆ ◆ ❖ ◆ ⌧ ⍓ ⌘ ❀ ✿ ❝ ❞"),
            (0x80, "⓪ ① ② ③ ④ ⑤ ⑥ ⑦ ⑧ ⑨ ⑩ ⓿ ❶ ❷ ❸ ❹ ❺ ❻ ❼ ❽ ❾ ❿"),
            (0x9E, "· • ● ○ ○ ○ ◉ ◎ ○ ▪ □ ▲ ✦ ★ ✶ ✴ ✹ ✵ ⌖ ⌖ ✧ ⌑ ✪ ✪ ✰ 🕐 🕑 🕒 🕓 🕔 🕕 🕖 🕗 🕘 🕙 🕚 🕛 ↲ ↳ ↰ ↱ ↵ ↳ ↶ ↷"),
            (0xD5, "⌫ ⌦ ◀ ➢ ▲ ▼ ➲ ➲ ➲ ➲ ← → ↑ ↓ ↖ ↗ ↙ ↘ ⬅ ➔ ⬆ ⬇ ⬉ ⬈ ⬋ ⬊ ⇦ ⇨ ⇧ ⇩ ⬄ ⇳ ⬁ ⬀ ⬃ ⬂ ▫ ▫ ✗ ✓ ☒ ☑ ⊞")),
        ["Wingdings 2"] = Map(
            (0x4F, "✗ ✓ ☒ ☑ ☒ ☒ ⮾ ⮿ ⦸ & &"),
            (0x69, "⓪ ① ② ③ ④ ⑤ ⑥ ⑦ ⑧ ⑨ ⑩ ⓿ ❶ ❷ ❸ ❹ ❺ ❻ ❼ ❽ ❾ ❿"),
            (0x95, "· • ● ● ○ ○ ◉ ◎ ▪ ■ ■ ■ ■ □ □ □")),
        ["Wingdings 3"] = Map(
            (0x70, "▲ ▼ △ ▽ ◀ ▶ ◁ ▷")),
        ["Monotype Sorts"] = Dingbats,
        ["Zapf Dingbats"] = Dingbats,
        ["ZapfDingbats"] = Dingbats,
        ["ITC Zapf Dingbats"] = Dingbats,
        ["Webdings"] = Map(
            (0x33, "◀ ▶ ▲ ▼ ⏪ ⏩ ⏮ ⏭ ⏸ ⏹ ⏺"),
            (0x61, "✔ 🚲 □ 🛡 📦 🚒 ■ 🚑 ℹ ✈ 🛰"),
            (0x6E, "● 🚢 🚓 ↻ ✖ ❓ 🚆 🚇 🚍 ⚑ ⃠ ⛔")),
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    public static bool Is(string? font) => font is not null && Fonts.ContainsKey(font);

    /// <summary>The text with every sign that is known. Files write these letters as they are or moved up to U+F000.</summary>
    /// <param name="all">Whether all of the text is in that font. Otherwise only letters at U+F000 are signs.</param>
    public static string Read(string text, string? font, bool all = true)
    {
        var map = font is null ? null : Fonts.GetValueOrDefault(font);
        if (map is null && !text.AsSpan().ContainsAnyInRange('\uF020', '\uF0FF'))
        {
            return text;
        }

        var result = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            var code = c is >= '\uF020' and <= '\uF0FF' ? c - 0xF000 : all && c is > ' ' and <= '\u00FF' ? c : -1;
            if (code < 0)
            {
                result.Append(c);
            }
            else if (map is not null)
            {
                result.Append(map.TryGetValue(code, out var sign) ? sign : code == ' ' ? " " : c is >= '\uF020' ? "•" : c.ToString());
            }
            else
            {
                // A font nobody knows, with a letter that only it has. Most are bullets.
                result.Append(code is 0xB7 or 0xA7 or 0x6C or 0x6E ? '•' : (char)code);
            }
        }

        return result.ToString();
    }

    /// <param name="runs">Where each run of signs starts, and the signs with spaces between them.</param>
    private static FrozenDictionary<int, string> Map(params ReadOnlySpan<(int From, string Signs)> runs)
    {
        var map = new Dictionary<int, string>();
        foreach (var (from, signs) in runs)
        {
            var at = from;
            foreach (var sign in signs.Split(' '))
            {
                map[at++] = sign;
            }
        }

        return map.ToFrozenDictionary();
    }
}
