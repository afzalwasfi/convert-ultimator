using System.Globalization;
using System.Text;
using UglyToad.PdfPig;
using UglyToad.PdfPig.AcroForms.Fields;
using UglyToad.PdfPig.Actions;
using UglyToad.PdfPig.Annotations;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Exceptions;
using UglyToad.PdfPig.Graphics.Colors;
using UglyToad.PdfPig.Tokens;

namespace ConvertUltimator.Core.Converters.Documents.Pdf;

/// <summary>A character, or a few that are printed as one, where it stands on the page.</summary>
internal sealed class Glyph(string text, double left, double right, double baseline, double size, TextStyle style)
{
    public string Text { get; set; } = text;

    public double Left { get; } = left;

    public double Right { get; } = right;

    /// <summary>Distance of the line it stands on from the top of the page.</summary>
    public double Baseline { get; } = baseline;

    public double Size { get; } = size;

    public TextStyle Style { get; set; } = style;

    public double Center => (Left + Right) / 2;

    public bool IsSpace { get; } = string.IsNullOrWhiteSpace(text);

    /// <summary>The part of the line height that nearly every letter fills.</summary>
    public Box Box => new(Left, Baseline - (0.75 * Size), Right, Baseline + (0.2 * Size));
}

/// <summary>A straight horizontal or vertical line.</summary>
/// <param name="At">Its y when it is horizontal, its x when it is vertical.</param>
internal readonly record struct Rule(double At, double From, double To)
{
    public double Length => To - From;
}

internal sealed record RawImage(Box Box, byte[]? Data, string Kind, int Dpi);

/// <summary>What is printed on a page, before anything is known about its meaning.</summary>
internal sealed class RawPage
{
    public int Number { get; init; }

    public double Width { get; set; }

    public double Height { get; set; }

    /// <summary>Clockwise degrees the page was turned to make its text upright.</summary>
    public int Turn { get; set; }

    public List<Glyph> Glyphs { get; set; } = [];

    /// <summary>Lines of text that stand at another angle than the rest.</summary>
    public List<(string Text, double Size, TextStyle Style)> Turned { get; } = [];

    public List<Rule> Horizontal { get; } = [];

    public List<Rule> Vertical { get; } = [];

    public List<(Box Box, int Color)> Fills { get; } = [];

    /// <summary>Curves, slanted lines and shapes, which only make sense as a picture.</summary>
    public List<Box> Shapes { get; } = [];

    public List<RawImage> Images { get; } = [];

    /// <summary>There is no usable text, so the page can only be shown as a picture.</summary>
    public bool Scanned { get; set; }

    /// <summary>The text was added invisibly over a scan.</summary>
    public bool Recognised { get; set; }
}

/// <summary>Reads pages with PdfPig.</summary>
internal sealed class PdfSource
{
    public const int MaxPages = 5000;
    public const string PasswordNeeded = "This PDF needs a password to open. Save a copy without the password and try again.";
    public const string Damaged = "This PDF is damaged and can't be read.";

    private const int MaxLetters = 150_000;
    private const int MaxPathParts = 40_000;
    private const long MaxImagePixels = 100_000_000;
    private const long MaxExactPixels = 6_000_000;

    private static readonly Dictionary<string, char> Accents = new(StringComparer.Ordinal)
    {
        ["´"] = '\u0301', ["`"] = '\u0300', ["¨"] = '\u0308', ["ˆ"] = '\u0302', ["˜"] = '\u0303', ["¸"] = '\u0327', ["ˇ"] = '\u030C', ["¯"] = '\u0304', ["˚"] = '\u030A',
    };

    public required byte[] Bytes { get; init; }

    public int Pages { get; private init; }

    public string? Title { get; private init; }

    public string? Author { get; private init; }

    private Dictionary<int, List<AcroFieldBase>> Fields { get; init; } = [];

