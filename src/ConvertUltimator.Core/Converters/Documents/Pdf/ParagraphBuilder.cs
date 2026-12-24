using System.Text.RegularExpressions;

namespace ConvertUltimator.Core.Converters.Documents.Pdf;

/// <summary>Joins the lines of one column, or one table cell, to paragraphs.</summary>
internal static partial class ParagraphBuilder
{
    [GeneratedRegex(@"\s*(?:[.\u2026\u00B7_]\s?){5,}\s*")]
    private static partial Regex Leader();

    /// <param name="left">Edges of the column. Lines may stick out.</param>
    /// <param name="fills">Coloured areas that may lie behind the text.</param>
    public static List<Paragraph> Build(List<Line> lines, double left, double right, IReadOnlyList<Box> obstacles, IReadOnlyList<(Box Box, int Color)> fills)
    {
        var result = new List<Paragraph>();
        if (lines.Count == 0)
        {
            return result;
        }

        SetDirection(lines, left, right);
        KeepWordsTogether(lines);
        var ends = WrapEdges(lines, left, right, obstacles);
        var pitch = UsualPitch(lines);
        var from = 0;
        var marker = Marker(lines[0]);
        for (var i = 1; i <= lines.Count; i++)
        {
            ListMarker? next = null;
            if (i < lines.Count)
            {
                next = Marker(lines[i]);
                if (!IsBreak(lines, from, i, marker, next, ends, pitch, obstacles, left, right))
                {
                    continue;
                }
            }

            result.Add(Make(lines, from, i, marker, ends, pitch, left, right, fills));
            (from, marker) = (i, next);
        }

        Settle(result);
        return result;

        static ListMarker? Marker(Line line) => ListMarkers.Find(TextOrder.ToReadingOrder(line.Glyphs, line.Rtl), line.Size, line.Rtl, out _);
    }

