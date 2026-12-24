using System.Text;

namespace ConvertUltimator.Core.Converters.Documents.Pdf;

/// <summary>A place on a page in points, measured from the top left corner.</summary>
internal readonly record struct Box(double Left, double Top, double Right, double Bottom)
{
    public double Width => Right - Left;

    public double Height => Bottom - Top;

    public double CenterX => (Left + Right) / 2;

    public double CenterY => (Top + Bottom) / 2;

    public double Area => Math.Max(0, Width) * Math.Max(0, Height);

    public Box Union(Box o) => new(Math.Min(Left, o.Left), Math.Min(Top, o.Top), Math.Max(Right, o.Right), Math.Max(Bottom, o.Bottom));

    public Box Grow(double by) => new(Left - by, Top - by, Right + by, Bottom + by);

    public bool Contains(double x, double y) => x >= Left && x <= Right && y >= Top && y <= Bottom;

    public bool Touches(Box o) => Left <= o.Right && o.Left <= Right && Top <= o.Bottom && o.Top <= Bottom;

    public bool Holds(Box o, double slack) => Grow(slack) is var g && o.Left >= g.Left && o.Right <= g.Right && o.Top >= g.Top && o.Bottom <= g.Bottom;
}

/// <param name="Color">0xRRGGBB, or null for ordinary black text.</param>
/// <param name="Script">1 raised, -1 lowered.</param>
internal sealed record TextStyle(string Font, double Size, bool Bold = false, bool Italic = false, int? Color = null, bool Underline = false, bool Strike = false, int Script = 0, string? Link = null);

internal enum Field
{
    None,
    Page,
    Pages,
}

/// <param name="Note">The footnote this small number points to.</param>
internal sealed record TextRun(string Text, TextStyle Style, Field Field = Field.None, Paragraph? Note = null);

internal enum Align
{
    /// <summary>Left, or right for text that is written from right to left.</summary>
    Start,
    Center,
    End,
    Justify,
}

/// <param name="Position">From the start edge of the column.</param>
/// <param name="Dots">A table of contents line: dots up to a page number.</param>
internal sealed record TabStop(double Position, bool AtEnd = false, bool Dots = false);

/// <param name="Text">As printed: "1.", "(a)" or a bullet.</param>
/// <param name="Pattern">Where the number goes: "%.", "(%)". Empty for a bullet.</param>
internal sealed record ListMarker(string Text, string Pattern, char Kind, int Number, TextStyle Style)
{
    public bool Ordered => Pattern.Length > 0;
}

internal abstract class Block
{
    public Box Box { get; set; }

    /// <summary>White space above, in points.</summary>
    public double Before { get; set; }

    /// <summary>Only used above columns, where a program ignores the space before the first line.</summary>
    public double After { get; set; }
}

internal sealed class Paragraph : Block
{
    /// <summary>Stands for a hyphen at a line end until the whole document is known; it may belong to the word or not.</summary>
    public const char LineHyphen = '\u0001';

    public List<TextRun> Runs { get; set; } = [];

    public Align Align { get; set; }

    public bool Rtl { get; set; }

    /// <summary>1 to 6, or 0 for ordinary text.</summary>
    public int Heading { get; set; }

    /// <summary>From the start edge of the column to the lines after the first.</summary>
    public double Indent { get; set; }

    /// <summary>How far the first line starts after (or, when negative, before) the others.</summary>
    public double FirstLine { get; set; }

    public double LineHeight { get; set; }

    public double Size { get; set; }

    public ListMarker? Marker { get; set; }

    /// <summary>Which list of the document this belongs to, once it is known to be one.</summary>
    public int ListId { get; set; }

    public int ListLevel { get; set; }

    public List<TabStop> Tabs { get; set; } = [];

    /// <summary>Background colour, 0xRRGGBB.</summary>
    public int? Shade { get; set; }

    public int Lines { get; set; } = 1;

    /// <summary>The last line runs up to the edge, so the text may go on in the next column or page.</summary>
    public bool EndsFull { get; set; }

    public string Text => string.Concat(Runs.Select(r => r.Text));

    public bool IsBold => Runs.Count > 0 && Runs.TrueForAll(r => r.Style.Bold || string.IsNullOrWhiteSpace(r.Text));
}

internal sealed class TableCell
{
    public int Column { get; init; }

    public int ColumnSpan { get; set; } = 1;

    /// <summary>0 for a place that is covered by the cell above.</summary>
    public int RowSpan { get; set; } = 1;

    public List<Paragraph> Content { get; set; } = [];

    public int? Fill { get; set; }

    /// <summary>The text stands halfway down the cell.</summary>
    public bool Middle { get; set; }

