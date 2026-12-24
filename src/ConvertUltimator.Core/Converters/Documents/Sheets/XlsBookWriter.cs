using System.Security.Cryptography;
using System.Text;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.TextFiles;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Sheets;

/// <summary>Writes workbooks for Excel 97 to 2003.</summary>
internal sealed class XlsBookWriter : IBiffPlaces
{
    private const int MostRows = BiffFormulaWriter.MostRows;
    private const int MostColumns = BiffFormulaWriter.MostColumns;

    /// <summary>Limits of the format, less a little for the styles every file has.</summary>
    private const int MostStyles = 4000;
    private const int MostFonts = 1000;
    private const int MostCodes = 400;

    /// <summary>The first style for cells; the ones before it are for named styles.</summary>
    private const int UsualStyle = 15;

    private const int FirstColor = 8;
    private const int Colors = 56;

    /// <summary>The usual colour of text and lines, and of the paper.</summary>
    private const int Ink = 64;
    private const int Paper = 65;
    private const int FontInk = 0x7FFF;

    private readonly Workbook _book;
    private readonly CancellationToken _ct;
    private readonly List<Part> _parts = [];
    private readonly List<string> _names;
    private readonly BiffWriter _sheets = new();
    private readonly List<int> _starts = [];
    private readonly List<int> _used = [];
    private readonly Dictionary<int, int> _styles = [];
    private readonly Dictionary<Look, int> _fonts = [];
    private readonly Dictionary<string, int> _codes = new(StringComparer.Ordinal);
    private readonly Dictionary<SKColor, int> _colors = [];
    private readonly SKColor[] _palette = new SKColor[Colors];
    private readonly Dictionary<(object Text, int Font), int> _texts = [];
    private readonly List<(string Text, List<(int At, int Font)>? Looks)> _shared = [];
    private readonly List<(int First, int Last)> _links = [];
    private readonly List<SavedName> _defined = [];
    private readonly List<(byte[] Bytes, bool Png, int Uses)> _pictures = [];
    private readonly Dictionary<byte[], int> _media = [];
    private readonly List<(int Sheet, int Shapes)> _drawings = [];
    private readonly HashSet<string> _splits = [];
    private int _now;
    private int _groups;
    private long _count;
    private long _lost;
    private bool _cut;
    private bool _plain;

    private XlsBookWriter(Workbook book, CancellationToken ct)
    {
        _book = book;
        _ct = ct;
        var all = new Workbook();
        foreach (var sheet in book.Sheets)
        {
            _parts.AddRange(Split(sheet));
        }

        all.Sheets.AddRange(_parts.Select(p => p.Sheet));
        _names = SheetSaving.Names(all);
    }

    /// <param name="Origin">The sheet it comes from.</param>
    /// <param name="First">Later parts have no formulas, pictures and so on.</param>
    private sealed record Part(WorkSheet Sheet, WorkSheet Origin, bool First);

    /// <param name="BuiltIn">6 for the area to print, 7 for the titles.</param>
    private sealed record SavedName(string Name, int BuiltIn, int? Sheet, bool Hidden, FormulaNode Node)
    {
        public ReadOnlyMemory<byte> Formula { get; set; }

        public ReadOnlyMemory<byte> Lists { get; set; }
    }

    /// <returns>Something the user should know, or null.</returns>
    public static string? Write(Workbook book, string path, CancellationToken ct)
    {
        if (book.Sheets.Count == 0)
        {
            throw new ConversionException("This workbook has no sheets.");
        }

        return new XlsBookWriter(book, ct).All(path);
    }

    private string? All(string path)
    {
        Looks();
        Defined();
        for (_now = 0; _now < _parts.Count; _now++)
        {
            _ct.ThrowIfCancellationRequested();
            _starts.Add(_sheets.Length);
            Sheet(_parts[_now]);
        }

        var all = new BiffWriter();
        Start(all, 5);
        var places = Book(all);
        for (var i = 0; i < places.Count; i++)
        {
            all.Fix(places[i], all.Length + _starts[i]);
        }

        all.Put(_sheets.Bytes.Span);
        using (var file = File.Create(path))
        {
            CompoundWriter.Write(file, [("Workbook", all.Bytes), ("\u0005SummaryInformation", About())]);
        }

        var notes = new List<string>();
        if (_splits.Count > 0)
        {
            notes.Add("Old Excel files hold 65,536 rows and 256 columns in a sheet, so larger sheets go on in more sheets.");
        }

        if (_lost > 0)
        {
            notes.Add("Some formulas don't exist in old Excel files, so only their results were kept.");
        }

        if (_plain)
        {
            notes.Add("Colour scales, data bars and icons don't exist in old Excel files and were left out.");
        }

        if (_cut)
        {
            notes.Add("Some cells were longer than Excel allows and were cut.");
        }

        return notes.Count == 0 ? null : string.Join(' ', notes);
    }

    /// <summary>A sheet with more than old files can hold goes on in further sheets, so nothing is lost.</summary>
    private IEnumerable<Part> Split(WorkSheet sheet)
    {
        int rows = 0, columns = 0;
        foreach (var row in sheet.Rows)
        {
            for (var i = row.Cells.Count - 1; i >= 0; i--)
            {
                if (row.Cells[i] is not { Kind: CellKind.Empty, Formula: null })
                {
                    (rows, columns) = (row.Index, Math.Max(columns, row.Cells[i].Column));
                    break;
                }
            }
        }

        yield return new Part(sheet, sheet, true);
        for (var across = 0; across <= columns; across += MostColumns)
        {
            for (var down = 0; down <= rows; down += MostRows)
            {
                if (across + down > 0 && Cut(sheet, down, across) is { Rows.Count: > 0 } more)
                {
                    _splits.Add(sheet.Name);
                    yield return new Part(more, sheet, false);
                }
            }
        }
    }

