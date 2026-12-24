using System.Globalization;
using System.Text;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Layout.Charts;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Sheets;

/// <summary>What stands at the top or bottom of each page, such as &amp;L&amp;"Arial,Bold"Report&amp;RPage &amp;P of &amp;N.</summary>
internal static class HeaderText
{
    internal readonly record struct Facts(int Page, int Pages, string Sheet, string? File, DateTime Now, CultureInfo Culture);

    /// <returns>Left, middle and right.</returns>
    public static List<Piece>[] Read(string? code, Look usual, Facts facts)
    {
        List<Piece>[] parts = [[], [], []];
        if (string.IsNullOrEmpty(code))
        {
            return parts;
        }

        usual = usual with { Bold = false, Italic = false, Underline = false, Strike = false, Color = SKColors.Black };
        var (at, look) = (1, usual);
        var words = new StringBuilder();
        for (var i = 0; i < code.Length; i++)
        {
            if (code[i] != '&' || i + 1 >= code.Length)
            {
                if (code[i] is not '\r' and not '&')
                {
                    words.Append(code[i]);
                }

                continue;
            }

            var c = code[++i];
            switch (char.ToUpperInvariant(c))
            {
                case 'L' or 'C' or 'R':
                    Flush();
                    at = char.ToUpperInvariant(c) switch { 'L' => 0, 'C' => 1, _ => 2 };
                    look = usual;
                    break;
                case 'P':
                    // &P+2 adds to the number.
                    var plus = 0;
                    if (i + 2 < code.Length && code[i + 1] is '+' or '-' && char.IsAsciiDigit(code[i + 2]))
                    {
                        var end = i + 2;
                        while (end < code.Length && char.IsAsciiDigit(code[end]) && end < i + 7)
                        {
                            end++;
                        }

                        plus = int.Parse(code.AsSpan(i + 1, end - i - 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
                        i = end - 1;
                    }

                    words.Append(facts.Page + plus);
                    break;
                case 'N': words.Append(facts.Pages); break;
                case 'D': words.Append(facts.Now.ToString("d", facts.Culture)); break;
                case 'T': words.Append(facts.Now.ToString("t", facts.Culture)); break;
                case 'A': words.Append(facts.Sheet); break;
                case 'F': words.Append(facts.File); break;
                case 'Z' or 'G' or 'O' or 'H': break;
                case '&': words.Append('&'); break;
                case 'B': Change(look with { Bold = !look.Bold }); break;
                case 'I': Change(look with { Italic = !look.Italic }); break;
                case 'U' or 'E': Change(look with { Underline = !look.Underline }); break;
                case 'S': Change(look with { Strike = !look.Strike }); break;
                case 'X': Change(look with { Script = look.Script == Script.Super ? Script.None : Script.Super }); break;
                case 'Y': Change(look with { Script = look.Script == Script.Sub ? Script.None : Script.Sub }); break;
                case 'K':
                    // RRGGBB, or a theme colour such as 01+000.
                    var six = code.AsSpan(i + 1, Math.Min(6, code.Length - i - 1)).ToString();
                    if (six.Length == 6)
                    {
                        Change(look with { Color = ThemeColors.Hex(six) ?? look.Color });
                        i += 6;
                    }

                    break;
                case '"':
                    var close = code.IndexOf('"', i + 1);
                    if (close > 0)
                    {
                        var font = code[(i + 1)..close].Split(',');
                        var style = font.Length > 1 ? font[1] : string.Empty;
                        Change(look with
                        {
                            Font = font[0] is "-" or "" or "+" ? look.Font : font[0],
                            Bold = style.Contains("Bold", StringComparison.OrdinalIgnoreCase),
                            Italic = style.Contains("Italic", StringComparison.OrdinalIgnoreCase) || style.Contains("Oblique", StringComparison.OrdinalIgnoreCase),
                        });
                        i = close;
                    }

                    break;
                case >= '0' and <= '9':
                    var digits = i;
                    while (digits < code.Length && char.IsAsciiDigit(code[digits]) && digits < i + 3)
                    {
                        digits++;
                    }

                    Change(look with { Size = Math.Clamp(int.Parse(code.AsSpan(i, digits - i), NumberStyles.None, CultureInfo.InvariantCulture), 1, 409) });
                    i = digits - 1;
                    break;
            }
        }

        Flush();
        return parts;

        void Change(Look next)
        {
            Flush();
            look = next;
        }

        void Flush()
        {
            if (words.Length > 0)
            {
                parts[at].Add(new TextPiece(words.ToString(), look));
                words.Clear();
            }
        }
    }
}
