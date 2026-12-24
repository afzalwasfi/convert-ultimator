using System.Globalization;
using ConvertUltimator.Core.Converters.Documents.Layout;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Sheets;

internal enum CellKind : byte
{
    Empty,
    Number,
    Text,

    /// <summary>True or false; the number is 1 or 0.</summary>
    Flag,

    /// <summary>The text is the code, such as #DIV/0!.</summary>
    Error,
}

/// <param name="Look">Null when the letters look like the rest of the cell.</param>
internal sealed record RichPart(string Text, Look? Look);

internal sealed record RichText(IReadOnlyList<RichPart> Parts)
{
    public string Text { get; } = string.Concat(Parts.Select(p => p.Text));
}

/// <summary>One cell. Small, because a workbook can have millions.</summary>
/// <param name="Style">A place in <see cref="Workbook.Styles"/>.</param>
/// <param name="Content">A string or a <see cref="RichText"/>.</param>
/// <param name="Formula">In the way Excel writes it, without the equals sign. In curly brackets when it is worked out as an array.</param>
internal readonly record struct SheetCell(int Column, int Style, CellKind Kind = CellKind.Empty, double Number = 0, object? Content = null, string? Formula = null)
{
    public string Text => Content as string ?? (Content as RichText)?.Text ?? string.Empty;

    public RichText? Rich => Content as RichText;
}

/// <summary>Cells are in the order of their columns.</summary>
internal sealed class SheetRow(int index)
{
    public int Index { get; } = index;

    /// <summary>In points, or null when it follows from the text.</summary>
    public float? Height { get; set; }

    public bool Hidden { get; set; }

    /// <summary>For cells that aren't listed, or -1.</summary>
    public int Style { get; set; } = -1;

    public List<SheetCell> Cells { get; } = [];

    public void Set(SheetCell cell)
    {
        if (Cells.Count == 0 || Cells[^1].Column < cell.Column)
        {
            Cells.Add(cell);
            return;
        }

        var at = Find(cell.Column);
        if (at >= 0)
        {
            Cells[at] = cell;
        }
        else
        {
            Cells.Insert(~at, cell);
        }
    }

    /// <summary>The place of the first cell in this column or a later one.</summary>
    public int From(int column) => Find(column) is var at && at >= 0 ? at : ~at;

    /// <returns>Its place, or the opposite of where it would be.</returns>
    public int Find(int column)
    {
        int low = 0, high = Cells.Count - 1;
        while (low <= high)
        {
            var middle = (low + high) / 2;
            var at = Cells[middle].Column;
            if (at == column)
            {
                return middle;
            }

            if (at < column)
            {
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }

        return ~low;
    }
}

/// <param name="Width">In points, or null for the usual width.</param>
internal sealed record ColumnRun(int First, int Last, float? Width, bool Hidden, int Style);

/// <summary>A block of cells; all four are included and count from 0.</summary>
internal readonly record struct CellArea(int Row, int Column, int LastRow, int LastColumn)
{
    public bool Has(int row, int column) => row >= Row && row <= LastRow && column >= Column && column <= LastColumn;

    public bool Meets(CellArea other) => other.Row <= LastRow && other.LastRow >= Row && other.Column <= LastColumn && other.LastColumn >= Column;
}

internal enum Across
{
    /// <summary>Words left, numbers right, true and false in the middle.</summary>
    General,
    Left,
    Center,
    Right,
    Fill,
    Justify,
    CenterAcross,
    Distributed,
}

internal enum Upright
{
    Bottom,
    Top,
    Center,
    Justify,
}

internal enum LineKind : byte
{
    None,
    Hair,
    Dotted,
    DashDotDot,
    DashDot,
    Dashed,
    Thin,
    MediumDashDotDot,
    SlantDashDot,
    MediumDashDot,
    MediumDashed,
    Medium,
    Double,
    Thick,
}

internal readonly record struct CellLine(LineKind Kind, SKColor Color)
{
    public float Thick => Kind switch
    {
        LineKind.None => 0,
        LineKind.Hair => 0.25f,
        LineKind.Medium or LineKind.MediumDashed or LineKind.MediumDashDot or LineKind.MediumDashDotDot or LineKind.SlantDashDot => 1.5f,
        LineKind.Thick or LineKind.Double => 2.25f,
        _ => 0.75f,
    };
}

internal sealed record CellStyle
{
    public static readonly CellStyle Default = new();

