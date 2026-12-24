using System.Globalization;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.TextFiles;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Words;

/// <summary>Keeps the text, structure and pictures of a document and leaves out how its pages look, for Markdown, web pages, e-books and plain text.</summary>
internal sealed class FlowToSimple
{
    private const int MostDepth = 30;
    private const float PixelsForPoint = 96 / 72f;

    private readonly CancellationToken _ct;
    private readonly List<NotePiece> _notes = [];
    private readonly Dictionary<byte[], Picture?> _pictures = new(ReferenceEqualityComparer.Instance as IEqualityComparer<byte[]>);

    private FlowToSimple(CancellationToken ct) => _ct = ct;

    /// <summary>A paragraph that is an item of a list, before the lists are put together.</summary>
    private sealed record Item(ListMark Mark, Paragraph Paragraph) : Block;

    /// <summary>Text that hangs under the item before it.</summary>
    private sealed record Under(float Left, Block Inner) : Block;

    public static Document Make(Flow flow, CancellationToken ct = default)
    {
        var maker = new FlowToSimple(ct);
        var blocks = maker.Blocks([.. flow.Sections.SelectMany(s => s.Blocks)], 0, header: false);
        for (var i = 0; i < maker._notes.Count; i++)
        {
            if (i == 0)
            {
                blocks.Add(new Rule());
            }

            var note = maker._notes[i];
            var inside = maker.Blocks(note.Blocks, 1, header: false);
            var mark = new Run($"[{(i + 1).ToString(CultureInfo.InvariantCulture)}] ", Style.Superscript);
            if (inside.FirstOrDefault() is Paragraph first)
            {
                var content = first.Content.ToList();

                // The note starts with its own number, which is replaced by one that also works across notes of both kinds.
                if (note.Mark.Length > 0 && content.FirstOrDefault() is Run run && run.Text.TrimStart().StartsWith(note.Mark, StringComparison.Ordinal))
                {
                    content[0] = run with { Text = run.Text.TrimStart()[note.Mark.Length..].TrimStart(), Style = run.Style & ~Style.Superscript };
                }

                inside[0] = first with { Content = [mark, .. content] };
            }
            else
            {
                inside.Insert(0, new Paragraph([mark]));
            }

            blocks.AddRange(inside);
        }

        return new Document(blocks, flow.Title, flow.Author, flow.Language);
    }

    private List<Block> Blocks(IReadOnlyList<FlowBlock> from, int depth, bool header)
    {
        var flat = new List<Block>();
        if (depth > MostDepth)
        {
            return flat;
        }

        foreach (var block in from)
        {
            _ct.ThrowIfCancellationRequested();
            switch (block)
            {
                case FlowParagraph paragraph:
                    AddParagraph(paragraph, flat, depth, header);
                    break;
                case FlowTable table:
                    AddTable(table, flat, depth);
                    break;
            }
        }

        return Joined(flat);
    }

