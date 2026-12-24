using System.Globalization;
using System.Text;

namespace ConvertUltimator.Core.Converters.Documents.TextFiles;

internal static class PlainText
{
    /// <summary>One paragraph with this many lines is slow to open in Word.</summary>
    private const int MostLines = 200;

    /// <summary>An empty line starts a new paragraph; line ends and spaces inside one are kept.</summary>
    public static Document Read(string text)
    {
        var blocks = new List<Block>();
        var lines = new List<string>();
        foreach (var line in text.ReplaceLineEndings("\n").Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                End();
                continue;
            }

            if (lines.Count == MostLines)
            {
                End();
            }

            lines.Add(line.TrimEnd());
        }

        End();
        return new Document(blocks);

        void End()
        {
            if (lines.Count > 0)
            {
                blocks.Add(new Paragraph([.. lines.SelectMany((l, i) => i == 0 ? new Inline[] { new Run(l) } : [new Break(), new Run(l)])], Plain: true));
                lines.Clear();
            }
        }
    }

    public static string Write(Document document)
    {
        var text = new StringBuilder();
        Blocks(document.Blocks, string.Empty, text, tight: false);
        return text.ToString().TrimEnd('\n').Replace("\n", Environment.NewLine, StringComparison.Ordinal) + Environment.NewLine;
    }

    private static void Blocks(IReadOnlyList<Block> blocks, string indent, StringBuilder text, bool tight)
    {
        foreach (var block in blocks)
        {
            switch (block)
            {
                case Heading heading:
                    Lines(DocumentText.Plain(heading.Content));
                    break;
                case Paragraph paragraph:
                    Lines(DocumentText.Plain(paragraph.Content));
                    break;
                case CodeBlock code:
                    Lines(code.Code);
                    break;
                case Rule:
                    Lines(new string('-', 40));
                    break;
                case Quote quote:
                    Blocks(quote.Content, indent + "    ", text, false);
                    continue;
                case ListBlock list:
                    var simple = list.Items.All(i => i.All(b => b is Paragraph or ListBlock));
                    for (var i = 0; i < list.Items.Count; i++)
                    {
                        var mark = list.Ordered ? (list.Start + i).ToString(CultureInfo.InvariantCulture) + ". " : "\u2022 ";
                        var item = new StringBuilder();
                        Blocks(list.Items[i], indent + new string(' ', mark.Length), item, simple);
                        text.Append(indent).Append(mark).Append(item.Length > indent.Length + mark.Length ? item.ToString(indent.Length + mark.Length, item.Length - indent.Length - mark.Length) : "\n");
                    }

                    if (simple && !tight)
                    {
                        text.Append('\n');
                    }

                    continue;
                case Table table:
                    foreach (var row in table.Rows)
                    {
                        text.Append(indent).AppendJoin('\t', row.Select(c => Flat(c))).Append('\n');
                    }

                    break;
            }

            if (!tight)
            {
                text.Append('\n');
            }
        }

        void Lines(string content)
        {
            foreach (var line in content.Split('\n'))
            {
                text.Append(indent).Append(line).Append('\n');
            }
        }
    }

    /// <summary>A cell on one line.</summary>
    public static string Flat(Cell cell)
    {
        var text = new StringBuilder();
        Blocks(cell.Content, string.Empty, text, tight: true);
        return string.Join(' ', text.ToString().Split(['\n', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }
}
