using ConvertUltimator.Core.Converters.Documents.Layout;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Sheets;

/// <summary>Cuts a workbook into pages the way Excel prints it.</summary>
internal static class SheetPrinter
{
    /// <summary>More pages than anyone reads, and more than fit in memory.</summary>
    private const int MostPages = 10_000;

    /// <summary>Smaller than this, text is hard to read on paper.</summary>
    private const float LeastScale = 0.6f;

    /// <summary>Up to this many rows aren't left alone on a last page when a slightly smaller size avoids it.</summary>
    private const int FewRows = 3;

    /// <summary>From this size on there is no reason to turn the paper.</summary>
    private const float GoodScale = 0.65f;

    public static void WritePdf(Workbook book, string output, string? fileName, IProgress<double>? progress, CancellationToken ct)
    {
        var pages = Pages(book, fileName, ct);
        PdfPress.Write(pages, output, book.Title, book.Author, progress, ct);
    }

    /// <param name="fileName">Stands in headers that ask for it.</param>
    public static List<DrawnPage> Pages(Workbook book, string? fileName, CancellationToken ct)
    {
        var plans = new List<Plan>();
        var count = 0;
        for (var i = 0; i < book.Sheets.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (!book.Sheets[i].Hidden && Make(book, book.Sheets[i], i, ct) is { } plan)
            {
                plans.Add(plan);
                count += plan.Pages.Count;
                if (count > MostPages)
                {
                    throw new ConversionException($"This workbook would need more than {MostPages:N0} pages, so choose CSV or Excel instead.");
                }
            }
        }

        var targets = book.Sheets.SelectMany((s, i) => s.Links.Select(l => CellPainter.Inside(book, l.Target, i))).OfType<(int, int, int)>().ToHashSet();
        var pages = new List<DrawnPage>();
        var number = 1;
        foreach (var plan in plans)
        {
            number = plan.Print.FirstPage ?? number;
            var painter = new CellPainter(book, plan.Sheet, plan.Sizes, new RuleBook(book, plan.Sheet), plan.Number, targets);
            for (var i = 0; i < plan.Pages.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                pages.Add(Draw(book, plan, painter, i, new HeaderText.Facts(number++, count, plan.Sheet.Name, fileName, DateTime.Now, book.Culture)));
            }
        }

        if (pages.Count == 0)
        {
            pages.Add(new DrawnPage(PrintSettings.A4Width, PrintSettings.A4Height));
        }

        return pages;
    }

    private static DrawnPage Draw(Workbook book, Plan plan, CellPainter painter, int index, HeaderText.Facts facts)
    {
        var (print, sizes, area) = (plan.Print, plan.Sizes, plan.Pages[index]);
        var (width, height) = print.Landscape ? (Math.Max(print.Width, print.Height), Math.Min(print.Width, print.Height)) : (print.Width, print.Height);
        var page = new DrawnPage(width, height);
        var titleRows = print.TitleRows is { } rows && area.Row > rows.First ? new CellArea(rows.First, 0, Math.Min(rows.Last, area.Row - 1), 0) : (CellArea?)null;
        var titleColumns = print.TitleColumns is { } columns && area.Column > columns.First ? new CellArea(0, columns.First, 0, Math.Min(columns.Last, area.Column - 1)) : (CellArea?)null;
        var headWide = print.Headings ? CellWords.Width((area.LastRow + 1).ToString(), Heading(book)) + 8 : 0;
        var headTall = print.Headings ? plan.Sheet.DefaultHeight : 0;
        var left = headWide + (titleColumns is { } tc ? sizes.Left(tc.LastColumn + 1) - sizes.Left(tc.Column) : 0);
        var top = headTall + (titleRows is { } tr ? (float)(sizes.Top(tr.LastRow + 1) - sizes.Top(tr.Row)) : 0);
        var wide = left + sizes.Left(area.LastColumn + 1) - sizes.Left(area.Column);
        var tall = top + (float)(sizes.Top(area.LastRow + 1) - sizes.Top(area.Row));

        var scale = plan.Scale;
        var x = print.CenterAcross ? print.Left + (((width - print.Left - print.Right) - (wide * scale)) / 2) : plan.Sheet.RightToLeft ? width - print.Right - (wide * scale) : print.Left;
        var y = print.CenterDown ? print.Top + Math.Max(0, ((height - print.Top - print.Bottom) - (tall * scale)) / 2) : print.Top;
        page.Save(new SKMatrix(scale, 0, x, 0, scale, y, 0, 0, 1));
        var side = plan.Sheet.RightToLeft;
        var bodyAt = side ? 0 : left;
        var titleAt = side ? wide - left : headWide;
        if (titleRows is { } r)
        {
            painter.Draw(page, r with { Column = area.Column, LastColumn = area.LastColumn }, bodyAt, headTall);
            if (titleColumns is { } both)
            {
                painter.Draw(page, new CellArea(r.Row, both.Column, r.LastRow, both.LastColumn), titleAt, headTall);
            }
        }

        if (titleColumns is { } c)
        {
            painter.Draw(page, c with { Row = area.Row, LastRow = area.LastRow }, titleAt, top);
        }

        painter.Draw(page, area, bodyAt, top);
        if (print.Headings)
        {
            Headings(page, book, plan, area, bodyAt, top, headWide, headTall, side ? wide - headWide : 0);
        }

        page.Restore();
        Around(book, page, plan, index, facts, width, height);
        return page;
    }

