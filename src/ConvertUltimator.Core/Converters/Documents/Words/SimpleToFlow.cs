using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.TextFiles;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Words;

/// <summary>Gives a document that only has a structure, such as Markdown, a web page or an e-book, a design fit for paper.</summary>
internal sealed class SimpleToFlow
{
    private const string Text = "Calibri";
    private const string Code = "Consolas";
    private const float Step = 20;
    private const int MostDepth = 30;

    private static readonly SKColor Ink = new(0x1F, 0x23, 0x28);
    private static readonly SKColor Strong = new(0x11, 0x18, 0x27);
    private static readonly SKColor Quiet = new(0x57, 0x60, 0x6A);
    private static readonly SKColor Links = new(0x0B, 0x5C, 0xAD);
    private static readonly SKColor Soft = new(0xF5, 0xF6, 0xF8);
    private static readonly SKColor Lines = new(0xD0, 0xD5, 0xDC);

    private static readonly Look Body = new() { Font = Text, Size = 11, Color = Ink };
    private static readonly (float Size, float Before, float After)[] Headings = [(24, 0, 10), (17, 20, 7), (13.5f, 16, 5), (12, 14, 4), (11, 12, 3), (11, 12, 3)];

    private readonly CancellationToken _ct;
    private readonly bool _mono;
    private int _lists;

    private SimpleToFlow(Document document, CancellationToken ct)
    {
        _ct = ct;

        // Text that lines up its columns with spaces needs letters of one width.
        _mono = document.Blocks.OfType<Paragraph>().Where(p => p.Plain).SelectMany(p => p.Content).OfType<Run>().Any(r => r.Text.TrimStart().Contains("   ", StringComparison.Ordinal) || r.Text.Contains('\t', StringComparison.Ordinal));
    }

    /// <param name="Left">Where the text starts, in lists and quotes.</param>
    private readonly record struct Place(float Left = 0, float After = 8, bool Quote = false, bool Cell = false, bool Header = false, Align Align = Align.None, int Depth = 0, int Level = 0);

    public static Flow Make(Document document, CancellationToken ct = default)
    {
        var maker = new SimpleToFlow(document, ct);
        var blocks = new List<FlowBlock>();
        maker.Add(document.Blocks, blocks, new Place(0));
        return new Flow([new Section(blocks) { Top = 68, Bottom = 68, Left = 68, Right = 68 }])
        {
            Title = document.Title,
            Author = document.Author,
            Language = DocumentText.Language(document),
        };
    }

    private void Add(IReadOnlyList<Block> blocks, List<FlowBlock> to, Place place)
    {
        if (place.Depth > MostDepth)
        {
            return;
        }

        foreach (var block in blocks)
        {
            _ct.ThrowIfCancellationRequested();
            switch (block)
            {
                case Heading heading:
                    AddHeading(heading, to, place);
                    break;
                case Paragraph paragraph:
                    to.Add(Made(paragraph, place));
                    break;
                case ListBlock list:
                    AddList(list, to, place);
                    break;
                case Quote quote:
                    Add(quote.Content, to, place with { Left = place.Left + 16, Quote = true, Depth = place.Depth + 1 });
                    break;
                case CodeBlock code:
                    AddCode(code, to, place);
                    break;
                case Rule:
                    to.Add(new FlowParagraph([]) { Setting = new Setting { Rule = LineRule.Exact, Line = 2, Left = place.Left }, Border = Edges.None with { Bottom = new Edge(0.75f, Lines) }, Before = 8, After = 14, Style = "Horizontal Line" });
                    break;
                case Table table:
                    AddTable(table, to, place);
                    break;
            }
        }
    }

    private static Side SideOf(Align align) => align switch { Align.Left => Side.Left, Align.Center => Side.Center, Align.Right => Side.Right, Align.Justify => Side.Justify, _ => Side.Start };

    /// <summary>In Arabic, Urdu and Hebrew everything that hangs on the left is on the right.</summary>
    private static Setting SettingOf(IReadOnlyList<Inline> content, Place place, Align align, float line, float first = 0)
    {
        var rtl = DocumentText.IsRightToLeft(content);
        return new Setting { Side = SideOf(align != Align.None ? align : place.Align), RightToLeft = rtl, Left = rtl ? 0 : place.Left, Right = rtl ? place.Left : 0, First = first, Line = line };
    }

