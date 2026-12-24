namespace ConvertUltimator.Core.Converters.Documents.Pdf;

/// <summary>Finds tables: from their printed lines, and from text that stands in clear columns.</summary>
internal static class TableFinder
{
    private const double Snap = 2.5;
    private const int MaxRules = 1500;
    private const int MaxCells = 20_000;

    private sealed class Side(double at)
    {
        public double At { get; set; } = at;

        public List<(double From, double To)> Parts { get; } = [];

        public double From => Parts.Min(p => p.From);

        public double To => Parts.Max(p => p.To);

        public bool Covers(double from, double to)
        {
            var (a, b) = (from + (0.2 * (to - from)), to - (0.2 * (to - from)));
            return Parts.Exists(p => p.From <= a && p.To >= b);
        }
    }

    /// <summary>Tables with printed lines. Their letters are taken out of <paramref name="glyphs"/>.</summary>
    /// <param name="used">The lines that belong to a table.</param>
    public static List<Table> Ruled(RawPage page, List<Rule> horizontal, List<Rule> vertical, List<Glyph> glyphs, List<Box> used)
    {
        var tables = new List<Table>();
        if (horizontal.Count < 2 || vertical.Count == 0 || horizontal.Count > MaxRules || vertical.Count > MaxRules)
        {
            return tables;
        }

        var rows = Merge(horizontal);
        var columns = Merge(vertical);
        foreach (var (hs, vs) in Groups(rows, columns))
        {
            var ys = Positions(hs.Select(h => h.At), vs.Select(v => (v.From, v.To)));
            var xs = Positions(vs.Select(v => v.At), hs.Select(h => (h.From, h.To)));
            if (xs.Count < 3 || ys.Count < 2 || (long)xs.Count * ys.Count > MaxCells)
            {
                continue;
            }

            var box = new Box(xs[0], ys[0], xs[^1], ys[^1]);
            var inside = glyphs.Where(g => box.Contains(g.Center, g.Baseline - (0.3 * g.Size))).ToList();
            if (Fill(page, xs, ys, hs, vs, inside, box) is not { } table)
            {
                continue;
            }

            tables.Add(table);
            used.Add(box.Grow(Snap));
            var taken = inside.ToHashSet();
            glyphs.RemoveAll(taken.Contains);
        }

        return tables;
    }

    /// <summary>Lines at nearly the same place are one line; borders are often drawn cell by cell, or double.</summary>
    private static List<Side> Merge(List<Rule> rules)
    {
        var sides = new List<Side>();
        foreach (var rule in rules.OrderBy(r => r.At))
        {
            if (sides.Count == 0 || rule.At - sides[^1].At > Snap)
            {
                sides.Add(new Side(rule.At));
            }

            sides[^1].Parts.Add((rule.From, rule.To));
        }

        foreach (var side in sides)
        {
            var parts = side.Parts.OrderBy(p => p.From).ToList();
            side.Parts.Clear();
            foreach (var part in parts)
            {
                if (side.Parts.Count > 0 && part.From <= side.Parts[^1].To + 3)
                {
                    side.Parts[^1] = (side.Parts[^1].From, Math.Max(side.Parts[^1].To, part.To));
                }
                else
                {
                    side.Parts.Add(part);
                }
            }
        }

        return sides;
    }

    /// <summary>Lines that touch each other. A page can have several tables, so each part of a line is looked at on its own.</summary>
    private static List<(List<Side> Horizontal, List<Side> Vertical)> Groups(List<Side> rows, List<Side> columns)
    {
        static List<Side> Split(List<Side> sides) => [.. sides.SelectMany(s => s.Parts.Where(p => p.To - p.From > 4).Select(p =>
        {
            var side = new Side(s.At);
            side.Parts.Add(p);
            return side;
        }))];
        var hs = Split(rows);
        var vs = Split(columns);
        var parent = Enumerable.Range(0, hs.Count + vs.Count).ToArray();
        int Root(int i)
        {
            while (parent[i] != i)
            {
                i = parent[i] = parent[parent[i]];
            }

            return i;
        }

        if ((long)hs.Count * vs.Count > 4_000_000)
        {
            return [];
        }

        for (var h = 0; h < hs.Count; h++)
        {
            for (var v = 0; v < vs.Count; v++)
            {
                if (vs[v].At >= hs[h].From - 3 && vs[v].At <= hs[h].To + 3 && hs[h].At >= vs[v].From - 3 && hs[h].At <= vs[v].To + 3)
                {
                    parent[Root(h)] = Root(hs.Count + v);
                }
            }
        }

        return [.. Enumerable.Range(0, parent.Length).GroupBy(Root)
            .Select(g => (g.Where(i => i < hs.Count).Select(i => hs[i]).ToList(), g.Where(i => i >= hs.Count).Select(i => vs[i - hs.Count]).ToList()))
            .Where(g => g.Item1.Count >= 2 && g.Item2.Count >= 1)];
    }

