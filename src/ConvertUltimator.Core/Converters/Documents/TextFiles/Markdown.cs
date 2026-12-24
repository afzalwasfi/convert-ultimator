using System.Globalization;
using System.Text;
using Markdig;
using Markdig.Extensions.AutoIdentifiers;
using Markdig.Extensions.EmphasisExtras;

namespace ConvertUltimator.Core.Converters.Documents.TextFiles;

internal static class Markdown
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UseYamlFrontMatter()
        .UsePipeTables()
        .UseGridTables()
        .UseTaskLists()
        .UseFootnotes()
        .UseDefinitionLists()
        .UseAutoLinks()
        .UseAutoIdentifiers(AutoIdentifierOptions.GitHub)
        .UseEmphasisExtras(EmphasisExtraOptions.Strikethrough)
        .Build();

    public static Document Read(string text, CancellationToken ct)
    {
        string html;
        try
        {
            html = Markdig.Markdown.ToHtml(text, Pipeline);
        }
        catch (ArgumentException ex)
        {
            // Its own limit on quotes in quotes in quotes.
            throw new ConversionException("This Markdown file is nested too deeply to convert.", ex);
        }

        var document = HtmlReader.Read(html, ct);
        return document with { Title = FrontMatter(text, "title"), Author = FrontMatter(text, "author"), Language = FrontMatter(text, "lang") };
    }

    private static string? FrontMatter(string text, string name)
    {
        if (!text.StartsWith("---", StringComparison.Ordinal))
        {
            return null;
        }

        foreach (var line in text.AsSpan().EnumerateLines())
        {
            if (line.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase))
            {
                return line[(name.Length + 1)..].Trim().Trim("\"'").ToString() is { Length: > 0 } value ? value : null;
            }

            if (line.Trim().SequenceEqual("---") && !line.Overlaps(text.AsSpan(0, 3)))
            {
                return null;
            }
        }

        return null;
    }

    public static string Write(Document document) => Blocks(document.Blocks).TrimEnd('\n') + "\n";

    private static string Blocks(IEnumerable<Block> blocks)
    {
        var parts = new List<string>();
        Block? last = null;
        foreach (var block in blocks)
        {
            if (block is ListBlock list && last is ListBlock before && list.Ordered == before.Ordered)
            {
                // Or they would run together into one list.
                parts.Add("<!-- -->");
            }

            parts.Add(Text(block));
            last = block;
        }

        return string.Join("\n\n", parts.Where(p => p.Length > 0));
    }

    private static string Text(Block block)
    {
        switch (block)
        {
            case Heading heading:
                return new string('#', heading.Level) + " " + Inlines(heading.Content, " ").Trim();
            case Paragraph paragraph:
                return Starts(Inlines(paragraph.Content, "\\\n"));
            case Rule:
                return "---";
            case CodeBlock code:
                var fence = new string('`', Math.Max(3, LongestRun(code.Code) + 1));
                return $"{fence}{code.Language}\n{code.Code}\n{fence}";
            case Quote quote:
                return Prefix(Blocks(quote.Content), "> ", "> ");
            case ListBlock list:
                var tight = list.Items.All(i => i.Count == 1 || (i.Count == 2 && i[1] is ListBlock));
                return string.Join(tight ? "\n" : "\n\n", list.Items.Select((item, n) =>
                {
                    var mark = list.Ordered ? (list.Start + n).ToString(CultureInfo.InvariantCulture) + ". " : "- ";
                    var text = tight ? string.Join('\n', item.Select(Text)) : Blocks(item);
                    text = text.StartsWith("\u2611 ", StringComparison.Ordinal) ? "[x] " + text[2..] : text.StartsWith("\u2610 ", StringComparison.Ordinal) ? "[ ] " + text[2..] : text;
                    return Prefix(text, mark, new string(' ', mark.Length));
                }));
            case Table table:
                return Text(table);
            default:
                return string.Empty;
        }
    }

    private static string Prefix(string text, string first, string rest)
    {
        var lines = text.Split('\n');
        return string.Join('\n', lines.Select((l, i) => i == 0 ? first + l : l.Length == 0 ? rest.TrimEnd() : rest + l));
    }

    private static string Text(Table table)
    {
        var rows = new List<List<string>>();
        var below = new Dictionary<int, int>();
        foreach (var row in table.Rows)
        {
            var line = new List<string>();
            foreach (var cell in row)
            {
                Skip(line);
                if (cell.Rows > 1)
                {
                    for (var c = 0; c < cell.Columns; c++)
                    {
                        below[line.Count + c] = cell.Rows - 1;
                    }
                }

                line.Add(CellText(cell));
                line.AddRange(Enumerable.Repeat(string.Empty, cell.Columns - 1));
            }

            Skip(line);
            rows.Add(line);
        }

        var width = rows.Max(r => r.Count);
        var text = new StringBuilder();
        for (var i = 0; i < rows.Count; i++)
        {
            text.Append(i == 0 ? string.Empty : "\n").Append("| ").AppendJoin(" | ", rows[i].Concat(Enumerable.Repeat(string.Empty, width - rows[i].Count))).Append(" |");
            if (i == 0)
            {
                // Markdown has no table without a heading row, so the first row is it.
                var marks = Enumerable.Range(0, width).Select(c => table.Rows.Select(r => r.ElementAtOrDefault(c)?.Align ?? Align.None).FirstOrDefault(a => a != Align.None) switch
                {
                    Align.Center => ":---:",
                    Align.Right => "---:",
                    _ => "---",
                });
                text.Append("\n| ").AppendJoin(" | ", marks).Append(" |");
            }
        }

        return text.ToString();

        // Room taken by a cell from a row above.
        void Skip(List<string> line)
        {
            while (below.TryGetValue(line.Count, out var left))
            {
                if (left <= 1)
                {
                    below.Remove(line.Count);
                }
                else
                {
                    below[line.Count] = left - 1;
                }

                line.Add(string.Empty);
            }
        }
    }

    private static string CellText(Cell cell) => string.Join("<br>", cell.Content.Select(b => b switch
    {
        Paragraph p => Inlines(p.Content, "<br>", p.Content.All(i => i is not Run r || r.Style.HasFlag(Style.Bold)) && cell.Header),
        Heading h => Inlines(h.Content, "<br>"),
        ListBlock l => string.Join("<br>", l.Items.Select((i, n) => (l.Ordered ? (l.Start + n).ToString(CultureInfo.InvariantCulture) + ". " : "\u2022 ") + CellText(new Cell(i)))),
        _ => Escape(PlainText.Flat(new Cell([b]))),
    }).Where(t => t.Length > 0)).Replace("|", "\\|", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);

    private static readonly (Style Style, string Mark, string Tag)[] Marks =
    [
        (Style.Bold, "**", "strong"), (Style.Italic, "*", "em"), (Style.Strike, "~~", "s"), (Style.Underline, "<", "u"), (Style.Superscript, "<", "sup"), (Style.Subscript, "<", "sub"),
    ];

    /// <summary>Opens and closes marks only where the style really changes: "**a *b***", not "**a*****b***".</summary>
    private static string Inlines(IReadOnlyList<Inline> content, string newLine, bool ignoreBold = false)
    {
        var text = new StringBuilder();
        var open = new Stack<(Style Style, string End)>();
        string? link = null;
        for (var i = 0; i < content.Count; i++)
        {
            var run = content[i] as Run;
            var style = (run?.Style ?? (content[i] is Break && i + 1 < content.Count && content[i + 1] is Run after ? after.Style : Style.None)) & ~Style.Code;
            style = ignoreBold ? style & ~Style.Bold : style;
            var target = run is null && content[i] is Break ? link : run?.Link ?? (content[i] as Picture)?.Link;
            if (target != link)
            {
                CloseTo(Style.None);
                text.Append(link is null ? string.Empty : $"]({Address(link)})").Append(target is null ? string.Empty : "[");
                link = target;
            }

            CloseTo(style);
            var words = run?.Text ?? string.Empty;
            foreach (var (one, mark, tag) in Marks.Where(m => style.HasFlag(m.Style) && !open.Any(o => o.Style == m.Style)))
            {
                // Spaces just inside a mark stop it from working.
                var lead = words.Length - words.TrimStart().Length;
                text.Append(words, 0, lead);
                words = words[lead..];
                var plain = mark != "<" && Works(one, words);
                text.Append(plain ? mark : $"<{tag}>");
                open.Push((one, plain ? mark : $"</{tag}>"));
            }

            switch (content[i])
            {
                case Run { Style: var s } when s.HasFlag(Style.Code) && words.Length > 0:
                    var fence = new string('`', LongestRun(words) + 1);
                    var pad = words.StartsWith('`') || words.EndsWith('`') ? " " : string.Empty;
                    text.Append(fence).Append(pad).Append(words.Replace('\n', ' ')).Append(pad).Append(fence);
                    break;
                case Run:
                    text.Append(Escape(words));
                    break;
                case Break:
                    text.Append(newLine);
                    break;
                case Picture p:
                    text.Append("![").Append(Escape(p.Alt.ReplaceLineEndings(" "))).Append("](data:").Append(Pictures.MediaType(p)).Append(";base64,").Append(Convert.ToBase64String(p.Bytes)).Append(')');
                    break;
                case LinkedPicture p:
                    text.Append("![").Append(Escape(p.Alt.ReplaceLineEndings(" "))).Append("](").Append(Address(p.Source)).Append(')');
                    break;
            }

            // Whether marks around this stretch would be seen as marks: CommonMark is strict next to punctuation.
            bool Works(Style one, string words)
            {
                var end = i;
                while (end + 1 < content.Count && content[end + 1] is Run next && next.Style.HasFlag(one) && next.Link == run?.Link)
                {
                    end++;
                }

                var before = text.Length == 0 ? ' ' : text[^1];
                var last = ((content[end] as Run)?.Text ?? " ").TrimEnd() is { Length: > 0 } l ? l[^1] : ' ';
                var next2 = end + 1 < content.Count && content[end + 1] is Run { Text.Length: > 0 } r && last != ' ' && ((Run)content[end]).Text[^1] == last ? r.Text[0] : ' ';
                return words.Length > 0 && !(char.IsLetterOrDigit(before) && !char.IsLetterOrDigit(words[0])) && !(char.IsLetterOrDigit(next2) && !char.IsLetterOrDigit(last));
            }
        }

        CloseTo(Style.None);
        return text.Append(link is null ? string.Empty : $"]({Address(link)})").ToString();

        void CloseTo(Style wanted)
        {
            while (open.Any(o => !wanted.HasFlag(o.Style)))
            {
                var tail = text.Length;
                while (tail > 0 && text[tail - 1] == ' ')
                {
                    tail--;
                }

                text.Insert(tail, open.Pop().End);
            }
        }
    }

    private static string Address(string link) => link.AsSpan().IndexOfAny(" ()<>\n") < 0 ? link : "<" + link.Replace("<", "%3C", StringComparison.Ordinal).Replace(">", "%3E", StringComparison.Ordinal).Replace("\n", string.Empty, StringComparison.Ordinal) + ">";

    private static int LongestRun(string text)
    {
        var (longest, now) = (0, 0);
        foreach (var c in text)
        {
            now = c == '`' ? now + 1 : 0;
            longest = Math.Max(longest, now);
        }

        return longest;
    }

    private static string Escape(string text)
    {
        var result = new StringBuilder(text.Length + 8);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            var inWord = i > 0 && i + 1 < text.Length && char.IsLetterOrDigit(text[i - 1]) && char.IsLetterOrDigit(text[i + 1]);
            if (c is '\\' or '`' or '*' or '[' or ']' or '<' || (c == '_' && !inWord) || (c == '~' && i + 1 < text.Length && text[i + 1] == '~') || (c == '&' && i + 1 < text.Length && (char.IsAsciiLetter(text[i + 1]) || text[i + 1] == '#')))
            {
                result.Append('\\');
            }

            result.Append(c);
        }

        return result.ToString();
    }

    /// <summary>Text that would start a heading, list or quote by accident.</summary>
    private static string Starts(string text) => string.Join('\n', text.Split('\n').Select(line =>
    {
        var trimmed = line.TrimStart(' ', '\t');
        var first = line.Length - trimmed.Length > 0 ? string.Concat(Enumerable.Repeat("&nbsp;", Math.Min(40, line.Length - trimmed.Length))) : string.Empty;
        var digits = trimmed.TakeWhile(char.IsAsciiDigit).Count();
        return first + (trimmed.Length > 0 && (trimmed[0] is '#' or '>' or '=' or '|' || (trimmed[0] is '+' or '-' && (trimmed.Length == 1 || trimmed[1] is ' ' or '-'))) ? "\\" + trimmed
            : digits is > 0 and < 10 && digits < trimmed.Length && trimmed[digits] is '.' or ')' && (digits + 1 == trimmed.Length || trimmed[digits + 1] == ' ') ? trimmed[..digits] + "\\" + trimmed[digits..]
            : trimmed);
    }));
}
