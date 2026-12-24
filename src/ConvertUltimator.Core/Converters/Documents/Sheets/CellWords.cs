using System.Collections.Concurrent;
using ConvertUltimator.Core.Converters.Documents.Layout;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Sheets;

/// <summary>A line of words in a cell, measured.</summary>
/// <param name="Up">From the line the letters stand on to the top.</param>
/// <param name="Draw">Gets the left end, the line the letters stand on and how much narrower the letters have to be.</param>
internal sealed record WordLine(float Width, float Up, float Down, float Height, Action<DrawnPage, float, float, float> Draw);

/// <summary>Measures and draws the words of cells. Most cells hold a few plain letters, which don't need all that a paragraph can do, so those take a much shorter way.</summary>
internal static class CellWords
{
    private const int MostTable = 0x500;
    private static readonly ConcurrentDictionary<SKTypeface, FaceTable> Tables = new();
    private static readonly ConcurrentDictionary<(string Font, float Size, bool Bold, bool Italic), float> Heights = new();

    /// <summary>The height of a line, as Excel gives it to a row.</summary>
    public static float LineHeight(Look look) => Heights.GetOrAdd((look.Font, look.Size, look.Bold, look.Italic), _ => CellUnits.LineHeight(look));

    /// <summary>How wide the words are on one line.</summary>
    public static float Width(string text, Look look)
    {
        if (Quick(look) is { } face && face.Width(text) is >= 0 and var wide)
        {
            return wide * look.Size;
        }

        return new SetText([new TextPiece(OneLine(text), look)], Setting.Default with { Wrap = false }).Next(0, float.MaxValue / 4).Width;
    }

    /// <param name="width">Where lines have to end, or null for one line.</param>
    /// <param name="room">More than 1 lets lines be that much longer, for letters that will be drawn narrower.</param>
    public static List<WordLine> Lines(string text, Look look, float? width, bool justify = false, float room = 1)
    {
        if (width is null)
        {
            text = OneLine(text);
        }

        if (!justify && Quick(look) is { } face && face.Width(text) >= 0)
        {
            return width is { } most ? Wrapped(text, look, face, most * room) : [Line(text, look, face)];
        }

        return Lines([new TextPiece(text, look)], look, width, justify, room);
    }

    public static List<WordLine> Lines(IReadOnlyList<Piece> pieces, Look look, float? width, bool justify = false, float room = 1)
    {
        var all = string.Concat(pieces.OfType<TextPiece>().Select(p => p.Text));
        var setting = new Setting { Wrap = width is not null, Side = justify ? Side.Justify : Side.Left, RightToLeft = IsRightToLeft(all) };
        if (justify && setting.RightToLeft)
        {
            setting = setting with { Side = Side.Justify };
        }

        var wide = (width ?? 100_000) * room;
        return [.. new SetText(pieces, setting, look).Lines(wide).Take(2000).Select(line => new WordLine(line.Width, line.Baseline, line.Height - line.Baseline, line.Height, (page, x, y, narrow) =>
        {
            if (narrow != 1)
            {
                page.Save(new SKMatrix(narrow, 0, x, 0, 1, 0, 0, 0, 1));
                line.Draw(page, -line.Left, y - line.Baseline);
                page.Restore();
                return;
            }

            line.Draw(page, x - line.Left, y - line.Baseline);
        }))];
    }

    /// <summary>The first letter with a direction decides.</summary>
    public static bool IsRightToLeft(string text)
    {
        foreach (var c in text)
        {
            if (c is (>= '\u0590' and <= '\u08FF') or (>= '\uFB1D' and <= '\uFDFF') or (>= '\uFE70' and <= '\uFEFC'))
            {
                return true;
            }

            if (char.IsLetter(c))
            {
                return false;
            }
        }

        return false;
    }

    private static string OneLine(string text) => text.AsSpan().IndexOfAny('\n', '\r') < 0 ? text : text.Replace("\r", string.Empty, StringComparison.Ordinal).Replace("\n", string.Empty, StringComparison.Ordinal);

    private static FaceTable? Quick(Look look) => look is { Script: Script.None, Case: Case.AsIs, Rise: 0, Spacing: 0, Stretch: 1, Back: null, Link: null }
        ? Tables.GetOrAdd(FontBook.Find(look.Font, look.Bold, look.Italic), f => new FaceTable(f)) : null;

