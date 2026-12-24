using System.Globalization;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Layout.Charts;
using SkiaSharp;
using Text = ConvertUltimator.Core.Converters.Documents.TextFiles;

namespace ConvertUltimator.Core.Converters.Documents.Slides;

/// <summary>The words of slides without their looks.</summary>
internal static class SlideWords
{
    private const int DeepestList = 9;

    /// <summary>What a chart says: its title, its categories and the names of its series.</summary>
    public static IReadOnlyList<string> Of(Chart? chart, string title) => chart is null
        ? title.Length > 0 ? [title] : []
        : [.. new[] { title }.Concat(chart.Categories).Concat(chart.Plots.SelectMany(p => p.Series).Select(s => s.Name ?? string.Empty)).Where(w => !string.IsNullOrWhiteSpace(w)).Distinct()];

    /// <summary>A text document with the title of each slide as a heading, followed by its text, tables and pictures.</summary>
    /// <remarks>Left out are hidden slides, what stands on every slide, and what the speaker noted: that is not meant for readers.</remarks>
    public static Text.Document ToDocument(Deck deck, CancellationToken ct)
    {
        var media = new SlideMedia();
        var all = deck.Slides.All(s => s.Hidden);
        var titled = Enumerable.Range(0, deck.Slides.Count).Where(i => (all || !deck.Slides[i].Hidden) && TitleOf(deck.Slides[i]) is not null).Select(i => Id(i + 1)).ToHashSet(StringComparer.Ordinal);
        var blocks = new List<Text.Block>();
        for (var i = 0; i < deck.Slides.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var slide = deck.Slides[i];
            if (slide.Hidden && !all)
            {
                continue;
            }

            var title = TitleOf(slide);
            if (title is not null)
            {
                blocks.Add(new Text.Heading(1, Title(title.Text!), Id: Id(i + 1)));
            }
            else if (blocks.Count > 0)
            {
                blocks.Add(new Text.Rule());
            }

            foreach (var item in DeckPages.Flat(slide.Items))
            {
                ct.ThrowIfCancellationRequested();
                if (!ReferenceEquals(item, title))
                {
                    Add(blocks, item, media, titled);
                }
            }
        }

        return new Text.Document(blocks, deck.Title, deck.Author, deck.Language);
    }

    private static string Id(int slide) => "slide" + slide.ToString(CultureInfo.InvariantCulture);

    private static SlideShape? TitleOf(Slide slide) => DeckPages.Flat(slide.Items).OfType<SlideShape>().FirstOrDefault(s => s.Role == SlideRole.Title && s.Text is { } text && text.Paragraphs.SelectMany(p => p.Pieces).OfType<TextPiece>().Any(t => !string.IsNullOrWhiteSpace(t.Text)));

    /// <summary>On one line, and not bold or underlined, as headings have a look of their own.</summary>
    private static List<Text.Inline> Title(SlideText text)
    {
        var words = string.Join(' ', text.Paragraphs.Select(p => string.Concat(p.Pieces.Select(x => x is TextPiece t ? t.Text : " "))));
        return [new Text.Run(string.Join(' ', SlideParts.Line(words).Split(' ', StringSplitOptions.RemoveEmptyEntries)))];
    }

    private static void Add(List<Text.Block> blocks, SlideItem item, SlideMedia media, HashSet<string> titled)
    {
        switch (item)
        {
            case { Role: SlideRole.Date or SlideRole.Footer or SlideRole.Number }:
                break;
            case SlideShape { Text: { } text } shape:
                blocks.AddRange(Blocks(text, titled, shape.Link));
                break;
            case SlideTable table:
                if (table.Rows.Count > 0)
                {
                    blocks.Add(Table(table, titled));
                }

                break;
            case SlidePicture picture:
                if (media.Add(picture.Bytes, picture.Crop) is { } file && Picture(file, picture.Place.Width, picture.Alt ?? string.Empty, Target(picture.Link, titled)) is { } shown)
                {
                    blocks.Add(new Text.Paragraph([shown]));
                }
                else if (!string.IsNullOrWhiteSpace(picture.Alt))
                {
                    blocks.Add(new Text.Paragraph([new Text.Run(picture.Alt)]));
                }

                break;
            case SlideChart { Draw: { } draw, Place: { Width: > 0, Height: > 0 } } chart when Picture(media.Drawn(chart.Place.Size, draw), chart.Place.Width, SlideParts.Describe(chart), null) is { } drawn:
                blocks.Add(new Text.Paragraph([drawn]));
                break;
            case SlideChart chart when chart.Title.Length > 0:
                blocks.Add(new Text.Paragraph([new Text.Run(chart.Title)]));
                break;
        }
    }

