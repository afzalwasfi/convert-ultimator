using System.Globalization;
using System.Text;
using ConvertUltimator.Core.Converters.Documents.Layout;

namespace ConvertUltimator.Core.Converters.Documents.Sheets;

/// <summary>Works out the short formulas that rules use, such as AND($B2&gt;5,MOD(ROW(),2)=0). Anything it doesn't know gives no answer.</summary>
internal sealed class FormulaMath(Workbook book, DateTime now)
{
    private const int MostDepth = 60;

    /// <summary>How many cells may be looked at in total, so a rule that adds up a column for each of its cells can't take forever.</summary>
    private long _budget = 30_000_000;

    /// <returns>A number, text, true or false, <see cref="FormulaError"/>, or null for an empty cell.</returns>
    /// <param name="rows">How far the cell is from the one the formula was written for.</param>
    public object? Work(string formula, WorkSheet sheet, int row, int column, int rows, int columns)
    {
        try
        {
            return new Reader(this, formula.StartsWith('=') ? formula[1..] : formula, sheet, row, column, rows, columns, 0).All();
        }
        catch (UnknownFormulaException)
        {
            return FormulaError.Unknown;
        }
    }

    public static bool IsTrue(object? value) => value switch
    {
        bool b => b,
        double d => d != 0,
        _ => false,
    };

    /// <summary>Numbers come before words and words before true and false, as in Excel.</summary>
    public static int Compare(object? a, object? b)
    {
        a ??= b switch { string => string.Empty, bool => false, _ => 0d };
        b ??= a switch { string => string.Empty, bool => false, _ => 0d };
        return (a, b) switch
        {
            (double x, double y) => Math.Abs(x - y) <= Math.Abs(x) * 1e-15 ? 0 : x.CompareTo(y),
            (string x, string y) => string.Compare(x, y, StringComparison.CurrentCultureIgnoreCase),
            (bool x, bool y) => x.CompareTo(y),
            _ => Kind(a).CompareTo(Kind(b)),
        };

        static int Kind(object value) => value switch { double => 0, string => 1, _ => 2 };
    }

    public static object? Value(in SheetCell cell) => cell.Kind switch
    {
        CellKind.Number => cell.Number,
        CellKind.Text => cell.Text,
        CellKind.Flag => cell.Number != 0,
        CellKind.Error => FormulaError.InCell,
        _ => null,
    };

