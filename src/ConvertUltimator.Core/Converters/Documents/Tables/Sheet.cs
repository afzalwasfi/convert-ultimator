namespace ConvertUltimator.Core.Converters.Documents.Tables;

/// <summary>One page of a workbook as text, the way it is shown.</summary>
/// <param name="Guarded">Cells holding words, not numbers or dates, whose first character could make a spreadsheet run them.</param>
internal sealed record Sheet(string Name, List<string[]> Rows, HashSet<(int Row, int Column)> Guarded)
{
    /// <summary>A cell far out in an empty sheet would otherwise need billions of commas.</summary>
    private const long MostPadding = 20_000_000;

    public int Width { get; } = Rows.Count == 0 ? 0 : Rows.Max(r => r.Length);

    /// <summary>Whether every row can be filled up to the same width.</summary>
    public bool Fills => (long)Width * Rows.Count <= MostPadding;
}
