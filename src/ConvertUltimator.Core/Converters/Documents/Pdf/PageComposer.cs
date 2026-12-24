namespace ConvertUltimator.Core.Converters.Documents.Pdf;

/// <summary>Finds the columns, tables, pictures and paragraphs of one page, in the order they are read.</summary>
/// <param name="left">Edges of the text on pages of this size, so a page with one short line still knows where its middle is.</param>
internal sealed class PageComposer(RawPage page, double left, double right, bool pictures)
{
    private readonly List<Block> _fixed = [];
    private readonly List<Picture> _behind = [];
    private List<Rule> _rules = [];

    public PageLayout Compose()
    {
        if (page.Scanned)
        {
            return Whole();
        }

        var glyphs = page.Glyphs;
        FindPageColor(out var fills);
        FindDrawnBullets(glyphs);
        MarkLines(glyphs);
        var used = new List<Box>();
        var tables = TableFinder.Ruled(page, page.Horizontal, page.Vertical, glyphs, used);
        _fixed.AddRange(tables);
        _rules = page.Horizontal.Where(r => r.Length > 40 && !used.Exists(b => b.Contains((r.From + r.To) / 2, r.At))).ToList();
        if (pictures)
        {
            FindDrawings(glyphs, used);
            PlaceImages(glyphs, used);
        }

        var words = LineBuilder.Words(LineBuilder.Lines(glyphs));
        var zones = new List<Zone>();
        Split(words, _fixed, left, right, fills, zones, 0);
        foreach (var (text, _, style) in page.Turned)
        {
            // Text at an angle, such as a stamp in the margin, has no place in the lines. It goes last so nothing is lost.
            if (zones.Count > 0 && text.Length > 2)
            {
                zones[^1].Columns[^1].Add(new Paragraph { Runs = [new TextRun(text, style with { Size = Math.Min(style.Size, 14) })], Size = Math.Min(style.Size, 14), LineHeight = Math.Min(style.Size, 14) * 1.2, Box = new Box(left, page.Height - 1, right, page.Height) });
            }
        }

        return new PageLayout { Number = page.Number, Width = page.Width, Height = page.Height, Zones = zones, Behind = _behind, Turn = page.Turn };
    }

    private PageLayout Whole()
    {
        var box = new Box(0, 0, page.Width, page.Height);
        var zone = new Zone { Columns = [[new Picture { Box = box, WholePage = true, Kind = "jpg" }]], Edges = [(0, page.Width)] };
        return new PageLayout { Number = page.Number, Width = page.Width, Height = page.Height, Zones = [zone], Scanned = true };
    }

    /// <summary>A coloured page is left out, except where white text would disappear without it.</summary>
    private void FindPageColor(out List<(Box Box, int Color)> fills)
    {
        var all = page.Width * page.Height;
        var letters = page.Glyphs.Where(g => !g.IsSpace).ToList();
        fills = page.Fills.Where(f => f.Box.Area > 60).ToList();
        if (fills.Exists(f => f.Box.Area > 0.6 * all) && letters.Count(g => PdfSource.IsNearWhite(g.Style.Color)) * 5 < letters.Count)
        {
            fills.RemoveAll(f => f.Box.Area > 0.6 * all);
        }

        foreach (var glyph in letters.Where(g => PdfSource.IsNearWhite(g.Style.Color)))
        {
            var (x, y) = (glyph.Center, glyph.Baseline - (0.3 * glyph.Size));
            if (!fills.Exists(f => f.Box.Contains(x, y)) && !page.Images.Exists(i => i.Box.Contains(x, y)) && !page.Shapes.Exists(s => s.Contains(x, y)))
            {
                glyph.Style = glyph.Style with { Color = null };
            }
        }
    }

