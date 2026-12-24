using System.Globalization;
using System.Text;

namespace ConvertUltimator.Core.Converters.Documents.Sheets;

internal abstract record FormulaNode;

internal sealed record NumberNode(double Value) : FormulaNode;

internal sealed record WordsNode(string Text) : FormulaNode;

internal sealed record FlagNode(bool Value) : FormulaNode;

/// <param name="Code">Such as #N/A.</param>
internal sealed record ErrorNode(string Code) : FormulaNode;

/// <summary>A value that was left out, as in IF(A1,,2).</summary>
internal sealed record MissingNode : FormulaNode;

/// <summary>A list typed into the formula: rows of numbers, words, true or false, and errors.</summary>
internal sealed record ListNode(IReadOnlyList<IReadOnlyList<FormulaNode>> Rows) : FormulaNode;

/// <param name="Sheet">Null for the sheet the formula is on.</param>
/// <param name="LastSheet">When it goes over several sheets.</param>
/// <param name="Stays">Which parts have a $: first row, first column, last row, last column.</param>
/// <param name="Single">One cell, written without a colon.</param>
internal sealed record PlaceNode(string? Sheet, string? LastSheet, CellArea Area, (bool Row, bool Column, bool LastRow, bool LastColumn) Stays, bool Single) : FormulaNode
{
    public bool WholeColumns => !Single && Area.Row == 0 && Area.LastRow == WorkSheet.MostRows - 1;

    public bool WholeRows => !Single && Area.Column == 0 && Area.LastColumn == WorkSheet.MostColumns - 1;
}

internal sealed record NameNode(string? Sheet, string Name) : FormulaNode;

internal sealed record CallNode(string Name, IReadOnlyList<FormulaNode> Values) : FormulaNode;

/// <param name="Sign">+ - * / ^ &amp; and the signs that compare, and between places a space, a comma or a colon.</param>
internal sealed record PairNode(string Sign, FormulaNode Left, FormulaNode Right) : FormulaNode;

/// <param name="Sign">+ or - before it, or % behind it.</param>
internal sealed record SignNode(char Sign, FormulaNode Inside) : FormulaNode;

internal sealed record BracketNode(FormulaNode Inside) : FormulaNode;

/// <summary>
/// Takes a formula apart. A file with a formula Excel doesn't understand is a damaged file to it, so writers only write what passes here.
/// The columns of tables become ordinary places, as only Excel's newer files know tables.
/// </summary>
internal sealed class FormulaTree
{
    private const int MostDepth = 60;
    private const int MostLetters = 8000;
    private const int MostValues = 255;

    private static readonly string[] Errors = ["#NULL!", "#DIV/0!", "#VALUE!", "#REF!", "#NAME?", "#NUM!", "#N/A", "#GETTING_DATA", "#SPILL!", "#CALC!", "#FIELD!", "#BLOCKED!"];

    private readonly string _text;
    private readonly Workbook _book;
    private readonly WorkSheet _sheet;
    private readonly int _row;
    private int _at;
    private int _deep;

    private FormulaTree(string text, Workbook book, WorkSheet sheet, int row)
    {
        _text = text;
        _book = book;
        _sheet = sheet;
        _row = row;
    }

    /// <param name="row">The row of the cell, for formulas that mean "this row" of a table.</param>
    /// <returns>Null when it can't be understood completely.</returns>
    public static FormulaNode? Read(string formula, Workbook book, WorkSheet sheet, int row)
    {
        if (formula.Length is 0 or > MostLetters)
        {
            return null;
        }

        try
        {
            var tree = new FormulaTree(formula, book, sheet, row);
            var node = tree.Compared(false);
            tree.Space();
            return tree._at == formula.Length ? node : null;
        }
        catch (BadFormulaException)
        {
            return null;
        }
    }

    /// <param name="sheets">What each sheet is called in the new file.</param>
    public static string Write(FormulaNode node, Func<string, string>? sheets = null)
    {
        var text = new StringBuilder();
        Write(node, text, sheets ?? (s => s));
        return text.ToString();
    }

