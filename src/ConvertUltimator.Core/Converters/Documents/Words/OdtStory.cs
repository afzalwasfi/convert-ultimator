using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using ConvertUltimator.Core.Converters.Documents.Layout;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Words;

// Paragraphs and what is in them.
internal sealed partial class OdtFlowReader
{
    private readonly Dictionary<(OdtLook Look, Letters Kind, SKColor? Behind), Look> _looks = [];
    private bool _inNote;
    private int _footCount;
    private int _endCount;

    /// <summary>The pieces of one paragraph while it is read.</summary>
    private sealed class Line
    {
        public List<Piece> Pieces { get; } = [];

        public List<string> Names { get; } = [];

        /// <summary>Spaces at the start and after another space don't count.</summary>
        public bool SkipSpace { get; set; } = true;
    }

    private void Paragraph(XElement element, Sink sink, ListState? list, int depth)
    {
        var style = _styles.Find("paragraph", element.Attr("style-name") ?? element.Attr("cond-style-name"));
        var level = element.Name.LocalName == "h" ? Math.Clamp(WordXml.Whole(element.Attr("outline-level"), 1), 1, OdtLevel.Most) : 0;
        if (element.Children("hidden-paragraph").Any(h => h.Attr("is-hidden") == "true"))
        {
            return;
        }

        var newPage = Break(sink, style, style.Paragraph);
        var (mark, indent) = ListOf(element, style, list, level);
        var setting = SettingOf(style.Paragraph, indent);
        var shade = OdtLook.Color(style.Paragraph["background-color"]);
        var behind = _behind;
        _behind = shade ?? behind;

        var line = new Line();
        Read(element, style.Text, line, null, depth);
        if (level > 0)
        {
            line.Names.Add(Plain(element.Value) + "|outline");
        }

        var pieces = line.Pieces;
        if (style.Paragraph.Part("drop-cap") is { } drop)
        {
            pieces = Dropped(drop, pieces, style, setting);
        }

        // The line and its distance are inside the margin here; a paragraph in a Flow has them outside.
        var border = style.Paragraph.Edges();
        if (border is not null)
        {
            setting = setting with { Left = setting.Left + border.Left.Width + border.Left.Space, Right = setting.Right + border.Right.Width + border.Right.Space };
        }

        var paragraph = new FlowParagraph(pieces)
        {
            Setting = setting,
            End = LookOf(style.Text, Letters.Latin, null),
            Before = Math.Clamp(style.Paragraph.Length("margin-top") ?? 0, 0, 5000),
            After = Math.Clamp(style.Paragraph.Length("margin-bottom") ?? 0, 0, 5000),
            Snug = style.Paragraph.Is("contextual-spacing"),
            Style = style.Name ?? "Standard",
            Heading = level is > 0 and < 10 ? level : 0,
            List = mark,
            KeepWithNext = style.Paragraph.Is("keep-with-next"),
            KeepTogether = style.Paragraph.Is("keep-together"),
            NoLonelyLines = WordXml.Whole(style.Paragraph["orphans"]) > 1 || WordXml.Whole(style.Paragraph["widows"]) > 1,
            NewPage = newPage,
            Border = border,
            Shade = shade,
            Names = line.Names,
        };
        _behind = behind;
        sink.Blocks.Add(paragraph);
    }

    // Numbers in front, and the indents that come with them.

    private sealed record Indents(float Start, float First, float? Tab);