    /// <summary>Browsers draw the bullets of a list as small circles and squares.</summary>
    private void FindDrawnBullets(List<Glyph> glyphs)
    {
        var small = page.Shapes.Concat(page.Fills.Select(f => f.Box)).Where(b => b.Width is > 1.2 and < 9 && b.Height is > 1.2 and < 9 && Math.Abs(b.Width - b.Height) < 0.8).Distinct().Take(400).ToList();
        if (small.Count == 0 || glyphs.Count == 0)
        {
            return;
        }

        var sorted = glyphs.Where(g => !g.IsSpace).OrderBy(g => g.Baseline).ToArray();
        var bases = Array.ConvertAll(sorted, g => g.Baseline);
        foreach (var box in small)
        {
            Glyph? right = null, left = null;
            var at = Array.BinarySearch(bases, box.CenterY);
            for (var i = at < 0 ? ~at : at; i < sorted.Length && bases[i] < box.CenterY + 14; i++)
            {
                var glyph = sorted[i];
                var above = (glyph.Baseline - box.CenterY) / glyph.Size;
                if (above is < 0.1 or > 0.65 || box.Width > 0.75 * glyph.Size)
                {
                    continue;
                }

                if (glyph.Left > box.Right && (right is null || glyph.Left < right.Left))
                {
                    right = glyph;
                }
                else if (glyph.Right <= box.Right && (left is null || glyph.Right > left.Right))
                {
                    left = glyph;
                }
            }

            // One side is close, and nothing stands on the other: it opens a line.
            var toRight = right is null ? double.MaxValue : right.Left - box.Right;
            var toLeft = left is null ? double.MaxValue : box.Left - left.Right;
            var host = toRight < 3 * (right?.Size ?? 0) && toLeft > 20 ? right : toLeft < 3 * (left?.Size ?? 0) && toRight > 20 && TextOrder.IsRtl(left!.Text[0]) ? left : null;
            if (host is not null)
            {
                glyphs.Add(new Glyph("\u2022", box.Left, box.Right, host.Baseline, host.Size, host.Style with { Bold = false, Italic = false, Link = null }));
                page.Shapes.Remove(box);
                page.Fills.RemoveAll(f => f.Box == box);
            }
        }
    }

    /// <summary>Lines just under or through letters are underlining or crossing out.</summary>
    private void MarkLines(List<Glyph> glyphs)
    {
        if (page.Horizontal.Count is 0 or > 2000 || glyphs.Count == 0)
        {
            return;
        }

        var sorted = glyphs.Where(g => !g.IsSpace).OrderBy(g => g.Baseline).ToArray();
        var bases = Array.ConvertAll(sorted, g => g.Baseline);
        var made = new Dictionary<(TextStyle, bool), TextStyle>();
        page.Horizontal.RemoveAll(rule =>
        {
            var at = Array.BinarySearch(bases, rule.At - 12);
            var over = new List<Glyph>();
            var through = new List<Glyph>();
            for (var i = at < 0 ? ~at : at; i < sorted.Length && bases[i] < rule.At + 16; i++)
            {
                var glyph = sorted[i];
                if (glyph.Center < rule.From - 1 || glyph.Center > rule.To + 1)
                {
                    continue;
                }

                var below = (rule.At - glyph.Baseline) / glyph.Size;
                if (below is > -0.02 and < 0.28)
                {
                    over.Add(glyph);
                }
                else if (below is > -0.42 and < -0.18)
                {
                    through.Add(glyph);
                }
            }

            foreach (var (hits, strike) in new[] { (over, false), (through, true) })
            {
                if (hits.Count > 0 && Math.Abs(hits.Min(g => g.Left) - rule.From) < 3 && Math.Abs(hits.Max(g => g.Right) - rule.To) < 3)
                {
                    foreach (var glyph in hits)
                    {
                        if (!made.TryGetValue((glyph.Style, strike), out var style))
                        {
                            made[(glyph.Style, strike)] = style = strike ? glyph.Style with { Strike = true } : glyph.Style with { Underline = true };
                        }

                        glyph.Style = style;
                    }

                    return true;
                }
            }

            return false;
        });
    }