    private static void Write(FormulaNode node, StringBuilder text, Func<string, string> sheets)
    {
        switch (node)
        {
            case NumberNode number: text.Append(number.Value.ToString("R", CultureInfo.InvariantCulture)); break;
            case WordsNode words: text.Append('"').Append(words.Text.Replace("\"", "\"\"", StringComparison.Ordinal)).Append('"'); break;
            case FlagNode flag: text.Append(flag.Value ? "TRUE" : "FALSE"); break;
            case ErrorNode error: text.Append(error.Code); break;
            case NameNode name: text.Append(name.Sheet is null ? string.Empty : OpenFormula.Quote(sheets(name.Sheet)) + "!").Append(name.Name); break;
            case PlaceNode place: Place(place, text, sheets); break;
            case ListNode list:
                text.Append('{');
                for (var r = 0; r < list.Rows.Count; r++)
                {
                    text.Append(r == 0 ? string.Empty : ";");
                    All(list.Rows[r]);
                }

                text.Append('}');
                break;
            case CallNode call:
                text.Append(call.Name).Append('(');
                All(call.Values);
                text.Append(')');
                break;
            case PairNode pair:
                Write(pair.Left, text, sheets);
                text.Append(pair.Sign);
                Write(pair.Right, text, sheets);
                break;
            case SignNode { Sign: '%' } part:
                Write(part.Inside, text, sheets);
                text.Append('%');
                break;
            case SignNode sign:
                text.Append(sign.Sign);
                Write(sign.Inside, text, sheets);
                break;
            case BracketNode bracket:
                text.Append('(');
                Write(bracket.Inside, text, sheets);
                text.Append(')');
                break;
        }

        void All(IReadOnlyList<FormulaNode> nodes)
        {
            for (var i = 0; i < nodes.Count; i++)
            {
                text.Append(i == 0 ? string.Empty : ",");
                Write(nodes[i], text, sheets);
            }
        }
    }

    private static void Place(PlaceNode place, StringBuilder text, Func<string, string> sheets)
    {
        if (place.Sheet is not null)
        {
            text.Append(place.LastSheet is null ? OpenFormula.Quote(sheets(place.Sheet)) : OpenFormula.Quote(sheets(place.Sheet) + ":" + sheets(place.LastSheet))).Append('!');
        }

        var (area, stays) = (place.Area, place.Stays);
        if (place.WholeColumns)
        {
            text.Append(Column(area.Column, stays.Column)).Append(':').Append(Column(area.LastColumn, stays.LastColumn));
        }
        else if (place.WholeRows)
        {
            text.Append(Row(area.Row, stays.Row)).Append(':').Append(Row(area.LastRow, stays.LastRow));
        }
        else
        {
            text.Append(Column(area.Column, stays.Column)).Append(Row(area.Row, stays.Row));
            if (!place.Single)
            {
                text.Append(':').Append(Column(area.LastColumn, stays.LastColumn)).Append(Row(area.LastRow, stays.LastRow));
            }
        }

        static string Column(int column, bool stays) => (stays ? "$" : string.Empty) + CellUnits.ColumnName(column);

        static string Row(int row, bool stays) => (stays ? "$" : string.Empty) + (row + 1).ToString(CultureInfo.InvariantCulture);
    }

    private bool End => _at >= _text.Length;

    private char Now => _at < _text.Length ? _text[_at] : '\0';

    private void Space()
    {
        while (Now is ' ' or '\n' or '\r' or '\t')
        {
            _at++;
        }
    }

    private bool Take(string sign)
    {
        Space();
        if (string.CompareOrdinal(_text, _at, sign, 0, sign.Length) != 0)
        {
            return false;
        }

        _at += sign.Length;
        return true;
    }

