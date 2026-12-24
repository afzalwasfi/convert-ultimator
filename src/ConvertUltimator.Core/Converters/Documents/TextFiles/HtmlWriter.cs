using System.Globalization;
using System.Text;

namespace ConvertUltimator.Core.Converters.Documents.TextFiles;

/// <summary>Writes clean HTML that is also valid XHTML, so e-books can use the same words.</summary>
/// <param name="picture">Where a picture is, or null to put it inside the page.</param>
/// <param name="link">What to do with a link; null drops it.</param>
/// <param name="linked">Whether pictures that are somewhere else may be named.</param>
internal sealed class HtmlWriter(StringBuilder html, Func<Picture, string>? picture = null, Func<string, string?>? link = null, bool linked = true)
{
    private const int MostWidth = 1200;

    public const string Css = """
        body { font-family: system-ui, "Segoe UI", Roboto, "Helvetica Neue", Arial, sans-serif; line-height: 1.55; margin: 0 auto; max-width: 46rem; padding: 2rem 1.25rem; }
        h1, h2, h3, h4, h5, h6 { line-height: 1.25; margin: 1.6em 0 0.5em; }
        img { max-width: 100%; height: auto; }
        table { border-collapse: collapse; margin: 1em 0; }
        th, td { border: 1px solid #bbb; padding: 0.35em 0.65em; text-align: start; vertical-align: top; }
        th { background: #f1f1f1; }
        td > p, th > p, li > p { margin: 0.2em 0; }
        pre { background: #f5f5f5; overflow-x: auto; padding: 0.8em 1em; }
        code { font-family: ui-monospace, Consolas, "DejaVu Sans Mono", monospace; font-size: 0.95em; }
        blockquote { border-inline-start: 3px solid #bbb; color: #444; margin-inline: 0; padding-inline-start: 1em; }
        .plain { white-space: pre-wrap; }
        """;

    public static string Page(Document document, string title)
    {
        var body = new StringBuilder();
        new HtmlWriter(body).Write(document.Blocks);
        var author = string.IsNullOrWhiteSpace(document.Author) ? string.Empty : $"\n<meta name=\"author\" content=\"{Escape(document.Author)}\">";
        return $"""
            <!DOCTYPE html>
            <html lang="{Escape(DocumentText.Language(document))}">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <title>{Escape(DocumentText.TitleOf(document, title))}</title>{author}
            <style>
            {Css}
            </style>
            </head>
            <body>
            {body}</body>
            </html>

            """.ReplaceLineEndings("\n");
    }