    /// <summary>Whether a page has parts of a form to fill in.</summary>
    public bool HasFields(int page) => Fields.ContainsKey(page);

    public static async Task<PdfSource> OpenAsync(string path, CancellationToken ct)
    {
        var bytes = await Task.Run(() => ReadFile(path), ct).ConfigureAwait(false);
        return Guard(() =>
        {
            using var document = Open(bytes);
            var pages = document.NumberOfPages;
            CheckPages(pages);
            return new PdfSource { Bytes = bytes, Pages = pages, Title = Clean(document.Information?.Title), Author = Clean(document.Information?.Author), Fields = ReadFields(document) };
        });
    }

    public static byte[] ReadFile(string path) =>
        new FileInfo(path).Length > int.MaxValue - 1024 ? throw new ConversionException("This PDF is larger than 2 GB, which is too big to convert.") : File.ReadAllBytes(path);

    public static void CheckPages(int pages)
    {
        if (pages == 0)
        {
            throw new ConversionException("This PDF has no pages.");
        }

        if (pages > MaxPages)
        {
            throw new ConversionException($"This PDF has more than {MaxPages} pages. Split it and convert the parts.");
        }
    }

    /// <summary>Opening the same bytes again is cheap, and a PdfPig document may only be used by one thread at a time.</summary>
    public static PdfDocument Open(byte[] bytes) => PdfDocument.Open(bytes, new ParsingOptions { UseLenientParsing = true, SkipMissingFonts = true });

    /// <summary>Turns the reader's own errors into sentences for the user.</summary>
    public static T Guard<T>(Func<T> read)
    {
        try
        {
            return read();
        }
        catch (PdfDocumentEncryptedException ex)
        {
            throw new ConversionException(PasswordNeeded, ex);
        }
        catch (Exception ex) when (ex is not (ConversionException or OperationCanceledException or IOException or OutOfMemoryException))
        {
            throw new ConversionException(Damaged, ex);
        }
    }

