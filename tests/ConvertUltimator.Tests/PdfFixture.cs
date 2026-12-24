using System.Globalization;
using System.Text;
using ConvertUltimator.Core;
using ConvertUltimator.Core.Converters.Documents;
using ConvertUltimator.Core.Formats;
using SkiaSharp;

namespace ConvertUltimator.Tests;

/// <summary>Draws a PDF line by line, the way a word processor does. Skia writes it, the library inside Chrome.</summary>
internal sealed class PdfFixture : IDisposable
{
    public const float Left = 72;
    public const float Right = 523;

    private readonly MemoryStream _file = new();
    private readonly SKDocument _document;

    public PdfFixture(float width = 595, float height = 842, string? author = null)
    {
        _document = SKDocument.CreatePdf(_file, new SKDocumentPdfMetadata(300, 95) { Author = author ?? string.Empty, Title = author is null ? string.Empty : "A test" });
        NewPage(width, height);
    }

    public SKCanvas Canvas { get; private set; } = null!;

    /// <summary>Where the next line goes, from the top.</summary>
    public float Y { get; set; } = 72;

    /// <summary>Some build machines have few fonts.</summary>
    public static void NeedsFont(string family) => Assert.SkipUnless(SKFontManager.Default.FontFamilies.Contains(family), $"The font {family} is not on this machine.");

    public PdfFixture NewPage(float width = 595, float height = 842)
    {
        Canvas = _document.BeginPage(width, height);
        Y = 72;
        return this;
    }

    public static SKFont Font(float size = 11, bool bold = false, bool italic = false, string family = "Arial") =>
        new(SKTypeface.FromFamilyName(family, bold ? SKFontStyleWeight.Bold : SKFontStyleWeight.Normal, SKFontStyleWidth.Normal, italic ? SKFontStyleSlant.Italic : SKFontStyleSlant.Upright), size) { Subpixel = true, LinearMetrics = true };

    public static float Width(string text, SKFont font) => font.MeasureText(text);

    /// <summary>One line at a place, without moving on.</summary>
    public PdfFixture At(float x, float y, string text, SKFont? font = null, SKColor? color = null)
    {
        using var paint = new SKPaint { Color = color ?? SKColors.Black };
        Canvas.DrawText(text, x, y, SKTextAlign.Left, font ?? Font(), paint);
        return this;
    }

    public PdfFixture Line(float x0, float y0, float x1, float y1)
    {
        using var paint = new SKPaint { Color = SKColors.Black, StrokeWidth = 0.8f, IsStroke = true };
        Canvas.DrawLine(x0, y0, x1, y1, paint);
        return this;
    }

    public PdfFixture Picture(string path, float x, float y, float width, float height)
    {
        using var image = SKImage.FromEncodedData(OfficeSamples.Bytes(path));
        Canvas.DrawImage(image, new SKRect(x, y, x + width, y + height), SKSamplingOptions.Default);
        return this;
    }

    public PdfFixture Heading(string text, float size = 18)
    {
        Y += size;
        At(Left, Y, text, Font(size, bold: true));
        Y += 10;
        return this;
    }

    /// <param name="align">0 left, 1 centre, 2 right, 3 justified.</param>
    public PdfFixture Paragraph(string text, float left = Left, float right = Right, SKFont? font = null, int align = 0, float after = 8)
    {
        font ??= Font();
        var line = new List<string>();
        foreach (var word in text.Split(' '))
        {
            if (line.Count > 0 && Width(string.Join(' ', line) + " " + word, font) > right - left)
            {
                Put(line, false);
                line.Clear();
            }

            line.Add(word);
        }

        Put(line, true);
        Y += after;
        return this;

        void Put(List<string> words, bool last)
        {
            Y += font.Size * 1.2f;
            var whole = string.Join(' ', words);
            var free = right - left - Width(whole, font);
            if (align == 3 && !last && words.Count > 1)
            {
                var x = left;
                foreach (var word in words)
                {
                    At(x, Y, word, font);
                    x += Width(word + " ", font) + (free / (words.Count - 1));
                }

                return;
            }

            At(left + (align switch { 1 => free / 2, 2 => free, _ => 0 }), Y, whole, font);
        }
    }