    public static string Escape(string text)
    {
        text = DocumentText.Clean(text);

        // Not WebUtility.HtmlEncode: it turns every letter above 160 into a number.
        return text.AsSpan().IndexOfAny("<>&\"") < 0 ? text : text.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal).Replace(">", "&gt;", StringComparison.Ordinal).Replace("\"", "&quot;", StringComparison.Ordinal);
    }

    public void Write(IEnumerable<Block> blocks)
    {
        foreach (var block in blocks)
        {
            Write(block);
        }
    }

    private void Write(Block block)
    {
        switch (block)
        {
            case Heading h:
                Element("h" + h.Level.ToString(CultureInfo.InvariantCulture), h.Content, h.Align, h.Id, null);
                break;
            case Paragraph p:
                Element("p", p.Content, p.Align, p.Id, p.Plain ? "plain" : null);
                break;
            case Rule:
                html.Append("<hr/>\n");
                break;
            case CodeBlock code:
                html.Append("<pre dir=\"ltr\"><code").Append(code.Language is { Length: > 0 } l ? $" class=\"language-{Escape(l)}\"" : string.Empty).Append('>').Append(Escape(code.Code)).Append("</code></pre>\n");
                break;
            case Quote quote:
                html.Append("<blockquote").Append(Direction(quote.Content)).Append(">\n");
                Write(quote.Content);
                html.Append("</blockquote>\n");
                break;
            case ListBlock list:
                var tag = list.Ordered ? "ol" : "ul";
                html.Append('<').Append(tag);
                if (list is { Ordered: true, Start: not 1 })
                {
                    html.Append(CultureInfo.InvariantCulture, $" start=\"{list.Start}\"");
                }

                html.Append(Direction(list.Items.SelectMany(i => i))).Append(">\n");
                foreach (var item in list.Items)
                {
                    html.Append("<li>");
                    Content(item);
                    html.Append("</li>\n");
                }

                html.Append("</").Append(tag).Append(">\n");
                break;
            case Table table:
                Write(table);
                break;
        }
    }

    private void Write(Table table)
    {
        html.Append("<table").Append(Direction(table.Rows.SelectMany(r => r).SelectMany(c => c.Content))).Append(">\n");
        var head = table.Rows.TakeWhile(r => r.All(c => c.Header)).Count();
        head = head == table.Rows.Count ? 0 : head;
        for (var i = 0; i < table.Rows.Count; i++)
        {
            html.Append(i == 0 && head > 0 ? "<thead>\n" : i == head ? "<tbody>\n" : string.Empty).Append("<tr>");
            foreach (var cell in table.Rows[i])
            {
                var tag = cell.Header ? "th" : "td";
                html.Append('<').Append(tag);
                if (cell.Columns > 1)
                {
                    html.Append(CultureInfo.InvariantCulture, $" colspan=\"{cell.Columns}\"");
                }

                if (cell.Rows > 1)
                {
                    html.Append(CultureInfo.InvariantCulture, $" rowspan=\"{cell.Rows}\"");
                }

                html.Append(Aligned(cell.Align)).Append('>');
                Content(cell.Content);
                html.Append("</").Append(tag).Append('>');
            }

            html.Append("</tr>\n").Append(i == head - 1 ? "</thead>\n" : string.Empty);
        }

        html.Append("</tbody>\n</table>\n");
    }

    /// <summary>One paragraph alone needs no tags of its own.</summary>
    private void Content(IReadOnlyList<Block> blocks)
    {
        var start = blocks is [Paragraph { Align: Align.None, Plain: false, Id: null }, ..] && blocks.Skip(1).All(b => b is ListBlock) ? 1 : 0;
        if (start == 1)
        {
            Write(((Paragraph)blocks[0]).Content);
        }

        if (blocks.Count > start)
        {
            html.Append('\n');
            Write(blocks.Skip(start));
        }
    }

    private void Element(string tag, IReadOnlyList<Inline> content, Align align, string? id, string? css)
    {
        html.Append('<').Append(tag);
        if (!string.IsNullOrEmpty(id))
        {
            html.Append(" id=\"").Append(Escape(id)).Append('"');
        }

        if (css is not null)
        {
            html.Append(" class=\"").Append(css).Append('"');
        }

        html.Append(DocumentText.IsRightToLeft(content) ? " dir=\"rtl\"" : string.Empty).Append(Aligned(align)).Append('>');
        Write(content, css is null);
        html.Append("</").Append(tag).Append(">\n");
    }

    private static string Aligned(Align align) => align is Align.None ? string.Empty : $" style=\"text-align: {align.ToString().ToLowerInvariant()}\"";

    private static string Direction(IEnumerable<Block> blocks) => DocumentText.IsRightToLeft(DocumentText.Sample(blocks, 200)) ? " dir=\"rtl\"" : string.Empty;

    /// <param name="tidy">Whether a line end after a break is only for people reading the source.</param>
    private void Write(IReadOnlyList<Inline> content, bool tidy = true)
    {
        string? open = null;
        foreach (var inline in content)
        {
            var target = (inline as Run)?.Link ?? (inline as Picture)?.Link;
            target = target is null || link is null ? target : link(target);
            if (target != open)
            {
                html.Append(open is null ? string.Empty : "</a>");
                html.Append(target is null ? string.Empty : $"<a href=\"{Escape(target)}\">");
                open = target;
            }

            switch (inline)
            {
                case Run run:
                    Write(run);
                    break;
                case Break:
                    html.Append(tidy ? "<br/>\n" : "<br/>");
                    break;
                case Picture p:
                    var (width, height) = p.Shown(MostWidth);
                    html.Append("<img src=\"");
                    if (picture is null)
                    {
                        html.Append("data:").Append(Pictures.MediaType(p)).Append(";base64,").Append(Convert.ToBase64String(p.Bytes));
                    }
                    else
                    {
                        html.Append(Escape(picture(p)));
                    }

                    html.Append(CultureInfo.InvariantCulture, $"\" alt=\"{Escape(p.Alt)}\" width=\"{width}\" height=\"{height}\"/>");
                    break;
                case LinkedPicture other:
                    html.Append(linked ? $"<img src=\"{Escape(other.Source)}\" alt=\"{Escape(other.Alt)}\"/>" : Escape(other.Alt));
                    break;
            }
        }

        html.Append(open is null ? string.Empty : "</a>");
    }

    private static readonly (Style Style, string Tag)[] Tags =
    [
        (Style.Bold, "strong"), (Style.Italic, "em"), (Style.Underline, "u"), (Style.Strike, "s"), (Style.Superscript, "sup"), (Style.Subscript, "sub"), (Style.Code, "code"),
    ];

    private void Write(Run run)
    {
        foreach (var (style, tag) in Tags)
        {
            html.Append(run.Style.HasFlag(style) ? $"<{tag}>" : string.Empty);
        }

        html.Append(Escape(run.Text));
        foreach (var (style, tag) in Tags.Reverse())
        {
            html.Append(run.Style.HasFlag(style) ? $"</{tag}>" : string.Empty);
        }
    }
}