    private void AddHeading(Heading heading, List<FlowBlock> to, Place place)
    {
        var level = Math.Clamp(heading.Level, 1, 6);
        var (size, before, after) = Headings[level - 1];
        var look = Body with { Size = size, Bold = true, Color = level == 6 ? Quiet : Strong };
        to.Add(new FlowParagraph(Pieces(heading.Content, look))
        {
            Setting = SettingOf(heading.Content, place, heading.Align, 1.05f),
            End = look,
            Before = to.Count == 0 ? 0 : level == 1 ? 24 : before,
            After = after,
            Heading = level,
            Style = "heading " + level,
            KeepWithNext = true,
            KeepTogether = true,
            Border = place.Quote ? Bar(heading.Content) : null,
            Names = heading.Id is { } id ? [id] : [],
        });
    }

    private FlowParagraph Made(Paragraph paragraph, Place place)
    {
        var look = paragraph.Plain && _mono ? Body with { Font = Code, Size = 9.5f } : place.Quote ? Body with { Color = Quiet } : place.Header ? Body with { Bold = true, Color = Strong } : Body;
        return new FlowParagraph(Pieces(paragraph.Content, place.Cell ? look with { Size = 10 } : look))
        {
            Setting = SettingOf(paragraph.Content, place, paragraph.Align, paragraph.Plain || place.Cell ? 1.05f : 1.15f),
            End = look,
            After = place.After,
            Style = place.Quote ? "Quote" : place.Cell ? "Table Text" : "Normal",
            Border = place.Quote ? Bar(paragraph.Content) : null,
            Names = paragraph.Id is { } id ? [id] : [],
        };
    }

    private static Edges Bar(IReadOnlyList<Inline> content)
    {
        var bar = new Edge(2.25f, Lines, Space: 11);
        return DocumentText.IsRightToLeft(content) ? Edges.None with { Right = bar } : Edges.None with { Left = bar };
    }

    private void AddList(ListBlock list, List<FlowBlock> to, Place place)
    {
        var id = ++_lists;
        var room = list.Ordered && list.Start + list.Items.Count > 99 ? Step + 8 : Step;
        var inside = place with { Left = place.Left + room, After = 3, Depth = place.Depth + 1, Level = place.Level + 1 };
        var kind = (place.Level % 3) switch { 1 => NumberKind.LowerLetter, 2 => NumberKind.LowerRoman, _ => NumberKind.Decimal };
        for (var i = 0; i < list.Items.Count; i++)
        {
            var item = list.Items[i];
            var number = list.Start + i;
            var mark = new ListMark(
                list.Ordered ? Numbering.Text(number, kind) + "." : (place.Level % 3) switch { 1 => "◦", 2 => "▪", _ => "•" },
                Body with { Color = list.Ordered ? Ink : Quiet },
                id,
                Math.Min(place.Level, 8),
                list.Ordered,
                number,
                kind);

            // Whatever comes first in the item stands beside its number.
            var start = item.Count > 0 && item[0] is Paragraph p ? p : new Paragraph([]);
            var first = Made(start, inside);
            if (first.Pieces is [TextPiece { Text: ['☐' or '☑' or '☒', ..] } box, ..])
            {
                // A box to tick takes the place of the bullet.
                mark = mark with { Text = string.Empty };
                first = first with { Pieces = [new TextPiece(box.Text[..1], box.Look with { Font = "Segoe UI Symbol" }), new TabPiece(box.Look), box with { Text = box.Text[1..].TrimStart() }, .. first.Pieces.Skip(1)] };
            }

            to.Add(first with { List = mark, Setting = first.Setting with { First = -room }, Style = list.Ordered ? "List Number" : "List Bullet" });
            var before = to.Count;
            Add(item.Count > 0 && item[0] is Paragraph ? [.. item.Skip(1)] : item, to, inside);
            if (to.Count > before && item.Skip(1).Any(b => b is not ListBlock) && to[^1] is FlowParagraph end)
            {
                to[^1] = end with { After = 6 };
            }
        }

        if (to.Count > 0 && to[^1] is FlowParagraph last && place.Level == 0)
        {
            to[^1] = last with { After = place.After };
        }
    }

    private static void AddCode(CodeBlock code, List<FlowBlock> to, Place place)
    {
        var look = Body with { Font = Code, Size = 9.5f };
        var pieces = new List<Piece>();
        foreach (var line in code.Code.TrimEnd('\n').Split('\n'))
        {
            if (pieces.Count > 0)
            {
                pieces.Add(new LinePiece(look));
            }

            if (line.Length > 0)
            {
                pieces.Add(new TextPiece(line.TrimEnd('\r').Replace("\t", "    ", StringComparison.Ordinal), look));
            }
        }

        to.Add(new FlowParagraph(pieces)
        {
            Setting = new Setting { Side = Side.Left, Left = place.Left + 9, Right = 9, Line = 1.1f },
            End = look,
            Border = Edges.All(new Edge(0.5f, new SKColor(0xE3, 0xE6, 0xEA), Space: 8)),
            Shade = Soft,
            Before = 4,
            After = place.After + 4,
            Style = "Code",
        });
    }

