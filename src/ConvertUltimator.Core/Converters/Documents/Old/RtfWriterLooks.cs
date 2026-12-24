using System.Globalization;
using System.Text;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.TextFiles;
using ConvertUltimator.Core.Converters.Documents.Words;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Old;

/// <summary>
/// Fonts, colours, styles and looks for <see cref="RtfWriter"/>. Programs disagree on whether a paragraph takes over what its style says,
/// so everything that is not as usual is written out at every paragraph, and also what is usual again but not in the style.
/// </summary>
internal sealed class RtfWriterLooks
{
    internal sealed record Style(int Number, string Name, string[] Paragraph, string[] Letters);

    private const int LonelyLines = 9;

    private readonly Dictionary<string, int> _fonts = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<SKColor> _colors = [];
    private readonly Dictionary<string, Style> _styles = [];
    private readonly string[] _usual;
    private readonly string[] _usualLetters;

    public RtfWriterLooks(Flow flow)
    {
        _usual = Paragraph(new FlowParagraph([]));

        // Whether lonely lines are allowed is up to a setting of the whole file, so it is always said.
        _usual[LonelyLines] = string.Empty;
        var groups = new Dictionary<string, List<FlowParagraph>> { ["Normal"] = [] };
        foreach (var paragraph in FlowParts.Paragraphs(flow))
        {
            var name = FlowParts.StyleOf(paragraph);
            if (!groups.TryGetValue(name, out var group))
            {
                groups[name] = group = [];
            }

            group.Add(paragraph);
        }

        // The font that a program without any idea of styles starts with is that of the text.
        var most = groups["Normal"].Count > 0 ? groups["Normal"] : groups.Values.MaxBy(g => g.Sum(p => p.Pieces.OfType<TextPiece>().Sum(t => t.Text.Length)))!;
        most = most.Count > 0 ? most : [new FlowParagraph([])];
        Font(Common(most).Font);
        _usualLetters = Letters(Look.Default with { Size = 12 }, usual: true);
        foreach (var (name, group) in groups)
        {
            var some = group.Where(p => p.Pieces.Count > 0).Take(2000).DefaultIfEmpty(group.FirstOrDefault() ?? new FlowParagraph([])).ToList();
            var paragraph = name == "Normal" && group.Count == 0 ? _usual : some.Select(Paragraph).GroupBy(p => string.Concat(p)).MaxBy(g => g.Count())!.First();
            _styles[name] = new Style(_styles.Count, name, paragraph, Letters(Common(group.Count > 0 ? some : most)));
        }
    }

    private static Look Common(List<FlowParagraph> group) => group.Take(2000).Select(FlowParts.MainLook).GroupBy(l => l).MaxBy(g => g.Count())!.Key;

    public Style Normal => _styles["Normal"];

    public Style Find(FlowParagraph paragraph) => _styles.GetValueOrDefault(FlowParts.StyleOf(paragraph)) ?? Normal;

    /// <summary>The tables at the start of the file. Everything else has to be written before, since they list what it uses.</summary>
    public void Tables(StringBuilder text)
    {
        text.Append("{\\fonttbl");
        foreach (var (name, number) in _fonts)
        {
            text.Append(CultureInfo.InvariantCulture, $"{{\\f{number}\\fnil\\fcharset{(SymbolLetters.IsSigns(name) ? 2 : 0)} ").Append(Escape(name.Replace(";", string.Empty, StringComparison.Ordinal))).Append(";}");
        }

        text.Append("}\n{\\colortbl;");
        foreach (var color in _colors)
        {
            text.Append(CultureInfo.InvariantCulture, $"\\red{color.Red}\\green{color.Green}\\blue{color.Blue};");
        }

        text.Append("}\n{\\stylesheet");
        foreach (var style in _styles.Values)
        {
            text.Append("\n{").Append(style.Number > 0 ? string.Create(CultureInfo.InvariantCulture, $"\\s{style.Number}") : string.Empty);
            Difference(text, style.Paragraph, _usual, Normal.Paragraph);
            Difference(text, style.Letters, _usualLetters, Normal.Letters);
            text.Append(style.Number > 0 ? "\\sbasedon0" : string.Empty).Append("\\snext0\\sqformat ").Append(Escape(style.Name.Replace(";", string.Empty, StringComparison.Ordinal))).Append(";}");
        }

        text.Append("}\n");
    }

    public int Font(string name)
    {
        name = DocumentText.Clean(name).Trim();
        name = name.Length == 0 ? FontBook.Default : name.Length > 100 ? name[..100] : name;
        if (!_fonts.TryGetValue(name, out var number))
        {
            _fonts[name] = number = _fonts.Count;
        }

        return number;
    }

