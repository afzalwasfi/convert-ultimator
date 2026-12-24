using System.Globalization;
using System.Xml.Linq;
using ConvertUltimator.Core.Converters.Documents.Layout;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Words;

// Tables: which columns a cell covers, which of several lines wins, and what the table's style says about each cell.
internal sealed partial class DocxFlowReader
{
    private const int MostColumns = 500;

    /// <summary>A cell while its table is being read.</summary>
    private sealed class RawCell(XElement element, int row, int column, int span)
    {
        public XElement Element { get; } = element;

        public XElement? Properties { get; } = element.Child("tcPr");

        public int Row { get; } = row;

        public int Column { get; } = column;

        public int Span { get; } = span;

        /// <summary>Goes on from the cell above.</summary>
        public bool Continues { get; set; }

        public int Rows { get; set; } = 1;

        /// <summary>The lines after all rules, and whether the cell itself asks for them.</summary>
        public Edge[] Edges { get; } = [Edge.None, Edge.None, Edge.None, Edge.None];

        public bool[] Own { get; } = new bool[4];

        public SKColor? Shade { get; set; }

        public SKRect Padding { get; set; }

        public Side TextAt { get; set; } = Side.Left;

        public TableLook Look { get; set; } = TableLook.None;
    }

    private FlowTable? Table(XElement table, int depth)
    {
        if (depth + 1 > MostDepth)
        {
            return null;
        }

        var properties = table.Child("tblPr");
        var style = _styles.Find(properties.Val("tblStyle") ?? _styles.DefaultTable);
        var rows = table.Flat().Where(e => e.Name.LocalName == "tr" && e.Child("trPr").Child("del") is null).ToList();
        if (rows.Count == 0)
        {
            return null;
        }

        var cells = Cells(rows, out var skips);
        var count = Math.Clamp(cells.SelectMany(r => r).Select(c => c.Column + c.Span).DefaultIfEmpty(1).Max(), 1, MostColumns);
        var room = _room;
        var padding = Padding(properties.Child("tblCellMar"), Padding(StyleOf(style, "tblCellMar"), new SKRect(5.4f, 0, 5.4f, 0)));
        var (columns, fit) = Columns(table, properties, cells, count, room);

        Describe(cells, properties, style, rows, count, padding);
        Resolve(cells, count);

        var wide = columns.Sum();
        var made = new List<FlowRow>();
        for (var r = 0; r < rows.Count; r++)
        {
            _ct.ThrowIfCancellationRequested();
            var about = rows[r].Child("trPr");
            var height = about.Child("trHeight");
            made.Add(new FlowRow([.. cells[r].Select(c => Finish(c, cells, columns, wide > 0 ? wide : room, depth))])
            {
                Skip = skips[r],
                Height = Math.Max(0, WordXml.Twips(height.Attr("val")) ?? 0),
                Exact = height.Attr("hRule") == "exact",
                Header = about.Switch("tblHeader") == true,
                KeepTogether = about.Switch("cantSplit") == true,
            });
        }

        var side = properties.Val("jc") switch { "center" => Side.Center, "right" or "end" => Side.Right, _ => Side.Left };
        var indent = WordXml.Twips((properties.Child("tblInd") ?? StyleOf(style, "tblInd")).Attr("w")) ?? 0;
        if (_oldTables && side == Side.Left && depth == 0)
        {
            indent -= cells[0].FirstOrDefault()?.Padding.Left ?? padding.Left;
        }

        var place = properties.Child("tblpPr");
        return new FlowTable(columns, made)
        {
            Indent = side == Side.Left ? indent : 0,
            Side = side,
            RightToLeft = properties.Switch("bidiVisual") == true,
            Fit = fit,
            Float = place is null || depth > 0 ? null : Floating(place),
        };
    }

    private static FloatPiece Floating(XElement place)
    {
        var (across, x) = Place(place.Attr("horzAnchor") ?? "text", WordXml.Twips(place.Attr("tblpX")) ?? 0);
        var (down, y) = PlaceDown(place.Attr("vertAnchor") ?? "page", WordXml.Twips(place.Attr("tblpY")) ?? 0);
        float Away(string side) => WordXml.Twips(place.Attr(side)) ?? 0;
        return new FloatPiece(0, 0)
        {
            AcrossFrom = across,
            DownFrom = down,
            X = x,
            Y = y,
            Across = SideOf(place.Attr("tblpXSpec")),
            Down = down == Reference.Paragraph ? null : SideOf(place.Attr("tblpYSpec")),
            Wrap = Wrap.Around,
            Away = new SKRect(Away("leftFromText"), Away("topFromText"), Away("rightFromText"), Away("bottomFromText")),
        };
    }