    public Look Font { get; init; } = Look.Default;

    /// <summary>What the format code says, as in Excel: 0.00, yyyy-mm-dd.</summary>
    public string Format { get; init; } = NumberCode.General;

    public SKColor? Fill { get; init; }

    public CellLine Left { get; init; }

    public CellLine Right { get; init; }

    public CellLine Top { get; init; }

    public CellLine Bottom { get; init; }

    /// <summary>From the top left to the bottom right.</summary>
    public CellLine Falling { get; init; }

    /// <summary>From the bottom left to the top right.</summary>
    public CellLine Rising { get; init; }

    public Across Across { get; init; }

    public Upright Upright { get; init; }

    public bool Wrap { get; init; }

    public bool Shrink { get; init; }

    /// <summary>Degrees against the clock, -90 to 90.</summary>
    public int Turn { get; init; }

    /// <summary>Letters stand under each other.</summary>
    public bool Stacked { get; init; }

    public int Indent { get; init; }

    /// <summary>Null follows the text.</summary>
    public bool? RightToLeft { get; init; }

    public bool HasLines => Left.Kind != LineKind.None || Right.Kind != LineKind.None || Top.Kind != LineKind.None || Bottom.Kind != LineKind.None || Falling.Kind != LineKind.None || Rising.Kind != LineKind.None;

    /// <summary>Whether an empty cell with this style can be seen.</summary>
    public bool Shows => HasLines || (Fill is { } fill && fill != SKColors.White);
}

/// <summary>Changes a style where a rule or table style asks for it; null leaves it as it is.</summary>
internal sealed record StylePatch
{
    public bool? Bold { get; init; }

    public bool? Italic { get; init; }

    public bool? Underline { get; init; }

    public bool? Strike { get; init; }

    public SKColor? Color { get; init; }

    public SKColor? Fill { get; init; }

    public CellLine? Left { get; init; }

    public CellLine? Right { get; init; }

    public CellLine? Top { get; init; }

    public CellLine? Bottom { get; init; }

    /// <summary>Lines between the cells of a table.</summary>
    public CellLine? Within { get; init; }

    public CellLine? Beside { get; init; }

    public string? Format { get; init; }

    public CellStyle Apply(CellStyle style) => style with
    {
        Font = Bold is null && Italic is null && Underline is null && Strike is null && Color is null ? style.Font : style.Font with
        {
            Bold = Bold ?? style.Font.Bold,
            Italic = Italic ?? style.Font.Italic,
            Underline = Underline ?? style.Font.Underline,
            Strike = Strike ?? style.Font.Strike,
            Color = Color ?? style.Font.Color,
        },
        Fill = Fill ?? style.Fill,
        Left = Left ?? style.Left,
        Right = Right ?? style.Right,
        Top = Top ?? style.Top,
        Bottom = Bottom ?? style.Bottom,
        Format = Format ?? style.Format,
    };

    /// <summary>This one first, and what it leaves open from the other.</summary>
    public StylePatch Over(StylePatch? other) => other is null ? this : new StylePatch
    {
        Bold = Bold ?? other.Bold,
        Italic = Italic ?? other.Italic,
        Underline = Underline ?? other.Underline,
        Strike = Strike ?? other.Strike,
        Color = Color ?? other.Color,
        Fill = Fill ?? other.Fill,
        Left = Left ?? other.Left,
        Right = Right ?? other.Right,
        Top = Top ?? other.Top,
        Bottom = Bottom ?? other.Bottom,
        Within = Within ?? other.Within,
        Beside = Beside ?? other.Beside,
        Format = Format ?? other.Format,
    };
}

internal enum RuleKind
{
    /// <summary>Compares the cell with one or two formulas.</summary>
    Compare,
    Formula,
    Scale,
    Bar,
    Icons,
    Top,
    Average,
    Double,
    Unique,
    Contains,
    ContainsNot,
    Begins,
    Ends,
    Blank,
    NotBlank,
    Errors,
    NoErrors,
}

internal enum PointKind
{
    Least,
    Most,
    Number,
    Percent,
    Percentile,
    Formula,
}

internal sealed record RulePoint(PointKind Kind, string? Value, SKColor Color = default, bool OrEqual = true);

/// <summary>Conditional formatting.</summary>
internal sealed record Rule(RuleKind Kind, IReadOnlyList<CellArea> Areas, int Priority)
{
    /// <summary>Formulas in the rule are written for this row and column: the corner of everything it covers.</summary>
    public int Row => Areas.Min(a => a.Row);

