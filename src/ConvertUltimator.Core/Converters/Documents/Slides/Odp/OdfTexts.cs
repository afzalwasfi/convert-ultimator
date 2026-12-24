using System.Globalization;
using System.Text;
using System.Xml.Linq;
using ConvertUltimator.Core.Converters.Documents.Layout;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Slides.Odp;

/// <summary>What the text of a shape takes its look from.</summary>
/// <param name="Shape">Styles that count for all of its text.</param>
/// <param name="Outline">The name of the style of the first level, such as "Default-outline1", when each level has a style of its own.</param>
/// <param name="Auto">The colour of letters that have none: black or white, whichever can be read.</param>
/// <param name="Master">Whether it stands on a master page, which has styles of its own.</param>
internal sealed record OdfTextStyles(StyleChain Shape, string? Outline, SKColor Auto, bool Master);

/// <summary>What only the slide knows.</summary>
internal sealed record OdfFacts(int Number, int Count, string? Footer, string? Header, string? Date, string? Name, Func<string, string?> Jump);

/// <summary>Reads the text of shapes and cells.</summary>
internal sealed class OdfTexts(OdfStyles styles, OdfFacts facts)
{
    private const int MostParagraphs = 20_000;
    private const int Deepest = 60;

    private sealed class Work(OdfTextStyles look)
    {
        public OdfTextStyles Look { get; } = look;

        public List<SlideParagraph> Paragraphs { get; } = [];

        public int[] Counters { get; } = new int[10];

        public string? LastList { get; set; }
    }

    private sealed record InList(string? Name, int Level, bool Marked, int? Start);

    /// <param name="holder">The element with the paragraphs and lists.</param>
    public List<SlideParagraph> Read(XElement holder, OdfTextStyles look)
    {
        var work = new Work(look);
        Blocks(holder, work, null, 0);
        return work.Paragraphs;
    }

    /// <summary>The plain words, with line breaks between paragraphs.</summary>
    public string Words(XElement? holder) => holder is null ? string.Empty
        : string.Join('\n', Read(holder, new OdfTextStyles(StyleChain.None, null, SKColors.Black, false)).Select(p => string.Concat(p.Pieces.Select(x => x switch { TextPiece t => t.Text, TabPiece => "\t", LinePiece => "\n", _ => string.Empty }))));

    private void Blocks(XElement holder, Work work, InList? list, int depth)
    {
        if (depth > Deepest)
        {
            return;
        }

        foreach (var element in holder.Elements())
        {
            if (work.Paragraphs.Count >= MostParagraphs)
            {
                return;
            }

            if (element.Is("text:p") || element.Is("text:h"))
            {
                if (list is null)
                {
                    work.LastList = null;
                }

                work.Paragraphs.Add(Paragraph(element, work, list));
                list = list is null ? null : list with { Marked = false };
            }
            else if (element.Is("text:list"))
            {
                var name = element.Get("text:style-name") ?? list?.Name;
                if (list is null)
                {
                    // Lists of one style right after each other count on.
                    if (element.Get("text:continue-numbering") != "true" && (name is null || name != work.LastList))
                    {
                        Array.Clear(work.Counters);
                    }

                    work.LastList = name;
                }

                foreach (var item in element.Elements().Where(e => e.Is("text:list-item") || e.Is("text:list-header")))
                {
                    var start = (int?)Odf.Number(item.Get("text:start-value"));
                    Blocks(item, work, new InList(name, Math.Min((list?.Level ?? -1) + 1, 9), item.Is("text:list-item"), start), depth + 1);
                }
            }
            else if (element.Is("text:section") || element.Is("text:soft-page-break"))
            {
                Blocks(element, work, list, depth + 1);
            }
        }
    }

