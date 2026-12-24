using ConvertUltimator.Core.Converters.Documents.Layout;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Sheets;

/// <summary>What a rule adds to a cell besides its style.</summary>
/// <param name="From">Where a bar starts, 0 to 1 of the cell.</param>
internal sealed record CellExtra(float From = 0, float To = 0, SKColor Bar = default, bool Gradient = false, int Icon = -1, int Icons = 0, string Set = "", bool ShowValue = true);

/// <summary>Draws blocks of cells on a page: colours, lines, words and what floats over them.</summary>
internal sealed class CellPainter(Workbook book, WorkSheet sheet, SheetSizes sizes, RuleBook rules, int number, IReadOnlySet<(int Sheet, int Row, int Column)> targets)
{
    public const float Indent = 6.75f;
    private const float Pad = SheetSizes.Pad;

    /// <summary>Letters may be this much narrower before a number counts as too wide: files are made for other fonts and printers.</summary>
    private const float Narrowest = 0.88f;

    /// <summary>One block, with its top left corner at x and y.</summary>
    public void Draw(DrawnPage page, CellArea area, float x, float y)
    {
        var columns = Enumerable.Range(area.Column, area.LastColumn - area.Column + 1).Where(c => sizes.Width(c) > 0).ToArray();
        var rows = Enumerable.Range(area.Row, area.LastRow - area.Row + 1).Where(r => sizes.Height(r) > 0).ToArray();
        if (columns.Length == 0 || rows.Length == 0)
        {
            return;
        }

        var wide = sizes.Left(area.LastColumn + 1) - sizes.Left(area.Column);
        var tall = (float)(sizes.Top(area.LastRow + 1) - sizes.Top(area.Row));
        var block = new Block(area, columns, rows, x, y, wide, new CellStyle[rows.Length, columns.Length], new CellExtra?[rows.Length, columns.Length]);
        Styles(block);
        Colors(page, block);
        if (sheet.Print.Gridlines)
        {
            Grid(page, block);
        }

        Lines(page, block);
        for (var r = 0; r < rows.Length; r++)
        {
            Words(page, block, r);
        }

        foreach (var (target, link) in sheet.Links)
        {
            if (target.Meets(area))
            {
                var place = Rect(block, target);
                place.Intersect(new SKRect(x, y, x + wide, y + tall));
                page.Link(place, Target(link));
            }
        }

        foreach (var item in sheet.Items)
        {
            var place = sizes.Place(item.Anchor);
            var left = Left(block, place.Left, place.Right);
            var top = (float)(y + (place.Top - sizes.Top(area.Row)));
            var where = SKRect.Create(left, top, place.Width, place.Height);
            if (SheetSizes.Reach(where) is { } reach && reach.IntersectsWith(new SKRect(x, y, x + wide, y + tall)))
            {
                page.Clip(new SKRect(x - 1, y - 1, x + wide + 1, y + tall + 1));
                item.DrawTurned(page, where);
                page.Restore();
            }
        }
    }

    /// <summary>A web address as it is, and #Sheet!A1 as the name of a place in the PDF.</summary>
    private string Target(string link) => Inside(book, link, number) is { } at ? "#" + Name(at) : link;

    public static string Name((int Sheet, int Row, int Column) at) => $"s{at.Sheet}r{at.Row}c{at.Column}";