    /// <summary>The place in the table of colours. 0 is whatever the program likes.</summary>
    public int Color(SKColor color)
    {
        // Colours one can see through don't exist here, so white shines through instead.
        color = color.Alpha == 255 ? color : WordXml.Blend(color, SKColors.White, color.Alpha / 255f).WithAlpha(255);
        var at = _colors.IndexOf(color);
        if (at < 0 && _colors.Count < 5000)
        {
            _colors.Add(color);
            at = _colors.Count - 1;
        }

        return at + 1;
    }

    /// <summary>What starts every paragraph: its style, how it looks, and how its letters look unless they say otherwise.</summary>
    public void Begin(StringBuilder text, FlowParagraph paragraph, Style style)
    {
        text.Append(style.Number > 0 ? string.Create(CultureInfo.InvariantCulture, $"\\s{style.Number}") : string.Empty);
        Difference(text, Paragraph(paragraph), _usual, style.Paragraph);
        text.Append(paragraph.NewPage ? "\\pagebb" : string.Empty);
        Difference(text, style.Letters, _usualLetters, _usualLetters);
    }

    private static void Difference(StringBuilder text, string[] own, string[] usual, string[] style)
    {
        for (var i = 0; i < own.Length; i++)
        {
            if (own[i] != usual[i] || own[i] != style[i])
            {
                text.Append(own[i]);
            }
        }
    }

    public string Difference(Look look, Style style)
    {
        var own = Letters(look);
        return string.Concat(own.Where((word, i) => word != style.Letters[i]));
    }

    public string Difference(Look look, Look under)
    {
        var other = Letters(under);
        return string.Concat(Letters(look).Where((word, i) => word != other[i]));
    }

    private string[] Paragraph(FlowParagraph p)
    {
        var s = p.Setting;
        var b = p.Border ?? Edges.None;
        var (line, times) = s.Rule switch
        {
            LineRule.Exact => (-Math.Max(1, Twips(s.Line)), 0),
            LineRule.AtLeast => (Math.Max(0, Twips(s.Line)), 0),
            _ => ((int)Math.Round(Math.Clamp(s.Line, 0.05f, 100) * 240), 1),
        };
        var (start, end) = s.RightToLeft ? (s.Right, s.Left) : (s.Left, s.Right);
        var tabs = string.Concat(s.Tabs.DistinctBy(t => Twips(t.At)).OrderBy(t => t.At).Select(t =>
            t.Kind switch { TabKind.Center => "\\tqc", TabKind.Right => "\\tqr", TabKind.Decimal => "\\tqdec", _ => string.Empty }
            + t.Leader switch { null => string.Empty, '.' => "\\tldot", '-' => "\\tlhyph", '·' => "\\tlmdot", _ => "\\tlul" }
            + string.Create(CultureInfo.InvariantCulture, $"\\tx{Twips(t.At)}")));
        return
        [
            // Where nothing is said a paragraph starts on the right when it is written from there, so the two belong together.
            (s.RightToLeft ? "\\rtlpar" : "\\ltrpar") + s.Side switch { Side.Center => "\\qc", Side.Justify => "\\qj", Side.Right => "\\qr", Side.Start when s.RightToLeft => "\\qr", _ => "\\ql" },
            string.Create(CultureInfo.InvariantCulture, $"\\fi{Twips(s.First)}"),
            string.Create(CultureInfo.InvariantCulture, $"\\li{Twips(s.Left)}\\ri{Twips(s.Right)}\\lin{Twips(start)}\\rin{Twips(end)}"),
            string.Create(CultureInfo.InvariantCulture, $"\\sb{Math.Max(0, Twips(p.Before))}"),
            string.Create(CultureInfo.InvariantCulture, $"\\sa{Math.Max(0, Twips(p.After))}"),
            string.Create(CultureInfo.InvariantCulture, $"\\sl{line}\\slmult{times}"),
            p.Snug ? "\\contextualspace" : string.Empty,
            p.KeepWithNext ? "\\keepn" : string.Empty,
            p.KeepTogether ? "\\keep" : string.Empty,
            p.NoLonelyLines ? "\\widctlpar" : "\\nowidctlpar",
            p.Heading is > 0 and < 10 ? string.Create(CultureInfo.InvariantCulture, $"\\outlinelevel{p.Heading - 1}") : string.Empty,
            tabs,
            Line("brdrt", b.Top) + Line("brdrl", b.Left) + Line("brdrb", b.Bottom) + Line("brdrr", b.Right),
            p.Shade is { Alpha: > 0 } shade ? string.Create(CultureInfo.InvariantCulture, $"\\shading0\\cbpat{Color(shade)}") : string.Empty,
        ];
    }