    /// <summary>Whether a value meets a condition such as "&gt;5" or "ap*".</summary>
    private static bool Meets(object? value, object? wanted)
    {
        if (wanted is not string text)
        {
            return value is not null && Compare(value, wanted) == 0;
        }

        var sign = text.StartsWith("<=", StringComparison.Ordinal) || text.StartsWith(">=", StringComparison.Ordinal) || text.StartsWith("<>", StringComparison.Ordinal) ? text[..2] : text.Length > 0 && text[0] is '<' or '>' or '=' ? text[..1] : string.Empty;
        var rest = text[sign.Length..];
        if (double.TryParse(rest, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
        {
            return value is double have ? sign switch { "<" => have < number, ">" => have > number, "<=" => have <= number, ">=" => have >= number, "<>" => have != number, _ => have == number } : sign == "<>";
        }

        var same = Like(value as string ?? string.Empty, rest);
        return sign == "<>" ? !same : sign is "" or "=" && same && (value is string || rest.Length == 0);
    }

    /// <summary>With * for any letters and ? for one.</summary>
    private static bool Like(string text, string pattern)
    {
        int t = 0, p = 0, star = -1, mark = 0;
        while (t < text.Length)
        {
            if (p < pattern.Length && pattern[p] == '*')
            {
                (star, mark) = (p++, t);
            }
            else if (p < pattern.Length && (pattern[p] == '?' || char.ToUpperInvariant(pattern[p]) == char.ToUpperInvariant(text[t])))
            {
                (t, p) = (t + 1, p + 1);
            }
            else if (star >= 0)
            {
                (p, t) = (star + 1, ++mark);
            }
            else
            {
                return false;
            }
        }

        return pattern.AsSpan(p).IndexOfAnyExcept('*') < 0;
    }

    private sealed class UnknownFormulaException : Exception;

    private sealed record Range(WorkSheet Sheet, CellArea Area);

    private sealed class Reader(FormulaMath owner, string text, WorkSheet sheet, int row, int column, int rows, int columns, int depth)
    {
        private int _at;
        private int _deep = depth;

        public object? All()
        {
            var value = Single(Comparison());
            Space();
            return _at == text.Length ? value : throw new UnknownFormulaException();
        }

        private void Space()
        {
            while (_at < text.Length && text[_at] is ' ' or '\n' or '\r' or '\t')
            {
                _at++;
            }
        }

        private bool Take(string sign)
        {
            Space();
            if (string.CompareOrdinal(text, _at, sign, 0, sign.Length) != 0)
            {
                return false;
            }

            _at += sign.Length;
            return true;
        }

        private object? Comparison()
        {
            if (++_deep > MostDepth)
            {
                throw new UnknownFormulaException();
            }

            var left = Joined();
            while (true)
            {
                var sign = Take("<=") ? "<=" : Take(">=") ? ">=" : Take("<>") ? "<>" : Take("<") ? "<" : Take(">") ? ">" : Take("=") ? "=" : null;
                if (sign is null)
                {
                    _deep--;
                    return left;
                }

                var (a, b) = (Single(left), Single(Joined()));
                if (a is FormulaError || b is FormulaError)
                {
                    left = a is FormulaError ? a : b;
                    continue;
                }

                var order = Compare(a, b);
                left = sign switch { "<=" => order <= 0, ">=" => order >= 0, "<>" => order != 0, "<" => order < 0, ">" => order > 0, _ => order == 0 };
            }
        }

        private object? Joined()
        {
            var left = Sum();
            while (Take("&"))
            {
                left = Words(left) + Words(Sum());
            }

            return left;
        }

        private object? Sum()
        {
            var left = Product();
            while (true)
            {
                var sign = Take("+") ? 1 : Take("-") ? -1 : 0;
                if (sign == 0)
                {
                    return left;
                }

                left = Math2(left, Product(), (a, b) => a + (sign * b));
            }
        }

        private object? Product()
        {
            var left = Power();
            while (true)
            {
                if (Take("*"))
                {
                    left = Math2(left, Power(), (a, b) => a * b);
                }
                else if (Take("/"))
                {
                    left = Math2(left, Power(), (a, b) => b == 0 ? double.NaN : a / b);
                }
                else
                {
                    return left;
                }
            }
        }

        private object? Power()
        {
            var left = Sign();
            while (Take("^"))
            {
                left = Math2(left, Sign(), Math.Pow);
            }

            return left;
        }

        private object? Sign()
        {
            if (Take("-"))
            {
                return Math2(0d, Nested(Sign), (_, b) => -b);
            }

            if (Take("+"))
            {
                return Nested(Sign);
            }

            var value = Atom();
            while (Take("%"))
            {
                value = Math2(value, 100d, (a, b) => a / b);
            }

            return value;
        }

        private object? Nested(Func<object?> next)
        {
            if (++_deep > MostDepth)
            {
                throw new UnknownFormulaException();
            }

            var value = next();
            _deep--;
            return value;
        }

        private object? Atom()
        {
            Space();
            if (_at >= text.Length)
            {
                throw new UnknownFormulaException();
            }

            if (Take("("))
            {
                var inside = Comparison();
                return Take(")") ? inside : throw new UnknownFormulaException();
            }

            var c = text[_at];
            if (c == '"')
            {
                var words = new StringBuilder();
                for (_at++; _at < text.Length; _at++)
                {
                    if (text[_at] == '"')
                    {
                        if (_at + 1 < text.Length && text[_at + 1] == '"')
                        {
                            _at++;
                        }
                        else
                        {
                            break;
                        }
                    }

                    words.Append(text[_at]);
                }

                _at++;
                return words.ToString();
            }

            if (c == '#')
            {
                while (_at < text.Length && text[_at] is not (',' or ')' or ' ' or '=' or '<' or '>'))
                {
                    _at++;
                }

                return FormulaError.InCell;
            }

            if (char.IsAsciiDigit(c) || c == '.')
            {
                var end = _at;
                while (end < text.Length && (char.IsAsciiDigit(text[end]) || text[end] == '.' || (text[end] is 'E' or 'e' && end + 1 < text.Length && (char.IsAsciiDigit(text[end + 1]) || text[end + 1] is '+' or '-')) || (text[end] is '+' or '-' && text[end - 1] is 'E' or 'e')))
                {
                    end++;
                }

                // 3:9 are whole rows.
                if (end < text.Length && text[end] == ':')
                {
                    return Place(sheet);
                }

                var number = double.TryParse(text.AsSpan(_at, end - _at), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : throw new UnknownFormulaException();
                _at = end;
                return number;
            }

            if (c == '\'')
            {
                var name = new StringBuilder();
                for (_at++; _at < text.Length; _at++)
                {
                    if (text[_at] == '\'')
                    {
                        if (_at + 1 < text.Length && text[_at + 1] == '\'')
                        {
                            _at++;
                        }
                        else
                        {
                            break;
                        }
                    }

                    name.Append(text[_at]);
                }

                _at++;
                return Take("!") ? Place(Sheet(name.ToString())) : throw new UnknownFormulaException();
            }

            var from = _at;
            var to = _at;
            while (to < text.Length && (char.IsLetterOrDigit(text[to]) || text[to] is '_' or '.' or '$' or '\\'))
            {
                to++;
            }

            if (to == from)
            {
                throw new UnknownFormulaException();
            }

            var word = text[from..to];
            if (to < text.Length && text[to] == '!')
            {
                _at = to + 1;
                return Place(Sheet(word));
            }

            if (to < text.Length && text[to] == '(')
            {
                _at = to + 1;
                return Function(word.StartsWith("_xlfn.", StringComparison.Ordinal) ? word[6..] : word);
            }

            if (word.Equals("TRUE", StringComparison.OrdinalIgnoreCase) || word.Equals("FALSE", StringComparison.OrdinalIgnoreCase))
            {
                _at = to;
                return word.Length == 4;
            }

            if (CellUnits.Area(word) is not null || (to < text.Length && text[to] == ':'))
            {
                return Place(sheet);
            }

            var named = owner.Named(word, sheet) ?? throw new UnknownFormulaException();
            _at = to;
            return new Reader(owner, named, sheet, row, column, 0, 0, _deep + 5).All2();
        }

        /// <summary>Like <see cref="All"/>, but a range stays a range.</summary>
        private object? All2()
        {
            var value = _deep > MostDepth ? throw new UnknownFormulaException() : Comparison();
            Space();
            return _at == text.Length ? value : throw new UnknownFormulaException();
        }

        private WorkSheet Sheet(string name) => owner.Find(name) ?? throw new UnknownFormulaException();

        private Range Place(WorkSheet on)
        {
            var end = _at;
            while (end < text.Length && (char.IsAsciiLetterOrDigit(text[end]) || text[end] is '$' or ':'))
            {
                end++;
            }

            var parts = text[_at..end].Split(':');
            if (parts.Length > 2 || CellUnits.Area(text.AsSpan(_at, end - _at)) is not { } area)
            {
                throw new UnknownFormulaException();
            }

            _at = end;
            var moved = parts.Length == 1 && area.Row == area.LastRow ? Moved(parts[0], area.Row, area.Column) : (area.Row, area.Column);
            if (parts.Length == 1)
            {
                return new Range(on, new CellArea(moved.Row, moved.Column, moved.Row, moved.Column));
            }

            if (CellUnits.Area(parts[0]) is { } a && CellUnits.Area(parts[1]) is { } b)
            {
                var (first, last) = (Moved(parts[0], a.Row, a.Column), Moved(parts[1], b.Row, b.Column));
                return new Range(on, new CellArea(Math.Min(first.Row, last.Row), Math.Min(first.Column, last.Column), Math.Max(first.Row, last.Row), Math.Max(first.Column, last.Column)));
            }

            return new Range(on, area);
        }

        private (int Row, int Column) Moved(string name, int r, int c) => (name.LastIndexOf('$') > 0 ? r : Math.Clamp(r + rows, 0, WorkSheet.MostRows - 1), name[0] == '$' ? c : Math.Clamp(c + columns, 0, WorkSheet.MostColumns - 1));

        private object? Single(object? value)
        {
            if (value is not Range range)
            {
                return value;
            }

            // A whole column where one value is meant stands for the cell in the same row.
            var r = range.Area.Row == range.Area.LastRow ? range.Area.Row : row >= range.Area.Row && row <= range.Area.LastRow ? row : range.Area.Row;
            var c = range.Area.Column == range.Area.LastColumn ? range.Area.Column : column >= range.Area.Column && column <= range.Area.LastColumn ? column : range.Area.Column;
            return range.Sheet.Cell(r, c) is { } cell ? Value(cell) : null;
        }

        private static string Words(object? value) => value switch
        {
            null => string.Empty,
            double d => NumberCode.Usual(d, CultureInfo.InvariantCulture, 20),
            bool b => b ? "TRUE" : "FALSE",
            string s => s,
            _ => throw new UnknownFormulaException(),
        };

        private string Word(object? value) => Words(Single(value));

        private double Number(object? value) => Single(value) switch
        {
            null => 0,
            double d => d,
            bool b => b ? 1 : 0,
            string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) => d,
            _ => throw new UnknownFormulaException(),
        };

        private object? Math2(object? a, object? b, Func<double, double, double> work)
        {
            (a, b) = (Single(a), Single(b));
            if (a is FormulaError || b is FormulaError)
            {
                return a is FormulaError ? a : b;
            }

            var made = work(Number(a), Number(b));
            return double.IsFinite(made) ? made : FormulaError.InCell;
        }

        private IEnumerable<object?> Each(object? value)
        {
            if (value is not Range range)
            {
                yield return value;
                yield break;
            }

            var at = range.Sheet.Place(range.Area.Row);
            for (var r = at < 0 ? ~at : at; r < range.Sheet.Rows.Count && range.Sheet.Rows[r].Index <= range.Area.LastRow; r++)
            {
                var cells = range.Sheet.Rows[r].Cells;
                var c = range.Sheet.Rows[r].Find(range.Area.Column);
                for (c = c < 0 ? ~c : c; c < cells.Count && cells[c].Column <= range.Area.LastColumn; c++)
                {
                    if (--owner._budget < 0)
                    {
                        throw new UnknownFormulaException();
                    }

                    if (cells[c].Kind != CellKind.Empty)
                    {
                        yield return Value(cells[c]);
                    }
                }
            }
        }

        private List<double> Numbers(IEnumerable<object?> values)
        {
            var all = new List<double>();
            foreach (var value in values)
            {
                foreach (var one in Each(value))
                {
                    if (one is double d)
                    {
                        all.Add(d);
                    }
                    else if (one is FormulaError)
                    {
                        throw new UnknownFormulaException();
                    }
                    else if (value is not Range && one is not null)
                    {
                        all.Add(Number(one));
                    }
                }
            }

            return all;
        }

        private object? Function(string name)
        {
            var values = new List<object?>();
            if (!Take(")"))
            {
                do
                {
                    Space();
                    values.Add(_at < text.Length && text[_at] is ',' or ')' ? null : Comparison());
                }
                while (Take(","));

                if (!Take(")"))
                {
                    throw new UnknownFormulaException();
                }
            }

            object? At(int i) => i < values.Count ? values[i] : throw new UnknownFormulaException();
            double N(int i, double other = double.NaN) => i < values.Count ? Number(values[i]) : double.IsNaN(other) ? throw new UnknownFormulaException() : other;
            string W(int i) => Word(At(i));
            var all = name.ToUpperInvariant();
            switch (all)
            {
                case "AND": return values.SelectMany(Each).Where(v => v is not (null or string)).All(IsTrue);
                case "OR": return values.SelectMany(Each).Any(IsTrue);
                case "XOR": return values.SelectMany(Each).Count(IsTrue) % 2 == 1;
                case "NOT": return !IsTrue(Single(At(0)));
                case "IF": return IsTrue(Single(At(0))) ? Single(At(1)) : values.Count > 2 ? Single(values[2]) : false;
                case "IFERROR" or "IFNA": return Single(At(0)) is FormulaError ? Single(At(1)) : Single(At(0));
                case "TRUE": return true;
                case "FALSE": return false;
                case "NA": return FormulaError.InCell;
                case "ISBLANK": return Single(At(0)) is null;
                case "ISNUMBER": return Single(At(0)) is double;
                case "ISTEXT": return Single(At(0)) is string;
                case "ISNONTEXT": return Single(At(0)) is not string;
                case "ISLOGICAL": return Single(At(0)) is bool;
                case "ISERROR" or "ISERR" or "ISNA": return Single(At(0)) is FormulaError;
                case "ISEVEN": return Math.Truncate(N(0)) % 2 == 0;
                case "ISODD": return Math.Truncate(N(0)) % 2 != 0;
                case "ROW": return (double)((values.Count > 0 ? (At(0) as Range)?.Area.Row ?? throw new UnknownFormulaException() : row) + 1);
                case "COLUMN": return (double)((values.Count > 0 ? (At(0) as Range)?.Area.Column ?? throw new UnknownFormulaException() : column) + 1);
                case "ROWS": return At(0) is Range r ? (double)(r.Area.LastRow - r.Area.Row + 1) : 1d;
                case "COLUMNS": return At(0) is Range c ? (double)(c.Area.LastColumn - c.Area.Column + 1) : 1d;
                case "MOD": return N(1) == 0 ? FormulaError.InCell : N(0) - (N(1) * Math.Floor(N(0) / N(1)));
                case "ABS": return Math.Abs(N(0));
                case "SIGN": return (double)Math.Sign(N(0));
                case "INT": return Math.Floor(N(0));
                case "TRUNC": return Math.Truncate(N(0) * Math.Pow(10, N(1, 0))) / Math.Pow(10, N(1, 0));
                case "SQRT": return N(0) < 0 ? FormulaError.InCell : Math.Sqrt(N(0));
                case "EXP": return Math.Exp(N(0));
                case "LN": return N(0) <= 0 ? FormulaError.InCell : Math.Log(N(0));
                case "LOG10": return N(0) <= 0 ? FormulaError.InCell : Math.Log10(N(0));
                case "PI": return Math.PI;
                case "POWER": return Math2(At(0), At(1), Math.Pow);
                case "ROUND": return Round(N(0), N(1, 0), x => Math.Round(x, MidpointRounding.AwayFromZero));
                case "ROUNDUP": return Round(N(0), N(1, 0), x => Math.Sign(x) * Math.Ceiling(Math.Abs(x) - 1e-9));
                case "ROUNDDOWN": return Round(N(0), N(1, 0), x => Math.Truncate(x + (Math.Sign(x) * 1e-9)));
                case "SUM": return Numbers(values).Sum();
                case "PRODUCT": return Numbers(values).Aggregate(1d, (a, b) => a * b);
                case "AVERAGE": return Numbers(values) is { Count: > 0 } mean ? mean.Average() : FormulaError.InCell;
                case "MAX": return Numbers(values).DefaultIfEmpty(0).Max();
                case "MIN": return Numbers(values).DefaultIfEmpty(0).Min();
                case "MEDIAN": return Numbers(values) is { Count: > 0 } sorted ? Middle(sorted) : FormulaError.InCell;
                case "LARGE" or "SMALL":
                    var ranked = Numbers([At(0)]);
                    ranked.Sort();
                    var place = (int)Math.Clamp(N(1), 0, int.MaxValue);
                    return place < 1 || place > ranked.Count ? FormulaError.InCell : all == "LARGE" ? ranked[^place] : ranked[place - 1];
                case "COUNT": return (double)values.SelectMany(Each).Count(v => v is double);
                case "COUNTA": return (double)values.SelectMany(Each).Count(v => v is not null);
                case "COUNTBLANK": return At(0) is Range blank ? ((double)(blank.Area.LastRow - blank.Area.Row + 1) * (blank.Area.LastColumn - blank.Area.Column + 1)) - Each(blank).Count(v => v is not (null or "")) : throw new UnknownFormulaException();
                case "COUNTIF":
                    var wanted = Single(At(1));
                    return (double)Each(At(0)).Count(v => Meets(v, wanted));
                case "LEN": return (double)W(0).Length;
                case "LEFT": return W(0) is var l ? l[..(int)Math.Clamp(N(1, 1), 0, l.Length)] : null;
                case "RIGHT": return W(0) is var s ? s[^(int)Math.Clamp(N(1, 1), 0, s.Length)..] : null;
                case "MID": return W(0) is var m && (int)Math.Clamp(N(1) - 1, 0, m.Length) is var start ? m.Substring(start, (int)Math.Clamp(N(2), 0, m.Length - start)) : null;
                case "UPPER": return W(0).ToUpperInvariant();
                case "LOWER": return W(0).ToLowerInvariant();
                case "TRIM": return string.Join(' ', W(0).Split(' ', StringSplitOptions.RemoveEmptyEntries));
                case "EXACT": return W(0) == W(1);
                case "CONCATENATE" or "CONCAT": return string.Concat(values.SelectMany(Each).Select(Words));
                case "VALUE": return Number(At(0));
                case "N": return Single(At(0)) switch { double d => d, true => 1d, _ => 0d };
                case "T": return Single(At(0)) as string ?? string.Empty;
                case "SEARCH" or "FIND":
                    var found = W(1).IndexOf(W(0), (int)Math.Clamp(N(2, 1) - 1, 0, W(1).Length), all == "FIND" ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
                    return found < 0 ? FormulaError.InCell : found + 1d;
                case "TODAY": return Math.Floor((owner._now - new DateTime(1899, 12, 30)).TotalDays);
                case "NOW": return (owner._now - new DateTime(1899, 12, 30)).TotalDays;
                case "DATE": return Serial(N(0), N(1), N(2));
                case "YEAR": return (double)Day(N(0)).Year;
                case "MONTH": return (double)Day(N(0)).Month;
                case "DAY": return (double)Day(N(0)).Day;
                case "WEEKDAY":
                    var week = (int)Day(N(0)).DayOfWeek;
                    return N(1, 1) switch { 2 => week == 0 ? 7d : week, 3 => (week + 6) % 7, _ => week + 1d };
                case "VLOOKUP" when At(1) is Range table:
                    return Lookup(Single(At(0)), table, (int)N(2), values.Count > 3 ? IsTrue(Single(values[3])) : true);
                default: throw new UnknownFormulaException();
            }
        }

        private object? Lookup(object? wanted, Range table, int column, bool near)
        {
            object? best = FormulaError.InCell;
            for (var r = table.Area.Row; r <= table.Area.LastRow && r <= (table.Sheet.Rows.Count == 0 ? -1 : table.Sheet.Rows[^1].Index); r++)
            {
                if (--owner._budget < 0)
                {
                    throw new UnknownFormulaException();
                }

                var key = table.Sheet.Cell(r, table.Area.Column) is { } cell ? Value(cell) : null;
                if (key is null || key is FormulaError)
                {
                    continue;
                }

                var order = Compare(key, wanted);
                if (order == 0 || (near && order < 0))
                {
                    best = table.Sheet.Cell(r, table.Area.Column + column - 1) is { } found ? Value(found) : null;
                }

                if (order == 0 || (near && order > 0))
                {
                    break;
                }
            }

            return best;
        }

        private static double Middle(List<double> all)
        {
            all.Sort();
            return all.Count % 2 == 1 ? all[all.Count / 2] : (all[(all.Count / 2) - 1] + all[all.Count / 2]) / 2;
        }

        private static double Round(double number, double places, Func<double, double> how)
        {
            var scale = Math.Pow(10, Math.Clamp(Math.Truncate(places), -15, 15));
            return how(number * scale) / scale;
        }

        private static DateTime Day(double serial) => serial is >= 0 and < 2_958_466 ? new DateTime(1899, 12, 30).AddDays(serial) : throw new UnknownFormulaException();

        private static object Serial(double year, double month, double day)
        {
            if (year is < 0 or > 9999 || Math.Abs(month) > 100_000 || Math.Abs(day) > 3_000_000)
            {
                return FormulaError.InCell;
            }

            var months = (((year < 1900 ? year + 1900 : year) - 1900) * 12) + Math.Truncate(month) - 1;
            return months is < 0 or > 97_000 ? FormulaError.InCell : (new DateTime(1900, 1, 1).AddMonths((int)months) - new DateTime(1899, 12, 30)).TotalDays + Math.Truncate(day) - 1;
        }
    }

    private readonly DateTime _now = now;

    private WorkSheet? Find(string name) => book.Sheets.Find(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    private string? Named(string name, WorkSheet sheet)
    {
        var at = book.Sheets.IndexOf(sheet);
        return (book.Names.Find(n => n.Sheet == at && n.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? book.Names.Find(n => n.Sheet is null && n.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))?.Formula;
    }
}

internal enum FormulaError
{
    /// <summary>The formula gives an error, such as #DIV/0!.</summary>
    InCell,

    /// <summary>This app can't work it out.</summary>
    Unknown,
}
