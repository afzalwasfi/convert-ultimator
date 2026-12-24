using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using SkiaSharp;
using Topten.RichTextKit;

namespace ConvertUltimator.Core.Converters.Documents.Layout;

/// <summary>One finished line. Positions count from the left edge of the area the text was given.</summary>
/// <param name="Start">Where in the paragraph it starts; pass <paramref name="End"/> to get the next one.</param>
/// <param name="Baseline">Below the top of the line.</param>
internal sealed record SetLine(int Start, int End, float Left, float Width, float Height, float Baseline, bool Last, IReadOnlyList<Action<DrawnPage, float, float>> Ink)
{
    /// <param name="x">The left edge of the area.</param>
    /// <param name="y">The top of the line.</param>
    public void Draw(DrawnPage page, float x, float y)
    {
        foreach (var ink in Ink)
        {
            ink(page, x, y + Baseline);
        }
    }
}

/// <summary>A paragraph whose letters are chosen and measured. Lines are taken from it one at a time, as each can have a different width.</summary>
internal sealed class SetText
{
    private const char Object = '\uFFFC';
    private const float Slack = 0.02f;
    private const float ScriptSize = 0.65f;
    private const float SmallCaps = 0.8f;

    private const string NeverFirst = "、。，．・：；？！）］｝〕〉》」』】ーぁぃぅぇぉっゃゅょァィゥェォッャュョ々％‰℃”’…!%),.:;?]}";
    private const string NeverLast = "（［｛〔〈《「『【“‘([{";

    private static readonly FontMapper Mapper = new BookMapper();
    private static readonly ConcurrentDictionary<SKTypeface, Heights> Metrics = new();

    private static readonly ConcurrentDictionary<SKTypeface, (bool Bold, bool Italic)> Forms = new();

    private readonly Setting _setting;
    private readonly Look _end;
    private readonly bool _mixed;

    // One entry for each code point.
    private readonly List<int> _points = [];
    private readonly List<Piece> _pieces = [];
    private readonly List<Look> _looks = [];
    private readonly HashSet<int> _held = [];
    private readonly HashSet<int> _breaks = [];
    private readonly float[] _widths;
    private readonly bool[] _starts;
    private readonly List<Shaped> _shaped = [];

    /// <param name="end">Decides how high an empty line is.</param>
    public SetText(IEnumerable<Piece> pieces, Setting setting, Look? end = null)
    {
        _setting = setting;
        foreach (var piece in pieces)
        {
            Take(piece);
        }

        _end = end ?? (_looks.Count > 0 ? _looks[^1] : Look.Default);
        _widths = new float[_points.Count];
        _starts = new bool[_points.Count];
        for (var from = 0; from < _points.Count;)
        {
            var to = from;
            while (to < _points.Count && !_breaks.Contains(to))
            {
                to++;
            }

            var runs = Shape(from, to);
            foreach (var run in runs)
            {
                _mixed |= run.RightToLeft;
                Measure(run);
            }

            _shaped.AddRange(runs);
            from = to + 1;
        }

        _mixed |= setting.RightToLeft;
    }

    /// <summary>Where each <see cref="MarkPiece"/> stands.</summary>
    public List<(int At, object Tag)> Marks { get; } = [];

    public bool IsEmpty => _points.Count == 0;

    /// <summary>The longest part that can't be broken, and the whole on one line.</summary>
    public (float Least, float Most) Widths()
    {
        float least = 0, most = 0, word = 0, line = 0;
        for (var i = 0; i < _points.Count; i++)
        {
            if (_breaks.Contains(i))
            {
                line = word = 0;
                continue;
            }

            var wide = _pieces[i] is TabPiece ? _setting.DefaultTab : _widths[i];
            line += wide;
            word = IsSpace(i) ? 0 : (i > 0 && CanBreakBefore(i) ? 0 : word) + wide;
            least = Math.Max(least, word);
            most = Math.Max(most, line);
        }

        return (least + Indent(0), most + Indent(0));

        float Indent(int line) => Math.Max(0, _setting.Left + _setting.Right + (line == 0 ? Math.Max(0, _setting.First) : 0)) + 0.1f;
    }

    /// <summary>All lines for an area of this width.</summary>
    public List<SetLine> Lines(float width)
    {
        var lines = new List<SetLine>();
        var at = 0;
        while (true)
        {
            var line = Next(at, width);
            lines.Add(line);
            if (line.Last)
            {
                return lines;
            }

            at = line.End;
        }
    }

