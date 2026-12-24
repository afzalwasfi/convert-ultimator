using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Layout;

/// <summary>A table with its columns fitted and its rows measured.</summary>
internal sealed class TablePlan
{
    private const float LeastColumn = 6;
    private const float Tiny = 0.01f;

    private readonly FlowTable _table;
    private readonly float[] _left;
    private readonly List<Spot> _spots = [];
    private readonly ILookup<int, Spot> _byRow;

    public TablePlan(FlowStrips strips, FlowTable table, float width, int depth)
    {
        _table = table;
        var count = Count(table);
        var columns = Fit(strips, table, count, width);
        _left = new float[count + 1];
        for (var i = 0; i < count; i++)
        {
            _left[i + 1] = _left[i] + columns[i];
        }

        Width = _left[count];
        X = table.Side switch
        {
            Side.Center => (width - Width) / 2,
            Side.Right => width - Width - table.Indent,
            _ => table.RightToLeft ? width - Width - table.Indent : table.Indent,
        };

        Heights = new float[table.Rows.Count];
        for (var r = 0; r < table.Rows.Count; r++)
        {
            var column = table.Rows[r].Skip;
            foreach (var cell in table.Rows[r].Cells)
            {
                var span = Math.Clamp(cell.Columns, 1, Math.Max(1, count - column));
                if (column < count && !cell.Covered)
                {
                    var rows = Math.Clamp(cell.Rows, 1, table.Rows.Count - r);
                    var room = _left[column + span] - _left[column] - cell.Padding.Left - cell.Padding.Right;
                    var sideways = cell.Turn % 180 != 0;
                    var laid = strips.Lay(cell.Blocks, Math.Max(4, sideways ? Math.Max(60, table.Rows[r].Height) : room), depth + 1);
                    _spots.Add(new Spot(cell, r, rows, column, span, laid, sideways));
                }

                column += span;
            }
        }

        _byRow = _spots.ToLookup(s => s.Row);
        foreach (var spot in _spots.Where(s => s.Rows == 1))
        {
            Heights[spot.Row] = Math.Max(Heights[spot.Row], spot.Needs);
        }

        for (var r = 0; r < Heights.Length; r++)
        {
            Heights[r] = table.Rows[r].Exact && table.Rows[r].Height > 0 ? table.Rows[r].Height : Math.Max(Heights[r], Math.Max(1, table.Rows[r].Height));
        }

        foreach (var spot in _spots.Where(s => s.Rows > 1))
        {
            var missing = spot.Needs - Heights.AsSpan(spot.Row, spot.Rows).ToArray().Sum();
            if (missing > 0)
            {
                Heights[spot.Row + spot.Rows - 1] += missing;
            }
        }

        Headers = table.Rows.TakeWhile(r => r.Header).Count();
        if (Headers == table.Rows.Count)
        {
            Headers = 0;
        }
    }

    public float X { get; }

    public float Width { get; }

    public float[] Heights { get; }

    /// <summary>How many rows are repeated on every page.</summary>
    public int Headers { get; }

    public IReadOnlyList<NotePiece> Notes(int row) => [.. _byRow[row].SelectMany(s => s.Strips).SelectMany(s => s.Notes ?? [])];

    /// <summary>Each row for itself, or together where cells reach over several rows.</summary>
    public IEnumerable<Strip> Strips()
    {
        for (var r = 0; r < Heights.Length;)
        {
            var end = r + 1;
            for (var i = r; i < end; i++)
            {
                end = Math.Max(end, _byRow[i].Select(s => s.Row + s.Rows).DefaultIfEmpty(end).Max());
            }

            var (from, to) = (r, Math.Min(end, Heights.Length));
            yield return new Strip(
                Heights[from..to].Sum(),
                (page, x, y) => Draw(page, x, y, [.. Enumerable.Range(from, to - from).Select(i => new RowPart(i, Heights[i], true, true))], new Dictionary<object, int>()),
                Notes: Enumerable.Range(from, to - from).SelectMany(Notes).ToList() is { Count: > 0 } notes ? notes : null);
            r = to;
        }
    }

    /// <summary>How much of a row that is cut in two fits into this height, or 0 when it is better moved as a whole.</summary>
    public float Cut(int row, float height, Dictionary<object, int> poured)
    {
        if (_table.Rows[row].Exact || _table.Rows[row].KeepTogether)
        {
            return 0;
        }

        // Every cell has to get something into the first part, or nothing is won.
        foreach (var spot in Reaching(row))
        {
            var from = poured.GetValueOrDefault(spot);
            var left = spot.Strips.Skip(from).SkipWhile(s => s.Room).FirstOrDefault();
            if (left is not null && left.Height + spot.Cell.Padding.Top > height)
            {
                return 0;
            }
        }

        return height;
    }

