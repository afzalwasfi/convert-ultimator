using System.Globalization;
using System.Text;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.TextFiles;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Words;

/// <summary>Writes looks for OpenDocument: named styles, and automatic ones for what is different at single places.</summary>
internal sealed class OdtLooks
{
    /// <param name="Name">As it is written in the file; people see <paramref name="Shown"/>.</param>
    internal sealed record Style(string Name, string Shown, string[] Paragraph, string[] Letters, IReadOnlyList<TabStop> Tabs, float Start, int Heading);

    private readonly Dictionary<string, Style> _styles = [];
    private readonly Style _normal;
    private readonly SortedSet<string> _fonts = new(StringComparer.Ordinal);

    public OdtLooks(Flow flow)
    {
        var styles = FlowParts.Styles(flow, p => string.Concat(Properties(p)) + TabsOf(p.Setting.Tabs, 0));
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var style in styles)
        {
            var shown = style.Name == "Normal" ? "Standard" : style.Name.Length > 0 && char.IsAsciiLetterLower(style.Name[0]) ? char.ToUpperInvariant(style.Name[0]) + style.Name[1..] : style.Name;
            var name = NameOf(shown);
            while (!names.Add(name))
            {
                name += "_";
            }

            var p = style.Paragraph;
            _styles[style.Name] = new Style(name, shown, Properties(p), Letters(style.Look), p.Setting.Tabs, Start(p.Setting), p.Heading);
        }