    /// <summary>Where the grid lines are. Tables are often open at the sides, so the ends of the crossing lines count too.</summary>
    private static List<double> Positions(IEnumerable<double> lines, IEnumerable<(double From, double To)> crossing)
    {
        var result = new List<double>();
        foreach (var at in lines.Order())
        {
            if (result.Count == 0 || at - result[^1] > 3)
            {
                result.Add(at);
            }
        }

        var ends = crossing.ToList();
        if (result.Count > 0 && ends.Count > 1)
        {
            var (from, to) = (ends.Min(e => e.From), ends.Max(e => e.To));
            if (from < result[0] - 8 && ends.Count(e => e.From < from + 4) > 1)
            {
                result.Insert(0, from);
            }

            if (to > result[^1] + 8 && ends.Count(e => e.To > to - 4) > 1)
            {
                result.Add(to);
            }
        }

        return result;
    }

    private static Table? Fill(RawPage page, List<double> xs, List<double> ys, List<Side> hs, List<Side> vs, List<Glyph> glyphs, Box box)
    {
        var (columns, rows) = (xs.Count - 1, ys.Count - 1);
        bool Wall(int r, int c) => vs.Exists(v => Math.Abs(v.At - xs[c]) <= 3 && v.Covers(ys[r], ys[r + 1]));
        bool Floor(int r, int c) => hs.Exists(h => Math.Abs(h.At - ys[r]) <= 3 && h.Covers(xs[c], xs[c + 1]));

        // Places without a line between them are one cell.
        var owner = new int[rows * columns];
        for (var i = 0; i < owner.Length; i++)
        {
            owner[i] = i;
        }

        int Root(int i)
        {
            while (owner[i] != i)
            {
                i = owner[i] = owner[owner[i]];
            }

            return i;
        }

        for (var r = 0; r < rows; r++)
        {
            for (var c = 0; c < columns; c++)
            {
                if (c > 0 && !Wall(r, c))
                {
                    owner[Root((r * columns) + c)] = Root((r * columns) + c - 1);
                }

                if (r > 0 && !Floor(r, c))
                {
                    owner[Root((r * columns) + c)] = Root(((r - 1) * columns) + c);
                }
            }
        }

        var areas = new List<(int Row, int Column, int Rows, int Columns)>();
        foreach (var group in Enumerable.Range(0, owner.Length).GroupBy(Root))
        {
            var (r0, r1) = (group.Min(i => i / columns), group.Max(i => i / columns));
            var (c0, c1) = (group.Min(i => i % columns), group.Max(i => i % columns));
            if ((r1 - r0 + 1) * (c1 - c0 + 1) == group.Count())
            {
                areas.Add((r0, c0, r1 - r0 + 1, c1 - c0 + 1));
            }
            else
            {
                areas.AddRange(group.Select(i => (i / columns, i % columns, 1, 1)));
            }
        }

        if (areas.Count < 2)
        {
            return null;
        }

        var at = new Dictionary<(int, int), int>();
        for (var i = 0; i < areas.Count; i++)
        {
            for (var r = 0; r < areas[i].Rows; r++)
            {
                for (var c = 0; c < areas[i].Columns; c++)
                {
                    at[(areas[i].Row + r, areas[i].Column + c)] = i;
                }
            }
        }

        var content = new List<Glyph>[areas.Count];
        var crossing = 0;
        foreach (var glyph in glyphs)
        {
            var c = Find(xs, glyph.Center);
            var r = Find(ys, glyph.Baseline - (0.3 * glyph.Size));
            (content[at[(r, c)]] ??= []).Add(glyph);
            var width = glyph.Right - glyph.Left;
            if (!glyph.IsSpace && ((c > 0 && glyph.Left < xs[c] - (0.3 * width)) || (c < columns - 1 && glyph.Right > xs[c + 1] + (0.3 * width))) && at[(r, Math.Max(0, c - 1))] != at[(r, Math.Min(columns - 1, c + 1))])
            {
                crossing++;
            }
        }

        var filled = content.Count(c => c is not null && c.Exists(g => !g.IsSpace));
        var letters = glyphs.Count(g => !g.IsSpace);
        if (filled < 2 || filled * 6 < areas.Count || crossing * 25 > letters)
        {
            return null;
        }

        // Two columns of an article with a line between them are not a table.
        if (rows == 1 && Array.Exists(content, c => c is { Count: > 400 }))
        {
            return null;
        }

        var table = new Table { Box = box, Grid = true, Rtl = TextOrder.MostlyRtl(glyphs.Select(g => g.Text)) };
        for (var c = 0; c < columns; c++)
        {
            table.Widths.Add(xs[c + 1] - xs[c]);
        }

        for (var r = 0; r < rows; r++)
        {
            var row = new TableRow { Height = ys[r + 1] - ys[r] };
            for (var c = 0; c < columns;)
            {
                var index = at[(r, c)];
                var area = areas[index];
                var cell = new TableCell { Column = c, ColumnSpan = area.Columns, RowSpan = area.Row == r ? area.Rows : 0 };
                if (area.Row == r)
                {
                    var bounds = new Box(xs[c], ys[r], xs[c + area.Columns], ys[r + area.Rows]);
                    cell.Fill = Shade(page.Fills, bounds);
                    if (content[index] is { } own)
                    {
                        Compose(table, cell, own, bounds);
                    }
                }

                row.Cells.Add(cell);
                c += area.Columns;
            }

            table.Rows.Add(row);
        }

        Finish(table);
        return table;
    }

