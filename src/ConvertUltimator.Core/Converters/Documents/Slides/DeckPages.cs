using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Layout.Shapes;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Slides;

/// <summary>Draws each slide of a deck on a page of its own.</summary>
internal static class DeckPages
{
    /// <summary>Slides with thousands of shapes exist, but no one can see more than this.</summary>
    private const int MostItems = 20_000;

    public static void WritePdf(Deck deck, string output, IProgress<double>? progress, CancellationToken ct)
    {
        var pages = Make(deck, ct);
        PdfPress.Write(pages, output, deck.Title, deck.Author, progress, ct);
    }

    /// <summary>Hidden slides are left out, unless there is nothing else.</summary>
    public static List<DrawnPage> Make(Deck deck, CancellationToken ct)
    {
        var all = deck.Slides.All(s => s.Hidden);
        var shown = deck.Slides.Select((s, i) => (Slide: s, Number: i + 1)).Where(s => all || !s.Slide.Hidden).ToList();
        if (shown.Count == 0)
        {
            throw new ConversionException("This presentation has no slides.");
        }

        var there = shown.Select(s => "#slide" + s.Number.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToHashSet(StringComparer.Ordinal);
        var pages = new List<DrawnPage>();
        foreach (var (slide, number) in shown)
        {
            ct.ThrowIfCancellationRequested();
            var page = new DrawnPage(deck.Width, deck.Height);
            page.Name("slide" + number.ToString(System.Globalization.CultureInfo.InvariantCulture), 0, 0);
            page.Clip(new SKRect(0, 0, deck.Width, deck.Height));
            if (slide.Background is { } back)
            {
                ShapePainter.Fill(page, new SKRect(0, 0, deck.Width, deck.Height), back);
            }

            foreach (var item in Flat(slide.Behind).Concat(Flat(slide.Items)).Take(MostItems))
            {
                ct.ThrowIfCancellationRequested();
                Draw(page, item, there);
            }

            page.Restore();
            pages.Add(page);
        }

        return pages;
    }

    /// <summary>The items without their groups: each gets the turn and mirroring of the groups it is in.</summary>
    public static IEnumerable<SlideItem> Flat(IEnumerable<SlideItem> items)
    {
        foreach (var item in items)
        {
            if (item is not SlideGroup group)
            {
                yield return item;
                continue;
            }

            foreach (var part in Flat(group.Items))
            {
                yield return With(part, group);
            }
        }
    }

    private static SlideItem With(SlideItem part, SlideGroup group)
    {
        var link = part.Link ?? group.Link;
        if (group.Turn == 0 && !group.FlipX && !group.FlipY)
        {
            return link == part.Link ? part : part with { Link = link };
        }

        var (cx, cy) = (group.Place.MidX, group.Place.MidY);
        var (dx, dy) = (part.Place.MidX - cx, part.Place.MidY - cy);
        var turn = part.Turn;
        if (group.FlipX)
        {
            (dx, turn) = (-dx, -turn);
        }

        if (group.FlipY)
        {
            (dy, turn) = (-dy, -turn);
        }

        var angle = group.Turn * MathF.PI / 180;
        (dx, dy) = ((dx * MathF.Cos(angle)) - (dy * MathF.Sin(angle)), (dx * MathF.Sin(angle)) + (dy * MathF.Cos(angle)));
        return part with
        {
            Place = SKRect.Create(cx + dx - (part.Place.Width / 2), cy + dy - (part.Place.Height / 2), part.Place.Width, part.Place.Height),
            Turn = turn + group.Turn,
            FlipX = part.FlipX ^ group.FlipX,
            FlipY = part.FlipY ^ group.FlipY,
            Link = link,
        };
    }

    private static void Draw(DrawnPage page, SlideItem item, HashSet<string> there)
    {
        switch (item)
        {
            case SlideShape shape:
                ShapePainter.Draw(page, shape.Place, shape.Outline, shape.Fill, shape.Line, shape.Shadow, shape.Turn, shape.FlipX, shape.FlipY);
                if (shape.Text is { } text)
                {
                    DrawText(page, shape, text);
                }

                break;
            case SlidePicture picture:
                Draw(page, picture);
                break;
            case SlideTable table:
                TablePainter.Draw(page, table);
                break;
            case SlideChart { Draw: { } draw } chart:
                draw(page, chart.Place);
                break;
            case SlideChart chart:
                ShapePainter.Draw(page, chart.Place, Outline.Box, new SolidPaint(new SKColor(0xF7, 0xF7, 0xF7)), new Pen(0.75f, new SKColor(0xD9, 0xD9, 0xD9)));
                Words(page, chart.Place, chart.Title);
                break;
        }

        if (item.Link is { } link && (!link.StartsWith('#') || there.Contains(link)))
        {
            page.Link(item.Place, link);
        }
    }

    private static void DrawText(DrawnPage page, SlideShape shape, SlideText text)
    {
        var area = ShapePainter.TextArea(shape.Outline, shape.Place);
        if (shape.FlipX)
        {
            area = new SKRect((2 * shape.Place.MidX) - area.Right, area.Top, (2 * shape.Place.MidX) - area.Left, area.Bottom);
        }

        // Upside down shapes have their text upside down too, not mirrored.
        SlideTextBox.Draw(page, area, text, shape.Turn + (shape.FlipY ? 180 : 0), new SKPoint(shape.Place.MidX, shape.Place.MidY));
    }

    private static void Draw(DrawnPage page, SlidePicture picture)
    {
        if (ShapePainter.Picture(picture.Bytes) is null)
        {
            ShapePainter.Draw(page, picture.Place, picture.Outline, picture.Fill, picture.Line ?? new Pen(0.5f, new SKColor(0xBF, 0xBF, 0xBF)), null, picture.Turn, picture.FlipX, picture.FlipY);
            Words(page, picture.Place, picture.Alt ?? string.Empty);
            return;
        }

        if (picture.Fill is not null || picture.Shadow is not null)
        {
            // A shadow needs something that casts it; the picture covers this.
            var under = picture.Fill ?? new SolidPaint(SKColors.Transparent);
            ShapePainter.Draw(page, picture.Place, picture.Outline, under, null, picture.Shadow, picture.Turn, picture.FlipX, picture.FlipY);
        }

        ShapePainter.Draw(page, picture.Place, picture.Outline, new PicturePaint(picture.Bytes, picture.Crop) { Opacity = picture.Opacity }, picture.Line, null, picture.Turn, picture.FlipX, picture.FlipY);
    }

    private static void Words(DrawnPage page, SKRect area, string words)
    {
        if (!string.IsNullOrWhiteSpace(words) && area.Width > 20 && area.Height > 12)
        {
            var look = new Look { Size = Math.Clamp(area.Height / 8, 6, 14), Color = new SKColor(0x59, 0x59, 0x59) };
            var text = new SlideText([new SlideParagraph([new TextPiece(words, look)]) { Setting = new Setting { Side = Side.Center } }]) { At = Side.Center, Fit = TextFit.Shrink };
            SlideTextBox.Draw(page, area, text, 0, new SKPoint(area.MidX, area.MidY));
        }
    }
}
