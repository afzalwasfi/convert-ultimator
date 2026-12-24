using System.Globalization;
using System.Text;
using ConvertUltimator.Core.Converters.Documents.Old;

namespace ConvertUltimator.Core.Converters.Documents.Sheets;

/// <summary>What formulas can point to in the rest of the file.</summary>
internal interface IBiffNames
{
    bool IsOld { get; }

    Encoding Letters { get; }

    /// <summary>The name of the sheets a reference goes to, ready to stand before the exclamation mark; null when that is another file.</summary>
    string? Sheets(int link);

    string? OwnSheets(int first, int last);

    string? Name(int number);

    string? OutsideName(int link, int number);
}

/// <summary>Writes the formulas of old Excel files as text. They are stored in the order of calculation: 1 2 + instead of 1 + 2.</summary>
internal static class BiffFormula
{
    private const int MostParts = 20_000;
    private const int MostLetters = 32_000;

    private static readonly string[] Signs = ["+", "-", "*", "/", "^", "&", "<", "<=", "=", ">=", ">", "<>", " ", ",", ":"];

    /// <param name="length">How many of the bytes are the formula; the rest holds its lists.</param>
    /// <param name="row">The cell that relative places count from.</param>
    /// <returns>Null when something in it can't be written down, for example a place in another file.</returns>
    public static string? Read(ReadOnlySpan<byte> bytes, int length, int row, int column, IBiffNames names)
    {
        var stack = new Stack<string>();
        var more = bytes.Part(length, bytes.Length);
        bytes = bytes.Part(0, length);
        var at = 0;
        var letters = 0L;
        for (var parts = 0; at < bytes.Length; parts++)
        {
            if (parts > MostParts || letters > MostLetters)
            {
                return null;
            }

            int kind = bytes.U8(at++);
            kind = kind >= 0x40 ? (kind & 0x1F) | 0x20 : kind;
            string? made;
            switch (kind)
            {
                case >= 0x03 and <= 0x11:
                    if (stack.Count < 2)
                    {
                        return null;
                    }

                    var right = stack.Pop();
                    made = stack.Pop() + Signs[kind - 3] + right;
                    break;
                case 0x12 or 0x13:
                    made = stack.Count < 1 ? null : (kind == 0x12 ? "+" : "-") + stack.Pop();
                    break;
                case 0x14:
                    made = stack.Count < 1 ? null : stack.Pop() + "%";
                    break;
                case 0x15:
                    made = stack.Count < 1 ? null : "(" + stack.Pop() + ")";
                    break;
                case 0x16:
                    made = string.Empty;
                    break;
                case 0x17:
                    int count = bytes.U8(at++);
                    if (names.IsOld)
                    {
                        made = Quoted(names.Letters.GetString(bytes.Part(at, count)));
                        at += count;
                    }
                    else
                    {
                        var wide = (bytes.U8(at++) & 1) != 0;
                        made = Quoted((wide ? Encoding.Unicode : Encoding.Latin1).GetString(bytes.Part(at, wide ? count * 2 : count)));
                        at += wide ? count * 2 : count;
                    }

                    break;
                case 0x19:
                    var how = bytes.U8(at);
                    var size = bytes.U16(at + 1);
                    at += 3;
                    if ((how & 4) != 0)
                    {
                        // The places to jump to, for CHOOSE.
                        at += (size + 1) * 2;
                    }

                    if ((how & 0x10) == 0)
                    {
                        continue;
                    }

                    made = stack.Count < 1 ? null : "SUM(" + stack.Pop() + ")";
                    break;
                case 0x1C:
                    made = Error(bytes.U8(at++));
                    break;
                case 0x1D:
                    made = bytes.U8(at++) != 0 ? "TRUE" : "FALSE";
                    break;
                case 0x1E:
                    made = bytes.U16(at).ToString(CultureInfo.InvariantCulture);
                    at += 2;
                    break;
                case 0x1F:
                    made = at + 8 > bytes.Length ? null : BitConverter.ToDouble(bytes[at..]).ToString("R", CultureInfo.InvariantCulture);
                    at += 8;
                    break;
                case 0x20:
                    made = List(ref more, names);
                    at += 7;
                    break;
                case 0x21:
                    made = Functions.Get(bytes.U16(at)) is { Count: >= 0 } fixedOne ? Call(stack, fixedOne.Name, fixedOne.Count) : null;
                    at += 2;
                    break;
                case 0x22:
                    int number = bytes.U16(at + 1), given = bytes.U8(at) & 0x7F;
                    at += 3;
                    if (number == 255)
                    {
                        // The function of an add-in: its name is the first thing it gets.
                        var values = Take(stack, given);
                        made = values is not { Count: > 0 } ? null : values[0] + "(" + string.Join(',', values.Skip(1)) + ")";
                    }
                    else
                    {
                        made = Functions.Get(number) is { } known ? Call(stack, known.Name, given) : null;
                    }

                    break;
                case 0x23:
                    made = names.Name(bytes.U16(at));
                    at += names.IsOld ? 14 : 4;
                    break;
                case 0x24 or 0x2C:
                    made = Cell(bytes, ref at, kind == 0x2C, row, column, names.IsOld);
                    break;
                case 0x25 or 0x2D:
                    made = Area(bytes, ref at, kind == 0x2D, row, column, names.IsOld);
                    break;
                case 0x26 or 0x27 or 0x28:
                    at += 6;
                    continue;
                case 0x29 or 0x2E or 0x2F:
                    at += 2;
                    continue;
                case 0x2A:
                    made = "#REF!";
                    at += names.IsOld ? 3 : 4;
                    break;
                case 0x2B:
                    made = "#REF!";
                    at += names.IsOld ? 6 : 8;
                    break;
                case 0x39:
                    made = names.IsOld ? names.OutsideName(bytes.I16(at), bytes.U16(at + 10)) : names.OutsideName(bytes.U16(at), bytes.U16(at + 2));
                    at += names.IsOld ? 24 : 6;
                    break;
                case 0x3A or 0x3B or 0x3C or 0x3D:
                    string? sheet;
                    if (names.IsOld)
                    {
                        sheet = bytes.I16(at) < 0 ? names.OwnSheets(bytes.U16(at + 10), bytes.U16(at + 12)) : null;
                        at += 14;
                    }
                    else
                    {
                        sheet = names.Sheets(bytes.U16(at));
                        at += 2;
                    }

                    if (kind is 0x3C or 0x3D)
                    {
                        made = "#REF!";
                        at += (names.IsOld ? 3 : 4) * (kind == 0x3D ? 2 : 1);
                    }
                    else
                    {
                        var place = kind == 0x3A ? Cell(bytes, ref at, false, row, column, names.IsOld) : Area(bytes, ref at, false, row, column, names.IsOld);
                        made = sheet is null ? null : sheet + "!" + place;
                    }

                    break;
                default:
                    return null;
            }

            if (made is null)
            {
                return null;
            }

            letters += made.Length;
            stack.Push(made);
        }

        return stack.Count == 1 && stack.Peek() is { Length: > 0 and <= 8192 } whole ? whole : null;
    }

