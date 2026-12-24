using System.Buffers;
using System.Globalization;
using System.Text;

namespace ConvertUltimator.Core.Converters.Documents.Pdf;

/// <summary>Characters: cleaning them, and putting right-to-left text back into the order it is typed in.</summary>
internal static class TextOrder
{
    private const string Urdu = "\u0679\u0688\u0691\u06BA\u06BE\u06C1\u06D2";
    private static readonly SearchValues<char> UrduLetters = SearchValues.Create(Urdu);

    /// <summary>Removes what can't be in a document, and takes joined letters such as "ﬁ" apart.</summary>
    public static string Normalise(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        // Nearly every character is an ordinary letter.
        if (text.Length == 1 && text[0] is >= ' ' and < '\u007F')
        {
            return text;
        }

        var clean = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                clean.Append(c).Append(text[++i]);
            }
            else if (char.IsWhiteSpace(c) || c == '\u00A0')
            {
                clean.Append(' ');
            }
            else if (char.IsControl(c) || char.IsSurrogate(c) || c is '\uFFFE' or '\uFFFF' or '\uFEFF' or '\u200B' or '\u200E' or '\u200F' or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069'))
            {
                continue;
            }
            else if (c is (>= '\uFB00' and <= '\uFDCF') or (>= '\uFE70' and <= '\uFEFC') or (>= '\u2E80' and <= '\u2FD5') or (>= '\uF900' and <= '\uFAFF'))
            {
                clean.Append(c.ToString().Normalize(NormalizationForm.FormKC));
            }
            else
            {
                clean.Append(c);
            }
        }

