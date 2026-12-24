namespace ConvertUltimator.Core.Converters.Documents.Sheets;

/// <summary>Where formulas find other sheets and names in the new file.</summary>
internal interface IBiffPlaces
{
    /// <returns>The number of the link to these sheets, or null when there are none with this name.</returns>
    int? Link(string first, string? last);

    /// <returns>Null when the name isn't in the file.</returns>
    int? Name(string name);
}

/// <summary>Turns formulas into what old Excel files store: their parts in the order of calculation.</summary>
internal sealed class BiffFormulaWriter
{
    public const int MostRows = 65_536;
    public const int MostColumns = 256;

    private const int MostBytes = 1800;
    private const int MostNested = 7;
    private const int MostValues = 30;

    /// <summary>
    /// What functions want: R a place, V its value, A all its values. The last letter counts for the rest, and functions that aren't here only want values.
    /// </summary>
    private const string Wants =
        "0 R;1 VR;4 R;5 R;6 R;7 R;8 R;9 R;11 VR;12 R;28 VR;29 RV;36 R;37 R;40 R;41 R;42 R;43 R;44 R;45 R;46 R;47 R;49 RRV;50 RRRV;51 RRV;52 RRRV;61 RV;62 RV;64 VR;75 R;76 R;77 R;78 RV;83 A;" +
        "100 VR;101 VRRV;102 VRRV;105 R;125 VR;130 R;131 R;163 A;164 A;165 A;169 R;183 R;189 R;193 R;194 R;195 R;196 R;199 R;216 VRV;227 R;228 A;235 R;252 R;269 R;" +
        "303 A;304 A;305 A;306 A;307 A;308 A;309 VA;310 A;311 A;312 A;313 A;314 A;315 A;316 AAV;317 AAV;318 R;319 R;320 R;321 R;322 R;323 R;324 RV;325 RV;326 RV;327 RV;328 RV;329 RV;" +
        "330 A;331 RV;344 VR;345 RVR;346 RV;347 R;361 R;362 R;363 R;364 R;365 R;366 R;367 R";

    private static readonly string[] Signs = ["+", "-", "*", "/", "^", "&", "<", "<=", "=", ">=", ">", "<>", " ", ",", ":"];

    private static readonly Dictionary<int, string> Wanted = Wants.Split(';').Select(w => w.Split(' ')).ToDictionary(w => int.Parse(w[0], System.Globalization.CultureInfo.InvariantCulture), w => w[1]);

    /// <summary>These give back a place and not a value: IF, INDEX, OFFSET, CHOOSE and INDIRECT.</summary>
    private static readonly HashSet<int> Places = [1, 29, 78, 100, 148];

    private readonly BiffWriter _out = new();
    private readonly BiffWriter _lists = new();
    private readonly IBiffPlaces _places;
    private readonly (int Row, int Column)? _from;
    private bool _failed;

    private BiffFormulaWriter(IBiffPlaces places, (int Row, int Column)? from)
    {
        _places = places;
        _from = from;
    }

    private enum Want
    {
        Place,
        Value,
        All,
    }

    /// <param name="list">For formulas that work with many values at once.</param>
    /// <param name="from">For rules: places are counted from here.</param>
    /// <returns>The formula and the typed lists behind it, or null when old Excel files can't have it.</returns>
    public static (ReadOnlyMemory<byte> Formula, ReadOnlyMemory<byte> Lists)? Write(FormulaNode node, IBiffPlaces places, bool list = false, bool place = false, (int Row, int Column)? from = null)
    {
        var writer = new BiffFormulaWriter(places, from);
        writer.One(node, place ? Want.Place : list ? Want.All : Want.Value, list, 0);
        return writer._failed || writer._out.Length > MostBytes ? null : (writer._out.Bytes, writer._lists.Bytes);
    }

    private void One(FormulaNode node, Want want, bool all, int nested)
    {
        if (_failed)
        {
            return;
        }

        switch (node)
        {
            case NumberNode { Value: >= 0 and <= 65535 } number when number.Value == Math.Truncate(number.Value):
                _out.U8(0x1E).U16((int)number.Value);
                break;
            case NumberNode number:
                _out.U8(0x1F).Real(number.Value);
                break;
            case WordsNode { Text.Length: <= 255 } words:
                _out.U8(0x17).Name(words.Text);
                break;
            case FlagNode flag:
                _out.U8(0x1D).U8(flag.Value ? 1 : 0);
                break;
            case ErrorNode error when Error(error.Code) is { } code:
                _out.U8(0x1C).U8(code);
                break;
            case MissingNode:
                _out.U8(0x16);
                break;
            case ListNode list:
                List(list, want);
                break;
            case PlaceNode place:
                Place(place, want, all);
                break;
            case NameNode { Sheet: null } name when _from is null && _places.Name(name.Name) is { } found:
                _out.U8(Kind(0x23, want, all)).U16(found).U16(0);
                break;
            case BracketNode bracket:
                One(bracket.Inside, want, all, nested);
                _out.U8(0x15);
                break;
            case SignNode sign:
                One(sign.Inside, Value(want), all, nested);
                _out.U8(sign.Sign switch { '+' => 0x12, '-' => 0x13, _ => 0x14 });
                break;
            case PairNode { Sign: " " or "," or ":" } pair when _from is null:
                // Excel wants to know how long the part is that makes one place of several.
                _out.U8(Kind(0x29, want, all)).U16(0);
                var start = _out.Length;
                One(pair.Left, Want.Place, false, nested);
                One(pair.Right, Want.Place, false, nested);
                _out.U8(3 + Array.IndexOf(Signs, pair.Sign));
                _out.Short(start - 2, _out.Length - start);
                break;
            case PairNode pair when Array.IndexOf(Signs, pair.Sign) is >= 0 and < 12 and var at:
                One(pair.Left, Value(want), all, nested);
                One(pair.Right, Value(want), all, nested);
                _out.U8(3 + at);
                break;
            case CallNode call:
                Call(call, want, all, nested + 1);
                break;
            default:
                _failed = true;
                break;
        }

        static Want Value(Want want) => want == Want.Place ? Want.Value : want;
    }