    private static WordLine Line(string text, Look look, FaceTable face)
    {
        var width = Math.Max(0, face.Width(text)) * look.Size;
        return new WordLine(width, face.Up * look.Size, face.Down * look.Size, (face.Up + face.Down) * look.Size, (page, x, y, narrow) =>
        {
            page.Add(face.Run(text, look, narrow), x, y);
            var thick = Math.Max(0.4f, look.Size / (look.Bold ? 12 : 18));
            if (look.Underline && width > 0)
            {
                page.Line(x, y + (look.Size * 0.12f), x + (width * narrow), y + (look.Size * 0.12f), thick, look.Color);
            }

            if (look.Strike && width > 0)
            {
                page.Line(x, y - (look.Size * 0.26f), x + (width * narrow), y - (look.Size * 0.26f), thick, look.Color);
            }
        });
    }

    private static List<WordLine> Wrapped(string text, Look look, FaceTable face, float width)
    {
        var lines = new List<WordLine>();
        var most = Math.Max(0.01f, width / look.Size) + 0.002f;
        var from = 0;
        while (from <= text.Length && lines.Count < 2000)
        {
            var (at, wide, cut, next) = (from, 0f, -1, -1);
            while (at < text.Length && text[at] != '\n')
            {
                var c = text[at];
                var letter = face.Wide(c);
                if (c == ' ')
                {
                    // Spaces at the end of a line may stick out.
                    (cut, next) = (at, at + 1);
                }
                else if (wide + letter > most && at > from)
                {
                    break;
                }

                wide += letter;
                at++;
                if (c == '-' && at < text.Length && at - 1 > from && char.IsLetterOrDigit(text[at]) && char.IsLetterOrDigit(text[at - 2]))
                {
                    (cut, next) = (at, at);
                }
            }

            if (at >= text.Length)
            {
                lines.Add(Line(text[from..], look, face));
                break;
            }

            if (text[at] == '\n')
            {
                lines.Add(Line(text[from..at], look, face));
                from = at + 1;
                continue;
            }

            var end = cut > from ? cut : at;
            lines.Add(Line(text[from..end].TrimEnd(' '), look, face));
            from = cut > from ? next : at;
        }

        return lines;
    }

    /// <summary>The letters of a font that need no shaping, with their widths for size 1.</summary>
    private sealed class FaceTable
    {
        private readonly SKTypeface _face;
        private readonly ushort[] _glyphs = new ushort[MostTable + 0x100];
        private readonly float[] _widths = new float[MostTable + 0x100];

        public FaceTable(SKTypeface face)
        {
            _face = face;
            using var font = new SKFont(face, 1000) { LinearMetrics = true, Hinting = SKFontHinting.None };
            for (var i = 0; i < _glyphs.Length; i++)
            {
                var c = i < MostTable ? i : i - MostTable + 0x2000;
                if (c < ' ' || c is (>= 0x7F and < 0xA0) or 0xAD or (>= 0x300 and < 0x370) or (>= 0x483 and < 0x48A) or (>= 0x200B and < 0x2010) or (>= 0x2028 and < 0x2030) or (>= 0x2060 and < 0x2070))
                {
                    continue;
                }

                _glyphs[i] = font.GetGlyph(c == 0x2007 ? '0' : c);
            }

            var widths = font.GetGlyphWidths(_glyphs);
            for (var i = 0; i < widths.Length; i++)
            {
                _widths[i] = widths[i] / 1000;
            }

            // A gap as wide as a digit, but empty.
            _glyphs[MostTable + 7] = font.GetGlyph(' ');
            var m = font.Metrics;
            (Up, Down) = (-m.Ascent / 1000, (m.Descent + Math.Max(0, m.Leading)) / 1000);
        }

        public float Up { get; }

        public float Down { get; }

        public float Wide(char c) => _widths[Place(c)];

        /// <returns>-1 when a letter needs more care.</returns>
        public float Width(string text)
        {
            var wide = 0f;
            foreach (var c in text)
            {
                if (c == '\n')
                {
                    continue;
                }

                var at = Place(c);
                if (at < 0 || _glyphs[at] == 0)
                {
                    return -1;
                }

                wide += _widths[at];
            }

            return wide;
        }

        public GlyphRun Run(string text, Look look, float narrow)
        {
            var glyphs = new ushort[text.Length];
            var places = new SKPoint[text.Length];
            var clusters = new uint[text.Length];
            var (x, bytes) = (0f, 0u);
            for (var i = 0; i < text.Length; i++)
            {
                var at = Place(text[i]);
                glyphs[i] = _glyphs[at];
                places[i] = new SKPoint(x * look.Size * narrow, 0);
                clusters[i] = bytes;
                x += _widths[at];
                bytes += text[i] < 0x80 ? 1u : text[i] < 0x800 ? 2u : 3u;
            }

            return new GlyphRun(_face, look.Size, glyphs, places, text, clusters, look.Color, narrow, look.Bold && _face.FontWeight < 600, look.Italic && !_face.IsItalic);
        }

        private static int Place(char c) => c < MostTable ? c : c is >= '\u2000' and < '\u2100' ? c - 0x2000 + MostTable : -1;
    }
}
