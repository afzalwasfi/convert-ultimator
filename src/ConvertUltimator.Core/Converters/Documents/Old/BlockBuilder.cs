using ConvertUltimator.Core.Converters.Documents.Layout;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Old;

/// <summary>
/// Puts paragraphs into cells, cells into rows and rows into tables. Old Word files and RTF only have a stream of paragraphs with marks
/// where cells and rows end, and each row says for itself where its cells are.
/// </summary>
/// <param name="larger">Of the room after one paragraph and before the next only the larger counts, as Word has done since 2000 unless a file says otherwise.</param>
internal sealed class BlockBuilder(bool larger = false)
{
    private const int MostNested = 20;

    /// <summary>Cell edges closer than this (in twips) are the same column.</summary>
    private const int Same = 25;

    private readonly Stack<Level> _levels = new([new Level()]);

    /// <summary>Paragraphs of a frame wait here for the text they stand beside.</summary>
    private readonly List<FlowBlock> _framed = [];

    private readonly List<FloatPiece> _anchored = [];
    private FrameState? _frame;
    private bool _afterAuto;

    public int Depth => _levels.Count - 1;

    public bool IsEmpty => _levels.All(l => l.Blocks.Count == 0 && l.Rows.Count == 0 && l.Cells.Count == 0);

    public void Paragraph(FlowParagraph paragraph, ParagraphState state)
    {
        Enter(state.Depth);
        if (_frame is not null && state.Frame != _frame)
        {
            EndFrame();
        }

        if (state.AutoBefore)
        {
            // Web pages have one gap between paragraphs, not two.
            paragraph = paragraph with { Before = _afterAuto || _levels.Peek().Blocks.Count == 0 || paragraph.List is not null ? 0 : 14 };
        }

        if (state.AutoAfter)
        {
            paragraph = paragraph with { After = paragraph.List is null ? 14 : 0 };
        }

        _afterAuto = state.AutoAfter && paragraph.List is null;
        if (state.Frame is { Placed: true } or { DropLines: > 0 } && state.Depth == 0)
        {
            _frame = state.Frame;
            _framed.Add(paragraph);
            return;
        }

        Add(paragraph);
    }

    public void EndCell(int depth)
    {
        if (depth < 1)
        {
            // A damaged table: its text goes on as paragraphs.
            return;
        }

        Enter(depth);
        var level = _levels.Peek();
        level.Cells.Add(level.Blocks);
        level.Blocks = [];
        _afterAuto = false;
    }

    public void EndRow(int depth, RowState state)
    {
        if (depth < 1)
        {
            return;
        }

        Enter(depth);
        var level = _levels.Peek();
        if (level.Blocks.Count > 0)
        {
            level.Cells.Add(level.Blocks);
            level.Blocks = [];
        }

        if (level.Cells.Count > 0)
        {
            if (level.Rows.Count > 0 && (level.Rows[^1].State.RightToLeft != state.RightToLeft || level.Rows[^1].State.Frame != state.Frame))
            {
                // Two tables without anything between them.
                var rows = level.Rows;
                level.Rows = [];
                var outer = _levels.Pop();
                Add(Table(rows));
                _levels.Push(outer);
            }

            level.Rows.Add((state, level.Cells));
            level.Cells = [];
        }
    }

    public List<FlowBlock> Finish()
    {
        Enter(0);
        EndFrame();
        var blocks = _levels.Peek().Blocks;
        _levels.Peek().Blocks = [];
        _afterAuto = false;
        return blocks;
    }

    private void Enter(int depth)
    {
        depth = Math.Clamp(depth, 0, MostNested);
        if (depth > 0 && _levels.Count == 1)
        {
            EndFrame();
        }

        while (Depth < depth)
        {
            _levels.Push(new Level());
        }

        while (Depth > depth)
        {
            var level = _levels.Pop();
            if (level.Rows.Count > 0)
            {
                Add(Table(level.Rows));
            }

            // Cells without the end of their row: keep the text at least.
            foreach (var block in level.Cells.SelectMany(c => c).Concat(level.Blocks))
            {
                Add(block);
            }
        }
    }

    private void Add(FlowBlock block)
    {
        var blocks = _levels.Peek().Blocks;
        if (larger && block is FlowParagraph { Before: > 0 } next && blocks is [.., FlowParagraph { After: > 0 } last] && !((last.Snug || next.Snug) && last.Style == next.Style))
        {
            block = next with { Before = Math.Max(0, next.Before - last.After) };
        }

        blocks.Add(block);
    }