    public int Column => Areas.Min(a => a.Column);

    public StylePatch? Patch { get; init; }

    public bool Stop { get; init; }

    /// <summary>As in the file: greaterThan, between and so on.</summary>
    public string Operator { get; init; } = string.Empty;

    /// <summary>Written for the top left cell of the first area.</summary>
    public IReadOnlyList<string> Formulas { get; init; } = [];

    public string? Text { get; init; }

    public IReadOnlyList<RulePoint> Points { get; init; } = [];

    public int Rank { get; init; } = 10;

    public bool Percent { get; init; }

    /// <summary>The lowest ones, or below the average.</summary>
    public bool Low { get; init; }

    public bool OrEqual { get; init; }

    /// <summary>How many standard deviations from the average.</summary>
    public int Deviations { get; init; }

    /// <summary>For icons: the name of the set.</summary>
    public string Icons { get; init; } = string.Empty;

    public bool Reverse { get; init; }

    /// <summary>False shows only the bar or icon.</summary>
    public bool ShowValue { get; init; } = true;

    public bool Gradient { get; init; } = true;
}

/// <summary>A table with a style: header, striped rows and so on.</summary>
internal sealed record StyledTable(CellArea Area, string? Style, bool Header, bool Totals, bool RowStripes, bool ColumnStripes, bool FirstColumn, bool LastColumn)
{
    /// <summary>What formulas call it.</summary>
    public string? Name { get; init; }

    public List<string> Columns { get; init; } = [];
}

/// <summary>Where something that floats over the cells is.</summary>
/// <param name="Row">-1 when <paramref name="X"/> and <paramref name="Y"/> count from the top left of the sheet.</param>
/// <param name="X">Points right of the column's left edge.</param>
/// <param name="LastRow">-1 when the size is given.</param>
internal sealed record Anchor(int Row, int Column, float X, float Y, float Width, float Height, int LastRow = -1, int LastColumn = -1, float LastX = 0, float LastY = 0);

internal abstract record SheetItem(Anchor Anchor)
{
    public float Turn { get; init; }

    /// <summary>Items with a higher number lie on top.</summary>
    public int Layer { get; init; }

    public abstract void Draw(DrawnPage page, SKRect area);

    public void DrawTurned(DrawnPage page, SKRect area)
    {
        if (Turn == 0)
        {
            Draw(page, area);
            return;
        }

        page.Save(SKMatrix.CreateRotationDegrees(Turn, area.MidX, area.MidY));
        Draw(page, area);
        page.Restore();
    }
}

/// <param name="Bytes">The file it came from, for writers.</param>
/// <param name="Crop">Parts of the picture that are cut off, 0 to 1.</param>
internal sealed record PictureItem(Anchor Anchor, Drawing Image, byte[] Bytes, SKRect Crop = default) : SheetItem(Anchor)
{
    public override void Draw(DrawnPage page, SKRect area)
    {
        if (Crop == default)
        {
            Image.Draw(page, area);
            return;
        }

        var width = area.Width / Math.Max(0.01f, 1 - Crop.Left - Crop.Right);
        var height = area.Height / Math.Max(0.01f, 1 - Crop.Top - Crop.Bottom);
        page.Clip(area);
        Image.Draw(page, SKRect.Create(area.Left - (Crop.Left * width), area.Top - (Crop.Top * height), width, height));
        page.Restore();
    }
}

internal sealed record PrintSettings
{
    public const float A4Width = 595.28f;
    public const float A4Height = 841.89f;

    public float Width { get; init; } = A4Width;

    public float Height { get; init; } = A4Height;

    public bool Landscape { get; init; }

    /// <summary>The file says which way the paper goes, so the app must not turn it.</summary>
    public bool DirectionKnown { get; init; }

    public float Left { get; init; } = 50.4f;

    public float Right { get; init; } = 50.4f;

    public float Top { get; init; } = 54;

