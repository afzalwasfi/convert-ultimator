using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Layout.Shapes;
using ConvertUltimator.Core.Converters.Documents.Slides;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Pdf;

/// <summary>
/// Makes a slide of each page. Text goes into text boxes where it was printed, pictures become pictures,
/// and everything else on the page is the background, so a slide looks like its page.
/// </summary>
internal static class SlideMaker
{
    private const int BackgroundDpi = 144;
    private const int MostPictures = 60;

    /// <summary>PowerPoint has no slides larger than this many points.</summary>
    private const double LargestSide = 4032;

    public static async Task<Deck> MakeAsync(PdfSource source, RawPage[] raw, bool about, IAppLog log, IProgress<double> progress, CancellationToken ct)
    {
        var parts = new Drawn[raw.Length];
        await Task.Run(() =>
        {
            PdfStage stage;
            lock (PdfPictures.Pdfium)
            {
                stage = PdfSource.Guard(() => new PdfStage(source.Bytes));
            }

            try
            {
                for (var i = 0; i < raw.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();

                    // Held for one page at a time, so other files and previews get their turn.
                    lock (PdfPictures.Pdfium)
                    {
                        parts[i] = Take(stage, raw[i], source.HasFields(raw[i].Number), log);
                    }

                    progress.Report((i + 1.0) / raw.Length);
                }
            }
            finally
            {
                lock (PdfPictures.Pdfium)
                {
                    stage.Dispose();
                }
            }
        }, ct).WaitAsync(ct).ConfigureAwait(false);

        var texts = new List<TextBox>[raw.Length];
        for (var i = 0; i < raw.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            texts[i] = parts[i].Whole ? [] : Boxes(raw[i]);
        }

        DocumentReader.ResolveHyphens([.. texts.SelectMany(t => t).SelectMany(t => t.Paragraphs)]);

        // All slides of a file have one size: that of most pages.
        var (w, h) = parts.GroupBy(p => (Math.Round(p.Width), Math.Round(p.Height))).MaxBy(g => g.Count())!.First() is var usual ? (usual.Width, usual.Height) : default;
        var shrink = Math.Min(1, LargestSide / Math.Max(w, h));
        (w, h) = (w * shrink, h * shrink);
        var slides = parts.Select((p, i) => Slide(p, texts[i], w, h)).ToList();
        return new Deck((float)w, (float)h, slides) { Title = about ? source.Title : null, Author = about ? source.Author : null };
    }

    /// <param name="Whole">The page is one picture, because its text can't be read or was only recognised.</param>
    private sealed record Drawn(double Width, double Height, bool Whole, byte[]? Back, SKColor Color, List<(Box Box, byte[] Bytes)> Pictures);

    private static Drawn Take(PdfStage stage, RawPage raw, bool fields, IAppLog log)
    {
        try
        {
            using var page = stage.Open(raw.Number, raw.Turn);
            var whole = raw.Scanned || raw.Recognised;
            var pictures = new List<(Box, byte[])>();
            if (!whole)
            {
                var bad = raw.Glyphs.FindAll(g => g.Text.Any(c => c == '\uFFFD' || (c is >= '\uE000' and <= '\uF8FF' && !ListMarkers.IsBullet(c))));
                raw.Glyphs.RemoveAll(bad.Contains);
                var seen = page.HideText(raw.Glyphs, bad);
                raw.Glyphs.RemoveAll(seen.Contains);
                DropShadows(raw.Glyphs);
                pictures = page.TakePictures(MostPictures);
            }

            // What was filled in on a form is text on the slide, so the form isn't drawn with it.
            var (bytes, color) = page.DrawRest(BackgroundDpi, whole || !fields);
            return new Drawn(page.Width, page.Height, whole, bytes, color, pictures);
        }
        catch (ConversionException ex)
        {
            log.Warn($"Page {raw.Number}: {ex.Message}");
            return new Drawn(raw.Width, raw.Height, false, null, SKColors.White, []);
        }
    }

