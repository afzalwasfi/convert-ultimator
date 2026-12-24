using System.Text;

namespace ConvertUltimator.Core.Converters.Documents.Tables;

/// <summary>Comma, semicolon, tab and pipe separated text.</summary>
internal static class DelimitedText
{
    private static readonly char[] Separators = [',', ';', '\t', '|'];

    /// <summary>The separator that splits the first lines into the most, and most equal, columns.</summary>
    public static char Detect(string text, bool tabs)
    {
        // Excel writes this line and reads it back.
        if (text.StartsWith("sep=", StringComparison.OrdinalIgnoreCase) && text.Length > 4 && Separators.Contains(text[4]))
        {
            return text[4];
        }

        var sample = text.Length > 64 * 1024 ? text[..(64 * 1024)] : text;
        var best = (Separator: tabs ? '\t' : ',', Score: 0d);
        foreach (var separator in tabs ? ['\t', ',', ';', '|'] : Separators)
        {
            var widths = Rows(sample, separator).Take(50).Where(r => r.Length > 1 || r[0].Length > 0).Select(r => r.Length).ToList();
            if (widths.Count == 0)
            {
                break;
            }

            var usual = widths.GroupBy(w => w).OrderByDescending(g => g.Count()).ThenByDescending(g => g.Key).First();
            var score = usual.Key < 2 ? 0 : (double)usual.Count() / widths.Count * (1 + (Math.Min(usual.Key, 20) / 100d));
            if (score > best.Score + 0.001)
            {
                best = (separator, score);
            }
        }

        return best.Separator;
    }

    /// <summary>Follows RFC 4180, and is forgiving where real files don't. Rows come one at a time, so size doesn't matter.</summary>
    public static IEnumerable<string[]> Rows(string text, char separator)
    {
        var at = 0;
        if (text.StartsWith("sep=", StringComparison.OrdinalIgnoreCase) && text.Length > 4 && text[4] == separator)
        {
            at = text.IndexOf('\n') is var line and >= 0 ? line + 1 : text.Length;
        }

        var row = new List<string>();
        var cell = new StringBuilder();
        while (at < text.Length)
        {
            if (text[at] == '"')
            {
                at = Quoted(text, at + 1, cell);
            }

            var end = at;
            while (end < text.Length && text[end] != separator && text[end] is not ('\r' or '\n'))
            {
                end++;
            }

            row.Add(cell.Length == 0 ? text[at..end] : cell.Append(text, at, end - at).ToString());
            cell.Clear();
            at = end + 1;
            if (end >= text.Length)
            {
                break;
            }

            if (text[end] == separator)
            {
                if (at == text.Length)
                {
                    row.Add(string.Empty);
                }

                continue;
            }

            at += text[end] == '\r' && at < text.Length && text[at] == '\n' ? 1 : 0;
            yield return [.. row];
            row.Clear();
        }

        if (row.Count > 0)
        {
            yield return [.. row];
        }
    }

    private static int Quoted(string text, int at, StringBuilder cell)
    {
        while (at < text.Length)
        {
            var end = text.IndexOf('"', at);
            if (end < 0)
            {
                cell.Append(text, at, text.Length - at);
                return text.Length;
            }

            cell.Append(text, at, end - at);
            if (end + 1 < text.Length && text[end + 1] == '"')
            {
                cell.Append('"');
                at = end + 2;
                continue;
            }

            return end + 1;
        }

        return at;
    }

    /// <summary>With a mark at the start, because Excel takes the file for another encoding without it.</summary>
    public static StreamWriter Create(string path) => new(path, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), 1 << 16);

    public static void Write(TextWriter output, IReadOnlyList<string> row, char separator)
    {
        for (var i = 0; i < row.Count; i++)
        {
            if (i > 0)
            {
                output.Write(separator);
            }

            var cell = row[i];
            if (cell.AsSpan().IndexOfAny(separator, '"', '\n') >= 0 || cell.Contains('\r') || (cell.Length > 0 && (cell[0] == ' ' || cell[^1] == ' ')) || (row.Count == 1 && cell.Length == 0))
            {
                output.Write('"');
                output.Write(cell.Replace("\"", "\"\"", StringComparison.Ordinal));
                output.Write('"');
            }
            else
            {
                output.Write(cell);
            }
        }

        output.Write("\r\n");
    }

    /// <summary>
    /// Whether a spreadsheet that opens this text would take it for a formula, which can call programs or send data.
    /// Phone numbers such as "+92 300 1234567" are fine.
    /// </summary>
    public static bool IsRisky(string text) => text.Length > 0
        && (text[0] is '=' or '@' or '\t' or '\r' || (text[0] is '+' or '-' && text.AsSpan(1).IndexOfAnyExcept("0123456789 .,()/-") >= 0));
}
