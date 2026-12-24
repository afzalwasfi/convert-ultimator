using System.Collections.Concurrent;
using System.Text;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Layout;

/// <param name="Signs">The codes stand for signs of a font such as Wingdings.</param>
internal sealed record LetterLook(string Font, float Size, SKColor Color, bool Bold = false, bool Italic = false, bool Underline = false, bool Strike = false, float Stretch = 1, bool Signs = false);

/// <summary>One line of letters whose places are given by a drawing, instead of being worked out like in a paragraph.</summary>
internal sealed class Letters
{
    private static readonly ConcurrentDictionary<int, SKTypeface?> Others = new();
    private static readonly ConcurrentDictionary<SKTypeface, Dictionary<ushort, char>> Backwards = new();
    private static readonly ConcurrentDictionary<SKTypeface, (float Up, float Down)> Heights = new();

    private readonly List<(GlyphRun Run, float X)> _runs = [];
    private readonly SetLine? _line;
    private readonly float _squeeze = 1;
    private readonly LetterLook _look;

    /// <param name="steps">How far to go after each UTF-16 unit, in points, or null for the font's own widths.</param>
    /// <param name="fit">False when the steps are known to be right even if the letters then overlap.</param>
    public Letters(string text, LetterLook look, float[]? steps = null, bool rightToLeft = false, bool fit = true)
    {
        _look = look;
        var face = FontBook.Find(look.Font, look.Bold, look.Italic);
        if (!look.Signs && (rightToLeft || NeedsShaping(text)))
        {
            // Letters that join or reorder can't be placed one by one: they are set as text and fitted to the whole width.
            var like = new Look { Font = look.Font, Size = look.Size, Color = look.Color, Bold = look.Bold, Italic = look.Italic, Stretch = look.Stretch };
            _line = new SetText([new TextPiece(text.Replace('\t', ' ').Replace('\n', ' '), like)], new Setting { Wrap = false, Side = Side.Left, RightToLeft = rightToLeft }, like).Next(0, 100_000);
            Width = _line.Width;
            if (steps is not null && steps.Sum() is > 0 and var whole && Width > 0)
            {
                _squeeze = Math.Clamp(whole / Width, 0.3f, 3);
                Width = whole;
            }

            return;
        }

        var glyphs = new List<(SKTypeface Face, ushort Glyph, float X, int Text)>();
        var said = new StringBuilder();
        var starts = new List<int>();
        var x = 0f;
        var natural = 0f;
        using var font = new SKFont(face, look.Size) { LinearMetrics = true, Hinting = SKFontHinting.None };
        SKFont? other = null;
        for (var i = 0; i < text.Length; i++)
        {
            int code = text[i];
            var units = 1;
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                code = char.ConvertToUtf32(text[i], text[i + 1]);
                units = 2;
            }

            var step = 0f;
            for (var u = 0; u < units; u++)
            {
                step += steps is not null && i + u < steps.Length ? steps[i + u] : 0;
            }

            i += units - 1;
            var sign = look.Signs ? SymbolFonts.Sign(look.Font, code) : code;
            var used = face;
            ushort glyph = 0;
            if (look.Signs)
            {
                glyph = code <= 0xFF ? font.GetGlyph(0xF000 + code) : font.GetGlyph(code);
                glyph = glyph == 0 && FontBook.Has(look.Font) ? font.GetGlyph(code) : glyph;
            }

            if (glyph == 0 && sign >= ' ')
            {
                glyph = font.GetGlyph(sign);
                if (glyph == 0 && Others.GetOrAdd(sign, c => SKFontManager.Default.MatchCharacter(c)) is { } better)
                {
                    used = better;
                    glyph = Number(better, sign);
                }
            }

            var own = 0f;
            if (sign >= ' ' && !(glyph == 0 && sign is 0x200B or 0x200E or 0x200F or 0xFEFF or 0xAD))
            {
                if (ReferenceEquals(used, face))
                {
                    own = font.GetGlyphWidths([glyph])[0];
                }
                else
                {
                    if (other is null || !ReferenceEquals(other.Typeface, used))
                    {
                        other?.Dispose();
                        other = new SKFont(used, look.Size) { LinearMetrics = true, Hinting = SKFontHinting.None };
                    }

                    own = other.GetGlyphWidths([glyph])[0];
                }

                glyphs.Add((used, glyph, x, said.Length));
                said.Append(Rune.IsValid(sign) ? new Rune(sign).ToString() : "\uFFFD");
            }

            own *= look.Stretch;
            natural += own;
            x += steps is null ? own : step;
        }

        other?.Dispose();
        Width = x;

        // The font that is here may be wider than the one the drawing was made with.
        var stretch = look.Stretch;
        if (fit && steps is not null && x > 0 && natural > x * 1.04f && glyphs.Count > 1)
        {
            stretch *= Math.Max(0.4f, x / natural);
        }