    /// <summary>Stretched lines in narrow columns have gaps as wide as tabs, but between all their words.</summary>
    private static void KeepWordsTogether(List<Line> lines)
    {
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (!line.Glyphs.Exists(g => g.Text == "\t"))
            {
                continue;
            }

            bool Beside(int k) => k >= 0 && k < lines.Count && Math.Abs(lines[k].Left - line.Left) < 1.5 && Math.Abs(lines[k].Right - line.Right) < 1.5 && Math.Abs(lines[k].Baseline - line.Baseline) < 2 * line.Size;
            var gaps = line.Glyphs.Where(g => g.IsSpace).Select(g => g.Right - g.Left).ToList();
            if ((Beside(i - 1) || Beside(i + 1)) && gaps.Max() - gaps.Min() < 1.5)
            {
                line.Glyphs = line.Glyphs.ConvertAll(g => g.Text == "\t" ? new Glyph(" ", g.Left, g.Right, g.Baseline, g.Size, g.Style) : g);
            }
        }
    }

    private static void SetDirection(List<Line> lines, double left, double right)
    {
        var any = false;
        foreach (var line in lines)
        {
            line.Rtl = false;
            any |= line.Glyphs.Exists(g => TextOrder.IsRtl(g.Text[0]));
        }

        if (!any)
        {
            return;
        }

        var region = TextOrder.MostlyRtl(lines.SelectMany(l => l.Glyphs).Select(g => g.Text));
        var before = region;
        foreach (var line in lines)
        {
            // A line of foreign words inside Arabic text still starts at the right edge.
            line.Rtl = TextOrder.MostlyRtl(line.Glyphs.Select(g => g.Text)) || (region && Math.Abs(right - line.Right) < 4 && (before || line.Left - left > 10));
            before = line.Rtl;
        }
    }

    /// <summary>How far each line could have gone before it had to wrap.</summary>
    private static double[] WrapEdges(List<Line> lines, double left, double right, IReadOnlyList<Box> obstacles)
    {
        // The usual edge: the furthest one that several lines come close to, so one long line doesn't set it.
        double Edge(IEnumerable<double> reaches, double limit)
        {
            var sorted = reaches.OrderDescending().ToList();
            if (sorted.Count < 6)
            {
                return limit;
            }

            var needed = Math.Max(2, sorted.Count / 10);
            foreach (var reach in sorted)
            {
                if (sorted.Count(r => r <= reach && r >= reach - (0.06 * (right - left))) >= needed)
                {
                    return reach;
                }
            }

            return limit;
        }

        var wide = Edge(lines.Where(l => !l.Rtl).Select(l => l.Right), right);
        var wideRtl = -Edge(lines.Where(l => l.Rtl).Select(l => -l.Left), -left);
        var ends = new double[lines.Count];
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            ends[i] = line.Rtl ? wideRtl : wide;
            foreach (var box in obstacles)
            {
                if (box.Top < line.Baseline && box.Bottom > line.Baseline - line.Size)
                {
                    if (!line.Rtl && box.Left >= line.Right - 1)
                    {
                        ends[i] = Math.Min(ends[i], box.Left);
                    }
                    else if (line.Rtl && box.Right <= line.Left + 1)
                    {
                        ends[i] = Math.Max(ends[i], box.Right);
                    }
                }
            }
        }

        // A block that is narrower than the column, such as a quotation, wraps at its own edge.
        for (var from = 0; from < lines.Count;)
        {
            var to = from + 1;
            while (to < lines.Count && Math.Abs(lines[to].Size - lines[from].Size) < 0.6 && lines[to].Baseline - lines[to - 1].Baseline < 1.7 * lines[from].Size && lines[to].Rtl == lines[from].Rtl && Math.Abs(StartOf(lines[to]) - StartOf(lines[from])) < 2)
            {
                to++;
            }

            // Asian lines are filled to the last letter, so a few are enough to see the edge.
            var unspaced = TextOrder.IsUnspaced(lines[from].Glyphs[^1].Text[0]);
            if (to - from >= (unspaced ? 3 : 4))
            {
                var group = lines.GetRange(from, to - from);
                var own = group.Max(EndOf);
                var width = own - group.Min(StartOf);
                var body = group.Take(group.Count - 1).ToList();
                if (body.TrueForAll(l => EndOf(l) > own - (unspaced ? 1.6 * l.Size : 0.12 * width)) && body.Average(l => l.Glyphs.Count) > (unspaced ? 12 : 30))
                {
                    for (var i = from; i < to; i++)
                    {
                        ends[i] = lines[i].Rtl ? -own : own;
                    }
                }
            }

            from = to;
        }

        return ends;
    }

    // Measured in reading direction, so the same rules work for both.
    private static double StartOf(Line line) => line.Rtl ? -line.Right : line.Left;

    private static double EndOf(Line line) => line.Rtl ? -line.Left : line.Right;

    private static double Edge(double end, Line line) => line.Rtl ? -end : end;

    private static Dictionary<int, double> UsualPitch(List<Line> lines)
    {
        var found = new Dictionary<int, List<double>>();
        for (var i = 1; i < lines.Count; i++)
        {
            var step = lines[i].Baseline - lines[i - 1].Baseline;
            var size = lines[i].Size;
            if (Math.Abs(size - lines[i - 1].Size) < 0.6 && step > 0.7 * size && step < 2.3 * size)
            {
                var key = (int)Math.Round(size);
                (found.TryGetValue(key, out var list) ? list : found[key] = []).Add(step);
            }
        }

        // The lower part of the range: gaps between paragraphs are larger than those inside.
        return found.ToDictionary(p => p.Key, p =>
        {
            p.Value.Sort();
            return p.Value[(p.Value.Count - 1) / 3];
        });
    }

    private static double PitchFor(Dictionary<int, double> pitch, double size) => pitch.TryGetValue((int)Math.Round(size), out var usual) ? usual : 1.3 * size;

    private static double FirstWord(Line line)
    {
        var glyphs = line.Glyphs;
        if (line.Rtl)
        {
            var i = glyphs.Count - 1;
            while (i > 0 && !glyphs[i - 1].IsSpace)
            {
                i--;
            }

            return glyphs[^1].Right - glyphs[i].Left;
        }

        // Without spaces between words a line can break after any letter.
        if (TextOrder.IsUnspaced(glyphs[0].Text[0]))
        {
            return glyphs[0].Right - glyphs[0].Left;
        }

        var end = 0;
        while (end + 1 < glyphs.Count && !glyphs[end + 1].IsSpace)
        {
            end++;
        }

        return glyphs[end].Right - glyphs[0].Left;
    }

    /// <summary>The next word would not have fitted, so the line ended because it was full.</summary>
    private static bool IsFull(Line line, Line next, double end)
    {
        // Nobody ends a paragraph in the middle of a word.
        if (line.Glyphs.Count > 2 && line.Glyphs[^1].Text is "-" or "\u00AD" or "\u2010" && char.IsLetter(line.Glyphs[^2].Text[0]) && char.IsLower(next.Glyphs[0].Text[0]))
        {
            return true;
        }

        // A long line that stops in the middle of a sentence, on a page with too little text to see where lines end.
        if (line.Glyphs.Count > 60 && (char.IsLetter(line.Glyphs[^1].Text[0]) || line.Glyphs[^1].Text == ",") && char.IsLower(next.Glyphs[0].Text[0]) && !IsCode(line))
        {
            return true;
        }

        var room = Edge(end, line) - EndOf(line);
        var space = TextOrder.IsUnspaced(next.Glyphs[0].Text[0]) ? 0.6 * line.Size : 0.2 * line.Size;
        return FirstWord(next) + space > room - 1;
    }

    /// <summary>In typewriter fonts every letter is as wide as the next.</summary>
    private static bool IsCode(Line line)
    {
        var letters = line.Glyphs.Where(g => !g.IsSpace).Select(g => g.Right - g.Left).ToList();
        return letters.Max() - letters.Min() < 0.02 * line.Size;
    }

    private static bool IsCentered(Line line, double left, double right) => line.Left - left > 8 && right - line.Right > 8 && Math.Abs(line.Left - left - (right - line.Right)) < Math.Max(4, 0.015 * (right - left));

    private static bool IsBreak(List<Line> lines, int from, int at, ListMarker? marker, ListMarker? next, double[] ends, Dictionary<int, double> pitches, IReadOnlyList<Box> obstacles, double left, double right)
    {
        var a = lines[at - 1];
        var b = lines[at];
        var step = b.Baseline - a.Baseline;
        var usual = PitchFor(pitches, b.Size);
        if (a.Rtl != b.Rtl || Math.Abs(a.Size - b.Size) > 0.12 * Math.Max(a.Size, b.Size) || step > 2.2 * b.Size)
        {
            return true;
        }

        foreach (var box in obstacles)
        {
            if (box.Top > a.Baseline - (0.5 * a.Size) && box.Top < b.Baseline && box.Left < Math.Max(a.Right, b.Right) && box.Right > Math.Min(a.Left, b.Left))
            {
                return true;
            }
        }

        // Tabs line things up that belong on lines of their own.
        if (a.Glyphs.Exists(g => g.Text == "\t") || b.Glyphs.Exists(g => g.Text == "\t"))
        {
            return true;
        }

        var full = IsFull(a, b, ends[at - 1]);
        var lower = b.Glyphs.Find(g => !g.IsSpace) is { } letter && char.IsLower(letter.Text[0]);
        if (step > (1.18 * usual) + 0.3 && !(full && lower && step < 1.4 * usual))
        {
            return true;
        }

        if (next is not null && (next.Kind == 'b' || StartOf(b) <= StartOf(lines[from]) + (3 * b.Size)) && !(full && lower && next.Kind != 'b' && next.Kind != '1'))
        {
            return true;
        }

        if (a.IsBold != b.IsBold && (a.IsBold ? b.IsPlain : a.IsPlain) && (!full || a.IsBold))
        {
            return true;
        }

        if (IsCentered(a, left, right) && IsCentered(b, left, right))
        {
            // A title over two lines stays one; a list of centred names doesn't.
            return !full && !(a.Size > 1.25 * PlainSize(pitches) && a.Right - a.Left > 0.45 * (right - left));
        }

        if (!full)
        {
            return true;
        }

        var body = at - from >= 2 ? StartOf(a) : marker is not null ? StartOf(b) : Math.Min(StartOf(a), StartOf(b));
        if (marker is not null)
        {
            // Text that goes back to the edge no longer belongs to the point.
            return at - from >= 2 ? Math.Abs(StartOf(b) - body) > 3 : StartOf(b) < StartOf(a) - 3;
        }

        // A first line that starts further in.
        return StartOf(b) - body > 0.8 * b.Size;
    }

    private static double PlainSize(Dictionary<int, double> pitches) => pitches.Count == 0 ? 11 : pitches.Keys.Min();

    private static Paragraph Make(List<Line> lines, int from, int to, ListMarker? marker, double[] ends, Dictionary<int, double> pitches, double left, double right, IReadOnlyList<(Box Box, int Color)> fills)
    {
        var part = lines.GetRange(from, to - from);
        var first = part[0];
        var rtl = first.Rtl;
        var paragraph = new Paragraph { Rtl = rtl, Lines = part.Count, Size = part.GroupBy(l => l.Size).MaxBy(g => g.Sum(l => l.Glyphs.Count))!.Key, Marker = marker };
        var textStart = StartOf(first);
        for (var i = 0; i < part.Count; i++)
        {
            var glyphs = TextOrder.ToReadingOrder(part[i].Glyphs, rtl);
            var skip = 0;
            if (i == 0 && marker is not null)
            {
                ListMarkers.Find(glyphs, first.Size, rtl, out skip);
                textStart = rtl ? -glyphs[skip].Right : glyphs[skip].Left;
            }

            if (i > 0)
            {
                Join(paragraph.Runs, part[i - 1], glyphs[0]);
            }

            for (var k = skip; k < glyphs.Count; k++)
            {
                if (glyphs[k].Text == "\t")
                {
                    // Measured from the start edge of the column, where the text after the gap begins.
                    paragraph.Tabs.Add(new TabStop(rtl ? right - glyphs[k].Left : glyphs[k].Right - left));
                }

                paragraph.Runs.Append(glyphs[k].Text, glyphs[k].Style);
            }
        }

        paragraph.Box = part.Select(l => l.Box).Aggregate((a, b) => a.Union(b));
        paragraph.EndsFull = right - left > 0 && Edge(ends[to - 1], part[^1]) - EndOf(part[^1]) < 0.12 * (right - left);
        paragraph.LineHeight = part.Count > 1 ? (part[^1].Baseline - part[0].Baseline) / (part.Count - 1) : pitches.TryGetValue((int)Math.Round(first.Size), out var usual) ? usual : first.Size * FontNames.LineRatio(first.Glyphs[0].Style.Font);

        SetAlignment(paragraph, part, ends, from, textStart, left, right);
        SetLeader(paragraph, left, right);
        SetShade(paragraph, fills);
        return paragraph;
    }

    private static void SetAlignment(Paragraph paragraph, List<Line> part, double[] ends, int from, double textStart, double left, double right)
    {
        var edge = paragraph.Rtl ? -right : left;
        var end = paragraph.Rtl ? -left : right;
        var starts = part.Select(l => StartOf(l) - edge).ToList();
        if (paragraph.Marker is not null)
        {
            var text = textStart - edge;
            paragraph.Indent = Tidy(part.Count > 1 && Math.Abs(starts[1] - text) > 3 ? starts[1] : text);
            paragraph.FirstLine = starts[0] - paragraph.Indent;
        }
        else if (part.TrueForAll(l => IsCentered(l, left, right)) && (part.Count < 3 || starts.Max() - starts.Min() > 3))
        {
            paragraph.Align = Align.Center;
            return;
        }
        else if (part.TrueForAll(l => end - EndOf(l) < 3) && starts.Min() > Math.Max(30, 0.2 * (right - left)) && (part.Count == 1 || starts.Max() - starts.Min() > 3))
        {
            paragraph.Align = Align.End;
            return;
        }
        else
        {
            var body = part.Count > 1 ? starts.Skip(1).Min() : starts[0];
            paragraph.Indent = Tidy(body);
            paragraph.FirstLine = Tidy(starts[0] - body);
        }

        if (part.Count > 1)
        {
            var even = true;
            for (var i = 0; i < part.Count - 1; i++)
            {
                even &= Math.Abs(Edge(ends[from + i], part[i]) - EndOf(part[i])) < 1.6;
            }

            // Two lines may end alike by chance; Settle looks at the neighbours.
            paragraph.Align = even ? Align.Justify : Align.Start;
        }
    }

    private static double Tidy(double value) => Math.Abs(value) < 2 ? 0 : value;

    /// <summary>Turns the dots of a table of contents into a real tab with a dotted line.</summary>
    private static void SetLeader(Paragraph paragraph, double left, double right)
    {
        if (paragraph.Lines != 1 || Leader().Matches(paragraph.Text) is not [{ Length: > 4 } match] || match.Index == 0)
        {
            return;
        }

        var text = paragraph.Text;
        var after = text[(match.Index + match.Length)..];
        if (after.Length is 0 or > 8)
        {
            return;
        }

        var runs = new List<TextRun>();
        var at = 0;
        foreach (var run in paragraph.Runs)
        {
            var keep = string.Empty;
            foreach (var c in run.Text)
            {
                keep += at < match.Index || at >= match.Index + match.Length ? c : at == match.Index ? "\t" : string.Empty;
                at++;
            }

            runs.Append(keep, run.Style);
        }

        paragraph.Runs = runs;
        paragraph.Align = Align.Start;
        paragraph.Tabs = [new TabStop(paragraph.Rtl ? right - paragraph.Box.Left : paragraph.Box.Right - left, AtEnd: true, Dots: true)];
    }

    private static void SetShade(Paragraph paragraph, IReadOnlyList<(Box Box, int Color)> fills)
    {
        var smallest = double.MaxValue;
        foreach (var (box, color) in fills)
        {
            if (box.Area < smallest && box.Holds(paragraph.Box, 3))
            {
                (smallest, paragraph.Shade) = (box.Area, color);
            }
        }
    }

    private static void Join(List<TextRun> runs, Line line, Glyph next)
    {
        if (runs.Count == 0)
        {
            return;
        }

        var last = runs[^1];
        var text = last.Text;
        var c = text[^1];
        if (c == ' ')
        {
            return;
        }

        var following = next.Text[0];
        if (c is '-' or '\u2010' or '\u00AD' && text.Length > 1 && char.IsLetterOrDigit(text[^2]) && char.IsLetterOrDigit(following))
        {
            // Whether the hyphen belongs to the word is decided when the whole document has been read.
            runs[^1] = last with { Text = text[..^1] + (c == '\u00AD' ? string.Empty : char.IsLetter(text[^2]) && char.IsLower(following) ? Paragraph.LineHyphen.ToString() : "-") };
            return;
        }

        var together = (TextOrder.IsUnspaced(c) || TextOrder.IsUnspaced(following)) && !line.SpaceAtEnd
            || (c == '/' && text.LastIndexOf("://", StringComparison.Ordinal) > text.LastIndexOf(' '));
        if (!together)
        {
            // Only underlined when both sides are.
            var style = last.Style;
            runs.Append(" ", style.Underline && !next.Style.Underline ? style with { Underline = false } : style);
        }
    }

    /// <summary>Things that only show when all paragraphs of the column are known.</summary>
    private static void Settle(List<Paragraph> paragraphs)
    {
        var sure = paragraphs.Count(p => p.Lines > 2 && p.Align == Align.Justify);
        var ragged = paragraphs.Count(p => p.Lines > 2 && p.Align == Align.Start);
        foreach (var paragraph in paragraphs)
        {
            if (paragraph.Align == Align.Justify && (paragraph.Lines == 2 || ragged > sure) && sure <= ragged)
            {
                paragraph.Align = Align.Start;
            }
            else if (paragraph.Lines == 1 && paragraph.Align == Align.Start && paragraph.EndsFull && sure > ragged)
            {
                paragraph.Align = Align.Justify;
            }
        }

        // A single line that starts where first lines start is one of them.
        var firsts = paragraphs.Where(p => p is { Lines: > 1, Indent: 0, FirstLine: > 0, Marker: null }).Select(p => p.FirstLine).Order().ToList();
        if (firsts.Count > 0)
        {
            var usual = firsts[firsts.Count / 2];
            foreach (var paragraph in paragraphs)
            {
                if (paragraph is { Lines: 1, Marker: null, Align: Align.Start or Align.Justify } && Math.Abs(paragraph.Indent - usual) < 2)
                {
                    (paragraph.Indent, paragraph.FirstLine) = (0, usual);
                }
            }
        }
    }
}