    private (ListMark? Mark, Indents? Indent) ListOf(XElement element, OdtStyle style, ListState? list, int heading)
    {
        OdtLevel?[] levels;
        OdtLevel? own;
        OdtCounter counter;
        int at;
        int? start;
        bool counted;
        string? name;
        if (list is not null)
        {
            levels = Levels(list.Style);
            (at, counter, start, counted, name) = (list.Level, list.Counter, list.Start, list.Pending, list.StyleName);
            list.Pending = false;
        }
        else if (heading > 0 && _styles.Outline is { } outline && element.Attr("is-list-header") != "true" && !_styles.InPages)
        {
            levels = Levels(outline);
            (at, counter, counted, name) = (heading - 1, _outline, true, outline.Attr("name") ?? "Outline");
            start = element.Attr("restart-numbering") == "true" || element.Attr("start-value") is not null ? WordXml.Whole(element.Attr("start-value"), levels[at]?.Start ?? 1) : null;
        }
        else
        {
            return (null, null);
        }

        own = levels[at];
        if (own is null)
        {
            return (null, null);
        }

        var paragraph = style.Paragraph;
        var applies = own.IsOlder ? !own.IsSilent || own.Left != 0 : OfList(style, name);
        var indent = !applies ? null
            : own.IsOlder ? new Indents((paragraph.Length("margin-left") ?? 0) + own.Left, counted ? own.First + (paragraph.Length("text-indent") ?? 0) : 0, null)
            : new Indents(own.Left, counted ? own.First : 0, own.Tab);
        if (!counted)
        {
            return (null, indent);
        }

        var number = own.Next(levels, counter, at, start);
        if (own.IsSilent)
        {
            return (null, own.Left != 0 || own.First != 0 ? indent : null);
        }

        var text = own.IsBullet ? own.IsPicture ? "•" : own.Bullet : own.Label(levels, counter, at);

        // The look of the paragraph's own letters, then of the level.
        var look = _styles.Span(style.Text, element.Attr("marker-style-name"));
        look = _styles.Span(look, own.TextStyle).With(own.Text, _styles.Fonts);
        var shown = LookOf(look, Letters.Latin, null) with { Underline = false, Strike = false };
        if (own.IsBullet)
        {
            text = Bullet(text, look["font"]);
            if (SignFonts.Is(look["font"]) || look["font"] is "OpenSymbol" or "StarSymbol")
            {
                shown = shown with { Font = text is "•" or "◦" or "▪" or "–" or "-" ? "Calibri" : "Segoe UI Symbol" };
            }
        }

        return (new ListMark(text, shown, counter.Id, at, own.IsOrdered, number, own.Kind, own.Follow, own.Side), indent);
    }

    /// <summary>Whether the list decides the indents, or the paragraph with an own indent nearer to it.</summary>
    private static bool OfList(OdtStyle style, string? list)
    {
        for (var i = 0; i < style.Chain.Count; i++)
        {
            var properties = style.Chain[i].Child("paragraph-properties");
            if (properties.Attr("margin-left") is not null || properties.Attr("margin") is not null || properties.Attr("text-indent") is not null)
            {
                // An indent in the style under the one that chose the list doesn't count, and with a list from the text only the own indent does.
                return !(i == 0 && style.Automatic) && !style.Chain.Skip(i).Any(s => s.Attr("list-style-name") == list && list is not null);
            }

            if (style.Chain[i].Attr("list-style-name") == list && !(i == 0 && style.Automatic))
            {
                return true;
            }
        }

        return true;
    }

    private static string Bullet(string text, string? font)
    {
        text = SignFonts.Read(text, font);
        return string.Concat(text.EnumerateRunes().Select(r => r.Value is >= 0xE000 and <= 0xF8FF ? "•" : r.ToString()));
    }

    // Letters.

