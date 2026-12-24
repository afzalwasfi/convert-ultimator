using ConvertUltimator.Core.Converters.Documents.Layout;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Sheets;

/// <summary>Where the columns and rows of a sheet are, how far it goes, and what lies in the way of what.</summary>
internal sealed class SheetSizes
{
    /// <summary>Rows without words but with lines or colours below the last words. More than this is somebody's formatting of a whole column.</summary>
    private const int MostEmptyRows = 200;
    private const int MostEmptyColumns = 60;
    public const float Pad = 1.8f;

    private readonly Workbook _book;
    private readonly WorkSheet _sheet;
    private readonly Dictionary<int, List<int>> _merges = [];

    public SheetSizes(Workbook book, WorkSheet sheet, CancellationToken ct)
    {
        _book = book;
        _sheet = sheet;
        var listed = sheet.Rows.Count == 0 ? 0 : sheet.Rows[^1].Index;
        for (var i = 0; i < sheet.Merges.Count; i++)
        {
            var merge = sheet.Merges[i];
            for (var r = merge.Row; r <= Math.Min(merge.LastRow, Math.Max(listed, merge.Row + 5000)); r++)
            {
                if (!_merges.TryGetValue(r, out var list))
                {
                    _merges[r] = list = [];
                }

                list.Add(i);
            }
        }

        Extent(ct);
        Lefts = new double[Columns + 1];
        for (var c = 0; c < Columns; c++)
        {
            Lefts[c + 1] = Lefts[c] + sheet.WidthOf(c);
        }

        Tops = new double[Rows + 1];
        var next = 0;
        for (var r = 0; r < Rows; r++)
        {
            SheetRow? row = null;
            if (next < sheet.Rows.Count && sheet.Rows[next].Index == r)
            {
                row = sheet.Rows[next++];
            }

            if (r % 1000 == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            Tops[r + 1] = Tops[r] + Height(r, row);
        }
    }

    /// <summary>How many rows have to be shown.</summary>
    public int Rows { get; private set; }

    public int Columns { get; private set; }

    public double[] Lefts { get; }

    public double[] Tops { get; }

    public bool IsEmpty => Rows == 0 || Columns == 0;

    public float Width(int column) => column < Columns ? (float)(Lefts[column + 1] - Lefts[column]) : _sheet.WidthOf(column);

    public float Height(int row) => row < Rows ? (float)(Tops[row + 1] - Tops[row]) : _sheet.RowsHidden ? 0 : _sheet.DefaultHeight;

    public float Left(int column) => column <= Columns ? (float)Lefts[column] : (float)Lefts[Columns] + ((column - Columns) * _sheet.DefaultWidth);

    public double Top(int row) => row <= Rows ? Tops[row] : Tops[Rows] + ((row - Rows) * (double)_sheet.DefaultHeight);

    public CellArea? Merge(int row, int column)
    {
        if (_merges.TryGetValue(row, out var list))
        {
            foreach (var i in list)
            {
                if (_sheet.Merges[i].Has(row, column))
                {
                    return _sheet.Merges[i];
                }
            }
        }

        return null;
    }

    public bool HasMerges(int row) => _merges.ContainsKey(row);

    /// <summary>From the top left of the sheet.</summary>
    public SKRect Place(Anchor anchor)
    {
        var left = anchor.Row < 0 ? anchor.X : Left(anchor.Column) + Math.Min(anchor.X, Width(anchor.Column));
        var top = anchor.Row < 0 ? anchor.Y : (float)Top(anchor.Row) + Math.Min(anchor.Y, Height(anchor.Row));
        return anchor.LastRow < 0 ? SKRect.Create(left, top, anchor.Width, anchor.Height)
            : new SKRect(left, top, Math.Max(left, Left(anchor.LastColumn) + Math.Min(anchor.LastX, Width(anchor.LastColumn))), Math.Max(top, (float)Top(anchor.LastRow) + Math.Min(anchor.LastY, Height(anchor.LastRow))));
    }

    /// <summary>Where something can be seen: a level line has no height but still shows. Null for what has no size at all.</summary>
    public static SKRect? Reach(SKRect place) => place is { Width: <= 0, Height: <= 0 } ? null : SKRect.Inflate(place, place.Width <= 0 ? 0.5f : 0, place.Height <= 0 ? 0.5f : 0);

    private void Extent(CancellationToken ct)
    {
        var (rows, columns, shownRows, shownColumns) = (0, 0, 0, 0);
        foreach (var row in _sheet.Rows)
        {
            ct.ThrowIfCancellationRequested();
            if (row.Hidden)
            {
                continue;
            }

            for (var i = row.Cells.Count - 1; i >= 0; i--)
            {
                var cell = row.Cells[i];
                var full = cell.Kind != CellKind.Empty && !(cell.Kind == CellKind.Text && cell.Text.Length == 0);
                if (!full && !_book.StyleAt(cell.Style).Shows)
                {
                    continue;
                }

                shownRows = Math.Max(shownRows, row.Index + 1);
                shownColumns = Math.Max(shownColumns, cell.Column + 1);
                if (full)
                {
                    rows = Math.Max(rows, row.Index + 1);
                    columns = Math.Max(columns, cell.Column + 1);
                    if (i == row.Cells.Count - 1 || columns <= cell.Column + 1)
                    {
                        columns = Math.Max(columns, Spill(row, cell));
                    }

                    break;
                }
            }
        }

        foreach (var merge in _sheet.Merges)
        {
            if (merge.Row < rows && merge.Column < columns)
            {
                shownRows = Math.Max(shownRows, merge.LastRow + 1);
                shownColumns = Math.Max(shownColumns, merge.LastColumn + 1);
            }
        }

        rows = Math.Max(rows, Math.Min(shownRows, rows + MostEmptyRows));
        columns = Math.Max(columns, Math.Min(shownColumns, columns + MostEmptyColumns));
        foreach (var item in _sheet.Items)
        {
            var a = item.Anchor;
            if (a.LastRow >= 0)
            {
                rows = Math.Max(rows, Math.Min(a.LastRow + (a.LastY > 1 ? 1 : 0), WorkSheet.MostRows));
                columns = Math.Max(columns, Math.Min(a.LastColumn + (a.LastX > 1 ? 1 : 0), WorkSheet.MostColumns));
                continue;
            }

            // Counted in cells of the usual size, which is near enough to know how many there are.
            var (row, column) = (Math.Max(0, a.Row), Math.Max(0, a.Column));
            for (var left = a.X + a.Width; left > 1 && column < WorkSheet.MostColumns; column++)
            {
                left -= Math.Max(0.1f, _sheet.WidthOf(column));
            }

            for (var left = a.Y + a.Height; left > 1 && row < WorkSheet.MostRows; row++)
            {
                left -= Math.Max(0.1f, _sheet.Find(row) is { } known ? known.Hidden ? 0 : known.Height ?? _sheet.DefaultHeight : _sheet.DefaultHeight);
            }

            rows = Math.Max(rows, row);
            columns = Math.Max(columns, column);
        }

        (Rows, Columns) = (Math.Min(rows, WorkSheet.MostRows), Math.Min(columns, WorkSheet.MostColumns));
    }

    /// <summary>Long words run over the empty cells behind them, which then belong to what is printed.</summary>
    private int Spill(SheetRow row, in SheetCell cell)
    {
        var style = _book.StyleAt(cell.Style);
        if (cell.Kind != CellKind.Text || style.Wrap || style.Turn != 0 || style.Stacked || style.Shrink || style.Across is not (Across.General or Across.Left) || cell.Text.Length < 4
            || Merge(row.Index, cell.Column) is not null)
        {
            return 0;
        }

        // A guess first, as most words fit.
        var room = _sheet.WidthOf(cell.Column);
        if (room == 0 || cell.Text.Length * style.Font.Size < room)
        {
            return 0;
        }

        var wide = Math.Min(CellWords.Width(cell.Text, style.Font) + (2 * Pad), 1500);
        var column = cell.Column + 1;
        for (; room + 2 < wide && column < WorkSheet.MostColumns; column++)
        {
            room += Math.Max(0.1f, _sheet.WidthOf(column));
        }

        return column;
    }

    private float Height(int index, SheetRow? row)
    {
        if (row is null)
        {
            return _sheet.RowsHidden ? 0 : _sheet.DefaultHeight;
        }

        if (row.Hidden)
        {
            return 0;
        }

        if (row.Height is { } given)
        {
            return given;
        }

        var height = _sheet.DefaultHeight;
        if (_sheet.FixedHeight)
        {
            return height;
        }

        var merged = HasMerges(index);
        var usual = _book.Styles[0].Font;
        var scale = Math.Clamp(_sheet.DefaultHeight / CellWords.LineHeight(usual), 0.5f, 1);
        foreach (var cell in row.Cells)
        {
            if (cell.Kind == CellKind.Empty)
            {
                continue;
            }

            var style = _book.StyleAt(cell.Style);
            var line = CellWords.LineHeight(cell.Rich is { } rich && rich.Parts.Max(p => p.Look?.Size ?? 0) is var most && most > style.Font.Size ? style.Font with { Size = most } : style.Font);

            // The usual height belongs to the usual font, also when that one isn't on this computer.
            line = style.Font.Font == usual.Font ? line * scale : line;
            height = Math.Max(height, line);
            if (cell.Kind != CellKind.Text || (merged && Merge(index, cell.Column) is not null))
            {
                continue;
            }

            if (style.Turn != 0)
            {
                var wide = CellWords.Width(cell.Text, style.Font);
                var angle = Math.Abs(style.Turn) * MathF.PI / 180;
                height = Math.Max(height, (wide * MathF.Sin(angle)) + (line * MathF.Cos(angle)) + 4);
            }
            else if (style.Stacked)
            {
                height = Math.Max(height, cell.Text.Length * line);
            }
            else if (style.Wrap || style.Across is Across.Justify or Across.Distributed)
            {
                var room = Width(cell.Column) - (2 * Pad) - (style.Indent * CellPainter.Indent);
                if (cell.Text.Contains('\n') || cell.Text.Length * style.Font.Size > room)
                {
                    height = Math.Max(height, CellWords.Lines(cell.Text, style.Font, Math.Max(1, room)).Count * line);
                }
            }
        }

        return Math.Min(height, 409.5f);
    }
}
