using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Layout.Charts;
using ConvertUltimator.Core.Converters.Documents.Layout.Shapes;
using ConvertUltimator.Core.Converters.Documents.Old;
using ConvertUltimator.Core.Converters.Documents.Old.Art;
using SkiaSharp;
using ArtShape = ConvertUltimator.Core.Converters.Documents.Old.Art.ArtShape;

namespace ConvertUltimator.Core.Converters.Documents.Sheets;

/// <summary>Puts the pictures and shapes of old Excel files over the cells.</summary>
internal static class XlsDrawings
{
    private const int MostItems = 5000;
    private const int MostDepth = 8;

    /// <param name="art">The drawing of this sheet.</param>
    /// <param name="shared">What all sheets share, such as the pictures.</param>
    public static void Read(WorkSheet sheet, byte[] art, byte[]? shared, List<XlsObject> objects, XlsBook book, Func<BiffRecord, Chart?> charts)
    {
        if (art.Length < 8)
        {
            return;
        }

        var pictures = new ArtPictures(shared ?? [], shared is { Length: >= 8 } ? ArtRecords.At(shared, 0, shared.Length) : null, null);
        var look = new ArtLook(pictures, number => book.ColorAt(number));
        var order = new Dictionary<int, int>();
        var tops = new List<ArtRecord>();
        Number(art, 0, art.Length, 0);

        foreach (var record in tops.Take(MostItems))
        {
            if (ArtDrawing.ReadOne(art, record) is { Deleted: false, IsBackground: false, Anchor: { } anchor } shape && Place(ArtRecords.View(art, anchor).Bytes) is { } place && Item(shape, place, 0) is { } item)
            {
                sheet.Items.Add(item);
            }
        }

        // Every shape with data of its own has an object, in the same order.
        void Number(byte[] bytes, int at, int length, int depth)
        {
            foreach (var record in ArtRecords.Read(bytes, at, length))
            {
                if (record.Kind == 0xF011)
                {
                    order[record.Body] = order.Count;
                }
                else if (record.Kind is 0xF002 or 0xF003 or 0xF004 && depth < 40)
                {
                    if (depth == 2 && record.Kind != 0xF002)
                    {
                        tops.Add(record);
                    }

                    Number(bytes, record.Body, record.Length, depth + 1);
                }
            }
        }

        Anchor? Place(ReadOnlySpan<byte> at)
        {
            if (at.Length < 18)
            {
                return null;
            }

            int column = at.U16(2), row = at.U16(6), lastColumn = at.U16(10), lastRow = at.U16(14);
            return new Anchor(row, column, at.U16(4) / 1024f * sheet.WidthOf(column), at.U16(8) / 256f * Tall(row), 0, 0, lastRow, lastColumn, at.U16(12) / 1024f * sheet.WidthOf(lastColumn), at.U16(16) / 256f * Tall(lastRow));
        }

        SKSize Size(Anchor a)
        {
            float wide = a.LastX - a.X, high = a.LastY - a.Y;
            for (var c = a.Column; c < Math.Min(a.LastColumn, a.Column + 1000); c++)
            {
                wide += sheet.WidthOf(c);
            }

            for (var r = a.Row; r < Math.Min(a.LastRow, a.Row + 5000); r++)
            {
                high += Tall(r);
            }

            return new SKSize(Math.Max(1, wide), Math.Max(1, high));
        }

        float Tall(int row) => sheet.Find(row) is { } line ? line.Hidden ? 0 : line.Height ?? sheet.DefaultHeight : sheet.DefaultHeight;

        SheetItem? Item(ArtShape shape, Anchor anchor, int depth)
        {
            var own = shape.Settings;
            var thing = shape.Data is { } data && order.TryGetValue(data.Body, out var index) ? objects.ElementAtOrDefault(index) : null;

            // Notes and the arrows of filters aren't printed.
            if (own.Is(0x3BF, 1, false) || thing?.Kind is 25 or 20 or 16 or 17)
            {
                return null;
            }

            if (shape.IsGroup)
            {
                if (depth >= MostDepth || shape.Parts.Count == 0)
                {
                    return null;
                }

                var whole = SKRect.Create(0, 0, 1, 1);
                var parts = new List<(SheetItem, SKRect)>();
                foreach (var part in shape.Parts.Take(MostItems))
                {
                    if (Item(part, anchor, depth + 1) is { } made)
                    {
                        parts.Add((made, part.Upright(shape.PlaceOf(part, whole))));
                    }
                }

                return parts.Count == 0 ? null : new GroupItem(anchor, parts) { Turn = shape.Turn };
            }

            if (thing is { Kind: 5 })
            {
                return thing.Chart is { } start && charts(start) is { } chart ? new ChartItem(anchor, chart) : null;
            }

            if (shape.Type == 75 || own.Get(0x104, 0) > 0)
            {
                return pictures.Get(own.Get(0x104, 0)) is { } bytes && Drawing.Load(ArtLook.Toned(bytes, own, Size(anchor))) is { } image ? new PictureItem(anchor, image, bytes, ArtLook.Crop(own)) { Turn = shape.Turn } : null;
            }

            var line = ArtForms.IsLine(shape.Type);
            return new ShapeItem(anchor, ArtForms.Of(shape, 100, 100))
            {
                Fill = line ? null : look.Fill(own, thing?.Kind is not (7 or 11 or 12 or 14 or 19)),
                Line = look.Line(own),
                Shadow = look.Shadow(own),
                FlipAcross = shape.FlipX,
                FlipDown = shape.FlipY,
                Turn = shape.Turn,
                Inside = own.Is(0xBF, 3, false) ? new SKRect(1.6f, 1.6f, 1.6f, 1.6f) : new SKRect(own.Points(0x81, 7.2f), own.Points(0x82, 3.6f), own.Points(0x83, 7.2f), own.Points(0x84, 3.6f)),
                Upright = thing?.Upright switch { 2 => Upright.Center, 3 => Upright.Bottom, _ => Upright.Top },
                Text = thing is { Text.Length: > 0 } ? Words(thing, book) : [],
            };
        }
    }

    private static List<ShapeText> Words(XlsObject thing, XlsBook book)
    {
        var paragraphs = new List<ShapeText>();
        var pieces = new List<Piece>();
        var setting = new Setting { Side = thing.Across switch { 2 => Side.Center, 3 => Side.Right, 4 => Side.Justify, _ => Side.Start } };
        var usual = book.LookAt(0);
        foreach (var part in book.Rich(thing.Text, thing.Looks) is RichText rich ? rich.Parts : [new RichPart(thing.Text, null)])
        {
            var look = part.Look ?? usual;
            var lines = part.Text.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                if (i > 0)
                {
                    paragraphs.Add(new ShapeText(pieces, setting, look));
                    pieces = [];
                }

                if (lines[i].Length > 0)
                {
                    pieces.Add(new TextPiece(lines[i], look));
                }
            }
        }

        if (pieces.Count > 0)
        {
            paragraphs.Add(new ShapeText(pieces, setting, usual));
        }

        return paragraphs;
    }
}