    /// <summary>Reads every page, several at a time.</summary>
    /// <param name="images">False when only text is wanted.</param>
    public async Task<RawPage[]> ReadAsync(bool images, IAppLog log, IProgress<double> progress, CancellationToken ct)
    {
        var result = new RawPage[Pages];
        int next = -1, done = 0;
        var workers = Math.Clamp(Math.Min(Pages / 4, Environment.ProcessorCount - 1), 1, 6);

        // A page can't be interrupted while it is read, so waiting stops at once and the thread ends after its page.
        await Task.WhenAll(Enumerable.Range(0, workers).Select(_ => Task.Factory.StartNew(() =>
        {
            using var document = Guard(() => Open(Bytes));
            for (var i = Interlocked.Increment(ref next); i < Pages; i = Interlocked.Increment(ref next))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    result[i] = ReadPage(document, i + 1, images, ct);
                }
                catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
                {
                    // One bad page doesn't spoil the rest: it is shown as a picture if it can still be drawn.
                    log.Warn($"Page {i + 1}: {ex.GetType().Name} {ex.Message}");
                    result[i] = new RawPage { Number = i + 1, Width = 595, Height = 842, Scanned = true };
                }

                progress.Report((double)Interlocked.Increment(ref done) / Pages);
            }
        }, ct, TaskCreationOptions.LongRunning, TaskScheduler.Default))).WaitAsync(ct).ConfigureAwait(false);
        return result;
    }

    private RawPage ReadPage(PdfDocument document, int number, bool images, CancellationToken ct)
    {
        var page = document.GetPage(number);
        var raw = new RawPage { Number = number, Width = page.Width, Height = page.Height };
        var letters = page.Letters;
        var pictures = page.GetImages().Take(2000).ToList();
        if (letters.Count > MaxLetters)
        {
            raw.Scanned = true;
            return raw;
        }

        var invisible = letters.Count(IsInvisible);
        var keepInvisible = invisible * 2 > letters.Count;
        raw.Turn = FindTurn(letters);
        var map = new Mapper(page.Width, page.Height, raw.Turn);
        (raw.Width, raw.Height) = (map.Width, map.Height);

        ReadLetters(raw, letters, map, keepInvisible);
        AddFields(raw, map);

        var unknown = raw.Glyphs.Count(g => g.Text is "\uFFFD");
        var solid = raw.Glyphs.Count(g => !g.IsSpace);
        if (unknown * 3 > solid || solid == 0)
        {
            raw.Glyphs.Clear();
            raw.Scanned = pictures.Count > 0 || unknown > 0 || page.Paths.Any(p => p.IsFilled || p.IsStroked);
            return raw;
        }

        raw.Recognised = keepInvisible && invisible > 0;
        ct.ThrowIfCancellationRequested();
        ReadPaths(raw, page, map);
        ReadLinks(raw, page, map);
        if (images)
        {
            foreach (var image in pictures)
            {
                ct.ThrowIfCancellationRequested();
                if (ReadImage(image, map, raw) is { } found)
                {
                    raw.Images.Add(found);
                }
            }
        }

        return raw;
    }

    private static bool IsInvisible(Letter letter) => letter.RenderingMode is TextRenderingMode.Neither or TextRenderingMode.NeitherClip;

    /// <summary>A sideways table on an upright page is read as if the paper were turned.</summary>
    private static int FindTurn(IReadOnlyList<Letter> letters)
    {
        int up = 0, down = 0, over = 0;
        foreach (var letter in letters)
        {
            switch (letter.TextOrientation)
            {
                case TextOrientation.Horizontal or TextOrientation.Other:
                    break;
                case TextOrientation.Rotate180:
                    over++;
                    break;
                default:
                    if (letter.EndBaseLine.Y >= letter.StartBaseLine.Y)
                    {
                        up++;
                    }
                    else
                    {
                        down++;
                    }

                    break;
            }
        }

        var most = letters.Count * 0.8;
        return up > most ? 90 : down > most ? 270 : over > most ? 180 : 0;
    }

    private static void ReadLetters(RawPage raw, IReadOnlyList<Letter> letters, Mapper map, bool keepInvisible)
    {
        var glyphs = new List<Glyph>(letters.Count);
        var seen = new Dictionary<long, Glyph>(letters.Count);
        var styles = new Dictionary<(string, double, bool, int?), TextStyle>();
        var turned = new StringBuilder();
        (double Size, TextStyle Style, int Sequence) turnedLast = (0, new TextStyle("Arial", 10), 0);
        Glyph? accent = null;
        var marks = new List<(int Index, Glyph Mark)>();

        void EndTurned()
        {
            if (turned.ToString().Trim() is { Length: > 0 } text)
            {
                raw.Turned.Add((text, turnedLast.Size, turnedLast.Style));
            }

            turned.Clear();
        }

        foreach (var letter in letters)
        {
            if (IsInvisible(letter) != keepInvisible && IsInvisible(letter))
            {
                continue;
            }

            var text = TextOrder.Normalise(letter.Value);
            if (text.Length == 0)
            {
                continue;
            }

            var (x0, y0) = map.Point(letter.StartBaseLine);
            var (x1, y1) = map.Point(letter.EndBaseLine);
            var size = letter.PointSize is > 0.5 and < 2000 ? letter.PointSize : Math.Max(letter.BoundingBox.Height, 1);
            var color = ColorOf(letter.Color);
            var fake = letter.RenderingMode is TextRenderingMode.FillThenStroke or TextRenderingMode.FillThenStrokeClip;
            var key = (letter.FontName ?? string.Empty, Math.Round(size * 2) / 2, fake, color);
            if (!styles.TryGetValue(key, out var style))
            {
                var (font, bold, italic) = FontNames.Parse(key.Item1);
                bold |= fake || letter.FontDetails is { IsBold: true } or { Weight: >= 600 };
                styles[key] = style = new TextStyle(font, key.Item2, bold, italic || letter.FontDetails is { IsItalic: true }, color);
            }

            if (Math.Abs(y1 - y0) > 0.1 * Math.Abs(x1 - x0) + 0.01 || x1 < x0 - 0.01)
            {
                if (turned.Length > 0 && turnedLast.Sequence != letter.TextSequence)
                {
                    EndTurned();
                }

                turned.Append(text);
                turnedLast = (size, style, letter.TextSequence);
                continue;
            }

            var glyph = new Glyph(text, x0, x1, y0, size, style);
            if (glyph.Center < -2 || glyph.Center > raw.Width + 2 || y0 < -2 || y0 > raw.Height + size)
            {
                continue;
            }

            if (IsRepeat(seen, glyph))
            {
                continue;
            }

            if (IsMark(text))
            {
                marks.Add((glyphs.Count, glyph));
                continue;
            }

            // Some old fonts print an accent and then the letter over it.
            if (accent is not null)
            {
                if (char.IsLetter(text[0]) && glyph.Left <= accent.Center && accent.Center <= glyph.Right && Math.Abs(accent.Baseline - glyph.Baseline) < 0.5 * size && glyphs.Count > 0 && glyphs[^1] == accent)
                {
                    glyphs.RemoveAt(glyphs.Count - 1);
                    glyph.Text = (text[0] + Accents[accent.Text].ToString() + text[1..]).Normalize(NormalizationForm.FormC);
                }

                accent = null;
            }

            if (Accents.ContainsKey(text))
            {
                accent = glyph;
            }

            glyphs.Add(glyph);
        }

        EndTurned();
        foreach (var (index, mark) in marks)
        {
            var before = index > 0 ? glyphs[index - 1] : null;
            var after = index < glyphs.Count ? glyphs[index] : null;
            double Away(Glyph? g) => g is null || g.IsSpace || Math.Abs(g.Baseline - mark.Baseline) > g.Size ? double.MaxValue : Math.Max(0, Math.Max(g.Left - mark.Center, mark.Center - g.Right)) + (0.01 * Math.Abs(g.Center - mark.Center));
            var host = Away(before) <= Away(after) ? before : after;
            if (host is not null && Away(host) < host.Size)
            {
                host.Text = (host.Text + mark.Text).Normalize(NormalizationForm.FormC);
            }
        }

        raw.Glyphs = glyphs;
    }

    private static bool IsMark(string text)
    {
        foreach (var c in text)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) is not (UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Printing twice, slightly apart, is an old way to make text bold.</summary>
    private static bool IsRepeat(Dictionary<long, Glyph> seen, Glyph glyph)
    {
        if (glyph.IsSpace)
        {
            return false;
        }

        long Key(int dx) => ((long)Math.Round(glyph.Baseline) << 32) + (long)Math.Round(glyph.Left) + dx;
        for (var dx = -1; dx <= 1; dx++)
        {
            if (seen.TryGetValue(Key(dx), out var other) && other.Text == glyph.Text && Math.Abs(other.Left - glyph.Left) < 0.12 * glyph.Size && Math.Abs(other.Baseline - glyph.Baseline) < 0.12 * glyph.Size && Math.Abs(other.Size - glyph.Size) < 0.5)
            {
                if (Math.Abs(other.Left - glyph.Left) > 0.05 && !other.Style.Bold)
                {
                    other.Style = other.Style with { Bold = true };
                }

                return true;
            }
        }

        seen[Key(0)] = glyph;
        return false;
    }

    private static int? ColorOf(IColor? color)
    {
        if (color is null)
        {
            return null;
        }

        try
        {
            var (r, g, b) = color.ToRGBValues();
            static int Byte(double v) => (int)Math.Round(Math.Clamp(double.IsFinite(v) ? v : 0, 0, 1) * 255);
            var (red, green, blue) = (Byte(r), Byte(g), Byte(b));
            return red < 24 && green < 24 && blue < 24 ? null : (red << 16) | (green << 8) | blue;
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or NotImplementedException or ArgumentException)
        {
            // Patterns have no single colour.
            return null;
        }
    }

    public static bool IsNearWhite(int? color) => color is { } c && ((c >> 16) & 255) > 245 && ((c >> 8) & 255) > 245 && (c & 255) > 245;

    private static void ReadPaths(RawPage raw, Page page, Mapper map)
    {
        var parts = 0;
        foreach (var path in page.Paths)
        {
            if (!path.IsFilled && !path.IsStroked)
            {
                continue;
            }

            var color = ColorOf(path.IsFilled ? path.FillColor : path.StrokeColor);
            foreach (var sub in path)
            {
                parts += sub.Commands.Count;
                if (parts > MaxPathParts)
                {
                    // A map or a technical drawing: one shape over the page is enough to know.
                    return;
                }

                if (sub.GetBoundingRectangle() is not { } bounds)
                {
                    continue;
                }

                var box = map.Rect(bounds);
                if (box.Right < 0 || box.Bottom < 0 || box.Left > raw.Width || box.Top > raw.Height)
                {
                    continue;
                }

                var white = IsNearWhite(color);
                var straight = IsStraight(sub);
                if (straight && Math.Min(box.Width, box.Height) <= 3.2 && Math.Max(box.Width, box.Height) > 1)
                {
                    if (!white)
                    {
                        AddRule(raw, box);
                    }
                }
                else if (!straight)
                {
                    if (!white)
                    {
                        raw.Shapes.Add(box);
                    }
                }
                else
                {
                    if (path.IsFilled && !white)
                    {
                        raw.Fills.Add((box, color ?? 0));
                    }

                    if (path.IsStroked && !IsNearWhite(ColorOf(path.StrokeColor)))
                    {
                        AddEdges(raw, sub, map);
                    }
                }
            }
        }
    }

    private static void AddRule(RawPage raw, Box box)
    {
        if (box.Width >= box.Height)
        {
            raw.Horizontal.Add(new Rule(box.CenterY, box.Left, box.Right));
        }
        else
        {
            raw.Vertical.Add(new Rule(box.CenterX, box.Top, box.Bottom));
        }
    }

    private static void AddEdges(RawPage raw, PdfSubpath sub, Mapper map)
    {
        PdfPoint? start = null, last = null;
        void Edge(PdfPoint from, PdfPoint to)
        {
            var (x0, y0) = map.Point(from);
            var (x1, y1) = map.Point(to);
            AddRule(raw, new Box(Math.Min(x0, x1), Math.Min(y0, y1), Math.Max(x0, x1), Math.Max(y0, y1)));
        }

        foreach (var command in sub.Commands)
        {
            switch (command)
            {
                case PdfSubpath.Move move:
                    start = last = move.Location;
                    break;
                case PdfSubpath.Line line:
                    Edge(line.From, line.To);
                    start ??= line.From;
                    last = line.To;
                    break;
                case PdfSubpath.Close when start is { } first && last is { } end && first != end:
                    Edge(end, first);
                    break;
            }
        }
    }

    /// <summary>Made only of horizontal and vertical lines.</summary>
    private static bool IsStraight(PdfSubpath sub)
    {
        foreach (var command in sub.Commands)
        {
            if (command is PdfSubpath.Line line)
            {
                if (Math.Abs(line.From.X - line.To.X) > 0.6 && Math.Abs(line.From.Y - line.To.Y) > 0.6)
                {
                    return false;
                }
            }
            else if (command is PdfSubpath.CubicBezierCurve or PdfSubpath.QuadraticBezierCurve)
            {
                return false;
            }
        }

        return true;
    }

    private static void ReadLinks(RawPage raw, Page page, Mapper map)
    {
        var links = new List<(Box Box, string Address)>();
        foreach (var note in page.GetAnnotations().Take(5000))
        {
            if (note.Type == AnnotationType.Link && note.Action is UriAction { Uri: { Length: > 0 and < 2000 } address } && SafeLink(address) is { } safe)
            {
                links.Add((map.Rect(note.Rectangle), safe));
            }
        }

        if (links.Count == 0)
        {
            return;
        }

        var made = new Dictionary<(TextStyle, string), TextStyle>();
        foreach (var glyph in raw.Glyphs)
        {
            foreach (var (box, address) in links)
            {
                if (box.Contains(glyph.Center, glyph.Baseline - (0.3 * glyph.Size)))
                {
                    var key = (glyph.Style, address);
                    if (!made.TryGetValue(key, out var style))
                    {
                        made[key] = style = glyph.Style with { Link = address };
                    }

                    glyph.Style = style;
                    break;
                }
            }
        }
    }

    /// <summary>Only addresses that open a page or a mail; a PDF can also hold ones that run programs.</summary>
    public static string? SafeLink(string address) =>
        Uri.TryCreate(address.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "mailto" ? uri!.AbsoluteUri : null;

    private static RawImage? ReadImage(IPdfImage image, Mapper map, RawPage raw)
    {
        var box = map.Rect(image.BoundingBox);
        if (box.Width < 4 || box.Height < 4 || box.Right < 1 || box.Bottom < 1 || box.Left > raw.Width - 1 || box.Top > raw.Height - 1)
        {
            return null;
        }

        var pixels = (long)image.WidthInSamples * image.HeightInSamples;
        var dpi = (int)Math.Clamp(image.WidthInSamples / (box.Width / 72), 96, 300);
        if (pixels is <= 0 or > MaxImagePixels || map.Turn != 0 || !IsUpright(image.BoundingBox) || image.IsImageMask || image.MaskImage is not null || image.ImageDictionary.ContainsKey(NameToken.Create("SMask")) || image.ImageDictionary.ContainsKey(NameToken.Create("Mask")))
        {
            // Anything unusual is drawn by PDFium later, exactly as it looks on the page.
            return new RawImage(box, null, "png", dpi);
        }

        try
        {
            if (IsPlainJpeg(image))
            {
                return new RawImage(box, image.RawMemory.ToArray(), "jpg", dpi);
            }

            if (pixels <= MaxExactPixels && image.TryGetPng(out var png))
            {
                return new RawImage(box, png, "png", dpi);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Drawn instead.
        }

        return new RawImage(box, null, "png", dpi);
    }

    private static bool IsUpright(PdfRectangle r) => r.BottomRight.X > r.BottomLeft.X && r.TopLeft.Y > r.BottomLeft.Y && Math.Abs(r.BottomRight.Y - r.BottomLeft.Y) < 0.5 && Math.Abs(r.TopLeft.X - r.BottomLeft.X) < 0.5;

    private static bool IsPlainJpeg(IPdfImage image)
    {
        if (!image.ImageDictionary.TryGet(NameToken.Create("Filter"), out var filter) || image.ImageDictionary.ContainsKey(NameToken.Create("Decode")))
        {
            return false;
        }

        var name = filter is ArrayToken { Length: 1 } array ? array[0] as NameToken : filter as NameToken;
        return name?.Data == "DCTDecode" && JpegInfo.Read(image.RawMemory.Span) is { Components: 1 or 3 } info && (long)info.Width * info.Height <= MaxImagePixels;
    }

    private static Dictionary<int, List<AcroFieldBase>> ReadFields(PdfDocument document)
    {
        var fields = new Dictionary<int, List<AcroFieldBase>>();
        try
        {
            if (!document.TryGetForm(out var form))
            {
                return fields;
            }

            var left = new Stack<AcroFieldBase>(form.Fields.Reverse());
            for (var n = 0; left.Count > 0 && n < 20_000; n++)
            {
                var field = left.Pop();
                if (field is AcroNonTerminalField group)
                {
                    foreach (var child in group.Children.Reverse())
                    {
                        left.Push(child);
                    }
                }
                else if (field is { PageNumber: { } page, Bounds: not null })
                {
                    (fields.TryGetValue(page, out var list) ? list : fields[page] = []).Add(field);
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A broken form is no reason to give up on the text.
        }

        return fields;
    }

    /// <summary>What was filled in is not part of the page's own text.</summary>
    private void AddFields(RawPage raw, Mapper map)
    {
        if (!Fields.TryGetValue(raw.Number, out var fields) || map.Turn != 0)
        {
            return;
        }

        foreach (var field in fields)
        {
            var text = field switch
            {
                AcroTextField t => t.Value,
                AcroComboBoxField c => string.Join(", ", c.SelectedOptions),
                AcroListBoxField l => string.Join(", ", l.SelectedOptions),
                AcroCheckboxField b => b.IsChecked ? "\u2612" : "\u2610",
                _ => null,
            };
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            var box = map.Rect(field.Bounds!.Value);
            var lines = text.ReplaceLineEndings("\n").Split('\n');
            var size = Math.Clamp(box.Height / lines.Length * 0.65, 6, 11);
            var style = new TextStyle("Arial", Math.Round(size * 2) / 2);
            for (var i = 0; i < lines.Length; i++)
            {
                var step = Math.Min(size * 0.5, box.Width / Math.Max(1, lines[i].Length));
                var y = box.Top + (box.Height / lines.Length * (i + 0.72));
                for (var n = 0; n < lines[i].Length; n++)
                {
                    if (TextOrder.Normalise(lines[i][n].ToString()) is { Length: > 0 } one)
                    {
                        raw.Glyphs.Add(new Glyph(one, box.Left + 1 + (n * step), box.Left + 1 + ((n + 1) * step), y, size, style));
                    }
                }
            }
        }
    }

    private static string? Clean(string? text) => text is null ? null : TextOrder.Normalise(text).Trim() is { Length: > 0 and < 300 } clean ? clean : null;

    /// <summary>From PDF coordinates, which start at the bottom, to the turned page measured from the top.</summary>
    private sealed class Mapper(double width, double height, int turn)
    {
        public int Turn => turn;

        public double Width => turn is 90 or 270 ? height : width;

        public double Height => turn is 90 or 270 ? width : height;

        public (double X, double Y) Point(PdfPoint p) => turn switch
        {
            90 => (p.Y, p.X),
            180 => (width - p.X, p.Y),
            270 => (height - p.Y, width - p.X),
            _ => (p.X, height - p.Y),
        };

        public Box Rect(PdfRectangle r)
        {
            var (x0, y0) = Point(new PdfPoint(Math.Min(r.Left, r.Right), Math.Min(r.Bottom, r.Top)));
            var (x1, y1) = Point(new PdfPoint(Math.Max(r.Left, r.Right), Math.Max(r.Bottom, r.Top)));
            return new Box(Math.Min(x0, x1), Math.Min(y0, y1), Math.Max(x0, x1), Math.Max(y0, y1));
        }
    }
}

/// <summary>The size in a JPEG's header, read without decoding it.</summary>
internal readonly record struct JpegInfo(int Width, int Height, int Components)
{
    public static JpegInfo? Read(ReadOnlySpan<byte> data)
    {
        if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8)
        {
            return null;
        }

        var at = 2;
        while (at + 9 < data.Length)
        {
            if (data[at] != 0xFF)
            {
                return null;
            }

            var marker = data[at + 1];
            if (marker == 0xFF)
            {
                at++;
                continue;
            }

            if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
            {
                return new JpegInfo((data[at + 7] << 8) | data[at + 8], (data[at + 5] << 8) | data[at + 6], data[at + 9]);
            }

            at += 2 + ((data[at + 2] << 8) | data[at + 3]);
        }

        return null;
    }
}