    private void EndFrame()
    {
        if (_frame is not { } frame || _framed.Count == 0)
        {
            _frame = null;
            return;
        }

        var blocks = _framed.ToArray();
        _framed.Clear();
        _frame = null;
        var width = frame.Width / 20f;
        if (width <= 0)
        {
            width = blocks.OfType<FlowParagraph>().Select(p => new SetText([.. p.Pieces.Where(x => x is TextPiece or TabPiece or LinePiece)], p.Setting, p.End).Widths().Most + p.Setting.Left + p.Setting.Right).DefaultIfEmpty(100).Max();
            width = Math.Clamp(width + 0.5f, 5, 460);
        }

        var (x, across) = FrameState.Across(frame.X);
        var (y, down) = FrameState.Down(frame.Y);
        var piece = new FloatPiece(width, Math.Abs(frame.Height) / 20f)
        {
            AcrossFrom = frame.AcrossFrom,
            DownFrom = frame.DropLines > 0 || frame.Y == 0 ? Reference.Paragraph : frame.DownFrom,
            X = x,
            Y = y,
            Across = across,
            Down = frame.Y == 0 ? null : down,
            Wrap = frame.NoWrap ? Wrap.Above : Wrap.Around,
            Away = new SKRect(frame.AwayX / 20f, frame.AwayY / 20f, frame.AwayX / 20f, frame.AwayY / 20f),
            Padding = default,
            Grows = frame.Height >= 0,
            Blocks = blocks,
        };
        _anchored.Add(piece);
    }

    /// <summary>Boxes that belong to the next paragraph.</summary>
    public IReadOnlyList<Piece> TakeAnchored(FrameState? next)
    {
        if (_frame is not null && next != _frame)
        {
            EndFrame();
        }

        if (_anchored.Count == 0 || next is not null)
        {
            return [];
        }

        FloatPiece[] pieces = [.. _anchored];
        _anchored.Clear();
        return pieces;
    }

    private static FlowTable Table(List<(RowState State, List<List<FlowBlock>> Cells)> rows)
    {
        // Every edge that any row has makes a column.
        var edges = new SortedSet<int>();
        var shapes = new List<List<(int From, int To, CellState State, List<FlowBlock> Blocks)>>(rows.Count);
        foreach (var (state, cells) in rows)
        {
            var shape = Shape(state, cells);
            shapes.Add(shape);
            foreach (var cell in shape)
            {
                edges.Add(cell.From);
                edges.Add(cell.To);
            }
        }

        var grid = new List<int>();
        foreach (var edge in edges)
        {
            if (grid.Count == 0 || edge - grid[^1] > Same)
            {
                grid.Add(edge);
            }
        }

        int Column(int edge)
        {
            var at = grid.BinarySearch(edge);
            return at >= 0 ? at : Math.Max(0, ~at - 1);
        }

        var placed = shapes.Select(s => s.Select(c => (From: Column(c.From), To: Math.Max(Column(c.From) + 1, Column(c.To)), c.State, c.Blocks)).ToList()).ToList();
        var starts = new Dictionary<int, (int From, int To, CellState State, List<FlowBlock> Blocks)>[rows.Count];
        for (var r = 0; r < rows.Count; r++)
        {
            starts[r] = [];
            foreach (var cell in placed[r])
            {
                starts[r].TryAdd(cell.From, cell);
            }
        }

        var result = new List<FlowRow>(rows.Count);
        var isHeader = true;
        for (var r = 0; r < rows.Count; r++)
        {
            var state = rows[r].State;
            var cells = new List<FlowCell>(placed[r].Count);
            var at = placed[r].Count > 0 ? placed[r][0].From : 0;
            var skip = at;
            foreach (var cell in placed[r])
            {
                var span = Math.Max(1, cell.To - Math.Max(at, cell.From));
                at = Math.Max(at, cell.From) + span;
                if (cell.State.Down == Merge.More && r > 0 && starts[r - 1].TryGetValue(cell.From, out var above) && above.State.Down != Merge.None)
                {
                    cells.Add(new FlowCell([]) { Columns = span, Covered = true });
                    continue;
                }

                var down = 1;
                if (cell.State.Down != Merge.None)
                {
                    while (r + down < rows.Count && starts[r + down].TryGetValue(cell.From, out var below) && below.State.Down == Merge.More)
                    {
                        down++;
                    }
                }

                cells.Add(new FlowCell(cell.Blocks)
                {
                    Columns = span,
                    Rows = down,
                    Border = new Edges(
                        Around(cell.State.Top, r == 0 ? state.Top : state.Across, r == 0 ? null : Beside(starts[r - 1].Values, cell.From, cell.To)?.State.Bottom),
                        Around(cell.State.Right, cell.To >= placed[r][^1].To ? state.Right : state.Down, Next(placed[r], cell.To)?.State.Left),
                        Around(Last(starts, r, down, cell.From, cell.State).Bottom, r + down >= rows.Count ? rows[^1].State.Bottom : state.Across, r + down >= rows.Count ? null : Beside(starts[r + down].Values, cell.From, cell.To)?.State.Top),
                        Around(cell.State.Left, cell.From <= placed[r][0].From ? state.Start : state.Down, Before(placed[r], cell.From)?.State.Right)),
                    Shade = cell.State.Shade,
                    TextAt = cell.State.TextAt,
                    Turn = cell.State.Turn,
                    Padding = new SKRect(
                        (cell.State.Padding[0] ?? state.Padding[0] ?? state.Gap) / 20f,
                        (cell.State.Padding[1] ?? state.Padding[1] ?? 0) / 20f,
                        (cell.State.Padding[2] ?? state.Padding[2] ?? state.Gap) / 20f,
                        (cell.State.Padding[3] ?? state.Padding[3] ?? 0) / 20f),
                });
            }

            isHeader &= state.Header;
            result.Add(new FlowRow(cells) { Height = Math.Abs(state.Height) / 20f, Exact = state.Height < 0, Header = isHeader, KeepTogether = state.KeepTogether, Skip = skip });
        }

        var first = rows[0].State;
        List<float> columns = [.. Enumerable.Range(0, Math.Max(1, grid.Count - 1)).Select(i => grid.Count > 1 ? (grid[i + 1] - grid[i]) / 20f : 100)];
        FloatPiece? place = null;
        if (first.Frame is { Placed: true } frame)
        {
            var (x, across) = FrameState.Across(frame.X);
            var (y, down) = FrameState.Down(frame.Y);
            place = new FloatPiece(columns.Sum(), 0)
            {
                AcrossFrom = frame.AcrossFrom,
                DownFrom = frame.Y == 0 ? Reference.Paragraph : frame.DownFrom,
                X = x,
                Y = y,
                Across = across,
                Down = frame.Y == 0 ? null : down,
                Wrap = Wrap.Around,
                Away = new SKRect(frame.AwayX / 20f, frame.AwayY / 20f, frame.AwayX / 20f, frame.AwayY / 20f),
            };
        }

        return new FlowTable(columns, result) { Indent = grid.Count > 0 && first.Side == Side.Left ? grid[0] / 20f : 0, Side = first.Side, RightToLeft = first.RightToLeft, Float = place };
    }