    private WorkSheet Cut(WorkSheet sheet, int down, int across)
    {
        var part = new WorkSheet(sheet.Name)
        {
            Hidden = sheet.Hidden, DefaultWidth = sheet.DefaultWidth, DefaultHeight = sheet.DefaultHeight, FixedHeight = sheet.FixedHeight, RowsHidden = sheet.RowsHidden,
            Gridlines = sheet.Gridlines, ShowZeros = sheet.ShowZeros, RightToLeft = sheet.RightToLeft, Tab = sheet.Tab,
            Print = sheet.Print with { Areas = [], RowBreaks = [], ColumnBreaks = [], TitleRows = null, TitleColumns = null },
        };
        for (var i = sheet.Place(down) is var at && at >= 0 ? at : ~at; i < sheet.Rows.Count && sheet.Rows[i].Index < down + MostRows; i++)
        {
            _ct.ThrowIfCancellationRequested();
            var row = sheet.Rows[i];
            var copy = new SheetRow(row.Index - down) { Height = row.Height, Hidden = row.Hidden, Style = row.Style };
            for (var c = row.From(across); c < row.Cells.Count && row.Cells[c].Column < across + MostColumns; c++)
            {
                copy.Cells.Add(row.Cells[c] with { Column = row.Cells[c].Column - across, Formula = null });
            }

            if (copy.Cells.Count > 0)
            {
                part.Rows.Add(copy);
            }
        }

        foreach (var run in sheet.Columns.Where(c => c.Last >= across && c.First < across + MostColumns))
        {
            part.Columns.Add(run with { First = Math.Max(0, run.First - across), Last = Math.Min(MostColumns - 1, run.Last - across) });
        }

        foreach (var area in sheet.Merges.Where(m => m.Meets(new CellArea(down, across, down + MostRows - 1, across + MostColumns - 1))))
        {
            part.Merges.Add(new CellArea(Math.Max(0, area.Row - down), Math.Max(0, area.Column - across), Math.Min(MostRows - 1, area.LastRow - down), Math.Min(MostColumns - 1, area.LastColumn - across)));
        }

        part.Tidy();
        return part;
    }

    /// <summary>Old files have lists of fonts, colours and styles before anything else, so all are collected first.</summary>
    private void Looks()
    {
        var uses = new Dictionary<int, long> { [0] = long.MaxValue };
        var fonts = new List<Look>();
        foreach (var sheet in _book.Sheets)
        {
            foreach (var run in sheet.Columns)
            {
                Use(run.Style);
            }

            foreach (var row in sheet.Rows)
            {
                Use(row.Style);
                foreach (var cell in row.Cells)
                {
                    Use(cell.Style);
                    foreach (var part in cell.Rich?.Parts ?? [])
                    {
                        if (part.Look is { } look)
                        {
                            fonts.Add(look);
                        }
                    }
                }
            }
        }

        var colors = new Dictionary<SKColor, long>();
        _used.AddRange(uses.OrderByDescending(u => u.Value).ThenBy(u => u.Key).Take(MostStyles).Select(u => u.Key));
        for (var i = 0; i < _used.Count; i++)
        {
            _styles[_used[i]] = UsualStyle + i;
            var (style, count) = (_book.Styles[_used[i]], uses[_used[i]]);
            Font(style.Font);
            Code(style.Format);
            Color(style.Font.Color, count);
            Color(style.Fill, count);
            foreach (var line in (CellLine[])[style.Left, style.Right, style.Top, style.Bottom, style.Falling, style.Rising])
            {
                Color(line.Kind == LineKind.None ? null : line.Color, count);
            }
        }

        foreach (var look in fonts.Distinct())
        {
            Font(look);
            Color(look.Color, 1);
        }

        foreach (var sheet in _book.Sheets)
        {
            Color(sheet.Tab, 1);
            foreach (var patch in sheet.Rules.Select(r => r.Patch).OfType<StylePatch>())
            {
                Color(patch.Color, 1);
                Color(patch.Fill, 1);
                foreach (var line in (CellLine?[])[patch.Left, patch.Right, patch.Top, patch.Bottom])
                {
                    Color(line?.Color, 1);
                }
            }
        }

        Palette([.. colors.OrderByDescending(c => c.Value).Select(c => c.Key)]);

        void Use(int style)
        {
            style = style < 0 ? 0 : style < _book.Styles.Count ? style : 0;
            uses[style] = uses.GetValueOrDefault(style) is var old && old == long.MaxValue ? old : old + 1;
        }

        void Color(SKColor? color, long count)
        {
            if (color is { } own)
            {
                own = own.WithAlpha(255);
                colors[own] = colors.GetValueOrDefault(own) + Math.Min(count, 1 << 30);
            }
        }
    }

    /// <summary>Old files have 56 colours of their own. The usual ones stay where they are when they are needed.</summary>
    private void Palette(List<SKColor> wanted)
    {
        for (var i = 0; i < Colors; i++)
        {
            _palette[i] = IndexedColors.At(FirstColor + i) ?? SKColors.Black;
        }

        var free = Enumerable.Range(0, Colors).ToList();
        var more = new List<SKColor>();
        foreach (var color in wanted.Take(Colors))
        {
            if (Array.IndexOf(_palette, color) is var at and >= 0)
            {
                _colors[color] = FirstColor + at;
                free.Remove(at);
            }
            else
            {
                more.Add(color);
            }
        }

        // From the end, where the least usual ones are.
        foreach (var color in more)
        {
            var at = free[^1];
            free.RemoveAt(free.Count - 1);
            _palette[at] = color;
            _colors[color] = FirstColor + at;
        }
    }

    private int ColorOf(SKColor color)
    {
        color = color.WithAlpha(255);
        if (_colors.TryGetValue(color, out var known))
        {
            return known;
        }

        var best = Enumerable.Range(0, Colors).MinBy(i => Far(_palette[i], color));
        return _colors[color] = FirstColor + best;

        static int Far(SKColor a, SKColor b) => ((a.Red - b.Red) * (a.Red - b.Red) * 3) + ((a.Green - b.Green) * (a.Green - b.Green) * 6) + ((a.Blue - b.Blue) * (a.Blue - b.Blue));
    }

    private void Font(Look look)
    {
        // The first four are always the usual font.
        _fonts.TryAdd(look, _fonts.Count == 0 ? 0 : _fonts.Count >= MostFonts ? 0 : _fonts.Count + 3);
    }

    /// <summary>Number 4 is left out by the format.</summary>
    private int FontOf(Look look) => _fonts.GetValueOrDefault(look) is var at && at >= 4 ? at + 1 : at;

    private int Code(string code)
    {
        var known = NumberCode.ToId(code);
        if (known >= 0 || code.Length is 0 or > 255)
        {
            return Math.Max(0, known);
        }

        return _codes.TryGetValue(code, out var id) ? id : _codes.Count >= MostCodes ? 0 : _codes[code] = 164 + _codes.Count;
    }

    private int StyleOf(int style) => _styles.GetValueOrDefault(style < 0 ? 0 : style, UsualStyle);

    private static void Start(BiffWriter to, int kind) => to.Start(0x809).U16(0x600).U16(kind).U16(0x0DBB).U16(0x07CC).U32(0x41).U32(0x606).End();