    private SlideParagraph Paragraph(XElement p, Work work, InList? list)
    {
        var look = work.Look;
        var level = list?.Level ?? 0;
        var shape = look.Shape;
        if (look.Outline is { } first)
        {
            var own = level == 0 ? first : first[..^1] + (level + 1).ToString(CultureInfo.InvariantCulture);
            var chain = styles.Chain("presentation", own, look.Master);
            shape = shape.Then(chain.Styles.Count > 0 ? chain : styles.Chain("presentation", first, look.Master));
        }

        var named = styles.Chain("paragraph", p.Get("text:style-name"), look.Master);
        var all = named.Then(shape).Then(styles.Default("graphic"));
        var letters = all.Parts("text-properties").ToList();
        string? Get(string name) => all.Get("paragraph-properties", name);

        var pieces = new List<Piece>();
        var gap = true;
        Inline(p, letters, look, pieces, null, ref gap, 0);
        Trim(pieces);

        var end = LookOf([.. Last(p, look.Master).SelectMany(s => s.Parts("text-properties")), .. letters], look.Auto);
        var size = pieces.OfType<TextPiece>().Select(t => t.Look.Size).DefaultIfEmpty(end.Size).Max();
        float Room(string name) => Odf.Length(Get(name)) ?? ((Odf.Percent(Get(name)) ?? 0) * size);
        var (left, right, indent) = (Room("fo:margin-left"), Room("fo:margin-right"), Room("fo:text-indent"));

        var mark = list is null ? null : Levels(list, look, all).FirstOrDefault(l => Odf.Number(l.Get("text:level")) == level + 1);
        ListMark? sign = null;
        if (mark is not null)
        {
            var place = mark.One("style:list-level-properties");
            if (place.One("style:list-level-label-alignment") is { } aligned)
            {
                left += Odf.Length(aligned.Get("fo:margin-left")) ?? 0;
                indent += Odf.Length(aligned.Get("fo:text-indent")) ?? 0;
            }
            else
            {
                // The bullet has room of its own in front of the text.
                var width = Odf.Length(place.Get("text:min-label-width")) ?? 0;
                left += (Odf.Length(place.Get("text:space-before")) ?? 0) + width;
                indent = indent < 0 && width > 0 ? Math.Min(indent, -width) : indent - width;
            }

            if (pieces.Count > 0 && list!.Marked)
            {
                sign = Mark(mark, work, level, list.Start, pieces.OfType<TextPiece>().Select(t => t.Look).FirstOrDefault() ?? end);
            }
        }

        // Text without a bullet starts where the bullet would have stood only if the paragraph says so itself.
        var from = sign is not null || list is null ? indent : 0;
        var rtl = (Get("style:writing-mode") ?? string.Empty).StartsWith("rl", StringComparison.Ordinal);
        var height = Get("fo:line-height");
        var least = Get("style:line-height-at-least");
        var (rule, line) = Odf.Percent(height) is { } times ? (LineRule.Multiple, Math.Clamp(times, 0.1f, 20)) : Odf.Length(height) is { } exact and > 0 ? (LineRule.Exact, exact) : Odf.Length(least) is { } min and > 0 ? (LineRule.AtLeast, min) : (LineRule.Multiple, 1);
        var setting = new Setting
        {
            Side = Get("fo:text-align") switch { "left" => Side.Left, "center" => Side.Center, "right" => Side.Right, "justify" => Side.Justify, "end" => rtl ? Side.Left : Side.Right, _ => Side.Start },
            RightToLeft = rtl,
            Left = rtl ? right : Math.Max(0, left),
            Right = rtl ? Math.Max(0, left) : right,
            First = Math.Max(from, -Math.Max(0, left)),
            Rule = rule,
            Line = line,
            LetterHeight = Get("style:font-independent-line-spacing") == "true" ? 1.2f : null,
            DefaultTab = (Odf.Length(Get("style:tab-stop-distance")) ?? Odf.Length(Get("loext:tab-stop-distance"))) is { } tab and > 1 ? tab : 35.4f,
            Tabs = [.. all.Parts("paragraph-properties").Select(e => e.One("style:tab-stops")).FirstOrDefault(e => e is not null).All("style:tab-stop").Take(64)
                .Select(t => new TabStop(Math.Max(0, left) + (Odf.Length(t.Get("style:position")) ?? 0), t.Get("style:type") switch { "center" => TabKind.Center, "right" => TabKind.Right, "char" => TabKind.Decimal, _ => TabKind.Left }))
                .Where(t => t.At > 0)],
        };
        return new SlideParagraph(pieces)
        {
            Setting = setting,
            End = end,
            Before = Math.Clamp(Room("fo:margin-top"), 0, 2000),
            After = Math.Clamp(Room("fo:margin-bottom"), 0, 2000),
            Level = level,
            List = sign,
        };
    }

