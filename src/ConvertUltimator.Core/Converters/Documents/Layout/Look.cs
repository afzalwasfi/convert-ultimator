using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Layout;

internal enum Script
{
    None,
    Super,
    Sub,
}

internal enum Case
{
    AsIs,
    Upper,
    Small,
}

/// <summary>How letters look. All sizes are points, 72 to the inch.</summary>
internal sealed record Look
{
    public static readonly Look Default = new();

    public string Font { get; init; } = FontBook.Default;

    public float Size { get; init; } = 11;

    public SKColor Color { get; init; } = SKColors.Black;

    public bool Bold { get; init; }

    public bool Italic { get; init; }

    public bool Underline { get; init; }

    public bool Strike { get; init; }

    /// <summary>The colour behind the letters.</summary>
    public SKColor? Back { get; init; }

    public Script Script { get; init; }

    public Case Case { get; init; }

    /// <summary>How far above the line, or below it when negative.</summary>
    public float Rise { get; init; }

    /// <summary>Extra room after each letter.</summary>
    public float Spacing { get; init; }

    /// <summary>1 for letters of normal width.</summary>
    public float Stretch { get; init; } = 1;

    /// <summary>A web or mail address, or #name for a place in the document.</summary>
    public string? Link { get; init; }
}

internal abstract record Piece;

internal sealed record TextPiece(string Text, Look Look) : Piece;

internal sealed record TabPiece(Look Look) : Piece;

/// <summary>A new line in the same paragraph.</summary>
internal sealed record LinePiece(Look Look) : Piece;

/// <summary>Something that stands in the line like a letter, such as a picture.</summary>
/// <param name="Below">How much of the height is under the line.</param>
/// <param name="Draw">Gets the top left corner.</param>
internal sealed record BoxPiece(float Width, float Height, float Below, Action<DrawnPage, float, float> Draw) : Piece;

/// <summary>Nothing to see: remembers a place in the text, such as where a footnote belongs.</summary>
internal sealed record MarkPiece(object Tag) : Piece;

internal enum TabKind
{
    Left,
    Center,
    Right,
    Decimal,
}

/// <param name="At">Measured from the left edge, before indents.</param>
/// <param name="Leader">Fills the gap, such as the dots in a table of contents.</param>
internal sealed record TabStop(float At, TabKind Kind = TabKind.Left, char? Leader = null);

internal enum LineRule
{
    /// <summary>Times the height of the letters.</summary>
    Multiple,
    AtLeast,
    Exact,
}

internal enum Side
{
    /// <summary>Left, or right for Arabic, Urdu and Hebrew.</summary>
    Start,
    Left,
    Center,
    Right,
    Justify,
}

/// <summary>How the lines of a paragraph are set.</summary>
internal sealed record Setting
{
    public static readonly Setting Default = new();

    public Side Side { get; init; }

    public bool RightToLeft { get; init; }

    public float Left { get; init; }

    public float Right { get; init; }

    /// <summary>Added to the indent of the first line; negative for a hanging one. In a right to left paragraph it counts from the right.</summary>
    public float First { get; init; }

    public LineRule Rule { get; init; }

    public float Line { get; init; } = 1;

    public IReadOnlyList<TabStop> Tabs { get; init; } = [];

    public float DefaultTab { get; init; } = 36;

    /// <summary>In PowerPoint lines are 1.2 times as high as the size of their letters, whatever the font. Null for the height the font asks for.</summary>
    public float? LetterHeight { get; init; }

    /// <summary>False keeps everything on one line however long it is.</summary>
    public bool Wrap { get; init; } = true;
}
