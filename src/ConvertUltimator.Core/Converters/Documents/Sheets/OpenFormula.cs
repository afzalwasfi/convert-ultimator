using System.Text;

namespace ConvertUltimator.Core.Converters.Documents.Sheets;

/// <summary>Changes formulas between the way Excel writes them and the way OpenDocument does.</summary>
internal static class OpenFormula
{
    private const string Newer = "COM.MICROSOFT.";

    private static readonly Dictionary<string, string> Older = new(StringComparer.OrdinalIgnoreCase)
    {
        ["LEGACY.CHIDIST"] = "CHIDIST",
        ["LEGACY.CHIINV"] = "CHIINV",
        ["LEGACY.CHITEST"] = "CHITEST",
        ["LEGACY.FDIST"] = "FDIST",
        ["LEGACY.FINV"] = "FINV",
        ["LEGACY.NORMSDIST"] = "NORMSDIST",
        ["LEGACY.NORMSINV"] = "NORMSINV",
        ["LEGACY.TDIST"] = "TDIST",
    };

    private static readonly Dictionary<string, string> Back = Older.ToDictionary(p => p.Value, p => p.Key, StringComparer.OrdinalIgnoreCase);

    /// <returns>Null when Excel has no way to write it.</returns>
    public static string? ToExcel(string formula)
    {
        var start = formula.IndexOf('=');
        if (start is < 0 or > 12)
        {
            return null;
        }

        var result = new StringBuilder();
        var braces = 0;
        for (var i = start + 1; i < formula.Length; i++)
        {
            var c = formula[i];
            switch (c)
            {
                case '"' or '\'':
                    var end = formula.IndexOf(c, i + 1);
                    end = end < 0 ? formula.Length - 1 : end;
                    result.Append(formula, i, end - i + 1);
                    i = end;
                    break;
                case '[':
                    var close = Close(formula, i);
                    if (close < 0 || Place(formula[(i + 1)..close]) is not { } place)
                    {
                        return null;
                    }

                    result.Append(place);
                    i = close;
                    break;
                case '{' or '}':
                    braces += c == '{' ? 1 : -1;
                    result.Append(c);
                    break;
                case '|' when braces > 0:
                    result.Append(';');
                    break;
                case ';' or '~':
                    result.Append(',');
                    break;
                case '!':
                    result.Append(' ');
                    break;
                default:
                    if (char.IsAsciiLetter(c))
                    {
                        var stop = i;
                        while (stop < formula.Length && (char.IsLetterOrDigit(formula[stop]) || formula[stop] is '.' or '_'))
                        {
                            stop++;
                        }

                        var word = formula[i..stop];
                        var call = stop < formula.Length && formula[stop] == '(';
                        if (call && word.StartsWith("ORG.", StringComparison.OrdinalIgnoreCase))
                        {
                            return null;
                        }

                        result.Append(call && word.StartsWith(Newer, StringComparison.OrdinalIgnoreCase) ? "_xlfn." + word[Newer.Length..] : call ? Older.GetValueOrDefault(word, word) : word);
                        i = stop - 1;
                        break;
                    }

                    result.Append(c);
                    break;
            }
        }

        return result.Length == 0 ? null : result.ToString();
    }

    /// <summary>"$Sheet1.$A$1:.$B$3" becomes "Sheet1!$A$1:$B$3".</summary>
    public static string? Place(string text)
    {
        if (text.Contains("#REF!", StringComparison.Ordinal))
        {
            return "#REF!";
        }

        // Another file: 'file:///a.ods'#$Sheet1.A1
        if (text.Contains("'#", StringComparison.Ordinal))
        {
            return null;
        }

        var colon = Outside(text, ':');
        var (sheet, cell) = Part(colon < 0 ? text : text[..colon]);
        if (cell is null)
        {
            return null;
        }

        var result = cell;
        if (colon >= 0)
        {
            var (last, end) = Part(text[(colon + 1)..]);
            if (end is null)
            {
                return null;
            }

            result += ":" + end;
            sheet = last is not null && sheet is not null && last != sheet ? Quote(sheet + ":" + last) : sheet is null ? null : Quote(sheet);
        }
        else
        {
            sheet = sheet is null ? null : Quote(sheet);
        }

        return sheet is null ? result : sheet + "!" + result;
    }

    /// <summary>The area in "Sheet1.A5:Sheet1.O38", and the name of its sheet.</summary>
    public static (string? Sheet, CellArea Area)? Area(string? text)
    {
        if (text is null || Place(text) is not { } place)
        {
            return null;
        }

        var cut = place.LastIndexOf('!');
        return CellUnits.Area(place.AsSpan(cut + 1)) is { } area ? (cut < 0 ? null : place[..cut].Trim('\'').Replace("''", "'", StringComparison.Ordinal), area) : null;
    }