    /// <summary>The look of an empty paragraph is that of the empty span in it.</summary>
    private IEnumerable<StyleChain> Last(XElement p, bool master) =>
        p.Value.Length == 0 && p.All("text:span").LastOrDefault() is { } span ? [styles.Chain("text", span.Get("text:style-name"), master)] : [];

    /// <summary>The levels of a list, from its own style or that of the shape it stands in.</summary>
    private IEnumerable<XElement> Levels(InList list, OdfTextStyles look, StyleChain all)
    {
        var name = all.Styles.TakeWhile(s => s.Get("style:family") == "paragraph").Select(s => s.Get("style:list-style-name")).FirstOrDefault(n => !string.IsNullOrEmpty(n));
        var style = styles.List(list.Name ?? name, look.Master);
        if (style is null || !style.HasElements)
        {
            style = all.Styles.Select(s => s.Elements().FirstOrDefault(e => e.Name.LocalName == "graphic-properties").One("text:list-style")).FirstOrDefault(l => l is not null) ?? style;
        }

        return style?.Elements() ?? [];
    }

    private ListMark? Mark(XElement level, Work work, int depth, int? start, Look text)
    {
        var letters = level.One("style:text-properties");
        var look = text with { Underline = false, Strike = false, Back = null, Script = Script.None, Link = null, Rise = 0, Spacing = 0, Case = Case.AsIs };
        look = look with { Size = Odf.Percent(letters.Get("fo:font-size")) is { } part ? look.Size * Math.Clamp(part, 0.1f, 5) : Odf.Length(letters.Get("fo:font-size")) ?? look.Size };
        if (letters.Get("style:use-window-font-color") != "true" && Odf.Color(letters.Get("fo:color")) is { } color)
        {
            look = look with { Color = color };
        }

        var font = letters.Get("fo:font-family") is { } family ? OdfStyles.Family(family) : styles.Font(letters.Get("style:font-name"));
        if (level.Is("text:list-level-style-number"))
        {
            var format = level.Get("style:num-format");
            var counters = work.Counters;
            counters[depth] = start ?? (counters[depth] > 0 ? counters[depth] + 1 : (int)Math.Clamp(Odf.Number(level.Get("text:start-value")) ?? 1, 0, 1_000_000));
            Array.Clear(counters, depth + 1, counters.Length - depth - 1);
            if (string.IsNullOrEmpty(format))
            {
                return null;
            }

            var kind = format switch { "a" => NumberKind.LowerLetter, "A" => NumberKind.UpperLetter, "i" => NumberKind.LowerRoman, "I" => NumberKind.UpperRoman, _ => NumberKind.Decimal };
            var shown = (int)Math.Clamp(Odf.Number(level.Get("text:display-levels")) ?? 1, 1, depth + 1);
            var number = string.Join('.', counters.Skip(depth + 1 - shown).Take(shown - 1).Select(n => Math.Max(1, n).ToString(CultureInfo.InvariantCulture)).Append(ListNumbers.Write(kind, counters[depth])));
            return new ListMark(level.Get("style:num-prefix") + number + level.Get("style:num-suffix"), font is null ? look : look with { Font = font }, 0, depth, true, counters[depth], kind);
        }

        var sign = level.Get("text:bullet-char") is { Length: > 0 } c ? c : "•";
        if (SymbolFonts.IsOne(font))
        {
            var (plain, fitted) = SymbolFonts.Bullet(sign, font, look);
            return new ListMark(plain, fitted, 0, depth);
        }

        return new ListMark(sign, font is null ? look : look with { Font = font }, 0, depth);
    }