        return clean.ToString();
    }

    public static bool IsRtl(char c) => c is (>= '\u0590' and <= '\u08FF' and not (>= '\u0660' and <= '\u0669') and not (>= '\u06F0' and <= '\u06F9') and not '\u060C' and not '\u066A') or (>= '\uFB1D' and <= '\uFDFF') or (>= '\uFE70' and <= '\uFEFE');

    private static bool IsNumber(char c) => char.IsDigit(c);

    /// <summary>Scripts that put no space between words, so none may appear where two lines are joined.</summary>
    public static bool IsUnspaced(char c) => c is (>= '\u3000' and <= '\u30FF') or (>= '\u3400' and <= '\u9FFF') or (>= '\uFF00' and <= '\uFFEF') or (>= '\u0E00' and <= '\u0EFF') or (>= '\u1000' and <= '\u109F') or (>= '\u1780' and <= '\u17FF') or (>= '\uD840' and <= '\uD87F');

    public static bool IsEastAsian(char c) => c is (>= '\u2E80' and <= '\u9FFF') or (>= '\uAC00' and <= '\uD7AF') or (>= '\uF900' and <= '\uFAFF') or (>= '\uFF00' and <= '\uFFEF') or (>= '\u1100' and <= '\u11FF') or (>= '\uD840' and <= '\uD87F');

    /// <summary>More letters are written from right to left than from left to right.</summary>
    public static bool MostlyRtl(IEnumerable<string> texts)
    {
        int right = 0, left = 0;
        foreach (var text in texts)
        {
            foreach (var c in text)
            {
                if (IsRtl(c))
                {
                    right++;
                }
                else if (char.IsLetter(c))
                {
                    left++;
                }
            }
        }

        return right > left;
    }

    /// <summary>
    /// Takes a printed line from left to right and returns it in the order it is read and typed.
    /// This undoes the last step of the Unicode bidirectional algorithm: every run is turned round again by its level.
    /// </summary>
    public static List<Glyph> ToReadingOrder(List<Glyph> line, bool rtl)
    {
        var any = rtl;
        foreach (var glyph in line)
        {
            any |= IsRtl(glyph.Text[0]);
        }

        if (!any)
        {
            return line;
        }

        var n = line.Count;
        var levels = new int[n];
        for (var i = 0; i < n; i++)
        {
            var c = line[i].Text[0];
            levels[i] = IsRtl(c) ? 1 : char.IsLetter(c) || IsNumber(c) ? (rtl ? 2 : 0) : -1;
        }

        for (var i = 0; i < n; i++)
        {
            if (levels[i] >= 0)
            {
                continue;
            }

            var end = i;
            while (end < n && levels[end] < 0)
            {
                end++;
            }

            var before = i > 0 ? levels[i - 1] : -1;
            var after = end < n ? levels[end] : -1;
            int level;
            if (rtl)
            {
                // Between two foreign words the space belongs to them; between two numbers only a point or colon does.
                var words = before == 2 && after == 2 && (HasLetterNear(line, i - 1, -1) || HasLetterNear(line, end, 1));
                var number = before == 2 && after == 2 && end - i == 1 && line[i].Text[0] is '.' or ',' or ':' or '/' or '-' or '\u066B' or '\u066C';
                level = words || (number && before == 2 && after == 2) ? 2 : 1;
                if (level == 1 && before == 2 && line[i].Text[0] == '%')
                {
                    levels[i] = 2;
                    continue;
                }
            }
            else
            {
                level = before == 1 && after == 1 ? 1 : 0;
            }

            for (; i < end; i++)
            {
                levels[i] = level;
            }

            i--;
        }

        if (!rtl)
        {
            // A number inside Arabic words, in a line that is otherwise from left to right.
            for (var i = 1; i < n; i++)
            {
                if (levels[i] == 0 && levels[i - 1] == 1)
                {
                    var end = i;
                    while (end < n && levels[end] == 0 && !char.IsLetter(line[end].Text[0]))
                    {
                        end++;
                    }

                    if (end < n && levels[end] == 1)
                    {
                        for (var k = i; k < end; k++)
                        {
                            levels[k] = IsNumber(line[k].Text[0]) || (k > i && k + 1 < end && levels[k - 1] == 2 && IsNumber(line[k + 1].Text[0]) && !line[k].IsSpace) ? 2 : 1;
                        }
                    }

                    i = end;
                }
            }
        }

        var order = line.ToArray();
        for (var level = 2; level >= 1; level--)
        {
            for (var i = 0; i < n; i++)
            {
                if (levels[i] < level)
                {
                    continue;
                }

                var end = i;
                while (end < n && levels[end] >= level)
                {
                    end++;
                }

                Array.Reverse(order, i, end - i);
                Array.Reverse(levels, i, end - i);
                i = end;
            }
        }

        FixBrackets(order, levels);
        return [.. order];
    }

    private static bool HasLetterNear(List<Glyph> line, int at, int step)
    {
        for (; at >= 0 && at < line.Count && !line[at].IsSpace; at += step)
        {
            if (char.IsLetter(line[at].Text[0]))
            {
                return !IsRtl(line[at].Text[0]);
            }
        }

        return false;
    }

    /// <summary>Some programs store the bracket that is printed, others the one that was typed; closing before opening gives it away.</summary>
    private static void FixBrackets(Glyph[] line, int[] levels)
    {
        const string Pairs = "()[]{}«»<>";
        int depth = 0, wrong = 0, right = 0;
        for (var i = 0; i < line.Length; i++)
        {
            var at = levels[i] == 1 && line[i].Text.Length == 1 ? Pairs.IndexOf(line[i].Text[0], StringComparison.Ordinal) : -1;
            if (at < 0)
            {
                continue;
            }

            if (at % 2 == 0)
            {
                depth++;
            }
            else if (depth > 0)
            {
                depth--;
                right++;
            }
            else
            {
                wrong++;
            }
        }

        if (wrong == 0 || wrong <= right || depth == 0)
        {
            return;
        }

        for (var i = 0; i < line.Length; i++)
        {
            var at = levels[i] == 1 && line[i].Text.Length == 1 ? Pairs.IndexOf(line[i].Text[0], StringComparison.Ordinal) : -1;
            if (at >= 0)
            {
                line[i].Text = Pairs[at ^ 1].ToString();
            }
        }
    }

    /// <summary>
    /// A PDF often stores one code for letters that are drawn alike, so Urdu comes out with the Arabic yeh and kaf.
    /// They look the same but can't be searched or spell-checked. The heh stays: it stands for two Urdu letters.
    /// </summary>
    public static bool IsUrdu(string text) => text.AsSpan().ContainsAny(UrduLetters);

    public static string ToUrdu(string text) => text.Replace('\u064A', '\u06CC').Replace('\u0643', '\u06A9');

    public static string CultureOf(string text)
    {
        foreach (var c in text)
        {
            if (c is >= '\u3040' and <= '\u30FF')
            {
                return "ja-JP";
            }

            if (c is >= '\uAC00' and <= '\uD7AF')
            {
                return "ko-KR";
            }
        }

        return "zh-CN";
    }

    public static string Invariant(this double value, string format = "0.##") => value.ToString(format, CultureInfo.InvariantCulture);
}
