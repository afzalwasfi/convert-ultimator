using System.Collections.Frozen;
using System.Globalization;
using System.Text;

namespace ConvertUltimator.Core.Converters.Documents.TextFiles;

/// <summary>How an e-book's chapters find each other's pictures, style sheets and places.</summary>
internal sealed record HtmlSources(Func<string, string?> Sheet, Func<string, byte[]?> Picture, Func<string, string?> Link, Func<string, string> Id);

/// <summary>Turns a web page into a <see cref="Document"/>: its text and structure, not its looks.</summary>
internal sealed class HtmlReader
{
    private static readonly FrozenSet<string> Skipped = ["script", "style", "head", "noscript", "template", "iframe", "object", "embed", "applet", "audio", "video", "canvas", "map", "select", "textarea", "button", "meta", "link", "title", "math"];

    private static readonly FrozenSet<string> Blocks =
    [
        "address", "article", "aside", "body", "center", "details", "summary", "div", "dl", "dt", "dd", "fieldset", "legend", "figure", "figcaption", "footer", "form", "header", "html",
        "main", "nav", "p", "section", "li", "caption", "tbody", "thead", "tfoot", "tr", "td", "th",
    ];

    private readonly HtmlSources? _sources;
    private readonly HtmlStyles _styles;
    private readonly CancellationToken _ct;

    private HtmlReader(HtmlSources? sources, HtmlStyles styles, CancellationToken ct) => (_sources, _styles, _ct) = (sources, styles, ct);