    /// <summary>Charts and drawings are made of many small shapes; together they become one picture with the words in it.</summary>
    private void FindDrawings(List<Glyph> glyphs, List<Box> used)
    {
        var parts = page.Shapes.Concat(page.Fills.Where(f => f.Box.Area < 0.5 * page.Width * page.Height).Select(f => f.Box))
            .Concat(page.Vertical.Select(v => new Box(v.At, v.From, v.At, v.To)))
            .Concat(page.Horizontal.Select(h => new Box(h.From, h.At, h.To, h.At)))
            .Where(b => !used.Exists(u => u.Contains(b.CenterX, b.CenterY))).Take(20_000).ToList();
        if (page.Shapes.Count == 0 && parts.Count < 12)
        {
            return;
        }

        foreach (var (box, count) in Cluster(parts, 6))
        {
            var clipped = new Box(Math.Max(0, box.Left - 1), Math.Max(0, box.Top - 1), Math.Min(page.Width, box.Right + 1), Math.Min(page.Height, box.Bottom + 1));
            if (count < 6 || clipped.Width < 30 || clipped.Height < 30 || !page.Shapes.Exists(s => clipped.Touches(s)))
            {
                continue;
            }

            // Labels just outside belong to the chart; sentences inside mean it is a decorated text.
            var near = glyphs.Where(g => clipped.Contains(g.Center, g.Baseline - (0.3 * g.Size))).ToList();
            var lines = LineBuilder.Lines(near);
            if (lines.Count(l => l.Glyphs.Count > 40) > 2 || near.Count > 0.5 * glyphs.Count + 40)
            {
                continue;
            }

            var taken = near.ToHashSet();
            glyphs.RemoveAll(taken.Contains);
            _fixed.Add(new Picture { Box = clipped, Dpi = 200 });
            used.Add(clipped);
        }
    }

    private static List<(Box Box, int Count)> Cluster(List<Box> boxes, double reach)
    {
        var result = new List<(Box Box, int Count)>();
        foreach (var box in boxes.OrderBy(b => b.Top))
        {
            var (own, count) = (box, 1);
            for (var again = true; again;)
            {
                again = false;
                for (var i = result.Count - 1; i >= 0; i--)
                {
                    if (result[i].Box.Touches(own.Grow(reach)))
                    {
                        (own, count) = (own.Union(result[i].Box), count + result[i].Count);
                        result.RemoveAt(i);
                        again = true;
                    }
                }
            }

            result.Add((own, count));
        }

        return result;
    }

    private void PlaceImages(List<Glyph> glyphs, List<Box> used)
    {
        var images = page.Images.Where(i => !used.Exists(u => u.Contains(i.Box.CenterX, i.Box.CenterY))).ToList();

        // Large pictures are often stored in strips.
        var strips = images.Where(i => i.Box.Area < 0.85 * page.Width * page.Height).ToList();
        if (strips.Count is > 1 and < 2000)
        {
            foreach (var (box, count) in Cluster([.. strips.Select(i => i.Box)], 0.6))
            {
                if (count > 1)
                {
                    var dpi = strips.Where(i => box.Holds(i.Box, 1)).Max(i => i.Dpi);
                    images.RemoveAll(i => box.Holds(i.Box, 1) && strips.Contains(i));
                    images.Add(new RawImage(box, null, "png", dpi));
                }
            }
        }

        foreach (var image in images)
        {
            var box = new Box(Math.Max(0, image.Box.Left), Math.Max(0, image.Box.Top), Math.Min(page.Width, image.Box.Right), Math.Min(page.Height, image.Box.Bottom));
            if (page.Recognised && box.Area > 0.6 * page.Width * page.Height)
            {
                // The scan itself; its words were already read.
                continue;
            }

            var over = glyphs.Count(g => !g.IsSpace && box.Contains(g.Center, g.Baseline - (0.3 * g.Size)));
            if (over > 0 || box.Area > 0.85 * page.Width * page.Height)
            {
                if (image.Data is not null)
                {
                    _behind.Add(new Picture { Box = image.Box, Data = image.Data, Kind = image.Kind, Behind = true, Dpi = image.Dpi });
                    continue;
                }

                if (box.Area > 0.5 * page.Width * page.Height)
                {
                    // It could only be drawn together with the text on it, which would show everything twice.
                    continue;
                }
            }

            _fixed.Add(new Picture { Box = image.Data is null ? box : image.Box, Data = image.Data, Kind = image.Kind, Dpi = image.Dpi });
        }
    }