        Group(glyphs, said.ToString(), stretch);
    }

    /// <summary>Letters given by their number in the font.</summary>
    /// <param name="places">Where each one stands, measured from the start.</param>
    public Letters(ushort[] glyphs, SKPoint[] places, float width, LetterLook look)
    {
        _look = look;
        Width = width;
        var face = FontBook.Find(look.Font, look.Bold, look.Italic);
        var known = Backwards.GetOrAdd(face, Turn);
        var same = string.Equals(face.FamilyName, look.Font, StringComparison.OrdinalIgnoreCase);
        var said = new StringBuilder();
        var clusters = new uint[glyphs.Length];
        var used = new ushort[glyphs.Length];
        var bytes = 0u;
        for (var i = 0; i < glyphs.Length; i++)
        {
            // Without the font itself its numbers mean nothing here, but nearly all have the Latin letters in the same order.
            var letter = same ? known.GetValueOrDefault(glyphs[i], '\uFFFD') : glyphs[i] is >= 3 and < 98 ? (char)(glyphs[i] + 29) : '\uFFFD';
            used[i] = same ? glyphs[i] : Number(face, letter);
            clusters[i] = bytes;
            said.Append(letter);
            bytes += (uint)Encoding.UTF8.GetByteCount([letter]);
        }

        _runs.Add((new GlyphRun(face, look.Size, used, places, said.ToString(), clusters, look.Color, look.Stretch, look.Bold && face.FontWeight < 600, look.Italic && !face.IsItalic), 0));
    }

    public float Width { get; }

    /// <summary>How far letters reach above and below the line at a size of one point.</summary>
    public static (float Up, float Down) Reach(SKTypeface face) => Heights.GetOrAdd(face, f =>
    {
        using var font = new SKFont(f, 1000) { LinearMetrics = true, Hinting = SKFontHinting.None };
        return (-font.Metrics.Ascent / 1000, font.Metrics.Descent / 1000);
    });

    /// <param name="y">Where the letters stand on.</param>
    public void Draw(DrawnPage page, float x, float y)
    {
        if (_line is not null)
        {
            if (Math.Abs(_squeeze - 1) > 0.001f)
            {
                page.Save(new SKMatrix(_squeeze, 0, x, 0, 1, 0, 0, 0, 1));
                _line.Draw(page, -_line.Left, y - _line.Baseline);
                page.Restore();
            }
            else
            {
                _line.Draw(page, x - _line.Left, y - _line.Baseline);
            }
        }

        foreach (var (run, at) in _runs)
        {
            page.Add(run, x + at, y);
        }

        var thick = Math.Max(0.3f, _look.Size / (_look.Bold ? 12 : 18));
        if (_look.Underline)
        {
            page.Line(x, y + (_look.Size * 0.12f), x + Width, y + (_look.Size * 0.12f), thick, _look.Color);
        }

        if (_look.Strike)
        {
            page.Line(x, y - (_look.Size * 0.26f), x + Width, y - (_look.Size * 0.26f), thick, _look.Color);
        }
    }

    private void Group(List<(SKTypeface Face, ushort Glyph, float X, int Text)> glyphs, string said, float stretch)
    {
        for (var from = 0; from < glyphs.Count;)
        {
            var to = from + 1;
            while (to < glyphs.Count && ReferenceEquals(glyphs[to].Face, glyphs[from].Face))
            {
                to++;
            }

            var face = glyphs[from].Face;
            var start = glyphs[from].X;
            var first = glyphs[from].Text;
            var text = said[first..(to < glyphs.Count ? glyphs[to].Text : said.Length)];
            var clusters = new uint[to - from];
            for (var i = from + 1; i < to; i++)
            {
                clusters[i - from] = clusters[i - from - 1] + (uint)Encoding.UTF8.GetByteCount(said.AsSpan(glyphs[i - 1].Text, glyphs[i].Text - glyphs[i - 1].Text));
            }

            var part = glyphs.GetRange(from, to - from);
            _runs.Add((new GlyphRun(face, _look.Size, [.. part.Select(g => g.Glyph)], [.. part.Select(g => new SKPoint(g.X - start, 0))], text, clusters, _look.Color, stretch, _look.Bold && face.FontWeight < 600, _look.Italic && !face.IsItalic), start));
            from = to;
        }
    }

    private static Dictionary<ushort, char> Turn(SKTypeface face)
    {
        var known = new Dictionary<ushort, char>();
        var letters = Enumerable.Range(0x20, 0xD7E0).Concat(Enumerable.Range(0xF000, 0xFFE)).Select(c => (char)c).ToArray();
        using var font = new SKFont(face);
        var glyphs = font.GetGlyphs(new string(letters));
        for (var i = 0; i < letters.Length && i < glyphs.Length; i++)
        {
            if (glyphs[i] != 0)
            {
                known.TryAdd(glyphs[i], letters[i]);
            }
        }

        return known;
    }

    private static ushort Number(SKTypeface face, int letter)
    {
        using var font = new SKFont(face);
        return font.GetGlyph(letter);
    }

    private static bool NeedsShaping(string text)
    {
        foreach (var c in text)
        {
            if (c is (>= '\u0300' and <= '\u036F') or (>= '\u0590' and <= '\u109F') or (>= '\u1100' and <= '\u11FF') or (>= '\u1780' and <= '\u18AF') or (>= '\u202A' and <= '\u202E') or (>= '\uFB1D' and <= '\uFDFF') or (>= '\uFE70' and <= '\uFEFE'))
            {
                return true;
            }
        }

        return false;
    }
}
