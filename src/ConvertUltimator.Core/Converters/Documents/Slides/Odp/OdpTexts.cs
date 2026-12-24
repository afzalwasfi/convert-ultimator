using System.Globalization;
using System.Xml.Linq;
using ConvertUltimator.Core.Converters.Documents.Layout;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Slides.Odp;

/// <summary>Writes paragraphs and lists.</summary>
/// <param name="link">Makes an address that works in the file, or null.</param>
internal sealed class OdpTexts(StyleShelf styles, string? language, Func<string, string?> link)
{
    /// <param name="number">The number of the slide where the text is known to show it; it becomes a field.</param>
    /// <param name="said">What the field shows.</param>
    public List<XElement> Write(SlideText? text, int? number = null, string? said = null)
    {
        var written = new List<XElement>();
        (XElement Items, string Style, int Level, int Number)? open = null;
        foreach (var paragraph in text?.Paragraphs ?? [])
        {
            var set = paragraph.Setting;
            var list = paragraph.Pieces.Count > 0 && paragraph.List is { Text.Length: > 0 } mark ? mark : null;
            var counted = list is { Ordered: true } && !ListNumbers.Counts(list) ? list : null;
            if (list is null || counted is not null)
            {
                written.Add(Paragraph(paragraph, set.RightToLeft ? set.Right : set.Left, set.First, counted, number, said));
                open = null;
                continue;
            }

            var level = Math.Clamp(paragraph.Level, 0, 8);
            var style = ListStyle(paragraph, list, level);
            var line = Paragraph(paragraph, 0, 0, null, number, said);
            if (open is not { } last || last.Style != style || last.Level != level || (list.Ordered && list.Number != last.Number + 1))
            {
                // Each level is a list inside an item of the one around it.
                var inner = Out.E("text:list", level == 0 ? Out.At("text:style-name", style) : null);
                var outer = inner;
                for (var i = 0; i < level; i++)
                {
                    outer = Out.E("text:list", i == level - 1 ? Out.At("text:style-name", style) : null, Out.E("text:list-item", outer));
                }

                written.Add(outer);
                inner.Add(Out.E("text:list-item", list.Ordered ? Out.At("text:start-value", Out.Number(list.Number)) : null, line));
                open = (inner, style, level, list.Number);
                continue;
            }

            last.Items.Add(Out.E("text:list-item", line));
            open = last with { Number = list.Number };
        }

        return written;
    }

    private string ListStyle(SlideParagraph paragraph, ListMark mark, int level)
    {
        var set = paragraph.Setting;
        var left = set.RightToLeft ? set.Right : set.Left;
        var text = paragraph.Pieces.OfType<TextPiece>().Select(t => t.Look).FirstOrDefault() ?? paragraph.End;
        var (room, start) = (Math.Max(0, -set.First), Math.Max(0, left + Math.Min(0, set.First)));
        var place = Out.E("style:list-level-properties", Out.At("text:space-before", Out.Points(start + Math.Max(0, set.First))), Out.At("text:min-label-width", Out.Points(room)));
        var letters = Out.E("style:text-properties",
            Out.At("fo:font-family", Family(mark.Look.Font)), Out.At("fo:color", Out.Color(mark.Look.Color)),
            Out.At("fo:font-size", Out.Percent(Math.Clamp(mark.Look.Size / Math.Max(1, text.Size), 0.1, 4))));
        var number = Out.At("text:level", Out.Number(level + 1));
        XElement kind;
        if (mark.Ordered)
        {
            var core = ListNumbers.Write(mark.Kind, mark.Number);
            var at = mark.Text.IndexOf(core, StringComparison.Ordinal);
            kind = Out.E("text:list-level-style-number", number,
                Out.At("style:num-format", mark.Kind switch { NumberKind.LowerLetter => "a", NumberKind.UpperLetter => "A", NumberKind.LowerRoman => "i", NumberKind.UpperRoman => "I", _ => "1" }),
                at > 0 ? Out.At("style:num-prefix", mark.Text[..at]) : null, at >= 0 && at + core.Length < mark.Text.Length ? Out.At("style:num-suffix", mark.Text[(at + core.Length)..]) : null, place, letters);
        }
        else
        {
            // Only one letter fits in.
            kind = Out.E("text:list-level-style-bullet", number, Out.At("text:bullet-char", mark.Text.EnumerateRunes().First().ToString()), place, letters);
        }

        return styles.Keep(Out.E("text:list-style", kind), "style:name", "L");
    }