    private static int Find(List<double> edges, double value)
    {
        var i = edges.FindIndex(1, e => value <= e);
        return i < 0 ? edges.Count - 2 : i - 1;
    }

    private static int? Shade(List<(Box Box, int Color)> fills, Box cell)
    {
        int? color = null;
        var smallest = double.MaxValue;
        foreach (var (box, c) in fills)
        {
            var shared = Math.Max(0, Math.Min(box.Right, cell.Right) - Math.Max(box.Left, cell.Left)) * Math.Max(0, Math.Min(box.Bottom, cell.Bottom) - Math.Max(box.Top, cell.Top));
            if (shared > 0.6 * cell.Area && box.Area < smallest)
            {
                (smallest, color) = (box.Area, c);
            }
        }

        return color;
    }

    private static void Compose(Table table, TableCell target, List<Glyph> glyphs, Box cell)
    {
        var lines = LineBuilder.Lines(glyphs);
        if (lines.Count == 0)
        {
            return;
        }

        // Text keeps the same distance from both sides of a cell, so the padding on one side tells the other.
        var padding = Math.Clamp(Math.Min(lines.Min(l => l.Left) - cell.Left, cell.Right - lines.Max(l => l.Right)), 0, 12);
        table.Padding = Math.Min(table.Padding, padding);
        var (above, below) = (lines[0].Baseline - (0.72 * lines[0].Size) - cell.Top, cell.Bottom - lines[^1].Baseline);
        target.Middle = above > 5 && below < 1.6 * above && above < 1.6 * below;
        var paragraphs = ParagraphBuilder.Build(lines, cell.Left + padding, cell.Right - padding, [], []);
        foreach (var paragraph in paragraphs)
        {
            if (paragraph is { Lines: 1, Marker: null })
            {
                paragraph.Indent = paragraph.Indent > 15 ? paragraph.Indent : 0;
            }
        }

        target.Content = paragraphs;
    }

