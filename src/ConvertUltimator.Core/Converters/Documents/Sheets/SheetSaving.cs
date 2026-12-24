using System.Text;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.TextFiles;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Sheets;

/// <summary>Where something lies, in every way a file may want to have it. Offsets and sizes are points.</summary>
/// <param name="Left">From the edge of the sheet.</param>
internal readonly record struct Spot(int Row, int Column, float X, float Y, int LastRow, int LastColumn, float LastX, float LastY, float Width, float Height, float Left, double Top);

/// <param name="Moves">It gets larger and smaller together with the cells under it.</param>
/// <param name="Words">What can be read in it.</param>
internal sealed record SavedPicture(byte[] Bytes, string Type, Spot Spot, SKRect Crop, float Turn, bool Moves, string Words);

/// <summary>What the writers of workbooks have in common.</summary>
internal static class SheetSaving
{
    private const float DotsForPoint = 3;
    private const float MostDots = 4000;

    /// <summary>Room around drawn shapes, as lines and arrow heads go over the edge.</summary>
    private const float Around = 4;

    public const int MostLetters = 32_767;

    /// <summary>Names Excel takes: short, without some signs, and each only once.</summary>
    /// <param name="most">How long a name may be.</param>
    /// <returns>The new name for each sheet, in their order.</returns>
    public static List<string> Names(Workbook book, int most = 31)
    {
        var names = new List<string>();
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "History" };
        foreach (var sheet in book.Sheets)
        {
            var clean = new string([.. DocumentText.Clean(sheet.Name).Select(c => c is '[' or ']' or ':' or '*' or '?' or '/' or '\\' || char.IsControl(c) ? '_' : c)]).Trim().Trim('\'');
            clean = clean.Length == 0 ? "Sheet" + (names.Count + 1) : Short(clean, most);
            var name = clean;
            for (var n = 2; !taken.Add(name); n++)
            {
                var end = $" ({n})";
                name = Short(clean, most - end.Length) + end;
            }

            names.Add(name);
        }

