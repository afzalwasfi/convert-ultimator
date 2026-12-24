using System.Globalization;
using System.Text.RegularExpressions;

namespace ConvertUltimator.Core.Converters.Documents.Pdf;

/// <summary>Recognises bullets and numbers at the start of a line.</summary>
internal static partial class ListMarkers
{
    private const string Bullets = "\u2022\u25E6\u25AA\u25AB\u25A0\u25A1\u25CF\u25CB\u2023\u2043\u2219\u27A2\u2713\u2714\u2756\u25C6\u25C7\u25BA\u25B8\u25B6\uF0B7\uF0A7\uF0D8\uF0FC\uF076\uF0A8\uF02D\u2666";

    /// <summary>Also used in ordinary text, so they only count when a gap follows.</summary>
    private const string Weak = "-\u2013\u2014*\u00B7o\u00BB\u203A";

    [GeneratedRegex(@"^(\(?)(\d{1,3}|[a-zA-Z]|[ivx]{2,5}|[IVX]{2,5})([.)])$")]
    private static partial Regex Number();

    public static bool IsBullet(char c) => Bullets.Contains(c);

    /// <param name="line">In reading order.</param>
    /// <param name="length">How many glyphs the marker takes, with the space after it.</param>
    public static ListMarker? Find(IReadOnlyList<Glyph> line, double size, bool rtl, out int length)
    {
        length = 0;
        var end = 0;
        while (end < line.Count && end < 7 && !line[end].IsSpace)
        {
            end++;
        }

        if (end == 0 || line.Count < 2)
        {
            return null;
        }

        var first = line[0];
        double Gap(int a, int b) => rtl ? line[a].Left - line[b].Right : line[b].Left - line[a].Right;
        var c = first.Text[0];
        var symbol = FontNames.IsSymbol(first.Style.Font);
        if (first.Text.Length == 1 && (Bullets.Contains(c) || (symbol && !char.IsDigit(c))))
        {
            var next = 1;
            while (next < line.Count && line[next].IsSpace)
            {
                next++;
            }

            if (next == line.Count)
            {
                return null;
            }

            length = next;
            return new ListMarker(Bullets.Contains(c) && c < '\uE000' ? c.ToString() : "\u2022", string.Empty, 'b', 0, first.Style);
        }

        if (end >= line.Count || end + 1 >= line.Count || !line[end].IsSpace)
        {
            return null;
        }

        var gap = Gap(end - 1, end + 1);
        if (end == 1 && first.Text.Length == 1 && Weak.Contains(c) && gap >= 0.35 * size)
        {
            length = 2;
            return new ListMarker(c is 'o' or '*' ? "\u2022" : c.ToString(), string.Empty, 'b', 0, first.Style);
        }

        var token = string.Concat(line.Take(end).Select(g => g.Text));
        if (Number().Match(token) is not { Success: true } match)
        {
            return null;
        }

        var text = match.Groups[2].Value;
        var pattern = match.Groups[1].Value + "%" + match.Groups[3].Value;
        length = end + 1;
        if (char.IsAsciiDigit(text[0]))
        {
            return new ListMarker(token, pattern, '1', int.Parse(text, CultureInfo.InvariantCulture), first.Style);
        }

        if (text.Length > 1)
        {
            return new ListMarker(token, pattern, char.IsUpper(text[0]) ? 'I' : 'i', FromRoman(text), first.Style);
        }

        return new ListMarker(token, pattern, char.IsUpper(text[0]) ? 'A' : 'a', char.ToLowerInvariant(text[0]) - 'a' + 1, first.Style);
    }

    public static int FromRoman(string text)
    {
        var total = 0;
        for (var i = 0; i < text.Length; i++)
        {
            static int Value(char c) => char.ToLowerInvariant(c) switch { 'i' => 1, 'v' => 5, 'x' => 10, 'l' => 50, 'c' => 100, _ => 0 };
            var value = Value(text[i]);
            total += i + 1 < text.Length && Value(text[i + 1]) > value ? -value : value;
        }

        return total;
    }

    [GeneratedRegex(@"^(\(?\d{1,3}(\.\d{1,3})*[.)]|\(?[a-zA-Z][.)]|\d{1,3}(\.\d{1,3})+)$")]
    private static partial Regex AnyNumber();

    /// <summary>True for the first cells of what is a list and not a table.</summary>
    public static bool LooksLikeMarker(string text) => text.Length == 0 || (text.Length == 1 && (Bullets.Contains(text[0]) || Weak.Contains(text[0]))) || AnyNumber().IsMatch(text);
}