    private static Look Heading(Workbook book) => book.Styles[0].Font with { Bold = false, Italic = false, Underline = false, Strike = false, Color = SKColors.Black };

    /// <summary>A, B, C over the columns and 1, 2, 3 before the rows.</summary>
    private static void Headings(DrawnPage page, Workbook book, Plan plan, CellArea area, float x, float y, float wide, float tall, float left)
    {
        var look = Heading(book);
        var line = new SKColor(0x80, 0x80, 0x80);
        for (var c = area.Column; c <= area.LastColumn; c++)
        {
            var width = plan.Sizes.Width(c);
            Box(CellUnits.ColumnName(c), SKRect.Create(x + (plan.Sheet.RightToLeft ? plan.Sizes.Left(area.LastColumn + 1) - plan.Sizes.Left(c + 1) : plan.Sizes.Left(c) - plan.Sizes.Left(area.Column)), 0, width, tall));
        }

        for (var r = area.Row; r <= area.LastRow; r++)
        {
            Box((r + 1).ToString(), SKRect.Create(left, y + (float)(plan.Sizes.Top(r) - plan.Sizes.Top(area.Row)), wide, plan.Sizes.Height(r)));
        }

        void Box(string text, SKRect place)
        {
            if (place.Width <= 0 || place.Height <= 0)
            {
                return;
            }

            var words = CellWords.Lines(text, look, null)[0];
            words.Draw(page, place.MidX - (words.Width / 2), place.MidY + ((words.Up - words.Down) / 2), 1);
            page.Line(place.Left, place.Top, place.Right, place.Top, 0.35f, line);
            page.Line(place.Left, place.Top, place.Left, place.Bottom, 0.35f, line);
            page.Line(place.Left, place.Bottom, place.Right, place.Bottom, 0.35f, line);
            page.Line(place.Right, place.Top, place.Right, place.Bottom, 0.35f, line);
        }
    }

    /// <summary>What stands above and below the cells.</summary>
    private static void Around(Workbook book, DrawnPage page, Plan plan, int index, HeaderText.Facts facts, float width, float height)
    {
        var print = plan.Print;
        var first = print.FirstDiffers && index == 0;
        var even = print.EvenDiffers && facts.Page % 2 == 0;
        Put(first ? print.FirstHeader : even ? print.EvenHeader : print.Header, false);
        Put(first ? print.FirstFooter : even ? print.EvenFooter : print.Footer, true);

        void Put(string? code, bool below)
        {
            var parts = HeaderText.Read(code, book.Styles[0].Font, facts);
            for (var i = 0; i < 3; i++)
            {
                if (parts[i].Count == 0)
                {
                    continue;
                }

                var room = Math.Max(10, width - print.Left - print.Right);
                var scale = print.HeaderScales && print.Chosen ? Math.Clamp(plan.Scale, 0.4f, 1.5f) : 1;
                var lines = new SetText(parts[i].Select(p => p is TextPiece text ? text with { Look = text.Look with { Size = text.Look.Size * scale } } : p), new Setting { Side = i switch { 0 => Side.Left, 1 => Side.Center, _ => Side.Right } }).Lines(room);
                var y = below ? height - print.FooterAt - lines.Sum(l => l.Height) : print.HeaderAt;
                foreach (var line in lines)
                {
                    line.Draw(page, print.Left, y);
                    y += line.Height;
                }
            }
        }
    }