    /// <summary>The cells of a row that stand for themselves, with where they begin and end.</summary>
    private static List<(int From, int To, CellState State, List<FlowBlock> Blocks)> Shape(RowState row, List<List<FlowBlock>> texts)
    {
        var result = new List<(int From, int To, CellState State, List<FlowBlock> Blocks)>();
        var from = row.Left;
        var count = Math.Max(texts.Count, row.Cells.Count);
        for (var i = 0; i < count; i++)
        {
            var state = i < row.Cells.Count ? row.Cells[i] : new CellState { End = from + 1440 };
            var text = i < texts.Count ? texts[i] : [];
            var to = Math.Max(from + 1, state.End);
            if (state.Across == Merge.More && result.Count > 0)
            {
                // The first cell of the group stretches over it. Its far border is the one of the last.
                var last = result[^1];
                var wide = last.State.Copy();
                wide.Right = state.Right ?? wide.Right;
                last.Blocks.AddRange(text.Where(b => b is not FlowParagraph { Pieces.Count: 0 }));
                result[^1] = (last.From, to, wide, last.Blocks);
            }
            else
            {
                result.Add((from, to, state, text));
            }

            from = to;
        }

        return result;
    }

    private static Edge Around(Edge? own, Edge? table, Edge? neighbour)
    {
        // No line is what a cell says when it leaves the choice to others.
        var mine = own ?? table ?? Edge.None;
        return neighbour is { } other && other.Width > mine.Width ? other : mine;
    }

    private static CellState Last(Dictionary<int, (int From, int To, CellState State, List<FlowBlock> Blocks)>[] starts, int row, int rows, int column, CellState own) =>
        rows > 1 && starts[row + rows - 1].TryGetValue(column, out var last) ? last.State : own;

    private static (int From, int To, CellState State, List<FlowBlock> Blocks)? Beside(IEnumerable<(int From, int To, CellState State, List<FlowBlock> Blocks)> cells, int from, int to)
    {
        foreach (var cell in cells)
        {
            if (cell.From <= from && cell.To >= to)
            {
                return cell;
            }
        }

        return null;
    }

    private static (int From, int To, CellState State, List<FlowBlock> Blocks)? Next(List<(int From, int To, CellState State, List<FlowBlock> Blocks)> cells, int at)
    {
        foreach (var cell in cells)
        {
            if (cell.From == at)
            {
                return cell;
            }
        }

        return null;
    }

    private static (int From, int To, CellState State, List<FlowBlock> Blocks)? Before(List<(int From, int To, CellState State, List<FlowBlock> Blocks)> cells, int at)
    {
        foreach (var cell in cells)
        {
            if (cell.To == at)
            {
                return cell;
            }
        }

        return null;
    }

    private sealed class Level
    {
        /// <summary>What is in the cell so far, or in the whole text for the lowest level.</summary>
        public List<FlowBlock> Blocks { get; set; } = [];

        public List<List<FlowBlock>> Cells { get; set; } = [];

        public List<(RowState State, List<List<FlowBlock>> Cells)> Rows { get; set; } = [];
    }
}