    /// <summary>The line that starts at <paramref name="start"/>. There is always at least one, even in an empty paragraph.</summary>
    /// <param name="from">When something stands on the left, where the line may start.</param>
    /// <param name="to">When something stands on the right, where it has to end.</param>
    public SetLine Next(int start, float width, float from = float.MinValue, float to = float.MaxValue)
    {
        var first = start == 0;
        var indent = first ? _setting.First : 0;
        var left = Math.Max(from, _setting.Left + (_setting.RightToLeft ? 0 : indent));
        var right = Math.Min(to, width - _setting.Right - (_setting.RightToLeft ? indent : 0));
        var room = Math.Max(1, right - left);
        var tabs = new Dictionary<int, (float Width, char? Leader)>();

        var x = 0f;
        var end = start;
        var possible = -1;
        var hard = false;
        while (end < _points.Count)
        {
            if (_breaks.Contains(end))
            {
                hard = true;
                break;
            }

            if (_starts[end])
            {
                if (end > start && CanBreakBefore(end))
                {
                    possible = end;
                }

                var wide = _pieces[end] is TabPiece ? Tab(end, (_setting.RightToLeft ? width - right : left) + x, _setting.RightToLeft ? width - left : right, tabs) : ClusterWidth(end);
                if (_setting.Wrap && x + wide > room + Slack && !IsSpace(end) && end > start)
                {
                    // Nowhere to break: the word is longer than the line.
                    end = possible > start ? possible : end;
                    break;
                }

                x += wide;
            }

            end++;
        }

        var last = end >= _points.Count;
        var shown = end;
        while (shown > start && IsSpace(shown - 1) && _pieces[shown - 1] is not TabPiece)
        {
            shown--;
        }

        return Place(start, shown, hard ? end + 1 : end, left, right, tabs, last, last || hard);
    }

    private SetLine Place(int start, int shown, int next, float left, float right, Dictionary<int, (float Width, char? Leader)> tabs, bool last, bool ends)
    {
        var runs = Runs(start, shown);
        var natural = 0f;
        for (var i = start; i < shown; i++)
        {
            natural += tabs.TryGetValue(i, out var tab) ? tab.Width : _widths[i];
        }

        var side = _setting.Side == Side.Start ? _setting.RightToLeft ? Side.Right : Side.Left : _setting.Side;
        var spare = right - left - natural;
        var gap = 0f;
        var gapsFrom = tabs.Count > 0 ? tabs.Keys.Max() + 1 : start;
        if (side == Side.Justify)
        {
            var gaps = ends || spare <= 0 ? 0 : Enumerable.Range(gapsFrom, Math.Max(0, shown - gapsFrom - 1)).Count(IsGap);
            gap = gaps == 0 ? 0 : spare / gaps;
            side = _setting.RightToLeft && gaps == 0 ? Side.Right : Side.Left;
            natural += gap * gaps;
        }

        var x = side switch
        {
            Side.Right => right - natural,
            Side.Center => left + (spare / 2),
            _ => left,
        };
        var lineLeft = x;

        float up = 0, down = 0, lead = 0, boxUp = 0;
        void Tall(SKTypeface face, float size, float rise)
        {
            var m = Metric(face);
            if (_setting.LetterHeight is { } same)
            {
                var whole = -m.Ascent + m.Descent;
                m = whole <= 0 ? new Heights(-same, 0, 0) : new Heights(m.Ascent * same / whole, m.Descent * same / whole, 0);
            }

            up = Math.Max(up, (-m.Ascent * size) + rise);
            down = Math.Max(down, (m.Descent * size) - rise);
            lead = Math.Max(lead, m.Leading * size);
        }

        var under = new List<Action<DrawnPage, float, float>>();
        var ink = new List<Action<DrawnPage, float, float>>();
        foreach (var run in runs)
        {
            if (_pieces[run.First] is BoxPiece box)
            {
                boxUp = Math.Max(boxUp, box.Height - box.Below);
                down = Math.Max(down, box.Below);
                var at = x;
                ink.Add((page, dx, y) => box.Draw(page, dx + at, y - box.Height + box.Below));
                x += box.Width;
                continue;
            }

            var look = run.Look;
            var from = x;
            if (_pieces[run.First] is TabPiece)
            {
                var (wide, leader) = tabs.GetValueOrDefault(run.First);
                x += wide;
                Tall(FontBook.Find(look.Font, look.Bold, look.Italic), look.Size, look.Rise);
                if (leader is { } dot && wide > 2)
                {
                    Leader(ink, look, dot, from, x);
                }
            }
            else
            {
                Tall(run.Face, look.Size, look.Rise);
                var places = new SKPoint[run.Glyphs.Length];
                for (var g = 0; g < places.Length; g++)
                {
                    places[g] = new SKPoint((run.X[g] * look.Stretch) + x - from, run.Y[g]);
                    if (gap > 0 && run.Points[g] >= gapsFrom && run.Points[g] < shown - 1 && (g == places.Length - 1 || run.Points[g + 1] != run.Points[g]) && IsGap(run.Points[g]))
                    {
                        x += gap;
                    }
                }

                x += run.Width * look.Stretch;
                var (text, clusters) = Said(run);
                var drawn = Forms.GetOrAdd(run.Face, FormOf);
                var glyphs = new GlyphRun(run.Face, look.Size, run.Glyphs, places, text, clusters, look.Color, look.Stretch, look.Bold && !drawn.Bold, look.Italic && !drawn.Italic);
                ink.Add((page, dx, y) => page.Add(glyphs, dx + from, y - look.Rise));
            }

            Decorate(under, ink, run.Face, look, from, x);
        }

        if (up == 0 && down == 0)
        {
            var look = start < _looks.Count ? _looks[start] : _end;
            Tall(FontBook.Find(look.Font, look.Bold, look.Italic), look.Size, 0);
        }

        var letters = up + down + lead;
        var height = _setting.Rule switch
        {
            LineRule.Exact => _setting.Line,
            LineRule.AtLeast => Math.Max(_setting.Line, letters),
            _ => letters * _setting.Line,
        };

        // Extra room goes above the letters, as in Word. A picture makes a line higher but its own height is not multiplied.
        var baseline = height - down;
        if (_setting.Rule == LineRule.Exact)
        {
            baseline = Math.Max(0, height - letters) + (up * Math.Min(1, height / Math.Max(1, letters)));
        }
        else if (boxUp > baseline)
        {
            height += boxUp - baseline;
            baseline = boxUp;
        }

        under.AddRange(ink);
        return new SetLine(start, next, lineLeft, x - lineLeft, height, baseline, last, under);
    }

