using System.Xml.Linq;
using ConvertUltimator.Core.Converters.Documents.Layout;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Words;

/// <summary>What is said about letters, at one place or added up. Null where nothing is said.</summary>
internal sealed record RunLook
{
    public static readonly RunLook Empty = new();

    public string? Ascii { get; init; }

    public string? Other { get; init; }

    public string? EastAsia { get; init; }

    public string? Complex { get; init; }

    public float? Size { get; init; }

    public float? ComplexSize { get; init; }

    public bool? Bold { get; init; }

    public bool? Italic { get; init; }

    public bool? ComplexBold { get; init; }

    public bool? ComplexItalic { get; init; }

    public bool? Caps { get; init; }

    public bool? SmallCaps { get; init; }

    public bool? Strike { get; init; }

    public bool? Hidden { get; init; }

    public bool? Underline { get; init; }

    public bool? RightToLeft { get; init; }

    public bool? IsComplex { get; init; }

    /// <summary>With no colour of its own it is black or white, whatever can be read.</summary>
    public bool? AutoColor { get; init; }

    public SKColor? Color { get; init; }

    public SKColor? Highlight { get; init; }

    public SKColor? Shade { get; init; }

    public bool? NoShade { get; init; }

    public Script? Script { get; init; }

    public float? Rise { get; init; }

    public float? Spacing { get; init; }

    public float? Stretch { get; init; }

    /// <summary>This look with everything that <paramref name="over"/> says instead.</summary>
    public RunLook With(RunLook over) => ReferenceEquals(over, Empty) ? this : ReferenceEquals(this, Empty) ? over : new RunLook
    {
        Ascii = over.Ascii ?? Ascii,
        Other = over.Other ?? Other,
        EastAsia = over.EastAsia ?? EastAsia,
        Complex = over.Complex ?? Complex,
        Size = over.Size ?? Size,
        ComplexSize = over.ComplexSize ?? ComplexSize,
        Bold = over.Bold ?? Bold,
        Italic = over.Italic ?? Italic,
        ComplexBold = over.ComplexBold ?? ComplexBold,
        ComplexItalic = over.ComplexItalic ?? ComplexItalic,
        Caps = over.Caps ?? Caps,
        SmallCaps = over.SmallCaps ?? SmallCaps,
        Strike = over.Strike ?? Strike,
        Hidden = over.Hidden ?? Hidden,
        Underline = over.Underline ?? Underline,
        RightToLeft = over.RightToLeft ?? RightToLeft,
        IsComplex = over.IsComplex ?? IsComplex,
        AutoColor = over.AutoColor ?? AutoColor,
        Color = over.AutoColor is null ? Color : over.Color,
        Highlight = over.Highlight ?? Highlight,
        Shade = over.NoShade is null ? Shade : over.Shade,
        NoShade = over.NoShade ?? NoShade,
        Script = over.Script ?? Script,
        Rise = over.Rise ?? Rise,
        Spacing = over.Spacing ?? Spacing,
        Stretch = over.Stretch ?? Stretch,
    };

    /// <summary>Adds a style of another kind. Bold on bold is not bold: Word turns such things over when two styles say the same.</summary>
    public RunLook WithStyle(RunLook style)
    {
        var sum = With(style);
        return sum with
        {
            Bold = Turn(Bold, style.Bold),
            Italic = Turn(Italic, style.Italic),
            ComplexBold = Turn(ComplexBold, style.ComplexBold),
            ComplexItalic = Turn(ComplexItalic, style.ComplexItalic),
            Caps = Turn(Caps, style.Caps),
            SmallCaps = Turn(SmallCaps, style.SmallCaps),
            Strike = Turn(Strike, style.Strike),
            Hidden = Turn(Hidden, style.Hidden),
        };

        static bool? Turn(bool? a, bool? b) => a is null ? b : b is null ? a : a.Value ^ b.Value;
    }