    /// <param name="gap">Whether the text so far ends with a space, so another one doesn't count.</param>
    private void Inline(XElement holder, IReadOnlyList<XElement> letters, OdfTextStyles look, List<Piece> pieces, string? link, ref bool gap, int depth)
    {
        if (depth > Deepest)
        {
            return;
        }

        var own = LookOf(letters, look.Auto) is var made && link is not null ? made with { Link = link } : made;
        foreach (var node in holder.Nodes())
        {
            if (node is XText text)
            {
                Add(pieces, Collapse(text.Value, ref gap), own, letters);
                continue;
            }

            if (node is not XElement element)
            {
                continue;
            }

            switch (element.Name.LocalName)
            {
                case "span":
                    var style = styles.Chain("text", element.Get("text:style-name"), look.Master);
                    Inline(element, [.. style.Parts("text-properties"), .. letters], look, pieces, link, ref gap, depth + 1);
                    break;
                case "a":
                    var target = element.Get("xlink:href");
                    Inline(element, letters, look, pieces, target is null ? link : Link(target), ref gap, depth + 1);
                    break;
                case "s":
                    Add(pieces, new string(' ', (int)Math.Clamp(Odf.Number(element.Get("text:c")) ?? 1, 1, 1000)), own, letters);
                    gap = false;
                    break;
                case "tab":
                    pieces.Add(new TabPiece(own));
                    gap = true;
                    break;
                case "line-break":
                    pieces.Add(new LinePiece(own));
                    gap = true;
                    break;
                case "annotation" or "annotation-end" or "note" or "ruby-text" or "forms" or "event-listeners":
                    break;
                default:
                    if (Field(element) is { } value)
                    {
                        Add(pieces, value, own, letters);
                        gap = false;
                    }
                    else
                    {
                        Inline(element, letters, look, pieces, link, ref gap, depth + 1);
                    }

                    break;
            }
        }
    }

    private string? Field(XElement element) => element.Name.LocalName switch
    {
        "page-number" => facts.Number.ToString(CultureInfo.InvariantCulture),
        "page-count" => facts.Count.ToString(CultureInfo.InvariantCulture),
        "footer" => facts.Footer ?? string.Empty,
        "header" => facts.Header ?? string.Empty,
        "date-time" => facts.Date ?? string.Empty,
        "page-name" => facts.Name ?? element.Value,
        _ => null,
    };

    public string? Link(string target) => target.StartsWith('#') ? facts.Jump(target[1..]) : Uri.TryCreate(target, UriKind.Absolute, out _) ? target : null;

    /// <summary>Any run of white space in the file is one space; more of them are written as elements.</summary>
    private static string Collapse(string text, ref bool gap)
    {
        var result = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            var space = c is ' ' or '\t' or '\r' or '\n';
            if (!space || !gap)
            {
                result.Append(space ? ' ' : c);
            }

            gap = space;
        }

