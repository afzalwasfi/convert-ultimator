namespace ConvertUltimator.Core.Converters.Documents.Sheets;

/// <summary>Finds the cells a chart shows, for files that don't keep the numbers with the chart.</summary>
internal static class ChartCells
{
    private const int Most = 100_000;

    /// <param name="formula">Such as 'My sheet'!$B$2:$B$9, several in brackets with commas between them, or a name.</param>
    /// <returns>A number or text for each cell, null for empty ones; or null when there is no such place.</returns>
    public static IReadOnlyList<object?>? Find(Workbook book, string formula)
    {
        if (Place(book, formula) is not var (sheet, places))
        {
            return null;
        }

        var found = new List<object?>();
        var end = sheet.Rows.Count == 0 ? -1 : sheet.Rows[^1].Index;
        foreach (var area in PrintNames.Areas(places))
        {
            for (var r = area.Row; r <= Math.Min(area.LastRow, end); r++)
            {
                for (var c = area.Column; c <= area.LastColumn && found.Count < Most; c++)
                {
                    found.Add(sheet.Cell(r, c) switch
                    {
                        { Kind: CellKind.Number } cell => cell.Number,
                        { Kind: CellKind.Text } cell => cell.Text,
                        _ => null,
                    });
                }
            }
        }

        return found;
    }

    /// <summary>The first cell of the place, for how its number looks.</summary>
    public static SheetCell? First(Workbook book, string formula) => Place(book, formula) is var (sheet, places) && PrintNames.Areas(places).Take(1).ToList() is [var area] ? sheet.Cell(area.Row, area.Column) : null;

    private static (WorkSheet Sheet, string Places)? Place(Workbook book, string formula)
    {
        formula = formula.Trim().TrimStart('(').TrimEnd(')');
        var last = formula[(formula.LastIndexOf('!') + 1)..];
        if (book.Names.Find(n => n.Name.Equals(last, StringComparison.OrdinalIgnoreCase)) is { } name)
        {
            formula = name.Formula;
        }

        var cut = formula.IndexOf('!');
        if (cut < 1)
        {
            return null;
        }

        var called = formula[..cut].Trim('\'').Replace("''", "'", StringComparison.Ordinal);
        if (book.Sheets.Find(s => s.Name.Equals(called, StringComparison.OrdinalIgnoreCase)) is not { } sheet)
        {
            return null;
        }

        return (sheet, formula);
    }
}