    private void AddTable(Table table, List<FlowBlock> to, Place place)
    {
        var line = new Edge(0.5f, Lines);
        var rows = new List<FlowRow>();
        var held = new Dictionary<int, int>();
        foreach (var row in table.Rows)
        {
            var cells = new List<FlowCell>();
            var column = 0;
            foreach (var cell in row)
            {
                column = Fill(cells, held, column, line);
                var span = Math.Clamp(cell.Columns, 1, 200);
                var tall = Math.Clamp(cell.Rows, 1, table.Rows.Count - rows.Count);
                var blocks = new List<FlowBlock>();
                Add(cell.Content, blocks, new Place(0, 3, Cell: true, Header: cell.Header, Align: cell.Align, Depth: place.Depth + 1));
                if (blocks.Count == 0 || blocks[^1] is not FlowParagraph)
                {
                    blocks.Add(new FlowParagraph([]) { End = Body with { Size = blocks.Count == 0 ? 10 : 1 }, Style = "Table Text" });
                }

                blocks[^1] = (FlowParagraph)blocks[^1] with { After = 0 };
                cells.Add(new FlowCell(blocks) { Columns = span, Rows = tall, Border = Edges.All(line), Shade = cell.Header ? Soft : null, Padding = new SKRect(6, 3.5f, 6, 3.5f) });
                for (var c = column; tall > 1 && c < column + span; c++)
                {
                    held[c] = tall - 1;
                }

                column += span;
            }

            Fill(cells, held, column, line);
            rows.Add(new FlowRow(cells) { Header = rows.All(r => r.Header) && row.Count > 0 && row.All(c => c.Header), KeepTogether = cells.All(c => c.Blocks.Count < 6) });
        }

        if (rows.Count == 0)
        {
            return;
        }

        var rtl = DocumentText.IsRightToLeft(DocumentText.Sample([table], 200));
        to.Add(new FlowTable([], rows) { Fit = true, Indent = place.Left, RightToLeft = rtl });
        to.Add(new FlowParagraph([]) { Setting = new Setting { Rule = LineRule.Exact, Line = place.Cell ? 2 : 12 }, End = Body with { Size = 2 } });
    }

    /// <summary>Puts empty places where cells from the rows above reach down.</summary>
    private static int Fill(List<FlowCell> cells, Dictionary<int, int> held, int column, Edge line)
    {
        while (held.GetValueOrDefault(column) > 0)
        {
            held[column]--;
            cells.Add(new FlowCell([]) { Covered = true, Border = Edges.All(line) });
            column++;
        }

        return column;
    }

    private static List<Piece> Pieces(IReadOnlyList<Inline> content, Look look)
    {
        var pieces = new List<Piece>();
        foreach (var inline in content)
        {
            switch (inline)
            {
                case Run run:
                    var code = run.Style.HasFlag(Style.Code);
                    pieces.Add(new TextPiece(run.Text, look with
                    {
                        Font = code ? Code : look.Font,
                        Size = code ? look.Size * 0.9f : look.Size,
                        Back = code ? new SKColor(0xEE, 0xF0, 0xF3) : null,
                        Bold = look.Bold || run.Style.HasFlag(Style.Bold),
                        Italic = look.Italic || run.Style.HasFlag(Style.Italic),
                        Underline = run.Style.HasFlag(Style.Underline) || run.Link is not null,
                        Strike = run.Style.HasFlag(Style.Strike),
                        Script = run.Style.HasFlag(Style.Superscript) ? Script.Super : run.Style.HasFlag(Style.Subscript) ? Script.Sub : Script.None,
                        Color = run.Link is not null ? Links : look.Color,
                        Link = run.Link,
                    }));
                    break;
                case Break:
                    pieces.Add(new LinePiece(look));
                    break;
                case Picture picture:
                    var (width, height) = picture.Shown(2000);
                    pieces.Add(new PicturePiece(picture.Bytes, width * 0.75f, height * 0.75f, picture.Alt, Link: picture.Link));
                    break;
                case LinkedPicture picture when picture.Alt.Length > 0:
                    pieces.Add(new TextPiece($"[{picture.Alt}]", look with { Italic = true, Color = Quiet }));
                    break;
            }
        }

        return pieces;
    }
}