    private Look LookOf(OdtLook look, Letters kind, string? link)
    {
        if (!_looks.TryGetValue((look, kind, _behind), out var known))
        {
            _looks[(look, kind, _behind)] = known = Make();
        }

        return link is null ? known : known with { Link = link };

        Look Make()
        {
            var suffix = kind switch { Letters.Complex or Letters.Arabic => "-complex", Letters.EastAsian => "-asian", _ => string.Empty };
            var size = look.Length("font-size" + suffix) ?? look.Length("font-size") ?? 12;
            var (script, rise) = (Script.None, 0f);
            if (look["text-position"]?.Split(' ', StringSplitOptions.RemoveEmptyEntries) is { Length: > 0 } position)
            {
                var small = position.Length > 1 ? OdtLook.Percent(position[1]) ?? 1 : 1;
                if (position[0] is "super" or "sub")
                {
                    script = position[0] == "super" ? Script.Super : Script.Sub;
                }
                else if (OdtLook.Percent(position[0]) is { } high && high != 0)
                {
                    (rise, size) = (size * high, size * Math.Clamp(small, 0.1f, 1));
                }
            }

            var font = look["font" + suffix] ?? look["font"] ?? "Times New Roman";
            var back = OdtLook.Color(look["background-color"]);
            var weight = look["font-weight" + suffix] ?? "normal";
            var line = look["text-line-through-style"] ?? look["text-line-through-type"];
            return new Look
            {
                Font = SignFonts.Is(font) || font is "OpenSymbol" or "StarSymbol" ? "Segoe UI Symbol" : font,
                Size = Math.Clamp(size, 0.5f, 4000),
                Bold = weight == "bold" || (int.TryParse(weight, out var heavy) && heavy >= 600),
                Italic = look["font-style" + suffix] is "italic" or "oblique",
                Underline = look["text-underline-style"] is { } under && under != "none",
                Strike = line is not null and not "none",
                Color = OdtLook.Color(look["color"]) ?? (IsDark(back ?? _behind) ? SKColors.White : SKColors.Black),
                Back = back,
                Script = script,
                Case = look["text-transform"] == "uppercase" ? Case.Upper : look["font-variant"] == "small-caps" ? Case.Small : Case.AsIs,
                Rise = rise,
                Spacing = Math.Clamp(look.Length("letter-spacing") ?? 0, -100, 1000),
                Stretch = OdtLook.Percent(look["text-scale"]) is > 0.05f and var wide ? Math.Min(wide, 10) : 1,
            };
        }
    }

    private static bool IsDark(SKColor? color) => color is { Alpha: > 128 } c && ((c.Red * 0.3f) + (c.Green * 0.59f) + (c.Blue * 0.11f)) < 75;

    private Setting SettingOf(OdtLook look, Indents? indent)
    {
        var rtl = look["writing-mode"] is "rl-tb" or "rl" || (look["writing-mode"] is null or "page" && _page.RightToLeft);
        var start = indent?.Start ?? Math.Clamp(look.Length("margin-left") ?? 0, -5000, 5000);
        var end = Math.Clamp(look.Length("margin-right") ?? 0, -5000, 5000);
        var first = indent?.First ?? look.Length("text-indent") ?? 0;
        var side = look["text-align"] switch
        {
            "center" => Side.Center,
            "justify" => Side.Justify,
            "end" => rtl ? Side.Left : Side.Right,
            "right" => Side.Right,
            "left" => Side.Left,
            _ => rtl ? Side.Right : Side.Left,
        };

        var (rule, line) = (LineRule.Multiple, 1f);
        if (OdtLook.Percent(look["line-height"]) is { } part)
        {
            line = Math.Clamp(part, 0.06f, 50);
        }
        else if (look.Length("line-height") is > 0 and var exact)
        {
            (rule, line) = (LineRule.Exact, exact);
        }
        else if (look.Length("line-height-at-least") is > 0 and var least)
        {
            (rule, line) = (LineRule.AtLeast, least);
        }
        else if (look.Length("line-spacing") is > 0 and var between)
        {
            line = 1 + (between / (Math.Max(1, look.Length("font-size") ?? 12) * 1.17f));
        }

        var from = _tabsFromIndent ? start : 0;
        var tabs = look.Part("tab-stops").Children("tab-stop").Take(200).Select(t => new TabStop(
            (OdtLook.Points(t.Attr("position")) ?? 0) + from,
            t.Attr("type") switch { "center" => TabKind.Center, "right" => TabKind.Right, "char" => TabKind.Decimal, _ => TabKind.Left },
            t.Attr("leader-style") is null or "none" ? null : t.Attr("leader-text") is { Length: > 0 } leader ? leader[0] : t.Attr("leader-style") == "dotted" ? '.' : '_')).ToList();
        if (indent?.Tab is { } own)
        {
            tabs.Add(new TabStop(own));
        }

        return new Setting
        {
            Side = side,
            RightToLeft = rtl,
            Left = rtl ? end : start,
            Right = rtl ? start : end,
            First = Math.Clamp(first, -5000, 5000),
            Rule = rule,
            Line = line,
            Tabs = [.. tabs.OrderBy(t => t.At)],
            DefaultTab = DefaultTab(look),
        };
    }