    public static RunLook Read(XElement? properties, WordTheme theme)
    {
        if (properties is null || !properties.HasElements)
        {
            return Empty;
        }

        var look = Empty;
        foreach (var e in properties.Elements())
        {
            var val = e.Attr("val");
            look = e.Name.LocalName switch
            {
                "rFonts" => look with
                {
                    Ascii = theme.Font(e.Attr("asciiTheme")) ?? e.Attr("ascii") ?? look.Ascii,
                    Other = theme.Font(e.Attr("hAnsiTheme")) ?? e.Attr("hAnsi") ?? look.Other,
                    EastAsia = theme.Font(e.Attr("eastAsiaTheme")) ?? e.Attr("eastAsia") ?? look.EastAsia,
                    Complex = theme.Font(e.Attr("cstheme")) ?? e.Attr("cs") ?? look.Complex,
                },
                "sz" when WordXml.Halves(val) is { } size => look with { Size = Math.Clamp(size, 1, 1638) },
                "szCs" when WordXml.Halves(val) is { } size => look with { ComplexSize = Math.Clamp(size, 1, 1638) },
                "b" => look with { Bold = WordXml.IsOn(val) },
                "i" => look with { Italic = WordXml.IsOn(val) },
                "bCs" => look with { ComplexBold = WordXml.IsOn(val) },
                "iCs" => look with { ComplexItalic = WordXml.IsOn(val) },
                "caps" => look with { Caps = WordXml.IsOn(val) },
                "smallCaps" => look with { SmallCaps = WordXml.IsOn(val) },
                "strike" or "dstrike" => look with { Strike = WordXml.IsOn(val) || look.Strike == true },
                "vanish" => look with { Hidden = WordXml.IsOn(val) },
                "u" => look with { Underline = WordXml.IsOn(val) },
                "rtl" => look with { RightToLeft = WordXml.IsOn(val) },
                "cs" => look with { IsComplex = WordXml.IsOn(val) },
                "color" => theme.Of(e) is { } color ? look with { Color = color, AutoColor = false } : look with { Color = null, AutoColor = true },
                "highlight" => look with { Highlight = Marker(val) },
                "shd" => ShadeOf(e, theme) is { } shade ? look with { Shade = shade, NoShade = false } : look with { Shade = null, NoShade = true },
                "vertAlign" => look with { Script = val switch { "superscript" => Layout.Script.Super, "subscript" => Layout.Script.Sub, _ => Layout.Script.None } },
                "position" => look with { Rise = WordXml.Halves(val) },
                "spacing" => look with { Spacing = WordXml.Twips(val) },
                "w" => look with { Stretch = Math.Clamp(WordXml.Whole(val?.TrimEnd('%'), 100), 10, 600) / 100f },
                _ => look,
            };
        }

        return look;
    }

    private static SKColor? Marker(string? name) => name switch
    {
        "yellow" => SKColors.Yellow,
        "green" => new SKColor(0, 255, 0),
        "cyan" => SKColors.Cyan,
        "magenta" => SKColors.Magenta,
        "blue" => SKColors.Blue,
        "red" => SKColors.Red,
        "darkBlue" => new SKColor(0, 0, 128),
        "darkCyan" => new SKColor(0, 128, 128),
        "darkGreen" => new SKColor(0, 128, 0),
        "darkMagenta" => new SKColor(128, 0, 128),
        "darkRed" => new SKColor(128, 0, 0),
        "darkYellow" => new SKColor(128, 128, 0),
        "darkGray" => new SKColor(128, 128, 128),
        "lightGray" => new SKColor(192, 192, 192),
        "black" => SKColors.Black,
        "white" => SKColors.White,
        _ => SKColor.Empty,
    };

    /// <summary>The colour of w:shd. Patterns become the colour they look like from a distance.</summary>
    public static SKColor? ShadeOf(XElement? shade, WordTheme theme)
    {
        var fill = theme.Of(shade, "fill", "themeFill", "themeFillTint", "themeFillShade");
        var part = shade.Attr("val") switch
        {
            null or "clear" or "nil" => 0,
            "solid" => 1,
            { } p when p.StartsWith("pct", StringComparison.Ordinal) => WordXml.Whole(p[3..]) / 100f,
            { } p when p.StartsWith("thin", StringComparison.Ordinal) => 0.25f,
            _ => 0.5f,
        };
        return part <= 0 ? fill : WordXml.Blend(theme.Of(shade, "color") ?? SKColors.Black, fill ?? SKColors.White, part);
    }
}