    /// <summary>The shadow of a letter is the same letter printed before it, a little to the side and lower or higher.</summary>
    private static void DropShadows(List<Glyph> glyphs)
    {
        var seen = new Dictionary<(string, int, int), List<Glyph>>();
        var shadows = new HashSet<Glyph>();
        foreach (var glyph in glyphs.Where(g => !g.IsSpace))
        {
            var (x, y) = ((int)Math.Floor(glyph.Left / 20), (int)Math.Floor(glyph.Baseline / 20));
            for (var dx = -1; dx <= 1; dx++)
            {
                for (var dy = -1; dy <= 1; dy++)
                {
                    shadows.UnionWith(seen.GetValueOrDefault((glyph.Text, x + dx, y + dy), []).Where(o => o.Style.Color != glyph.Style.Color && Math.Abs(o.Size - glyph.Size) < 0.5
                        && Math.Abs(o.Baseline - glyph.Baseline) is var down && down > 0.02 * glyph.Size && down < 0.25 * glyph.Size && Math.Abs(o.Left - glyph.Left) < 0.25 * glyph.Size));
                }
            }

            (seen.TryGetValue((glyph.Text, x, y), out var list) ? list : seen[(glyph.Text, x, y)] = []).Add(glyph);
        }

        glyphs.RemoveAll(shadows.Contains);
    }

    private static Slide Slide(Drawn page, List<TextBox> texts, double width, double height)
    {
        var scale = Math.Min(width / page.Width, height / page.Height);
        var same = Math.Abs(page.Width * scale - width) < 1 && Math.Abs(page.Height * scale - height) < 1;
        if (Math.Abs(scale - 1) < 0.002)
        {
            scale = 1;
        }

        var (dx, dy) = ((width - (page.Width * scale)) / 2, (height - (page.Height * scale)) / 2);
        SKRect Place(Box b) => new((float)(dx + (b.Left * scale)), (float)(dy + (b.Top * scale)), (float)(dx + (b.Right * scale)), (float)(dy + (b.Bottom * scale)));

        var items = new List<SlideItem>();
        if (!same && page.Back is { } back)
        {
            items.Add(new SlidePicture(Place(new Box(0, 0, page.Width, page.Height)), back) { Name = "Page" });
        }

        items.AddRange(page.Pictures.Select((p, i) => new SlidePicture(Place(p.Box), p.Bytes) { Name = "Picture " + (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) }));
        var title = Title(texts, page.Height);
        foreach (var text in texts)
        {
            items.Add(new SlideShape(Place(text.Box)) { Text = text.Make((float)scale), Role = text == title ? SlideRole.Title : SlideRole.None });
        }

        return new Slide(items) { Background = same && page.Back is { } whole ? new PicturePaint(whole) : new SolidPaint(page.Color) };
    }

    /// <summary>The largest text in the upper part of the page, if it stands out.</summary>
    private static TextBox? Title(List<TextBox> texts, double height)
    {
        var best = texts.Where(t => t.Box.Top < 0.45 * height && t.Lines <= 3 && t.Letters > 1).OrderByDescending(t => Math.Round(t.Size)).ThenBy(t => t.Box.Top).FirstOrDefault();
        return best is not null && (texts.Count == 1 || best.Size > 1.15 * texts.Where(t => t != best).Select(t => t.Size).Order().ElementAt((texts.Count - 1) / 2)) ? best : null;
    }

    /// <summary>Lines that belong together, with the paragraphs they make.</summary>
    private sealed class TextBox
    {
        private const double Slack = 2;

        private readonly List<Line> _lines;
        private readonly Align _align;
        private readonly double _left;
        private readonly double _right;
        private readonly double[] _baselines;
        private readonly bool _wraps;

        public TextBox(List<Line> lines, double pageWidth, Box? area)
        {
            _lines = lines;
            _baselines = [.. lines.Select(l => l.Baseline)];
            (_left, _right) = (lines.Min(l => l.Left), lines.Max(l => l.Right));
            Letters = lines.Sum(l => l.Glyphs.Count);
            Size = lines.Max(l => l.Size);
            Paragraphs = ParagraphBuilder.Build(lines, _left, _right, [], []);
            _align = Side(pageWidth, area);
            if (_align == Align.Center)
            {
                // Titles and names are broken where it looks best, so their lines stay as they are.
                Paragraphs = [.. lines.SelectMany(l => ParagraphBuilder.Build([l], _left, _right, [], []))];
            }

            _wraps = Paragraphs.Exists(p => p.Lines > 1);
            var first = Height(0);
            Top = _baselines[0] - (0.8 * first);
            var last = Paragraphs.Count - 1;

            // Fonts differ a little between computers; without this room the last word of a full line would move down.
            var room = _wraps ? Room() : 0;
            var rtl = Paragraphs[0].Rtl;
            Box = new Box(_left - (rtl ? room : 0), Top, _right + (rtl ? 0 : room), Math.Max(Top + 1, _baselines[^1] + (0.2 * Height(last))));
        }