    private static void Decorate(List<Action<DrawnPage, float, float>> under, List<Action<DrawnPage, float, float>> ink, SKTypeface? face, Look look, float from, float to)
    {
        if (to <= from)
        {
            return;
        }

        var m = Metric(face ?? FontBook.Find(look.Font, look.Bold, look.Italic));
        if (look.Back is { } back)
        {
            under.Add((page, dx, y) => page.Fill(new SKRect(dx + from, y - look.Rise + (m.Ascent * look.Size), dx + to, y - look.Rise + (m.Descent * look.Size)), back));
        }

        var thick = Math.Max(0.4f, look.Size / (look.Bold ? 12 : 18));
        if (look.Underline)
        {
            ink.Add((page, dx, y) => page.Line(dx + from, y - look.Rise + (look.Size * 0.12f), dx + to, y - look.Rise + (look.Size * 0.12f), thick, look.Color));
        }

        if (look.Strike)
        {
            ink.Add((page, dx, y) => page.Line(dx + from, y - look.Rise - (look.Size * 0.26f), dx + to, y - look.Rise - (look.Size * 0.26f), thick, look.Color));
        }

        if (look.Link is { } link)
        {
            ink.Add((page, dx, y) => page.Link(new SKRect(dx + from, y - look.Rise + (m.Ascent * look.Size), dx + to, y - look.Rise + (m.Descent * look.Size)), link));
        }
    }

    private static void Leader(List<Action<DrawnPage, float, float>> ink, Look look, char leader, float from, float to)
    {
        if (leader == '_')
        {
            ink.Add((page, dx, y) => page.Line(dx + from, y + 1, dx + to, y + 1, 0.5f, look.Color));
            return;
        }

        var face = FontBook.Find(look.Font, look.Bold, look.Italic);
        using var font = new SKFont(face, look.Size);
        var glyph = font.GetGlyph(leader);
        var wide = font.GetGlyphWidths([glyph])[0];
        var count = wide <= 0 ? 0 : (int)Math.Min(1000, (to - from - 1) / wide);
        if (count > 0)
        {
            // Dots line up under each other when they are counted from the end.
            var run = new GlyphRun(face, look.Size, [.. Enumerable.Repeat(glyph, count)], [.. Enumerable.Range(0, count).Select(i => new SKPoint(i * wide, 0))], new string(leader, count), [.. Enumerable.Range(0, count).Select(i => (uint)i)], look.Color);
            ink.Add((page, dx, y) => page.Add(run, dx + to - (count * wide), y - look.Rise));
        }
    }

