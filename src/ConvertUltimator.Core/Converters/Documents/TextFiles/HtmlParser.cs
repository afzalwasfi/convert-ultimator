using System.Collections.Frozen;
using System.Net;
using System.Text;

namespace ConvertUltimator.Core.Converters.Documents.TextFiles;

/// <summary>An element, or text when <see cref="Tag"/> is empty.</summary>
internal sealed class HtmlNode(string tag, string text = "")
{
    public string Tag => tag;

    public string Text => text;

    public Dictionary<string, string> Attributes { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<HtmlNode> Children { get; } = [];

    public string this[string attribute] => Attributes.GetValueOrDefault(attribute, string.Empty);

    public string AllText()
    {
        var result = new StringBuilder();
        var left = new Stack<HtmlNode>([this]);
        while (left.TryPop(out var node))
        {
            result.Append(node.Text);
            for (var i = node.Children.Count - 1; i >= 0; i--)
            {
                left.Push(node.Children[i]);
            }
        }

        return result.ToString();
    }
}

/// <summary>Reads web pages the way they are really written: unclosed, badly nested, half XHTML. Nothing is run or fetched.</summary>
internal static class HtmlParser
{
    /// <summary>Deeper elements become siblings, so a hostile page can't exhaust the stack of whoever walks the tree.</summary>
    private const int MostDepth = 200;

    private static readonly FrozenSet<string> Void = ["area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr"];

    private static readonly FrozenSet<string> ClosesParagraph =
    [
        "address", "article", "aside", "blockquote", "center", "details", "div", "dl", "fieldset", "figure", "footer", "form", "h1", "h2", "h3", "h4", "h5", "h6",
        "header", "hr", "main", "menu", "nav", "ol", "p", "pre", "section", "table", "ul", "li", "dt", "dd",
    ];

    /// <param name="xhtml">Whether <![CDATA[<a id="x"/>]]> is closed; in plain HTML it is not.</param>
    public static HtmlNode Parse(string html, bool xhtml = false)
    {
        var root = new HtmlNode("#root");
        var open = new List<HtmlNode> { root };
        var at = 0;
        while (at < html.Length)
        {
            var next = html.IndexOf('<', at);
            if (next < 0)
            {
                AddText(html[at..]);
                break;
            }

            if (next > at)
            {
                AddText(html[at..next]);
            }

            at = next;
            var after = at + 1 < html.Length ? html[at + 1] : ' ';
            if (after is '!' or '?')
            {
                at = SkipDeclaration(html, at, out var data);
                if (data.Length > 0)
                {
                    open[^1].Children.Add(new HtmlNode(string.Empty, data));
                }
            }
            else if (after == '/' && at + 2 < html.Length && char.IsAsciiLetter(html[at + 2]))
            {
                var end = html.IndexOf('>', at);
                end = end < 0 ? html.Length : end;
                Close(NameAt(html, at + 2));
                at = Math.Min(end + 1, html.Length);
            }
            else if (char.IsAsciiLetter(after))
            {
                at = OpenTag(at);
            }
            else
            {
                AddText("<");
                at++;
            }
        }

        return root;

        void AddText(string text) => open[^1].Children.Add(new HtmlNode(string.Empty, WebUtility.HtmlDecode(text)));

        int OpenTag(int start)
        {
            var tag = NameAt(html, start + 1);
            var node = new HtmlNode(tag);
            var end = ReadAttributes(html, start + 1 + tag.Length, node, out var closed);
            tag = node.Tag;
            Imply(tag);
            open[^1].Children.Add(node);
            if (Void.Contains(tag) || (closed && (xhtml || tag is "path" or "rect" or "circle" or "use" or "image" or "g")))
            {
                return end;
            }

            if (tag is "script" or "style" or "title" or "textarea" or "xmp" or "noembed" or "noframes")
            {
                var stop = html.IndexOf("</" + tag, end, StringComparison.OrdinalIgnoreCase);
                stop = stop < 0 ? html.Length : stop;
                node.Children.Add(new HtmlNode(string.Empty, tag is "title" or "textarea" ? WebUtility.HtmlDecode(html[end..stop]) : html[end..stop]));
                var close = html.IndexOf('>', stop);
                return close < 0 ? html.Length : close + 1;
            }

            if (open.Count < MostDepth)
            {
                open.Add(node);
            }

            return end;
        }

        // Tags that browsers close by themselves.
        void Imply(string tag)
        {
            if (ClosesParagraph.Contains(tag))
            {
                CloseUpTo(["p"], ["td", "th", "table", "li", "blockquote", "button"]);
            }

            switch (tag)
            {
                case "li": CloseUpTo(["li"], ["ul", "ol", "menu"]); break;
                case "dt" or "dd": CloseUpTo(["dt", "dd"], ["dl"]); break;
                case "td" or "th": CloseUpTo(["td", "th"], ["table"]); break;
                case "tr": CloseUpTo(["tr"], ["table"]); break;
                case "thead" or "tbody" or "tfoot": CloseUpTo(["thead", "tbody", "tfoot"], ["table"]); break;
                case "option": CloseUpTo(["option"], ["select"]); break;
            }
        }

        void CloseUpTo(ReadOnlySpan<string> tags, ReadOnlySpan<string> limits)
        {
            for (var i = open.Count - 1; i > 0; i--)
            {
                if (tags.Contains(open[i].Tag))
                {
                    open.RemoveRange(i, open.Count - i);
                    return;
                }

                if (limits.Contains(open[i].Tag))
                {
                    return;
                }
            }
        }

        void Close(string tag)
        {
            var table = tag is "table" or "tr" or "td" or "th" or "thead" or "tbody" or "tfoot";
            CloseUpTo([tag], table ? (tag == "table" ? [] : ["table"]) : ["td", "th"]);
        }
    }