        public List<Paragraph> Paragraphs { get; }

        public Box Box { get; }

        public double Size { get; }

        public int Letters { get; }

        public int Lines => _lines.Count;

        private double Top { get; }

        /// <summary>Less than what would let the first word of a line move up to the line above.</summary>
        private double Room()
        {
            var room = Slack + (0.015 * (_right - _left));
            for (var p = 0; p < Paragraphs.Count; p++)
            {
                for (var i = First(p) + 1; i < First(p) + Paragraphs[p].Lines; i++)
                {
                    var (above, word) = (_lines[i - 1], _lines[i].Rtl ? Enumerable.Reverse(_lines[i].Glyphs).TakeWhile(g => !g.IsSpace) : _lines[i].Glyphs.TakeWhile(g => !g.IsSpace));
                    var free = above.Rtl ? above.Left - _left : _right - above.Right;
                    room = Math.Min(room, 0.6 * Math.Max(0, word.Sum(g => g.Right - g.Left) + (0.22 * above.Size) - free));
                }
            }

            return room;
        }

        private Align Side(double pageWidth, Box? area)
        {
            if (Paragraphs.Exists(p => p.Marker is not null))
            {
                return Align.Start;
            }

            var (lefts, rights, middles) = (Spread(l => l.Left), Spread(l => l.Right), Spread(l => (l.Left + l.Right) / 2));
            if (_lines.Count > 1 && lefts > 3)
            {
                return middles < Math.Max(2.5, 0.2 * Size) && middles < rights ? Align.Center : rights < 2 && !Paragraphs[0].Rtl ? Align.End : Align.Start;
            }

            // One line in the middle of the page or of a coloured area was centred there.
            var middle = (_left + _right) / 2;
            var inside = area ?? new Box(0, 0, pageWidth, 1);
            return _lines.Count == 1 && Math.Abs(middle - inside.CenterX) < 2 && _left - inside.Left > 2 ? Align.Center : Align.Start;
        }

        private double Spread(Func<Line, double> of) => _lines.Max(of) - _lines.Min(of);

        private int First(int paragraph) => Paragraphs.Take(paragraph).Sum(p => p.Lines);

        /// <summary>Of the lines of a paragraph. The first line of a box has nothing above it to measure from.</summary>
        private double Height(int paragraph)
        {
            var (from, count) = (First(paragraph), Paragraphs[paragraph].Lines);
            var usual = 1.2 * Paragraphs[paragraph].Size;
            var own = count > 1 ? (_baselines[from + count - 1] - _baselines[from]) / (count - 1) : usual;
            return paragraph == 0 ? own : Math.Min(own, Math.Max(1, _baselines[from] - _baselines[from - 1]));
        }