    /// <summary>What a cut row still needs on the next page.</summary>
    public float Rest(int row, Dictionary<object, int> poured) =>
        Reaching(row).Where(s => s.Row + s.Rows - 1 == row).Select(s =>
        {
            var rest = s.Strips.Skip(poured.GetValueOrDefault(s)).SkipWhile(x => x.Room).Sum(x => x.Height);
            return rest <= 0 ? 0 : rest + s.Cell.Padding.Top + s.Cell.Padding.Bottom;
        }).DefaultIfEmpty(0).Max();

    private IEnumerable<Spot> Reaching(int row) => _spots.Where(s => s.Row <= row && s.Row + s.Rows > row);

    /// <summary>Draws the rows that are on one page.</summary>
    /// <param name="poured">How much of each cell is already on earlier pages.</param>
    public void Draw(DrawnPage page, float x, float y, IReadOnlyList<RowPart> rows, Dictionary<object, int> poured)
    {
        x += X;
        var tops = new Dictionary<int, float>();
        var at = y;
        foreach (var part in rows)
        {
            tops[part.Row] = at;
            at += part.Height;
        }

        var parts = rows.ToDictionary(r => r.Row);
        var spots = rows.SelectMany(p => _byRow[p.Row]).Concat(rows.Count > 0 ? _spots.Where(s => s.Row < rows[0].Row && s.Row + s.Rows > rows[0].Row) : []).Distinct().ToList();
        var areas = new List<(Spot Spot, SKRect Area)>();
        foreach (var spot in spots)
        {
            var mine = Enumerable.Range(spot.Row, spot.Rows).Where(parts.ContainsKey).ToList();
            if (mine.Count == 0)
            {
                continue;
            }

            var (left, right) = _table.RightToLeft ? (Width - _left[spot.Column + spot.Span], Width - _left[spot.Column]) : (_left[spot.Column], _left[spot.Column + spot.Span]);
            areas.Add((spot, new SKRect(x + left, tops[mine[0]], x + right, tops[mine[^1]] + parts[mine[^1]].Height)));
        }

        foreach (var (spot, area) in areas)
        {
            if (spot.Cell.Shade is { } shade)
            {
                page.Fill(area, shade);
            }
        }

        foreach (var (spot, area) in areas)
        {
            Pour(page, spot, area, poured);
        }

        // Lines last, so that no colour covers them.
        var drawn = new HashSet<(int, int, int, int)>();
        foreach (var (spot, area) in areas)
        {
            // Neighbours share a line. Drawn twice it would look heavier than the others.
            var border = spot.Cell.Border;
            ParagraphFrame.Box(page, area, new Edges(
                Once(border.Top, area.Left, area.Top, area.Right, area.Top),
                Once(border.Right, area.Right, area.Top, area.Right, area.Bottom),
                Once(border.Bottom, area.Left, area.Bottom, area.Right, area.Bottom),
                Once(border.Left, area.Left, area.Top, area.Left, area.Bottom)));
        }

        Edge Once(Edge edge, float x1, float y1, float x2, float y2) => edge.Width > 0 && drawn.Add((Near(x1), Near(y1), Near(x2), Near(y2))) ? edge : Edge.None;

        static int Near(float at) => (int)MathF.Round(at * 8);
    }

    private void Pour(DrawnPage page, Spot spot, SKRect area, Dictionary<object, int> poured)
    {
        var pad = spot.Cell.Padding;
        var inside = new SKRect(area.Left + pad.Left, area.Top + pad.Top, area.Right - pad.Right, area.Bottom - pad.Bottom);
        if (spot.Sideways)
        {
            var clockwise = ((spot.Cell.Turn % 360) + 360) % 360 < 180;
            page.Save(clockwise ? new SKMatrix(0, -1, inside.Right, 1, 0, inside.Top, 0, 0, 1) : new SKMatrix(0, 1, inside.Left, -1, 0, inside.Bottom, 0, 0, 1));
            var free = Math.Max(0, inside.Width - Strip.Total(spot.Strips));
            Strip.DrawAll(spot.Strips, page, 0, Shift(spot.Cell.TextAt, free));
            page.Restore();
            return;
        }

        var from = poured.GetValueOrDefault(spot);
        while (from > 0 && from < spot.Strips.Count && spot.Strips[from].Room)
        {
            from++;
        }

        var to = from;
        var used = 0f;
        var exact = _table.Rows[spot.Row].Exact;
        while (to < spot.Strips.Count && (exact || used + spot.Strips[to].Height <= inside.Height + 0.5f || spot.Strips[to].Room))
        {
            used += spot.Strips[to++].Height;
        }

        // A line higher than a whole page would never fit.
        if (to == from && to < spot.Strips.Count && from == poured.GetValueOrDefault(spot, -1))
        {
            used += spot.Strips[to++].Height;
        }

        poured[spot] = to;
        if (exact)
        {
            page.Clip(area);
        }

        var whole = from == 0 && to == spot.Strips.Count;
        Strip.DrawAll(spot.Strips.Skip(from).Take(to - from), page, inside.Left, inside.Top + (whole ? Shift(spot.Cell.TextAt, Math.Max(0, inside.Height - used)) : 0));
        if (exact)
        {
            page.Restore();
        }
    }