    public float Bottom { get; init; } = 54;

    /// <summary>From the top of the paper.</summary>
    public float HeaderAt { get; init; } = 21.6f;

    public float FooterAt { get; init; } = 21.6f;

    /// <summary>1 for full size.</summary>
    public float Scale { get; init; } = 1;

    public bool Fit { get; init; }

    /// <summary>In how many pages it has to fit; 0 for any number.</summary>
    public int FitWide { get; init; } = 1;

    public int FitTall { get; init; } = 1;

    /// <summary>Pages go to the right first, then down.</summary>
    public bool OverFirst { get; init; }

    public bool CenterAcross { get; init; }

    public bool CenterDown { get; init; }

    public bool Gridlines { get; init; }

    public bool Headings { get; init; }

    /// <summary>Rows that start a page.</summary>
    public IReadOnlyList<int> RowBreaks { get; init; } = [];

    public IReadOnlyList<int> ColumnBreaks { get; init; } = [];

    public IReadOnlyList<CellArea> Areas { get; init; } = [];

    /// <summary>Rows that come back on every page, first and last.</summary>
    public (int First, int Last)? TitleRows { get; init; }

    public (int First, int Last)? TitleColumns { get; init; }

    /// <summary>Written as in Excel: &amp;L, &amp;C and &amp;R start the parts, &amp;P is the page number.</summary>
    public string? Header { get; init; }

    public string? Footer { get; init; }

    public string? EvenHeader { get; init; }

    public string? EvenFooter { get; init; }

    public string? FirstHeader { get; init; }

    public string? FirstFooter { get; init; }

    public bool EvenDiffers { get; init; }

    public bool FirstDiffers { get; init; }

    public int? FirstPage { get; init; }

    /// <summary>Whether headers get smaller together with the cells.</summary>
    public bool HeaderScales { get; init; } = true;

    /// <summary>Whether someone chose how it should be cut into pages. If not, the app may choose.</summary>
    public bool Chosen => Fit || Scale != 1 || Areas.Count > 0 || RowBreaks.Count > 0 || ColumnBreaks.Count > 0;
}

/// <summary>One sheet of a workbook. Rows are in order and only there when something is in them.</summary>
internal sealed class WorkSheet(string name)
{
    public const int MostRows = 1_048_576;
    public const int MostColumns = 16_384;

    public string Name { get; set; } = name;

    public bool Hidden { get; set; }

    public List<SheetRow> Rows { get; } = [];

    /// <summary>In order, without overlaps.</summary>
    public List<ColumnRun> Columns { get; } = [];

    public float DefaultWidth { get; set; } = 48;

    public float DefaultHeight { get; set; } = 15;

    /// <summary>Rows without a height of their own have the default one, whatever is in them.</summary>
    public bool FixedHeight { get; set; }

    /// <summary>Rows that aren't listed are hidden.</summary>
    public bool RowsHidden { get; set; }

    public List<CellArea> Merges { get; } = [];

    /// <summary>A web address, or #Sheet!A1.</summary>
    public List<(CellArea Area, string Target)> Links { get; } = [];

    public List<SheetItem> Items { get; } = [];

    public List<Rule> Rules { get; } = [];

    public List<StyledTable> Tables { get; } = [];

    public PrintSettings Print { get; set; } = new();

    public int FrozenRows { get; set; }

    public int FrozenColumns { get; set; }

    public bool Gridlines { get; set; } = true;

    public bool ShowZeros { get; set; } = true;

    /// <summary>Column A is on the right.</summary>
    public bool RightToLeft { get; set; }

    public SKColor? Tab { get; set; }

    /// <summary>Only for reading: <see cref="Row"/> makes one.</summary>
    public SheetRow? Find(int index)
    {
        var at = Place(index);
        return at >= 0 ? Rows[at] : null;
    }

    public SheetRow Row(int index)
    {
        if (Rows.Count == 0 || Rows[^1].Index < index)
        {
            Rows.Add(new SheetRow(index));
            return Rows[^1];
        }

        var at = Place(index);
        if (at < 0)
        {
            at = ~at;
            Rows.Insert(at, new SheetRow(index));
        }

        return Rows[at];
    }

    public SheetCell? Cell(int row, int column) => Find(row) is { } line && line.Find(column) is var at and >= 0 ? line.Cells[at] : null;