    private static string NameAt(string html, int start)
    {
        var end = start;
        while (end < html.Length && !char.IsWhiteSpace(html[end]) && html[end] is not ('>' or '/' or '<'))
        {
            end++;
        }

        return html[start..end].ToLowerInvariant();
    }

    private static int SkipDeclaration(string html, int at, out string data)
    {
        data = string.Empty;
        if (string.CompareOrdinal(html, at, "<!--", 0, 4) == 0)
        {
            var end = html.IndexOf("-->", at + 4, StringComparison.Ordinal);
            return end < 0 ? html.Length : end + 3;
        }

        if (string.CompareOrdinal(html, at, "<![CDATA[", 0, 9) == 0)
        {
            var end = html.IndexOf("]]>", at + 9, StringComparison.Ordinal);
            data = html[(at + 9)..(end < 0 ? html.Length : end)];
            return end < 0 ? html.Length : end + 3;
        }

        var close = html.IndexOf('>', at);
        return close < 0 ? html.Length : close + 1;
    }

    private static int ReadAttributes(string html, int at, HtmlNode node, out bool closed)
    {
        closed = false;
        while (at < html.Length)
        {
            var c = html[at];
            if (c == '>')
            {
                return at + 1;
            }

            if (c == '/' || char.IsWhiteSpace(c))
            {
                closed = c == '/' || (closed && char.IsWhiteSpace(c));
                at++;
                continue;
            }

            closed = false;
            var start = at;
            while (at < html.Length && html[at] is not ('=' or '>' or '/') && !char.IsWhiteSpace(html[at]))
            {
                at++;
            }

            var name = html[start..at];
            while (at < html.Length && char.IsWhiteSpace(html[at]))
            {
                at++;
            }

            var value = string.Empty;
            if (at < html.Length && html[at] == '=')
            {
                at++;
                while (at < html.Length && char.IsWhiteSpace(html[at]))
                {
                    at++;
                }

                if (at < html.Length && html[at] is '"' or '\'')
                {
                    var end = html.IndexOf(html[at], at + 1);
                    end = end < 0 ? html.Length : end;
                    value = html[(at + 1)..end];
                    at = Math.Min(end + 1, html.Length);
                }
                else
                {
                    start = at;
                    while (at < html.Length && html[at] != '>' && !char.IsWhiteSpace(html[at]))
                    {
                        at++;
                    }

                    value = html[start..at];
                }
            }

            if (name.Length > 0)
            {
                // A data: picture can be megabytes and has nothing to decode.
                node.Attributes.TryAdd(name, value.Contains('&') ? WebUtility.HtmlDecode(value) : value);
            }
            else
            {
                at++;
            }
        }

        return at;
    }
}