    // The text itself.

    private void Read(XElement parent, OdtLook look, Line line, string? link, int depth)
    {
        if (depth > MostDepth * 4)
        {
            line.Pieces.Add(new TextPiece(Plain(parent.Value), LookOf(look, Letters.Latin, link)));
            return;
        }

        foreach (var node in parent.Nodes())
        {
            if (node is XText words)
            {
                Say(Collapse(words.Value, line), look, line, link);
                continue;
            }

            if (node is not XElement element)
            {
                continue;
            }

            switch (element.Name.LocalName)
            {
                case "span":
                    Read(element, _styles.Span(look, element.Attr("style-name")), line, link, depth + 1);
                    break;
                case "a" when IsText(element):
                    var under = _styles.Span(look, element.Attr("style-name") ?? "Internet_20_link");
                    Read(element, under, line, Target(element.Attr("href")) ?? link, depth + 1);
                    break;
                case "a":
                    foreach (var framed in element.Elements())
                    {
                        line.Pieces.AddRange(Drawn(framed, Target(element.Attr("href")), depth + 1));
                    }

                    break;
                case "s":
                    Say(new string(' ', Math.Clamp(WordXml.Whole(element.Attr("c"), 1), 1, 1000)), look, line, link);
                    line.SkipSpace = false;
                    break;
                case "tab":
                    line.Pieces.Add(new TabPiece(LookOf(look, Letters.Latin, link)));
                    line.SkipSpace = false;
                    break;
                case "line-break":
                    line.Pieces.Add(new LinePiece(LookOf(look, Letters.Latin, null)));
                    line.SkipSpace = false;
                    break;
                case "page-number":
                    line.Pieces.Add(new PagePiece(LookOf(look, Letters.Latin, link), false, element.Attr("num-format") is { Length: > 0 } format ? OdtLevel.KindOf(format) : null));
                    line.SkipSpace = false;
                    break;
                case "page-count":
                    line.Pieces.Add(new PagePiece(LookOf(look, Letters.Latin, link), true, element.Attr("num-format") is { Length: > 0 } total ? OdtLevel.KindOf(total) : null));
                    line.SkipSpace = false;
                    break;
                case "bookmark" or "bookmark-start" or "reference-mark" or "reference-mark-start":
                    if (element.Attr("name") is { Length: > 0 } place)
                    {
                        line.Names.Add(place);
                    }

                    break;
                case "note":
                    if (Note(element, look, depth) is { } note)
                    {
                        line.Pieces.Add(note);
                        line.SkipSpace = false;
                    }

                    break;
                case "ruby":
                    Read(element.Child("ruby-base") ?? element, look, line, link, depth + 1);
                    if (element.Child("ruby-text") is { Value.Length: > 0 } above)
                    {
                        Say($"（{above.Value}）", look.With(new XElement("p", new XAttribute("font-size", "60%"), new XAttribute("font-size-asian", "60%"))), line, link);
                    }

                    break;
                case "placeholder" when element.Value is ['<', .. { Length: > 0 } prompt, '>'] && !element.HasElements:
                    Say(prompt, look, line, link);
                    line.SkipSpace = false;
                    break;
                case "hidden-text" when element.Attr("is-hidden") == "true":
                    break;
                case "fieldmark" when element.Attr("type")?.Contains("CHECKBOX", StringComparison.OrdinalIgnoreCase) == true:
                    Say(element.Children("param").Any(p => p.Attr("name") == "Checkbox_Checked" && p.Attr("value") == "true") ? "☒" : "☐", look, line, link);
                    break;

                // Marks and lists of choices, which show nothing.
                case "tracked-changes" or "annotation" or "annotation-end" or "bookmark-end" or "reference-mark-end" or "change" or "change-start" or "change-end" or "soft-page-break" or "event-listeners"
                    or "toc-mark" or "toc-mark-start" or "toc-mark-end" or "user-index-mark" or "alphabetical-index-mark" or "alphabetical-index-mark-start" or "alphabetical-index-mark-end" or "label" or "param"
                    or "fieldmark-start" or "fieldmark-end" or "fieldmark-separator" or "hidden-paragraph" or "script" or "variable-decls":
                    break;
                default:
                    if (IsText(element))
                    {
                        // Fields show their stored result: dates, references, sequences.
                        Read(element, look, line, link, depth + 1);
                    }
                    else
                    {
                        line.Pieces.AddRange(Drawn(element, link, depth + 1));
                    }

                    break;
            }
        }

        static bool IsText(XElement e) => !e.Name.NamespaceName.Contains("drawing", StringComparison.Ordinal) && !e.Name.NamespaceName.Contains("dr3d", StringComparison.Ordinal);
    }