    /// <summary>The place of the row, or the opposite of where it would be.</summary>
    public int Place(int index)
    {
        int low = 0, high = Rows.Count - 1;
        while (low <= high)
        {
            var middle = (low + high) / 2;
            var at = Rows[middle].Index;
            if (at == index)
            {
                return middle;
            }

            if (at < index)
            {
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }

        return ~low;
    }

    public ColumnRun? Column(int index)
    {
        int low = 0, high = Columns.Count - 1;
        while (low <= high)
        {
            var middle = (low + high) / 2;
            if (Columns[middle].First > index)
            {
                high = middle - 1;
            }
            else if (Columns[middle].Last < index)
            {
                low = middle + 1;
            }
            else
            {
                return Columns[middle];
            }
        }

        return null;
    }

    /// <summary>0 for a hidden column.</summary>
    public float WidthOf(int column) => Column(column) is { } run ? run.Hidden ? 0 : run.Width ?? DefaultWidth : DefaultWidth;

    /// <summary>After reading: puts columns in order and drops overlaps, which damaged files can have.</summary>
    public void Tidy()
    {
        var all = Columns.Where(c => c.First >= 0 && c.First <= c.Last && c.First < MostColumns).OrderBy(c => c.First).ToList();
        Columns.Clear();
        var next = 0;
        foreach (var run in all.Where(r => r.Last >= next || Columns.Count == 0))
        {
            Columns.Add(run with { First = Math.Max(run.First, next), Last = Math.Min(run.Last, MostColumns - 1) });
            next = Columns[^1].Last + 1;
        }

        Merges.RemoveAll(m => m.Row < 0 || m.Column < 0 || m.LastRow < m.Row || m.LastColumn < m.Column || (m.Row == m.LastRow && m.Column == m.LastColumn));
    }
}

/// <param name="Sheet">The place of the sheet it belongs to, or null for the whole workbook.</param>
internal sealed record DefinedName(string Name, string Formula, int? Sheet, bool Hidden);

internal sealed class Workbook
{
    private readonly Dictionary<CellStyle, int> _known = [];

    public Workbook() => Style(CellStyle.Default);

    public List<WorkSheet> Sheets { get; } = [];

    /// <summary>The first one is used where nothing else is said.</summary>
    public List<CellStyle> Styles { get; } = [];

    public List<DefinedName> Names { get; } = [];

    public bool From1904 { get; set; }

    /// <summary>The widest digit of the usual font in pixels: Excel counts the width of columns in it.</summary>
    public int Digit { get; set; } = 7;

    /// <summary>The theme as Excel wrote it, for charts that are kept as they were.</summary>
    public byte[]? Theme { get; set; }

    public string? Title { get; set; }

    public string? Author { get; set; }

    /// <summary>How numbers and dates look on this computer, as in Excel.</summary>
    public CultureInfo Culture { get; set; } = CultureInfo.CurrentCulture;

    /// <summary>For readers, before any other style: what cells look like when nothing is said.</summary>
    public void Usual(CellStyle style)
    {
        Styles.Clear();
        _known.Clear();
        Style(style);
    }

    /// <returns>The place of an equal style, added if it is new.</returns>
    public int Style(CellStyle style)
    {
        if (!_known.TryGetValue(style, out var at))
        {
            _known[style] = at = Styles.Count;
            Styles.Add(style);
        }

        return at;
    }

    /// <summary>What a cell shows with this format code.</summary>
    public ShownText Show(in SheetCell cell, string format) => cell.Kind switch
    {
        CellKind.Number => NumberCode.Get(format).Show(cell.Number, From1904, Culture),
        CellKind.Text => NumberCode.Get(format).Show(cell.Text),
        CellKind.Flag => new ShownText(cell.Number != 0 ? "TRUE" : "FALSE"),
        CellKind.Error => new ShownText(cell.Text),
        _ => new ShownText(string.Empty),
    };

    public CellStyle StyleAt(int index) => index >= 0 && index < Styles.Count ? Styles[index] : Styles[0];

    /// <summary>The style of a place without a cell of its own.</summary>
    public static int StyleOf(WorkSheet sheet, SheetRow? row, int column) => row is { Style: >= 0 } ? row.Style : sheet.Column(column)?.Style ?? 0;
}

/// <summary>Sizes and names as Excel counts them.</summary>
internal static class CellUnits
{
    public const float PointsForPixel = 0.75f;