    private static void Finish(Table table)
    {
        if (table.Rtl)
        {
            // Stored in reading order: the first column is the one on the right.
            table.Widths.Reverse();
            for (var r = 0; r < table.Rows.Count; r++)
            {
                var row = table.Rows[r];
                var turned = row.Cells.Select(c => new TableCell { Column = table.Widths.Count - c.Column - c.ColumnSpan, ColumnSpan = c.ColumnSpan, RowSpan = c.RowSpan, Content = c.Content, Fill = c.Fill, Middle = c.Middle }).Reverse().ToList();
                table.Rows[r] = new TableRow { Cells = turned, Height = row.Height, LineAbove = row.LineAbove };
            }
        }

        if (table.Rows.Count > 1)
        {
            var first = table.Rows[0].Cells.Where(c => c.Content.Count > 0).ToList();
            var second = table.Rows[1].Cells.Where(c => c.Content.Count > 0).ToList();
            var bold = first.Count > 0 && first.TrueForAll(c => c.Content.TrueForAll(p => p.IsBold)) && !second.TrueForAll(c => c.Content.TrueForAll(p => p.IsBold));
            var shaded = first.Count > 0 && first.TrueForAll(c => c.Fill is not null) && second.Exists(c => c.Fill is null);
            table.HeaderRows = (bold || shaded) && table.Rows[0].Cells.TrueForAll(c => c.RowSpan <= 1) ? 1 : 0;
        }
    }

    /// <summary>
    /// Rows of text with clear gaps at the same places, starting at <paramref name="from"/>. Only taken for a table when
    /// everything lines up; ordinary text must never end up in cells.
    /// </summary>
    public static Table? Open(List<Line> lines, int from, List<Rule> rules, out int count)
    {
        count = 0;
        var first = Grow(lines, from);
        if (first.Count < 3 || first.Gaps.Count == 0)
        {
            return null;
        }

        // The row below may start a table with more columns than one that takes this line in too.
        if (from + 1 < lines.Count && Grow(lines, from + 1) is var next && next.Gaps.Count > first.Gaps.Count && next.Count >= 3)
        {
            return null;
        }

        var part = lines.GetRange(from, first.Count);
        var gaps = first.Gaps;
        while (part.Count > 0 && Used(part[^1], gaps) < 2)
        {
            part.RemoveAt(part.Count - 1);
        }

        if (part.Count < 3 || Used(part[0], gaps) < 2 || !IsClear(part, gaps))
        {
            return null;
        }

        count = part.Count;
        return Make(part, gaps, rules);
    }

    private static (int Count, List<(double From, double To)> Gaps) Grow(List<Line> lines, int from)
    {
        var gaps = White(lines[from]);
        if (gaps.Count <= 2)
        {
            return (0, []);
        }

        var inner = 0;
        var i = from + 1;
        for (; i < lines.Count && i - from < 2000; i++)
        {
            var line = lines[i];
            var step = line.Baseline - lines[i - 1].Baseline;
            if (step > 3.4 * Math.Max(line.Size, lines[i - 1].Size) || line.Size > 1.35 * lines[from].Size || line.Size < 0.7 * lines[from].Size)
            {
                break;
            }

            var shared = Shared(gaps, White(line), 0.31 * line.Size);
            var left = shared.Count(g => !double.IsInfinity(g.From) && !double.IsInfinity(g.To));

            // A line across the columns ends the table once it is certain how many there are.
            if (left == 0 || (i - from >= 2 && left < inner))
            {
                break;
            }

            (gaps, inner) = (shared, left);
        }

        return (i - from, [.. gaps.Where(g => !double.IsInfinity(g.From) && !double.IsInfinity(g.To))]);
    }

    /// <summary>Where nothing is printed on a line, with the space beside it.</summary>
    private static List<(double From, double To)> White(Line line)
    {
        var result = new List<(double, double)> { (double.NegativeInfinity, line.Left) };
        var right = line.Left;
        foreach (var glyph in line.Glyphs)
        {
            if (glyph.IsSpace)
            {
                continue;
            }

            if (glyph.Left - right > 0.31 * line.Size)
            {
                result.Add((right, glyph.Left));
            }

            right = Math.Max(right, glyph.Right);
        }

        result.Add((right, double.PositiveInfinity));
        return result;
    }

