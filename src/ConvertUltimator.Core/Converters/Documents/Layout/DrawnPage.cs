using System.Text;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Layout;

/// <summary>Letters of one font, already in place.</summary>
/// <param name="Places">From the start of the run.</param>
/// <param name="Text">What the letters say, so it can be found and copied in the PDF.</param>
/// <param name="Clusters">For each letter, where its text starts in the UTF-8 form of <paramref name="Text"/>.</param>
internal sealed record GlyphRun(SKTypeface Face, float Size, ushort[] Glyphs, SKPoint[] Places, string Text, uint[] Clusters, SKColor Color, float Stretch = 1, bool FakeBold = false, bool FakeItalic = false);

/// <summary>What is on a page, kept until the whole document is known, because only then it is known which letters its fonts must have.</summary>
internal sealed class DrawnPage(float width, float height)
{
    private readonly List<Action<SKCanvas, IReadOnlyDictionary<SKTypeface, SKTypeface>>> _ink = [];

    public float Width { get; } = width;

    public float Height { get; } = height;

    public Dictionary<SKTypeface, HashSet<ushort>> Used { get; } = [];

    public void Add(Action<SKCanvas> draw) => _ink.Add((canvas, _) => draw(canvas));

    public void Add(GlyphRun run, float x, float y)
    {
        if (!Used.TryGetValue(run.Face, out var used))
        {
            Used[run.Face] = used = [];
        }

        used.UnionWith(run.Glyphs);
        _ink.Add((canvas, faces) => Draw(canvas, run, faces.GetValueOrDefault(run.Face, run.Face), x, y));
    }

    public void Fill(SKRect area, SKColor color) => Add(canvas =>
    {
        using var paint = new SKPaint { Color = color, IsAntialias = true };
        canvas.DrawRect(area, paint);
    });

    /// <param name="dashes">Lengths of line and gap in points, or none for a full line.</param>
    public void Line(float x1, float y1, float x2, float y2, float thick, SKColor color, float[]? dashes = null) => Add(canvas =>
    {
        using var effect = dashes is null ? null : SKPathEffect.CreateDash(dashes, 0);
        using var paint = new SKPaint { Color = color, IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = thick, PathEffect = effect };
        canvas.DrawLine(x1, y1, x2, y2, paint);
    });

    public void Picture(SKImage image, SKRect area) => Add(canvas => canvas.DrawImage(image, area, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear)));

    /// <summary>Everything drawn until <see cref="Restore"/> is moved, turned or scaled.</summary>
    public void Save(SKMatrix matrix) => Add(canvas =>
    {
        canvas.Save();
        canvas.Concat(matrix);
    });

    /// <summary>Everything drawn until <see cref="Restore"/> stays inside this area.</summary>
    public void Clip(SKRect area) => Add(canvas =>
    {
        canvas.Save();
        canvas.ClipRect(area);
    });

    public void Restore() => Add(canvas => canvas.Restore());

    /// <param name="target">A web or mail address, or #name.</param>
    public void Link(SKRect area, string target)
    {
        if (target.StartsWith('#'))
        {
            Add(canvas => canvas.DrawLinkDestinationAnnotation(area, target[1..])?.Dispose());
        }
        else if (Uri.TryCreate(target, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "mailto" or "tel" or "ftp")
        {
            // Never "file:" or "javascript:": a converted document must not do more than the original could.
            Add(canvas => canvas.DrawUrlAnnotation(area, uri!.AbsoluteUri)?.Dispose());
        }
    }

    /// <summary>A place that links with #name go to.</summary>
    public void Name(string name, float x, float y) => Add(canvas => canvas.DrawNamedDestinationAnnotation(new SKPoint(x, y), name)?.Dispose());

    /// <summary>Everything on the other page, moved. For parts that are laid out before it is known where they go.</summary>
    public void Add(DrawnPage part, float x, float y)
    {
        foreach (var (face, glyphs) in part.Used)
        {
            if (!Used.TryGetValue(face, out var used))
            {
                Used[face] = used = [];
            }

            used.UnionWith(glyphs);
        }

        Save(SKMatrix.CreateTranslation(x, y));
        _ink.AddRange(part._ink);
        Restore();
    }

    public void Draw(SKCanvas canvas, IReadOnlyDictionary<SKTypeface, SKTypeface> faces)
    {
        foreach (var ink in _ink)
        {
            ink(canvas, faces);
        }
    }

    private static void Draw(SKCanvas canvas, GlyphRun run, SKTypeface face, float x, float y)
    {
        if (run.Glyphs.Length == 0)
        {
            return;
        }

        using var font = new SKFont(face, run.Size, run.Stretch, run.FakeItalic ? -0.21f : 0) { Embolden = run.FakeBold, Subpixel = true, LinearMetrics = true, Hinting = SKFontHinting.None, Edging = SKFontEdging.Antialias };
        using var builder = new SKTextBlobBuilder();
        var text = Encoding.UTF8.GetBytes(run.Text);
        var buffer = builder.AllocatePositionedTextRun(font, run.Glyphs.Length, text.Length);
        run.Glyphs.CopyTo(buffer.Glyphs);
        run.Places.CopyTo(buffer.Positions);
        text.CopyTo(buffer.Text);
        run.Clusters.CopyTo(buffer.Clusters);
        using var blob = builder.Build();
        if (blob is not null)
        {
            using var paint = new SKPaint { Color = run.Color, IsAntialias = true };
            canvas.DrawText(blob, x, y, paint);
        }
    }
}

internal static class PdfPress
{
    public static void Write(IReadOnlyList<DrawnPage> pages, string output, string? title, string? author, IProgress<double>? progress, CancellationToken ct)
    {
        var used = new Dictionary<SKTypeface, HashSet<ushort>>();
        foreach (var (face, glyphs) in pages.SelectMany(p => p.Used))
        {
            if (!used.TryGetValue(face, out var all))
            {
                used[face] = all = [];
            }

            all.UnionWith(glyphs);
        }

        var faces = new Dictionary<SKTypeface, SKTypeface>();
        try
        {
            foreach (var (face, glyphs) in used)
            {
                ct.ThrowIfCancellationRequested();
                if (FontTrim.Make(face, glyphs) is { } small)
                {
                    faces[face] = small;
                }
            }

            var about = new SKDocumentPdfMetadata(300) { Title = title ?? string.Empty, Author = author ?? string.Empty, Creator = "Convert Ultimator", Producer = "Convert Ultimator", EncodingQuality = 101 };
            using var stream = new FileStream(output, FileMode.Create, FileAccess.Write, FileShare.None);
            using var file = new SKManagedWStream(stream);
            using var pdf = SKDocument.CreatePdf(file, about) ?? throw new ConversionException("The PDF could not be written.");
            for (var i = 0; i < pages.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                pages[i].Draw(pdf.BeginPage(pages[i].Width, pages[i].Height), faces);
                pdf.EndPage();
                progress?.Report((double)(i + 1) / pages.Count);
            }

            pdf.Close();
        }
        finally
        {
            foreach (var small in faces.Values)
            {
                small.Dispose();
            }
        }
    }
}
