using System.Security.Cryptography;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Layout.Shapes;
using ConvertUltimator.Core.Converters.Documents.TextFiles;
using ImageMagick;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Slides;

/// <param name="Extension">Without the dot.</param>
internal sealed record MediaFile(string Name, string Extension, string Type, byte[] Bytes)
{
    public string FileName => Name + "." + Extension;
}

/// <summary>The pictures of a presentation that is being written: each only once, and only in forms every office program can show.</summary>
internal sealed class SlideMedia
{
    private const int MostDots = 4000;

    private readonly Dictionary<(byte[] Bytes, SKRect Crop), MediaFile?> _known = new(new SameBytes());
    private readonly Dictionary<string, MediaFile> _byContent = new(StringComparer.Ordinal);

    public IEnumerable<MediaFile> Files => _byContent.Values;

    /// <param name="crop">Parts that are cut off for good, for formats or places that can't say it.</param>
    /// <returns>Null when this app can't show the picture either.</returns>
    public MediaFile? Add(byte[] bytes, SKRect crop = default)
    {
        if (!_known.TryGetValue((bytes, crop), out var file))
        {
            _known[(bytes, crop)] = file = crop == default ? Plain(bytes) : Cropped(bytes, crop);
        }

        return file;
    }

    /// <summary>Something that is drawn, as a picture that stays sharp on a large screen.</summary>
    public MediaFile Drawn(SKSize size, Action<DrawnPage, SKRect> draw)
    {
        var (width, height) = (Math.Max(1, size.Width), Math.Max(1, size.Height));
        var page = new DrawnPage(width, height);
        draw(page, new SKRect(0, 0, width, height));
        return Keep(Paint(page, 3, false), "png", "image/png");
    }

    private MediaFile? Plain(byte[] bytes)
    {
        if (Pictures.Read(bytes) is { Type: not "webp" } picture)
        {
            return picture.Type switch
            {
                "jpeg" => Keep(bytes, "jpg", "image/jpeg"),
                "tiff" => Keep(bytes, "tif", "image/tiff"),
                _ => Keep(bytes, picture.Type, "image/" + picture.Type),
            };
        }

        if (ShapePainter.Picture(bytes) is not { Width: > 0, Height: > 0 } drawing)
        {
            return null;
        }

        return bytes.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xD7, 0xCD, 0xC6, 0x9A]) ? Keep(bytes, "wmf", "image/x-wmf")
            : bytes.Length > 44 && bytes.AsSpan(40, 4).SequenceEqual(" EMF"u8) ? Keep(bytes, "emf", "image/x-emf")
            : Drawn(new SKSize(drawing.Width, drawing.Height), drawing.Draw);
    }

    private MediaFile? Cropped(byte[] bytes, SKRect crop)
    {
        var (wide, high) = (1 - crop.Left - crop.Right, 1 - crop.Top - crop.Bottom);
        if (ShapePainter.Picture(bytes) is not { Width: > 0, Height: > 0 } drawing || wide <= 0.001f || high <= 0.001f)
        {
            return Plain(bytes);
        }

        var page = new DrawnPage(Math.Max(0.75f, drawing.Width * wide), Math.Max(0.75f, drawing.Height * high));
        drawing.Draw(page, SKRect.Create(-crop.Left * drawing.Width, -crop.Top * drawing.Height, drawing.Width, drawing.Height));

        // Photos stay photos, or they would become many times larger.
        var photo = Pictures.Format(bytes) == MagickFormat.Jpeg && Math.Min(Math.Min(crop.Left, crop.Top), Math.Min(crop.Right, crop.Bottom)) >= 0;
        return photo ? Keep(Paint(page, 4 / 3f, true), "jpg", "image/jpeg") : Keep(Paint(page, 4 / 3f, false), "png", "image/png");
    }

    private static byte[] Paint(DrawnPage page, float scale, bool photo)
    {
        scale = Math.Min(scale, MostDots / Math.Max(page.Width, page.Height));
        var info = new SKImageInfo(Math.Max(1, (int)Math.Round(page.Width * scale)), Math.Max(1, (int)Math.Round(page.Height * scale)));
        using var surface = SKSurface.Create(info) ?? throw new ConversionException("A picture in this presentation is too large.");
        surface.Canvas.Clear(photo ? SKColors.White : SKColors.Transparent);
        surface.Canvas.Scale(info.Width / page.Width, info.Height / page.Height);
        page.Draw(surface.Canvas, new Dictionary<SKTypeface, SKTypeface>());
        using var image = surface.Snapshot();
        using var data = photo ? image.Encode(SKEncodedImageFormat.Jpeg, 92) : image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private MediaFile Keep(byte[] bytes, string extension, string type)
    {
        var key = Convert.ToHexString(SHA256.HashData(bytes));
        if (!_byContent.TryGetValue(key, out var file))
        {
            _byContent[key] = file = new MediaFile("image" + (_byContent.Count + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), extension, type, bytes);
        }

        return file;
    }

    private sealed class SameBytes : IEqualityComparer<(byte[] Bytes, SKRect Crop)>
    {
        public bool Equals((byte[] Bytes, SKRect Crop) x, (byte[] Bytes, SKRect Crop) y) => ReferenceEquals(x.Bytes, y.Bytes) && x.Crop == y.Crop;

        public int GetHashCode((byte[] Bytes, SKRect Crop) key) => HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(key.Bytes), key.Crop);
    }
}