/// <summary>What is said about a paragraph. Null where nothing is said.</summary>
internal sealed record ParagraphLook
{
    public static readonly ParagraphLook Empty = new();

    public string? Align { get; init; }

    public bool? RightToLeft { get; init; }

    /// <summary>The side where lines start, which is on the right for Arabic.</summary>
    public float? Start { get; init; }

    public float? End { get; init; }

    public float? First { get; init; }

    public float? Before { get; init; }

    public float? After { get; init; }

    public bool? AutoBefore { get; init; }

    public bool? AutoAfter { get; init; }

    public float? Line { get; init; }

    public string? LineRule { get; init; }

    public bool? Snug { get; init; }

    public bool? KeepNext { get; init; }

    public bool? KeepLines { get; init; }

    public bool? NewPage { get; init; }

    public bool? Widows { get; init; }

    public int? Outline { get; init; }

    public string? Number { get; init; }

    public int? Level { get; init; }

    public SKColor? Shade { get; init; }

    public bool? HasShade { get; init; }

    public Edge? Top { get; init; }

    public Edge? Right { get; init; }

    public Edge? Bottom { get; init; }

    public Edge? Left { get; init; }

    /// <summary>Tab stops add up; one of kind null takes an earlier one away.</summary>
    public IReadOnlyList<(float At, TabStop? Stop)> Tabs { get; init; } = [];

    /// <summary>The indents came with the number, and go when the number goes.</summary>
    public bool IndentOfNumber { get; init; }

    public ParagraphLook With(ParagraphLook over) => ReferenceEquals(over, Empty) ? this : ReferenceEquals(this, Empty) ? over : new ParagraphLook
    {
        Align = over.Align ?? Align,
        RightToLeft = over.RightToLeft ?? RightToLeft,
        Start = over.Start ?? Start,
        End = over.End ?? End,
        First = over.First ?? First,
        Before = over.Before ?? Before,
        After = over.After ?? After,
        AutoBefore = over.AutoBefore ?? AutoBefore,
        AutoAfter = over.AutoAfter ?? AutoAfter,
        Line = over.Line ?? Line,
        LineRule = over.LineRule ?? (over.Line is null ? LineRule : null),
        Snug = over.Snug ?? Snug,
        KeepNext = over.KeepNext ?? KeepNext,
        KeepLines = over.KeepLines ?? KeepLines,
        NewPage = over.NewPage ?? NewPage,
        Widows = over.Widows ?? Widows,
        Outline = over.Outline ?? Outline,
        Number = over.Number ?? Number,
        Level = over.Level ?? Level,
        Shade = over.HasShade is null ? Shade : over.Shade,
        HasShade = over.HasShade ?? HasShade,
        Top = over.Top ?? Top,
        Right = over.Right ?? Right,
        Bottom = over.Bottom ?? Bottom,
        Left = over.Left ?? Left,
        Tabs = over.Tabs.Count == 0 ? Tabs : Tabs.Count == 0 ? over.Tabs : [.. Tabs.Where(t => over.Tabs.All(o => Math.Abs(o.At - t.At) > 0.6f)), .. over.Tabs],
        IndentOfNumber = over.Start is null && over.First is null ? IndentOfNumber : over.IndentOfNumber,
    };