    public static string Error(int code) => code switch
    {
        0x00 => "#NULL!",
        0x07 => "#DIV/0!",
        0x0F => "#VALUE!",
        0x17 => "#REF!",
        0x1D => "#NAME?",
        0x24 => "#NUM!",
        _ => "#N/A",
    };

    private static string Quoted(string text) => "\"" + text.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    private static List<string>? Take(Stack<string> stack, int count)
    {
        if (stack.Count < count)
        {
            return null;
        }

        var values = new List<string>(count);
        for (var i = 0; i < count; i++)
        {
            values.Add(stack.Pop());
        }

        values.Reverse();
        return values;
    }

    private static string? Call(Stack<string> stack, string name, int count) => Take(stack, count) is { } values ? name + "(" + string.Join(',', values) + ")" : null;

    private static string Cell(ReadOnlySpan<byte> bytes, ref int at, bool offset, int row, int column, bool old)
    {
        int first = bytes.U16(at), second = old ? bytes.U8(at + 2) : bytes.U16(at + 2);
        at += old ? 3 : 4;
        return Place(first, second, offset, row, column, old);
    }

    private static string Area(ReadOnlySpan<byte> bytes, ref int at, bool offset, int row, int column, bool old)
    {
        int row1 = bytes.U16(at), row2 = bytes.U16(at + 2), column1 = old ? bytes.U8(at + 4) : bytes.U16(at + 4), column2 = old ? bytes.U8(at + 5) : bytes.U16(at + 6);
        at += old ? 6 : 8;

        // Whole columns and rows go to the end of the sheet, which is further down in newer files.
        if (!offset && (row1 & (old ? 0x3FFF : 0xFFFF)) == 0 && (row2 & (old ? 0x3FFF : 0xFFFF)) == (old ? 0x3FFF : 0xFFFF))
        {
            return Column(column1, old ? row1 : column1) + ":" + Column(column2, old ? row2 : column2);
        }

        if (!offset && (column1 & 0xFF) == 0 && (column2 & 0xFF) == 0xFF)
        {
            return Row(row1, old ? row1 : column1, old) + ":" + Row(row2, old ? row2 : column2, old);
        }

        return Place(row1, column1, offset, row, column, old) + ":" + Place(row2, column2, offset, row, column, old);
    }