    /// <summary>Splits an area where a white gap runs down between two texts, and goes on with the parts.</summary>
    private void Split(List<Word> words, List<Block> blocks, double from, double to, List<(Box Box, int Color)> fills, List<Zone> zones, int depth)
    {
        if (words.Count == 0 && blocks.Count == 0)
        {
            return;
        }

        if (depth > 12 || FindGutter(words, blocks) is not { } cut)
        {
            zones.Add(new Zone { Columns = [Column(words, blocks, from, to, fills)], Edges = [(from, to)] });
            return;
        }

        Split(words.FindAll(w => w.Box.CenterY < cut.Top), blocks.FindAll(b => b.Box.CenterY < cut.Top), from, to, fills, zones, depth + 1);

        var inside = words.FindAll(w => w.Box.CenterY >= cut.Top && w.Box.CenterY <= cut.Bottom);
        var fixedInside = blocks.FindAll(b => b.Box.CenterY >= cut.Top && b.Box.CenterY <= cut.Bottom);
        var zone = new Zone();
        foreach (var side in new[] { true, false })
        {
            var own = inside.FindAll(w => w.Box.CenterX < cut.X == side);
            var ownBlocks = fixedInside.FindAll(b => b.Box.CenterX < cut.X == side);
            if (own.Count == 0 && ownBlocks.Count == 0)
            {
                continue;
            }

            var (a, b) = Extent(own, ownBlocks);
            var parts = new List<Zone>();
            Split(own, ownBlocks, a, b, fills, parts, depth + 1);
            if (parts is [{ } only])
            {
                zone.Columns.AddRange(only.Columns);
                zone.Edges.AddRange(only.Edges);
            }
            else
            {
                // Word can't put columns inside a column; the order is still right.
                zone.Columns.Add([.. parts.SelectMany(p => p.Columns).SelectMany(c => c)]);
                zone.Edges.Add((a, b));
            }
        }

        if (zone.Columns.Count > 1 && TextOrder.MostlyRtl(inside.SelectMany(w => w.Glyphs).Select(g => g.Text)))
        {
            zone.Columns.Reverse();
            zone.Edges.Reverse();
        }

        zones.Add(zone);
        Split(words.FindAll(w => w.Box.CenterY > cut.Bottom), blocks.FindAll(b => b.Box.CenterY > cut.Bottom), from, to, fills, zones, depth + 1);
    }

    private static (double Left, double Right) Extent(List<Word> words, List<Block> blocks)
    {
        var all = words.Select(w => w.Box).Concat(blocks.Select(b => b.Box)).ToList();
        return (all.Min(b => b.Left), all.Max(b => b.Right));
    }

    private sealed record Row(double Baseline, double Left, double Right, double Size, int Letters)
    {
        public double Top => Baseline - (0.8 * Size);
    }

    private static List<Row> Rows(IEnumerable<Word> words)
    {
        var rows = new List<Row>();
        foreach (var word in words.OrderBy(w => w.Baseline))
        {
            if (rows.Count > 0 && word.Baseline - rows[^1].Baseline < 0.4 * Math.Max(word.Size, rows[^1].Size))
            {
                var last = rows[^1];
                rows[^1] = new Row(last.Baseline, Math.Min(last.Left, word.Box.Left), Math.Max(last.Right, word.Box.Right), Math.Max(last.Size, word.Size), last.Letters + word.Letters + 1);
            }
            else
            {
                rows.Add(new Row(word.Baseline, word.Box.Left, word.Box.Right, word.Size, word.Letters));
            }
        }

        return rows;
    }