    private static Text.Picture? Picture(MediaFile file, float width, string alt, string? link)
    {
        // The few pictures that aren't made of dots are drawn first.
        var bytes = file.Extension is "emf" or "wmf" && Drawing.Load(file.Bytes) is { } drawing ? new SlideMedia().Drawn(new SKSize(drawing.Width, drawing.Height), drawing.Draw).Bytes : file.Bytes;
        return Text.Pictures.Read(bytes, Math.Max(1, (int)Math.Min(10_000, width * 96 / 72)), SlideParts.Line(alt), link) is { } picture ? Text.Pictures.Common(picture) : null;
    }

    private static string? Target(string? link, HashSet<string> titled) => link is ['#', .. var slide] ? titled.Contains(slide) ? link : null : SlideParts.Web(link);

    private static Text.Table Table(SlideTable table, HashSet<string> titled)
    {
        var reach = SlideParts.Reach(table);
        return new Text.Table([.. table.Rows.Select((row, r) => (IReadOnlyList<Text.Cell>)[.. Enumerable.Range(0, table.Columns.Count).Where(c => reach[r, c] is null).Select(c =>
        {
            var cell = c < row.Cells.Count ? row.Cells[c] : new SlideCell();
            return new Text.Cell(cell.Text is null ? [] : Blocks(cell.Text, titled, null), Columns: Math.Clamp(cell.Columns, 1, table.Columns.Count - c), Rows: Math.Clamp(cell.Rows, 1, table.Rows.Count - r));
        })])]);
    }

    private static List<Text.Block> Blocks(SlideText text, HashSet<string> titled, string? link)
    {
        var blocks = new List<Text.Block>();
        var lists = new Stack<(int Level, bool Ordered, List<IReadOnlyList<Text.Block>> Items)>();
        foreach (var paragraph in text.Paragraphs)
        {
            var words = Inlines(paragraph, titled, link);
            if (Text.DocumentText.IsEmpty(words))
            {
                continue;
            }

            var level = Math.Clamp(paragraph.Level, 0, DeepestList - 1);
            if (paragraph.List is not { } mark)
            {
                lists.Clear();
                blocks.Add(new Text.Paragraph(words));
                continue;
            }

            while (lists.TryPeek(out var top) && (top.Level > level || (top.Level == level && top.Ordered != mark.Ordered)))
            {
                lists.Pop();
            }

            if (!lists.TryPeek(out var open) || open.Level < level)
            {
                var items = new List<IReadOnlyList<Text.Block>>();
                var list = new Text.ListBlock(mark.Ordered, mark.Ordered ? Math.Max(1, mark.Number) : 1, items);

                // A deeper list belongs to the item before it.
                if (lists.TryPeek(out var outer))
                {
                    ((List<Text.Block>)outer.Items[^1]).Add(list);
                }
                else
                {
                    blocks.Add(list);
                }

                lists.Push(open = (level, mark.Ordered, items));
            }

            open.Items.Add(new List<Text.Block> { new Text.Paragraph(words) });
        }

        return blocks;
    }

    private static List<Text.Inline> Inlines(SlideParagraph paragraph, HashSet<string> titled, string? link)
    {
        var words = new List<Text.Inline>();
        foreach (var piece in paragraph.Pieces)
        {
            switch (piece)
            {
                case LinePiece:
                    words.Add(new Text.Break());
                    break;
                case TabPiece:
                    words.Add(new Text.Run("\t"));
                    break;
                case TextPiece { Text.Length: > 0 } text:
                    var look = text.Look;
                    var target = Target(look.Link ?? link, titled);
                    var style = (look.Bold ? Text.Style.Bold : 0) | (look.Italic ? Text.Style.Italic : 0) | (look.Underline && target is null ? Text.Style.Underline : 0) | (look.Strike ? Text.Style.Strike : 0)
                        | look.Script switch { Script.Super => Text.Style.Superscript, Script.Sub => Text.Style.Subscript, _ => 0 };
                    var said = SlideParts.Line(text.Text);
                    if (words is [.., Text.Run last] && last.Style == style && last.Link == target)
                    {
                        words[^1] = last with { Text = last.Text + said };
                    }
                    else
                    {
                        words.Add(new Text.Run(said, style, target));
                    }

                    break;
            }
        }

        return words;
    }
}