    public static Document Read(string html, CancellationToken ct, bool xhtml = false, HtmlSources? sources = null)
    {
        var root = HtmlParser.Parse(html, xhtml);
        var nodes = Flat(root).ToList();
        var styles = new HtmlStyles();
        foreach (var style in nodes.Where(n => n.Tag == "style"))
        {
            styles.Add(style.AllText());
        }

        foreach (var sheet in nodes.Where(n => sources is not null && n.Tag == "link" && n["rel"].Contains("stylesheet", StringComparison.OrdinalIgnoreCase)))
        {
            styles.Add(sources!.Sheet(sheet["href"]) ?? string.Empty);
        }

        var writer = new Flow();
        new HtmlReader(sources, styles, ct).Walk(root, writer, default);
        writer.Flush();
        var title = nodes.FirstOrDefault(n => n.Tag == "title")?.AllText();
        return new Document(
            writer.Done,
            string.IsNullOrWhiteSpace(title) ? null : string.Join(' ', title.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)),
            nodes.FirstOrDefault(n => n.Tag == "meta" && n["name"].Equals("author", StringComparison.OrdinalIgnoreCase))?["content"],
            nodes.FirstOrDefault(n => n.Tag == "html") is { } html5 ? (html5["lang"].Length > 0 ? html5["lang"] : html5["xml:lang"]) : null);
    }

    private static IEnumerable<HtmlNode> Flat(HtmlNode root)
    {
        var left = new Stack<HtmlNode>([root]);
        while (left.TryPop(out var node))
        {
            yield return node;
            for (var i = node.Children.Count - 1; i >= 0; i--)
            {
                left.Push(node.Children[i]);
            }
        }
    }

    private readonly record struct Look(Style Style, string? Link, Align Align, bool Keep);

    /// <summary>Collects words into paragraphs, folding white space as browsers do.</summary>
    private sealed class Flow
    {
        private readonly StringBuilder _text = new();
        private List<Inline> _line = [];
        private Look _look;
        private bool _space = true;

        public List<Block> Done { get; } = [];

        /// <summary>Alignment and name for the paragraph being collected.</summary>
        public Align Align { get; set; }

        public string? Id { get; set; }

        public void Say(string text, Look look)
        {
            if (look != _look)
            {
                EndRun();
                _look = look;
            }

            if (look.Keep)
            {
                var lines = text.ReplaceLineEndings("\n").Split('\n');
                for (var i = 0; i < lines.Length; i++)
                {
                    if (i > 0)
                    {
                        Add(new Break());
                    }

                    _text.Append(lines[i]);
                }

                _space = false;
                return;
            }

            foreach (var c in text)
            {
                // Not char.IsWhiteSpace: a no-break space has to stay.
                if (c is ' ' or '\t' or '\n' or '\r' or '\f')
                {
                    if (!_space)
                    {
                        _text.Append(' ');
                    }

                    _space = true;
                }
                else
                {
                    _text.Append(c);
                    _space = false;
                }
            }
        }

        public void Add(Inline inline)
        {
            EndRun();
            _line.Add(inline);
            _space = inline is Break;
        }

        public void Add(Block block)
        {
            Flush();
            Done.Add(block);
        }

        public IReadOnlyList<Inline> TakeLine()
        {
            EndRun();

            // Spaces and breaks at the end aren't shown.
            while (_line.Count > 0 && _line[^1] is Break or Run { Text: " " })
            {
                _line.RemoveAt(_line.Count - 1);
            }

            if (_line.Count > 0 && _line[^1] is Run last)
            {
                _line[^1] = last with { Text = last.Text.TrimEnd(' ') };
            }

            var line = _line;
            _line = [];
            _space = true;
            return line;
        }

        public void Flush()
        {
            var line = TakeLine();
            if (!DocumentText.IsEmpty(line))
            {
                Done.Add(new Paragraph(line, Align, Id: Id));
                Id = null;
            }
        }

        private void EndRun()
        {
            if (_text.Length > 0)
            {
                _line.Add(new Run(_text.ToString(), _look.Style, _look.Link));
                _text.Clear();
            }
        }
    }

    private void Walk(HtmlNode parent, Flow to, Look look)
    {
        foreach (var node in parent.Children)
        {
            Visit(node, to, look);
        }
    }

    private void Visit(HtmlNode node, Flow to, Look look)
    {
        _ct.ThrowIfCancellationRequested();
        if (node.Tag.Length == 0)
        {
            to.Say(node.Text, look);
            return;
        }

        if (Skipped.Contains(node.Tag) || node.Attributes.ContainsKey("hidden"))
        {
            return;
        }

        var css = _styles.Of(node);
        if (css.Hidden)
        {
            return;
        }

        look = look with { Style = css.Apply(look.Style | StyleOf(node.Tag)), Keep = look.Keep || css.Keep };
        var align = css.Align != Align.None ? css.Align : node.Tag == "center" || node["align"].Equals("center", StringComparison.OrdinalIgnoreCase) ? Align.Center : look.Align;
        var id = node["id"].Length > 0 ? node["id"] : node.Tag == "a" ? node["name"] : string.Empty;
        id = id.Length > 0 ? _sources?.Id(id) ?? id : string.Empty;
        switch (node.Tag)
        {
            case "h1" or "h2" or "h3" or "h4" or "h5" or "h6":
                var words = new Flow();
                Walk(node, words, look with { Align = align });
                var line = words.Done.Count == 0 ? words.TakeLine() : [new Run(string.Join(' ', node.AllText().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)))];
                if (!DocumentText.IsEmpty(line))
                {
                    to.Flush();
                    to.Add(new Heading(node.Tag[1] - '0', line, align, id.Length > 0 ? id : to.Id));
                    to.Id = null;
                }

                break;
            case "ul" or "ol" or "menu" or "dir":
                ReadList(node, to, look);
                break;
            case "blockquote":
                to.Flush();
                if (Inside(node, look) is { Count: > 0 } quoted)
                {
                    to.Add(new Quote(quoted));
                }

                break;
            case "pre" or "xmp":
                ReadCode(node, to);
                break;
            case "hr":
                to.Add(new Rule());
                break;
            case "table":
                ReadTable(node, to, look);
                break;
            case "br":
                to.Add(new Break());
                break;
            case "img" or "image":
                ReadPicture(node, to, look);
                break;
            case "input":
                if (node["type"].Equals("checkbox", StringComparison.OrdinalIgnoreCase))
                {
                    to.Say(node.Attributes.ContainsKey("checked") ? "\u2611 " : "\u2610 ", look);
                }

                break;
            case "q":
                to.Say("\u201C", look);
                Walk(node, to, look);
                to.Say("\u201D", look);
                break;
            case "a":
                if (id.Length > 0)
                {
                    to.Id ??= id;
                }

                Walk(node, to, node["href"].Length > 0 ? look with { Link = Safe(node["href"]) } : look);
                break;
            case "dt":
                ReadBlock(node, to, look with { Style = look.Style | Style.Bold }, align, id);
                break;
            default:
                if (Blocks.Contains(node.Tag))
                {
                    ReadBlock(node, to, look, align, id);
                }
                else
                {
                    if (id.Length > 0)
                    {
                        to.Id ??= id;
                    }

                    Walk(node, to, look);
                }

                break;
        }
    }

    private void ReadBlock(HtmlNode node, Flow to, Look look, Align align, string id)
    {
        to.Flush();
        var outer = to.Align;
        to.Align = align;
        if (id.Length > 0)
        {
            to.Id ??= id;
        }

        Walk(node, to, look with { Align = align });
        to.Flush();
        to.Align = outer;
    }

    private List<Block> Inside(HtmlNode node, Look look)
    {
        var inner = new Flow { Align = look.Align };
        Walk(node, inner, look);
        inner.Flush();
        return inner.Done;
    }

    private void ReadList(HtmlNode node, Flow to, Look look)
    {
        to.Flush();
        var items = new List<IReadOnlyList<Block>>();
        foreach (var part in node.Children.Where(c => !Skipped.Contains(c.Tag) && (c.Tag.Length > 0 || !string.IsNullOrWhiteSpace(c.Text))))
        {
            var child = part;
            if (part.Tag.Length == 0)
            {
                // Words straight inside a list, without an item around them.
                child = new HtmlNode("li");
                child.Children.Add(part);
            }

            // Many pages put a nested list next to the item it belongs to instead of inside it.
            if (child.Tag is "ul" or "ol" && items.Count > 0)
            {
                var nested = new Flow();
                Visit(child, nested, look);
                nested.Flush();
                items[^1] = [.. items[^1], .. nested.Done];
            }
            else if (Inside(child, look with { Style = child.Tag == "li" ? _styles.Of(child).Apply(look.Style) : look.Style }) is { Count: > 0 } item)
            {
                items.Add(item);
            }
        }

        if (items.Count > 0)
        {
            to.Add(new ListBlock(node.Tag == "ol", int.TryParse(node["start"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var start) ? Math.Clamp(start, 0, 1_000_000) : 1, items));
        }
    }

    private static void ReadCode(HtmlNode node, Flow to)
    {
        var text = new StringBuilder();
        foreach (var part in Flat(node))
        {
            text.Append(part.Tag == "br" ? "\n" : part.Text);
        }

        var code = text.ToString().ReplaceLineEndings("\n");
        code = code.StartsWith('\n') ? code[1..] : code;
        if (string.IsNullOrWhiteSpace(code))
        {
            return;
        }

        var name = Flat(node).Select(n => n["class"]).SelectMany(c => c.Split(' ')).FirstOrDefault(c => c.StartsWith("language-", StringComparison.Ordinal) || c.StartsWith("lang-", StringComparison.Ordinal));
        to.Add(new CodeBlock(code.TrimEnd('\n'), name is null ? null : string.Concat(name[(name.IndexOf('-') + 1)..].Where(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '#' or '-' or '_'))));
    }

    private void ReadTable(HtmlNode node, Flow to, Look look)
    {
        to.Flush();
        look = look with { Align = Align.None };
        var rows = new List<IReadOnlyList<Cell>>();
        foreach (var part in node.Children)
        {
            if (part.Tag == "caption")
            {
                ReadBlock(part, to, look, Align.Center, string.Empty);
            }
            else if (part.Tag == "tr")
            {
                AddRow(part, false);
            }
            else if (part.Tag is "thead" or "tbody" or "tfoot")
            {
                part.Children.Where(c => c.Tag == "tr").ToList().ForEach(r => AddRow(r, part.Tag == "thead"));
            }
            else
            {
                // Browsers show what doesn't belong in a table above it.
                Visit(part, to, look);
            }
        }

        if (rows.Count > 0)
        {
            to.Add(new Table(rows));
        }

        void AddRow(HtmlNode row, bool head)
        {
            var cells = new List<Cell>();
            foreach (var cell in row.Children.Where(c => c.Tag is "td" or "th"))
            {
                var css = _styles.Of(cell);
                var align = css.Align != Align.None ? css.Align : cell["align"].ToLowerInvariant() switch { "center" => Align.Center, "right" => Align.Right, _ => Align.None };
                cells.Add(new Cell(Inside(cell, look with { Style = css.Apply(look.Style) }), head || cell.Tag == "th", Span(cell["colspan"], 60), Span(cell["rowspan"], 1000), align));
            }

            if (cells.Count > 0)
            {
                rows.Add(cells);
            }
        }

        static int Span(string text, int most) => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? Math.Clamp(n, 1, most) : 1;
    }

    private void ReadPicture(HtmlNode node, Flow to, Look look)
    {
        var source = node["src"].Length > 0 ? node["src"] : node["xlink:href"].Length > 0 ? node["xlink:href"] : node["href"];
        var alt = node["alt"].Trim();
        var width = double.TryParse(node["width"].Replace("px", string.Empty, StringComparison.Ordinal), NumberStyles.Float, CultureInfo.InvariantCulture, out var w) && w is > 0 and < 10_000 ? (int)w : 0;
        if ((Pictures.FromDataUri(source) ?? _sources?.Picture(source)) is { } bytes && Pictures.Read(bytes, width, alt, look.Link) is { } picture)
        {
            to.Add(picture);
        }
        else if (source.Length > 0 && _sources is null)
        {
            to.Add(new LinkedPicture(source, alt));
        }
        else if (alt.Length > 0)
        {
            to.Say(alt, look);
        }
    }

    /// <summary>Drops links that would run something or point into the PC the page was made on.</summary>
    private string? Safe(string link)
    {
        link = string.Concat(link.Where(c => c >= ' ')).Trim();
        if (_sources is not null && _sources.Link(link) is { } known)
        {
            return known;
        }

        if (link.Length is 0 or > 4000 || link.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return null;
        }

        var colon = link.IndexOf(':');
        var scheme = colon > 0 && link.AsSpan(0, colon).IndexOfAny("/?#") < 0 ? link[..colon].ToLowerInvariant() : null;
        return scheme is null ? (_sources is null ? link : null) : scheme is "http" or "https" or "mailto" or "tel" or "ftp" ? link : null;
    }

    private static Style StyleOf(string tag) => tag switch
    {
        "b" or "strong" or "th" => Style.Bold,
        "i" or "em" or "cite" or "var" or "dfn" => Style.Italic,
        "u" or "ins" => Style.Underline,
        "s" or "strike" or "del" => Style.Strike,
        "code" or "kbd" or "samp" or "tt" => Style.Code,
        "sup" => Style.Superscript,
        "sub" => Style.Subscript,
        _ => Style.None,
    };
}