    private static Plan? Make(Workbook book, WorkSheet sheet, int number, CancellationToken ct)
    {
        var sizes = new SheetSizes(book, sheet, ct);
        if (sizes.IsEmpty)
        {
            return null;
        }

        var used = new CellArea(0, 0, sizes.Rows - 1, sizes.Columns - 1);
        var print = sheet.Print;

        // A print area says how far to print, also where nothing is.
        List<CellArea> areas = print.Areas.Count > 0 ? [.. print.Areas.Select(a => new CellArea(a.Row, a.Column, Math.Min(a.LastRow, Math.Max(used.LastRow, Math.Min(a.LastRow, a.Row + 2000))), Math.Min(a.LastColumn, Math.Max(used.LastColumn, Math.Min(a.LastColumn, a.Column + 200)))))] : [used];
        if (print.TitleRows is { } rows && rows.Last >= sizes.Rows)
        {
            print = print with { TitleRows = rows.First < sizes.Rows ? (rows.First, sizes.Rows - 1) : null };
        }

        if (print.TitleColumns is { } columns && columns.Last >= sizes.Columns)
        {
            print = print with { TitleColumns = columns.First < sizes.Columns ? (columns.First, sizes.Columns - 1) : null };
        }

        var scale = print.Fit ? 1 : print.Scale;
        if (print.Fit)
        {
            scale = Fitting(print, sizes, areas);
            print = print with { RowBreaks = [], ColumnBreaks = [] };
        }
        else if (!print.Chosen)
        {
            (print, scale) = Choose(print, sizes, used);
            scale = Together(print, sizes, used, scale);
        }

        var pages = new List<CellArea>();
        foreach (var area in areas)
        {
            ct.ThrowIfCancellationRequested();
            var (across, down) = Cut(print, sizes, area, scale);
            if ((long)across.Count * down.Count > MostPages)
            {
                throw new ConversionException($"This workbook would need more than {MostPages:N0} pages, so choose CSV or Excel instead.");
            }

            pages.AddRange(print.OverFirst ? down.SelectMany(_ => across, (d, a) => new CellArea(d.First, a.First, d.Last, a.Last)) : across.SelectMany(_ => down, (a, d) => new CellArea(d.First, a.First, d.Last, a.Last)));
        }

        // Pages that only came about because cells far away have something in them say nothing.
        if (print.Areas.Count == 0 && pages.Count > 1)
        {
            var full = Full(book, sheet, sizes, pages);
            pages = [.. pages.Where((_, i) => full[i])];
        }

        return pages.Count == 0 ? null : new Plan(number, sheet, sizes, print, scale, pages);
    }

    /// <summary>Which of the pages have something on them.</summary>
    private static bool[] Full(Workbook book, WorkSheet sheet, SheetSizes sizes, List<CellArea> pages)
    {
        var full = new bool[pages.Count];
        var looks = book.Styles.ConvertAll(s => s.Shows);
        for (var i = 0; i < pages.Count; i++)
        {
            var page = pages[i];
            var at = sheet.Place(page.Row);
            for (var r = at < 0 ? ~at : at; !full[i] && r < sheet.Rows.Count && sheet.Rows[r].Index <= page.LastRow; r++)
            {
                full[i] = Shows(sheet.Rows[r], page);
            }

            if (!full[i])
            {
                var place = new SKRect(sizes.Left(page.Column), (float)sizes.Top(page.Row), sizes.Left(page.LastColumn + 1), (float)sizes.Top(page.LastRow + 1));
                full[i] = sheet.Items.Exists(item => SheetSizes.Reach(sizes.Place(item.Anchor))?.IntersectsWith(place) == true);
            }
        }

        return full;

        bool Shows(SheetRow row, CellArea page)
        {
            var at = row.Find(page.Column);
            var from = at < 0 ? ~at : at;
            for (var c = from; c < row.Cells.Count && row.Cells[c].Column <= page.LastColumn; c++)
            {
                if (row.Cells[c].Kind != CellKind.Empty || looks[row.Cells[c].Style])
                {
                    return true;
                }
            }

            // Long text can come from a cell before the page.
            for (var c = from - 1; c >= 0; c--)
            {
                if (row.Cells[c].Kind != CellKind.Empty)
                {
                    if (sizes.Spill(row, row.Cells[c]) > page.Column || (sizes.Merge(row.Index, row.Cells[c].Column) is { } merge && merge.LastColumn >= page.Column))
                    {
                        return true;
                    }

                    break;
                }
            }

            return row.Style > 0 && looks[row.Style];
        }
    }