        return names;
    }

    /// <summary>Never leaves half of a letter that takes two places.</summary>
    public static string Short(string text, int most) => text.Length <= most ? text : text[..(char.IsHighSurrogate(text[most - 1]) ? most - 1 : most)];

    /// <summary>A formula in a form every program takes, or null when only its result can be kept.</summary>
    public static FormulaNode? Formula(string? formula, Workbook book, WorkSheet sheet, int row, out bool list)
    {
        list = formula is ['{', .., '}'];
        return formula is null ? null : FormulaTree.Read(list ? formula[1..^1] : formula, book, sheet, row);
    }

    /// <summary>Everything that lies over the cells, as pictures. Shapes and charts are drawn.</summary>
    /// <param name="known">The kinds of pictures the file can hold: png, jpeg, gif, bmp, tiff, emf, wmf.</param>
    /// <param name="crops">Whether the file can say that only a part of a picture shows.</param>
    /// <param name="skip">Says which ones the writer keeps in a better way.</param>
    public static IEnumerable<SavedPicture> Pictures(WorkSheet sheet, SheetSizes sizes, IReadOnlySet<string> known, Func<SheetItem, bool> skip, CancellationToken ct, bool crops = true)
    {
        foreach (var item in sheet.Items.OrderBy(i => i.Layer))
        {
            ct.ThrowIfCancellationRequested();
            var place = sizes.Place(item.Anchor);
            if (skip(item) || SheetSizes.Reach(place) is null)
            {
                continue;
            }

            if (item is PictureItem picture)
            {
                place = new SKRect(place.Left, place.Top, Math.Max(place.Right, place.Left + 0.5f), Math.Max(place.Bottom, place.Top + 0.5f));
                var type = Type(picture.Bytes);
                if (type is not null && known.Contains(type) && (crops || picture.Crop == default))
                {
                    yield return new SavedPicture(picture.Bytes, type, At(sizes, place), picture.Crop, picture.Turn, picture.Anchor.LastRow >= 0, string.Empty);
                }
                else if (Drawn(picture, place, 0) is { } copy)
                {
                    yield return new SavedPicture(copy, "png", At(sizes, place), default, picture.Turn, picture.Anchor.LastRow >= 0, string.Empty);
                }

                continue;
            }

            var room = item is ChartItem ? 0 : Around;
            if (Drawn(item, place, room) is { } bytes)
            {
                // What would lie before the first cell is cut off by the files anyway.
                place.Inflate(room, room);
                yield return new SavedPicture(bytes, "png", At(sizes, place), default, item.Turn, item.Anchor.LastRow >= 0, Short(Words(item), 1000));
            }
        }
    }

    public static Spot At(SheetSizes sizes, SKRect place)
    {
        var (column, x) = Find(place.Left, sizes.Columns, c => sizes.Left(c), WorkSheet.MostColumns);
        var (row, y) = Find(place.Top, sizes.Rows, r => (float)sizes.Top(r), WorkSheet.MostRows);
        var (lastColumn, lastX) = Find(place.Right, sizes.Columns, c => sizes.Left(c), WorkSheet.MostColumns);
        var (lastRow, lastY) = Find(place.Bottom, sizes.Rows, r => (float)sizes.Top(r), WorkSheet.MostRows);
        return new Spot(row, column, x, y, lastRow, lastColumn, lastX, lastY, place.Width, place.Height, place.Left, place.Top);

        static (int Index, float Left) Find(float at, int count, Func<int, float> edge, int most)
        {
            at = Math.Max(0, at);
            int low = 0, high = count;
            while (edge(high) <= at && high < most - 1)
            {
                (low, high) = (high, Math.Min(most - 1, (high * 2) + 16));
            }

            while (high - low > 1)
            {
                var middle = (low + high) / 2;
                (low, high) = edge(middle) <= at ? (middle, high) : (low, middle);
            }

            return (low, Math.Max(0, at - edge(low)));
        }
    }

    public static string? Type(ReadOnlySpan<byte> bytes) => TextFiles.Pictures.Format(bytes)?.ToString().ToLowerInvariant()
        ?? (bytes.Length > 44 && bytes.StartsWith((ReadOnlySpan<byte>)[1, 0, 0, 0]) && bytes[40..44].SequenceEqual(" EMF"u8) ? "emf" : bytes.StartsWith((ReadOnlySpan<byte>)[0xD7, 0xCD, 0xC6, 0x9A]) ? "wmf" : null);

    private static byte[]? Drawn(SheetItem item, SKRect place, float room)
    {
        var (width, height) = (place.Width + (2 * room), place.Height + (2 * room));
        if (width <= 0 || height <= 0)
        {
            return null;
        }

        var scale = Math.Min(DotsForPoint, MostDots / Math.Max(width, height));
        using var surface = SKSurface.Create(new SKImageInfo(Math.Max(1, (int)(width * scale)), Math.Max(1, (int)(height * scale)), SKColorType.Rgba8888, SKAlphaType.Premul));
        if (surface is null)
        {
            return null;
        }

        var page = new DrawnPage(width, height);
        item.Draw(page, SKRect.Create(room, room, place.Width, place.Height));
        surface.Canvas.Clear(SKColors.Transparent);
        surface.Canvas.Scale(scale);
        page.Draw(surface.Canvas, new Dictionary<SKTypeface, SKTypeface>());
        using var image = surface.Snapshot();
        using var png = image.Encode(SKEncodedImageFormat.Png, 100);
        return png?.ToArray();
    }

    private static string Words(SheetItem item) => item switch
    {
        ShapeItem shape => string.Join('\n', shape.Text.Select(t => Words(t.Pieces))),
        GroupItem group => string.Join('\n', group.Parts.Select(p => Words(p.Item)).Where(w => w.Length > 0)),
        ChartItem { Chart.Title: { } title } => Words(title.Pieces),
        _ => string.Empty,
    };

    private static string Words(IReadOnlyList<Piece> pieces)
    {
        var text = new StringBuilder();
        foreach (var piece in pieces)
        {
            text.Append(piece switch { TextPiece words => words.Text, LinePiece => "\n", _ => string.Empty });
        }

        return text.ToString();
    }
}