    /// <returns>Where the places of the sheets have to be written.</returns>
    private List<int> Book(BiffWriter to)
    {
        to.Record(0xE1, 1200);
        to.Record(0xC1, 0);
        to.Record(0xE2);
        to.Start(0x5C).Name("Convert Ultimator", true);
        to.Put(Encoding.ASCII.GetBytes(new string(' ', 112 - 20))).End();
        to.Record(0x42, 1200);
        to.Record(0x161, 0);
        to.Start(0x13D);
        for (var i = 0; i < _parts.Count; i++)
        {
            to.U16(i + 1);
        }

        to.End();
        to.Record(0x9C, 14);
        foreach (var id in (int[])[0x19, 0x12, 0x13, 0x1AF, 0x1BC])
        {
            to.Record(id, 0);
        }

        var shown = Math.Max(0, _parts.FindIndex(p => !p.Sheet.Hidden));
        to.Record(0x3D, 0, 0, 24000, 12000, 0x38, shown, 0, 1, 600);
        to.Record(0x40, 0);
        to.Record(0x8D, 0);
        to.Record(0x22, _book.From1904 ? 1 : 0);
        to.Record(0x0E, 1);
        to.Record(0x1B7, 0);
        to.Record(0xDA, 0);
        var looks = _fonts.Where(f => f.Value > 0).OrderBy(f => f.Value).Select(f => f.Key);
        var usual = _book.Styles[0].Font;
        foreach (var look in (IEnumerable<Look>)[usual, usual, usual, usual, .. looks])
        {
            WriteFont(to, look);
        }

        foreach (var (code, id) in _codes)
        {
            to.Start(0x41E).U16(id).Name(DocumentText.Clean(code), true).End();
        }

        for (var i = 0; i < UsualStyle; i++)
        {
            to.Start(0xE0).U16(0).U16(0).U16(0xFFF5).U8(0x20).U8(0).U8(0).U8(i == 0 ? 0 : 0xF4).U32(0).U32(0).U16(0x20C0).End();
        }

        foreach (var style in _used)
        {
            WriteStyle(to, _book.Styles[style]);
        }

        to.Start(0x293).U16(0x8000).U8(0).U8(0xFF).End();
        to.Start(0x92).U16(Colors);
        foreach (var color in _palette)
        {
            to.U8(color.Red).U8(color.Green).U8(color.Blue).U8(0);
        }

        to.End();
        to.Record(0x160, 0);
        var places = new List<int>();
        for (var i = 0; i < _parts.Count; i++)
        {
            to.Start(0x85);
            places.Add(to.Length);
            to.U32(0).U8(_parts[i].Sheet.Hidden && i != shown ? 1 : 0).U8(0).Name(_names[i]).End();
        }

        to.Record(0x8C, 1, 1);
        if (_links.Count > 0)
        {
            to.Record(0x1AE, _parts.Count, 0x401);
            to.Start(0x17).U16(_links.Count);
            foreach (var (first, last) in _links.Take(1300))
            {
                to.U16(0).U16(first).U16(last);
            }

            to.End();
        }

        foreach (var name in _defined)
        {
            var words = name.BuiltIn > 0 ? ((char)name.BuiltIn).ToString() : name.Name;
            to.Start(0x18).U16((name.Hidden ? 1 : 0) | (name.BuiltIn > 0 ? 0x20 : 0)).U8(0).U8(words.Length).U16(name.Formula.Length).U16(0).U16(name.Sheet + 1 ?? 0).U32(0);
            var wide = words.Any(c => c > 0xFF);
            to.U8(wide ? 1 : 0).Letters(words, wide).Put(name.Formula.Span).Put(name.Lists.Span).End();
        }

        Pictures(to);
        to.Start(0xFC).U32(_count).U32(_shared.Count);
        foreach (var (text, parts) in _shared)
        {
            to.Text(text, parts);
        }

        to.End();
        to.Record(0x0A);
        return places;
    }

    private void WriteFont(BiffWriter to, Look look) => to.Start(0x31).U16((int)Math.Round(Math.Clamp(look.Size, 1, 409) * 20)).U16((look.Italic ? 2 : 0) | (look.Strike ? 8 : 0))
        .U16(look.Color.WithAlpha(255) == SKColors.Black ? FontInk : ColorOf(look.Color)).U16(look.Bold ? 700 : 400).U16(look.Script switch { Script.Super => 1, Script.Sub => 2, _ => 0 })
        .U8(look.Underline ? 1 : 0).U8(0).U8(1).U8(0).Name(SheetSaving.Short(look.Font.Length == 0 ? "Arial" : look.Font, 31)).End();

    private void WriteStyle(BiffWriter to, CellStyle style)
    {
        var across = style.Across switch { Across.Left => 1, Across.Center => 2, Across.Right => 3, Across.Fill => 4, Across.Justify => 5, Across.CenterAcross => 6, Across.Distributed => 7, _ => 0 };
        var upright = style.Upright switch { Upright.Top => 0, Upright.Center => 1, Upright.Bottom => 2, _ => 3 };
        var turn = style.Stacked ? 255 : style.Turn < 0 ? 90 - Math.Max(-90, style.Turn) : Math.Min(90, style.Turn);
        var slanted = style.Falling.Kind != LineKind.None ? style.Falling : style.Rising;
        var first = Line(style.Left) | (Line(style.Right) << 4) | (Line(style.Top) << 8) | (Line(style.Bottom) << 12) | (LineColor(style.Left) << 16) | (LineColor(style.Right) << 23)
            | (style.Falling.Kind != LineKind.None ? 0x40000000u : 0) | (style.Rising.Kind != LineKind.None ? 0x80000000u : 0);
        var second = LineColor(style.Top) | (LineColor(style.Bottom) << 7) | (LineColor(slanted) << 14) | (Line(slanted) << 21) | (style.Fill is null ? 0 : 1u << 26);
        to.Start(0xE0).U16(FontOf(style.Font)).U16(Code(style.Format)).U16(1).U8(across | (style.Wrap ? 8 : 0) | (upright << 4)).U8(turn)
            .U8(Math.Clamp(style.Indent, 0, 15) | (style.Shrink ? 0x10 : 0) | (style.RightToLeft switch { true => 0x80, false => 0x40, _ => 0 })).U8(0xF8)
            .U32(first).U32(second).U16((style.Fill is { } fill ? ColorOf(fill) : Ink) | (Paper << 7)).End();
    }

    private uint LineColor(CellLine line) => line.Kind == LineKind.None ? 0u : line.Color.WithAlpha(255) == SKColors.Black ? Ink : (uint)ColorOf(line.Color);

    private static uint Line(CellLine line) => line.Kind switch
    {
        LineKind.None => 0,
        LineKind.Medium => 2,
        LineKind.Dashed => 3,
        LineKind.Dotted => 4,
        LineKind.Thick => 5,
        LineKind.Double => 6,
        LineKind.Hair => 7,
        LineKind.MediumDashed => 8,
        LineKind.DashDot => 9,
        LineKind.MediumDashDot => 10,
        LineKind.DashDotDot => 11,
        LineKind.MediumDashDotDot => 12,
        LineKind.SlantDashDot => 13,
        _ => 1,
    };

