using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Layout.Shapes;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Slides;

internal static class TablePainter
{
    /// <summary>The height of each row once its text is in it.</summary>
    public static float[] Heights(SlideTable table)
    {
        var heights = table.Rows.Select(r => Math.Max(0, r.Height)).ToArray();
        for (var pass = 1; pass <= 2; pass++)
        {
            // Cells over several rows come second: they only need what the rows don't have yet.
            for (var r = 0; r < table.Rows.Count; r++)
            {
                var cells = table.Rows[r].Cells;
                for (var c = 0; c < cells.Count && c < table.Columns.Count; c++)
                {
                    var cell = cells[c];
                    if (cell.Covered || cell.Text is not { } text || text.Turn != 0 || (cell.Rows > 1) != (pass == 2))
                    {
                        continue;
                    }

                    var last = Math.Min(table.Rows.Count, r + Math.Max(1, cell.Rows)) - 1;
                    var needed = SlideTextBox.Height(text, Wide(table, c, cell.Columns));
                    heights[last] += Math.Max(0, needed - heights[r..(last + 1)].Sum());
                }
            }
        }

        return heights;
    }

    public static void Draw(DrawnPage page, SlideTable table)
    {
        var heights = Heights(table);
        var tops = new float[heights.Length + 1];
        tops[0] = table.Place.Top;
        for (var r = 0; r < heights.Length; r++)
        {
            tops[r + 1] = tops[r] + heights[r];
        }

        var lefts = new float[table.Columns.Count + 1];
        for (var c = 0; c < table.Columns.Count; c++)
        {
            lefts[c + 1] = lefts[c] + table.Columns[c];
        }

        var cells = new List<(SlideCell Cell, SKRect Area)>();
        for (var r = 0; r < table.Rows.Count; r++)
        {
            for (var c = 0; c < table.Rows[r].Cells.Count && c < table.Columns.Count; c++)
            {
                var cell = table.Rows[r].Cells[c];
                if (cell.Covered)
                {
                    continue;
                }

                var (from, to) = (lefts[c], lefts[Math.Min(table.Columns.Count, c + Math.Max(1, cell.Columns))]);
                if (table.RightToLeft)
                {
                    (from, to) = (lefts[^1] - to, lefts[^1] - from);
                }

                cells.Add((cell, new SKRect(table.Place.Left + from, tops[r], table.Place.Left + to, tops[Math.Min(table.Rows.Count, r + Math.Max(1, cell.Rows))])));
            }
        }

        foreach (var (cell, area) in cells)
        {
            if (cell.Fill is { } fill)
            {
                ShapePainter.Fill(page, area, fill);
            }
        }

        foreach (var (cell, area) in cells)
        {
            var b = cell.Border;
            Line(page, b.Left, area.Left, area.Top, area.Left, area.Bottom);
            Line(page, b.Right, area.Right, area.Top, area.Right, area.Bottom);
            Line(page, b.Top, area.Left, area.Top, area.Right, area.Top);
            Line(page, b.Bottom, area.Left, area.Bottom, area.Right, area.Bottom);
            Line(page, cell.Falling, area.Left, area.Top, area.Right, area.Bottom);
            Line(page, cell.Rising, area.Left, area.Bottom, area.Right, area.Top);
        }

        foreach (var (cell, area) in cells)
        {
            if (cell.Text is { } text)
            {
                SlideTextBox.Draw(page, area, text, 0, new SKPoint(area.MidX, area.MidY));
            }
        }
    }

    private static float Wide(SlideTable table, int from, int count) => table.Columns.Skip(from).Take(Math.Max(1, count)).Sum();

    private static void Line(DrawnPage page, Edge? edge, float x1, float y1, float x2, float y2)
    {
        if (edge is not { Width: > 0 } || edge.Color.Alpha == 0)
        {
            return;
        }

        float[]? dashes = edge.Kind switch
        {
            EdgeKind.Dotted => [edge.Width, edge.Width],
            EdgeKind.Dashed => [edge.Width * 4, edge.Width * 3],
            _ => null,
        };

        // Lines reach over each other a little, so that corners are closed.
        var more = y1 == y2 && dashes is null ? edge.Width / 2 : 0;
        if (edge.Kind == EdgeKind.Double && (x1 == x2 || y1 == y2))
        {
            var (thin, away) = (edge.Width / 3, edge.Width / 3);
            var (ox, oy) = x1 == x2 ? (away, 0f) : (0f, away);
            page.Line(x1 - ox, y1 - oy, x2 - ox, y2 - oy, thin, edge.Color);
            page.Line(x1 + ox, y1 + oy, x2 + ox, y2 + oy, thin, edge.Color);
            return;
        }

        page.Line(x1 - more, y1, x2 + more, y2, edge.Width, edge.Color, dashes);
    }
}