/// <summary>What the writers of presentations have in common.</summary>
internal static class SlideParts
{
    /// <summary>A shape that stands for something that can't be shown, with its description.</summary>
    public static SlideShape Missing(SlideItem item, string words)
    {
        var look = new Look { Size = Math.Clamp(item.Place.Height / 8, 6, 14), Color = new SKColor(0x59, 0x59, 0x59) };
        return new SlideShape(item.Place)
        {
            Name = item.Name,
            Alt = item.Alt,
            Link = item.Link,
            Turn = item.Turn,
            Fill = new SolidPaint(new SKColor(0xF7, 0xF7, 0xF7)),
            Line = new Pen(0.75f, new SKColor(0xD9, 0xD9, 0xD9)),
            Text = string.IsNullOrWhiteSpace(words) ? null : new SlideText([new SlideParagraph([new TextPiece(words, look)]) { Setting = new Setting { Side = Side.Center }, End = look }]) { At = Side.Center, Fit = TextFit.Shrink },
        };
    }

    /// <summary>The words of a chart, for people who can't see it.</summary>
    public static string Describe(SlideChart chart)
    {
        const int Most = 250;
        var words = chart.Alt ?? (chart.Words.Count > 0 ? string.Join(", ", chart.Words) : chart.Title);
        return words.Length <= Most ? words : words[..(words.LastIndexOf(' ', Most) is > 0 and var space ? space : Most)].TrimEnd(',') + "…";
    }

    /// <summary>Only links that a document may have; the rest could open files or run something.</summary>
    public static string? Web(string? link) => link is not null && !link.StartsWith('#') && Uri.TryCreate(link, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "mailto" or "tel" or "ftp" ? uri.AbsoluteUri : null;

    /// <returns>From 1, or null when it isn't a link to one of the slides.</returns>
    public static int? Slide(string? link, int count) => link is ['#', 's', 'l', 'i', 'd', 'e', .. var number] && int.TryParse(number, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var slide) && slide >= 1 && slide <= count ? slide : null;

    /// <summary>Text for one line of a file: control characters are gone.</summary>
    public static string Line(string? text) => DocumentText.Clean(text ?? string.Empty).ReplaceLineEndings(" ").Replace('\v', ' ').Replace('\t', ' ');

    /// <summary>The number of the first slide, found in a slide that shows its number.</summary>
    public static int FirstNumber(Deck deck)
    {
        for (var i = 0; i < deck.Slides.Count; i++)
        {
            foreach (var shape in deck.Slides[i].Items.OfType<SlideShape>().Where(s => s.Role == SlideRole.Number && s.Text is not null))
            {
                foreach (var piece in shape.Text!.Paragraphs.SelectMany(p => p.Pieces).OfType<TextPiece>())
                {
                    if (int.TryParse(piece.Text.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number) && number - i is >= 0 and <= 9999)
                    {
                        return number - i;
                    }
                }
            }
        }

        return 1;
    }

    /// <summary>For each cell that a wider or higher one reaches over: how far it is from that one. Null for all other cells.</summary>
    public static (int Down, int Right, SlideCell Owner)?[,] Reach(SlideTable table)
    {
        var (rows, columns) = (table.Rows.Count, table.Columns.Count);
        var reach = new (int, int, SlideCell)?[rows, columns];
        for (var r = 0; r < rows; r++)
        {
            for (var c = 0; c < Math.Min(columns, table.Rows[r].Cells.Count); c++)
            {
                var cell = table.Rows[r].Cells[c];
                if (cell.Covered || reach[r, c] is not null)
                {
                    continue;
                }

                for (var y = 0; y < Math.Min(Math.Max(1, cell.Rows), rows - r); y++)
                {
                    for (var x = 0; x < Math.Min(Math.Max(1, cell.Columns), columns - c); x++)
                    {
                        if ((x, y) != (0, 0))
                        {
                            reach[r + y, c + x] ??= (y, x, cell);
                        }
                    }
                }
            }
        }

        return reach;
    }
}