    /// <param name="many">Whether a comma puts places together, which it only does inside brackets of its own.</param>
    private FormulaNode Compared(bool many)
    {
        if (++_deep > MostDepth)
        {
            throw new BadFormulaException();
        }

        var left = Pairs(0);
        while (many && Take(","))
        {
            left = new PairNode(",", left, Pairs(0));
        }

        _deep--;
        return left;
    }

    private static readonly string[][] Levels = [["<=", ">=", "<>", "<", ">", "="], ["&"], ["+", "-"], ["*", "/"], ["^"]];

    private FormulaNode Pairs(int level)
    {
        if (level == Levels.Length)
        {
            return Signed();
        }

        var left = Pairs(level + 1);
        while (Array.Find(Levels[level], Take) is { } sign)
        {
            left = new PairNode(sign, left, Pairs(level + 1));
        }

        return left;
    }

    private FormulaNode Signed()
    {
        Space();
        if (Now is '-' or '+')
        {
            if (++_deep > MostDepth)
            {
                throw new BadFormulaException();
            }

            var sign = _text[_at++];
            var inside = Signed();
            _deep--;
            return new SignNode(sign, inside);
        }

        var value = Places();
        while (Take("%"))
        {
            value = new SignNode('%', value);
        }

        return value;
    }

    /// <summary>A1:INDEX(B:B,3), and two places with a space between them for what they share.</summary>
    private FormulaNode Places()
    {
        var left = One();
        while (IsPlace(left))
        {
            var start = _at;
            if (Now == ':')
            {
                _at++;
                var right = One();
                left = IsPlace(right) ? new PairNode(":", left, right) : throw new BadFormulaException();
                continue;
            }

            Space();
            if (_at == start || !(char.IsLetter(Now) || Now is '$' or '\'' or '_' or '('))
            {
                return left;
            }

            var shared = One();
            left = IsPlace(shared) ? new PairNode(" ", left, shared) : throw new BadFormulaException();
        }

        return left;

        static bool IsPlace(FormulaNode node) => node is PlaceNode or NameNode or CallNode or ErrorNode { Code: "#REF!" } or BracketNode or PairNode { Sign: ":" or " " };
    }

    private FormulaNode One()
    {
        Space();
        if (End)
        {
            throw new BadFormulaException();
        }

        switch (Now)
        {
            case '(':
                _at++;
                var inside = Compared(true);
                return Take(")") ? new BracketNode(inside) : throw new BadFormulaException();
            case '"':
                return new WordsNode(Quoted('"'));
            case '{':
                return List();
            case '#':
                return Error();
            case '\'':
                var sheet = Quoted('\'');
                return Now == '!' ? OnSheet(sheet) : throw new BadFormulaException();
            case '[':
                return Table(null);
        }

        if (char.IsAsciiDigit(Now) || Now == '.')
        {
            return Rows(null, null) ?? Number();
        }

        var word = Word();
        if (word.Length == 0)
        {
            throw new BadFormulaException();
        }

        if (Now == '(')
        {
            return Call(word);
        }

        if (Now == '!')
        {
            return OnSheet(word);
        }

        if (Now == '[')
        {
            return Table(word);
        }

        // Sheet1:Sheet3!A1
        if (Now == ':')
        {
            var start = _at++;
            var last = Now == '\'' ? string.Empty : Word();
            if (last.Length > 0 && Now == '!' && Sheet(word) && Sheet(last))
            {
                return OnSheet(word + ":" + last);
            }

            _at = start;
        }

        return word.Equals("TRUE", StringComparison.OrdinalIgnoreCase) ? new FlagNode(true)
            : word.Equals("FALSE", StringComparison.OrdinalIgnoreCase) ? new FlagNode(false)
            : Cells(word, null, null) ?? Name(word, null);
    }