    /// <returns>Nothing when there is no line.</returns>
    public string Line(string name, Edge edge)
    {
        if (edge.Width <= 0)
        {
            return string.Empty;
        }

        var width = edge.Kind == EdgeKind.Double ? edge.Width / 3 : edge.Width;
        return string.Create(CultureInfo.InvariantCulture, $"\\{name}\\{edge.Kind switch { EdgeKind.Dotted => "brdrdot", EdgeKind.Dashed => "brdrdash", EdgeKind.Double => "brdrdb", _ => "brdrs" }}\\brdrw{Math.Clamp(Twips(width), 5, 240)}\\brsp{Math.Clamp(Twips(edge.Space), 0, 620)}\\brdrcf{Color(edge.Color)}");
    }

    private string[] Letters(Look look, bool usual = false)
    {
        string Switch(string name, bool on) => on ? "\\" + name : "\\" + name + "0";
        return
        [
            string.Create(CultureInfo.InvariantCulture, $"\\f{(usual ? 0 : Font(look.Font))}"),
            string.Create(CultureInfo.InvariantCulture, $"\\fs{Half(look.Size)}"),
            Switch("b", look.Bold),
            Switch("i", look.Italic),
            look.Underline ? "\\ul" : "\\ulnone",
            Switch("strike", look.Strike),
            Switch("caps", look.Case == Case.Upper),
            Switch("scaps", look.Case == Case.Small),
            string.Create(CultureInfo.InvariantCulture, $"\\cf{(usual ? 0 : Color(look.Color))}"),
            string.Create(CultureInfo.InvariantCulture, $"\\expnd{(int)Math.Round(look.Spacing * 4)}\\expndtw{Twips(look.Spacing)}"),
            string.Create(CultureInfo.InvariantCulture, $"\\charscalex{Math.Clamp((int)Math.Round(look.Stretch * 100), 1, 600)}"),
            string.Create(CultureInfo.InvariantCulture, $"\\{(look.Rise < 0 ? "dn" : "up")}{(int)Math.Round(Math.Clamp(Math.Abs(look.Rise), 0, 1000) * 2)}"),
            string.Create(CultureInfo.InvariantCulture, $"\\chshdng0\\chcbpat{(look.Back is { Alpha: > 0 } back ? Color(back) : 0)}"),
            look.Script switch { Script.Super => "\\super", Script.Sub => "\\sub", _ => "\\nosupersub" },
        ];
    }

    private static int Half(float size) => (int)Math.Round(Math.Clamp(size, 1, 1638) * 2);

    /// <summary>Arabic, Urdu and Hebrew letters have a font and size of their own, next to those of other letters.</summary>
    public string RightToLeft(Look look) =>
        string.Create(CultureInfo.InvariantCulture, $"\\rtlch\\fcs1\\af{Font(look.Font)}\\afs{Half(look.Size)}{(look.Bold ? "\\ab" : "\\ab0")}{(look.Italic ? "\\ai" : "\\ai0")}");

    /// <summary>And so have Chinese, Japanese and Korean ones.</summary>
    public string EastAsian(Look look)
    {
        var font = Font(look.Font);
        return string.Create(CultureInfo.InvariantCulture, $"\\loch\\af{font}\\hich\\af{font}\\dbch\\af{font}");
    }

    public static int Twips(float points) => (int)Math.Round(Math.Clamp(points, -1584, 1584) * 20);

    public static string Escape(string text)
    {
        var result = new StringBuilder(text.Length + 16);
        Escape(result, DocumentText.Clean(text));
        return result.ToString();
    }

    public static void Escape(StringBuilder to, string text)
    {
        foreach (var letter in text)
        {
            switch (letter)
            {
                case '\\' or '{' or '}':
                    to.Append('\\').Append(letter);
                    break;
                case '\t':
                    to.Append("\\tab ");
                    break;
                case '\n':
                    to.Append("\\line ");
                    break;
                case '\u00A0':
                    to.Append("\\~");
                    break;
                case '\u00AD':
                    to.Append("\\-");
                    break;
                case '\u2011':
                    to.Append("\\_");
                    break;
                case >= ' ' and < '\u007F':
                    to.Append(letter);
                    break;
                case < ' ':
                    break;
                default:
                    // The question mark is for programs that don't know the number before it.
                    to.Append(CultureInfo.InvariantCulture, $"\\u{(short)letter}?");
                    break;
            }
        }
    }
}