    /// <summary>Only names whose formula can be written. Names may use other names, so what has to go can take others with it.</summary>
    private void Defined()
    {
        var firsts = _parts.Select((p, i) => (p, i)).Where(p => p.p.First).Select(p => p.i).ToList();
        foreach (var at in firsts)
        {
            var print = _parts[at].Sheet.Print;
            var name = _parts[at].Origin.Name;
            var areas = print.Areas.Where(a => a.Row < MostRows && a.Column < MostColumns).Select(a => a with { LastRow = Math.Min(a.LastRow, MostRows - 1), LastColumn = Math.Min(a.LastColumn, MostColumns - 1) });
            Add(6, areas);
            Add(7, [.. print.TitleColumns is { } c && c.Last < MostColumns ? [new CellArea(0, c.First, MostRows - 1, c.Last)] : Array.Empty<CellArea>(), .. print.TitleRows is { } r && r.Last < MostRows ? [new CellArea(r.First, 0, r.Last, MostColumns - 1)] : Array.Empty<CellArea>()]);

            void Add(int kind, IEnumerable<CellArea> places)
            {
                if (places.Take(50).Select(a => (FormulaNode)new PlaceNode(name, null, a, (true, true, true, true), false)).Aggregate((FormulaNode?)null, (a, b) => a is null ? b : new PairNode(",", a, b)) is { } node)
                {
                    _defined.Add(new SavedName(string.Empty, kind, at, false, node));
                }
            }
        }

        var taken = new HashSet<(string, int?)>();
        foreach (var name in _book.Names)
        {
            if (FormulaTree.IsName(name.Name) && !name.Name.StartsWith("_xl", StringComparison.OrdinalIgnoreCase) && (name.Sheet is null || name.Sheet < firsts.Count) && _defined.Count < 20_000
                && FormulaTree.Read(name.Formula, _book, _book.Sheets[name.Sheet ?? 0], 0) is { } node && Fixed(node) && taken.Add((name.Name.ToUpperInvariant(), name.Sheet)))
            {
                _defined.Add(new SavedName(name.Name, 0, name.Sheet is { } sheet ? firsts[sheet] : null, name.Hidden, node));
            }
        }

        for (var again = true; again;)
        {
            again = _defined.RemoveAll(n =>
            {
                _now = n.Sheet ?? 0;
                if (BiffFormulaWriter.Write(n.Node, this, place: true) is not { } made)
                {
                    return true;
                }

                (n.Formula, n.Lists) = made;
                return false;
            }) > 0;
        }

        // A name is used from many cells, so places in it that move and ones without a sheet mean something else there.
        static bool Fixed(FormulaNode node) => node switch
        {
            PlaceNode place => place.Sheet is not null && (place.Stays.Row || place.WholeColumns) && (place.Stays.LastRow || place.WholeColumns || place.Single) && (place.Stays.Column || place.WholeRows) && (place.Stays.LastColumn || place.WholeRows || place.Single),
            PairNode pair => Fixed(pair.Left) && Fixed(pair.Right),
            SignNode sign => Fixed(sign.Inside),
            BracketNode bracket => Fixed(bracket.Inside),
            CallNode call => call.Values.All(Fixed),
            _ => true,
        };
    }

