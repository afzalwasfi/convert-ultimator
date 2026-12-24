using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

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

                    result.Append(Whole(place));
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

    /// <summary>A1:A1048576 is written A:A in Excel, and A1:XFD1 is written 1:1.</summary>
    private static string Whole(string place) => place.EndsWith("1048576", StringComparison.Ordinal) ? Regex.Replace(place, @"(?<=^|!)(\$?[A-Z]{1,3})\$?1:(\$?[A-Z]{1,3})\$?1048576$", "$1:$2")
        : place.Contains("XFD", StringComparison.Ordinal) ? Regex.Replace(place, @"(?<=^|!)\$?A(\$?[0-9]+):\$?XFD(\$?[0-9]+)$", "$1:$2") : place;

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

    /// <param name="sheets">What each sheet is called in the new file.</param>
    public static string Write(FormulaNode node, Func<string, string> sheets)
    {
        var text = new StringBuilder();
        Write(node, text, sheets, false);
        return text.ToString();
    }

    private static void Write(FormulaNode node, StringBuilder text, Func<string, string> sheets, bool listed)
    {
        switch (node)
        {
            case FlagNode flag:
                text.Append(flag.Value ? "TRUE" : "FALSE").Append(listed ? string.Empty : "()");
                break;
            case PlaceNode place:
                text.Append('[').Append(Place(place, sheets)).Append(']');
                break;
            case NameNode name:
                text.Append(name.Sheet is null ? string.Empty : "$" + Quote(sheets(name.Sheet)) + ".").Append(name.Name);
                break;
            case ListNode list:
                text.Append('{');
                for (var r = 0; r < list.Rows.Count; r++)
                {
                    text.Append(r == 0 ? string.Empty : "|");
                    All(list.Rows[r], true);
                }

                text.Append('}');
                break;
            case CallNode call:
                text.Append(call.Name.StartsWith("_xlfn.", StringComparison.OrdinalIgnoreCase) ? Newer + call.Name[6..].Replace("_xlws.", string.Empty, StringComparison.OrdinalIgnoreCase) : Back.GetValueOrDefault(call.Name, call.Name)).Append('(');
                All(call.Values, false);
                text.Append(')');
                break;
            case PairNode pair:
                Write(pair.Left, text, sheets, false);
                text.Append(pair.Sign switch { "," => "~", " " => "!", _ => pair.Sign });
                Write(pair.Right, text, sheets, false);
                break;
            case SignNode { Sign: '%' } part:
                Write(part.Inside, text, sheets, false);
                text.Append('%');
                break;
            case SignNode sign:
                text.Append(sign.Sign);
                Write(sign.Inside, text, sheets, false);
                break;
            case BracketNode bracket:
                text.Append('(');
                Write(bracket.Inside, text, sheets, false);
                text.Append(')');
                break;
            default:
                text.Append(FormulaTree.Write(node));
                break;
        }

        void All(IReadOnlyList<FormulaNode> nodes, bool list)
        {
            for (var i = 0; i < nodes.Count; i++)
            {
                text.Append(i == 0 ? string.Empty : ";");
                Write(nodes[i], text, sheets, list);
            }
        }
    }

    /// <summary>"$Sheet1.$A$1:.$B$3", which stands in square brackets in formulas.</summary>
    public static string Place(PlaceNode place, Func<string, string> sheets)
    {
        var (area, stays) = (place.Area, place.Stays);

        // Whole rows and columns are written out, as every program knows that.
        var first = Cell(area.Row, area.Column, stays.Row || place.WholeColumns, stays.Column || place.WholeRows);
        var start = (place.Sheet is null ? string.Empty : "$" + Quote(sheets(place.Sheet))) + "." + first;
        return place.Single ? start : start + ":" + (place.LastSheet is null ? string.Empty : "$" + Quote(sheets(place.LastSheet))) + "." + Cell(area.LastRow, area.LastColumn, stays.LastRow || place.WholeColumns, stays.LastColumn || place.WholeRows);

        static string Cell(int row, int column, bool rowStays, bool columnStays) => (columnStays ? "$" : string.Empty) + CellUnits.ColumnName(column) + (rowStays ? "$" : string.Empty) + (row + 1).ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>"Sheet1.A5:Sheet1.O38"</summary>
    public static string Place(string sheet, CellArea area) => $"{Quote(sheet)}.{CellUnits.Name(area.Row, area.Column)}:{Quote(sheet)}.{CellUnits.Name(area.LastRow, area.LastColumn)}";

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