    public static (int Sheet, int Row, int Column)? Inside(Workbook book, string link, int own)
    {
        if (!link.StartsWith('#'))
        {
            return null;
        }

        var cut = link.LastIndexOf('!');
        var sheet = cut < 0 ? own : book.Sheets.FindIndex(s => s.Name.Equals(link[1..cut].Trim('\'').Replace("''", "'", StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase));
        return sheet >= 0 && CellUnits.Area(link.AsSpan(cut < 0 ? 1 : cut + 1)) is { } area ? (sheet, area.Row, area.Column) : null;
    }

    private sealed record Block(CellArea Area, int[] Columns, int[] Rows, float X, float Y, float Wide, CellStyle[,] Styles, CellExtra?[,] Extras);

    /// <summary>Turns around in sheets that run from right to left.</summary>
    private float Left(Block block, float from, float to)
    {
        var start = sizes.Left(block.Area.Column);
        return sheet.RightToLeft ? block.X + block.Wide - (to - start) : block.X + from - start;
    }

    private SKRect Rect(Block block, CellArea area)
    {
        var (from, to) = (sizes.Left(area.Column), sizes.Left(Math.Min(area.LastColumn + 1, WorkSheet.MostColumns)));
        var top = (float)(sizes.Top(area.Row) - sizes.Top(block.Area.Row)) + block.Y;
        return SKRect.Create(Left(block, from, to), top, to - from, (float)(sizes.Top(area.LastRow + 1) - sizes.Top(area.Row)));
    }

    private void Styles(Block block)
    {
        var usual = new CellStyle[block.Columns.Length];
        for (var c = 0; c < usual.Length; c++)
        {
            usual[c] = book.StyleAt(Workbook.StyleOf(sheet, null, block.Columns[c]));
        }

        for (var r = 0; r < block.Rows.Length; r++)
        {
            var row = sheet.Find(block.Rows[r]);
            var ruled = rules.Covers(block.Rows[r]);
            var at = row?.From(block.Columns[0]) ?? 0;
            for (var c = 0; c < block.Columns.Length; c++)
            {
                while (row is not null && at < row.Cells.Count && row.Cells[at].Column < block.Columns[c])
                {
                    at++;
                }

                var cell = row is not null && at < row.Cells.Count && row.Cells[at].Column == block.Columns[c] ? row.Cells[at] : (SheetCell?)null;
                var style = cell is { } own ? book.StyleAt(own.Style) : row is { Style: >= 0 } ? book.StyleAt(row.Style) : usual[c];
                if (ruled)
                {
                    (style, block.Extras[r, c]) = rules.Apply(block.Rows[r], block.Columns[c], cell ?? default, style);
                }

                block.Styles[r, c] = style;
            }
        }
    }

    private void Colors(DrawnPage page, Block block)
    {
        // Cells of one colour that touch become one box: separate ones show thin gaps on screens.
        var done = new List<(SKRect Area, SKColor Color)>();
        var open = new Dictionary<(float Left, float Right, SKColor Color), int>();
        for (var r = 0; r < block.Rows.Length; r++)
        {
            var next = new Dictionary<(float Left, float Right, SKColor Color), int>();
            var merges = sizes.HasMerges(block.Rows[r]);
            for (var c = 0; c < block.Columns.Length;)
            {
                var color = Fill(r, c, merges);
                var end = c + 1;
                while (end < block.Columns.Length && Fill(r, end, merges) == color)
                {
                    end++;
                }

                if (color is { Alpha: > 0 } fill && fill != SKColors.White)
                {
                    var place = Rect(block, new CellArea(block.Rows[r], block.Columns[c], block.Rows[r], block.Columns[end - 1]));
                    var key = (place.Left, place.Right, fill);
                    if (open.TryGetValue(key, out var above))
                    {
                        done[above] = (new SKRect(place.Left, done[above].Area.Top, place.Right, place.Bottom), fill);
                        next[key] = above;
                    }
                    else
                    {
                        next[key] = done.Count;
                        done.Add((place, fill));
                    }
                }

                c = end;
            }

            open = next;
        }

        for (var r = 0; r < block.Rows.Length; r++)
        {
            for (var c = 0; c < block.Columns.Length; c++)
            {
                if (block.Extras[r, c] is { To: > 0 } bar)
                {
                    var place = Rect(block, new CellArea(block.Rows[r], block.Columns[c], block.Rows[r], block.Columns[c]));
                    place.Inflate(-1, -1);
                    DrawBar(page, new SKRect(place.Left + (place.Width * bar.From), place.Top, place.Left + (place.Width * bar.To), place.Bottom), bar);
                }
            }
        }

        if (done.Count > 0)
        {
            var all = done.ToArray();
            page.Add(canvas =>
            {
                using var paint = new SKPaint { IsAntialias = true };
                foreach (var (area, color) in all)
                {
                    paint.Color = color;
                    canvas.DrawRect(area, paint);
                }
            });
        }

        SKColor? Fill(int r, int c, bool merges)
        {
            if (merges && sizes.Merge(block.Rows[r], block.Columns[c]) is { } merge && (merge.Row != block.Rows[r] || merge.Column != block.Columns[c]))
            {
                return StyleAt(block, merge.Row, merge.Column).Fill;
            }

            return block.Styles[r, c].Fill;
        }
    }

    private static void DrawBar(DrawnPage page, SKRect area, CellExtra bar) => page.Add(canvas =>
    {
        using var shade = bar.Gradient ? SKShader.CreateLinearGradient(new SKPoint(area.Left, 0), new SKPoint(area.Right, 0), [bar.Bar, XlsxStyles.Mix(bar.Bar, SKColors.White, 0.85f)], SKShaderTileMode.Clamp) : null;
        using var paint = new SKPaint { Color = bar.Bar, Shader = shade, IsAntialias = true };
        canvas.DrawRect(area, paint);
    });

    private CellStyle StyleAt(Block block, int row, int column)
    {
        var (r, c) = (Array.BinarySearch(block.Rows, row), Array.BinarySearch(block.Columns, column));
        if (r >= 0 && c >= 0)
        {
            return block.Styles[r, c];
        }

        var line = sheet.Find(row);
        var cell = line is not null && line.Find(column) is var at and >= 0 ? line.Cells[at] : new SheetCell(column, Workbook.StyleOf(sheet, line, column));
        return rules.Covers(row) ? rules.Apply(row, column, cell, book.StyleAt(cell.Style)).Style : book.StyleAt(cell.Style);
    }

    private void Grid(DrawnPage page, Block block)
    {
        var points = new List<SKPoint>();
        var color = new SKColor(0xB0, 0xB0, 0xB0);
        for (var r = 0; r < block.Rows.Length; r++)
        {
            for (var c = 0; c < block.Columns.Length; c++)
            {
                var place = Rect(block, new CellArea(block.Rows[r], block.Columns[c], block.Rows[r], block.Columns[c]));
                var merge = sizes.Merge(block.Rows[r], block.Columns[c]);
                if (merge is null || merge.Value.LastRow == block.Rows[r])
                {
                    points.AddRange([new SKPoint(place.Left, place.Bottom), new SKPoint(place.Right, place.Bottom)]);
                }

                if (merge is null || merge.Value.LastColumn == block.Columns[c])
                {
                    var side = sheet.RightToLeft ? place.Left : place.Right;
                    points.AddRange([new SKPoint(side, place.Top), new SKPoint(side, place.Bottom)]);
                }
            }
        }

        var last = Rect(block, block.Area);
        points.AddRange([new SKPoint(last.Left, last.Top), new SKPoint(last.Right, last.Top), new SKPoint(sheet.RightToLeft ? last.Right : last.Left, last.Top), new SKPoint(sheet.RightToLeft ? last.Right : last.Left, last.Bottom)]);
        var all = points.ToArray();
        page.Add(canvas =>
        {
            using var paint = new SKPaint { Color = color, StrokeWidth = 0.35f, IsAntialias = true, Style = SKPaintStyle.Stroke };
            canvas.DrawPoints(SKPointMode.Lines, all, paint);
        });
    }

    private void Lines(DrawnPage page, Block block)
    {
        var (rows, columns) = (block.Rows.Length, block.Columns.Length);
        var flat = new CellLine[rows + 1, columns];
        var tall = new CellLine[rows, columns + 1];
        var slant = new List<(SKPoint From, SKPoint To, CellLine Line)>();
        var any = false;
        for (var r = 0; r < rows; r++)
        {
            var merges = sizes.HasMerges(block.Rows[r]);
            for (var c = 0; c < columns; c++)
            {
                var style = block.Styles[r, c];
                if (!style.HasLines)
                {
                    continue;
                }

                any = true;
                var merge = merges ? sizes.Merge(block.Rows[r], block.Columns[c]) : null;
                if (merge is null || merge.Value.Row == block.Rows[r])
                {
                    Strong(ref flat[r, c], style.Top);
                }

                if (merge is null || merge.Value.LastRow == block.Rows[r])
                {
                    Strong(ref flat[r + 1, c], style.Bottom);
                }

                if (merge is null || merge.Value.Column == block.Columns[c])
                {
                    Strong(ref tall[r, c], style.Left);
                }

                if (merge is null || merge.Value.LastColumn == block.Columns[c])
                {
                    Strong(ref tall[r, c + 1], style.Right);
                }

                if ((style.Falling.Kind != LineKind.None || style.Rising.Kind != LineKind.None) && (merge is null || (merge.Value.Row == block.Rows[r] && merge.Value.Column == block.Columns[c])))
                {
                    var place = Rect(block, merge ?? new CellArea(block.Rows[r], block.Columns[c], block.Rows[r], block.Columns[c]));
                    slant.Add((new SKPoint(place.Left, place.Top), new SKPoint(place.Right, place.Bottom), style.Falling));
                    slant.Add((new SKPoint(place.Left, place.Bottom), new SKPoint(place.Right, place.Top), style.Rising));
                }
            }
        }

        if (!any)
        {
            return;
        }

        var lines = slant.Where(s => s.Line.Kind != LineKind.None).ToList();
        for (var r = 0; r <= rows; r++)
        {
            for (var c = 0; c < columns;)
            {
                var line = flat[r, c];
                var end = c + 1;
                while (end < columns && flat[r, end] == line)
                {
                    end++;
                }

                if (line.Kind != LineKind.None)
                {
                    var place = Rect(block, new CellArea(block.Rows[Math.Min(r, rows - 1)], block.Columns[c], block.Rows[Math.Min(r, rows - 1)], block.Columns[end - 1]));
                    var y = r == rows ? place.Bottom : place.Top;
                    lines.Add((new SKPoint(place.Left, y), new SKPoint(place.Right, y), line));
                }

                c = end;
            }
        }

        for (var c = 0; c <= columns; c++)
        {
            for (var r = 0; r < rows;)
            {
                var line = tall[r, c];
                var end = r + 1;
                while (end < rows && tall[end, c] == line)
                {
                    end++;
                }

                if (line.Kind != LineKind.None)
                {
                    var place = Rect(block, new CellArea(block.Rows[r], block.Columns[Math.Min(c, columns - 1)], block.Rows[end - 1], block.Columns[Math.Min(c, columns - 1)]));
                    var x = c == columns != sheet.RightToLeft ? place.Right : place.Left;
                    lines.Add((new SKPoint(x, place.Top), new SKPoint(x, place.Bottom), line));
                }

                r = end;
            }
        }

        var groups = lines.GroupBy(l => l.Line).Select(g => (Line: g.Key, Points: g.SelectMany(l => l.Line.Kind == LineKind.Double ? Twice(l.From, l.To) : [l.From, l.To]).ToArray())).OrderBy(g => g.Line.Thick).ToArray();
        page.Add(canvas =>
        {
            foreach (var (line, points) in groups)
            {
                using var effect = Dashes(line.Kind) is { } dashes ? SKPathEffect.CreateDash(dashes, 0) : null;
                using var paint = new SKPaint
                {
                    Color = line.Color,
                    StrokeWidth = line.Kind == LineKind.Double ? 0.6f : line.Thick,
                    IsAntialias = true,
                    Style = SKPaintStyle.Stroke,
                    PathEffect = effect,

                    // Corners of full lines have to close.
                    StrokeCap = effect is null ? SKStrokeCap.Square : SKStrokeCap.Butt,
                };
                if (effect is null)
                {
                    canvas.DrawPoints(SKPointMode.Lines, points, paint);
                    continue;
                }

                for (var i = 0; i + 1 < points.Length; i += 2)
                {
                    canvas.DrawLine(points[i], points[i + 1], paint);
                }
            }
        });

        static void Strong(ref CellLine line, CellLine other)
        {
            if (other.Kind != LineKind.None && (line.Kind == LineKind.None || other.Thick > line.Thick))
            {
                line = other;
            }
        }

        static SKPoint[] Twice(SKPoint a, SKPoint b)
        {
            var (dx, dy) = Math.Abs(a.Y - b.Y) < 0.01f ? (0f, 0.8f) : (0.8f, 0f);
            return [new(a.X - dx, a.Y - dy), new(b.X - dx, b.Y - dy), new(a.X + dx, a.Y + dy), new(b.X + dx, b.Y + dy)];
        }
    }

    private static float[]? Dashes(LineKind kind) => kind switch
    {
        LineKind.Hair => [0.5f, 0.75f],
        LineKind.Dotted => [0.75f, 1.5f],
        LineKind.Dashed => [2.25f, 1.5f],
        LineKind.DashDot => [6, 2.25f, 2.25f, 2.25f],
        LineKind.DashDotDot => [6, 2.25f, 2.25f, 2.25f, 2.25f, 2.25f],
        LineKind.MediumDashed => [6.75f, 2.25f],
        LineKind.MediumDashDot or LineKind.SlantDashDot => [6.75f, 2.25f, 2.25f, 2.25f],
        LineKind.MediumDashDotDot => [6.75f, 2.25f, 2.25f, 2.25f, 2.25f, 2.25f],
        _ => null,
    };

    private void Words(DrawnPage page, Block block, int r)
    {
        var index = block.Rows[r];
        if (targets.Count > 0)
        {
            foreach (var c in block.Columns)
            {
                if (targets.Contains((number, index, c)))
                {
                    var place = Rect(block, new CellArea(index, c, index, c));
                    page.Name(Name((number, index, c)), place.Left, place.Top);
                }
            }
        }

        if (sizes.HasMerges(index))
        {
            // Merged cells that start on another page still show their part here.
            foreach (var merge in block.Columns.Select(c => sizes.Merge(index, c)).OfType<CellArea>().Distinct())
            {
                if ((merge.Row == index || (merge.Row < index && r == 0)) && sheet.Cell(merge.Row, merge.Column) is { Kind: not CellKind.Empty } first)
                {
                    var c = Array.IndexOf(block.Columns, merge.Column);
                    One(page, block, merge.Row, first, StyleAt(block, merge.Row, merge.Column), c >= 0 && merge.Row == index ? block.Extras[r, c] : null, merge, null);
                }
            }
        }

        if (sheet.Find(index) is not { } row)
        {
            return;
        }

        var from = row.From(block.Area.Column);
        var to = row.From(block.Area.LastColumn + 1);

        // Long words of the nearest cells outside can reach into this page.
        for (var i = from - 1; i >= 0; i--)
        {
            if (Full(row.Cells[i]))
            {
                Take(i, true);
                break;
            }
        }

        for (var i = from; i < to; i++)
        {
            if (Full(row.Cells[i]))
            {
                Take(i, false);
            }
        }

        for (var i = to; i < row.Cells.Count; i++)
        {
            if (Full(row.Cells[i]))
            {
                Take(i, true);
                break;
            }
        }

        void Take(int i, bool outside)
        {
            var cell = row.Cells[i];
            if (sizes.Width(cell.Column) == 0 || (sizes.HasMerges(index) && sizes.Merge(index, cell.Column) is not null) || (outside && cell.Kind != CellKind.Text))
            {
                return;
            }

            var c = outside ? -1 : Array.BinarySearch(block.Columns, cell.Column);
            One(page, block, index, cell, c >= 0 ? block.Styles[r, c] : StyleAt(block, index, cell.Column), c >= 0 ? block.Extras[r, c] : null, new CellArea(index, cell.Column, index, cell.Column), row);
        }
    }

    private static bool Full(in SheetCell cell) => cell.Kind != CellKind.Empty && (cell.Kind != CellKind.Text || cell.Text.Length > 0);

    /// <param name="row">Null for merged cells, whose words don't leave them.</param>
    private void One(DrawnPage page, Block block, int index, in SheetCell cell, CellStyle style, CellExtra? extra, CellArea area, SheetRow? row)
    {
        var place = Rect(block, area);
        if (extra is { Icon: >= 0 })
        {
            RuleIcons.Draw(page, extra, place, style.Font.Size);
        }

        if (extra is { ShowValue: false } || (!sheet.ShowZeros && cell is { Kind: CellKind.Number, Number: 0 }))
        {
            return;
        }

        var shown = book.Show(cell, style.Format);
        var look = shown.Color is { } color ? style.Font with { Color = color } : style.Font;
        var text = shown.Text;
        if (text.Length == 0)
        {
            return;
        }

        var across = style.Across;
        var toLeft = style.RightToLeft ?? (cell.Kind == CellKind.Text && CellWords.IsRightToLeft(text));
        if (across == Across.General)
        {
            across = cell.Kind switch
            {
                // Numbers in cells meant for text stand where text does.
                CellKind.Number when style.Format == "@" => Across.Left,
                CellKind.Number => sheet.RightToLeft ? Across.Left : Across.Right,
                CellKind.Flag or CellKind.Error => Across.Center,
                _ when style.Turn is 90 or -90 || style.Stacked => Across.Left,
                _ => toLeft || sheet.RightToLeft ? Across.Right : Across.Left,
            };
        }

        var limit = new SKRect(block.X, block.Y, block.X + block.Wide, block.Y + (float)(sizes.Top(block.Area.LastRow + 1) - sizes.Top(block.Area.Row)));
        if (style.Stacked)
        {
            Stack(page, text, look, style, place, limit, across);
            return;
        }

        if (style.Turn != 0)
        {
            Turned(page, cell, text, look, style, place, limit, across);
            return;
        }

        var indent = across is Across.Left or Across.Right or Across.Distributed ? style.Indent * Indent : 0;
        var (left, right) = (place.Left + Pad + (across == Across.Left ? indent : 0) + (extra is { Icon: >= 0 } && across == Across.Left ? style.Font.Size + 2 : 0), place.Right - Pad - (across == Across.Right ? indent : 0));
        var room = Math.Max(1, right - left);
        if (cell.Kind == CellKind.Text && (style.Wrap || across is Across.Justify or Across.Distributed) && across != Across.Fill)
        {
            Paragraph(page, cell, text, look, style, place, limit, across, left, room);
            return;
        }

        if (across == Across.Fill && CellWords.Width(text, look) is > 0.5f and var once)
        {
            text = string.Concat(Enumerable.Repeat(text, (int)Math.Clamp(room / once, 1, 500)));
            across = Across.Left;
        }

        if (shown.Fill >= 0)
        {
            Spread(page, shown, look, style, place, limit, left, room);
            return;
        }

        var line = cell.Rich is { } rich && text == rich.Text ? Joined(rich, look) : CellWords.Lines(text, look, null)[0];
        var narrow = 1f;
        if (line.Width > room && cell.Kind != CellKind.Text)
        {
            (line, narrow) = Tight(cell, style, look, line, room, shown.TooLong);
        }
        else if (line.Width > room && style.Shrink)
        {
            look = look with { Size = Math.Max(1, look.Size * room / line.Width) };
            line = CellWords.Lines(text, look, null)[0];
        }

        var (from, to) = (place.Left, place.Right);
        if (across == Across.CenterAcross && row is not null)
        {
            // The words stand in the middle of this cell and the empty ones after it that ask for the same.
            var last = area.LastColumn + 1;
            while (last < sizes.Columns && !Taken(row, last) && StyleAt(block, index, last).Across == Across.CenterAcross)
            {
                last++;
            }

            var whole = Rect(block, new CellArea(index, area.Column, index, last - 1));
            (from, to) = (whole.Left, whole.Right);
            (left, right, across) = (from + Pad, to - Pad, Across.Center);
        }

        var width = line.Width * narrow;
        var x = across switch
        {
            Across.Right => right - width,
            Across.Center or Across.CenterAcross => ((left + right) / 2) - (width / 2),
            _ => left,
        };
        if (cell.Kind == CellKind.Text && row is not null && (x < from || x + width > to))
        {
            (from, to) = Reach(block, row, area.Column, from, to, x, x + width);
        }

        var clip = new SKRect(Math.Max(from, limit.Left), Math.Max(place.Top, limit.Top), Math.Min(to, limit.Right), Math.Min(place.Bottom, limit.Bottom));
        if (clip.Width <= 0 || clip.Height <= 0 || x > clip.Right || x + width < clip.Left)
        {
            return;
        }

        var baseline = Baseline(style.Upright, place, line.Up, line.Down, line.Height);
        Clipped(page, clip, x < clip.Left - 0.5f || x + width > clip.Right + 0.5f || line.Up + line.Down > place.Height * 1.3f, () => line.Draw(page, x, baseline, narrow));
    }

    /// <summary>Fewer decimals first, then slightly narrower letters, and only then ####.</summary>
    private (WordLine Line, float Narrow) Tight(in SheetCell cell, CellStyle style, Look look, WordLine line, float room, bool never)
    {
        if (cell.Kind is CellKind.Flag or CellKind.Error)
        {
            return (line, Math.Max(0.6f, room / line.Width));
        }

        if (!never && NumberCode.Get(style.Format).IsGeneral)
        {
            if (line.Width * Narrowest <= room && line.Width <= room * 1.03f)
            {
                return (line, room / line.Width);
            }

            for (var most = 10; most > 0; most--)
            {
                var shorter = NumberCode.Usual(cell.Number, book.Culture, most);
                if (CellWords.Width(shorter, look) <= room)
                {
                    return (CellWords.Lines(shorter, look, null)[0], 1);
                }
            }
        }

        if (!never && line.Width * Narrowest <= room)
        {
            return (line, room / line.Width);
        }

        var one = Math.Max(0.5f, CellWords.Width("#", look));
        return (CellWords.Lines(new string('#', (int)Math.Clamp(room / one, 1, 255)), look, null)[0], 1);
    }

    private static WordLine Joined(RichText rich, Look look) => CellWords.Lines([.. rich.Parts.Select(p => new TextPiece(p.Text.Replace("\n", string.Empty, StringComparison.Ordinal), p.Look ?? look))], look, null)[0];

    private static float Baseline(Upright upright, SKRect place, float up, float down, float height) => upright switch
    {
        Upright.Top => place.Top + 0.75f + up,
        Upright.Center or Upright.Justify => place.MidY - (height / 2) + up,
        _ => Math.Max(place.Bottom - 0.75f - down, Math.Min(place.Top + up, place.Bottom - down)),
    };

    private static void Clipped(DrawnPage page, SKRect clip, bool needed, Action draw)
    {
        if (needed)
        {
            page.Clip(clip);
        }

        draw();
        if (needed)
        {
            page.Restore();
        }
    }

    private bool Taken(SheetRow row, int column) => (row.Find(column) is var at and >= 0 && Full(row.Cells[at])) || (sizes.HasMerges(row.Index) && sizes.Merge(row.Index, column) is not null);

    /// <summary>How far words may run over the empty cells next to them.</summary>
    private (float From, float To) Reach(Block block, SheetRow row, int column, float from, float to, float left, float right)
    {
        var step = sheet.RightToLeft ? -1 : 1;
        for (var c = column + step; to < right && c >= 0 && c < sizes.Columns && !Taken(row, c); c += step)
        {
            to += sizes.Width(c);
        }

        for (var c = column - step; from > left && c >= 0 && c < sizes.Columns && !Taken(row, c); c -= step)
        {
            from -= sizes.Width(c);
        }

        // At the edge of a page with nothing behind it, there is no reason to cut words off.
        return (from, to >= block.X + block.Wide - 0.1f && right - to < 3 ? right : to);
    }

    private static void Paragraph(DrawnPage page, in SheetCell cell, string text, Look look, CellStyle style, SKRect place, SKRect limit, Across across, float left, float room)
    {
        var justify = across is Across.Justify or Across.Distributed;
        var parts = cell.Rich;
        List<WordLine> Set(float wider) => parts is { } rich && text == rich.Text
            ? CellWords.Lines([.. rich.Parts.Select(p => new TextPiece(p.Text, p.Look ?? look))], look, room, justify, wider)
            : CellWords.Lines(text, look, room, justify, wider);

        // Excel measures words on the screen, where they are a little narrower. If the row has no place for the extra line, make them fit as they did there.
        var lines = Set(1);
        if (!justify && lines.Count > 1 && lines.Sum(l => l.Height) > place.Height + 1 && Set(1.08f) is var tighter && tighter.Count < lines.Count)
        {
            lines = tighter;
        }

        if (style.Shrink)
        {
            for (var i = 0; i < 12 && lines.Sum(l => l.Height) > place.Height; i++)
            {
                look = look with { Size = look.Size * 0.93f };
                lines = Set(1);
            }
        }

        var pitch = lines.Count == 1 ? lines[0].Height : Math.Clamp((place.Height - 1) / lines.Count, lines.Max(l => l.Height), Math.Max(lines.Max(l => l.Height), CellWords.LineHeight(look)));
        if (style.Upright == Upright.Justify && lines.Count > 1)
        {
            pitch = Math.Max(pitch, (place.Height - lines[0].Height) / (lines.Count - 1));
        }

        var height = pitch * lines.Count;
        var y = style.Upright switch
        {
            Upright.Top or Upright.Justify => place.Top + 0.75f,
            Upright.Center => Math.Max(place.Top, place.MidY - (height / 2)),
            _ => Math.Max(place.Top, place.Bottom - 0.75f - height),
        };
        var clip = SKRect.Intersect(place, limit);
        if (clip.Width <= 0 || clip.Height <= 0)
        {
            return;
        }

        var over = height > place.Height + 0.5f || place.Top < limit.Top - 0.1f || place.Bottom > limit.Bottom + 0.1f || place.Left < limit.Left - 0.1f || place.Right > limit.Right + 0.1f || lines.Exists(l => l.Width > room * 1.1f);
        Clipped(page, clip, over, () =>
        {
            foreach (var line in lines)
            {
                if (y > clip.Bottom)
                {
                    break;
                }

                var narrow = line.Width > room + 0.5f ? Math.Max(0.9f, room / line.Width) : 1;
                var width = line.Width * narrow;
                var x = across switch { Across.Right => left + room - width, Across.Center or Across.CenterAcross => left + ((room - width) / 2), _ => left };
                line.Draw(page, x, y + ((pitch - line.Height) / 2) + line.Up, narrow);
                y += pitch;
            }
        });
    }

    /// <summary>A letter that is repeated fills the gap, such as between a currency and its number.</summary>
    private static void Spread(DrawnPage page, ShownText shown, Look look, CellStyle style, SKRect place, SKRect limit, float left, float room)
    {
        var (before, after) = (shown.Text[..shown.Fill], shown.Text[shown.Fill..]);
        var first = CellWords.Lines(before, look, null)[0];
        var last = CellWords.Lines(after, look, null)[0];
        var clip = SKRect.Intersect(place, limit);
        if (clip.Width <= 0 || clip.Height <= 0)
        {
            return;
        }

        if ((first.Width + last.Width) * Narrowest > room)
        {
            var one = Math.Max(0.5f, CellWords.Width("#", look));
            var full = CellWords.Lines(new string('#', (int)Math.Clamp(room / one, 1, 255)), look, null)[0];
            Clipped(page, clip, false, () => full.Draw(page, left, Baseline(style.Upright, place, full.Up, full.Down, full.Height), 1));
            return;
        }

        var narrow = Math.Min(1, room / Math.Max(0.1f, first.Width + last.Width));
        var baseline = Baseline(style.Upright, place, last.Up, last.Down, last.Height);
        var gap = room - ((first.Width + last.Width) * narrow);
        Clipped(page, clip, clip != place, () =>
        {
            if (before.Trim().Length > 0)
            {
                first.Draw(page, left, baseline, narrow);
            }

            if (shown.With != ' ' && CellWords.Width(shown.With.ToString(), look) is > 0.3f and var wide && gap > wide)
            {
                CellWords.Lines(new string(shown.With, (int)Math.Min(500, gap / wide)), look, null)[0].Draw(page, left + first.Width, baseline, 1);
            }

            if (after.Trim().Length > 0)
            {
                last.Draw(page, left + room - (last.Width * narrow), baseline, narrow);
            }
        });
    }

    private static void Turned(DrawnPage page, in SheetCell cell, string text, Look look, CellStyle style, SKRect place, SKRect limit, Across across)
    {
        var angle = style.Turn * MathF.PI / 180;
        var (sin, cos) = (MathF.Abs(MathF.Sin(angle)), MathF.Abs(MathF.Cos(angle)));
        var length = style.Turn is 90 or -90 ? place.Height - 2 : (place.Height - 2) / Math.Max(0.2f, sin);
        var lines = cell.Rich is { } rich && text == rich.Text ? CellWords.Lines([.. rich.Parts.Select(p => new TextPiece(p.Text, p.Look ?? look))], look, style.Wrap ? Math.Max(5, length) : null)
            : CellWords.Lines(text, look, style.Wrap ? Math.Max(5, length) : null);
        var (width, height) = (lines.Max(l => l.Width), lines.Sum(l => l.Height));
        var (boxWide, boxTall) = ((width * cos) + (height * sin), (width * sin) + (height * cos));
        var x = across switch
        {
            Across.Right => place.Right - Pad - (boxWide / 2),
            Across.Center or Across.CenterAcross or Across.Justify or Across.Distributed => place.MidX,
            _ => place.Left + Pad + (boxWide / 2),
        };
        var y = style.Upright switch
        {
            Upright.Top => place.Top + 1 + (boxTall / 2),
            Upright.Center or Upright.Justify => place.MidY,
            _ => place.Bottom - 1 - (boxTall / 2),
        };

        // Slanted words may lean over the next cells, but not out of the page.
        var clip = SKRect.Intersect(style.Turn is 90 or -90 ? place : new SKRect(place.Left - 200, place.Top, place.Right + 200, place.Bottom), limit);
        if (clip.Width <= 0 || clip.Height <= 0)
        {
            return;
        }

        var side = style.Across is Across.General && style.Turn > 0 && style.Turn < 90 ? 0f : 0.5f;
        page.Clip(clip);
        page.Save(SKMatrix.CreateRotationDegrees(-style.Turn, x, y));
        var top = y - (height / 2);
        foreach (var line in lines)
        {
            line.Draw(page, x - (width / 2) + ((width - line.Width) * (lines.Count > 1 ? side : 0)), top + line.Up, 1);
            top += line.Height;
        }

        page.Restore();
        page.Restore();
    }

    private static void Stack(DrawnPage page, string text, Look look, CellStyle style, SKRect place, SKRect limit, Across across)
    {
        var letters = text.EnumerateRunes().Where(r => r.Value >= ' ').Take(500).Select(r => CellWords.Lines(r.ToString(), look, null)[0]).ToList();
        var height = letters.Sum(l => l.Height);
        var y = style.Upright switch { Upright.Top => place.Top + 1, Upright.Center or Upright.Justify => place.MidY - (height / 2), _ => place.Bottom - 1 - height };
        var clip = SKRect.Intersect(place, limit);
        if (clip.Width <= 0 || clip.Height <= 0 || letters.Count == 0)
        {
            return;
        }

        var wide = letters.Max(l => l.Width);
        var middle = across switch { Across.Left => place.Left + Pad + (wide / 2), Across.Right => place.Right - Pad - (wide / 2), _ => place.MidX };
        page.Clip(clip);
        foreach (var letter in letters)
        {
            letter.Draw(page, middle - (letter.Width / 2), y + letter.Up, 1);
            y += letter.Height;
        }

        page.Restore();
    }
}
