using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Layout.Shapes;
using ConvertUltimator.Core.Converters.Documents.Old.Art;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Slides.Ppt;

/// <summary>Old files draw a table as a group: a box for each cell and a line for each border.</summary>
internal static class PptTable
{
    private const float Near = 1.5f;
    private const int MostCells = 20_000;

    /// <returns>Null when the parts don't make up a grid; then it is drawn as the group it is.</returns>
    public static SlideTable? Read(ArtShape group, SKRect place, ArtLook look, Func<ArtShape, SlideText?> text)
    {
        var boxes = new List<(ArtShape Shape, SKRect Place)>();
        var lines = new List<(Edge Edge, SKRect Place, bool Rising)>();
        foreach (var part in group.Parts)
        {
            var area = group.PlaceOf(part, place);
            if (part.IsGroup || part.Turn != 0)
            {
                return null;
            }

            if (!ArtForms.IsLine(part.Type))
            {
                boxes.Add((part, area));
            }
            else if (look.Line(part.Settings) is { } pen)
            {
                lines.Add((new Edge(pen.Width, pen.Color, pen.Dashes.Count == 0 ? EdgeKind.Solid : pen.Dashes[0] <= 1 ? EdgeKind.Dotted : EdgeKind.Dashed), area, part.FlipX ^ part.FlipY));
            }
        }

        if (boxes.Count == 0)
        {
            return null;
        }

        var (xs, ys) = (Marks(boxes.SelectMany(b => new[] { b.Place.Left, b.Place.Right })), Marks(boxes.SelectMany(b => new[] { b.Place.Top, b.Place.Bottom })));
        var (columns, rows) = (xs.Count - 1, ys.Count - 1);
        if (columns < 1 || rows < 1 || (long)columns * rows > MostCells)
        {
            return null;
        }

        var cells = new SlideCell?[rows, columns];
        var places = new List<(int Row, int Column)>();
        foreach (var (shape, area) in boxes)
        {
            var (c, c2, r, r2) = (At(xs, area.Left), At(xs, area.Right), At(ys, area.Top), At(ys, area.Bottom));
            if (c2 <= c || r2 <= r)
            {
                return null;
            }

            for (var y = r; y < r2; y++)
            {
                for (var x = c; x < c2; x++)
                {
                    if (cells[y, x] is not null)
                    {
                        return null;
                    }

                    cells[y, x] = new SlideCell { Covered = true };
                }
            }

            var (top, left, right, bottom) = (new SKRect(area.Left, area.Top, area.Right, area.Top), new SKRect(area.Left, area.Top, area.Left, area.Bottom), new SKRect(area.Right, area.Top, area.Right, area.Bottom), new SKRect(area.Left, area.Bottom, area.Right, area.Bottom));
            Edge? falling = null, rising = null;
            foreach (var (edge, across, isRising) in lines)
            {
                if (across.Width > Near && across.Height > Near && Same(across, area))
                {
                    (falling, rising) = isRising ? (falling, edge) : (edge, rising);
                }
            }

            cells[r, c] = new SlideCell
            {
                Text = text(shape),
                Columns = c2 - c,
                Rows = r2 - r,
                Fill = look.Fill(shape.Settings, false),
                Border = new Edges(Along(top), Along(right), Along(bottom), Along(left)),
                Falling = falling,
                Rising = rising,
            };
            places.Add((r, c));
        }

        var list = new List<SlideRow>();
        for (var r = 0; r < rows; r++)
        {
            list.Add(new SlideRow(ys[r + 1] - ys[r], [.. Enumerable.Range(0, columns).Select(c => cells[r, c] ?? new SlideCell())]));
        }

        return new SlideTable(new SKRect(xs[0], ys[0], xs[^1], ys[^1]), [.. Enumerable.Range(0, columns).Select(c => xs[c + 1] - xs[c])], list);

        // The line that covers at least half of this side of a cell.
        Edge Along(SKRect side)
        {
            foreach (var (edge, area, _) in lines)
            {
                if (side.Height == 0 ? area.Height <= Near && Math.Abs(area.Top - side.Top) < Near && Math.Min(area.Right, side.Right) - Math.Max(area.Left, side.Left) > side.Width / 2
                    : area.Width <= Near && Math.Abs(area.Left - side.Left) < Near && Math.Min(area.Bottom, side.Bottom) - Math.Max(area.Top, side.Top) > side.Height / 2)
                {
                    return edge;
                }
            }

            return Edge.None;
        }
    }

    private static bool Same(SKRect a, SKRect b) => Math.Abs(a.Left - b.Left) < Near && Math.Abs(a.Top - b.Top) < Near && Math.Abs(a.Right - b.Right) < Near && Math.Abs(a.Bottom - b.Bottom) < Near;

    private static List<float> Marks(IEnumerable<float> all)
    {
        var marks = new List<float>();
        foreach (var one in all.Order())
        {
            if (marks.Count == 0 || one - marks[^1] > Near)
            {
                marks.Add(one);
            }
        }

        return marks;
    }

    private static int At(List<float> marks, float value)
    {
        var best = 0;
        for (var i = 1; i < marks.Count; i++)
        {
            best = Math.Abs(marks[i] - value) < Math.Abs(marks[best] - value) ? i : best;
        }

        return best;
    }
}