    private static float Shift(Side at, float free) => at switch
    {
        Side.Center => free / 2,
        Side.Right => free,
        _ => 0,
    };

    private static int Count(FlowTable table) =>
        Math.Clamp(Math.Max(table.Columns.Count, table.Rows.Select(r => r.Skip + r.Cells.Sum(c => Math.Max(1, c.Columns))).DefaultIfEmpty(1).Max()), 1, 2000);

    /// <summary>The widths the columns come to in this much room.</summary>
    public static float[] Widths(FlowStrips strips, FlowTable table, float room) => Fit(strips, table, Count(table), room);

    private static float[] Fit(FlowStrips strips, FlowTable table, int count, float room)
    {
        var columns = new float[count];
        for (var i = 0; i < Math.Min(count, table.Columns.Count); i++)
        {
            columns[i] = Math.Max(0, table.Columns[i]);
        }

        var given = columns.Sum() > 1 && columns.All(c => c > 0);
        if (given && !table.Fit)
        {
            return columns;
        }

        var least = new float[count];
        var most = new float[count];
        var wide = new List<(int Column, int Span, float Least, float Most)>();
        foreach (var row in table.Rows.Take(3000))
        {
            var column = row.Skip;
            foreach (var cell in row.Cells)
            {
                var span = Math.Max(1, cell.Columns);
                if (column + span <= count && !cell.Covered && cell.Turn % 180 == 0)
                {
                    var (a, b) = Widths(strips, cell);
                    if (span == 1)
                    {
                        least[column] = Math.Max(least[column], a);
                        most[column] = Math.Max(most[column], b);
                    }
                    else
                    {
                        wide.Add((column, span, a, b));
                    }
                }

                column += span;
            }
        }

        foreach (var (column, span, a, b) in wide)
        {
            Widen(least, column, span, a);
            Widen(most, column, span, b);
        }

        for (var i = 0; i < count; i++)
        {
            least[i] = Math.Max(LeastColumn, least[i]);
            most[i] = Math.Max(least[i], most[i]);
        }

        if (given)
        {
            // The widths in the file are what Word came to; only a word that doesn't fit changes them.
            var total = columns.Sum();
            var short_ = columns.Zip(least, (c, l) => Math.Max(0, l - c)).Sum();
            if (short_ <= Tiny)
            {
                return columns;
            }

            var spare = columns.Zip(least, (c, l) => Math.Max(0, c - l)).Sum();
            var give = spare <= 0 ? 0 : Math.Min(1, Math.Max(0, short_ - Math.Max(0, room - total)) / spare);
            return [.. columns.Zip(least, (c, l) => c < l ? l : c - ((c - l) * give))];
        }

        var (sumLeast, sumMost) = (least.Sum(), most.Sum());
        if (sumMost <= room)
        {
            return most;
        }

        if (sumLeast >= room)
        {
            // Too many columns: everyone gives in the same measure.
            return [.. least.Select(l => l * room / sumLeast)];
        }

        var part = (room - sumLeast) / (sumMost - sumLeast);
        return [.. least.Zip(most, (l, m) => l + ((m - l) * part))];
    }

    private static void Widen(float[] widths, int column, int span, float needed)
    {
        var missing = needed - widths.AsSpan(column, span).ToArray().Sum();
        for (var i = 0; missing > 0 && i < span; i++)
        {
            widths[column + i] += missing / span;
        }
    }

    private static (float Least, float Most) Widths(FlowStrips strips, FlowCell cell)
    {
        float least = 0, most = 0;
        foreach (var block in cell.Blocks)
        {
            var (a, b) = block switch
            {
                FlowParagraph paragraph => strips.Prepare(paragraph, 500).Widths(),
                FlowTable { Columns.Count: > 0 } inner => (inner.Columns.Sum(), inner.Columns.Sum()),
                _ => (0, 0),
            };
            least = Math.Max(least, a);
            most = Math.Max(most, b);
        }

        return (least + cell.Padding.Left + cell.Padding.Right, most + cell.Padding.Left + cell.Padding.Right);
    }

    /// <param name="First">Whether this is the start of the row, and not the rest of one that was cut.</param>
    internal readonly record struct RowPart(int Row, float Height, bool First, bool Last);

    private sealed record Spot(FlowCell Cell, int Row, int Rows, int Column, int Span, List<Strip> Strips, bool Sideways)
    {
        public float Needs { get; } = Sideways ? 0 : Strip.Total(Strips) + Cell.Padding.Top + Cell.Padding.Bottom;

        // Each cell is itself, even when two have the same contents.
        public bool Equals(Spot? other) => ReferenceEquals(this, other);

        public override int GetHashCode() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this);
    }
}
