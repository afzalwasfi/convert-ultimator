using ConvertUltimator.Core.Converters.Documents.Layout;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Old;

/// <summary>How letters look, the way old Word files and RTF say it: a list of changes, one after the other. Sizes are half points, distances twips (20 to the point).</summary>
internal sealed class LetterState
{
    public string? Font { get; set; }

    /// <summary>For Chinese, Japanese and Korean letters.</summary>
    public string? FarFont { get; set; }

    /// <summary>For Arabic, Urdu, Hebrew and the like, which also have a size, weight and slant of their own.</summary>
    public string? BiFont { get; set; }

    public int Size { get; set; } = 20;

    public int BiSize { get; set; } = 20;

    public bool Bold { get; set; }

    public bool Italic { get; set; }

    public bool BiBold { get; set; }

    public bool BiItalic { get; set; }

    public bool Underline { get; set; }

    public bool Strike { get; set; }

    public bool Caps { get; set; }

    public bool SmallCaps { get; set; }

    public bool Hidden { get; set; }

    /// <summary>Removed while changes were tracked.</summary>
    public bool Deleted { get; set; }

    public bool RightToLeft { get; set; }

    /// <summary>Null for the colour that is easy to read on what is behind.</summary>
    public SKColor? Color { get; set; }

    public SKColor? Highlight { get; set; }

    public SKColor? Shade { get; set; }

    public Script Script { get; set; }

    public int Rise { get; set; }

    public int Spacing { get; set; }

    public int Stretch { get; set; } = 100;

    /// <summary>The letter stands for something else, such as a picture or a note.</summary>
    public bool Special { get; set; }

    public int PictureAt { get; set; } = -1;

    public bool IsData { get; set; }

    public bool IsObject { get; set; }

    /// <summary>A letter from a font of signs.</summary>
    public (string Font, char Letter)? Symbol { get; set; }

    public int Style { get; set; } = -1;

    public LetterState Copy() => (LetterState)MemberwiseClone();
}

internal sealed class ParagraphState
{
    public Side Side { get; set; } = Side.Start;

    /// <summary>The side was given as left or right on the paper, not as start or end.</summary>
    public bool RightToLeft { get; set; }

    /// <summary>At the start and the end of the lines: left and right, or the other way round for right to left text.</summary>
    public int Start { get; set; }

    public int End { get; set; }

    public int First { get; set; }

    public int Before { get; set; }

    public int After { get; set; }

    public bool AutoBefore { get; set; }

    public bool AutoAfter { get; set; }

    /// <summary>In 240ths of a line when <see cref="Multiple"/>, otherwise twips and exact when negative.</summary>
    public int Line { get; set; } = 240;

    public bool Multiple { get; set; } = true;

    public SortedDictionary<int, TabStop> Tabs { get; private set; } = [];

    public bool KeepWithNext { get; set; }

    public bool KeepTogether { get; set; }

    public bool NewPage { get; set; }

    public bool NoLonelyLines { get; set; }

    public bool Snug { get; set; }

    public Edge? Top { get; set; }

    public Edge? Left { get; set; }

    public Edge? Bottom { get; set; }

    public Edge? Right { get; set; }

    public SKColor? Shade { get; set; }

    /// <summary>0 to 8 for headings, 9 for text.</summary>
    public int Outline { get; set; } = 9;

    /// <summary>How many tables it is in.</summary>
    public int Depth { get; set; }

    public bool InTable { get; set; }

    public bool RowEnd { get; set; }

    public bool InnerCell { get; set; }

    public bool InnerRowEnd { get; set; }

    /// <summary>0 for no list.</summary>
    public int List { get; set; }

    public int Level { get; set; }

    public int Style { get; set; }

    /// <summary>Null unless the paragraph stands in a frame of its own.</summary>
    public FrameState? Frame { get; set; }

    public ParagraphState Copy()
    {
        var copy = (ParagraphState)MemberwiseClone();
        copy.Tabs = new SortedDictionary<int, TabStop>(Tabs);
        copy.Frame = Frame is null ? null : Frame with { };
        return copy;
    }

