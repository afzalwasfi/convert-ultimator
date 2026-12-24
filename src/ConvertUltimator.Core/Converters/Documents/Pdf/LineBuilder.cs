namespace ConvertUltimator.Core.Converters.Documents.Pdf;

/// <summary>One printed line inside a column.</summary>
internal sealed class Line
{
    /// <summary>From left to right as printed, with a glyph for every space. A tab stands for a wide gap.</summary>
    public List<Glyph> Glyphs { get; set; } = [];

    /// <summary>The size of most of its letters.</summary>
    public double Size { get; init; }

    public double Baseline { get; init; }

    public double Left { get; set; }

    public double Right { get; set; }

    public bool Rtl { get; set; }

    /// <summary>A space is printed after the last word.</summary>
    public bool SpaceAtEnd { get; init; }

    public Box Box => new(Left, Baseline - (0.78 * Size), Right, Baseline + (0.22 * Size));

    public bool IsBold => Glyphs.TrueForAll(g => g.IsSpace || g.Style.Bold);

    public bool IsPlain => Glyphs.TrueForAll(g => g.IsSpace || !g.Style.Bold);

    public string Printed => string.Concat(Glyphs.Select(g => g.Text));
}

/// <summary>Letters without a space between them.</summary>
internal sealed class Word
{
    public List<Glyph> Glyphs { get; } = [];

    public Box Box { get; set; }

    public double Baseline { get; init; }

    public double Size { get; init; }

    public int Letters { get; set; }
}

internal static class LineBuilder
{
    private sealed class Draft
    {
        public List<Glyph> Glyphs { get; } = [];

        private readonly List<(double Size, double Baseline, int Count)> _kinds = [];

        public double Size { get; private set; }

        public double Baseline { get; private set; }

        public void Add(Glyph glyph)
        {
            Glyphs.Add(glyph);
            if (glyph.IsSpace && _kinds.Count > 0)
            {
                return;
            }

            // The most common size sets the line; raised and lowered letters don't.
            var at = _kinds.FindIndex(k => Math.Abs(k.Size - glyph.Size) < 0.3 && Math.Abs(k.Baseline - glyph.Baseline) < 0.8);
            var kind = at < 0 ? (glyph.Size, glyph.Baseline, 1) : _kinds[at] with { Count = _kinds[at].Count + 1 };
            if (at < 0)
            {
                _kinds.Add(kind);
            }
            else
            {
                _kinds[at] = kind;
            }

            var best = _kinds[0];
            foreach (var k in _kinds)
            {
                // A tie goes to the larger one, so "x²" stands on the line of the x.
                if (k.Count > best.Count || (k.Count == best.Count && k.Size > best.Size))
                {
                    best = k;
                }
            }

            (Size, Baseline) = (best.Size, best.Baseline);
        }
    }

    public static List<Line> Lines(IEnumerable<Glyph> glyphs)
    {
        var sorted = glyphs.ToArray();
        Array.Sort(sorted, (a, b) => a.Baseline.CompareTo(b.Baseline));
        var drafts = new List<Draft>();
        foreach (var glyph in sorted)
        {
            Draft? best = null;
            for (var i = drafts.Count - 1; i >= Math.Max(0, drafts.Count - 4); i--)
            {
                var draft = drafts[i];
                var top = Math.Max(glyph.Baseline - (0.7 * glyph.Size), draft.Baseline - (0.7 * draft.Size));
                var shared = Math.Min(glyph.Baseline, draft.Baseline) - top;
                var small = Math.Min(glyph.Size, draft.Size);
                var needed = small < 0.8 * Math.Max(glyph.Size, draft.Size) ? 0.35 : 0.5;
                if (shared >= needed * 0.7 * small && (best is null || Math.Abs(draft.Baseline - glyph.Baseline) < Math.Abs(best.Baseline - glyph.Baseline)))
                {
                    best = draft;
                }
            }

            if (best is null)
            {
                if (glyph.IsSpace)
                {
                    continue;
                }

                drafts.Add(best = new Draft());
            }

            best.Add(glyph);
        }

        var lines = drafts.Select(Finish).OfType<Line>().OrderBy(l => l.Baseline).ToList();
        MoveDropCaps(lines);
        return lines;
    }