    /// <summary>Several places with spaces between them.</summary>
    public static IEnumerable<string> Split(string? text)
    {
        while (!string.IsNullOrEmpty(text))
        {
            var cut = Outside(text, ' ');
            var one = cut < 0 ? text : text[..cut];
            if (one.Length > 0)
            {
                yield return one;
            }

            text = cut < 0 ? null : text[(cut + 1)..];
        }
    }

    public static string FromExcel(string formula)
    {
        // Places first, as they are the same to Excel wherever they stand.
        var result = new StringBuilder("of:=");
        var braces = 0;
        for (var i = 0; i < formula.Length;)
        {
            var c = formula[i];
            if (c == '"')
            {
                var end = formula.IndexOf('"', i + 1);
                end = end < 0 ? formula.Length - 1 : end;
                result.Append(formula, i, end - i + 1);
                i = end + 1;
            }
            else if (c is '\'' or '$' || char.IsLetterOrDigit(c) || c is '_' or '\\')
            {
                var end = Word(formula, i);
                var word = formula[i..end];
                i = end;
                if (i < formula.Length && formula[i] == '(')
                {
                    word = word.StartsWith("_xlfn.", StringComparison.OrdinalIgnoreCase) ? Newer + word[6..].Replace("_xlws.", string.Empty, StringComparison.OrdinalIgnoreCase) : Back.GetValueOrDefault(word, word);
                }
                else if (Reference(word, formula, ref i) is { } place)
                {
                    word = place;
                }

                result.Append(word);
            }
            else
            {
                braces += c == '{' ? 1 : c == '}' ? -1 : 0;
                result.Append(c == ',' ? ';' : c == ';' && braces > 0 ? '|' : c);
                i++;
            }
        }

        return result.ToString();
    }

    /// <summary>A name, number, or place with the sheet before it.</summary>
    private static int Word(string text, int at)
    {
        while (at < text.Length)
        {
            if (text[at] == '\'')
            {
                var end = text.IndexOf('\'', at + 1);
                if (end < 0)
                {
                    return text.Length;
                }

                at = end + 1;
            }
            else if (char.IsLetterOrDigit(text[at]) || text[at] is '_' or '.' or '$' or '!' or '\\' || (text[at] == '#' && at > 0 && text[at - 1] == '!'))
            {
                at++;
            }
            else
            {
                break;
            }
        }

        return at;
    }

    private static string? Reference(string word, string formula, ref int at)
    {
        var cut = word.LastIndexOf('!');
        var sheet = cut < 0 ? null : word[..cut];
        var cell = word[(cut + 1)..];
        string? last = null;
        if (at < formula.Length && formula[at] == ':')
        {
            var end = Word(formula, at + 1);
            last = formula[(at + 1)..end];
            if (sheet is null && last.Contains('!'))
            {
                // Sheet1:Sheet3!A1
                var stop = last.LastIndexOf('!');
                if (CellUnits.Area(last.AsSpan(stop + 1)) is null)
                {
                    return null;
                }

                at = end;
                return "[$" + word + "." + last[(stop + 1)..] + ":$" + last[..stop] + "." + last[(stop + 1)..] + "]";
            }

            if (CellUnits.Area(cell + ":" + last) is null)
            {
                return null;
            }

            at = end;
            return "[" + (sheet is null ? string.Empty : "$" + sheet) + "." + cell + ":." + last + "]";
        }

        return CellUnits.Area(cell) is null || cell.All(char.IsAsciiDigit) ? null : "[" + (sheet is null ? string.Empty : "$" + sheet) + "." + cell + "]";
    }

    private static int Close(string text, int at)
    {
        for (var i = at + 1; i < text.Length; i++)
        {
            if (text[i] == '\'')
            {
                i = text.IndexOf('\'', i + 1);
                if (i < 0)
                {
                    return -1;
                }
            }
            else if (text[i] == ']')
            {
                return i;
            }
        }

        return -1;
    }

    private static int Outside(string text, char mark)
    {
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            quoted ^= text[i] == '\'';
            if (text[i] == mark && !quoted)
            {
                return i;
            }
        }

        return -1;
    }

    private static (string? Sheet, string? Cell) Part(string text)
    {
        // The last dot, as names of sheets can have dots too when they are quoted.
        var dot = text.LastIndexOf('.');
        var cell = dot < 0 ? text : text[(dot + 1)..];
        if (cell.Length == 0 || !cell.All(c => char.IsAsciiLetterOrDigit(c) || c == '$'))
        {
            return (null, null);
        }

        var sheet = dot <= 0 ? null : text[..dot].TrimStart('$');
        return (string.IsNullOrEmpty(sheet) ? null : sheet.Trim('\'').Replace("''", "'", StringComparison.Ordinal), cell);
    }

    public static string Quote(string sheet) => sheet.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or ':') && !char.IsAsciiDigit(sheet[0]) && CellUnits.Area(sheet) is null ? sheet : "'" + sheet.Replace("'", "''", StringComparison.Ordinal) + "'";
}