    private XElement Paragraph(SlideParagraph paragraph, float left, float first, ListMark? counted, int? number, string? said)
    {
        var set = paragraph.Setting;
        var right = set.RightToLeft ? set.Left : set.Right;
        var indent = set.RightToLeft ? set.Right : set.Left;
        var look = styles.Style("paragraph", "P", Out.E("style:paragraph-properties",
            Out.At("fo:margin-left", Out.Points(set.RightToLeft ? right : left)), Out.At("fo:margin-right", Out.Points(set.RightToLeft ? left : right)),
            Out.At("fo:margin-top", Out.Points(paragraph.Before)), Out.At("fo:margin-bottom", Out.Points(paragraph.After)), Out.At("fo:text-indent", Out.Points(first)),
            set.Rule switch { LineRule.Exact => Out.At("fo:line-height", Out.Points(set.Line)), LineRule.AtLeast => Out.At("style:line-height-at-least", Out.Points(set.Line)), _ => Out.At("fo:line-height", Out.Percent(set.Line)) },
            Out.At("fo:text-align", set.Side switch { Side.Left => "left", Side.Center => "center", Side.Right => "right", Side.Justify => "justify", _ => "start" }),
            Out.At("style:writing-mode", set.RightToLeft ? "rl-tb" : "lr-tb"),
            Out.At("style:font-independent-line-spacing", set.LetterHeight is null ? "false" : "true"),
            Out.At("loext:tab-stop-distance", Out.Points(set.DefaultTab)),
            set.Tabs.Count == 0 ? null : Out.E("style:tab-stops", set.Tabs.Take(32).Select(t => Out.E("style:tab-stop", Out.At("style:position", Out.Points(t.At - indent)), t.Kind == TabKind.Left ? null : Out.At("style:type", t.Kind switch { TabKind.Center => "center", TabKind.Right => "right", _ => "char" }), t.Kind == TabKind.Decimal ? Out.At("style:char", ".") : null)))),
            Letters(paragraph.End));
        var element = Out.E("text:p", Out.At("text:style-name", look));
        if (counted is not null)
        {
            element.Add(Span(counted.Look, counted.Text, Out.E("text:tab")));
        }

        // A space after another one, or at the start, only counts as an element of its own.
        var gap = true;
        foreach (var piece in paragraph.Pieces)
        {
            switch (piece)
            {
                case TextPiece { Text.Length: > 0 } text when number is { } n && text.Text.Trim() == n.ToString(CultureInfo.InvariantCulture):
                    element.Add(Span(text.Look, Out.E("text:page-number", said ?? text.Text.Trim())));
                    gap = false;
                    break;
                case TextPiece { Text.Length: > 0 } text:
                    element.Add(Span(text.Look, [.. Words(SlideParts.Line(text.Text), ref gap)]));
                    break;
                case TabPiece tab:
                    element.Add(Span(tab.Look, Out.E("text:tab")));
                    gap = true;
                    break;
                case LinePiece line:
                    element.Add(Span(line.Look, Out.E("text:line-break")));
                    gap = true;
                    break;
            }
        }

        if (paragraph.Pieces.Count == 0)
        {
            element.Add(Span(paragraph.End));
        }

        return element;
    }

    private static List<object> Words(string text, ref bool gap)
    {
        var parts = new List<object>();
        var at = 0;
        while (at < text.Length)
        {
            var space = text.IndexOf(' ', at);
            space = space < 0 ? text.Length : space;
            if (space > at)
            {
                parts.Add(text[at..space]);
                gap = false;
            }

            var end = space;
            while (end < text.Length && text[end] == ' ')
            {
                end++;
            }

            var count = end - space;
            if (count > 0 && !gap && end < text.Length)
            {
                parts.Add(" ");
                count--;
                gap = true;
            }

            if (count > 0)
            {
                parts.Add(Out.E("text:s", count == 1 ? null : Out.At("text:c", Out.Number(count))));
                gap = false;
            }

            at = end;
        }

        return parts;
    }

    private XElement Span(Look look, params object[] content)
    {
        var span = Out.E("text:span", Out.At("text:style-name", styles.Style("text", "T", Letters(look))), content);
        return look.Link is { } target && link(target) is { } address ? Out.E("text:a", Out.At("xlink:href", address), Out.At("xlink:type", "simple"), span) : span;
    }

    private static string Family(string font) => "'" + SlideParts.Line(font).Replace("'", string.Empty, StringComparison.Ordinal) + "'";

    /// <summary>Letters of the West, the East and of Arabic and such have looks of their own in these files; here they are the same.</summary>
    private XElement Letters(Look look)
    {
        IEnumerable<XAttribute?> Thrice(string name, string value) => [Out.At("fo:" + name, value), Out.At($"style:{name}-asian", value), Out.At($"style:{name}-complex", value)];
        var words = language?.Split('-');
        return Out.E("style:text-properties",
            Out.At("fo:color", Out.Color(look.Color)), look.Color.Alpha == 255 ? null : Out.At("loext:opacity", Out.Percent(look.Color.Alpha / 255.0)), Out.At("style:use-window-font-color", "false"),
            Thrice("font-family", Family(look.Font)), Thrice("font-size", Out.Points(look.Size)), Thrice("font-weight", look.Bold ? "bold" : "normal"), Thrice("font-style", look.Italic ? "italic" : "normal"),
            Out.At("style:text-underline-style", look.Underline ? "solid" : "none"), look.Underline ? Out.At("style:text-underline-width", "auto") : null, look.Underline ? Out.At("style:text-underline-color", "font-color") : null,
            Out.At("style:text-line-through-style", look.Strike ? "solid" : "none"),
            look.Case == Case.Upper ? Out.At("fo:text-transform", "uppercase") : null, look.Case == Case.Small ? Out.At("fo:font-variant", "small-caps") : null,
            look.Script == Script.None ? null : Out.At("style:text-position", look.Script == Script.Super ? "super 58%" : "sub 58%"),
            look.Spacing == 0 ? null : Out.At("fo:letter-spacing", Out.Points(look.Spacing)),
            look.Stretch == 1 ? null : Out.At("style:text-scale", Out.Percent(look.Stretch)),
            look.Back is { Alpha: > 0 } back ? Out.At("fo:background-color", Out.Color(back)) : null,
            words is null ? null : Out.At("fo:language", words[0].ToLowerInvariant()), words is null ? null : Out.At("fo:country", words.Length > 1 && words[^1].Length == 2 ? words[^1].ToUpperInvariant() : "none"));
    }
}