    public FrameState InFrame() => Frame ??= new FrameState();
}

/// <summary>A place on the page for a paragraph or table that text flows around.</summary>
internal sealed record FrameState
{
    public Reference AcrossFrom { get; set; } = Reference.Column;

    public Reference DownFrom { get; set; } = Reference.Margin;

    /// <summary>Twips, or one of the special values for left, middle and right.</summary>
    public int X { get; set; }

    public int Y { get; set; }

    public int Width { get; set; }

    /// <summary>Exact when negative.</summary>
    public int Height { get; set; }

    public int AwayX { get; set; }

    public int AwayY { get; set; }

    /// <summary>Lines a big first letter is high.</summary>
    public int DropLines { get; set; }

    public bool NoWrap { get; set; }

    /// <summary>Whether it stands anywhere else than in the text.</summary>
    public bool Placed { get; set; }

    public static (float At, Side? Side) Across(int x) => x switch
    {
        0 => (0, Side.Left),
        -4 => (0, Side.Center),
        -8 or -16 => (0, Side.Right),
        -12 => (0, Side.Left),
        _ => (x / 20f, null),
    };

    public static (float At, Side? Side) Down(int y) => y switch
    {
        -4 or -16 => (0, Side.Left),
        -8 => (0, Side.Center),
        -12 or -20 => (0, Side.Right),
        _ => (y / 20f, null),
    };
}

internal sealed class RowState
{
    public List<CellState> Cells { get; } = [];

    /// <summary>Where the row starts, from the edge of the text.</summary>
    public int Left { get; set; }

    /// <summary>Where the text of the first cell starts, if the row says that.</summary>
    public int? TextAt { get; set; }

    public int Gap { get; set; } = 108;

    /// <summary>Exact when negative.</summary>
    public int Height { get; set; }

    public bool Header { get; set; }

    public bool KeepTogether { get; set; }

    public Side Side { get; set; } = Side.Left;

    public bool RightToLeft { get; set; }

    public bool Fit { get; set; }

    public Edge? Top { get; set; }

    public Edge? Right { get; set; }

    public Edge? Bottom { get; set; }

    public Edge? Start { get; set; }

    public Edge? Across { get; set; }

    public Edge? Down { get; set; }

    /// <summary>Room inside every cell: left, top, right, bottom.</summary>
    public int?[] Padding { get; } = new int?[4];

    public FrameState? Frame { get; set; }

    public FrameState InFrame() => Frame ??= new FrameState { DownFrom = Reference.Margin };

    /// <summary>For a row that is like the one before but for what comes now.</summary>
    public RowState Copy()
    {
        var copy = new RowState
        {
            Left = Left,
            TextAt = TextAt,
            Gap = Gap,
            Height = Height,
            Header = Header,
            KeepTogether = KeepTogether,
            Side = Side,
            RightToLeft = RightToLeft,
            Fit = Fit,
            Top = Top,
            Right = Right,
            Bottom = Bottom,
            Start = Start,
            Across = Across,
            Down = Down,
            Frame = Frame is null ? null : Frame with { },
        };
        copy.Cells.AddRange(Cells);
        Padding.CopyTo(copy.Padding, 0);
        return copy;
    }
}

internal enum Merge
{
    None,
    First,
    More,
}

internal sealed class CellState
{
    /// <summary>The far edge, from the same place as <see cref="RowState.Left"/>.</summary>
    public int End { get; set; }

    public Merge Across { get; set; }

    public Merge Down { get; set; }

    public Edge? Top { get; set; }

    public Edge? Right { get; set; }

    public Edge? Bottom { get; set; }

    public Edge? Left { get; set; }

    public SKColor? Shade { get; set; }

    public Side TextAt { get; set; } = Side.Left;

    public float Turn { get; set; }

    public int?[] Padding { get; private set; } = new int?[4];