    /// <summary>Line ends and rows of spaces in the file are one space in the text.</summary>
    private static string Collapse(string text, Line line)
    {
        var result = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (c is ' ' or '\t' or '\r' or '\n')
            {
                if (!line.SkipSpace)
                {
                    result.Append(' ');
                }

                line.SkipSpace = true;
            }
            else
            {
                result.Append(c);
                line.SkipSpace = false;
            }
        }

        return result.ToString();
    }

    private void Say(string text, OdtLook look, Line line, string? link)
    {
        if (text.Length == 0 || look["display"] == "none")
        {
            return;
        }

        if (SignFonts.Is(look["font"]) || text.AsSpan().ContainsAnyInRange('\uE000', '\uF0FF'))
        {
            text = SignFonts.Read(text, look["font"]);
        }

        if (look["text-transform"] is "lowercase" or "capitalize")
        {
            var culture = System.Globalization.CultureInfo.InvariantCulture.TextInfo;
            text = look["text-transform"] == "lowercase" ? culture.ToLower(text) : culture.ToTitleCase(text);
        }

        var from = 0;
        var kind = LetterKind.Of(text, 0, false, Letters.Latin);
        for (var i = 1; i <= text.Length; i++)
        {
            var next = i == text.Length ? (Letters)(-1) : LetterKind.Of(text, i, false, kind);
            if (next == kind)
            {
                continue;
            }

            var (part, shown) = (text[from..i], LookOf(look, kind, link));
            if (line.Pieces.Count > 0 && line.Pieces[^1] is TextPiece last && last.Text.Length < 2000 && last.Look == shown)
            {
                line.Pieces[^1] = new TextPiece(last.Text + part, shown);
            }
            else
            {
                line.Pieces.Add(new TextPiece(part, shown));
            }

            (from, kind) = (i, next);
        }
    }

    private static string? Target(string? href)
    {
        if (href is null)
        {
            return null;
        }

        if (href.StartsWith('#') && href.Length > 1)
        {
            // "#1.2.Heading|outline" names a heading by its text.
            return href.EndsWith("|outline", StringComparison.Ordinal) ? "#" + Plain(LeadingNumber().Replace(href[1..^8], string.Empty)) + "|outline" : href;
        }

        return href.StartsWith("http:", StringComparison.OrdinalIgnoreCase) || href.StartsWith("https:", StringComparison.OrdinalIgnoreCase) || href.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)
            || href.StartsWith("tel:", StringComparison.OrdinalIgnoreCase) || href.StartsWith("ftp:", StringComparison.OrdinalIgnoreCase) ? href : null;
    }

    [GeneratedRegex(@"^\d+(\.\d+)*\.?\s*", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex LeadingNumber();

    private static string Plain(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>The large first letters go into a box of their own beside the text.</summary>
    private List<Piece> Dropped(XElement drop, List<Piece> pieces, OdtStyle style, Setting setting)
    {
        var lines = Math.Clamp(WordXml.Whole(drop.Attr("lines"), 1), 1, 20);
        if (lines < 2 || pieces.FindIndex(p => p is not FloatPiece) is var at && (at < 0 || pieces[at] is not TextPiece { Text.Length: > 0 }))
        {
            return pieces;
        }

        var first = (TextPiece)pieces[at];
        var word = first.Text.IndexOf(' ') is > 0 and var end ? end : first.Text.Length;
        var length = drop.Attr("length") == "word" ? word : Math.Clamp(WordXml.Whole(drop.Attr("length"), 1), 1, first.Text.Length);
        if (length < first.Text.Length && char.IsHighSurrogate(first.Text[length - 1]))
        {
            length++;
        }

        var normal = new SetText([new TextPiece("x", first.Look)], setting with { Left = 0, Right = 0, First = 0, Tabs = [] }, first.Look).Widths().Most;
        var tall = first.Look.Size * 1.17f * (setting.Rule == LineRule.Multiple ? setting.Line : 1) * lines;
        if (normal <= 0 || tall <= 0)
        {
            return pieces;
        }

        // Capitals reach from the top of the first line to the foot of the last: about seven tenths of their size.
        var look = LookOf(_styles.Span(style.Text, drop.Attr("style-name")), Letters.Latin, first.Look.Link) with { Size = (tall - (first.Look.Size * 0.45f)) / 0.7f };
        var letters = new TextPiece(first.Text[..length], look);
        var own = Setting.Default with { Rule = LineRule.Exact, Line = tall };
        var box = new FloatPiece(new SetText([letters], own, look).Widths().Most + 0.5f, tall)
        {
            Wrap = Wrap.Around,
            Away = new SKRect(0, 0, OdtLook.Points(drop.Attr("distance")) ?? 0, 0),
            Blocks = [new FlowParagraph([letters]) { Setting = own, End = look }],
            Padding = default,
        };
        var rest = first.Text[length..];
        return [.. pieces.Take(at), box, .. rest.Length > 0 ? [first with { Text = rest }] : Array.Empty<Piece>(), .. pieces.Skip(at + 1)];
    }

    // Notes.

    private NotePiece? Note(XElement element, OdtLook look, int depth)
    {
        if (_inNote || depth > MostDepth || element.Child("note-body") is not { } body)
        {
            return null;
        }

        var atEnd = element.Attr("note-class") == "endnote";
        var rules = _styles.Notes.GetValueOrDefault(atEnd ? "endnote" : "footnote");
        var number = (atEnd ? ++_endCount : ++_footCount) + WordXml.Whole(rules.Attr("start-value"));
        var citation = element.Child("note-citation");
        var mark = citation.Attr("label") ?? (citation?.Value is { Length: > 0 } stored ? stored : Numbering.Text(number, OdtLevel.KindOf(rules.Attr("num-format"))));

        var raised = new XElement("p", new XAttribute("text-position", "super 58%"));
        var anchor = rules.Attr("citation-body-style-name") is { } name && _styles.Has("text", name) ? _styles.Span(look, name) : look.With(raised);
        var (room, behind, pages) = (_room, _behind, _styles.InPages);
        _room = Math.Max(20, _page.PageWidth - _page.Left - _page.Right);
        _behind = null;
        _inNote = true;
        var sink = new Sink(main: false);
        _inside++;
        Walk(body, sink, null, 0);
        _inside--;
        (_room, _behind, _inNote) = (room, behind, false);

        // The number stands in front of the note's own text.
        var first = sink.Blocks.FindIndex(b => b is FlowParagraph);
        var paragraph = first >= 0 ? (FlowParagraph)sink.Blocks[first] : new FlowParagraph([]);
        var source = body.Elements().FirstOrDefault(e => e.Name.LocalName is "p" or "h");
        var front = LookOf(_styles.Span(_styles.Find("paragraph", source.Attr("style-name")).Text, rules.Attr("citation-style-name")), Letters.Latin, null);
        var start = new List<Piece> { new TextPiece(mark, front) };
        if (paragraph.Setting.First < 0 && paragraph.Pieces.FirstOrDefault() is not TabPiece)
        {
            start.Add(new TabPiece(front));
        }

        else if (_gapAfterMark && paragraph.Pieces.FirstOrDefault() is TextPiece { Text: [not ' ', ..] })
        {
            start[0] = new TextPiece(mark + " ", front);
        }

        paragraph = paragraph with { Pieces = [.. start, .. paragraph.Pieces] };
        if (first >= 0)
        {
            sink.Blocks[first] = paragraph;
        }
        else
        {
            sink.Blocks.Insert(0, paragraph);
        }

        return new NotePiece(mark, LookOf(anchor, Letters.Latin, null), sink.Blocks, atEnd);
    }
}