        public SlideText Make(float scale)
        {
            var made = new List<SlideParagraph>();
            for (var i = 0; i < Paragraphs.Count; i++)
            {
                var p = Paragraphs[i];
                var from = First(i);
                var before = i == 0 ? 0 : _baselines[from] - _baselines[from - 1] - (0.8 * Height(i)) - (0.2 * Height(i - 1));
                var pieces = p.Runs.SelectMany(r => Pieces(r, scale)).ToList();
                var centred = _align == Align.Center;
                var side = centred ? Layout.Side.Center : _align == Align.End ? Layout.Side.Right : p.Align == Align.Justify ? Layout.Side.Justify : p.Rtl ? Layout.Side.Right : Layout.Side.Left;
                var plain = centred || _align == Align.End;
                var indent = plain ? 0 : Math.Max(0, p.Indent) * scale;
                made.Add(new SlideParagraph(pieces)
                {
                    Setting = new Setting
                    {
                        Side = side,
                        RightToLeft = p.Rtl,
                        Left = p.Rtl ? 0 : (float)indent,
                        Right = p.Rtl ? (float)indent : 0,
                        First = plain ? 0 : (float)Math.Max(-indent, p.FirstLine * scale),
                        Rule = LineRule.Exact,
                        Line = (float)(Height(i) * scale),
                        Tabs = [.. p.Tabs.Take(20).Select(t => new Layout.TabStop((float)(t.Position * scale), t.AtEnd ? TabKind.Right : TabKind.Left, t.Dots ? '.' : null))],
                        Wrap = _wraps,
                    },
                    Before = (float)(Math.Max(0, before) * scale),
                    End = Look(p.Runs[^1].Style, scale),
                    List = p.Marker is { } m ? Mark(m, scale) : null,
                });
            }

            return new SlideText(made) { Padding = default, Wrap = _wraps, At = Layout.Side.Left };
        }

        private static IEnumerable<Piece> Pieces(TextRun run, float scale)
        {
            var look = Look(run.Style, scale);
            foreach (var (part, i) in run.Text.Split('\t').Select((p, i) => (p, i)))
            {
                if (i > 0)
                {
                    yield return new TabPiece(look);
                }

                if (part.Length > 0)
                {
                    yield return new TextPiece(part, look);
                }
            }
        }

        private static ListMark Mark(ListMarker m, float scale) => new(m.Text, Look(m.Style, scale) with { Font = m.Ordered ? m.Style.Font : "Arial" }, Ordered: m.Ordered, Number: m.Number, Kind: m.Kind switch
        {
            'a' => NumberKind.LowerLetter,
            'A' => NumberKind.UpperLetter,
            'i' => NumberKind.LowerRoman,
            'I' => NumberKind.UpperRoman,
            _ => NumberKind.Decimal,
        });

        private static Look Look(TextStyle s, float scale) => new()
        {
            Font = s.Font,
            Size = (float)s.Size * scale,
            Bold = s.Bold,
            Italic = s.Italic,
            Underline = s.Underline,
            Strike = s.Strike,
            Color = s.Color is { } c ? new SKColor((byte)(c >> 16), (byte)(c >> 8), (byte)c) : SKColors.Black,
            Script = s.Script switch { > 0 => Script.Super, < 0 => Script.Sub, _ => Script.None },
            Link = s.Link,
        };
    }

    /// <summary>A stretch of text that may grow by the lines below it.</summary>
    private sealed record Draft(List<Line> Lines, Box? Area);

    private static List<TextBox> Boxes(RawPage page)
    {
        var drafts = new List<Draft>();
        var fills = page.Fills.Select(f => f.Box).Where(b => b.Area < 0.95 * page.Width * page.Height && b.Height > 4 && b.Width > 4).Take(3000).ToList();
        foreach (var line in LineBuilder.Lines(page.Glyphs).SelectMany(l => Split(l, page, fills)).OrderBy(l => l.Baseline).ThenBy(l => l.Left))
        {
            var area = Area(line, fills);
            var above = drafts.Where(d => d.Area == area && Follows(d.Lines, line, page)).MinBy(d => Math.Abs(d.Lines[^1].Left - line.Left));
            if (above is null)
            {
                drafts.Add(new Draft([line], area));
            }
            else
            {
                above.Lines.Add(line);
            }
        }

        return drafts.ConvertAll(d => new TextBox(d.Lines, page.Width, d.Area));
    }

    /// <summary>The smallest coloured area behind a line, such as a card or a table cell.</summary>
    private static Box? Area(Line line, List<Box> fills)
    {
        Box? best = null;
        var (x, y) = ((line.Left + line.Right) / 2, line.Baseline - (0.3 * line.Size));
        foreach (var fill in fills)
        {
            if (fill.Contains(x, y) && (best is null || fill.Area < best.Value.Area))
            {
                best = fill;
            }
        }

        return best;
    }