    private void AddParagraph(FlowParagraph paragraph, List<Block> to, int depth, bool header)
    {
        var style = paragraph.Style ?? string.Empty;
        bool Named(params ReadOnlySpan<string> parts)
        {
            foreach (var part in parts)
            {
                if (style.Contains(part, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        var code = Named("code", "preformatted", "source text");
        var heading = paragraph.Heading > 0 ? Math.Min(paragraph.Heading, 6) : style.Equals("Title", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        var boxes = new List<Block>();
        var content = Content(paragraph.Pieces, heading > 0 || header, code, boxes, depth);
        var align = AlignOf(paragraph.Setting);
        var id = paragraph.Names.Count > 0 ? paragraph.Names[0] : null;
        if (DocumentText.IsEmpty(content))
        {
            if (code && to.LastOrDefault() is CodeBlock before)
            {
                to[^1] = before with { Code = before.Code + "\n" };
            }
            else if (content.Count == 0 && boxes.Count == 0 && paragraph.Border is { } border && (border.Bottom.Width > 0 || border.Top.Width > 0))
            {
                to.Add(new Rule());
            }
            else if (paragraph.List is { } empty)
            {
                to.Add(new Item(empty, new Paragraph([], Id: id)));
            }
        }
        else if (heading > 0)
        {
            // Web pages don't count headings, so the number becomes a part of the text.
            to.Add(new Heading(heading, paragraph.List is { Ordered: true, Text.Length: > 0 } number ? [new Run(number.Text + " "), .. content] : content, align, id));
        }
        else if (paragraph.List is { } mark)
        {
            to.Add(new Item(mark, new Paragraph(content, align, Id: id)));
        }
        else if (code)
        {
            to.Add(new CodeBlock(DocumentText.Plain(content)));
        }
        else
        {
            var plain = new Paragraph(content, align, Id: id);
            to.Add(Named("quote", "quotation") ? new TextFiles.Quote([plain]) : paragraph.Setting.Left > 5 ? new Under(paragraph.Setting.Left, plain) : plain);
        }

        to.AddRange(boxes);
    }

    private static Align AlignOf(Setting setting) => setting.Side switch
    {
        Side.Center => Align.Center,
        Side.Right when !setting.RightToLeft => Align.Right,
        Side.Left when setting.RightToLeft => Align.Left,
        Side.Justify => Align.Justify,
        _ => Align.None,
    };

    private List<Inline> Content(IReadOnlyList<Piece> pieces, bool heading, bool code, List<Block> boxes, int depth)
    {
        var content = new List<Inline>();
        foreach (var piece in pieces)
        {
            switch (piece)
            {
                case TextPiece text:
                    Say(text.Text.Replace("\u00AD", string.Empty, StringComparison.Ordinal), StyleOf(text.Look, heading, code), text.Look.Link);
                    break;
                case TabPiece tab:
                    Say("\t", StyleOf(tab.Look, heading, code), tab.Look.Link);
                    break;
                case LinePiece:
                    content.Add(new Break());
                    break;
                case NewPagePiece or NewColumnPiece when content.Count > 0:
                    content.Add(new Break());
                    break;
                case PicturePiece picture:
                    if (Read(picture) is { } shown)
                    {
                        content.Add(shown);
                    }
                    else if (picture.Alt.Length > 0)
                    {
                        content.Add(new LinkedPicture(string.Empty, picture.Alt));
                    }

                    break;
                case NotePiece note:
                    _notes.Add(note);
                    Say($"[{_notes.Count.ToString(CultureInfo.InvariantCulture)}]", Style.Superscript, null);
                    break;
                case FloatPiece box:
                    AddBox(box, content, boxes, depth);
                    break;
            }
        }

        // A break before a new page at the very end shows nothing.
        while (content.Count > 0 && content[^1] is Break)
        {
            content.RemoveAt(content.Count - 1);
        }

        return content;

        void Say(string text, Style style, string? link)
        {
            if (content.Count > 0 && content[^1] is Run last && last.Style == style && last.Link == link)
            {
                content[^1] = last with { Text = last.Text + text };
            }
            else if (text.Length > 0)
            {
                content.Add(new Run(text, style, link));
            }
        }
    }

    private void AddBox(FloatPiece box, List<Inline> content, List<Block> boxes, int depth)
    {
        if (depth > MostDepth)
        {
            return;
        }

        if (box.Shape is { } draw)
        {
            if (FlowParts.Paint(box.Width, box.Height, draw) is { } bytes && Pictures.Read(bytes) is { } painted)
            {
                content.Add(painted with { Width = (int)Math.Clamp(box.Width * PixelsForPoint, 1, 10_000), Alt = box.Picture?.Alt ?? string.Empty });
            }
        }
        else if (box.Picture is { } picture && Read(picture) is { } shown)
        {
            content.Add(shown);
        }

        if (box.Blocks.Count > 0)
        {
            // A large first letter is a part of its word.
            if (box.Blocks is [FlowParagraph { Pieces: [TextPiece { Text.Length: <= 3 } letter] }] && box.Line is null && box.Fill is null)
            {
                content.Add(new Run(letter.Text));
            }
            else
            {
                boxes.AddRange(Blocks(box.Blocks, depth + 1, header: false));
            }
        }

        foreach (var part in box.Parts)
        {
            AddBox(part, content, boxes, depth + 1);
        }
    }

    private static Style StyleOf(Look look, bool heading, bool code)
    {
        // Headings are bold anyway, and links are underlined.
        var style = look.Bold && !heading ? Style.Bold : Style.None;
        style |= look.Italic ? Style.Italic : 0;
        style |= look.Underline && look.Link is null ? Style.Underline : 0;
        style |= look.Strike ? Style.Strike : 0;
        style |= look.Script switch { Script.Super => Style.Superscript, Script.Sub => Style.Subscript, _ => 0 };
        return !code && look.Font is "Consolas" or "Courier New" or "Courier" or "Cascadia Mono" or "Cascadia Code" or "Liberation Mono" or "Menlo" or "Monaco" or "DejaVu Sans Mono" ? style | Style.Code : style;
    }

    private Picture? Read(PicturePiece piece)
    {
        if (!_pictures.TryGetValue(piece.Bytes, out var picture))
        {
            _pictures[piece.Bytes] = picture = Pictures.Read(piece.Bytes) ?? Drawn(piece);
        }

        return picture is null ? null : picture with { Width = (int)Math.Clamp(piece.Width * PixelsForPoint, 1, 10_000), Alt = piece.Alt, Link = piece.Link };
    }

    /// <summary>Windows drawings, which only Office knows, become ordinary pictures.</summary>
    private static Picture? Drawn(PicturePiece piece)
    {
        if (Drawing.Load(piece.Bytes) is not { } drawing || piece.Width < 1 || piece.Height < 1)
        {
            return null;
        }

        var scale = Math.Clamp(2400 / Math.Max(piece.Width, piece.Height), 0.1f, 3);
        var info = new SKImageInfo(Math.Max(1, (int)(piece.Width * scale)), Math.Max(1, (int)(piece.Height * scale)));
        using var surface = SKSurface.Create(info);
        if (surface is null)
        {
            return null;
        }

        surface.Canvas.Clear(SKColors.White);
        surface.Canvas.Scale(scale);
        var page = new DrawnPage(piece.Width, piece.Height);
        drawing.Draw(page, new SKRect(0, 0, piece.Width, piece.Height));
        page.Draw(surface.Canvas, new Dictionary<SKTypeface, SKTypeface>());
        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return Pictures.Read(data.ToArray());
    }

    private void AddTable(FlowTable table, List<Block> to, int depth)
    {
        var rows = new List<IReadOnlyList<Cell>>();
        var first = table.Rows.FirstOrDefault();

        // Without a repeated heading row, one that is all bold reads as one.
        var bold = table.Rows.Count > 1 && table.Rows.All(r => !r.Header) && first!.Cells.Count > 1 && first.Cells.All(c => c.Blocks is [FlowParagraph p] && p.Pieces.OfType<TextPiece>().Where(t => !string.IsNullOrWhiteSpace(t.Text)).ToList() is { Count: > 0 } words && words.All(w => w.Look.Bold));
        for (var r = 0; r < table.Rows.Count; r++)
        {
            var header = table.Rows[r].Header || (r == 0 && bold);
            var cells = new List<Cell>();
            if (table.Rows[r].Skip > 0)
            {
                cells.Add(new Cell([], Columns: table.Rows[r].Skip));
            }

            foreach (var cell in table.Rows[r].Cells.Where(c => !c.Covered))
            {
                var content = Blocks(cell.Blocks, depth + 1, header);
                var align = content is [Paragraph { Align: not Align.None } p] ? p.Align : Align.None;
                cells.Add(new Cell(align == Align.None ? content : [((Paragraph)content[0]) with { Align = Align.None }], header, Math.Max(1, cell.Columns), Math.Clamp(cell.Rows, 1, table.Rows.Count - r), align));
            }

            if (cells.Count > 0)
            {
                rows.Add(cells);
            }
        }

        if (rows.Count > 0)
        {
            to.Add(new Table(rows));
        }
    }

    // Lists: the model only has paragraphs with a number and a level.

    private static List<Block> Joined(List<Block> blocks)
    {
        var result = new List<Block>();
        for (var i = 0; i < blocks.Count;)
        {
            if (blocks[i] is Item first)
            {
                result.Add(List(blocks, ref i, first.Mark.Level, 0));
                continue;
            }

            var block = blocks[i] is Under under ? under.Inner : blocks[i];
            switch (block, result.LastOrDefault())
            {
                case (CodeBlock next, CodeBlock before) when blocks[i - 1] is CodeBlock:
                    result[^1] = new CodeBlock(before.Code + "\n" + next.Code);
                    break;
                case (TextFiles.Quote next, TextFiles.Quote before) when blocks[i - 1] is TextFiles.Quote:
                    result[^1] = new TextFiles.Quote([.. before.Content, .. next.Content]);
                    break;
                default:
                    result.Add(block);
                    break;
            }

            i++;
        }

        return result;
    }

    private static ListBlock List(List<Block> blocks, ref int i, int level, int depth)
    {
        var first = ((Item)blocks[i]).Mark;
        var items = new List<IReadOnlyList<Block>>();
        while (i < blocks.Count)
        {
            if (blocks[i] is Under under && blocks.Skip(i + 1).Take(50).FirstOrDefault(b => b is not Under) is Item later && later.Mark.Id == first.Id && later.Mark.Number > 1)
            {
                // Indented text between two items belongs to the first of them.
                items[^1] = [.. items[^1], under.Inner];
                i++;
                continue;
            }

            if (blocks[i] is not Item item || item.Mark.Level < level)
            {
                break;
            }

            if (item.Mark.Level > level && items.Count > 0 && depth < MostDepth)
            {
                items[^1] = [.. items[^1], List(blocks, ref i, item.Mark.Level, depth + 1)];
                continue;
            }

            if (items.Count > 0 && (item.Mark.Ordered != first.Ordered || item.Mark.Id != first.Id || (item.Mark.Ordered && item.Mark.Number == 1)))
            {
                break;
            }

            items.Add([item.Paragraph]);
            i++;
        }

        return new ListBlock(first.Ordered, Math.Max(0, first.Number), items);
    }
}