    private static List<(double From, double To)> Shared(List<(double From, double To)> a, List<(double From, double To)> b, double least)
    {
        var result = new List<(double, double)>();
        for (int i = 0, k = 0; i < a.Count && k < b.Count;)
        {
            var (from, to) = (Math.Max(a[i].From, b[k].From), Math.Min(a[i].To, b[k].To));
            if (to - from >= least)
            {
                result.Add((from, to));
            }

            if (a[i].To < b[k].To)
            {
                i++;
            }
            else
            {
                k++;
            }
        }

        return result;
    }

    private static int CellOf(List<(double From, double To)> gaps, double x)
    {
        var c = 0;
        while (c < gaps.Count && x > gaps[c].From)
        {
            c++;
        }

        return c;
    }

    private static int Used(Line line, List<(double From, double To)> gaps) => line.Glyphs.Where(g => !g.IsSpace).Select(g => CellOf(gaps, g.Center)).Distinct().Count();

    private static bool IsClear(List<Line> lines, List<(double From, double To)> gaps)
    {
        var columns = gaps.Count + 1;
        var cells = new List<(double Left, double Right, string Text)>[columns];
        for (var c = 0; c < columns; c++)
        {
            cells[c] = [];
        }

        int wide = 0, compared = 0, full = 0;
        var letters = 0;
        foreach (var line in lines)
        {
            var parts = line.Glyphs.Where(g => !g.IsSpace).GroupBy(g => CellOf(gaps, g.Center)).OrderBy(g => g.Key).ToList();
            full += parts.Count >= Math.Max(2, (columns + 1) / 2) ? 1 : 0;
            letters += line.Glyphs.Count;
            var widest = 0.0;
            var between = double.MaxValue;
            for (var p = 0; p < parts.Count; p++)
            {
                var own = parts[p].ToList();
                for (var k = 1; k < own.Count; k++)
                {
                    widest = Math.Max(widest, own[k].Left - own[k - 1].Right);
                }

                cells[parts[p].Key].Add((own[0].Left, own.Max(g => g.Right), string.Concat(own.Select(g => g.Text))));
                if (p > 0)
                {
                    between = Math.Min(between, own[0].Left - parts[p - 1].Max(g => g.Right));
                }
            }

            if (parts.Count > 1)
            {
                compared++;
                wide += between > 1.25 * widest && between > 0.31 * line.Size ? 1 : 0;
            }
        }

        // Most rows fill most columns, and the gaps between columns are wider than those between words.
        if (full < 0.7 * lines.Count || wide < 0.8 * compared)
        {
            return false;
        }

        if (columns == 2 && (cells[0].TrueForAll(c => ListMarkers.LooksLikeMarker(c.Text)) || cells[1].TrueForAll(c => ListMarkers.LooksLikeMarker(c.Text) && c.Text.Length > 0)))
        {
            return false;
        }

        // Long texts side by side are columns of an article.
        if (letters / lines.Count > 60 && cells.Count(c => c.Count > 0 && c.Average(x => x.Text.Length) > 24) > 1)
        {
            return false;
        }

        foreach (var column in cells)
        {
            if (column.Count < 2)
            {
                if (column.Count == 0 || columns < 3)
                {
                    return false;
                }

                continue;
            }

            bool Aligned(Func<(double Left, double Right, string Text), double> edge)
            {
                var values = column.Select(edge).Order().ToList();
                var middle = values[values.Count / 2];
                return values.Count(v => Math.Abs(v - middle) < 1.6) >= 0.7 * values.Count;
            }

            // A centred heading above aligned numbers is fine: seven of ten are enough.
            if (!Aligned(c => c.Left) && !Aligned(c => c.Right) && !Aligned(c => (c.Left + c.Right) / 2))
            {
                return false;
            }
        }

        return true;
    }