        _normal = _styles["Normal"];
    }

    /// <summary>The automatic styles of the part that is being written.</summary>
    public OdtPool Pool { get; set; } = new("");

    public Style Normal => _normal;

    public Style Find(FlowParagraph paragraph) => _styles.GetValueOrDefault(FlowParts.StyleOf(paragraph)) ?? _normal;

    /// <summary>Letters, digits and _xx_ for the rest.</summary>
    public static string NameOf(string text)
    {
        var name = new StringBuilder();
        foreach (var c in text)
        {
            name.Append(char.IsAsciiLetter(c) || (char.IsAsciiDigit(c) && name.Length > 0) || (char.IsLetter(c) && !char.IsSurrogate(c)) ? c : $"_{(int)c:x}_");
        }

        return name.Length == 0 ? "_" : name.ToString();
    }

    public StringBuilder Styles(string? language, float tab)
    {
        var parts = (language ?? string.Empty).Split('-');
        var tongue = parts[0].Length is 2 or 3 && parts[0].All(char.IsAsciiLetter) ? $" fo:language=\"{parts[0].ToLowerInvariant()}\" fo:country=\"{(parts.Length > 1 && parts[^1].Length == 2 && parts[^1].All(char.IsAsciiLetter) ? parts[^1].ToUpperInvariant() : "none")}\"" : string.Empty;
        var text = new StringBuilder("<style:default-style style:family=\"graphic\"><style:graphic-properties style:flow-with-text=\"false\"/><style:text-properties").Append(string.Concat(_normal.Letters)).Append("/></style:default-style>");
        text.Append($"<style:default-style style:family=\"paragraph\"><style:paragraph-properties style:tab-stop-distance=\"{Length(Math.Max(1, tab))}\"/><style:text-properties{string.Concat(_normal.Letters)}{tongue}/></style:default-style><style:default-style style:family=\"table\"><style:table-properties table:border-model=\"collapsing\"/></style:default-style>");
        var usual = Properties(new FlowParagraph([]));
        foreach (var style in _styles.Values)
        {
            var isNormal = style == _normal;
            var parent = isNormal ? string.Empty : $" style:parent-style-name=\"{_normal.Name}\"";
            var outline = style.Heading is > 0 and < 10 ? $" style:default-outline-level=\"{style.Heading}\"" : string.Empty;
            text.Append($"<style:style style:name=\"{style.Name}\" style:display-name=\"{HtmlWriter.Escape(style.Shown)}\" style:family=\"paragraph\"{parent}{outline} style:class=\"text\">");
            var properties = Different(style.Paragraph, isNormal ? usual : _normal.Paragraph);
            var tabs = TabsOf(style.Tabs, style.Start);
            text.Append(properties.Length + tabs.Length == 0 ? string.Empty : $"<style:paragraph-properties{properties}>{(tabs.Length > 0 ? $"<style:tab-stops>{tabs}</style:tab-stops>" : string.Empty)}</style:paragraph-properties>");
            var letters = isNormal ? string.Empty : Different(style.Letters, _normal.Letters);
            text.Append(letters.Length == 0 ? string.Empty : $"<style:text-properties{letters}/>").Append("</style:style>");
        }

        return text;
    }

    public StringBuilder Fonts()
    {
        var text = new StringBuilder("<office:font-face-decls>");
        foreach (var font in _fonts)
        {
            text.Append($"<style:font-face style:name=\"{HtmlWriter.Escape(font)}\" svg:font-family=\"{HtmlWriter.Escape(font.Contains(' ', StringComparison.Ordinal) ? $"'{font}'" : font)}\"/>");
        }

        return text.Append("</office:font-face-decls>");
    }

    /// <summary>The style for one paragraph: its named style, or an automatic one with what is different.</summary>
    /// <param name="extra">More attributes of the style, such as the pages that start here.</param>
    /// <param name="breaks">Attributes about breaks before it.</param>
    /// <param name="level">The list decides the indents when they are as the list has them.</param>
    public string Paragraph(FlowParagraph paragraph, Style style, string extra, string breaks, ListLevel? level)
    {
        var own = Properties(paragraph);
        var under = style.Paragraph;
        if (level is not null)
        {
            // The two indents come first. Those of the list stay unless the paragraph has others.
            under = [.. under];
            if (paragraph.Border is null && Same(level.Left, Start(paragraph.Setting)) && Same(level.First, paragraph.Setting.First))
            {
                (under[0], under[1]) = (own[0], own[1]);
            }
            else
            {
                (under[0], under[1]) = (string.Empty, string.Empty);
            }
        }

        var properties = Different(own, under) + breaks;
        var start = Start(paragraph.Setting);
        var (tabs, tabsUnder) = (TabsOf(paragraph.Setting.Tabs, start), TabsOf(style.Tabs, style.Start));
        var inside = tabs == tabsUnder ? string.Empty : $"<style:tab-stops>{tabs}</style:tab-stops>";
        var letters = Different(Letters(FlowParts.Plain(paragraph.End)), style.Letters);

        // Letters of a paragraph style count for all text in it, so only empty paragraphs say how high they are.
        letters = paragraph.Pieces.Count == 0 ? letters : string.Empty;
        if (properties.Length + inside.Length + letters.Length + extra.Length == 0)
        {
            return style.Name;
        }

        return Pool.Name("P", "paragraph", style.Name, extra, (properties.Length + inside.Length > 0 ? $"<style:paragraph-properties{properties}>{inside}</style:paragraph-properties>" : string.Empty) + (letters.Length > 0 ? $"<style:text-properties{letters}/>" : string.Empty));

        static bool Same(float a, float b) => Math.Abs(a - b) < 0.05f;
    }

    /// <returns>Null when the letters are as in the style.</returns>
    public string? Text(Look look, Style style)
    {
        var letters = Different(Letters(FlowParts.Plain(look)), style.Letters);
        return letters.Length == 0 ? null : Pool.Name("T", "text", null, string.Empty, $"<style:text-properties{letters}/>");
    }

    public static string Different(string[] own, string[] under) => string.Concat(own.Where((value, i) => value != under[i]));

    public static float Start(Setting setting) => setting.RightToLeft ? setting.Right : setting.Left;

    private static string TabsOf(IReadOnlyList<TabStop> tabs, float start) => string.Concat(tabs.Select(t =>
        $"<style:tab-stop style:position=\"{Length(t.At - start)}\"{t.Kind switch { TabKind.Center => " style:type=\"center\"", TabKind.Right => " style:type=\"right\"", TabKind.Decimal => " style:type=\"char\" style:char=\".\"", _ => string.Empty }}"
        + (t.Leader is { } leader ? $" style:leader-style=\"{(leader is '.' or '·' ? "dotted" : "solid")}\" style:leader-text=\"{HtmlWriter.Escape(DocumentText.Clean(leader.ToString()))}\"" : string.Empty) + "/>"));

    private static string[] Properties(FlowParagraph p)
    {
        var s = p.Setting;
        var b = p.Border ?? Edges.None;

        // The line and its distance count as a part of the margin here.
        var (left, right) = (s.Left - Room(b.Left), s.Right - Room(b.Right));
        var (start, end) = s.RightToLeft ? (right, left) : (left, right);
        return
        [
            $" fo:margin-left=\"{Length(start)}\"",
            $" fo:text-indent=\"{Length(s.First)}\"",
            $" fo:margin-right=\"{Length(end)}\"",
            $" fo:margin-top=\"{Length(Math.Max(0, p.Before))}\"",
            $" fo:margin-bottom=\"{Length(Math.Max(0, p.After))}\"",
            s.Rule switch
            {
                LineRule.Exact => $" fo:line-height=\"{Length(Math.Max(0.1f, s.Line))}\"",
                LineRule.AtLeast => $" style:line-height-at-least=\"{Length(Math.Max(0, s.Line))}\"",
                _ => string.Create(CultureInfo.InvariantCulture, $" fo:line-height=\"{Math.Round(Math.Clamp(s.Line, 0.06f, 100) * 100)}%\""),
            },
            " fo:text-align=\"" + s.Side switch { Side.Center => "center", Side.Justify => "justify", Side.Right => s.RightToLeft ? "start" : "end", Side.Left => s.RightToLeft ? "end" : "start", _ => "start" } + "\"",
            $" fo:keep-with-next=\"{(p.KeepWithNext ? "always" : "auto")}\"",
            $" fo:keep-together=\"{(p.KeepTogether ? "always" : "auto")}\"",
            p.NoLonelyLines ? " fo:orphans=\"2\" fo:widows=\"2\"" : " fo:orphans=\"0\" fo:widows=\"0\"",
            $" fo:background-color=\"{(p.Shade is { } shade ? DocxHex(shade) : "transparent")}\"",
            Lines(b, new SKRect(b.Left.Space, b.Top.Space, b.Right.Space, b.Bottom.Space)),
            $" style:writing-mode=\"{(s.RightToLeft ? "rl-tb" : "lr-tb")}\"",
            $" style:contextual-spacing=\"{(p.Snug ? "true" : "false")}\"",
        ];
    }

    private static float Room(Edge edge) => edge.Width > 0 ? edge.Width + edge.Space : 0;

    private static string DocxHex(SKColor color) => "#" + DocxLooks.Hex(color);

    public static string Color(SKColor? color) => color is { } c ? DocxHex(c) : "transparent";

    public static string Lines(Edges b, SKRect padding) =>
        $"{Line("top", b.Top)}{Line("left", b.Left)}{Line("bottom", b.Bottom)}{Line("right", b.Right)} fo:padding-top=\"{Length(padding.Top)}\" fo:padding-left=\"{Length(padding.Left)}\" fo:padding-bottom=\"{Length(padding.Bottom)}\" fo:padding-right=\"{Length(padding.Right)}\"";

    private static string Line(string side, Edge edge)
    {
        if (edge.Width <= 0)
        {
            return $" fo:border-{side}=\"none\"";
        }

        var kind = edge.Kind switch { EdgeKind.Dotted => "dotted", EdgeKind.Dashed => "dashed", EdgeKind.Double => "double", _ => "solid" };
        var third = Length(edge.Width / 3);
        return $" fo:border-{side}=\"{Length(edge.Width)} {kind} {DocxHex(edge.Color)}\"" + (edge.Kind == EdgeKind.Double ? $" style:border-line-width-{side}=\"{third} {third} {third}\"" : string.Empty);
    }

    public static string Length(float points) => string.Create(CultureInfo.InvariantCulture, $"{(float.IsFinite(points) ? Math.Clamp(points, -20_000, 20_000) : 0):0.###}pt");

    public string[] Letters(Look look)
    {
        var font = DocumentText.Clean(look.Font);
        _fonts.Add(font);
        font = HtmlWriter.Escape(font);
        string Three(string name, string value) => $" {(name.StartsWith("font-name", StringComparison.Ordinal) ? "style" : "fo")}:{name}=\"{value}\" style:{name}-asian=\"{value}\" style:{name}-complex=\"{value}\"";
        return
        [
            Three("font-name", font),
            Three("font-size", Length(Math.Max(1, look.Size))),
            Three("font-weight", look.Bold ? "bold" : "normal"),
            Three("font-style", look.Italic ? "italic" : "normal"),
            $" fo:color=\"#{look.Color.Red:x2}{look.Color.Green:x2}{look.Color.Blue:x2}\"",
            look.Underline ? " style:text-underline-style=\"solid\" style:text-underline-width=\"auto\" style:text-underline-color=\"font-color\"" : " style:text-underline-style=\"none\"",
            look.Strike ? " style:text-line-through-style=\"solid\" style:text-line-through-type=\"single\"" : " style:text-line-through-style=\"none\" style:text-line-through-type=\"none\"",
            $" fo:background-color=\"{Color(look.Back is { Alpha: > 0 } back ? back : null)}\"",
            look.Script switch
            {
                Script.Super => " style:text-position=\"super 58%\"",
                Script.Sub => " style:text-position=\"sub 58%\"",
                _ when look.Rise != 0 => string.Create(CultureInfo.InvariantCulture, $" style:text-position=\"{Math.Clamp((int)Math.Round(look.Rise / Math.Max(1, look.Size) * 100), -100, 100)}% 100%\""),
                _ => " style:text-position=\"0% 100%\"",
            },
            $" fo:text-transform=\"{(look.Case == Case.Upper ? "uppercase" : "none")}\"",
            $" fo:font-variant=\"{(look.Case == Case.Small ? "small-caps" : "normal")}\"",
            $" fo:letter-spacing=\"{(look.Spacing == 0 ? "normal" : Length(look.Spacing))}\"",
            string.Create(CultureInfo.InvariantCulture, $" style:text-scale=\"{Math.Clamp((int)Math.Round(look.Stretch * 100), 1, 600)}%\""),
        ];
    }
}

/// <summary>Styles for single places, each written once however often it is used.</summary>
/// <param name="prefix">Keeps the names of two parts apart.</param>
internal sealed class OdtPool(string prefix)
{
    private readonly Dictionary<string, string> _names = [];
    private readonly Dictionary<string, int> _counts = [];

    public StringBuilder Text { get; } = new();

    public string Name(string letter, string family, string? parent, string extra, string properties)
    {
        var key = $"{family}|{parent}|{extra}|{properties}";
        if (!_names.TryGetValue(key, out var name))
        {
            var number = _counts[letter] = _counts.GetValueOrDefault(letter) + 1;
            _names[key] = name = prefix + letter + number.ToString(CultureInfo.InvariantCulture);
            Text.Append($"<style:style style:name=\"{name}\" style:family=\"{family}\"{(parent is null ? string.Empty : $" style:parent-style-name=\"{parent}\"")}{extra}>{properties}</style:style>");
        }

        return name;
    }
}