    /// <param name="numbers">Lists bring their own indents, which come before those in the same place.</param>
    /// <param name="style">The style this belongs to: a list can say that one of its levels goes with it.</param>
    public ParagraphLook Read(XElement? properties, WordTheme theme, WordNumbers numbers, string? style = null)
    {
        if (properties is null || !properties.HasElements)
        {
            return this;
        }

        var sum = this;
        if (properties.Child("numPr") is { } list)
        {
            var number = list.Val("numId") ?? sum.Number;
            var level = list.Val("ilvl") is { } l ? Math.Clamp(WordXml.Whole(l), 0, 8) : (style is null ? null : numbers.LevelOf(number, style)) ?? sum.Level ?? 0;
            if (number is "0" or null)
            {
                sum = sum.IndentOfNumber ? sum with { Start = null, First = null, IndentOfNumber = false } : sum;
            }
            else
            {
                sum = sum.With(numbers.Indent(number, level));
            }

            sum = sum with { Number = number, Level = level };
        }

        var look = Empty;
        foreach (var e in properties.Elements())
        {
            var val = e.Attr("val");
            switch (e.Name.LocalName)
            {
                case "jc":
                    look = look with { Align = val };
                    break;
                case "bidi":
                    look = look with { RightToLeft = WordXml.IsOn(val) };
                    break;
                case "ind":
                    look = look with
                    {
                        Start = WordXml.Twips(e.Attr("start") ?? e.Attr("left")) ?? look.Start,
                        End = WordXml.Twips(e.Attr("end") ?? e.Attr("right")) ?? look.End,
                        First = WordXml.Twips(e.Attr("hanging")) is { } hanging ? -hanging : WordXml.Twips(e.Attr("firstLine")) ?? look.First,
                    };
                    break;
                case "spacing":
                    look = look with
                    {
                        Before = WordXml.Twips(e.Attr("before")),
                        After = WordXml.Twips(e.Attr("after")),
                        AutoBefore = e.Attr("beforeAutospacing") is { } b ? WordXml.IsOn(b) : null,
                        AutoAfter = e.Attr("afterAutospacing") is { } a ? WordXml.IsOn(a) : null,
                        Line = WordXml.Twips(e.Attr("line")),
                        LineRule = e.Attr("lineRule"),
                    };
                    break;
                case "contextualSpacing":
                    look = look with { Snug = WordXml.IsOn(val) };
                    break;
                case "keepNext":
                    look = look with { KeepNext = WordXml.IsOn(val) };
                    break;
                case "keepLines":
                    look = look with { KeepLines = WordXml.IsOn(val) };
                    break;
                case "pageBreakBefore":
                    look = look with { NewPage = WordXml.IsOn(val) };
                    break;
                case "widowControl":
                    look = look with { Widows = WordXml.IsOn(val) };
                    break;
                case "outlineLvl":
                    look = look with { Outline = WordXml.Whole(val, 9) };
                    break;
                case "shd":
                    look = look with { Shade = RunLook.ShadeOf(e, theme), HasShade = true };
                    break;
                case "pBdr":
                    look = look with { Top = SideLine(e, "top", theme), Right = SideLine(e, "right", theme) ?? SideLine(e, "end", theme), Bottom = SideLine(e, "bottom", theme), Left = SideLine(e, "left", theme) ?? SideLine(e, "start", theme) };
                    break;
                case "tabs":
                    look = look with { Tabs = ReadTabs(e) };
                    break;
            }
        }

        return sum.With(look);
    }

    public static IReadOnlyList<(float At, TabStop? Stop)> ReadTabs(XElement tabs)
    {
        var all = new List<(float, TabStop?)>();
        foreach (var tab in tabs.Children("tab").Take(100))
        {
            if (WordXml.Twips(tab.Attr("pos")) is not { } at)
            {
                continue;
            }

            char? leader = tab.Attr("leader") switch { "dot" => '.', "hyphen" => '-', "underscore" or "heavy" => '_', "middleDot" => '·', _ => null };
            TabStop? stop = tab.Attr("val") switch
            {
                "clear" => null,
                "center" => new TabStop(at, TabKind.Center, leader),
                "right" or "end" => new TabStop(at, TabKind.Right, leader),
                "decimal" => new TabStop(at, TabKind.Decimal, leader),
                "bar" => null,
                _ => new TabStop(at, TabKind.Left, leader),
            };
            all.Add((at, stop));
        }

        return all;
    }

    private static Edge? SideLine(XElement borders, string side, WordTheme theme) => EdgeOf(borders.Child(side), theme);