    /// <summary>Where each cell stands, and which cells above go on in it.</summary>
    private static List<List<RawCell>> Cells(List<XElement> rows, out int[] skips)
    {
        var all = new List<List<RawCell>>();
        skips = new int[rows.Count];
        for (var r = 0; r < rows.Count; r++)
        {
            var column = Math.Clamp(WordXml.Whole(rows[r].Child("trPr").Val("gridBefore")), 0, MostColumns - 1);
            skips[r] = column;
            var line = new List<RawCell>();
            foreach (var cell in rows[r].Flat().Where(e => e.Name.LocalName == "tc"))
            {
                if (column >= MostColumns)
                {
                    break;
                }

                var about = cell.Child("tcPr");
                var span = Math.Clamp(WordXml.Whole(about.Val("gridSpan"), 1), 1, MostColumns - column);
                var raw = new RawCell(cell, r, column, span);
                if (about.Child("vMerge") is { } merge && merge.Attr("val") != "restart" && r > 0 && all[r - 1].FirstOrDefault(c => c.Column == column) is { } above)
                {
                    raw.Continues = true;
                    var start = above;
                    for (var up = r - 1; start.Continues && up > 0; up--)
                    {
                        start = all[up - 1].FirstOrDefault(c => c.Column == column) ?? start;
                    }

                    start.Rows = r - start.Row + 1;
                }
                else if (about.Child("hMerge") is { } wide && wide.Attr("val") != "restart" && line.Count > 0)
                {
                    // An old way to say gridSpan.
                    var before = line[^1];
                    line[^1] = new RawCell(before.Element, r, before.Column, before.Span + span);
                    column += span;
                    continue;
                }

                line.Add(raw);
                column += span;
            }

            all.Add(line);
        }

        return all;
    }

    /// <summary>The widths of the columns, and whether they are only a wish.</summary>
    private static (List<float> Columns, bool Fit) Columns(XElement table, XElement? properties, List<List<RawCell>> cells, int count, float room)
    {
        var grid = table.Child("tblGrid").Children("gridCol").Take(count).Select(c => Math.Max(0, WordXml.Twips(c.Attr("w")) ?? 0)).ToList();
        while (grid.Count < count)
        {
            grid.Add(0);
        }

        var exact = properties.Child("tblLayout").Attr("type") == "fixed";
        var total = Width(properties.Child("tblW"), room);

        // With fixed columns, and where the grid says nothing, the cells know.
        var wanted = new float[count];
        foreach (var cell in cells.SelectMany(r => r).Where(c => c.Span == 1))
        {
            wanted[cell.Column] = Math.Max(wanted[cell.Column], Width(cell.Properties.Child("tcW"), total > 0 ? total : room));
        }

        var known = grid.All(c => c > 0.5f);
        if (!known || exact)
        {
            for (var i = 0; i < count; i++)
            {
                grid[i] = wanted[i] > 0.5f ? wanted[i] : grid[i];
            }
        }

        // What cells over several columns still know about the others.
        foreach (var cell in cells.SelectMany(r => r).Where(c => c.Span > 1).OrderBy(c => c.Span))
        {
            var empty = Enumerable.Range(cell.Column, cell.Span).Where(i => grid[i] <= 0.5f).ToList();
            var rest = Width(cell.Properties.Child("tcW"), total > 0 ? total : room) - Enumerable.Range(cell.Column, cell.Span).Sum(i => grid[i]);
            if (empty.Count > 0 && rest > 1)
            {
                empty.ForEach(i => grid[i] = rest / empty.Count);
            }
        }

        var sum = grid.Sum();
        if (grid.All(c => c > 0.5f))
        {
            // Programs other than Word often write a grid that doesn't add up to the width they ask for.
            var isPart = properties.Child("tblW").Attr("type") == "pct";
            if (total > 1 && (isPart || !exact) && Math.Abs(sum - total) > total * 0.02f)
            {
                grid = [.. grid.Select(c => c * total / sum)];
            }

            // Columns that all say the same tiny width were never measured.
            var measured = known || exact;
            return (grid, !exact && !(measured && total > 1) && (!known || grid.All(c => c < 7)));
        }

        // Nothing is known about some columns: share what is left.
        var missing = grid.Count(c => c <= 0.5f);
        if (total > 1 && sum < total)
        {
            return ([.. grid.Select(c => c > 0.5f ? c : (total - sum) / missing)], !exact);
        }

        return exact ? ([.. grid.Select(c => c > 0.5f ? c : Math.Max(20, (room - sum) / missing))], false) : ([.. new float[count]], true);
    }