    public CellState Copy()
    {
        var copy = (CellState)MemberwiseClone();
        copy.Padding = [.. Padding];
        return copy;
    }
}

internal sealed class SectionState
{
    public SectionStart Start { get; set; }

    public int PageWidth { get; set; } = 12240;

    public int PageHeight { get; set; } = 15840;

    public int Left { get; set; } = 1800;

    public int Right { get; set; } = 1800;

    /// <summary>Negative when the header may not push the text down.</summary>
    public int Top { get; set; } = 1440;

    public int Bottom { get; set; } = 1440;

    public int Gutter { get; set; }

    public int HeaderAt { get; set; } = 720;

    public int FooterAt { get; set; } = 720;

    public int Columns { get; set; } = 1;

    public int ColumnGap { get; set; } = 720;

    public bool Even { get; set; } = true;

    /// <summary>For columns that differ.</summary>
    public SortedDictionary<int, (int Width, int Gap)> Each { get; private set; } = [];

    public bool ColumnLine { get; set; }

    public bool FirstIsDifferent { get; set; }

    public bool RightToLeft { get; set; }

    public bool Restart { get; set; }

    public int FirstNumber { get; set; } = 1;

    public NumberKind Numbers { get; set; }

    public bool NotesRestart { get; set; }

    public NumberKind NoteKind { get; set; }

    public NumberKind EndNoteKind { get; set; } = NumberKind.LowerRoman;

    public Edge?[] Border { get; private set; } = new Edge?[4];

    public SectionState Copy()
    {
        var copy = (SectionState)MemberwiseClone();
        copy.Each = new SortedDictionary<int, (int Width, int Gap)>(Each);
        copy.Border = [.. Border];
        return copy;
    }

    public Section Build(IReadOnlyList<FlowBlock> blocks)
    {
        var (width, height) = (Math.Clamp(PageWidth, 1440, 31680 * 2), Math.Clamp(PageHeight, 1440, 31680 * 2));
        var (left, right) = (Math.Max(0, Left + (RightToLeft ? 0 : Gutter)), Math.Max(0, Right + (RightToLeft ? Gutter : 0)));
        if (left + right > width - 720)
        {
            // Nothing would fit between them.
            (left, right) = (Math.Min(left, width / 8), Math.Min(right, width / 8));
        }

        var (top, bottom) = (Math.Abs(Top), Math.Abs(Bottom));
        if (top + bottom > height - 720)
        {
            (top, bottom) = (Math.Min(top, height / 8), Math.Min(bottom, height / 8));
        }

        List<(float Width, float Gap)> columns = [];
        var count = Math.Clamp(Columns, 1, 45);
        if (count > 1)
        {
            var room = width - left - right;
            var same = Math.Max(144, (room - ((count - 1) * Math.Max(0, ColumnGap))) / count);
            for (var i = 0; i < count; i++)
            {
                var (own, gap) = !Even && Each.TryGetValue(i, out var each) && each.Width > 0 ? each : (same, ColumnGap);
                columns.Add((own / 20f, i == count - 1 ? 0 : Math.Max(0, gap) / 20f));
            }
        }

        return new Section(blocks)
        {
            Start = Start,
            PageWidth = width / 20f,
            PageHeight = height / 20f,
            Left = left / 20f,
            Right = right / 20f,
            Top = top / 20f,
            Bottom = bottom / 20f,
            HeaderAt = Math.Clamp(HeaderAt, 0, height / 2) / 20f,
            FooterAt = Math.Clamp(FooterAt, 0, height / 2) / 20f,
            Columns = columns,
            ColumnLine = ColumnLine,
            RightToLeft = RightToLeft,
            FirstIsDifferent = FirstIsDifferent,
            FirstNumber = Restart ? FirstNumber : null,
            Numbers = Numbers,
            Border = Border.Any(b => b is { Width: > 0 }) ? new Edges(Border[0] ?? Edge.None, Border[1] ?? Edge.None, Border[2] ?? Edge.None, Border[3] ?? Edge.None) : null,
        };
    }
}
