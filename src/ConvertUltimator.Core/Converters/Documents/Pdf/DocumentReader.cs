using System.Text;
using System.Text.RegularExpressions;

namespace ConvertUltimator.Core.Converters.Documents.Pdf;

/// <summary>Puts the pages together: headings, lists, headers and footers, and text that runs on over a page end.</summary>
internal static partial class DocumentReader
{
    [GeneratedRegex(@"\d+")]
    private static partial Regex Digits();

    [GeneratedRegex(@"^\W*(?:(?:page|seite|página|pagina|p\.|صفحة|صفحہ|第)\s*)?(\d{1,4})(?:\s*(?:/|of|de|von|sur|di|من|از)\s*(\d{1,4}))?\s*(?:页|頁|ページ)?\W*$", RegexOptions.IgnoreCase)]
    private static partial Regex PageNumber();

    public static async Task<PdfContent> ReadAsync(PdfSource source, bool pictures, IAppLog log, IProgress<double> progress, CancellationToken ct)
    {
        var raw = await source.ReadAsync(pictures, log, progress, ct).ConfigureAwait(false);
        var content = new PdfContent { Title = source.Title, Author = source.Author, ScannedPages = raw.Count(p => p.Scanned), HasRecognisedText = raw.Any(p => p.Recognised) };
        FindRepeats(raw, content);
        var areas = Areas(raw);

        var pages = new PageLayout[raw.Length];
        await Parallel.ForAsync(0, raw.Length, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount - 1, 1, 6) }, (i, _) =>
        {
            var (left, right) = areas[(Math.Round(raw[i].Width / 10), Math.Round(raw[i].Height / 10))];
            pages[i] = new PageComposer(raw[i], left, right, pictures).Compose();
            raw[i] = null!;
            return ValueTask.CompletedTask;
        }).ConfigureAwait(false);
        content.Pages.AddRange(pages);

        SetMargins(content);
        FindBody(content);
        FindFootnotes(content);
        JoinPages(content);
        ResolveHyphens(content);
        FindHeadings(content);
        FindLists(content);
        SetSpacing(content);
        return content;
    }

    /// <summary>The left and right edge of the text on pages of the same size.</summary>
    private static Dictionary<(double, double), (double Left, double Right)> Areas(RawPage[] pages) =>
        pages.GroupBy(p => (Math.Round(p.Width / 10), Math.Round(p.Height / 10))).ToDictionary(g => g.Key, g =>
        {
            var lefts = new List<double>();
            var rights = new List<double>();
            foreach (var page in g)
            {
                var solid = page.Glyphs.Where(x => !x.IsSpace).ToList();
                if (solid.Count > 0)
                {
                    lefts.Add(solid.Min(x => x.Left));
                    rights.Add(solid.Max(x => x.Right));
                }
            }

            var width = g.First().Width;
            if (lefts.Count == 0)
            {
                return (0.1 * width, 0.9 * width);
            }

            lefts.Sort();
            rights.Sort();
            var left = Math.Max(0, lefts[lefts.Count / 10]);
            var right = Math.Min(width, rights[rights.Count - 1 - (rights.Count / 10)]);

            // Short lines say nothing about the right margin; most pages have equal ones.
            return (left, left < 0.25 * width ? Math.Max(right, width - left - (right > width - left - 40 ? 40 : 0)) : right);
        });

    private sealed record EdgeLine(int Page, double Y, string Text, string Shape, List<Glyph> Glyphs, Line Line);

    /// <summary>Lines at the top and bottom that return on other pages are headers and footers.</summary>
    private static void FindRepeats(RawPage[] pages, PdfContent content)
    {
        if (pages.Length < 2)
        {
            return;
        }

        var tops = new List<EdgeLine>();
        var bottoms = new List<EdgeLine>();
        foreach (var page in pages)
        {
            if (page.Glyphs.Count == 0)
            {
                continue;
            }

            foreach (var (list, near) in new[] { (tops, page.Glyphs.Where(g => g.Baseline < 0.13 * page.Height)), (bottoms, page.Glyphs.Where(g => g.Baseline > 0.87 * page.Height)) })
            {
                foreach (var line in LineBuilder.Lines(near))
                {
                    // The repeated first row of a table is not a header of the page.
                    var y = line.Baseline - (0.3 * line.Size);
                    if (page.Vertical.Exists(v => v.From < y && v.To > y && v.At > line.Left - 40 && v.At < line.Right + 40))
                    {
                        continue;
                    }

                    line.Rtl = TextOrder.MostlyRtl(line.Glyphs.Select(g => g.Text));
                    var text = string.Concat(TextOrder.ToReadingOrder(line.Glyphs, line.Rtl).Select(g => g.Text));
                    list.Add(new EdgeLine(page.Number, list == tops ? line.Baseline : page.Height - line.Baseline, text, Digits().Replace(text, "#"), line.Glyphs, line));
                }
            }
        }

        (content.Header, content.HeaderTop) = Take(tops, true);
        (content.Footer, content.FooterBottom) = Take(bottoms, false);

        (Paragraph?, double) Take(List<EdgeLine> lines, bool top)
        {
            var kept = new List<(List<EdgeLine> Lines, bool Number)>();
            var numbers = lines.Select(l => (Line: l, Match: PageNumber().Match(l.Text))).Where(x => x.Match.Success)
                .GroupBy(x => (Offset: int.Parse(x.Match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) - x.Line.Page, Y: Math.Round(x.Line.Y / 6)))
                .Where(g => g.Select(x => x.Line.Page).Distinct().Count() >= Math.Max(2, 0.4 * pages.Length)).MaxBy(g => g.Count());
            if (numbers is not null)
            {
                kept.Add(([.. numbers.Select(x => x.Line)], true));
                content.FirstNumber = Math.Max(0, numbers.Key.Offset + 1);
            }

            foreach (var group in lines.Where(l => l.Shape.Any(char.IsLetter)).GroupBy(l => (l.Shape, Math.Round(l.Y / 4))))
            {
                var on = group.Select(l => l.Page).Distinct().Count();
                if (on >= Math.Max(2, Math.Min(3, 0.5 * pages.Length)) && !kept.Exists(k => k.Lines.Exists(l => group.Contains(l))))
                {
                    // Lines that only differ in a number must count along with the pages, or they are ordinary text.
                    var same = group.Select(l => l.Text).Distinct().Count() == 1;
                    if (same || Offset([.. group]) is not null)
                    {
                        kept.Add(([.. group], false));
                    }
                }
            }

            foreach (var line in kept.SelectMany(k => k.Lines))
            {
                var gone = new HashSet<Glyph>(line.Glyphs);
                var (from, to) = (line.Line.Baseline - (0.6 * line.Line.Size), line.Line.Baseline + (0.4 * line.Line.Size));
                pages[line.Page - 1].Glyphs.RemoveAll(g => gone.Contains(g) || (g.IsSpace && g.Baseline > from && g.Baseline < to));
            }

            var shown = kept.Where(k => k.Lines.Select(l => l.Page).Distinct().Count() * 2 >= pages.Length).OrderBy(k => top ? k.Lines[0].Y : -k.Lines[0].Y).ToList();
            if (shown.Count == 0)
            {
                return (null, 0);
            }

            var first = shown.Min(k => k.Lines.Min(l => l.Page));
            content.FirstPageDiffers |= first == 2;
            return (Edge(shown, pages[0].Width), Math.Max(12, shown.Min(k => k.Lines[0].Y - (top ? 0.8 * k.Lines[0].Line.Size : 0.2 * k.Lines[0].Line.Size))));
        }
    }

    /// <summary>The number in the text that grows by one with each page.</summary>
    private static (int Index, int Offset)? Offset(List<EdgeLine> lines)
    {
        var all = lines.ConvertAll(l => (l.Page, Numbers: Digits().Matches(l.Text)));
        for (var i = 0; i < all[0].Numbers.Count; i++)
        {
            var at = i;
            var offsets = all.Where(l => l.Numbers.Count > at && l.Numbers[at].Length < 6).Select(l => int.Parse(l.Numbers[at].Value, System.Globalization.CultureInfo.InvariantCulture) - l.Page).Distinct().ToList();
            if (offsets.Count == 1)
            {
                return (i, offsets[0]);
            }
        }

        return null;
    }

    /// <summary>One paragraph for everything in the header or footer, with a page number that counts by itself.</summary>
    private static Paragraph Edge(List<(List<EdgeLine> Lines, bool Number)> kept, double width)
    {
        var paragraph = new Paragraph { Size = 9 };
        foreach (var (lines, number) in kept)
        {
            var line = lines[^1];
            if (paragraph.Runs.Count > 0)
            {
                paragraph.Runs.Append("\n", paragraph.Runs[^1].Style);
            }

            var glyphs = TextOrder.ToReadingOrder(line.Glyphs, line.Line.Rtl);
            var numbers = Digits().Matches(line.Text);
            var at = lines.Count > 1 && Offset(lines) is { } found ? numbers[found.Index] : number ? numbers[0] : null;
            var total = at is null ? null : numbers.FirstOrDefault(m => m.Index > at.Index && lines.TrueForAll(l => Digits().Matches(l.Text) is var own && own.Count > 1 && own[^1].Value == m.Value) && lines.Max(l => l.Page) is var last && int.Parse(m.Value, System.Globalization.CultureInfo.InvariantCulture) is var n && n >= last);
            var position = 0;
            foreach (var glyph in glyphs)
            {
                if (at is not null && position == at.Index)
                {
                    paragraph.Runs.Add(new TextRun(at.Value, glyph.Style, Field.Page));
                }
                else if (total is not null && position == total.Index)
                {
                    paragraph.Runs.Add(new TextRun(total.Value, glyph.Style, Field.Pages));
                }
                else if (!(at is not null && position > at.Index && position < at.Index + at.Length) && !(total is not null && position > total.Index && position < total.Index + total.Length))
                {
                    paragraph.Runs.Append(glyph.Text, glyph.Style);
                }

                position += glyph.Text.Length;
            }

            paragraph.Rtl = line.Line.Rtl;
            paragraph.Size = line.Line.Size;
            var middle = (line.Line.Left + line.Line.Right) / 2;
            paragraph.Align = Math.Abs(middle - (width / 2)) < 0.06 * width ? Align.Center : middle > width / 2 != paragraph.Rtl ? Align.End : Align.Start;
        }

        return paragraph;
    }

    private static void SetMargins(PdfContent content)
    {
        var pages = content.Pages.Where(p => !p.Scanned && p.Blocks.Any()).ToList();
        if (pages.Count == 0)
        {
            content.Margins = (56, 56, 56, 56);
            return;
        }

        double Low(Func<PageLayout, double> measure)
        {
            var values = pages.Select(measure).Order().ToList();
            return values[values.Count / 10];
        }

        // Fits what is at the edges of nearly all pages; the rest sticks out into the margin.
        var left = Math.Clamp(Low(p => p.Blocks.Min(b => b.Box.Left)), 14, 200);
        var right = Math.Clamp(Low(p => p.Width - p.Blocks.Max(b => b.Box.Right)), 14, 200);
        var top = Math.Clamp(Low(p => p.Blocks.Min(b => Room(b).Top)), 18, 200);
        var bottom = Math.Clamp(Low(p => p.Height - p.Blocks.Max(b => b.Box.Bottom)), 18, 200);

        // Pages are ended by page breaks, so some spare room below keeps small differences from adding a page.
        bottom = Math.Max(Math.Min(bottom, 18), Math.Min(bottom - 14, 72));
        content.Margins = (left, top, right > left && right < left + 40 ? left : Math.Max(14, right - 2), bottom);
    }

    private static IEnumerable<Paragraph> Paragraphs(PdfContent content) => content.Blocks.OfType<Paragraph>();

    private static void FindBody(PdfContent content)
    {
        var weights = new Dictionary<(string Font, double Size), int>();
        foreach (var run in Paragraphs(content).SelectMany(p => p.Runs))
        {
            var key = (run.Style.Font, run.Style.Size);
            weights[key] = weights.GetValueOrDefault(key) + run.Text.Length;
        }

        if (weights.Count == 0)
        {
            foreach (var run in content.Tables.SelectMany(t => t.Rows).SelectMany(r => r.Cells).SelectMany(c => c.Content).SelectMany(p => p.Runs))
            {
                var key = (run.Style.Font, run.Style.Size);
                weights[key] = weights.GetValueOrDefault(key) + run.Text.Length;
            }
        }

        if (weights.Count == 0)
        {
            return;
        }

        var size = weights.GroupBy(w => w.Key.Size).MaxBy(g => g.Sum(w => w.Value))!.Key;
        content.Body = new TextStyle(weights.Where(w => w.Key.Size == size).MaxBy(w => w.Value).Key.Font, size);
        var pitches = Paragraphs(content).Where(p => p.Lines > 1 && Math.Abs(p.Size - size) < 0.6).Select(p => p.LineHeight).Order().ToList();
        content.BodyLineHeight = pitches.Count > 0 ? pitches[pitches.Count / 2] : size * FontNames.LineRatio(content.Body.Font);
    }

    /// <summary>Joins a paragraph or table that was cut by the end of a column or page.</summary>
    private static void JoinPages(PdfContent content)
    {
        List<Block>? before = null;
        PageLayout? beforePage = null;
        foreach (var page in content.Pages)
        {
            if (page.Scanned)
            {
                before = null;
                continue;
            }

            foreach (var (zone, index) in page.Zones.SelectMany(z => z.Columns.Select((_, i) => (z, i))).ToList())
            {
                var column = zone.Columns[index];
                if (column.Count == 0)
                {
                    continue;
                }

                var samePage = beforePage == page;
                if (before is { Count: > 0 })
                {
                    // Text above and below a row of columns is not cut.
                    if ((!samePage || index > 0) && before[^1] is Paragraph last && column[0] is Paragraph next && RunsOn(last, next, content))
                    {
                        Join(last, next);
                        column.RemoveAt(0);
                        page.Continues |= !samePage;
                        zone.Joined.Add(index);
                        zone.JoinedTo[index] = next.Box.Bottom;
                    }
                    else if (!samePage && before[^1] is Table table && column[0] is Table more && SameColumns(table, more))
                    {
                        var repeated = table.HeaderRows > 0 && more.Rows.Count > 0 && RowText(table.Rows[0]) == RowText(more.Rows[0]) ? 1 : 0;
                        var rest = more.Rows.Skip(repeated).ToList();
                        if (rest.Count > 0 && IsRestOf(table.Rows[^1], rest[0]))
                        {
                            for (var c = 0; c < rest[0].Cells.Count; c++)
                            {
                                foreach (var part in rest[0].Cells[c].Content)
                                {
                                    if (table.Rows[^1].Cells[c].Content.LastOrDefault() is { } above)
                                    {
                                        Join(above, part);
                                    }
                                    else
                                    {
                                        table.Rows[^1].Cells[c].Content.Add(part);
                                    }
                                }
                            }

                            rest.RemoveAt(0);
                        }

                        table.Rows.AddRange(rest);
                        table.LineBelow = more.LineBelow;
                        column.RemoveAt(0);
                        page.Continues = true;
                        zone.Joined.Add(index);
                        zone.JoinedTo[index] = more.Box.Bottom;
                    }
                }

                if (column.Count > 0)
                {
                    before = column;
                }

                beforePage = page;
            }

        }
    }

    /// <summary>A row that was cut by the page end: its first cell is empty and its text starts in the middle of a sentence.</summary>
    private static bool IsRestOf(TableRow last, TableRow next) =>
        last.Cells.Count == next.Cells.Count && next.Cells.Count > 1 && next.Cells[0].Content.Count == 0 && last.Cells[0].Content.Count > 0 && next.Cells[0].RowSpan == 1
        && next.Cells.Exists(c => c.Content.Count > 0) && next.Cells.TrueForAll(c => c.Text.Length == 0 || char.IsLower(c.Text[0]));

    private static string RowText(TableRow row) => string.Join('|', row.Cells.Select(c => c.Text));

    private static bool SameColumns(Table a, Table b)
    {
        if (a.Grid != b.Grid || a.Widths.Count != b.Widths.Count || a.Rtl != b.Rtl)
        {
            return false;
        }

        if (!a.Grid)
        {
            return Math.Abs(a.Box.Left - b.Box.Left) < 6;
        }

        for (var i = 0; i < a.Widths.Count; i++)
        {
            if (Math.Abs(a.Widths[i] - b.Widths[i]) > 4)
            {
                return false;
            }
        }

        return true;
    }

    private static bool RunsOn(Paragraph last, Paragraph next, PdfContent content)
    {
        if (!last.EndsFull || next.Marker is not null || last.Rtl != next.Rtl || Math.Abs(last.Size - next.Size) > 0.6 || last.Tabs.Count + next.Tabs.Count > 0 || last.Align is Align.Center or Align.End || last.Size > content.Body.Size * 1.25)
        {
            return false;
        }

        if (last.IsBold != next.IsBold && last.Lines + next.Lines < 4)
        {
            return false;
        }

        var end = last.Text.TrimEnd();
        var start = next.Text.TrimStart();
        if (end.Length == 0 || start.Length == 0 || next.FirstLine > 3)
        {
            return false;
        }

        if (char.IsLower(start[0]) || end[^1] is ',' or '-' or '\u2010' or Paragraph.LineHyphen or '\u060C' or '\u3001' or '\uFF0C')
        {
            return true;
        }

        // Scripts without capitals: the text runs on unless the sentence is over.
        var sentence = end[^1] is '.' or '!' or '?' or ':' or ';' or '\u061F' or '\u06D4' or '\u3002' or '\uFF01' or '\uFF1F' or '"' or '\u201D' or ')';
        return !sentence && last.Lines > 1 && Math.Abs(next.Indent - last.Indent) < 3;
    }

    private static void Join(Paragraph last, Paragraph next)
    {
        var a = last.Runs[^1];
        var end = a.Text[^1];
        var start = next.Runs[0].Text[0];
        if (end is '-' or '\u2010' && a.Text.Length > 1 && char.IsLetter(a.Text[^2]) && char.IsLower(start))
        {
            last.Runs[^1] = a with { Text = a.Text[..^1] + Paragraph.LineHyphen };
        }
        else if (!TextOrder.IsUnspaced(end) && !TextOrder.IsUnspaced(start) && end != '-')
        {
            last.Runs.Append(" ", a.Style with { Underline = false });
        }

        Add(last.Runs, next.Runs);
        last.Lines += next.Lines;
        last.EndsFull = next.EndsFull;
        if (next.Align == Align.Justify && last.Align == Align.Start)
        {
            last.Align = Align.Justify;
        }
    }

    private static void Add(List<TextRun> target, List<TextRun> runs)
    {
        foreach (var run in runs)
        {
            if (run.Note is null)
            {
                target.Append(run.Text, run.Style);
            }
            else
            {
                target.Add(run);
            }
        }
    }

    [GeneratedRegex(@"^\s*(\d{1,3}|\*{1,3}|[†‡§])(?=\D|$)[.)]?\s*")]
    private static partial Regex NoteStart();

    /// <summary>Small text at the bottom that a raised number in the page points to becomes a real footnote.</summary>
    private static void FindFootnotes(PdfContent content)
    {
        foreach (var page in content.Pages.Where(p => !p.Scanned))
        {
            foreach (var column in page.Zones.SelectMany(z => z.Columns))
            {
                var first = column.Count;
                while (first > 0 && column[first - 1] is Paragraph p && p.Size < 0.95 * content.Body.Size && p.Box.Top > 0.4 * page.Height)
                {
                    first--;
                }

                TextRun? target = null;
                for (var i = first; i < column.Count; i++)
                {
                    var note = (Paragraph)column[i];
                    Unmark(note);
                    if (NoteStart().Match(note.Text) is not { Success: true } start || Find(page, column, i, start.Groups[1].Value) is not { } place)
                    {
                        // More of the note above it.
                        if (target is not null)
                        {
                            target.Note!.Runs.Append("\n", target.Note.Runs[^1].Style);
                            Add(target.Note.Runs, note.Runs);
                            column.RemoveAt(i--);
                        }

                        continue;
                    }

                    var skip = start.Length;
                    var runs = new List<TextRun>();
                    foreach (var run in note.Runs)
                    {
                        var cut = Math.Min(skip, run.Text.Length);
                        skip -= cut;
                        runs.Append(run.Text[cut..], run.Style);
                    }

                    if (runs.Count == 0)
                    {
                        continue;
                    }

                    note.Runs = runs;
                    target = place.Owner.Runs[place.Index] with { Note = note };
                    place.Owner.Runs[place.Index] = target;
                    column.RemoveAt(i--);
                }
            }
        }

        static (Paragraph Owner, int Index)? Find(PageLayout page, List<Block> column, int before, string number)
        {
            foreach (var paragraph in page.Blocks.OfType<Paragraph>())
            {
                if (column.IndexOf(paragraph) >= before)
                {
                    break;
                }

                var at = paragraph.Runs.FindIndex(r => r.Note is null && (r.Style.Script > 0 || number[0] is '*' or '†' or '‡' or '§') && r.Text.Trim() == number);
                if (at >= 0)
                {
                    return (paragraph, at);
                }
            }

            return null;
        }
    }

    [GeneratedRegex(@"\p{L}+(?:-\p{L}+)*")]
    private static partial Regex Words();

    /// <summary>"informa-tion" loses its hyphen, "well-known" keeps it. The words of the document itself decide.</summary>
    private static void ResolveHyphens(PdfContent content)
    {
        var all = Paragraphs(content).Concat(content.Tables.SelectMany(t => t.Rows).SelectMany(r => r.Cells).SelectMany(c => c.Content)).ToList();
        var cut = all.FindAll(p => p.Runs.Exists(r => r.Text.Contains(Paragraph.LineHyphen, StringComparison.Ordinal)));
        if (cut.Count > 0)
        {
            var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var paragraph in all)
            {
                foreach (Match word in Words().Matches(paragraph.Text))
                {
                    if (known.Count < 200_000)
                    {
                        known.Add(word.Value);
                    }
                }
            }

            foreach (var paragraph in cut)
            {
                var text = paragraph.Text;
                var keep = new Queue<bool>();
                for (var at = text.IndexOf(Paragraph.LineHyphen, StringComparison.Ordinal); at >= 0; at = text.IndexOf(Paragraph.LineHyphen, at + 1))
                {
                    var from = at;
                    while (from > 0 && (char.IsLetter(text[from - 1]) || text[from - 1] == '-'))
                    {
                        from--;
                    }

                    var to = at + 1;
                    while (to < text.Length && (char.IsLetter(text[to]) || text[to] == '-'))
                    {
                        to++;
                    }

                    var (a, b) = (text[from..at], text[(at + 1)..to]);
                    keep.Enqueue(!known.Contains(a + b) && (known.Contains(a + "-" + b) || a.Contains('-', StringComparison.Ordinal) || b.Contains('-', StringComparison.Ordinal)));
                }

                for (var i = 0; i < paragraph.Runs.Count; i++)
                {
                    if (paragraph.Runs[i].Text.Contains(Paragraph.LineHyphen, StringComparison.Ordinal))
                    {
                        var done = new StringBuilder();
                        foreach (var c in paragraph.Runs[i].Text)
                        {
                            done.Append(c != Paragraph.LineHyphen ? c.ToString() : keep.Dequeue() ? "-" : string.Empty);
                        }

                        paragraph.Runs[i] = paragraph.Runs[i] with { Text = done.ToString() };
                    }
                }
            }
        }

        foreach (var paragraph in all.Where(p => p.Rtl && TextOrder.IsUrdu(p.Text)))
        {
            for (var i = 0; i < paragraph.Runs.Count; i++)
            {
                paragraph.Runs[i] = paragraph.Runs[i] with { Text = TextOrder.ToUrdu(paragraph.Runs[i].Text) };
            }
        }
    }

    /// <summary>Larger or bolder than the text and short. Each size becomes a level, the largest first.</summary>
    private static void FindHeadings(PdfContent content)
    {
        var body = content.Body.Size;
        var found = new List<(Paragraph Paragraph, double Size)>();

        // Sizes that whole paragraphs are written in are text, even when another text is smaller.
        var all = Paragraphs(content).Sum(p => (long)p.Text.Length);
        var written = Paragraphs(content).Where(p => !p.IsBold).GroupBy(p => Math.Round(p.Size * 2)).Where(g => g.Count(p => p.Lines > 2) > 1 || g.Sum(p => (long)p.Text.Length) > 0.12 * all).Select(g => g.Key).ToHashSet();
        foreach (var column in content.Pages.SelectMany(p => p.Zones).SelectMany(z => z.Columns))
        {
            for (var i = 0; i < column.Count; i++)
            {
                if (column[i] is not Paragraph { Tabs.Count: 0 } p || p.Marker is { Ordered: false })
                {
                    continue;
                }

                var text = p.Text.Trim();
                if (text.Length is 0 or > 220 || p.Lines > 4 || !text.Any(char.IsLetter))
                {
                    continue;
                }

                if (p.Size >= 1.14 * body && (p.IsBold || p.Size > 1.8 * body || !written.Contains(Math.Round(p.Size * 2))) && (p.Size >= 1.3 * body || p.IsBold || text.Length < 100))
                {
                    found.Add((p, p.Size));
                }
                else if (p.IsBold && p.Lines == 1 && text.Length <= 100 && p.Size > 0.97 * body && text[^1] is not ('.' or ',' or ':' or ';') && p.Align is Align.Start or Align.Center && i + 1 < column.Count && !(column[i + 1] is Paragraph { IsBold: true } after && after.Size <= p.Size + 0.1 && after.Lines > 1))
                {
                    found.Add((p, p.Size - 0.1));
                }
            }
        }

        // When most of the text would be headings, it is a poster or slides and not a report.
        if (found.Sum(f => (long)f.Paragraph.Text.Length) > 0.4 * all && found.Count > 6)
        {
            found.RemoveAll(f => f.Size < 1.5 * body);
        }

        var levels = new List<double>();
        foreach (var size in found.Select(f => f.Size).Distinct().OrderDescending())
        {
            if (levels.Count == 0 || size < levels[^1] - (0.04 * body))
            {
                levels.Add(size);
            }
        }

        foreach (var (paragraph, size) in found)
        {
            paragraph.Heading = Math.Min(6, levels.FindLastIndex(l => l >= size - 0.001) + 1);
            Unmark(paragraph);
        }
    }

    /// <summary>Puts a number or bullet back into the text.</summary>
    private static void Unmark(Paragraph paragraph)
    {
        if (paragraph.Marker is not { } marker)
        {
            return;
        }

        var runs = new List<TextRun>();
        runs.Append(marker.Text + " ", marker.Style with { Font = FontNames.IsSymbol(marker.Style.Font) ? paragraph.Runs[0].Style.Font : marker.Style.Font });
        Add(runs, paragraph.Runs);
        paragraph.Runs = runs;
        paragraph.Marker = null;
        if (paragraph.FirstLine < 0 && paragraph.Lines == 1)
        {
            (paragraph.Indent, paragraph.FirstLine) = (Math.Max(0, paragraph.Indent + paragraph.FirstLine), 0);
        }
    }

    private sealed class OpenList(int id)
    {
        public int Id { get; } = id;

        public List<(double Start, string Shape, int Last)> Levels { get; } = [];

        /// <summary>Word keeps one kind of number for each level of a list.</summary>
        public Dictionary<int, string> Shapes { get; } = [];
    }

    /// <summary>Gives points that belong together one list, so Word counts them itself.</summary>
    private static void FindLists(PdfContent content)
    {
        var id = 0;
        foreach (var cell in content.Tables.SelectMany(t => t.Rows).SelectMany(r => r.Cells))
        {
            Number(cell.Content, ref id);
        }

        Number(content.Blocks, ref id);
    }

    private static void Number(IEnumerable<Block> blocks, ref int id)
    {
        var all = blocks.ToList();
        var points = all.OfType<Paragraph>().Where(p => p.Marker is not null).ToList();
        if (points.Count == 0)
        {
            return;
        }

        // A single "1." or "A." that nothing follows is part of the text.
        for (var i = 0; i < points.Count; i++)
        {
            var own = points[i].Marker!;
            if (!own.Ordered)
            {
                continue;
            }

            bool Next(Paragraph other, int step) => other.Marker is { Ordered: true } m && m.Pattern == own.Pattern && (m.Kind == own.Kind || Fits(m, own)) && m.Number == own.Number + step;
            var follows = points.Skip(i + 1).Take(40).Any(p => Next(p, 1)) || points.Take(i).TakeLast(40).Any(p => Next(p, -1));
            if (!follows)
            {
                Unmark(points[i]);
            }
        }

        OpenList? list = null;
        var since = 0;
        foreach (var block in all)
        {
            if (block is not Paragraph { Marker: { } marker } p)
            {
                // Bullets end with the next text at the edge; numbers may go on after it.
                since++;
                if (block is Paragraph { Heading: > 0 })
                {
                    list = null;
                }

                continue;
            }

            var start = p.Indent + p.FirstLine;
            var shape = marker.Ordered ? marker.Pattern + marker.Kind : "b";
            if (list is not null)
            {
                var level = list.Levels.FindIndex(l => Math.Abs(l.Start - start) < 5);
                if (level < 0 && start > list.Levels[^1].Start && list.Levels.Count < 9 && since == 0 && (!marker.Ordered || marker.Number == 1) && list.Shapes.GetValueOrDefault(list.Levels.Count, shape) == shape)
                {
                    list.Levels.Add((start, shape, marker.Ordered ? 0 : marker.Number));
                    level = list.Levels.Count - 1;
                    list.Shapes[level] = shape;
                }

                if (level >= 0)
                {
                    var known = list.Levels[level];
                    var fits = known.Shape == shape || (marker.Ordered && known.Last > 0 && Refit(ref marker, known.Shape, known.Last + 1));
                    var inOrder = !marker.Ordered || marker.Number == known.Last + 1;
                    if (fits && inOrder && (marker.Ordered || since < 3))
                    {
                        list.Levels.RemoveRange(level + 1, list.Levels.Count - level - 1);
                        list.Levels[level] = (known.Start, known.Shape, marker.Number);
                        (p.Marker, p.ListId, p.ListLevel) = (marker, list.Id, level);
                        since = 0;
                        continue;
                    }
                }
            }

            list = new OpenList(++id);
            list.Levels.Add((start, shape, marker.Number));
            list.Shapes[0] = shape;
            (p.ListId, p.ListLevel) = (list.Id, 0);
            since = 0;
        }
    }

    private static bool Fits(ListMarker a, ListMarker b) => Refit(ref a, b.Pattern + b.Kind, a.Number) || Refit(ref b, a.Pattern + a.Kind, b.Number);

    /// <summary>"i." can be the letter or the Roman number; what came before tells.</summary>
    private static bool Refit(ref ListMarker marker, string shape, int number)
    {
        var letters = marker.Text.Trim('(', ')', '.');
        if (shape.Length == 0 || !shape.StartsWith(marker.Pattern, StringComparison.Ordinal) || !char.IsAsciiLetter(letters[0]))
        {
            return false;
        }

        var kind = shape[^1];
        if (kind is 'i' or 'I' && ListMarkers.FromRoman(letters) is > 0 and var roman && char.IsUpper(letters[0]) == (kind == 'I'))
        {
            marker = marker with { Kind = kind, Number = roman };
            return roman == number || number == 0;
        }

        return false;
    }

    /// <summary>White space between blocks, from where they stood on the page.</summary>
    private static void SetSpacing(PdfContent content)
    {
        foreach (var page in content.Pages)
        {
            var firstZone = true;
            var bottom = content.Margins.Top;
            Block? above = null;
            foreach (var zone in page.Zones)
            {
                var lowest = bottom;
                if (zone.Columns.Count > 1 && above is not null && zone.JoinedTo.Count == 0)
                {
                    var gap = zone.Columns.Where(c => c.Count > 0).Select(c => Room(c[0]).Top - bottom).DefaultIfEmpty(0).Min();
                    above.After = gap < 1.5 ? 0 : Math.Round(Math.Min(gap, 400) * 2) / 2;
                }

                for (var c = 0; c < zone.Columns.Count; c++)
                {
                    var column = zone.Columns[c];
                    var at = zone.JoinedTo.GetValueOrDefault(c, bottom);
                    var first = !zone.JoinedTo.ContainsKey(c);
                    foreach (var block in column)
                    {
                        var (top, end) = Room(block);
                        block.Before = first && !firstZone && zone.Columns.Count > 1 ? 0 : Math.Clamp(top - at, 0, 400);
                        block.Before = block.Before < 1.5 ? 0 : Math.Round(block.Before * 2) / 2;
                        (at, first) = (end, false);
                    }

                    if (at >= lowest && column.Count > 0)
                    {
                        (lowest, above) = (at, column[^1]);
                    }
                }

                bottom = lowest;
                firstZone = false;
            }

            page.Zones.RemoveAll(z => z.Columns.TrueForAll(c => c.Count == 0));
        }
    }

    /// <summary>The room a block takes in Word, which puts the space of a line mostly above its letters.</summary>
    private static (double Top, double Bottom) Room(Block block)
    {
        if (block is not Paragraph p)
        {
            return (block.Box.Top, block.Box.Bottom);
        }

        var (first, last) = (p.Box.Top + (0.78 * p.Size), p.Box.Bottom - (0.22 * p.Size));
        return (first - (0.79 * p.LineHeight), last + (0.21 * p.LineHeight));
    }
}