    private static string Column(int column, int flags) => ((flags & 0x4000) != 0 ? string.Empty : "$") + CellUnits.ColumnName(column & 0xFF);

    private static string Row(int row, int flags, bool old) => ((flags & 0x8000) != 0 ? string.Empty : "$") + ((row & (old ? 0x3FFF : 0xFFFF)) + 1).ToString(CultureInfo.InvariantCulture);

    private static string Place(int row, int column, bool offset, int fromRow, int fromColumn, bool old)
    {
        var flags = old ? row : column;
        if (offset)
        {
            var limit = old ? 0x3FFF : 0xFFFF;
            row = (flags & 0x8000) != 0 ? (fromRow + (old ? (short)((row & 0x3FFF) << 2) >> 2 : (short)row)) & limit : row;
            column = (flags & 0x4000) != 0 ? (fromColumn + (sbyte)column) & 0xFF : column;
        }

        return Column(column, flags) + Row(row, flags, old);
    }

    /// <summary>A list typed into a formula, such as {1,2;3,4}.</summary>
    private static string? List(ref ReadOnlySpan<byte> more, IBiffNames names)
    {
        int columns = more.U8(0), rows = more.U16(1);
        if (names.IsOld)
        {
            columns = columns == 0 ? 256 : columns;
        }
        else
        {
            columns++;
            rows++;
        }

        var text = new StringBuilder("{");
        var at = 3;
        for (var i = 0; i < rows * columns; i++)
        {
            if (at >= more.Length || text.Length > MostLetters)
            {
                return null;
            }

            text.Append(i == 0 ? string.Empty : i % columns == 0 ? ";" : ",");
            switch (more.U8(at++))
            {
                case 1:
                    text.Append((at + 8 <= more.Length ? BitConverter.ToDouble(more[at..]) : 0).ToString("R", CultureInfo.InvariantCulture));
                    at += 8;
                    break;
                case 2 when names.IsOld:
                    int narrow = more.U8(at++);
                    text.Append(Quoted(names.Letters.GetString(more.Part(at, narrow))));
                    at += narrow;
                    break;
                case 2:
                    int count = more.U16(at);
                    var wide = (more.U8(at + 2) & 1) != 0;
                    at += 3;
                    text.Append(Quoted((wide ? Encoding.Unicode : Encoding.Latin1).GetString(more.Part(at, wide ? count * 2 : count))));
                    at += wide ? count * 2 : count;
                    break;
                case 4:
                    text.Append(more.U8(at) != 0 ? "TRUE" : "FALSE");
                    at += 8;
                    break;
                case 16:
                    text.Append(Error(more.U8(at)));
                    at += 8;
                    break;
                default:
                    at += 8;
                    break;
            }
        }

        more = more.Part(at, more.Length);
        return text.Append('}').ToString();
    }