    private static float Width(XElement? width, float room) => width.Attr("type") switch
    {
        // In fiftieths of a percent, or with a percent sign.
        "pct" => Math.Clamp(width.Attr("w") is { } w && w.EndsWith('%') ? (float.TryParse(w[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var p) ? p : 0) / 100 : WordXml.Whole(width.Attr("w")) / 5000f, 0, 5) * room,
        "auto" or "nil" => 0,
        _ => Math.Max(0, WordXml.Twips(width.Attr("w")) ?? 0),
    };

    private static XElement? StyleOf(WordStyle style, string name) => style.Chain.Select(s => s.Path("tblPr", name)).LastOrDefault(e => e is not null);

    private static SKRect Padding(XElement? margins, SKRect usual)
    {
        float Side(string name, string other, float old) => (margins.Child(name) ?? margins.Child(other)) is { } e ? Math.Max(0, WordXml.Twips(e.Attr("w")) ?? old) : old;
        return margins is null ? usual : new SKRect(Side("left", "start", usual.Left), Side("top", "top", usual.Top), Side("right", "end", usual.Right), Side("bottom", "bottom", usual.Bottom));
    }

    /// <summary>Adds up what table, style, row and cell say about each cell.</summary>
    private void Describe(List<List<RawCell>> cells, XElement? properties, WordStyle style, List<XElement> rows, int count, SKRect padding)
    {
        var look = properties.Child("tblLook");
        var bits = int.TryParse(look.Attr("val"), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex) ? hex : 0x04A0;
        bool Asks(string name, int bit) => look.Attr(name) is { } said ? WordXml.IsOn(said) : (bits & bit) != 0;
        var (firstRow, lastRow, firstColumn, lastColumn) = (Asks("firstRow", 0x20), Asks("lastRow", 0x40), Asks("firstColumn", 0x80), Asks("lastColumn", 0x100));
        var (rowBands, columnBands) = (!Asks("noHBand", 0x200), !Asks("noVBand", 0x400));
        var rowBand = Math.Max(1, WordXml.Whole(StyleOf(style, "tblStyleRowBandSize").Attr("val"), 1));
        var columnBand = Math.Max(1, WordXml.Whole(StyleOf(style, "tblStyleColBandSize").Attr("val"), 1));
        var parts = new Dictionary<string, List<XElement>>();
        foreach (var part in style.Chain.SelectMany(s => s.Children("tblStylePr")))
        {
            if (part.Attr("type") is { } type)
            {
                (parts.TryGetValue(type, out var list) ? list : parts[type] = []).Add(part);
            }
        }

        var whole = new TableLook(style.Run, [.. style.Chain.Select(s => s.Child("pPr")).OfType<XElement>()]);
        var looks = new Dictionary<string, TableLook> { [string.Empty] = whole };
        for (var r = 0; r < cells.Count; r++)
        {
            var exception = rows[r].Child("tblPrEx");
            foreach (var cell in cells[r])
            {
                var (top, bottom) = (r == 0, r + Math.Max(1, cell.Rows) >= cells.Count);
                var (left, right) = (cell.Column == 0, cell.Column + cell.Span >= count);
                var names = Names(r, cell.Column, bottom, left, right);
                var conditions = names.Where(parts.ContainsKey).ToList();

                // Lines: the table's, then the style's parts, then the row's, then the cell's own.
                foreach (var source in style.Chain.Select(s => s.Path("tblPr", "tblBorders")))
                {
                    Lines(cell, source, top, bottom, left, right);
                }

                foreach (var part in conditions.SelectMany(n => parts[n]))
                {
                    var name = part.Attr("type")!;
                    var (partTop, partBottom, partLeft, partRight) = Edges(name, r, cell);
                    Lines(cell, part.Path("tcPr", "tcBorders") ?? part.Path("tblPr", "tblBorders"), partTop, partBottom, partLeft, partRight);
                    Shade(cell, part.Path("tcPr", "shd"));
                }

                Lines(cell, properties.Child("tblBorders"), top, bottom, left, right);
                Lines(cell, exception.Child("tblBorders"), top, bottom, left, right);
                if (cell.Properties.Child("tcBorders") is { } own)
                {
                    Lines(cell, own, true, true, true, true, own: true);
                }

                cell.Shade ??= RunLook.ShadeOf(StyleOf(style, "shd"), _theme) ?? style.Chain.Select(s => s.Path("tcPr", "shd")).LastOrDefault(s => s is not null) switch { { } shade => RunLook.ShadeOf(shade, _theme), _ => null };
                Shade(cell, properties.Child("shd"));
                Shade(cell, cell.Properties.Child("shd"));

                var margins = Padding(exception.Child("tblCellMar"), padding);
                foreach (var part in conditions.SelectMany(n => parts[n]))
                {
                    margins = Padding(part.Path("tcPr", "tcMar"), margins);
                }

                cell.Padding = Padding(cell.Properties.Child("tcMar"), margins);
                var at = cell.Properties.Val("vAlign") ?? conditions.SelectMany(n => parts[n]).Select(p => p.Child("tcPr").Val("vAlign")).LastOrDefault(v => v is not null) ?? style.Chain.Select(s => s.Child("tcPr").Val("vAlign")).LastOrDefault(v => v is not null);
                cell.TextAt = at switch { "center" or "both" => Side.Center, "bottom" => Side.Right, _ => Side.Left };

                var key = string.Join('|', conditions);
                if (!looks.TryGetValue(key, out var text))
                {
                    var run = whole.Run;
                    var paragraph = whole.Paragraph.ToList();
                    foreach (var part in conditions.SelectMany(n => parts[n]))
                    {
                        run = run.With(RunLook.Read(part.Child("rPr"), _theme));
                        if (part.Child("pPr") is { } p)
                        {
                            paragraph.Add(p);
                        }
                    }

                    looks[key] = text = new TableLook(run, paragraph);
                }

                cell.Look = text;
            }
        }

        // From the weakest to the strongest.
        List<string> Names(int row, int column, bool bottom, bool left, bool right)
        {
            var names = new List<string> { "wholeTable" };
            var (isFirst, isLast) = (firstRow && row == 0, lastRow && bottom && row > 0);
            var (isLeft, isRight) = (firstColumn && left, lastColumn && right);
            if (columnBands && !isLeft && !isRight)
            {
                names.Add((column - (firstColumn ? 1 : 0)) / columnBand % 2 == 0 ? "band1Vert" : "band2Vert");
            }

            if (rowBands && !isFirst && !isLast)
            {
                names.Add((row - (firstRow ? 1 : 0)) / rowBand % 2 == 0 ? "band1Horz" : "band2Horz");
            }

            Add(isLeft, "firstCol");
            Add(isRight, "lastCol");
            Add(isFirst, "firstRow");
            Add(isLast, "lastRow");
            Add(isFirst && isRight, "neCell");
            Add(isFirst && isLeft, "nwCell");
            Add(isLast && isRight, "seCell");
            Add(isLast && isLeft, "swCell");
            return names;

            void Add(bool when, string name)
            {
                if (when)
                {
                    names.Add(name);
                }
            }
        }

        // Where the outer lines of a part are: a first row has its own bottom line.
        (bool Top, bool Bottom, bool Left, bool Right) Edges(string name, int row, RawCell cell)
        {
            var (left, right) = (cell.Column == 0, cell.Column + cell.Span >= count);
            var (top, bottom) = (row == 0, row + Math.Max(1, cell.Rows) >= cells.Count);
            return name switch
            {
                "firstRow" or "lastRow" => (true, true, left, right),
                "firstCol" or "lastCol" => (top || (firstRow && row == 1), bottom, true, true),
                "band1Horz" or "band2Horz" => ((row - (firstRow ? 1 : 0)) % rowBand == 0, (row + 1 - (firstRow ? 1 : 0)) % rowBand == 0, left, right),
                "band1Vert" or "band2Vert" => (top, bottom, (cell.Column - (firstColumn ? 1 : 0)) % columnBand == 0, (cell.Column + 1 - (firstColumn ? 1 : 0)) % columnBand == 0),
                "neCell" or "nwCell" or "seCell" or "swCell" => (true, true, true, true),
                _ => (top, bottom, left, right),
            };
        }

        void Shade(RawCell cell, XElement? shade)
        {
            if (shade is not null)
            {
                var color = RunLook.ShadeOf(shade, _theme);

                // "Clear" with no colour leaves what the style says, "auto" takes it away.
                cell.Shade = color ?? (shade.Attr("fill") is null ? cell.Shade : null);
            }
        }

        void Lines(RawCell cell, XElement? borders, bool top, bool bottom, bool left, bool right, bool own = false)
        {
            if (borders is null)
            {
                return;
            }

            Set(0, borders.Child(top ? "top" : "insideH"));
            Set(1, right ? borders.Child("right") ?? borders.Child("end") : borders.Child("insideV"));
            Set(2, borders.Child(bottom ? "bottom" : "insideH"));
            Set(3, left ? borders.Child("left") ?? borders.Child("start") : borders.Child("insideV"));

            void Set(int side, XElement? line)
            {
                if (ParagraphLook.EdgeOf(line, _theme) is { } edge)
                {
                    cell.Edges[side] = edge;
                    cell.Own[side] = own;
                }
            }
        }
    }

    /// <summary>Two cells share the line between them; the stronger one is drawn for both.</summary>
    private static void Resolve(List<List<RawCell>> cells, int count)
    {
        for (var r = 0; r < cells.Count; r++)
        {
            var row = cells[r];
            for (var i = 0; i + 1 < row.Count; i++)
            {
                Share(row[i], 1, row[i + 1], 3);
            }

            if (r + 1 >= cells.Count)
            {
                continue;
            }

            var under = new RawCell?[count];
            foreach (var cell in cells[r + 1])
            {
                for (var c = cell.Column; c < Math.Min(count, cell.Column + cell.Span); c++)
                {
                    under[c] = cell;
                }
            }

            foreach (var cell in row)
            {
                var below = Enumerable.Range(cell.Column, Math.Min(cell.Span, count - cell.Column)).Select(c => under[c]).Distinct().ToList();
                if (below is [{ Continues: true } next] && next.Column == cell.Column)
                {
                    cell.Edges[2] = next.Edges[0] = Edge.None;
                }
                else if (below is [{ } single] && single.Column == cell.Column && single.Span == cell.Span)
                {
                    Share(cell, 2, single, 0);
                }
                else
                {
                    // One line over several cells: each of those draws its own part.
                    var strongest = below.OfType<RawCell>().Where(b => b.Column >= cell.Column && b.Column + b.Span <= cell.Column + cell.Span).ToList();
                    if (strongest.Count == below.Count && strongest.Count > 0)
                    {
                        foreach (var one in strongest)
                        {
                            one.Edges[0] = Stronger(cell.Edges[2], cell.Own[2], one.Edges[0], one.Own[0]);
                        }

                        cell.Edges[2] = Edge.None;
                    }
                }
            }
        }

        static void Share(RawCell a, int sideA, RawCell b, int sideB)
        {
            var edge = Stronger(a.Edges[sideA], a.Own[sideA], b.Edges[sideB], b.Own[sideB]);
            a.Edges[sideA] = b.Edges[sideB] = edge;
        }

        static Edge Stronger(Edge a, bool ownA, Edge b, bool ownB) =>
            ownA != ownB ? ownA ? a : b
            : a.Width != b.Width ? a.Width > b.Width ? a : b
            : a.Color.Red + a.Color.Green + a.Color.Blue <= b.Color.Red + b.Color.Green + b.Color.Blue ? a : b;
    }

    private FlowCell Finish(RawCell cell, List<List<RawCell>> cells, List<float> columns, float usual, int depth)
    {
        // The last of several rows knows the line at the bottom.
        var bottom = cell.Rows > 1 && cells[cell.Row + cell.Rows - 1].FirstOrDefault(c => c.Column == cell.Column) is { } last ? last.Edges[2] : cell.Edges[2];
        var border = new Edges(cell.Edges[0], cell.Edges[1], bottom, cell.Edges[3]);
        if (cell.Continues)
        {
            return new FlowCell([]) { Covered = true, Columns = cell.Span, Border = border, Shade = cell.Shade, Padding = cell.Padding };
        }

        var width = columns.Skip(cell.Column).Take(cell.Span).Sum();
        var (room, behind) = (_room, _behind);
        _room = Math.Max(5, (width > 1 ? width : usual) - cell.Padding.Left - cell.Padding.Right);
        _behind = cell.Shade ?? behind;
        var blocks = Blocks([.. cell.Element.Flat()], cell.Look, depth + 1);
        (_room, _behind) = (room, behind);

        // A cell always ends with a paragraph. After a table in the cell it is only there because it has to be.
        if (blocks.Count > 1 && blocks[^1] is FlowParagraph { Pieces.Count: 0, List: null, Border: null } end && blocks[^2] is FlowTable)
        {
            blocks[^1] = end with { Before = 0, After = 0, Setting = end.Setting with { Rule = LineRule.Exact, Line = 0.1f } };
        }

        return new FlowCell(blocks)
        {
            Columns = cell.Span,
            Rows = cell.Rows,
            Border = border,
            Shade = cell.Shade,
            Padding = cell.Padding,
            TextAt = cell.TextAt,
            Turn = cell.Properties.Val("textDirection") switch { "btLr" => 270, "tbRl" or "tbRlV" or "tbV" => 90, _ => 0 },
        };
    }
}