        return result.ToString();
    }

    private static void Trim(List<Piece> pieces)
    {
        if (pieces is [.., TextPiece last] && last.Text.EndsWith(' ') && last.Text.Trim().Length > 0 && !last.Look.Underline)
        {
            pieces[^1] = last with { Text = last.Text.TrimEnd(' ') };
        }
    }

    private void Add(List<Piece> pieces, string text, Look look, IReadOnlyList<XElement> letters)
    {
        if (text.Length == 0)
        {
            return;
        }

        if (SymbolFonts.IsOne(look.Font))
        {
            pieces.Add(new TextPiece(SymbolFonts.Plain(text, look.Font), look with { Font = FontBook.Default }));
            return;
        }

        foreach (var (part, kind) in Scripts.Split(text))
        {
            var suffix = kind switch { ScriptKind.Chinese or ScriptKind.Japanese or ScriptKind.Korean => "-asian", ScriptKind.Complex => "-complex", _ => null };
            pieces.Add(new TextPiece(part, suffix is null ? look : look with
            {
                Font = FontOf(letters, suffix) ?? look.Font,
                Size = SizeOf(letters, "style:font-size" + suffix) ?? look.Size,
                Bold = First(letters, "style:font-weight" + suffix) is { } weight ? Heavy(weight) : look.Bold,
                Italic = First(letters, "style:font-style" + suffix) is { } slant ? slant != "normal" : look.Italic,
            }));
        }
    }

    private static string? First(IEnumerable<XElement> letters, string name) => letters.Select(l => l.Get(name)).FirstOrDefault(v => v is not null);

    private static bool Heavy(string weight) => weight == "bold" || Odf.Number(weight) >= 600;

    private string? FontOf(IEnumerable<XElement> letters, string suffix)
    {
        foreach (var element in letters)
        {
            if (element.Get(suffix.Length == 0 ? "fo:font-family" : "style:font-family" + suffix) is { Length: > 0 } family)
            {
                return OdfStyles.Family(family);
            }

            if (element.Get("style:font-name" + suffix) is { Length: > 0 } name)
            {
                return styles.Font(name);
            }
        }

        return null;
    }

    /// <summary>Percentages count from the size of the style below.</summary>
    private static float? SizeOf(IEnumerable<XElement> letters, string name)
    {
        var scale = 1f;
        foreach (var element in letters)
        {
            var text = element.Get(name);
            if (Odf.Percent(text) is { } part)
            {
                scale *= part;
            }
            else if (Odf.Length(text) is { } size and > 0)
            {
                return Math.Clamp(size * scale, 1, 4000);
            }
        }

        return null;
    }

    private Look LookOf(IReadOnlyList<XElement> letters, SKColor automatic)
    {
        var color = automatic;
        foreach (var element in letters)
        {
            // The element that says anything about the colour decides.
            if (element.Get("style:use-window-font-color") == "true")
            {
                break;
            }

            if (Odf.Color(element.Get("fo:color")) is { } own)
            {
                color = OdfPaints.Faint(own, Math.Clamp(Odf.Percent(First(letters, "loext:opacity")) ?? 1, 0, 1));
                break;
            }
        }

        var place = (First(letters, "style:text-position") ?? string.Empty).Split(' ')[0];
        var rise = place switch { "super" => 1, "sub" => -1, _ => Odf.Percent(place) ?? 0 };
        return new Look
        {
            Font = FontOf(letters, string.Empty) ?? FontBook.Default,
            Size = SizeOf(letters, "fo:font-size") ?? 18,
            Color = color,
            Bold = First(letters, "fo:font-weight") is { } weight && Heavy(weight),
            Italic = First(letters, "fo:font-style") is "italic" or "oblique",
            Underline = First(letters, "style:text-underline-style") is not (null or "none"),
            Strike = First(letters, "style:text-line-through-style") is not (null or "none") || First(letters, "style:text-line-through-type") is not (null or "none"),
            Case = First(letters, "fo:text-transform") == "uppercase" ? Case.Upper : First(letters, "fo:font-variant") == "small-caps" ? Case.Small : Case.AsIs,
            Script = rise > 0 ? Script.Super : rise < 0 ? Script.Sub : Script.None,
            Spacing = Math.Clamp(Odf.Length(First(letters, "fo:letter-spacing")) ?? 0, -100, 1000),
            Stretch = Math.Clamp(Odf.Percent(First(letters, "style:text-scale")) ?? 1, 0.1f, 10),
            Back = Odf.Color(First(letters, "fo:background-color")),
        };
    }
}
