using ConvertUltimator.Core.Converters.Documents.TextFiles;

namespace ConvertUltimator.Core.Converters.Documents.Tables;

internal static class SheetPages
{
    /// <summary>A browser needs minutes for a table larger than this.</summary>
    private const long MostCells = 2_000_000;

    /// <summary>Sheets as tables, each under its name when there are several.</summary>
    public static Document Read(IReadOnlyList<Sheet> sheets, string title, CancellationToken ct)
    {
        if (sheets.Sum(s => (long)s.Rows.Count * s.Width) > MostCells)
        {
            throw new ConversionException("This table is too large for a web page or Markdown, so choose CSV or Excel instead.");
        }

        var blocks = new List<Block>();
        foreach (var sheet in sheets)
        {
            if (sheets.Count > 1)
            {
                blocks.Add(new Heading(2, [new TextFiles.Run(sheet.Name)]));
            }

            var rows = new List<IReadOnlyList<Cell>>();
            foreach (var row in sheet.Rows.Where(r => r.Any(c => c.Length > 0)))
            {
                ct.ThrowIfCancellationRequested();
                rows.Add([.. Enumerable.Range(0, sheet.Width).Select(c => Cell(c < row.Length ? row[c] : string.Empty, rows.Count == 0))]);
            }

            if (rows.Count > 0)
            {
                blocks.Add(new Table(rows));
            }
        }

        return new Document(blocks, title);
    }

    private static Cell Cell(string text, bool header)
    {
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        var number = !header && double.TryParse(text.TrimEnd('%'), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out _);
        return new Cell(text.Length == 0 ? [] : [new Paragraph([.. lines.SelectMany((l, i) => i == 0 ? new Inline[] { new TextFiles.Run(l) } : [new Break(), new TextFiles.Run(l)])])], header, Align: number ? Align.Right : Align.None);
    }
}