    public static int? Error(string code) => code switch
    {
        "#NULL!" => 0x00,
        "#DIV/0!" => 0x07,
        "#VALUE!" => 0x0F,
        "#REF!" => 0x17,
        "#NAME?" => 0x1D,
        "#NUM!" => 0x24,
        "#N/A" => 0x2A,
        _ => null,
    };

    /// <summary>The number of a part also says what is wanted of it.</summary>
    private static int Kind(int number, Want want, bool all) => number + (want == Want.Place ? 0 : want == Want.All || all ? 0x40 : 0x20);

    private void Call(CallNode call, Want want, bool all, int nested)
    {
        if (BiffFormula.Functions.Find(call.Name) is not { } known || call.Values.Count > MostValues || nested > MostNested || (known.Count >= 0 && known.Count != call.Values.Count))
        {
            _failed = true;
            return;
        }

        var wants = Wanted.GetValueOrDefault(known.Number, "V");
        for (var i = 0; i < call.Values.Count; i++)
        {
            var own = wants[Math.Min(i, wants.Length - 1)] switch { 'R' => Want.Place, 'A' => Want.All, _ => all ? Want.All : Want.Value };
            One(call.Values[i], own, all || own == Want.All, nested);
        }

        // Only some functions give a place, and IF doesn't when it works with many values.
        var gives = want == Want.Place && (!Places.Contains(known.Number) || (all && known.Number == 1)) ? all ? Want.All : Want.Value : want;
        if (known.Count >= 0)
        {
            _out.U8(Kind(0x21, gives, all)).U16(known.Number);
        }
        else
        {
            _out.U8(Kind(0x22, gives, all)).U8(call.Values.Count).U16(known.Number);
        }
    }

    private void Place(PlaceNode place, Want want, bool all)
    {
        var (area, stays) = (place.Area, place.Stays);
        int? link = place.Sheet is null ? null : _places.Link(place.Sheet, place.LastSheet);
        var last = place.WholeColumns ? MostRows - 1 : area.LastRow;
        var side = place.WholeRows ? MostColumns - 1 : area.LastColumn;
        if ((place.Sheet is not null && (link is null || _from is not null)) || last >= MostRows || side >= MostColumns)
        {
            _failed = true;
            return;
        }

        // Whole columns and rows have no numbers for the other direction, which so can't move.
        var (top, left) = (!stays.Row && !place.WholeColumns, !stays.Column && !place.WholeRows);
        var (bottom, right) = (!stays.LastRow && !place.WholeColumns, !stays.LastColumn && !place.WholeRows);
        var kind = (link is null ? 0x24 : 0x3A) + (place.Single ? 0 : 1) + (_from is not null && (top || left || bottom || right) ? 8 : 0);
        _out.U8(Kind(kind, want, all));
        if (link is { } number)
        {
            _out.U16(number);
        }

        _out.U16(Row(area.Row, top));
        if (!place.Single)
        {
            _out.U16(Row(last, bottom));
        }

        _out.U16(Column(area.Column, left, top));
        if (!place.Single)
        {
            _out.U16(Column(side, right, bottom));
        }

        int Row(int row, bool moves) => _from is { } from && moves ? row - from.Row : row;

        int Column(int column, bool moves, bool rowMoves) => (_from is { } from && moves ? (column - from.Column) & 0xFF : column) | (moves ? 0x4000 : 0) | (rowMoves ? 0x8000 : 0);
    }

    private void List(ListNode list, Want want)
    {
        var columns = list.Rows.Count == 0 ? 0 : list.Rows[0].Count;
        if (columns is 0 or > 256 || list.Rows.Any(r => r.Count != columns) || _from is not null)
        {
            _failed = true;
            return;
        }

        _out.U8(want == Want.Value ? 0x40 : 0x60).Zeros(7);
        _lists.U8(columns - 1).U16(list.Rows.Count - 1);
        foreach (var value in list.Rows.SelectMany(r => r))
        {
            switch (value)
            {
                case NumberNode number: _lists.U8(1).Real(number.Value); break;
                case SignNode { Sign: '-', Inside: NumberNode number }: _lists.U8(1).Real(-number.Value); break;
                case WordsNode { Text.Length: <= 255 } words: _lists.U8(2).Name(words.Text, true); break;
                case FlagNode flag: _lists.U8(4).U8(flag.Value ? 1 : 0).Zeros(7); break;
                case ErrorNode error when Error(error.Code) is { } code: _lists.U8(16).U8(code).Zeros(7); break;
                default: _failed = true; break;
            }
        }
    }
}
