using ConvertUltimator.Core.Converters.Documents.Layout.Shapes;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Layout;

/// <summary>
/// A text document with everything that decides how its pages look. Readers of Word, OpenDocument, RTF and old Word files make one;
/// <c>FlowPages</c> turns it into pages and the writers turn it into other files. All sizes are points.
/// </summary>
internal sealed record Flow(IReadOnlyList<Section> Sections)
{
    public string? Title { get; init; }

    public string? Author { get; init; }

    /// <summary>Such as "en-GB" or "ur-PK".</summary>
    public string? Language { get; init; }

    /// <summary>Whether left and right pages have their own headers.</summary>
    public bool EvenAndOdd { get; init; }

    /// <summary>The colour behind every page.</summary>
    public SKColor? Paper { get; init; }

    public float DefaultTab { get; init; } = 36;

    /// <summary>Between two paragraphs the larger distance counts, as on web pages, and not both together.</summary>
    public bool LargerGap { get; init; }
}

internal enum SectionStart
{
    NewPage,
    SamePage,
    NewColumn,
    EvenPage,
    OddPage,
}

internal sealed record Section(IReadOnlyList<FlowBlock> Blocks)
{
    public SectionStart Start { get; init; }

    public float PageWidth { get; init; } = 595.3f;

    public float PageHeight { get; init; } = 841.9f;

    public float Top { get; init; } = 72;

    public float Bottom { get; init; } = 72;

    public float Left { get; init; } = 72;

    public float Right { get; init; } = 72;

    /// <summary>From the top of the page to the header, and from the footer to the bottom.</summary>
    public float HeaderAt { get; init; } = 36;

    public float FooterAt { get; init; } = 36;

    /// <summary>Room that always stays between the header and the text, however high the header gets.</summary>
    public float HeaderGap { get; init; }

    public float FooterGap { get; init; }

    /// <summary>The width of each column and the gap after it. Empty for one column as wide as the page allows.</summary>
    public IReadOnlyList<(float Width, float Gap)> Columns { get; init; } = [];

    public bool ColumnLine { get; init; }

    public bool RightToLeft { get; init; }

    /// <summary>The first page has its own header and footer, even if they are empty.</summary>
    public bool FirstIsDifferent { get; init; }

    public IReadOnlyList<FlowBlock>? Header { get; init; }

    public IReadOnlyList<FlowBlock>? FirstHeader { get; init; }

    public IReadOnlyList<FlowBlock>? EvenHeader { get; init; }

    public IReadOnlyList<FlowBlock>? Footer { get; init; }

    public IReadOnlyList<FlowBlock>? FirstFooter { get; init; }

    public IReadOnlyList<FlowBlock>? EvenFooter { get; init; }

    /// <summary>Null to go on counting.</summary>
    public int? FirstNumber { get; init; }

    public NumberKind Numbers { get; init; }

    /// <summary>A line around the page.</summary>
    public Edges? Border { get; init; }
}

internal enum NumberKind
{
    Decimal,
    LowerRoman,
    UpperRoman,
    LowerLetter,
    UpperLetter,
}

/// <param name="Width">0 for no line.</param>
internal sealed record Edge(float Width, SKColor Color, EdgeKind Kind = EdgeKind.Solid, float Space = 0)
{
    public static readonly Edge None = new(0, SKColors.Black);
}

internal enum EdgeKind
{
    Solid,
    Dotted,
    Dashed,
    Double,
}

internal sealed record Edges(Edge Top, Edge Right, Edge Bottom, Edge Left)
{
    public static readonly Edges None = new(Edge.None, Edge.None, Edge.None, Edge.None);

    public static Edges All(Edge edge) => new(edge, edge, edge, edge);
}

internal abstract record FlowBlock;

internal sealed record FlowParagraph(IReadOnlyList<Piece> Pieces) : FlowBlock
{
    /// <summary>Alignment, indents, line height and tabs.</summary>
    public Setting Setting { get; init; } = Setting.Default;

    /// <summary>The look of the paragraph mark, which gives an empty paragraph its height.</summary>
    public Look End { get; init; } = Look.Default;

    public float Before { get; init; }

    public float After { get; init; }

    /// <summary>No room between paragraphs of the same <see cref="Style"/>.</summary>
    public bool Snug { get; init; }

    /// <summary>The name of its style, if it has one.</summary>
    public string? Style { get; init; }

    /// <summary>1 to 9 for headings, 0 for text.</summary>
    public int Heading { get; init; }

    public ListMark? List { get; init; }

    public bool KeepWithNext { get; init; }

    public bool KeepTogether { get; init; }

    /// <summary>Never one single line at the top or bottom of a page.</summary>
    public bool NoLonelyLines { get; init; } = true;

    public bool NewPage { get; init; }

    public Edges? Border { get; init; }

    public SKColor? Shade { get; init; }

    /// <summary>Places that links go to.</summary>
    public IReadOnlyList<string> Names { get; init; } = [];
}

/// <summary>The number or bullet in front of a paragraph. It stands at the start of the first line; the text follows after <see cref="Follow"/>.</summary>
/// <param name="Text">As it is shown: "1.", "iv)", "•". Readers do the counting.</param>
/// <param name="Id">Paragraphs of one list share it, so other formats can keep them together.</param>
internal sealed record ListMark(string Text, Look Look, int Id = 0, int Level = 0, bool Ordered = false, int Number = 0, NumberKind Kind = NumberKind.Decimal, ListFollow Follow = ListFollow.Tab, Side Side = Side.Left);

internal enum ListFollow
{
    Tab,
    Space,
    Nothing,
}