    int? IBiffPlaces.Link(string first, string? last)
    {
        var from = Find(first);
        var to = last is null ? from : Find(last);
        if (from < 0 || to < from)
        {
            return null;
        }

        var at = _links.IndexOf((from, to));
        if (at < 0)
        {
            if (_links.Count >= 1300)
            {
                return null;
            }

            at = _links.Count;
            _links.Add((from, to));
        }

        return at;

        int Find(string name) => _parts.FindIndex(p => p.First && p.Origin.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    int? IBiffPlaces.Name(string name)
    {
        var own = _defined.FindIndex(n => n.BuiltIn == 0 && n.Sheet == _now && n.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        own = own >= 0 ? own : _defined.FindIndex(n => n.BuiltIn == 0 && n.Sheet is null && n.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        return own >= 0 ? own + 1 : null;
    }

    private void Sheet(Part part)
    {
        var (sheet, print, to) = (part.Sheet, part.Sheet.Print, _sheets);
        var sizes = new SheetSizes(_book, sheet, _ct);
        Start(to, 0x10);
        to.Record(0x0D, 1);
        to.Record(0x0C, 100);
        to.Record(0x0F, 1);
        to.Record(0x11, 0);
        to.Start(0x10).Real(0.001).End();
        to.Record(0x5F, 1);
        to.Record(0x2A, print.Headings ? 1 : 0);
        to.Record(0x2B, print.Gridlines ? 1 : 0);
        to.Record(0x82, 1);
        to.Record(0x225, (sheet.FixedHeight ? 1 : 0) | (sheet.RowsHidden ? 2 : 0), Tall(sheet.DefaultHeight));
        to.Record(0x81, 0x04C1 | (print.Fit ? 0x100 : 0));
        Breaks(0x1B, print.RowBreaks.Where(b => b is > 0 and < MostRows), MostColumns - 1);
        Breaks(0x1A, print.ColumnBreaks.Where(b => b is > 0 and < MostColumns), MostRows - 1);
        Edge(0x14, print.Header);
        Edge(0x15, print.Footer);
        to.Record(0x83, print.CenterAcross ? 1 : 0);
        to.Record(0x84, print.CenterDown ? 1 : 0);
        to.Start(0x26).Real(print.Left / 72).End();
        to.Start(0x27).Real(print.Right / 72).End();
        to.Start(0x28).Real(print.Top / 72).End();
        to.Start(0x29).Real(print.Bottom / 72).End();
        var paper = PaperSizes.Find(Math.Min(print.Width, print.Height), Math.Max(print.Width, print.Height));
        to.Start(0xA1).U16(paper == 0 ? 9 : paper).U16((int)Math.Round(Math.Clamp(print.Scale, 0.1f, 4) * 100)).U16(Math.Clamp(print.FirstPage ?? 1, 0, 32767)).U16(Math.Clamp(print.FitWide, 0, 999)).U16(Math.Clamp(print.FitTall, 0, 999))
            .U16((print.OverFirst ? 1 : 0) | (print.Landscape ? 0 : 2) | (print.DirectionKnown ? 0 : 0x40) | (print.FirstPage is null ? 0 : 0x80)).U16(600).U16(600).Real(print.HeaderAt / 72).Real(print.FooterAt / 72).U16(1).End();
        to.Record(0x55, 8);
        foreach (var run in sheet.Columns.Where(c => c.First < MostColumns))
        {
            // The last column of this kind of sheet has number 255, and one more would be all others.
            to.Record(0x7D, run.First, Math.Min(run.Last, MostColumns - 1), Wide(run.Width ?? sheet.DefaultWidth), StyleOf(run.Style), (run.Hidden ? 1 : 0) | 2, 0);
        }

        Cells(part, sizes);
        if (part.First)
        {
            Items(sheet, sizes);
        }

        var frozen = sheet.FrozenRows > 0 || sheet.FrozenColumns > 0;
        var (rows, columns) = (Math.Clamp(sheet.FrozenRows, 0, MostRows - 1), Math.Clamp(sheet.FrozenColumns, 0, MostColumns - 1));
        to.Start(0x23E).U16(0xA4 | (sheet.Gridlines ? 2 : 0) | (frozen ? 0x108 : 0) | (sheet.ShowZeros ? 0x10 : 0) | (sheet.RightToLeft ? 0x40 : 0) | (_now == _parts.FindIndex(p => !p.Sheet.Hidden) ? 0x600 : 0)).U16(0).U16(0).U16(Ink).U16(0).U16(0).U16(0).U32(0).End();
        if (frozen)
        {
            var pane = rows == 0 ? 1 : columns == 0 ? 2 : 0;
            to.Record(0x41, columns, rows, rows, columns, pane);
            to.Start(0x1D).U8(pane).U16(rows).U16(columns).U16(0).U16(1).U16(rows).U16(rows).U8(columns).U8(columns).End();
        }

        to.Record(0x99, Wide(sheet.DefaultWidth));
        var merges = XlsxBookWriter.Apart(sheet.Merges).Where(m => m.Row < MostRows && m.Column < MostColumns)
            .Select(m => m with { LastRow = Math.Min(m.LastRow, MostRows - 1), LastColumn = Math.Min(m.LastColumn, MostColumns - 1) }).Where(m => m.LastRow > m.Row || m.LastColumn > m.Column);
        foreach (var some in merges.Chunk(1000))
        {
            to.Start(0xE5).U16(some.Length);
            foreach (var area in some)
            {
                Area(area);
            }

            to.End();
        }

        if (part.First)
        {
            Rules(sheet);
            foreach (var (area, target) in sheet.Links.Where(l => l.Area.Row < MostRows && l.Area.Column < MostColumns).Take(65_000))
            {
                Link(area, target);
            }
        }

        if (sheet.Tab is { } tab)
        {
            to.Start(0x862).U16(0x862).Zeros(10).U32(0x14).U32(ColorOf(tab)).End();
        }

        to.Record(0x0A);

        void Breaks(int id, IEnumerable<int> breaks, int end)
        {
            var all = breaks.Take(1026).ToList();
            if (all.Count > 0)
            {
                to.Start(id).U16(all.Count);
                foreach (var at in all)
                {
                    to.U16(at).U16(0).U16(end);
                }

                to.End();
            }
        }

        void Edge(int id, string? words)
        {
            to.Start(id);
            if (words is { Length: > 0 })
            {
                to.Name(SheetSaving.Short(DocumentText.Clean(words), 255), true);
            }

            to.End();
        }
    }

    private static int Tall(float points) => (int)Math.Round(Math.Clamp(points, 0, 409.5f) * 20);

    private int Wide(float points) => (int)Math.Clamp(CellUnits.Characters(points, _book.Digit) * 256, 0, 65280);

    private void Area(CellArea area) => _sheets.U16(area.Row).U16(Math.Min(area.LastRow, MostRows - 1)).U16(area.Column).U16(Math.Min(area.LastColumn, MostColumns - 1));

    private void Cells(Part part, SheetSizes sizes)
    {
        var (sheet, to) = (part.Sheet, _sheets);
        var rows = sheet.Rows.TakeWhile(r => r.Index < MostRows).ToList();
        var last = rows.Count == 0 ? -1 : rows[^1].Index;
        var side = rows.Count == 0 ? -1 : rows.Max(r => r.Cells.Count == 0 ? -1 : Math.Min(r.Cells[^1].Column, MostColumns - 1));
        to.Start(0x200).U32(rows.Count == 0 ? 0 : rows[0].Index).U32(last + 1).U16(0).U16(side + 1).U16(0).End();

        // Rows come in groups of 32: first all of their heights, then their cells.
        foreach (var some in rows.Chunk(32))
        {
            _ct.ThrowIfCancellationRequested();
            foreach (var row in some)
            {
                var height = row.Height ?? (row.Hidden || sizes.Height(row.Index) <= 0 ? sheet.DefaultHeight : sizes.Height(row.Index));
                var (from, end) = row.Cells.Count == 0 ? (0, 0) : (Math.Min(row.Cells[0].Column, MostColumns), Math.Min(row.Cells[^1].Column + 1, MostColumns));
                to.Start(0x208).U16(row.Index).U16(from).U16(end).U16(Tall(height)).U16(0).U16(0)
                    .U32(0x100 | (row.Hidden ? 0x20 : 0) | (row.Height is null ? 0 : 0x40) | (row.Style >= 0 ? 0x80 : 0) | (StyleOf(row.Style) << 16)).End();
            }

            foreach (var row in some)
            {
                for (var i = 0; i < row.Cells.Count && row.Cells[i].Column < MostColumns; i++)
                {
                    i += One(part, row, i);
                }
            }
        }
    }

    /// <returns>How many cells more than this one were written.</returns>
    private int One(Part part, SheetRow row, int at)
    {
        var (to, cell) = (_sheets, row.Cells[at]);
        var style = StyleOf(cell.Style);
        if (cell.Formula is not null && Formula(part, row.Index, cell, style))
        {
            return 0;
        }

        switch (cell.Kind)
        {
            case CellKind.Number when double.IsFinite(cell.Number):
                if (Packed(cell.Number) is { } small)
                {
                    to.Start(0x27E).U16(row.Index).U16(cell.Column).U16(style).U32(small).End();
                }
                else
                {
                    to.Start(0x203).U16(row.Index).U16(cell.Column).U16(style).Real(cell.Number).End();
                }

                return 0;
            case CellKind.Flag:
                to.Start(0x205).U16(row.Index).U16(cell.Column).U16(style).U8(cell.Number != 0 ? 1 : 0).U8(0).End();
                return 0;
            case CellKind.Error:
                to.Start(0x205).U16(row.Index).U16(cell.Column).U16(style).U8(BiffFormulaWriter.Error(cell.Text) ?? 0x2A).U8(1).End();
                return 0;
            case CellKind.Text when cell.Text.Length > 0:
                to.Start(0xFD).U16(row.Index).U16(cell.Column).U16(style).U32(Shared(cell)).End();
                return 0;
        }

        // Empty cells that only have a look are written together.
        var more = at + 1;
        while (more < row.Cells.Count && row.Cells[more] is { Kind: CellKind.Empty, Formula: null } next && next.Column == cell.Column + more - at && next.Column < MostColumns)
        {
            more++;
        }

        if (more == at + 1)
        {
            to.Record(0x201, row.Index, cell.Column, style);
            return 0;
        }

        to.Start(0xBE).U16(row.Index).U16(cell.Column);
        for (var i = at; i < more; i++)
        {
            to.U16(StyleOf(row.Cells[i].Style));
        }

        to.U16(row.Cells[more - 1].Column).End();
        return more - at - 1;
    }

    /// <returns>False when only the result can be written.</returns>
    private bool Formula(Part part, int row, in SheetCell cell, int style)
    {
        if (SheetSaving.Formula(cell.Formula, _book, part.Origin, row, out var list) is not { } node || BiffFormulaWriter.Write(node, this, list) is not { } made)
        {
            _lost++;
            return false;
        }

        var to = _sheets;
        var text = cell.Kind == CellKind.Text ? Cut(cell.Text) : string.Empty;
        to.Start(0x06).U16(row).U16(cell.Column).U16(style);
        _ = cell.Kind switch
        {
            CellKind.Number when double.IsFinite(cell.Number) => to.Real(cell.Number),
            CellKind.Flag => to.U16(1).U16(cell.Number != 0 ? 1 : 0).U16(0).U16(0xFFFF),
            CellKind.Error or CellKind.Number => to.U16(2).U16(BiffFormulaWriter.Error(cell.Text) ?? 0x2A).U16(0).U16(0xFFFF),
            _ => to.U16(text.Length > 0 ? 0 : 3).U16(0).U16(0).U16(0xFFFF),
        };
        to.U16(0).U32(0);
        if (list)
        {
            to.U16(5).U8(1).U16(row).U16(cell.Column).End();
            to.Start(0x221).U16(row).U16(row).U8(cell.Column).U8(cell.Column).U16(0).U32(0);
        }

        to.U16(made.Formula.Length).Put(made.Formula.Span).Put(made.Lists.Span).End();
        if (text.Length > 0)
        {
            to.Start(0x207).Text(text);
            to.End();
        }

        return true;
    }

    /// <summary>Whole numbers, and ones with two places, fit into half the room.</summary>
    private static uint? Packed(double number)
    {
        foreach (var (value, mark) in (ReadOnlySpan<(double, uint)>)[(number, 2), (number * 100, 3)])
        {
            if (value is >= -(1 << 29) and < 1 << 29 && value == Math.Truncate(value) && (mark == 2 || value / 100 == number) && !(value == 0 && double.IsNegative(value)))
            {
                return unchecked((uint)((int)value << 2)) | mark;
            }
        }

        return null;
    }

    private string Cut(string text)
    {
        text = DocumentText.Clean(text);
        if (text.Length > SheetSaving.MostLetters)
        {
            _cut = true;
            text = SheetSaving.Short(text, SheetSaving.MostLetters);
        }

        return text;
    }

    private int Shared(in SheetCell cell)
    {
        _count++;
        var usual = cell.Rich is null ? 0 : FontOf(_book.StyleAt(cell.Style).Font);
        if (_texts.TryGetValue((cell.Content!, usual), out var known))
        {
            return known;
        }

        List<(int At, int Font)>? looks = null;
        string text;
        if (cell.Rich is { } rich)
        {
            (looks, var at) = ([], 0);
            var all = new StringBuilder();
            var before = usual;
            foreach (var part in rich.Parts)
            {
                var font = part.Look is { } look ? FontOf(look) : usual;
                if (font != before && at <= SheetSaving.MostLetters && part.Text.Length > 0)
                {
                    looks.Add((at, font));
                    before = font;
                }

                all.Append(DocumentText.Clean(part.Text));
                at = all.Length;
            }

            text = Cut(all.ToString());
            looks = [.. looks.Where(l => l.At < text.Length).Take(4000)];
        }
        else
        {
            text = Cut(cell.Text);
        }

        _shared.Add((text, looks));
        return _texts[(cell.Content!, usual)] = _shared.Count - 1;
    }

    private void Rules(WorkSheet sheet)
    {
        var made = new List<(Rule Rule, int Operator, List<ReadOnlyMemory<byte>> Formulas)>();
        foreach (var rule in sheet.Rules.Where(r => r.Areas.Count > 0 && r.Row < MostRows && r.Column < MostColumns).OrderBy(r => r.Priority))
        {
            var (compares, texts) = Condition(rule);
            var formulas = new List<ReadOnlyMemory<byte>>();
            foreach (var text in texts)
            {
                if (FormulaTree.Read(text, _book, sheet, rule.Row) is { } node && BiffFormulaWriter.Write(node, this, from: (rule.Row, rule.Column)) is { Lists.Length: 0 } one)
                {
                    formulas.Add(one.Formula);
                }
            }

            _plain |= rule.Kind is RuleKind.Scale or RuleKind.Bar or RuleKind.Icons;
            if (rule.Patch is not null && formulas.Count == texts.Count && formulas.Count == (compares is 1 or 2 ? 2 : 1))
            {
                made.Add((rule, compares, formulas));
            }
        }

        var number = 0;
        foreach (var group in made.GroupBy(m => string.Join(' ', m.Rule.Areas.Select(CellUnits.Name))))
        {
            // Old files know three rules for a place.
            foreach (var some in group.Chunk(3))
            {
                var areas = some[0].Rule.Areas.Where(a => a.Row < MostRows && a.Column < MostColumns).Take(500).ToList();
                _sheets.Start(0x1B0).U16(some.Length).U16((++number & 0x7FFF) << 1);
                Area(new CellArea(areas.Min(a => a.Row), areas.Min(a => a.Column), areas.Max(a => a.LastRow), areas.Max(a => a.LastColumn)));
                _sheets.U16(areas.Count);
                areas.ForEach(Area);
                _sheets.End();
                foreach (var (rule, compares, formulas) in some)
                {
                    Rule(rule.Patch!, compares, formulas);
                }
            }
        }
    }

    /// <summary>Old files can compare and calculate; most of the other rules can be said that way.</summary>
    private static (int Operator, IReadOnlyList<string> Formulas) Condition(Rule rule)
    {
        var cell = CellUnits.Name(rule.Row, rule.Column);
        var words = rule.Text is { } text ? FormulaTree.Write(new WordsNode(text)) : null;
        var all = rule.Areas.Count == 1 ? $"${CellUnits.ColumnName(rule.Column)}${rule.Row + 1}:${CellUnits.ColumnName(rule.Areas[0].LastColumn)}${rule.Areas[0].LastRow + 1}" : null;
        return rule.Kind switch
        {
            RuleKind.Compare => (rule.Operator switch { "between" => 1, "notBetween" => 2, "notEqual" => 4, "greaterThan" => 5, "lessThan" => 6, "greaterThanOrEqual" => 7, "lessThanOrEqual" => 8, _ => 3 }, rule.Formulas),
            RuleKind.Formula => (0, rule.Formulas),
            RuleKind.Contains when words is not null => (0, [$"NOT(ISERROR(SEARCH({words},{cell})))"]),
            RuleKind.ContainsNot when words is not null => (0, [$"ISERROR(SEARCH({words},{cell}))"]),
            RuleKind.Begins when words is not null => (0, [$"LEFT({cell},LEN({words}))={words}"]),
            RuleKind.Ends when words is not null => (0, [$"RIGHT({cell},LEN({words}))={words}"]),
            RuleKind.Contains or RuleKind.ContainsNot or RuleKind.Begins or RuleKind.Ends => (0, rule.Formulas),
            RuleKind.Blank => (0, [$"LEN(TRIM({cell}))=0"]),
            RuleKind.NotBlank => (0, [$"LEN(TRIM({cell}))>0"]),
            RuleKind.Errors => (0, [$"ISERROR({cell})"]),
            RuleKind.NoErrors => (0, [$"NOT(ISERROR({cell}))"]),
            RuleKind.Double when all is not null => (0, [$"COUNTIF({all},{cell})>1"]),
            RuleKind.Unique when all is not null => (0, [$"COUNTIF({all},{cell})=1"]),
            RuleKind.Average when all is not null && rule.Deviations == 0 => (0, [$"{cell}{(rule.Low ? "<" : ">")}{(rule.OrEqual ? "=" : string.Empty)}AVERAGE({all})"]),
            RuleKind.Top when all is not null && !rule.Percent => (0, [$"{cell}{(rule.Low ? "<=SMALL" : ">=LARGE")}({all},{rule.Rank})"]),
            _ => (0, []),
        };
    }

    private void Rule(StylePatch patch, int compares, List<ReadOnlyMemory<byte>> formulas)
    {
        var to = _sheets;
        var font = patch.Bold is not null || patch.Italic is not null || patch.Underline is not null || patch.Strike is not null || patch.Color is not null;
        var lines = patch.Left is not null || patch.Right is not null || patch.Top is not null || patch.Bottom is not null;

        // A bit that is set says: this stays as it is.
        var flags = 0x003FFFFFu;
        flags &= ~((patch.Left is null ? 0u : 0x400) | (patch.Right is null ? 0u : 0x800) | (patch.Top is null ? 0u : 0x1000) | (patch.Bottom is null ? 0u : 0x2000) | (patch.Fill is null ? 0u : 0x70000));
        flags |= (font ? 0x04000000u : 0) | (lines ? 0x10000000u : 0) | (patch.Fill is null ? 0 : 0x20000000u);
        to.Start(0x1B1).U8(compares == 0 ? 2 : 1).U8(compares).U16(formulas[0].Length).U16(formulas.Count > 1 ? formulas[1].Length : 0).U32(flags).U16(0);
        if (font)
        {
            var bold = patch.Bold is not null || patch.Italic is not null;
            to.Zeros(64).U32(-1).U32((patch.Italic == true ? 2 : 0) | (patch.Strike == true ? 0x80 : 0)).U16(patch.Bold == true ? 700 : 400).U16(0).U8(patch.Underline == true ? 1 : 0).Zeros(3)
                .U32(patch.Color is { } color ? ColorOf(color) : -1).U32(0).U32(0x18 | (bold ? 0 : 2) | (patch.Strike is null ? 0x80 : 0)).U32(1).U32(patch.Underline is null ? 1 : 0).Zeros(16).U16(1);
        }

        if (lines)
        {
            var (left, right, top, bottom) = (patch.Left ?? default, patch.Right ?? default, patch.Top ?? default, patch.Bottom ?? default);
            to.U16((int)(Line(left) | (Line(right) << 4) | (Line(top) << 8) | (Line(bottom) << 12))).U16((int)(LineColor(left) | (LineColor(right) << 7))).U32(LineColor(top) | (LineColor(bottom) << 7));
        }

        if (patch.Fill is { } fill)
        {
            // For a full fill, rules have the colour where others have the one behind.
            to.U16(1 << 10).U16((ColorOf(fill) << 7) | Ink);
        }

        formulas.ForEach(f => to.Put(f.Span));
        to.End();
    }

    private void Link(CellArea area, string target)
    {
        var hash = target.IndexOf('#', StringComparison.Ordinal);
        var (address, place) = hash < 0 ? (target, string.Empty) : (target[..hash], target[(hash + 1)..]);
        if (address.Length + place.Length is 0 or > 1500)
        {
            return;
        }

        var web = Uri.TryCreate(address, UriKind.Absolute, out _);
        _sheets.Start(0x1B8);
        Area(area);
        _sheets.Put(new Guid("79EAC9D0-BAF9-11CE-8C82-00AA004BA90B").ToByteArray()).U32(2).U32((address.Length > 0 ? 1 : 0) | (web ? 2 : 0) | (place.Length > 0 ? 8 : 0));
        if (address.Length > 0)
        {
            _sheets.Put(new Guid("79EAC9E0-BAF9-11CE-8C82-00AA004BA90B").ToByteArray()).U32((address.Length + 1) * 2).Letters(address, true).U16(0);
        }

        if (place.Length > 0)
        {
            _sheets.U32(place.Length + 1).Letters(place, true).U16(0);
        }

        _sheets.End();
    }

    private static readonly HashSet<string> Known = ["png", "jpeg"];

    /// <summary>Every sheet has its own drawing. The bytes of the pictures are together in front of all sheets.</summary>
    private void Items(WorkSheet sheet, SheetSizes sizes)
    {
        if (sheet.Items.Count == 0)
        {
            return;
        }

        var items = SheetSaving.Pictures(sheet, sizes, Known, _ => false, _ct).Where(p => p.Spot.Row < MostRows && p.Spot.Column < MostColumns).Take(8000).Select(p => (Picture: p, Settings: Settings(p))).ToList();
        if (items.Count == 0)
        {
            return;
        }

        // Shape numbers come in groups of 1024.
        var first = (_groups + 1) * 1024;
        _groups += (items.Count / 1024) + 1;
        _drawings.Add((_drawings.Count + 1, items.Count + 1));
        var number = _drawings.Count;
        var all = items.Sum(i => Own(i.Settings));
        var to = _sheets;
        for (var i = 0; i < items.Count; i++)
        {
            to.Start(0xEC);
            if (i == 0)
            {
                Head(to, 15, 0, 0xF002, all + 24 + 48);
                Head(to, 0, number, 0xF008, 8);
                to.U32(items.Count + 1).U32(first + items.Count);
                Head(to, 15, 0, 0xF003, all + 48);
                Head(to, 15, 0, 0xF004, 40);
                Head(to, 1, 0, 0xF009, 16);
                to.Zeros(16);
                Head(to, 2, 0, 0xF00A, 8);
                to.U32(first).U32(5);
            }

            var (picture, settings) = items[i];
            var (spot, id) = (picture.Spot, i + 1);
            Head(to, 15, 0, 0xF004, Own(settings) - 8);
            Head(to, 2, 75, 0xF00A, 8);
            to.U32(first + id).U32(0xA00);
            Head(to, 3, settings.Count, 0xF00B, settings.Bytes.Length);
            to.Put(settings.Bytes);
            Head(to, 0, 0, 0xF010, 18);
            var (lastRow, lastColumn) = (Math.Min(spot.LastRow, MostRows - 1), Math.Min(spot.LastColumn, MostColumns - 1));
            to.U16(picture.Moves ? 0 : 2).U16(spot.Column).U16(Share(spot.X, sizes.Width(spot.Column), 1024)).U16(spot.Row).U16(Share(spot.Y, sizes.Height(spot.Row), 256))
                .U16(lastColumn).U16(Share(spot.LastX, sizes.Width(lastColumn), 1024)).U16(lastRow).U16(Share(spot.LastY, sizes.Height(lastRow), 256));
            Head(to, 0, 0, 0xF011, 0);
            to.End();
            to.Start(0x5D).U16(0x15).U16(0x12).U16(8).U16(id).U16(0x6011).Zeros(12).U16(7).U16(2).U16(0xFFFF).U16(8).U16(2).U16(1).U32(0).End();
        }

        static int Own((int Count, byte[] Bytes) settings) => 8 + 16 + 8 + settings.Bytes.Length + 26 + 8;

        static int Share(float part, float whole, int of) => whole <= 0 ? 0 : (int)Math.Clamp(part / whole * of, 0, of - 1);
    }

    private static void Head(BiffWriter to, int version, int instance, int kind, int length) => to.U16(version | (instance << 4)).U16(kind).U32(length);

    /// <summary>What the drawing says about a picture: numbers in order, and the words behind them.</summary>
    private (int Count, byte[] Bytes) Settings(SavedPicture picture)
    {
        if (!_media.TryGetValue(picture.Bytes, out var place))
        {
            // The same picture is often on many sheets.
            place = _pictures.FindIndex(p => p.Bytes.AsSpan().SequenceEqual(picture.Bytes));
            if (place < 0)
            {
                place = _pictures.Count;
                _pictures.Add((picture.Bytes, picture.Type == "png", 0));
            }

            _media[picture.Bytes] = place;
        }

        _pictures[place] = _pictures[place] with { Uses = _pictures[place].Uses + 1 };
        var settings = new List<(int Id, int Value)>();
        if (picture.Turn != 0)
        {
            settings.Add((0x004, (int)(picture.Turn * 65536)));
        }

        foreach (var (id, share) in (ReadOnlySpan<(int, float)>)[(0x100, picture.Crop.Top), (0x101, picture.Crop.Bottom), (0x102, picture.Crop.Left), (0x103, picture.Crop.Right)])
        {
            if (share != 0)
            {
                settings.Add((id, (int)(share * 65536)));
            }
        }

        settings.Add((0x4104, place + 1));
        settings.Add((0x1BF, 0x100000));
        settings.Add((0x1FF, 0x80000));
        var words = picture.Words.Length == 0 ? [] : Encoding.Unicode.GetBytes(SheetSaving.Short(DocumentText.Clean(picture.Words), 500) + '\0');
        if (words.Length > 0)
        {
            settings.Add((0x8381, words.Length));
        }

        var bytes = new BiffWriter();
        foreach (var (id, value) in settings)
        {
            bytes.U16(id).U32(value);
        }

        return (settings.Count, bytes.Put(words).Bytes.ToArray());
    }

    private void Pictures(BiffWriter to)
    {
        if (_drawings.Count == 0)
        {
            return;
        }

        var all = new BiffWriter();
        var groups = _drawings.SelectMany(d => Enumerable.Range(0, ((d.Shapes - 1) / 1024) + 1).Select(i => (d.Sheet, Shapes: Math.Min(1024, d.Shapes - (i * 1024))))).ToList();
        var store = _pictures.Sum(p => (long)p.Bytes.Length + 61 + 8);
        if (store > int.MaxValue / 2)
        {
            throw new ConversionException("The pictures in this workbook are too big for an old Excel file. Use xlsx instead.");
        }

        Head(all, 15, 0, 0xF000, (int)store + 8 + 8 + 16 + (groups.Count * 8));
        Head(all, 0, 0, 0xF006, 16 + (groups.Count * 8));
        all.U32((_groups + 1) * 1024).U32(groups.Count + 1).U32(_drawings.Sum(d => d.Shapes)).U32(_drawings.Count);
        foreach (var (sheet, shapes) in groups)
        {
            all.U32(sheet).U32(shapes);
        }

        Head(all, 15, _pictures.Count, 0xF001, (int)store);
        foreach (var (bytes, png, uses) in _pictures)
        {
            // The mark of the picture only has to be another one for every picture.
            var mark = SHA256.HashData(bytes).AsSpan(0, 16);
            var kind = png ? 6 : 5;
            Head(all, 2, kind, 0xF007, bytes.Length + 61);
            all.U8(kind).U8(kind).Put(mark).U16(0xFF).U32(bytes.Length + 25).U32(uses).U32(0).U32(0);
            Head(all, 0, png ? 0x6E0 : 0x46A, png ? 0xF01E : 0xF01D, bytes.Length + 17);
            all.Put(mark).U8(0xFF).Put(bytes);
        }

        for (var at = 0; at < all.Length; at += BiffWriter.Most)
        {
            to.Start(at <= BiffWriter.Most ? 0xEB : 0x3C).Put(all.Bytes.Span[at..Math.Min(all.Length, at + BiffWriter.Most)]).End();
        }
    }

    /// <summary>Title and author, in the form Windows shows them.</summary>
    private ReadOnlyMemory<byte> About()
    {
        var parts = new List<(int Id, string Words)>();
        if (_book.Title is { Length: > 0 } title)
        {
            parts.Add((2, title));
        }

        if (_book.Author is { Length: > 0 } author)
        {
            parts.Add((4, author));
        }

        var body = new BiffWriter();
        var places = new List<(int Id, int At)> { (1, 0) };
        body.U32(2).U16(65001).U16(0);
        foreach (var (id, words) in parts)
        {
            places.Add((id, body.Length));
            var bytes = Encoding.UTF8.GetBytes(SheetSaving.Short(DocumentText.Clean(words), 500) + '\0');
            body.U32(30).U32(bytes.Length).Put(bytes).Zeros((4 - (bytes.Length % 4)) % 4);
        }

        var all = new BiffWriter();
        var before = 8 + (places.Count * 8);
        all.U16(0xFFFE).U16(0).U32(0x20006).Zeros(16).U32(1).Put(new Guid("F29F85E0-4FF9-1068-AB91-08002B27B3D9").ToByteArray()).U32(48).U32(before + body.Length).U32(places.Count);
        foreach (var (id, at) in places)
        {
            all.U32(id).U32(before + at);
        }

        return all.Put(body.Bytes.Span).Bytes;
    }
}
