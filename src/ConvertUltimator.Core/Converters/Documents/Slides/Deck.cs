using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Layout.Shapes;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Slides;

/// <summary>
/// A presentation with everything that decides how its slides look. Readers of PowerPoint, OpenDocument and old PowerPoint files make one;
/// <c>DeckPages</c> turns it into pages and the writers turn it into other files. All sizes are points and all values are final:
/// readers work out what comes from masters, layouts and themes.
/// </summary>
internal sealed record Deck(float Width, float Height, IReadOnlyList<Slide> Slides)
{
    public string? Title { get; init; }

    public string? Author { get; init; }

    /// <summary>Such as "en-GB" or "ur-PK".</summary>
    public string? Language { get; init; }
}

/// <param name="Items">Those of the slide itself, from the back to the front.</param>
internal sealed record Slide(IReadOnlyList<SlideItem> Items)
{
    /// <summary>White if there is none.</summary>
    public Paint? Background { get; init; }

    /// <summary>What the slide shows of its master and layout. Drawn first; not part of the slide's text.</summary>
    public IReadOnlyList<SlideItem> Behind { get; init; } = [];

    /// <summary>What the speaker sees, with line breaks between paragraphs.</summary>
    public string? Notes { get; init; }

    /// <summary>Left out of a show, and of the PDF.</summary>
    public bool Hidden { get; init; }

    public string? Name { get; init; }
}

internal enum SlideRole
{
    None,
    Title,
    Subtitle,
    Body,
    Date,
    Footer,
    Number,
}

/// <param name="Place">Where it is on the slide before it is turned, also inside a group.</param>
internal abstract record SlideItem(SKRect Place)
{
    /// <summary>In degrees, clockwise, around its middle.</summary>
    public float Turn { get; init; }

    /// <summary>Mirrored before it is turned. Text isn't mirrored.</summary>
    public bool FlipX { get; init; }

    public bool FlipY { get; init; }

    public string? Name { get; init; }

    /// <summary>A description for people who can't see it.</summary>
    public string? Alt { get; init; }

    /// <summary>A web or mail address, or #slide3 for the third slide.</summary>
    public string? Link { get; init; }

    public SlideRole Role { get; init; }
}

/// <summary>A shape, a line or a text box. A plain text box has neither fill nor line.</summary>
internal sealed record SlideShape(SKRect Place) : SlideItem(Place)
{
    public Outline Outline { get; init; } = Outline.Box;

    public Paint? Fill { get; init; }

    public Pen? Line { get; init; }

    public Shadow? Shadow { get; init; }

    public SlideText? Text { get; init; }
}

internal sealed record SlidePicture(SKRect Place, byte[] Bytes) : SlideItem(Place)
{
    /// <summary>Parts to cut off at the left, top, right and bottom, from 0 to 1; below 0 leaves room.</summary>
    public SKRect Crop { get; init; }

    public Outline Outline { get; init; } = Outline.Box;

    /// <summary>Seen through see-through parts of the picture.</summary>
    public Paint? Fill { get; init; }

    public Pen? Line { get; init; }

    public Shadow? Shadow { get; init; }

    public float Opacity { get; init; } = 1;
}

/// <summary>Its items have places on the slide, not inside the group; the group's turn and flip come on top of theirs.</summary>
internal sealed record SlideGroup(SKRect Place, IReadOnlyList<SlideItem> Items) : SlideItem(Place);

/// <param name="Columns">Their widths.</param>
internal sealed record SlideTable(SKRect Place, IReadOnlyList<float> Columns, IReadOnlyList<SlideRow> Rows) : SlideItem(Place)
{
    /// <summary>The first column is on the right.</summary>
    public bool RightToLeft { get; init; }
}

/// <param name="Height">At least; a row grows with its text.</param>
/// <param name="Cells">One for each column, also where another cell reaches over it.</param>
internal sealed record SlideRow(float Height, IReadOnlyList<SlideCell> Cells);

internal sealed record SlideCell
{
    public SlideText? Text { get; init; }

    public int Columns { get; init; } = 1;

    public int Rows { get; init; } = 1;

    /// <summary>A wider or higher cell reaches over it.</summary>
    public bool Covered { get; init; }

    public Paint? Fill { get; init; }

    public Edges Border { get; init; } = Edges.None;

    /// <summary>From the top left to the bottom right corner.</summary>
    public Edge? Falling { get; init; }

    /// <summary>From the bottom left to the top right corner.</summary>
    public Edge? Rising { get; init; }
}

/// <summary>A chart, or anything else that is drawn by other code.</summary>
/// <param name="Draw">Null when it can't be drawn; its title is shown instead.</param>
internal sealed record SlideChart(SKRect Place, string Title, Action<DrawnPage, SKRect>? Draw) : SlideItem(Place)
{
    /// <summary>The words in it, for text formats.</summary>
    public IReadOnlyList<string> Words { get; init; } = [];
}

internal enum TextFit
{
    /// <summary>Text that is too long sticks out.</summary>
    None,

    /// <summary>The letters were made smaller. Readers give the final sizes.</summary>
    Shrink,

    /// <summary>The shape is as high as its text.</summary>
    Grow,
}

internal sealed record SlideText(IReadOnlyList<SlideParagraph> Paragraphs)
{
    /// <summary>Between the shape and its text: left, top, right and bottom.</summary>
    public SKRect Padding { get; init; } = new(7.2f, 3.6f, 7.2f, 3.6f);

    /// <summary>Top (left), middle or bottom (right).</summary>
    public Side At { get; init; } = Side.Left;

    /// <summary>The text as a whole stands in the middle, whatever the side of its lines.</summary>
    public bool Middle { get; init; }

    public bool Wrap { get; init; } = true;

    public TextFit Fit { get; init; }

    public int Columns { get; init; } = 1;

    public float ColumnGap { get; init; }

    /// <summary>In degrees, clockwise: 90 or 270 for text on its side.</summary>
    public float Turn { get; init; }

    /// <summary>Letters stand upright under each other.</summary>
    public bool Stacked { get; init; }
}

internal sealed record SlideParagraph(IReadOnlyList<Piece> Pieces)
{
    /// <summary>Alignment, indents, line height and tabs.</summary>
    public Setting Setting { get; init; } = Setting.Default;

    /// <summary>Gives an empty paragraph its height.</summary>
    public Look End { get; init; } = Look.Default;

    public float Before { get; init; }

    public float After { get; init; }

    /// <summary>The bullet or number. It stands at <see cref="Setting.First"/>, the text at <see cref="Setting.Left"/>.</summary>
    public ListMark? List { get; init; }

    /// <summary>0 for the outermost.</summary>
    public int Level { get; init; }
}