    private bool Sheet(string name) => _book.Sheets.Exists(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The mark after the name of the sheet is next.</summary>
    private FormulaNode OnSheet(string name)
    {
        _at++;
        string? last = null;
        if (!Sheet(name))
        {
            // No sheet can have a colon or brackets in its name; brackets are another file.
            var cut = name.IndexOf(':');
            if (cut < 1 || !Sheet(name[..cut]) || !Sheet(name[(cut + 1)..]))
            {
                throw new BadFormulaException();
            }

            last = name[(cut + 1)..];
            name = name[..cut];
        }

        if (Now == '#')
        {
            return Error() is { Code: "#REF!" } gone ? gone : throw new BadFormulaException();
        }

        if (char.IsAsciiDigit(Now))
        {
            return Rows(name, last) ?? throw new BadFormulaException();
        }

        var word = Word();
        return Cells(word, name, last) ?? (last is null ? Name(word, name) : throw new BadFormulaException());
    }

    private string Word()
    {
        var start = _at;
        while (!End && (char.IsLetterOrDigit(Now) || Now is '$' or '_' or '.' or '\\' or '?'))
        {
            _at++;
        }

        return _text[start.._at];
    }

    private string Quoted(char mark)
    {
        var words = new StringBuilder();
        for (_at++; ; _at++)
        {
            if (End)
            {
                throw new BadFormulaException();
            }

            if (Now == mark)
            {
                _at++;
                if (Now != mark)
                {
                    return words.ToString();
                }
            }

            words.Append(Now);
        }
    }

    private NumberNode Number()
    {
        var start = _at;
        while (char.IsAsciiDigit(Now) || Now == '.')
        {
            _at++;
        }

        if (Now is 'E' or 'e')
        {
            _at++;
            _at += Now is '+' or '-' ? 1 : 0;
            while (char.IsAsciiDigit(Now))
            {
                _at++;
            }
        }

        return double.TryParse(_text.AsSpan(start, _at - start), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number) && !(char.IsLetter(Now) || Now == '_') ? new NumberNode(number) : throw new BadFormulaException();
    }

    private ErrorNode Error()
    {
        foreach (var code in Errors)
        {
            if (string.Compare(_text, _at, code, 0, code.Length, StringComparison.OrdinalIgnoreCase) == 0)
            {
                _at += code.Length;
                return new ErrorNode(code);
            }
        }

        throw new BadFormulaException();
    }

    private ListNode List()
    {
        _at++;
        var rows = new List<IReadOnlyList<FormulaNode>>();
        var row = new List<FormulaNode>();
        while (true)
        {
            Space();
            var minus = Now is '-' or '+' && _text[_at++] == '-';
            Space();
            row.Add(Now switch
            {
                '"' when !minus => new WordsNode(Quoted('"')),
                '#' when !minus => Error(),
                _ when char.IsAsciiDigit(Now) || Now == '.' => Number() is var number && minus ? new NumberNode(-number.Value) : number,
                _ when !minus => Word().ToUpperInvariant() switch { "TRUE" => new FlagNode(true), "FALSE" => new FlagNode(false), _ => throw new BadFormulaException() },
                _ => throw new BadFormulaException(),
            });
            if (Take(","))
            {
                continue;
            }

            rows.Add(row);
            if (row.Count != rows[0].Count)
            {
                throw new BadFormulaException();
            }

            if (Take("}"))
            {
                return new ListNode(rows);
            }

            row = Take(";") ? [] : throw new BadFormulaException();
        }
    }

    private CallNode Call(string name)
    {
        // A place can't be called.
        if (name.Contains('$') || name.Contains('?') || name.Contains('\\') || char.IsAsciiDigit(name[0]))
        {
            throw new BadFormulaException();
        }

        _at++;
        var values = new List<FormulaNode>();
        if (Take(")"))
        {
            return new CallNode(name, values);
        }

        while (true)
        {
            Space();
            values.Add(Now is ',' or ')' ? new MissingNode() : Compared(false));
            if (values.Count > MostValues)
            {
                throw new BadFormulaException();
            }

            if (Take(")"))
            {
                return new CallNode(name, values);
            }

            if (!Take(","))
            {
                throw new BadFormulaException();
            }
        }
    }

    private static NameNode Name(string word, string? sheet) => IsName(word) ? new NameNode(sheet, word) : throw new BadFormulaException();

    /// <summary>Whether Excel takes this as a name for a place or formula.</summary>
    public static bool IsName(string word) => word.Length is > 0 and <= 255 && (char.IsLetter(word[0]) || word[0] is '_' or '\\') && word.All(c => char.IsLetterOrDigit(c) || c is '_' or '.' or '\\' or '?')
        && CellUnits.Area(word) is null && word is not ("R" or "C" or "r" or "c") && !word.Equals("TRUE", StringComparison.OrdinalIgnoreCase) && !word.Equals("FALSE", StringComparison.OrdinalIgnoreCase) && !IsRowColumn(word);

    /// <summary>R1C1 is another way to name a cell.</summary>
    private static bool IsRowColumn(string word)
    {
        var at = 1;
        if (word[0] is not ('R' or 'r' or 'C' or 'c'))
        {
            return false;
        }

        while (at < word.Length && char.IsAsciiDigit(word[at]))
        {
            at++;
        }

        if (word[0] is 'R' or 'r' && at < word.Length && word[at] is 'C' or 'c')
        {
            at++;
            while (at < word.Length && char.IsAsciiDigit(word[at]))
            {
                at++;
            }
        }

        return at == word.Length;
    }

    private FormulaNode? Rows(string? sheet, string? last)
    {
        var start = _at;
        var first = Word();
        if (Now == ':' && first.All(c => char.IsAsciiDigit(c) || c == '$'))
        {
            return Cells(first, sheet, last);
        }

        _at = start;
        return null;
    }

    private FormulaNode? Cells(string word, string? sheet, string? last)
    {
        var start = _at;
        if (Now == ':')
        {
            _at++;
            var second = Word();
            if (Now is not ('(' or '!' or '[') && End2(word) is { } a && End2(second) is { } b && a.Row >= 0 == b.Row >= 0 && a.Column >= 0 == b.Column >= 0)
            {
                // The smaller one first, each with its own $.
                var (top, bottom) = a.Row <= b.Row ? (a, b) : (b, a);
                var (left, right) = a.Column <= b.Column ? (a, b) : (b, a);
                var area = new CellArea(Math.Max(0, top.Row), Math.Max(0, left.Column), a.Row < 0 ? WorkSheet.MostRows - 1 : bottom.Row, a.Column < 0 ? WorkSheet.MostColumns - 1 : right.Column);
                return new PlaceNode(sheet, last, area, (top.RowStays, left.ColumnStays, bottom.RowStays, right.ColumnStays), false);
            }

            _at = start;
        }

        return End2(word) is { Row: >= 0, Column: >= 0 } one ? new PlaceNode(sheet, last, new CellArea(one.Row, one.Column, one.Row, one.Column), (one.RowStays, one.ColumnStays, one.RowStays, one.ColumnStays), true) : null;

        static (int Row, int Column, bool RowStays, bool ColumnStays)? End2(string word)
        {
            var at = 0;
            var stays = word.StartsWith('$');
            at += stays ? 1 : 0;
            var letters = at;
            while (at < word.Length && char.IsAsciiLetter(word[at]))
            {
                at++;
            }

            var column = -1;
            if (at > letters)
            {
                if (at - letters > 3)
                {
                    return null;
                }

                foreach (var c in word.AsSpan(letters, at - letters))
                {
                    column = ((column + 1) * 26) + (char.ToUpperInvariant(c) - 'A');
                }
            }

            var rowStays = at == letters && stays;
            if (at > letters && at < word.Length && word[at] == '$')
            {
                rowStays = true;
                at++;
            }

            var row = -1;
            if (at < word.Length)
            {
                if (word.Length - at > 7 || word.AsSpan(at).IndexOfAnyExceptInRange('0', '9') >= 0)
                {
                    return null;
                }

                row = int.Parse(word.AsSpan(at), CultureInfo.InvariantCulture) - 1;
                if (row is < 0 or >= WorkSheet.MostRows)
                {
                    return null;
                }
            }
            else if (rowStays)
            {
                return null;
            }

            return column >= WorkSheet.MostColumns || (row < 0 && column < 0) ? null : (row, column, rowStays, column >= 0 && stays);
        }
    }

    /// <summary>Sales[Price], Sales[[#This Row],[Price]:[Tax]], or [@Price] inside the table.</summary>
    private FormulaNode Table(string? name)
    {
        WorkSheet? sheet = null;
        StyledTable? table = null;
        foreach (var one in _book.Sheets)
        {
            if (one.Tables.Find(t => name is null ? one == _sheet && _row >= t.Area.Row && _row <= t.Area.LastRow : t.Name?.Equals(name, StringComparison.OrdinalIgnoreCase) == true) is { } found)
            {
                (sheet, table) = (one, found);
                break;
            }
        }

        var parts = TableParts();
        if (table is null || sheet is null)
        {
            throw new BadFormulaException();
        }

        var area = table.Area;
        int first = area.Row + (table.Header ? 1 : 0), last = area.LastRow - (table.Totals ? 1 : 0);
        int? top = null, bottom = null, left = null, right = null;
        var here = false;
        foreach (var part in parts)
        {
            switch (part.ToUpperInvariant())
            {
                case "#ALL": Reach(area.Row, area.LastRow); break;
                case "#DATA": Reach(first, last); break;
                case "#HEADERS" when table.Header: Reach(area.Row, area.Row); break;
                case "#TOTALS" when table.Totals: Reach(area.LastRow, area.LastRow); break;
                case "#THIS ROW" when _row >= first && _row <= last:
                    here = true;
                    Reach(_row, _row);
                    break;
                case { Length: > 0 } other when other[0] == '#': return new ErrorNode("#REF!");
                default:
                    var column = table.Columns.FindIndex(c => c.Equals(part, StringComparison.OrdinalIgnoreCase));
                    if (column < 0 || area.Column + column > area.LastColumn)
                    {
                        return new ErrorNode("#REF!");
                    }

                    left = Math.Min(left ?? int.MaxValue, area.Column + column);
                    right = Math.Max(right ?? 0, area.Column + column);
                    break;
            }
        }

        var place = new CellArea(top ?? first, left ?? area.Column, bottom ?? last, right ?? area.LastColumn);
        return new PlaceNode(sheet == _sheet ? null : sheet.Name, null, place, (!here, true, !here, true), place.Row == place.LastRow && place.Column == place.LastColumn);

        void Reach(int from, int to)
        {
            top = Math.Min(top ?? int.MaxValue, from);
            bottom = Math.Max(bottom ?? 0, to);
        }
    }

    /// <returns>The names between the brackets. A colon needs no mark, as it means everything between two columns.</returns>
    private List<string> TableParts()
    {
        var parts = new List<string>();
        _at++;
        Space();
        if (Now == '@')
        {
            _at++;
            parts.Add("#This Row");
        }

        if (Now == ']')
        {
            _at++;
            return parts;
        }

        Space();
        if (Now != '[')
        {
            parts.Add(Part());
            return parts;
        }

        while (true)
        {
            Space();
            if (Now != '[')
            {
                throw new BadFormulaException();
            }

            _at++;
            parts.Add(Part());
            if (Take("]"))
            {
                return parts;
            }

            if (!Take(",") && !Take(":"))
            {
                throw new BadFormulaException();
            }
        }

        string Part()
        {
            var words = new StringBuilder();
            for (; Now != ']'; _at++)
            {
                _at += Now == '\'' ? 1 : 0;
                words.Append(End ? throw new BadFormulaException() : Now);
            }

            _at++;
            return words.ToString();
        }
    }

    private sealed class BadFormulaException : Exception;
}