    /// <returns>Null when nothing is said, and <see cref="Edge.None"/> when there must be no line.</returns>
    public static Edge? EdgeOf(XElement? border, WordTheme theme)
    {
        if (border is null)
        {
            return null;
        }

        var kind = border.Attr("val");
        if (kind is null or "nil" or "none")
        {
            return Edge.None;
        }

        // In eighths of a point, except for pictures along the edge, which are shown as a line.
        var width = Math.Clamp(WordXml.Measure(border.Attr("sz"), 8) ?? 0.5f, 0.25f, 12);
        var color = theme.Of(border, "color") ?? SKColors.Black;
        var space = Math.Clamp(WordXml.Measure(border.Attr("space"), 1) ?? 0, 0, 100);
        return kind switch
        {
            "double" or "triple" or "doubleWave" or "thinThickSmallGap" or "thickThinSmallGap" or "thinThickThinSmallGap" or "thinThickMediumGap" or "thickThinMediumGap" or "thinThickThinMediumGap"
                or "thinThickLargeGap" or "thickThinLargeGap" or "thinThickThinLargeGap" => new Edge(kind == "double" ? width * 3 : width * 1.5f, color, EdgeKind.Double, space),
            "dotted" => new Edge(width, color, EdgeKind.Dotted, space),
            "dashed" or "dashSmallGap" or "dotDash" or "dotDotDash" or "dashDotStroked" => new Edge(width, color, EdgeKind.Dashed, space),
            _ => new Edge(width, color, EdgeKind.Solid, space),
        };
    }
}

/// <summary>The styles of a document, each with everything it inherits.</summary>
internal sealed class WordStyles
{
    private const int MostParents = 30;

    private readonly WordTheme _theme;
    private readonly WordNumbers _numbers;
    private readonly Dictionary<string, XElement> _all = [];
    private readonly Dictionary<string, WordStyle> _known = [];

    public WordStyles(XElement? styles, WordTheme theme, WordNumbers numbers)
    {
        _theme = theme;
        _numbers = numbers;
        foreach (var style in styles.Children("style"))
        {
            if (style.Attr("styleId") is not { } id)
            {
                continue;
            }

            _all.TryAdd(id, style);
            if (style.Attr("default") is { } d && WordXml.IsOn(d))
            {
                switch (style.Attr("type"))
                {
                    case "paragraph":
                        DefaultParagraph ??= id;
                        break;
                    case "table":
                        DefaultTable ??= id;
                        break;
                }
            }
        }

        var defaults = styles.Child("docDefaults");
        Run = new RunLook { Ascii = "Times New Roman", Other = "Times New Roman", Size = 10, ComplexSize = 10 }.With(RunLook.Read(defaults.Path("rPrDefault", "rPr"), theme));
        Paragraph = ParagraphLook.Empty.Read(defaults.Path("pPrDefault", "pPr"), theme, numbers);
    }

    public string? DefaultParagraph { get; }

    public string? DefaultTable { get; }

    public RunLook Run { get; }

    public ParagraphLook Paragraph { get; }

    public string? Language => null;

    public WordStyle Find(string? id)
    {
        if (id is null || !_all.ContainsKey(id))
        {
            return WordStyle.None;
        }

        if (_known.TryGetValue(id, out var known))
        {
            return known;
        }

        var chain = new List<(string Id, XElement Element)>();
        for (var next = id; next is not null && chain.Count < MostParents && _all.TryGetValue(next, out var element) && chain.All(c => c.Id != next); next = element.Val("basedOn"))
        {
            chain.Add((next, element));
        }

        chain.Reverse();
        var (run, paragraph, cells, heading) = (RunLook.Empty, ParagraphLook.Empty, new List<XElement>(), 0);
        foreach (var (own, element) in chain)
        {
            run = run.With(RunLook.Read(element.Child("rPr"), _theme));
            paragraph = paragraph.Read(element.Child("pPr"), _theme, _numbers, own);
            cells.Add(element);
            var name = element.Val("name") ?? string.Empty;
            heading = name.StartsWith("heading ", StringComparison.OrdinalIgnoreCase) && WordXml.Whole(name[8..]) is > 0 and < 10 and var n ? n : heading;
        }

        return _known[id] = new WordStyle(chain[^1].Element.Val("name") ?? id, run, paragraph, heading, cells);
    }
}

/// <param name="Chain">The style and those it is based on, the oldest first. For what only tables need.</param>
internal sealed record WordStyle(string? Name, RunLook Run, ParagraphLook Paragraph, int Heading, IReadOnlyList<XElement> Chain)
{
    public static readonly WordStyle None = new(null, RunLook.Empty, ParagraphLook.Empty, 0, []);
}