    /// <summary>A table with lines around every cell.</summary>
    public PdfFixture Table(IReadOnlyList<string[]> rows, float[] widths, float left = Left, bool lines = true)
    {
        const float Height = 20;
        var top = Y;
        foreach (var row in rows)
        {
            var x = left;
            for (var c = 0; c < row.Length; c++)
            {
                At(x + 4, Y + 14, row[c], Font(10, bold: ReferenceEquals(row, rows[0])));
                x += widths[c];
            }

            Y += Height;
        }

        if (lines)
        {
            for (var r = 0; r <= rows.Count; r++)
            {
                Line(left, top + (r * Height), left + widths.Sum(), top + (r * Height));
            }

            for (var c = 0; c <= widths.Length; c++)
            {
                Line(left + widths.Take(c).Sum(), top, left + widths.Take(c).Sum(), Y);
            }
        }

        Y += 12;
        return this;
    }

    public string Save(string folder, string name = "test.pdf")
    {
        _document.Close();
        var path = Path.Combine(folder, name);
        File.WriteAllBytes(path, _file.ToArray());
        return path;
    }

    public void Dispose()
    {
        _document.Dispose();
        _file.Dispose();
    }

    // ---- Text to draw ----

    private static readonly string[] Words = "the garden was quiet when morning came and every window showed a different part of an old street where people walked slowly between small shops with bread flowers books or fresh fruit from farms near our river".Split(' ');

    /// <summary>Always the same words for the same number, all different from sentence to sentence.</summary>
    public static string Prose(int seed, int words = 60)
    {
        var random = new Random(seed);
        var result = new StringBuilder();
        for (var i = 0; i < words; i++)
        {
            var word = Words[random.Next(Words.Length)];
            var first = i % 12 == 0;
            result.Append(first && i > 0 ? ". " : i > 0 ? " " : string.Empty).Append(first ? char.ToUpper(word[0], CultureInfo.InvariantCulture) + word[1..] : word);
        }

        return result.Append('.').ToString();
    }

    /// <summary>A PDF written by hand, for things that Skia can't make.</summary>
    public static string Raw(string folder, string name, params string[] objects)
    {
        var text = new StringBuilder("%PDF-1.7\n");
        var places = new List<int>();
        for (var i = 0; i < objects.Length; i++)
        {
            places.Add(text.Length);
            text.Append(CultureInfo.InvariantCulture, $"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }

        var start = text.Length;
        text.Append(CultureInfo.InvariantCulture, $"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        places.ForEach(p => text.Append(CultureInfo.InvariantCulture, $"{p:D10} 00000 n \n"));
        text.Append(CultureInfo.InvariantCulture, $"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{start}\n%%EOF\n");
        var path = Path.Combine(folder, name);
        File.WriteAllText(path, text.ToString(), Encoding.Latin1);
        return path;
    }

    // ---- Converting ----

    public static async Task<(ConversionOutput Output, string Path)> ConvertAsync(string folder, IReadOnlyList<string> inputs, string to, ConvertOptions? options = null, CancellationToken ct = default, IProgress<double>? progress = null)
    {
        var work = Directory.CreateDirectory(Path.Combine(folder, "work-" + Guid.NewGuid().ToString("N"))).FullName;
        var output = Path.Combine(work, "result." + to);
        var request = new ConversionRequest(inputs, FileFormats.Get("pdf"), FileFormats.Get(to), output, Directory.CreateDirectory(Path.Combine(work, "w")).FullName, options ?? new ConvertOptions());
        var result = await new PdfConverter(NullAppLog.Instance).ConvertAsync(request, progress ?? new Progress<double>(), ct);
        Assert.All(result.Outputs, o => Assert.True(File.Exists(o), o));
        return (result, output);
    }
}
