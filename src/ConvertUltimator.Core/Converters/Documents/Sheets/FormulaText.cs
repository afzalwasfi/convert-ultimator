using System.Globalization;
using System.Text;

namespace ConvertUltimator.Core.Converters.Documents.Sheets;

/// <summary>Changes the places a formula names, without understanding the rest of it.</summary>
internal static class FormulaText
{
    /// <summary>What the formula becomes when its cell is copied elsewhere: A1 moves along and $A$1 doesn't.</summary>
    public static string Move(string formula, int rows, int columns) => rows == 0 && columns == 0 ? formula : Change(formula, (text, _) => Shift(text, rows, columns));

    /// <summary>Calls <paramref name="change"/> for each cell name, such as A1 or $B$7, with what stands before it.</summary>
    /// <returns>The formula with what it returned.</returns>
    public static string Change(string formula, Func<string, string, string> change)
    {
        var result = new StringBuilder(formula.Length + 16);
        for (var i = 0; i < formula.Length;)
        {
            var c = formula[i];
            if (c is '"' or '\'')
            {
                // Words, or the name of a sheet. Two marks after each other stand for one.
                var end = formula.IndexOf(c, i + 1);
                end = end < 0 ? formula.Length - 1 : end;
                result.Append(formula, i, end - i + 1);
                i = end + 1;
            }
            else if (c == '[')
            {
                // The column of a table, or another workbook.
                var (end, deep) = (i, 0);
                for (; end < formula.Length; end++)
                {
                    deep += formula[end] == '[' ? 1 : formula[end] == ']' ? -1 : 0;
                    if (deep == 0)
                    {
                        break;
                    }
                }

                end = Math.Min(end, formula.Length - 1);
                result.Append(formula, i, end - i + 1);
                i = end + 1;
            }
            else if (IsName(c))
            {
                var end = i;
                while (end < formula.Length && IsName(formula[end]))
                {
                    end++;
                }

                var word = formula[i..end];
                result.Append(IsPlace(word) && (end == formula.Length || formula[end] is not ('(' or '!')) ? change(word, result.ToString()) : word);
                i = end;
            }
            else
            {
                result.Append(c);
                i++;
            }
        }

        return result.ToString();
    }

    private static bool IsName(char c) => char.IsLetterOrDigit(c) || c is '$' or '_' or '.' or '\\' or '?';

    private static bool IsPlace(string word)
    {
        var at = 0;
        at += at < word.Length && word[at] == '$' ? 1 : 0;
        var letters = at;
        while (at < word.Length && char.IsAsciiLetter(word[at]))
        {
            at++;
        }

        letters = at - letters;
        at += letters > 0 && at < word.Length && word[at] == '$' ? 1 : 0;
        var digits = at;
        while (at < word.Length && char.IsAsciiDigit(word[at]))
        {
            at++;
        }

        return at == word.Length && letters is > 0 and <= 3 && at - digits is > 0 and <= 7;
    }

    private static string Shift(string place, int rows, int columns)
    {
        if (CellUnits.Area(place) is not { } area)
        {
            return place;
        }

        var fixedColumn = place[0] == '$';
        var fixedRow = place.LastIndexOf('$') > 0;

        // Going over the edge comes back on the other side, as in Excel.
        var column = fixedColumn ? area.Column : (area.Column + columns + WorkSheet.MostColumns) % WorkSheet.MostColumns;
        var row = fixedRow ? area.Row : (area.Row + rows + WorkSheet.MostRows) % WorkSheet.MostRows;
        return (fixedColumn ? "$" : string.Empty) + CellUnits.ColumnName(column) + (fixedRow ? "$" : string.Empty) + (row + 1).ToString(CultureInfo.InvariantCulture);
    }
}