    private static (double X, double Top, double Bottom)? FindGutter(List<Word> words, List<Block> blocks)
    {
        if (words.Count < 12)
        {
            return null;
        }

        var size = words.Select(w => w.Size).Order().ElementAt(words.Count / 2);
        var half = Math.Max(3.5, 0.45 * size);
        var boxes = words.Select(w => w.Box).Concat(blocks.Select(b => b.Box)).OrderBy(b => b.Top).ToArray();
        var (left, right) = (boxes.Min(b => b.Left), boxes.Max(b => b.Right));
        var lines = words.Select(w => w.Baseline).Order().ToList();
        var best = new List<(double X, double Top, double Bottom, int Score)>();
        for (var x = left + 40; x < right - 40; x += 2)
        {
            // Free stretches between the things that lie across this place.
            var open = double.NegativeInfinity;
            void Try(double from, double to)
            {
                if (to - from < 3 * size)
                {
                    return;
                }

                var (a, b) = (new HashSet<int>(), new HashSet<int>());
                foreach (var word in words)
                {
                    if (word.Box.CenterY > from && word.Box.CenterY < to)
                    {
                        (word.Box.CenterX < x ? a : b).Add((int)Math.Round(word.Baseline / 3));
                    }
                }

                var score = Math.Min(a.Count, b.Count);
                if (score >= 3)
                {
                    best.Add((x, from, to, score));
                }
            }

            foreach (var box in boxes)
            {
                if (box.Left < x + half && box.Right > x - half)
                {
                    Try(open, box.Top);
                    open = Math.Max(open, box.Bottom);
                }
            }

            Try(open, double.PositiveInfinity);
        }

        foreach (var group in best.GroupBy(b => (b.Top, b.Bottom, b.Score)).OrderByDescending(g => g.Key.Score).ThenByDescending(g => g.Count()).Take(6))
        {
            var middle = group.OrderBy(g => g.X).ElementAt(group.Count() / 2);
            if (Check(words, blocks, middle.X, middle.Top, middle.Bottom, size) is { } range)
            {
                return (middle.X, range.Top, range.Bottom);
            }
        }

        return null;
    }