    private static Table Make(List<Line> lines, List<(double From, double To)> gaps, List<Rule> rules)
    {
        var box = lines.Select(l => l.Box).Aggregate((a, b) => a.Union(b));
        var size = lines[0].Size;
        List<double> xs = [box.Left - (0.4 * size), .. gaps.Select(g => (g.From + g.To) / 2), box.Right + (0.4 * size)];

        // Wrapped text in a cell comes closer to the line above than the next row does.
        var steps = lines.Skip(1).Select((l, i) => l.Baseline - lines[i].Baseline).ToList();
        var usual = steps.Order().ElementAt(steps.Count / 2);
        var groups = new List<List<Line>>();
        for (var i = 0; i < lines.Count; i++)
        {
            var wrapped = i > 0 && steps[i - 1] < 1.45 * size && steps[i - 1] < 0.87 * steps.Max() && usual > 1.12 * steps.Min() && Used(lines[i], gaps) < gaps.Count + 1;
            if (wrapped)
            {
                groups[^1].Add(lines[i]);
            }
            else
            {
                groups.Add([lines[i]]);
            }
        }

        var table = new Table { Box = box, Rtl = TextOrder.MostlyRtl(lines.SelectMany(l => l.Glyphs).Select(g => g.Text)) };
        for (var c = 0; c + 1 < xs.Count; c++)
        {
            table.Widths.Add(xs[c + 1] - xs[c]);
        }

        for (var r = 0; r < groups.Count; r++)
        {
            var top = groups[r][0].Box.Top;
            var next = r + 1 < groups.Count ? groups[r + 1][0].Box.Top : groups[r][^1].Box.Bottom;
            var row = new TableRow { Height = next - top, LineAbove = rules.Exists(h => h.At < top + 3 && h.At > (r == 0 ? top - (1.5 * size) : groups[r - 1][^1].Baseline) && Spans(h)) };
            for (var c = 0; c + 1 < xs.Count; c++)
            {
                var own = groups[r].SelectMany(l => l.Glyphs).Where(g => g.Text != "\t" && CellOf(gaps, g.Center) == c).ToList();
                var cell = new TableCell { Column = c };
                Compose(table, cell, own, new Box(xs[c], top, xs[c + 1], next));
                cell.Middle = false;
                row.Cells.Add(cell);
            }

            table.Rows.Add(row);
        }

        table.LineBelow = rules.Exists(h => h.At > lines[^1].Baseline && h.At < box.Bottom + size && Spans(h));
        Align(table, gaps, xs, lines);
        Finish(table);
        return table;

        bool Spans(Rule h) => h.Length > 0.6 * box.Width && h.From < box.Left + (0.3 * box.Width) && h.To > box.Right - (0.3 * box.Width);
    }

    /// <summary>In a column without borders the edge that lines up says how it is aligned, not the space around it.</summary>
    private static void Align(Table table, List<(double From, double To)> gaps, List<double> xs, List<Line> lines)
    {
        for (var c = 0; c + 1 < xs.Count; c++)
        {
            var spans = lines.Select(l => l.Glyphs.Where(g => !g.IsSpace && CellOf(gaps, g.Center) == c).ToList()).Where(g => g.Count > 0).Select(g => (Left: g[0].Left, Right: g.Max(x => x.Right))).ToList();
            double Middle(Func<(double Left, double Right), double> edge) => spans.Select(edge).Order().ElementAt(spans.Count / 2);
            int Off(Func<(double Left, double Right), double> edge) => spans.Count == 0 ? 0 : Middle(edge) is var usual ? spans.Count(s => Math.Abs(edge(s) - usual) > 1.2) : 0;

            // The edge that most cells share; a centred heading above the column is looked at by itself.
            var (left, right, middle) = (Off(s => s.Left), Off(s => s.Right), Off(s => (s.Left + s.Right) / 2));
            var align = left <= right && left <= middle ? 0 : right <= middle ? 2 : 1;
            foreach (var paragraph in table.Rows.SelectMany(r => r.Cells[c].Content))
            {
                var own = align;
                if (own != 1 && spans.Count > 2 && Math.Abs(own == 0 ? paragraph.Box.Left - Middle(s => s.Left) : paragraph.Box.Right - Middle(s => s.Right)) > 3 && Math.Abs(paragraph.Box.CenterX - ((xs[c] + xs[c + 1]) / 2)) < 0.12 * (xs[c + 1] - xs[c]))
                {
                    own = 1;
                }

                paragraph.Align = own == 1 ? Pdf.Align.Center : (own == 0) != paragraph.Rtl ? Pdf.Align.Start : Pdf.Align.End;
                (paragraph.Indent, paragraph.FirstLine) = (0, 0);
            }
        }
    }
}