/// <summary>The few looks that carry meaning (bold, italic, hidden, centred), from style attributes and simple rules like ".c3 { font-weight: 700 }".</summary>
internal sealed class HtmlStyles
{
    private readonly Dictionary<string, string> _rules = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Css> _known = [];

    public readonly record struct Css(Style On, Style Off, Align Align, bool Hidden, bool Keep)
    {
        public Style Apply(Style style) => (style & ~Off) | On;
    }

    public void Add(string sheet)
    {
        for (var at = 0; at < sheet.Length;)
        {
            var open = sheet.IndexOf('{', at);
            var close = open < 0 ? -1 : sheet.IndexOf('}', open);
            if (close < 0)
            {
                return;
            }

            // Rules inside @media and the like don't start with a plain name and fall out here.
            foreach (var selector in sheet[at..open].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                if (selector.Length < 80 && selector.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'))
                {
                    _rules[selector] = _rules.GetValueOrDefault(selector, string.Empty) + ";" + sheet[(open + 1)..close];
                }
            }

            at = close + 1;
        }
    }

    public Css Of(HtmlNode node)
    {
        var own = node["style"];
        if (own.Length == 0 && _rules.Count == 0)
        {
            return default;
        }

        var text = _rules.GetValueOrDefault(node.Tag, string.Empty);
        foreach (var name in node["class"].Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            text += _rules.GetValueOrDefault("." + name, string.Empty) + _rules.GetValueOrDefault(node.Tag + "." + name, string.Empty);
        }

        text += ";" + own;
        if (text.Length == 1)
        {
            return default;
        }

        if (!_known.TryGetValue(text, out var css))
        {
            _known[text] = css = Parse(text);
        }

        return css;
    }

    private static Css Parse(string text)
    {
        var css = default(Css);
        foreach (var part in text.Split(';'))
        {
            var colon = part.IndexOf(':');
            if (colon < 0)
            {
                continue;
            }

            var value = part[(colon + 1)..].Replace("!important", string.Empty, StringComparison.OrdinalIgnoreCase).Trim().ToLowerInvariant();
            switch (part[..colon].Trim().ToLowerInvariant())
            {
                case "font-weight":
                    css = Set(css, Style.Bold, value is "bold" or "bolder" or "600" or "700" or "800" or "900", value is "normal" or "400" or "300");
                    break;
                case "font-style":
                    css = Set(css, Style.Italic, value is "italic" or "oblique", value == "normal");
                    break;
                case "text-decoration" or "text-decoration-line":
                    css = Set(css, Style.Underline, value.Contains("underline", StringComparison.Ordinal), value == "none");
                    css = Set(css, Style.Strike, value.Contains("line-through", StringComparison.Ordinal), value == "none");
                    break;
                case "vertical-align":
                    css = Set(css, Style.Superscript, value == "super", value == "baseline");
                    css = Set(css, Style.Subscript, value == "sub", value == "baseline");
                    break;
                case "text-align":
                    // Not "justify": most pages set it for all text, where it says nothing.
                    css = css with { Align = value switch { "center" => Align.Center, "right" => Align.Right, "left" => Align.Left, _ => css.Align } };
                    break;
                case "display":
                    css = css with { Hidden = value == "none" };
                    break;
                case "white-space":
                    css = css with { Keep = value is "pre" or "pre-wrap" };
                    break;
            }
        }

        return css;

        static Css Set(Css css, Style style, bool on, bool off) => on ? css with { On = css.On | style, Off = css.Off & ~style } : off ? css with { Off = css.Off | style, On = css.On & ~style } : css;
    }
}