    private float Tab(int index, float x, float right, Dictionary<int, (float Width, char? Leader)> tabs)
    {
        // Distances count from the side the line starts on.
        var hang = _setting.First < 0 ? _setting.RightToLeft ? _setting.Right : _setting.Left : float.MinValue;
        var stop = _setting.Tabs.Where(t => t.At > x + Slack).MinBy(t => t.At);
        if (hang > x + Slack && (stop is null || hang < stop.At))
        {
            stop = new TabStop(hang);
        }

        stop ??= new TabStop((MathF.Floor((x + Slack) / _setting.DefaultTab) + 1) * _setting.DefaultTab);
        var wide = stop.At - x;
        if (stop.Kind != TabKind.Left)
        {
            float text = 0, before = -1;
            for (var i = index + 1; i < _points.Count && !_breaks.Contains(i) && _pieces[i] is not TabPiece; i++)
            {
                if (before < 0 && _points[i] is '.' or ',')
                {
                    before = text;
                }

                text += _widths[i];
            }

            wide -= stop.Kind switch
            {
                TabKind.Right => text,
                TabKind.Center => text / 2,
                _ => before < 0 ? text : before,
            };

            // A right tab at the very edge must not push the last letters to the next line.
            wide = Math.Min(Math.Max(0, wide), Math.Max(0, right - x - Math.Min(text, right - x)));
        }

        tabs[index] = (wide, stop.Leader);
        return wide;
    }

    private void Take(Piece piece)
    {
        switch (piece)
        {
            case TextPiece text:
                AddText(text.Text, text.Look);
                break;
            case TabPiece tab:
                Add(Object, tab, tab.Look);
                break;
            case LinePiece line:
                _breaks.Add(_points.Count);
                Add('\n', line, line.Look);
                break;
            case MarkPiece mark:
                Marks.Add((_points.Count, mark.Tag));
                break;
            case BoxPiece:
                Add(Object, piece, _looks.Count > 0 ? _looks[^1] : Look.Default);
                break;
        }
    }

    private void Add(int point, Piece piece, Look look)
    {
        _points.Add(point);
        _pieces.Add(piece);
        _looks.Add(look);
    }

    private void AddText(string text, Look look)
    {
        var upper = look.Case == Case.Upper;
        var caps = look.Case == Case.Small;
        if (look.Script != Script.None)
        {
            look = look with { Script = Script.None, Size = look.Size * ScriptSize, Rise = look.Rise + (look.Size * (look.Script == Script.Super ? 0.34f : -0.12f)) };
        }

        var small = caps ? look with { Case = Case.AsIs, Size = look.Size * SmallCaps } : look;
        look = look with { Case = Case.AsIs };
        var part = new TextPiece(text, look);
        foreach (var rune in text.EnumerateRunes())
        {
            switch (rune.Value)
            {
                case '\t':
                    Take(new TabPiece(look));
                    break;
                case '\n' or 0x0B or 0x2028:
                    Take(new LinePiece(look));
                    break;
                case < ' ' or 0x7F or 0xAD or 0xFEFF or 0xFFFC:
                    break;
                case 0x2011:
                    // Many fonts don't have the hyphen that never breaks.
                    _held.Add(_points.Count);
                    Add('-', part, look);
                    break;
                default:
                    var shown = upper || (caps && Rune.IsLower(rune)) ? Rune.ToUpper(rune, CultureInfo.InvariantCulture) : rune;
                    Add(shown.Value, part, caps && Rune.IsLower(rune) ? small : look);
                    break;
            }
        }
    }

    private List<Shaped> Runs(int start, int end)
    {
        if (end <= start)
        {
            return [];
        }

        if (_mixed)
        {
            // The order on the line depends on where the line ends.
            return Shape(start, end);
        }

        var runs = new List<Shaped>();
        foreach (var run in _shaped)
        {
            if (run.First < end && run.Last >= start)
            {
                runs.Add(run.First >= start && run.Last < end ? run : run.Cut(start, end));
            }
        }

        return runs;
    }

