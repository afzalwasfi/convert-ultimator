using ConvertUltimator.Core.Converters.Documents.TextFiles;

namespace ConvertUltimator.Core.Converters.Documents.Office;

/// <summary>The rows of a web page that was saved under an Excel name: its tables one after another, with the text between them.</summary>
internal static class PageRows
{
    private const int MostColumns = 16_384;

    public static IEnumerable<string[]> Of(Document page) => Of(page.Blocks);

    private static IEnumerable<string[]> Of(IEnumerable<Block> blocks)
    {
        foreach (var block in blocks)
        {
            switch (block)
            {
                case Table table:
                    foreach (var row in Rows(table))
                    {
                        yield return row;
                    }

                    break;
                case ListBlock list:
                    foreach (var row in list.Items.SelectMany(Of))
                    {
                        yield return row;
                    }

                    break;
                case Quote quote:
                    foreach (var row in Of(quote.Content))
                    {
                        yield return row;
                    }

                    break;
                default:
                    if (Text([block]) is { Length: > 0 } text)
                    {
                        yield return [text];
                    }

                    break;
            }
        }
    }

    private static IEnumerable<string[]> Rows(Table table)
    {
        // Cells that reach down push the cells of the next rows aside.
        var taken = new Dictionary<int, int>();
        foreach (var row in table.Rows)
        {
            var cells = new List<string>();
            foreach (var cell in row)
            {
                Skip();
                for (var c = 0; c < Math.Max(1, cell.Columns) && cells.Count < MostColumns; c++)
                {
                    if (cell.Rows > 1)
                    {
                        taken[cells.Count] = cell.Rows;
                    }

                    cells.Add(c == 0 ? Text(cell.Content) : string.Empty);
                }
            }

            Skip();
            foreach (var column in taken.Keys.ToList())
            {
                if (--taken[column] <= 0)
                {
                    taken.Remove(column);
                }
            }

            yield return [.. cells];

            void Skip()
            {
                while (taken.ContainsKey(cells.Count) && cells.Count < MostColumns)
                {
                    cells.Add(string.Empty);
                }
            }
        }
    }

    private static string Text(IEnumerable<Block> blocks) => PlainText.Write(new Document([.. blocks])).Trim();
}