    public string Text => string.Join('\n', Content.Select(p => (p.Marker is { } m ? m.Text + " " : string.Empty) + p.Text));
}

internal sealed class TableRow
{
    public List<TableCell> Cells { get; init; } = [];

    public double Height { get; set; }

    /// <summary>For tables without a grid: a line printed above this row.</summary>
    public bool LineAbove { get; set; }
}

internal sealed class Table : Block
{
    public List<double> Widths { get; init; } = [];

    public List<TableRow> Rows { get; init; } = [];

    public bool Grid { get; init; }

    public bool LineBelow { get; set; }

    /// <summary>Space between the text and the sides of a cell.</summary>
    public double Padding { get; set; } = 12;

    public bool Rtl { get; set; }

    public int HeaderRows { get; set; }
}

internal sealed class Picture : Block
{
    public byte[]? Data { get; set; }

    /// <summary>"png" or "jpg".</summary>
    public string Kind { get; set; } = "png";

    /// <summary>Lies under text, so it is anchored to the page instead of taking room.</summary>
    public bool Behind { get; init; }

    /// <summary>The whole page, because it has no text to read.</summary>
    public bool WholePage { get; init; }

    /// <summary>Pixels per inch worth keeping when it has to be drawn.</summary>
    public int Dpi { get; init; } = 150;

    public Align Align { get; set; }

    public double Indent { get; set; }
}

/// <summary>Part of a page with one or more columns next to each other.</summary>
internal sealed class Zone
{
    public List<List<Block>> Columns { get; init; } = [];

    /// <summary>Left and right edge of each column.</summary>
    public List<(double Left, double Right)> Edges { get; init; } = [];

    /// <summary>Columns whose first text went on from the one before.</summary>
    public HashSet<int> Joined { get; } = [];

    /// <summary>Where the parts ended that were joined to the text before, for each column.</summary>
    public Dictionary<int, double> JoinedTo { get; } = [];
}

internal sealed class PageLayout
{
    public int Number { get; init; }

    public double Width { get; init; }

    public double Height { get; init; }

    public List<Zone> Zones { get; init; } = [];

    /// <summary>Pictures under the text.</summary>
    public List<Picture> Behind { get; init; } = [];

    /// <summary>The first paragraph was joined to the last one of the page before.</summary>
    public bool Continues { get; set; }

    public bool Scanned { get; init; }

    /// <summary>Clockwise degrees the page was turned to make its text upright.</summary>
    public int Turn { get; init; }

    public IEnumerable<Block> Blocks => Zones.SelectMany(z => z.Columns).SelectMany(c => c);
}

internal sealed class PdfContent
{
    public List<PageLayout> Pages { get; init; } = [];

    public Paragraph? Header { get; set; }

    public Paragraph? Footer { get; set; }

    /// <summary>Distance of the header and footer from the paper edge.</summary>
    public double HeaderTop { get; set; }

    public double FooterBottom { get; set; }

    /// <summary>The first page does not show the header and footer.</summary>
    public bool FirstPageDiffers { get; set; }

    /// <summary>The number printed on the first page when it isn't 1.</summary>
    public int FirstNumber { get; set; } = 1;

    /// <summary>The text area shared by the pages, as distances from the paper edges.</summary>
    public (double Left, double Top, double Right, double Bottom) Margins { get; set; }

    public TextStyle Body { get; set; } = new("Arial", 11);

    public double BodyLineHeight { get; set; } = 13;

    public string? Title { get; set; }

    public string? Author { get; set; }

    public int ScannedPages { get; set; }

    public bool HasRecognisedText { get; set; }

    public IEnumerable<Block> Blocks => Pages.SelectMany(p => p.Blocks);

    public IEnumerable<TextRun> Notes => Blocks.OfType<Paragraph>().SelectMany(p => p.Runs).Where(r => r.Note is not null);

    public IEnumerable<Table> Tables => Blocks.OfType<Table>();
}

internal static class RunList
{
    /// <summary>Adds text, joining it to the last run when it looks the same.</summary>
    public static void Append(this List<TextRun> runs, string text, TextStyle style)
    {
        if (text.Length == 0)
        {
            return;
        }

        if (runs.Count > 0 && runs[^1] is { Field: Field.None, Note: null } last && (last.Style == style || (string.IsNullOrWhiteSpace(text) && !last.Style.Underline && last.Style.Link is null && last.Style.Script == 0)))
        {
            runs[^1] = last with { Text = last.Text + text };
        }
        else
        {
            runs.Add(new TextRun(text, style));
        }
    }

    public static string Plain(this IEnumerable<TextRun> runs)
    {
        var text = new StringBuilder();
        foreach (var run in runs)
        {
            text.Append(run.Text);
        }

        return text.ToString();
    }
}