    /// <summary>The numbers old Excel files use for functions, with how many values each always gets, or -1.</summary>
    internal static class Functions
    {
        private const string All =
            "0 COUNT -1;1 IF -1;2 ISNA 1;3 ISERROR 1;4 SUM -1;5 AVERAGE -1;6 MIN -1;7 MAX -1;8 ROW -1;9 COLUMN -1;10 NA 0;11 NPV -1;12 STDEV -1;13 DOLLAR -1;14 FIXED -1;15 SIN 1;" +
            "16 COS 1;17 TAN 1;18 ATAN 1;19 PI 0;20 SQRT 1;21 EXP 1;22 LN 1;23 LOG10 1;24 ABS 1;25 INT 1;26 SIGN 1;27 ROUND 2;28 LOOKUP -1;29 INDEX -1;30 REPT 2;31 MID 3;32 LEN 1;" +
            "33 VALUE 1;34 TRUE 0;35 FALSE 0;36 AND -1;37 OR -1;38 NOT 1;39 MOD 2;40 DCOUNT 3;41 DSUM 3;42 DAVERAGE 3;43 DMIN 3;44 DMAX 3;45 DSTDEV 3;46 VAR -1;47 DVAR 3;48 TEXT 2;" +
            "49 LINEST -1;50 TREND -1;51 LOGEST -1;52 GROWTH -1;56 PV -1;57 FV -1;58 NPER -1;59 PMT -1;60 RATE -1;61 MIRR 3;62 IRR -1;63 RAND 0;64 MATCH -1;65 DATE 3;66 TIME 3;" +
            "67 DAY 1;68 MONTH 1;69 YEAR 1;70 WEEKDAY -1;71 HOUR 1;72 MINUTE 1;73 SECOND 1;74 NOW 0;75 AREAS 1;76 ROWS 1;77 COLUMNS 1;78 OFFSET -1;82 SEARCH -1;83 TRANSPOSE 1;" +
            "86 TYPE 1;97 ATAN2 2;98 ASIN 1;99 ACOS 1;100 CHOOSE -1;101 HLOOKUP -1;102 VLOOKUP -1;105 ISREF 1;109 LOG -1;111 CHAR 1;112 LOWER 1;113 UPPER 1;114 PROPER 1;115 LEFT -1;" +
            "116 RIGHT -1;117 EXACT 2;118 TRIM 1;119 REPLACE 4;120 SUBSTITUTE -1;121 CODE 1;124 FIND -1;125 CELL -1;126 ISERR 1;127 ISTEXT 1;128 ISNUMBER 1;129 ISBLANK 1;130 T 1;" +
            "131 N 1;140 DATEVALUE 1;141 TIMEVALUE 1;142 SLN 3;143 SYD 4;144 DDB -1;148 INDIRECT -1;162 CLEAN 1;163 MDETERM 1;164 MINVERSE 1;165 MMULT 2;167 IPMT -1;168 PPMT -1;" +
            "169 COUNTA -1;183 PRODUCT -1;184 FACT 1;189 DPRODUCT 3;190 ISNONTEXT 1;193 STDEVP -1;194 VARP -1;195 DSTDEVP 3;196 DVARP 3;197 TRUNC -1;198 ISLOGICAL 1;199 DCOUNTA 3;" +
            "204 USDOLLAR -1;205 FINDB -1;206 SEARCHB -1;207 REPLACEB 4;208 LEFTB -1;209 RIGHTB -1;210 MIDB 3;211 LENB 1;212 ROUNDUP 2;213 ROUNDDOWN 2;214 ASC 1;215 DBCS 1;" +
            "216 RANK -1;219 ADDRESS -1;220 DAYS360 -1;221 TODAY 0;222 VDB -1;227 MEDIAN -1;228 SUMPRODUCT -1;229 SINH 1;230 COSH 1;231 TANH 1;232 ASINH 1;233 ACOSH 1;234 ATANH 1;" +
            "235 DGET 3;244 INFO 1;247 DB -1;252 FREQUENCY 2;261 ERROR.TYPE 1;269 AVEDEV -1;270 BETADIST -1;271 GAMMALN 1;272 BETAINV -1;273 BINOMDIST 4;274 CHIDIST 2;275 CHIINV 2;" +
            "276 COMBIN 2;277 CONFIDENCE 3;278 CRITBINOM 3;279 EVEN 1;280 EXPONDIST 3;281 FDIST 3;282 FINV 3;283 FISHER 1;284 FISHERINV 1;285 FLOOR 2;286 GAMMADIST 4;287 GAMMAINV 3;" +
            "288 CEILING 2;289 HYPGEOMDIST 4;290 LOGNORMDIST 3;291 LOGINV 3;292 NEGBINOMDIST 3;293 NORMDIST 4;294 NORMSDIST 1;295 NORMINV 3;296 NORMSINV 1;297 STANDARDIZE 3;298 ODD 1;" +
            "299 PERMUT 2;300 POISSON 3;301 TDIST 3;302 WEIBULL 4;303 SUMXMY2 2;304 SUMX2MY2 2;305 SUMX2PY2 2;306 CHITEST 2;307 CORREL 2;308 COVAR 2;309 FORECAST 3;310 FTEST 2;" +
            "311 INTERCEPT 2;312 PEARSON 2;313 RSQ 2;314 STEYX 2;315 SLOPE 2;316 TTEST 4;317 PROB -1;318 DEVSQ -1;319 GEOMEAN -1;320 HARMEAN -1;321 SUMSQ -1;322 KURT -1;323 SKEW -1;" +
            "324 ZTEST -1;325 LARGE 2;326 SMALL 2;327 QUARTILE 2;328 PERCENTILE 2;329 PERCENTRANK -1;330 MODE -1;331 TRIMMEAN 2;332 TINV 2;336 CONCATENATE -1;337 POWER 2;" +
            "342 RADIANS 1;343 DEGREES 1;344 SUBTOTAL -1;345 SUMIF -1;346 COUNTIF 2;347 COUNTBLANK 1;350 ISPMT 4;351 DATEDIF 3;352 DATESTRING 1;353 NUMBERSTRING 2;354 ROMAN -1;" +
            "358 GETPIVOTDATA -1;359 HYPERLINK -1;360 PHONETIC 1;361 AVERAGEA -1;362 MAXA -1;363 MINA -1;364 STDEVPA -1;365 VARPA -1;366 STDEVA -1;367 VARA -1;368 BAHTTEXT 1;";

        private static readonly Dictionary<int, (string Name, int Count)> Known = Make();

        private static readonly Dictionary<string, (int Number, int Count)> Numbers = Known.ToDictionary(f => f.Value.Name, f => (f.Key, f.Value.Count), StringComparer.OrdinalIgnoreCase);

        public static (int Number, int Count)? Find(string name) => Numbers.TryGetValue(name, out var found) ? found : null;

        public static (string Name, int Count)? Get(int number) => Known.TryGetValue(number, out var found) ? found : null;

        private static Dictionary<int, (string Name, int Count)> Make() => All.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(f => f.Split(' ')).ToDictionary(f => int.Parse(f[0], CultureInfo.InvariantCulture), f => (f[1], int.Parse(f[2], CultureInfo.InvariantCulture)));
    }
}