    private void Measure(Shaped run)
    {
        for (var g = 0; g < run.Glyphs.Length; g++)
        {
            _starts[run.Points[g]] = true;
        }

        // The room of a letter is what lies between its first mark and the next letter's.
        var from = 0;
        while (from < run.Glyphs.Length)
        {
            var to = from + 1;
            while (to < run.Glyphs.Length && run.Points[to] == run.Points[from])
            {
                to++;
            }

            var index = run.Points[from];
            _widths[index] = _pieces[index] switch
            {
                BoxPiece box => box.Width,
                TabPiece => 0,
                _ => ((to < run.Glyphs.Length ? run.Origin[to] : run.Width) - run.Origin[from]) * _looks[index].Stretch,
            };
            from = to;
        }
    }

    private float ClusterWidth(int index) => _widths[index];

    private bool IsSpace(int index) => _points[index] is ' ' or 0x3000 or 0x1680 or (>= 0x2000 and <= 0x200B and not 0x2007);

    private bool IsGap(int index) => (IsSpace(index) || _points[index] == 0xA0 || IsIdeograph(_points[index])) && _pieces[index] is TextPiece;

    private static bool IsIdeograph(int c) => c is (>= 0x2E80 and <= 0x9FFF) or (>= 0xF900 and <= 0xFAFF) or (>= 0xFF00 and <= 0xFF60) or (>= 0x20000 and <= 0x3FFFF);

    private static bool Among(string set, int c) => c < 0x10000 && set.Contains((char)c);

    private bool CanBreakBefore(int i)
    {
        int before = _points[i - 1], c = _points[i];
        if (IsSpace(i))
        {
            return false;
        }

        if (IsSpace(i - 1) || _pieces[i - 1] is TabPiece)
        {
            return true;
        }

        if (_pieces[i] is BoxPiece || _pieces[i - 1] is BoxPiece)
        {
            return c != 0xA0 && before != 0xA0;
        }

        if (before is 0x2010 or 0x2012 or 0x2013 or 0x2014 || (before == '-' && !_held.Contains(i - 1)))
        {
            return i > 1 && !IsSpace(i - 2) && IsLetter(c) && (before != '-' || IsLetterOrDigit(_points[i - 2]));
        }

        return (IsIdeograph(c) || IsIdeograph(before)) && before != 0xA0 && c != 0xA0 && !Among(NeverFirst, c) && !Among(NeverLast, before);
    }

    private static bool IsLetter(int c) => Rune.IsValid(c) && Rune.IsLetter(new Rune(c));

    private static bool IsLetterOrDigit(int c) => Rune.IsValid(c) && Rune.IsLetterOrDigit(new Rune(c));

    private static Heights Metric(SKTypeface face) => Metrics.GetOrAdd(face, f =>
    {
        using var font = new SKFont(f, 1000) { LinearMetrics = true, Hinting = SKFontHinting.None };
        var m = font.Metrics;
        return new Heights(m.Ascent / 1000, m.Descent / 1000, Math.Max(0, m.Leading / 1000));
    });

    /// <summary>Whether the letters in the font file are bold and slanted. Windows also says so for fonts that it would only make look like that itself.</summary>
    private static (bool Bold, bool Italic) FormOf(SKTypeface face)
    {
        const uint Os2 = 0x4F532F32;
        return face.TryGetTableData(Os2, out var table) && table.Length > 63
            ? (((table[4] << 8) | table[5]) >= 600 || (table[63] & 0x20) != 0, (table[63] & 1) != 0 || (table[62] & 2) != 0)
            : (face.FontWeight >= 600, face.IsItalic);
    }

    private (string Text, uint[] Clusters) Said(Shaped run)
    {
        var text = new StringBuilder();
        var places = new Dictionary<int, uint>();
        var bytes = 0u;
        for (var i = run.First; i <= run.Last; i++)
        {
            places[i] = bytes;
            var rune = Rune.IsValid(_points[i]) ? new Rune(_points[i]) : Rune.ReplacementChar;
            text.Append(rune.ToString());
            bytes += (uint)rune.Utf8SequenceLength;
        }

        return (text.ToString(), [.. run.Points.Select(p => places.GetValueOrDefault(p))]);
    }