    /// <summary>Text next to each other on one height usually belongs to different columns or cells.</summary>
    private static IEnumerable<Line> Split(Line line, RawPage page, List<Box> fills)
    {
        // Gaps much wider than the others of a line, unless it is code with its columns lined up.
        var gaps = line.Glyphs.Where(g => g.IsSpace).Select(g => g.Right - g.Left).Order().ToList();
        var wide = gaps.Count == 0 || FontNames.IsMono(line.Glyphs[0].Style.Font) ? double.MaxValue : Math.Max(0.8 * line.Size, gaps.Count > 2 ? 2.5 * gaps[gaps.Count / 2] : 0);
        var parts = new List<List<Glyph>> { new() };
        for (var i = 0; i < line.Glyphs.Count; i++)
        {
            var glyph = line.Glyphs[i];
            if (glyph.IsSpace && i > 0 && i < line.Glyphs.Count - 1)
            {
                var y = line.Baseline - (0.3 * line.Size);
                var (from, to) = (glyph.Left - 0.5, glyph.Right + 0.5);
                var apart = page.Vertical.Exists(v => v.At >= from && v.At <= to && v.From <= y && v.To >= y)
                    || fills.Exists(f => f.Top <= y && f.Bottom >= y && ((f.Left >= from && f.Left <= to) || (f.Right >= from && f.Right <= to)));
                var text = string.Concat(parts[^1].Select(g => g.Text)).Trim();
                var numbers = glyph.Right - glyph.Left > 0.32 * line.Size && IsNumber(line.Glyphs.Take(i).Reverse()) && IsNumber(line.Glyphs.Skip(i + 1));
                var far = numbers || glyph.Text == "\t" || glyph.Right - glyph.Left > wide;
                var bullet = far && glyph.Right - glyph.Left < 5 * line.Size && text.Length is > 0 and < 6 && ListMarkers.LooksLikeMarker(text);
                if (apart || (far && !bullet))
                {
                    parts.Add([]);
                    continue;
                }
            }

            parts[^1].Add(glyph);
        }

        // Read again on their own, because columns often stand on slightly different lines.
        return parts.Count == 1 ? [line] : parts.SelectMany(LineBuilder.Lines);
    }

    /// <summary>Such as the numbers along the side of a chart.</summary>
    private static bool IsNumber(IEnumerable<Glyph> from)
    {
        var word = from.TakeWhile(g => !g.IsSpace).Take(12).ToList();
        return word.Exists(g => char.IsDigit(g.Text[0])) && word.TrueForAll(g => char.IsDigit(g.Text[0]) || ".,%-+\u2212$€£".Contains(g.Text[0]));
    }

    private static bool Follows(List<Line> lines, Line next, RawPage page)
    {
        var last = lines[^1];
        var size = Math.Max(last.Size, next.Size);
        var step = next.Baseline - last.Baseline;
        if (Math.Abs(last.Size - next.Size) > 0.12 * size || step < 0.6 * size || step > 2.1 * size || last.Glyphs[0].Style.Color != next.Glyphs[0].Style.Color && last.IsBold != next.IsBold)
        {
            return false;
        }

        // Lines much further apart than those above start something new.
        if (lines.Count > 1 && step > 1.7 * (last.Baseline - lines[^2].Baseline))
        {
            return false;
        }

        var (left, right) = (lines.Min(l => l.Left), lines.Max(l => l.Right));
        if (Math.Min(right, next.Right) - Math.Max(left, next.Left) < 0.5 * Math.Min(right - left, next.Right - next.Left))
        {
            return false;
        }

        if (page.Horizontal.Exists(r => r.At > last.Baseline + (0.3 * last.Size) && r.At < next.Baseline - (0.6 * next.Size) && r.From < Math.Min(right, next.Right) && r.To > Math.Max(left, next.Left)))
        {
            return false;
        }

        var middle = Math.Abs(((left + right) / 2) - ((next.Left + next.Right) / 2)) < 2.5;
        var side = lines.Exists(l => Math.Abs(l.Left - next.Left) < 1.5 || Math.Abs(l.Right - next.Right) < 1.5);
        var listed = ListMarkers.Find(next.Glyphs, next.Size, false, out _) is not null || ListMarkers.Find(lines[0].Glyphs, last.Size, false, out _) is not null;
        return side || middle || (Math.Abs(next.Left - last.Left) < (listed ? 6 : 2.5) * size);
    }
}