/// <summary>The number of the page, or of all pages. Only pages know it.</summary>
internal sealed record PagePiece(Look Look, bool Total = false, NumberKind? Kind = null) : Piece;

internal sealed record NewPagePiece : Piece;

internal sealed record NewColumnPiece : Piece;

/// <summary>A picture that stands in the text like a letter.</summary>
/// <param name="Crop">Parts to cut off at the left, top, right and bottom, from 0 to 1.</param>
internal sealed record PicturePiece(byte[] Bytes, float Width, float Height, string Alt = "", SKRect Crop = default, string? Link = null, float Turn = 0) : Piece;

/// <summary>A footnote or endnote. Its number stands in the text.</summary>
internal sealed record NotePiece(string Mark, Look Look, IReadOnlyList<FlowBlock> Blocks, bool AtEnd = false) : Piece;

/// <summary>Something with its own place on the page: a picture, a shape or a box with text.</summary>
internal sealed record FloatPiece(float Width, float Height) : Piece
{
    public Reference AcrossFrom { get; init; } = Reference.Column;

    public Reference DownFrom { get; init; } = Reference.Paragraph;

    /// <summary>The distance, used when there is no <see cref="Across"/>.</summary>
    public float X { get; init; }

    public float Y { get; init; }

    /// <summary>Left, middle or right of what it is measured from.</summary>
    public Side? Across { get; init; }

    /// <summary>Top (left), middle or bottom (right) of what it is measured from.</summary>
    public Side? Down { get; init; }

    public Wrap Wrap { get; init; }

    public bool Behind { get; init; }

    /// <summary>Room that text keeps from it: left, top, right and bottom.</summary>
    public SKRect Away { get; init; }

    /// <summary>In degrees, clockwise.</summary>
    public float Turn { get; init; }

    public PicturePiece? Picture { get; init; }

    /// <summary>Draws a shape, given its area. For anything that isn't a picture or a plain box.</summary>
    public Action<DrawnPage, SKRect>? Shape { get; init; }

    public SKColor? Fill { get; init; }

    public Edge? Line { get; init; }

    /// <summary>Text inside the box.</summary>
    public IReadOnlyList<FlowBlock> Blocks { get; init; } = [];

    public SKRect Padding { get; init; } = new(7.2f, 3.6f, 7.2f, 3.6f);

    /// <summary>Top (left), middle or bottom (right).</summary>
    public Side TextAt { get; init; } = Side.Left;

    /// <summary>The box becomes as high as its text.</summary>
    public bool Grows { get; init; }

    /// <summary>It stands in the text like a letter; its place and <see cref="Wrap"/> mean nothing then.</summary>
    public bool InLine { get; init; }

    /// <summary>The DrawingML name of its form, such as "ellipse" or "line", so that it can be written again. Null for a plain box.</summary>
    public string? Preset { get; init; }

    /// <summary>Values of the <see cref="Preset"/> that differ from the usual ones, such as "adj" to 25000.</summary>
    public IReadOnlyDictionary<string, double>? Adjust { get; init; }

    /// <summary>A form drawn point by point, used instead of the <see cref="Preset"/>.</summary>
    public PathOutline? Drawn { get; init; }

    /// <summary>The form is mirrored: for lines that go up instead of down.</summary>
    public bool FlipX { get; init; }

    public bool FlipY { get; init; }

    /// <summary>Things that move and turn with it. <see cref="X"/> and <see cref="Y"/> of each count from its top left corner.</summary>
    public IReadOnlyList<FloatPiece> Parts { get; init; } = [];
}

internal enum Reference
{
    Page,
    Margin,
    Column,
    Paragraph,
}

internal enum Wrap
{
    /// <summary>Text goes under or over it.</summary>
    None,

    /// <summary>Text goes around it.</summary>
    Around,

    /// <summary>Text stops above it and goes on below.</summary>
    Above,
}

internal sealed record FlowTable(IReadOnlyList<float> Columns, IReadOnlyList<FlowRow> Rows) : FlowBlock
{
    /// <summary>From the left edge of the text.</summary>
    public float Indent { get; init; }

    public Side Side { get; init; } = Side.Left;

    /// <summary>The first column is on the right.</summary>
    public bool RightToLeft { get; init; }

    /// <summary>The widths are only a wish: columns are fitted to what is in them.</summary>
    public bool Fit { get; init; }

    /// <summary>Text goes around it, and it stands at this place.</summary>
    public FloatPiece? Float { get; init; }

    public float Gap { get; init; }
}

internal sealed record FlowRow(IReadOnlyList<FlowCell> Cells)
{
    /// <summary>At least, or exactly when <see cref="Exact"/>.</summary>
    public float Height { get; init; }

    public bool Exact { get; init; }

    /// <summary>Repeated at the top of every page.</summary>
    public bool Header { get; init; }

    public bool KeepTogether { get; init; }

    /// <summary>Columns left empty before the first cell.</summary>
    public int Skip { get; init; }
}

/// <summary>A cell that goes on from the row above is not listed again; it has <see cref="Rows"/> set in the row where it starts, and later rows have a <see cref="Covered"/> cell in its place.</summary>
internal sealed record FlowCell(IReadOnlyList<FlowBlock> Blocks)
{
    public int Columns { get; init; } = 1;

    public int Rows { get; init; } = 1;

    public bool Covered { get; init; }

    public Edges Border { get; init; } = Edges.None;

    public SKColor? Shade { get; init; }

    public SKRect Padding { get; init; } = new(5.4f, 0, 5.4f, 0);

    /// <summary>Top (left), middle or bottom (right).</summary>
    public Side TextAt { get; init; } = Side.Left;

    /// <summary>In degrees, clockwise: 90 or 270 for text on its side.</summary>
    public float Turn { get; init; }
}