    /// <summary>The widest digit in whole pixels.</summary>
    public static int Digit(Look font)
    {
        using var sized = new SKFont(FontBook.Find(font.Font, font.Bold, font.Italic), font.Size / PointsForPixel) { LinearMetrics = true, Hinting = SKFontHinting.None };
        return Math.Clamp((int)MathF.Round(sized.GetGlyphWidths("0123456789").DefaultIfEmpty(7).Max()), 1, 200);
    }

    /// <summary>The height Excel gives a row with one line of this font.</summary>
    public static float LineHeight(Look font)
    {
        using var sized = new SKFont(FontBook.Find(font.Font, font.Bold, font.Italic), font.Size / PointsForPixel) { LinearMetrics = true, Hinting = SKFontHinting.None };
        var m = sized.Metrics;
        return Math.Min(409, (MathF.Round(m.Descent - m.Ascent + Math.Max(0, m.Leading)) + 2) * PointsForPixel);
    }

    /// <param name="width">As in files: digits, with the room around the text included.</param>
    public static float Points(double width, int digit) => (float)(Math.Truncate(((256 * Math.Clamp(width, 0, 1000)) + Math.Truncate(128d / digit)) / 256 * digit) * PointsForPixel);

    public static double Characters(float points, int digit) => Math.Round(Math.Truncate((points / PointsForPixel / digit * 256) + 0.5) / 256, 6);

    /// <summary>The usual width when a file only gives the number of letters.</summary>
    public static float DefaultPoints(double letters, int digit) => (float)(Math.Ceiling(((letters * digit) + 5) / 8) * 8 * PointsForPixel);

    public static string ColumnName(int column)
    {
        Span<char> letters = stackalloc char[8];
        var at = letters.Length;
        for (var n = column + 1; n > 0 && at > 0; n = (n - 1) / 26)
        {
            letters[--at] = (char)('A' + ((n - 1) % 26));
        }

        return letters[at..].ToString();
    }

    public static string Name(int row, int column) => ColumnName(column) + (row + 1).ToString(CultureInfo.InvariantCulture);

    public static string Name(CellArea area) => area.Row == area.LastRow && area.Column == area.LastColumn ? Name(area.Row, area.Column) : Name(area.Row, area.Column) + ":" + Name(area.LastRow, area.LastColumn);

    /// <summary>B3, $B$3, B3:D9, B:D or 3:9, without a sheet name.</summary>
    public static CellArea? Area(ReadOnlySpan<char> text)
    {
        text = text.Trim();
        var colon = text.IndexOf(':');
        var first = Part(colon < 0 ? text : text[..colon]);
        var last = colon < 0 ? first : Part(text[(colon + 1)..]);
        if (first is not { } a || last is not { } b || (colon < 0 && (a.Row < 0 || a.Column < 0)))
        {
            return null;
        }

        int row = a.Row < 0 ? 0 : a.Row, lastRow = b.Row < 0 ? WorkSheet.MostRows - 1 : b.Row, column = a.Column < 0 ? 0 : a.Column, lastColumn = b.Column < 0 ? WorkSheet.MostColumns - 1 : b.Column;
        return new CellArea(Math.Min(row, lastRow), Math.Min(column, lastColumn), Math.Max(row, lastRow), Math.Max(column, lastColumn));
    }

    private static (int Row, int Column)? Part(ReadOnlySpan<char> text)
    {
        int column = 0, row = 0, at = 0;
        while (at < text.Length && (text[at] == '$' || char.IsAsciiLetter(text[at])))
        {
            if (text[at] != '$')
            {
                column = (column * 26) + (char.ToUpperInvariant(text[at]) - 'A' + 1);
                if (column > WorkSheet.MostColumns)
                {
                    return null;
                }
            }

            at++;
        }

        for (; at < text.Length; at++)
        {
            if (!char.IsAsciiDigit(text[at]))
            {
                return null;
            }

            row = (row * 10) + (text[at] - '0');
            if (row > WorkSheet.MostRows)
            {
                return null;
            }
        }

        return row == 0 && column == 0 ? null : (row - 1, column - 1);
    }
}