    /// <summary>Chooses letters for a part of the text and puts them in the order they are seen.</summary>
    private List<Shaped> Shape(int from, int to)
    {
        if (to <= from)
        {
            return [];
        }

        var block = new TextBlock { FontMapper = Mapper, BaseDirection = _setting.RightToLeft ? TextDirection.RTL : TextDirection.LTR, Alignment = TextAlignment.Left };
        var text = new StringBuilder();
        for (var i = from; i < to;)
        {
            var piece = _pieces[i];
            var look = _looks[i];
            text.Clear();
            for (; i < to && ReferenceEquals(_pieces[i], piece) && ReferenceEquals(_looks[i], look); i++)
            {
                text.Append(Rune.IsValid(_points[i]) ? new Rune(_points[i]).ToString() : "\uFFFD");
            }

            block.AddText(text.ToString(), new LookStyle(look));
        }

        var runs = new List<Shaped>();

        // The library lists them in the order they are read.
        foreach (var run in block.Lines.SelectMany(l => l.Runs).OrderBy(r => r.XCoord))
        {
            var baseline = run.Line.YCoord + run.Line.BaseLine;
            if (run.Glyphs.Length > 0 && run.RunKind != FontRunKind.Ellipsis)
            {
                var points = run.Clusters.ToArray();
                for (var g = 0; g < points.Length; g++)
                {
                    points[g] += from;
                }

                var places = run.GlyphPositions.ToArray();

                // Boxes and tabs stand alone.
                var made = new Shaped(run.Typeface, ((LookStyle)run.Style).Look, run.Direction == TextDirection.RTL, run.Start + from, run.End + from - 1, run.Glyphs.ToArray(), points, [.. places.Select(p => p.X - run.XCoord)], [.. places.Select(p => p.Y - baseline)], run.Width);
                runs.AddRange(Alone(made));
            }
        }

        return runs;
    }

    private IEnumerable<Shaped> Alone(Shaped run)
    {
        if (!Enumerable.Range(run.First, run.Last - run.First + 1).Any(i => _pieces[i] is not TextPiece))
        {
            yield return run;
            yield break;
        }

        var parts = new List<(int From, int To)>();
        for (var i = run.First; i <= run.Last;)
        {
            var end = i + 1;
            while (_pieces[i] is TextPiece && end <= run.Last && _pieces[end] is TextPiece)
            {
                end++;
            }

            parts.Add((i, end));
            i = end;
        }

        if (run.RightToLeft)
        {
            parts.Reverse();
        }

        foreach (var (from, to) in parts)
        {
            yield return run.Cut(from, to);
        }
    }

    /// <param name="First">The first code point.</param>
    /// <param name="Last">The last one, included.</param>
    /// <param name="Points">The code point each letter comes from.</param>
    private sealed record Shaped(SKTypeface Face, Look Look, bool RightToLeft, int First, int Last, ushort[] Glyphs, int[] Points, float[] X, float[] Y, float Width)
    {
        /// <summary>Where the room of each letter starts. Marks above and below letters reach out of it.</summary>
        public float[] Origin { get; } = Origins(Points, X);

        public Shaped Cut(int from, int to)
        {
            int start = -1, end = -1;
            for (var g = 0; g < Points.Length; g++)
            {
                if (Points[g] >= from && Points[g] < to)
                {
                    start = start < 0 ? g : start;
                    end = g + 1;
                }
            }

            if (start < 0)
            {
                return this with { First = Math.Max(First, from), Last = Math.Min(Last, to - 1), Glyphs = [], Points = [], X = [], Y = [], Width = 0 };
            }

            var left = Origin[start];
            var right = end < Points.Length ? Origin[end] : Width;
            return new Shaped(Face, Look, RightToLeft, Math.Max(First, from), Math.Min(Last, to - 1), Glyphs[start..end], Points[start..end], [.. X[start..end].Select(x => x - left)], Y[start..end], right - left);
        }

        private static float[] Origins(int[] points, float[] x)
        {
            var origins = new float[x.Length];
            for (var from = 0; from < x.Length;)
            {
                var to = from + 1;
                var least = x[from];
                while (to < x.Length && points[to] == points[from])
                {
                    least = Math.Min(least, x[to++]);
                }

                Array.Fill(origins, from == 0 ? 0 : least, from, to - from);
                from = to;
            }

            return origins;
        }
    }

    /// <summary>For letters of one point.</summary>
    /// <param name="Ascent">Negative: above the line.</param>
    private readonly record struct Heights(float Ascent, float Descent, float Leading);

    private sealed class LookStyle : Topten.RichTextKit.Style
    {
        public LookStyle(Look look)
        {
            Look = look;
            FontFamily = look.Font;
            FontSize = look.Size;
            FontWeight = look.Bold ? 700 : 400;
            FontItalic = look.Italic;
            LetterSpacing = look.Spacing;
        }

        public Look Look { get; }
    }

    private sealed class BookMapper : FontMapper
    {
        public override SKTypeface TypefaceFromStyle(IStyle style, bool ignoreFontVariants) => FontBook.Find(style.FontFamily, style.FontWeight >= 600, style.FontItalic);
    }
}