    /// <summary>
    /// Nobody said how to print this sheet. One that is too wide is made smaller, as columns spread over many pages are hard to read.
    /// The paper is only turned when the file doesn't say which way it goes, and when that keeps more columns together.
    /// </summary>
    private static (PrintSettings Print, float Scale) Choose(PrintSettings print, SheetSizes sizes, CellArea used)
    {
        var wide = sizes.Left(used.LastColumn + 1);
        if (wide <= Room(print) + 0.5f)
        {
            return (print, 1);
        }

        var (scale, parts) = Shrink(print);
        if (print.DirectionKnown || print.Landscape || (parts == 1 && scale >= GoodScale))
        {
            return (print, scale);
        }

        var turned = print with { Landscape = true };
        var (other, fewer) = Shrink(turned);
        return fewer < parts || (fewer == 1 && parts == 1) ? (turned, other) : (print, scale);

        // Onto one page if it stays readable. If not, onto as few as that allows, with letters as large as fit those.
        (float Scale, int Parts) Shrink(PrintSettings p)
        {
            var room = Room(p);
            if (room / wide >= LeastScale)
            {
                return (Math.Min(1, room / wide), 1);
            }

            var count = Cut(p, sizes, used, LeastScale).Across.Count;
            for (var percent = 100; percent > LeastScale * 100; percent -= 5)
            {
                if (Cut(p, sizes, used, percent / 100f, count).Across.Count <= count)
                {
                    return (percent / 100f, count);
                }
            }

            return (LeastScale, count);
        }

        static float Room(PrintSettings p) => (p.Landscape ? Math.Max(p.Width, p.Height) : p.Width) - p.Left - p.Right;
    }

    private static float Together(PrintSettings print, SheetSizes sizes, CellArea used, float scale)
    {
        var down = Cut(print, sizes, used, scale).Down;
        if (down.Count > 1 && down[^1].Last - down[^1].First < FewRows)
        {
            for (var less = 0.01f; less < 0.055f && scale - less >= LeastScale - 0.02f; less += 0.01f)
            {
                if (Cut(print, sizes, used, scale - less).Down.Count < down.Count)
                {
                    return scale - less;
                }
            }
        }

        return scale;
    }

    private static float Fitting(PrintSettings print, SheetSizes sizes, List<CellArea> areas)
    {
        if (print.FitWide <= 0 && print.FitTall <= 0)
        {
            return 1;
        }

        // Breaks someone set don't count when a sheet has to fit.
        var free = print with { RowBreaks = [], ColumnBreaks = [] };
        for (var percent = 100; percent > 10; percent--)
        {
            var scale = percent / 100f;
            var fits = true;
            foreach (var area in areas)
            {
                var (across, down) = Cut(free, sizes, area, scale, Math.Max(print.FitWide, 0), Math.Max(print.FitTall, 0));
                fits &= (print.FitWide <= 0 || across.Count <= print.FitWide) && (print.FitTall <= 0 || down.Count <= print.FitTall);
            }

            if (fits)
            {
                return scale;
            }
        }

        return 0.1f;
    }

    /// <param name="mostWide">With more parts than this the answer is known to be no; 0 for no limit.</param>
    private static (List<(int First, int Last)> Across, List<(int First, int Last)> Down) Cut(PrintSettings print, SheetSizes sizes, CellArea area, float scale, int mostWide = 0, int mostTall = 0)
    {
        var (width, height) = print.Landscape ? (Math.Max(print.Width, print.Height), Math.Min(print.Width, print.Height)) : (print.Width, print.Height);
        var wide = Math.Max(36, width - print.Left - print.Right) / scale;
        var tall = Math.Max(36, height - print.Top - print.Bottom) / scale;
        if (print.Headings)
        {
            (wide, tall) = (wide - 40, tall - 15);
        }

        return (Parts(area.Column, area.LastColumn, c => sizes.Left(c), wide, print.TitleColumns, print.ColumnBreaks, mostWide), Parts(area.Row, area.LastRow, sizes.Top, tall, print.TitleRows, print.RowBreaks, mostTall));
    }

    private static List<(int First, int Last)> Parts(int first, int last, Func<int, double> start, double room, (int First, int Last)? titles, IReadOnlyList<int> breaks, int most)
    {
        var parts = new List<(int First, int Last)>();
        var next = 0;
        for (var from = first; from <= last;)
        {
            var free = room;
            if (titles is { } t && from > t.First)
            {
                var taken = start(Math.Min(t.Last + 1, from)) - start(t.First);
                free = taken < room * 0.75 ? room - taken : room;
            }

            while (next < breaks.Count && breaks[next] <= from)
            {
                next++;
            }

            var stop = next < breaks.Count ? Math.Min(last, breaks[next] - 1) : last;

            // The last one that ends before the room does.
            var limit = start(from) + free + 0.5;
            int low = from, high = stop;
            while (low < high)
            {
                var middle = (low + high + 1) / 2;
                if (start(middle + 1) <= limit)
                {
                    low = middle;
                }
                else
                {
                    high = middle - 1;
                }
            }

            parts.Add((from, low));
            from = low + 1;
            if ((most > 0 && parts.Count > most) || parts.Count > MostPages)
            {
                break;
            }
        }

        return parts;
    }

    /// <param name="Number">The place of the sheet in the workbook.</param>
    private sealed record Plan(int Number, WorkSheet Sheet, SheetSizes Sizes, PrintSettings Print, float Scale, List<CellArea> Pages);
}