    private static Line? Finish(Draft draft)
    {
        var glyphs = draft.Glyphs;
        glyphs.Sort((a, b) => a.Center.CompareTo(b.Center));
        var size = draft.Size;
        var threshold = SpaceWidth(glyphs, size);
        var result = new List<Glyph>(glyphs.Count + 16);
        var right = double.MinValue;
        var space = false;
        Glyph? last = null;
        foreach (var glyph in glyphs)
        {
            if (glyph.IsSpace)
            {
                space = true;
                continue;
            }

            if (last is not null)
            {
                var gap = glyph.Left - right;
                var tight = TextOrder.IsUnspaced(last.Text[^1]) || TextOrder.IsUnspaced(glyph.Text[0]);
                if (gap > 2.2 * size && !(tight && space && gap < 3 * size))
                {
                    result.Add(new Glyph("\t", right, glyph.Left, draft.Baseline, size, last.Style));
                }
                else if ((space && (gap > -0.1 * size)) || gap > (tight ? 0.6 * size : threshold))
                {
                    // Lined-up code keeps its columns.
                    var count = FontNames.IsMono(last.Style.Font) ? Math.Clamp((int)Math.Round(gap / (0.6 * size)), 1, 8) : 1;
                    result.Add(new Glyph(new string(' ', count), right, Math.Max(right, glyph.Left), draft.Baseline, size, last.Style == glyph.Style ? last.Style : last.Style with { Underline = last.Style.Underline && glyph.Style.Underline, Link = last.Style.Link == glyph.Style.Link ? last.Style.Link : null }));
                }
            }

            if (glyph.Size < 0.85 * size && Math.Abs(glyph.Baseline - draft.Baseline) > 0.12 * size)
            {
                glyph.Style = glyph.Style with { Size = Math.Round(size * 2) / 2, Script = glyph.Baseline < draft.Baseline ? 1 : -1 };
            }

            result.Add(glyph);
            right = Math.Max(right, glyph.Right);
            last = glyph;
            space = false;
        }

        return last is null ? null : new Line { Glyphs = result, Size = size, Baseline = draft.Baseline, Left = result[0].Left, Right = right, SpaceAtEnd = space };
    }

    /// <summary>The smallest gap that is a space. Letters can be spaced out themselves, so it depends on the line.</summary>
    private static double SpaceWidth(List<Glyph> glyphs, double size)
    {
        var gaps = new List<double>(glyphs.Count);
        var printed = false;
        for (var i = 1; i < glyphs.Count; i++)
        {
            printed |= glyphs[i].IsSpace;
            if (!glyphs[i].IsSpace && !glyphs[i - 1].IsSpace)
            {
                gaps.Add(Math.Max(0, glyphs[i].Left - glyphs[i - 1].Right));
            }
        }

        if (gaps.Count == 0)
        {
            return 0.2 * size;
        }

        gaps.Sort();
        var usual = Math.Min(gaps[gaps.Count / 2], 0.5 * size);
        return Math.Max((printed ? 0.2 : 0.16) * size, usual + ((printed ? 0.15 : 0.12) * size));
    }

    /// <summary>A large first letter stands on the third line but belongs before the first.</summary>
    private static void MoveDropCaps(List<Line> lines)
    {
        for (var i = 1; i < lines.Count; i++)
        {
            var line = lines[i];
            var cap = line.Glyphs[0];
            if (line.Glyphs.Count < 4 || cap.Size < 1.8 * line.Size || line.Glyphs[1].Size >= 1.8 * line.Size)
            {
                continue;
            }

            var top = cap.Baseline - (0.75 * cap.Size);
            var first = lines.FindIndex(l => l.Baseline - l.Size > top - l.Size && l.Baseline - (0.2 * l.Size) > top && l.Left >= cap.Right - 2 && l.Left < cap.Right + (2 * l.Size));
            if (first < 0 || first >= i)
            {
                continue;
            }

            line.Glyphs.RemoveAt(0);
            while (line.Glyphs.Count > 0 && line.Glyphs[0].IsSpace)
            {
                line.Glyphs.RemoveAt(0);
            }

            var host = lines[first];
            host.Glyphs.Insert(0, new Glyph(cap.Text, cap.Left, cap.Right, host.Baseline, host.Size, host.Glyphs[0].Style));
            for (var k = first; k <= i; k++)
            {
                lines[k].Left = cap.Left;
            }
        }
    }

    public static List<Word> Words(IEnumerable<Line> lines)
    {
        var words = new List<Word>();
        foreach (var line in lines)
        {
            Word? word = null;
            foreach (var glyph in line.Glyphs)
            {
                if (glyph.IsSpace)
                {
                    // Kept with the word, so the space is still known when its line is put together again.
                    if (glyph.Text[0] == ' ')
                    {
                        word?.Glyphs.Add(glyph);
                    }

                    word = null;
                    continue;
                }

                if (word is null)
                {
                    words.Add(word = new Word { Baseline = glyph.Baseline, Size = line.Size, Box = glyph.Box });
                }

                word.Glyphs.Add(glyph);
                word.Box = word.Box.Union(glyph.Box);
                word.Letters += glyph.Text.Length;
            }

            // The space at the end tells later that a word stopped here.
            if (line.SpaceAtEnd && word is not null)
            {
                word.Glyphs.Add(new Glyph(" ", word.Box.Right, word.Box.Right + (0.25 * line.Size), line.Baseline, line.Size, word.Glyphs[^1].Style));
            }
        }

        return words;
    }
}