    /// <summary>Makes sure both sides are running text and not a table, and leaves titles above the columns out.</summary>
    private static (double Top, double Bottom)? Check(List<Word> words, List<Block> blocks, double x, double top, double bottom, double size)
    {
        var inside = words.FindAll(w => w.Box.CenterY > top && w.Box.CenterY < bottom);
        var a = Rows(inside.Where(w => w.Box.CenterX < x));
        var b = Rows(inside.Where(w => w.Box.CenterX >= x));
        var otherTop = new[] { true, false }.Select(side => blocks.Where(k => k.Box.CenterY > top && k.Box.CenterY < bottom && k.Box.CenterX < x == side).Select(k => k.Box.Top).DefaultIfEmpty(double.MaxValue).Min()).ToArray();

        Trim(a, Math.Min(b.Count > 0 ? b[0].Top : double.MaxValue, otherTop[1]));
        Trim(b, Math.Min(a.Count > 0 ? a[0].Top : double.MaxValue, otherTop[0]));
        if (a.Count < 3 || b.Count < 3)
        {
            return null;
        }

        TrimEnd(a, b[^1].Baseline);
        TrimEnd(b, a[^1].Baseline);
        if (!((IsProse(a) && IsProse(b)) || IsApart(a, b)))
        {
            return null;
        }

        return (Math.Min(Math.Min(a[0].Top, b[0].Top), Math.Min(Late(otherTop[0], top), Late(otherTop[1], top))) - 1, Math.Max(a[^1].Baseline, b[^1].Baseline) + (0.5 * size) is var end && blocks.Where(k => k.Box.CenterY > top && k.Box.Top < end && k.Box.Bottom < bottom).Select(k => k.Box.Bottom).DefaultIfEmpty(end).Max() is var low ? Math.Max(end, low) : end);

        static double Late(double value, double limit) => value > limit ? value : double.MaxValue;

        // Lines that start before the other side does are a heading over both, unless they are clearly running text.
        void Trim(List<Row> rows, double other)
        {
            var count = rows.FindIndex(r => r.Baseline + (0.3 * r.Size) > other);
            if (count < 0)
            {
                count = rows.Count;
            }

            if (count == 0)
            {
                return;
            }

            var width = rows.Max(r => r.Right) - rows.Min(r => r.Left);
            var running = count >= 3 && rows.Take(count).Count(r => Math.Abs(r.Size - size) < 0.6 && r.Right - r.Left > 0.7 * width) >= 0.6 * count;
            if (!running)
            {
                rows.RemoveRange(0, count);
            }
        }

        void TrimEnd(List<Row> rows, double other)
        {
            // The longer column goes on alone, up to a heading or a wider gap.
            var end = rows.FindIndex(3, r => r.Top > other && (Math.Abs(r.Size - size) > 0.12 * size || r.Baseline - rows[rows.IndexOf(r) - 1].Baseline > 2.3 * size));
            if (end > 0)
            {
                rows.RemoveRange(end, rows.Count - end);
            }
        }

        static bool IsProse(List<Row> rows)
        {
            var (from, to) = (rows.Min(r => r.Left), rows.Max(r => r.Right));
            return rows.Select(r => r.Letters).Order().ElementAt(rows.Count / 2) >= 18 && rows.Count(r => r.Right - r.Left > 0.68 * (to - from)) >= 0.5 * rows.Count;
        }

        // The rows of a table stand on the same lines; separate texts hardly ever do.
        static bool IsApart(List<Row> a, List<Row> b)
        {
            if (a.Count < 4 || b.Count < 4 || a.Average(r => r.Letters) < 8 || b.Average(r => r.Letters) < 8)
            {
                return false;
            }

            var (few, many) = a.Count < b.Count ? (a, b) : (b, a);
            return few.Count(r => many.Exists(m => Math.Abs(m.Baseline - r.Baseline) < 1.5)) < 0.6 * few.Count;
        }
    }

    /// <summary>One column from top to bottom.</summary>
    private List<Block> Column(List<Word> words, List<Block> blocks, double from, double to, List<(Box Box, int Color)> fills)
    {
        var lines = LineBuilder.Lines(words.SelectMany(w => w.Glyphs));
        var result = new List<Block>();
        var obstacles = blocks.ConvertAll(b => b.Box);
        var plain = new List<Line>();
        void Flush()
        {
            result.AddRange(ParagraphBuilder.Build(plain, from, to, obstacles, fills));
            plain = [];
        }

        for (var i = 0; i < lines.Count;)
        {
            if (TableFinder.Open(lines, i, _rules, out var count) is { } table && !obstacles.Exists(o => o.Touches(table.Box)))
            {
                Flush();
                result.Add(table);
                i += count;
            }
            else
            {
                plain.Add(lines[i++]);
            }
        }

        Flush();
        foreach (var block in blocks.OrderBy(b => b.Box.Top).ThenBy(b => b.Box.Left))
        {
            if (block is Picture picture)
            {
                var (a, b) = (block.Box.Left - from, to - block.Box.Right);
                picture.Align = Math.Abs(a - b) < 6 && a > 6 ? Align.Center : b < 3 && a > 20 ? Align.End : Align.Start;
                picture.Indent = picture.Align == Align.Start ? Math.Max(0, a) : 0;
            }

            // Before the first text that starts lower or beside it.
            var at = result.FindIndex(r => r.Box.Top > block.Box.Top - 2 || (r.Box.Bottom > block.Box.Top + 4 && r is Paragraph));
            result.Insert(at < 0 ? result.Count : at, block);
        }

        return result;
    }
}
