using System.Globalization;
using System.Text;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.TextFiles;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Words;

/// <summary>
/// Writes looks for Word. A <see cref="Flow"/> only knows how each paragraph ends up looking, so the most common look of a style becomes the style,
/// and paragraphs and letters only say what is different about them.
/// </summary>
internal sealed class DocxLooks
{
    // Every property is always written out in full first, in the order Word wants. Those that are as in the style are left out then.
    private const int KeepNext = 0, KeepLines = 1, Widows = 2, Border = 3, Shade = 4, Tabs = 5, Bidi = 6, Spacing = 7, Ind = 8, Snug = 9, Align = 10, Outline = 11;

    /// <param name="Paragraph">All properties of its paragraphs.</param>
    internal sealed record Style(string Id, string Name, string[] Paragraph, string[] Letters, IReadOnlyList<TabStop> Tabs);

    private readonly Dictionary<string, Style> _styles = [];
    private readonly Style _normal;

    public DocxLooks(Flow flow)
    {
        var groups = new Dictionary<string, List<FlowParagraph>>();
        foreach (var paragraph in FlowParts.Paragraphs(flow))
        {
            var name = FlowParts.StyleOf(paragraph);
            if (!groups.TryGetValue(name, out var group))
            {
                groups[name] = group = [];
            }

            group.Add(paragraph);
        }

        _normal = groups.Remove("Normal", out var plain) ? Make("Normal", "Normal", plain) : Usual(groups);
        _styles["Normal"] = _normal;
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Normal" };
        foreach (var (name, group) in groups)
        {
            var id = name.StartsWith("heading ", StringComparison.Ordinal) && name.Length == 9 ? "Heading" + name[8] : string.Concat(name.Where(char.IsAsciiLetterOrDigit));
            id = id.Length == 0 ? "Style" : id;
            for (var n = 2; !ids.Add(id); n++)
            {
                id += n.ToString(CultureInfo.InvariantCulture);
            }

            _styles[name] = Make(id, name, group);
        }
    }

    public Style Find(FlowParagraph paragraph) => _styles.GetValueOrDefault(FlowParts.StyleOf(paragraph)) ?? _normal;

    /// <summary>For files where every paragraph has a style of its own: letters as in most of the text.</summary>
    private static Style Usual(Dictionary<string, List<FlowParagraph>> groups)
    {
        var most = groups.Values.OrderByDescending(g => g.Sum(p => p.Pieces.OfType<TextPiece>().Sum(t => t.Text.Length))).FirstOrDefault();
        var look = most is null ? Look.Default : FlowParts.MainLook(most[0]);
        return new Style("Normal", "Normal", Properties(new FlowParagraph([])), Letters(look), []);
    }

    private static Style Make(string id, string name, List<FlowParagraph> group)
    {
        // The most common look, and of equals the first. Large documents show it soon enough.
        var some = group.Where(p => p.Pieces.Count > 0).Take(2000).DefaultIfEmpty(group[0]).ToList();
        var paragraph = some.GroupBy(p => string.Concat(Properties(p))).MaxBy(g => g.Count())!.First();
        var look = some.Select(FlowParts.MainLook).GroupBy(l => l).MaxBy(g => g.Count())!.Key;
        return new Style(id, name, Properties(paragraph), Letters(look), paragraph.Setting.Tabs);
    }

    public StringBuilder Styles(string? language, string names)
    {
        var tongue = language is { Length: > 1 and < 20 } && language.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') ? $"<w:lang w:val=\"{language}\"/>" : string.Empty;
        var text = new StringBuilder($"<w:styles {names}><w:docDefaults><w:rPrDefault><w:rPr>{string.Concat(_normal.Letters)}{tongue}</w:rPr></w:rPrDefault><w:pPrDefault/></w:docDefaults>");
        var usual = Properties(new FlowParagraph([]) { NoLonelyLines = true });
        foreach (var style in _styles.Values)
        {
            var normal = style == _normal;
            text.Append(CultureInfo.InvariantCulture, $"<w:style w:type=\"paragraph\"{(normal ? " w:default=\"1\"" : IsBuiltIn(style.Name) ? string.Empty : " w:customStyle=\"1\"")} w:styleId=\"{style.Id}\"><w:name w:val=\"{HtmlWriter.Escape(style.Name)}\"/>");
            text.Append(normal ? string.Empty : "<w:basedOn w:val=\"Normal\"/>").Append("<w:qFormat/><w:pPr>");
            Compare(text, style.Paragraph, normal ? usual : _normal.Paragraph, normal ? [] : _normal.Tabs, null, null);
            text.Append("</w:pPr>").Append(normal ? string.Empty : Difference("w:rPr", style.Letters, _normal.Letters)).Append("</w:style>");
        }

        return text.Append("<w:style w:type=\"table\" w:default=\"1\" w:styleId=\"TableNormal\"><w:name w:val=\"Normal Table\"/><w:uiPriority w:val=\"99\"/><w:semiHidden/><w:unhideWhenUsed/><w:tblPr><w:tblInd w:w=\"0\" w:type=\"dxa\"/><w:tblCellMar><w:top w:w=\"0\" w:type=\"dxa\"/><w:left w:w=\"0\" w:type=\"dxa\"/><w:bottom w:w=\"0\" w:type=\"dxa\"/><w:right w:w=\"0\" w:type=\"dxa\"/></w:tblCellMar></w:tblPr></w:style></w:styles>");
    }

    private static bool IsBuiltIn(string name) => name.StartsWith("heading ", StringComparison.Ordinal) || name is "Title" or "Subtitle" or "header" or "footer" or "List Paragraph" or "Quote" or "caption" or "Body Text" or "footnote text" or "endnote text";

    /// <summary>What goes into pPr before the look of the paragraph mark.</summary>
    /// <param name="numbers">The list it is in.</param>
    /// <param name="listIndent">The indent the list gives it.</param>
    public void Paragraph(StringBuilder text, FlowParagraph paragraph, Style style, string? numbers, string? listIndent)
    {
        text.Append(style == _normal ? string.Empty : $"<w:pStyle w:val=\"{style.Id}\"/>");
        var own = Properties(paragraph);
        Compare(text, own, style.Paragraph, style.Tabs, (paragraph.NewPage ? "<w:pageBreakBefore/>" : string.Empty, numbers), listIndent);
    }

    private static void Compare(StringBuilder text, string[] own, string[] under, IReadOnlyList<TabStop> tabsUnder, (string NewPage, string? Numbers)? extra, string? listIndent)
    {
        for (var i = 0; i < own.Length; i++)
        {
            if (i == Widows)
            {
                text.Append(extra?.NewPage);
            }

            var other = i == Ind ? listIndent ?? under[i] : under[i];
            if (own[i] != other)
            {
                if (i == Tabs)
                {
                    // Tabs of the style stay until they are cleared one by one.
                    var clear = string.Concat(tabsUnder.Select(t => Whole(t.At)).Distinct().Where(at => !own[i].Contains($"w:pos=\"{at}\"", StringComparison.Ordinal)).Select(at => $"<w:tab w:val=\"clear\" w:pos=\"{at}\"/>"));
                    text.Append(clear.Length + own[i].Length > 0 ? $"<w:tabs>{clear}{own[i]}</w:tabs>" : string.Empty);
                }
                else
                {
                    text.Append(own[i]);
                }
            }

            if (i == Widows)
            {
                text.Append(extra?.Numbers);
            }
        }
    }

    private static string[] Properties(FlowParagraph p)
    {
        var s = p.Setting;
        var all = new string[12];
        all[KeepNext] = p.KeepWithNext ? "<w:keepNext/>" : "<w:keepNext w:val=\"0\"/>";
        all[KeepLines] = p.KeepTogether ? "<w:keepLines/>" : "<w:keepLines w:val=\"0\"/>";
        all[Widows] = p.NoLonelyLines ? "<w:widowControl/>" : "<w:widowControl w:val=\"0\"/>";
        var b = p.Border ?? Edges.None;
        all[Border] = $"<w:pBdr>{Line("top", b.Top)}{Line("left", b.Left)}{Line("bottom", b.Bottom)}{Line("right", b.Right)}</w:pBdr>";
        all[Shade] = $"<w:shd w:val=\"clear\" w:color=\"auto\" w:fill=\"{(p.Shade is { } shade ? Hex(shade) : "auto")}\"/>";
        all[Tabs] = string.Concat(s.Tabs.DistinctBy(t => Whole(t.At)).Select(t =>
            $"<w:tab w:val=\"{t.Kind switch { TabKind.Center => "center", TabKind.Right => "right", TabKind.Decimal => "decimal", _ => "left" }}\"{t.Leader switch { null => string.Empty, '.' => " w:leader=\"dot\"", '-' => " w:leader=\"hyphen\"", '·' => " w:leader=\"middleDot\"", _ => " w:leader=\"underscore\"" }} w:pos=\"{Whole(t.At)}\"/>"));
        all[Bidi] = s.RightToLeft ? "<w:bidi/>" : "<w:bidi w:val=\"0\"/>";
        var (rule, line) = s.Rule switch
        {
            LineRule.Exact => ("exact", Math.Max(1, Whole(s.Line))),
            LineRule.AtLeast => ("atLeast", Math.Max(0, Whole(s.Line))),
            _ => ("auto", (int)Math.Round(Math.Clamp(s.Line, 0.05f, 100) * 240)),
        };
        all[Spacing] = $"<w:spacing w:before=\"{Math.Max(0, Whole(p.Before))}\" w:after=\"{Math.Max(0, Whole(p.After))}\" w:line=\"{line}\" w:lineRule=\"{rule}\"/>";

        // In Word "left" is the side where lines start.
        all[Ind] = Indent(s.RightToLeft ? s.Right : s.Left, s.RightToLeft ? s.Left : s.Right, s.First);
        all[Snug] = p.Snug ? "<w:contextualSpacing/>" : "<w:contextualSpacing w:val=\"0\"/>";
        all[Align] = "<w:jc w:val=\"" + s.Side switch { Side.Center => "center", Side.Justify => "both", Side.Right => s.RightToLeft ? "left" : "right", Side.Left => s.RightToLeft ? "right" : "left", _ => "left" } + "\"/>";
        all[Outline] = $"<w:outlineLvl w:val=\"{(p.Heading is > 0 and < 10 ? p.Heading - 1 : 9)}\"/>";
        return all;
    }

    public static string Indent(float start, float end, float first) =>
        $"<w:ind w:left=\"{Whole(start)}\" w:right=\"{Whole(end)}\" {(first < 0 ? $"w:hanging=\"{-Whole(first)}\"" : $"w:firstLine=\"{Whole(first)}\"")}/>";

    private static int Whole(float points) => (int)Math.Round(Math.Clamp(points, -1580, 1580) * 20);

    public static string Hex(SKColor color)
    {
        // Word has no colours one can see through here, so white shines through instead.
        var c = color.Alpha == 255 ? color : WordXml.Blend(color, SKColors.White, color.Alpha / 255f);
        return $"{c.Red:X2}{c.Green:X2}{c.Blue:X2}";
    }

    public static string Line(string name, Edge edge)
    {
        if (edge.Width <= 0)
        {
            return $"<w:{name} w:val=\"nil\"/>";
        }

        var width = edge.Kind == EdgeKind.Double ? edge.Width / 3 : edge.Width;
        return string.Create(CultureInfo.InvariantCulture, $"<w:{name} w:val=\"{edge.Kind switch { EdgeKind.Dotted => "dotted", EdgeKind.Dashed => "dashed", EdgeKind.Double => "double", _ => "single" }}\" w:sz=\"{Math.Clamp((int)Math.Round(width * 8), 2, 96)}\" w:space=\"{Math.Clamp((int)Math.Round(edge.Space), 0, 31)}\" w:color=\"{Hex(edge.Color)}\"/>");
    }

    // Letters.

    public static string[] Letters(Look look)
    {
        var font = HtmlWriter.Escape(DocumentText.Clean(look.Font));
        string Switch(string name, bool on) => on ? $"<w:{name}/>" : $"<w:{name} w:val=\"0\"/>";
        var size = (int)Math.Round(Math.Clamp(look.Size, 1, 1638) * 2);
        return
        [
            $"<w:rFonts w:ascii=\"{font}\" w:hAnsi=\"{font}\" w:eastAsia=\"{font}\" w:cs=\"{font}\"/>",
            Switch("b", look.Bold),
            Switch("bCs", look.Bold),
            Switch("i", look.Italic),
            Switch("iCs", look.Italic),
            Switch("caps", look.Case == Case.Upper),
            Switch("smallCaps", look.Case == Case.Small),
            Switch("strike", look.Strike),
            $"<w:color w:val=\"{Hex(look.Color)}\"/>",
            string.Create(CultureInfo.InvariantCulture, $"<w:spacing w:val=\"{Whole(look.Spacing)}\"/>"),
            string.Create(CultureInfo.InvariantCulture, $"<w:w w:val=\"{Math.Clamp((int)Math.Round(look.Stretch * 100), 1, 600)}\"/>"),
            string.Create(CultureInfo.InvariantCulture, $"<w:position w:val=\"{(int)Math.Round(Math.Clamp(look.Rise, -1000, 1000) * 2)}\"/>"),
            string.Create(CultureInfo.InvariantCulture, $"<w:sz w:val=\"{size}\"/>"),
            string.Create(CultureInfo.InvariantCulture, $"<w:szCs w:val=\"{size}\"/>"),
            look.Underline ? "<w:u w:val=\"single\"/>" : "<w:u w:val=\"none\"/>",
            $"<w:shd w:val=\"clear\" w:color=\"auto\" w:fill=\"{(look.Back is { Alpha: > 0 } back ? Hex(back) : "auto")}\"/>",
            look.Script switch { Script.Super => "<w:vertAlign w:val=\"superscript\"/>", Script.Sub => "<w:vertAlign w:val=\"subscript\"/>", _ => "<w:vertAlign w:val=\"baseline\"/>" },
        ];
    }

    /// <returns>Nothing when all is as in the style.</returns>
    public static string Difference(string element, string[] own, string[] under, bool rightToLeft = false)
    {
        var text = string.Concat(own.Where((value, i) => value != under[i]));
        return text.Length > 0 || rightToLeft ? $"<{element}>{text}{(rightToLeft ? "<w:rtl/>" : string.Empty)}</{element}>" : string.Empty;
    }
}
