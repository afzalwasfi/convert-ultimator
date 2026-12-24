using System.Globalization;
using System.Text;
using System.Xml.Linq;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Layout.Shapes;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Slides.Pptx;

/// <summary>Where the text of a shape gets its look from, beginning with what counts most: its own lists of levels, then those of the layout, the master and the presentation.</summary>
/// <param name="Bodies">The bodyPr elements in the same order.</param>
internal sealed record TextStyles(IReadOnlyList<Source> Levels, IReadOnlyList<Source> Bodies);

/// <summary>What only the slide knows.</summary>
/// <param name="Jump">Turns a link inside the presentation into #slide3.</param>
internal sealed record SlideFacts(int Number, Func<Relation, string?> Jump);

internal sealed class Texts(Paints paints, SlideFacts facts)
{
    private const int MostParagraphs = 20_000;
    private const float DefaultSize = 18;
    private const float LetterHeight = 1.2f;

    private readonly Theme _theme = paints.Theme;

    /// <param name="body">The txBody element, or null for only the styles.</param>
    public SlideText? Read(XElement? body, Part part, TextStyles styles)
    {
        if (body is null)
        {
            return null;
        }

        var boxes = styles.Bodies.Prepend(new Source(body.Kid("bodyPr"), part)).Where(b => b.Element is not null).Select(b => b.Element!).ToList();
        string? Box(string name) => boxes.Select(b => b.Text(name)).FirstOrDefault(v => v is not null);
        float Inset(string name, float usual) => boxes.Select(b => b.Points(name)).FirstOrDefault(v => v is not null) ?? usual;
        var fit = boxes.SelectMany(b => b.Elements()).FirstOrDefault(e => e.Name.LocalName is "normAutofit" or "spAutoFit" or "noAutofit");
        var shrink = fit?.Name.LocalName == "normAutofit";
        var scale = shrink ? Math.Clamp(fit.Part("fontScale") ?? 1, 0.05f, 1) : 1;
        var tighter = shrink ? Math.Clamp(fit.Part("lnSpcReduction") ?? 0, 0, 0.9f) : 0;
        var direction = Box("vert");
        var levels = new Source[] { new(body.Kid("lstStyle"), part) }.Concat(styles.Levels).Where(s => s.Element is { HasElements: true }).ToList();

        var counters = new int[9];
        var kinds = new string?[9];
        var paragraphs = new List<SlideParagraph>();
        foreach (var p in body.Kids("p").Take(MostParagraphs))
        {
            paragraphs.Add(Paragraph(p, part, levels, scale, tighter, counters, kinds));
        }

        return new SlideText(paragraphs)
        {
            Padding = new SKRect(Inset("lIns", 7.2f), Inset("tIns", 3.6f), Inset("rIns", 7.2f), Inset("bIns", 3.6f)),
            At = Box("anchor") switch { "ctr" => Side.Center, "b" => Side.Right, _ => Side.Left },
            Middle = Box("anchorCtr") is "1" or "true",
            Wrap = Box("wrap") != "none",
            Fit = shrink ? TextFit.Shrink : fit?.Name.LocalName == "spAutoFit" ? TextFit.Grow : TextFit.None,
            Columns = (int)Math.Clamp(Xml.Number(Box("numCol")) ?? 1, 1, 16),
            ColumnGap = Math.Max(0, Inset("spcCol", 0)),
            Turn = direction switch { "vert" or "eaVert" or "mongolianVert" => 90, "vert270" => 270, _ => (float)((Xml.Number(Box("rot")) ?? 0) / 60000 % 360) },
            Stacked = direction is "wordArtVert" or "wordArtVertRtl",
        };
    }

    /// <summary>The plain words of a text body, with line breaks between paragraphs.</summary>
    public static string Words(XElement? body) => string.Join('\n', body.Kids("p").Select(p => string.Concat(p.Elements().Select(e => e.Name.LocalName switch
    {
        "r" or "fld" => e.Kid("t")?.Value,
        "br" => "\n",
        _ => null,
    }))));

    private SlideParagraph Paragraph(XElement p, Part part, List<Source> levels, float scale, float tighter, int[] counters, string?[] kinds)
    {
        var own = p.Kid("pPr");
        var level = Math.Clamp(own.Whole("lvl") ?? 0, 0, 8);
        var name = "lvl" + (level + 1).ToString(CultureInfo.InvariantCulture) + "pPr";
        var inherited = levels.Select(s => s with { Element = s.Element.Kid(name) }).Where(s => s.Element is not null).ToList();
        var all = inherited.Prepend(new Source(own, part)).Where(s => s.Element is not null).ToList();
        var letters = inherited.Select(s => s with { Element = s.Element.Kid("defRPr") }).Where(s => s.Element is not null).ToList();

        XElement? First(params string[] names) => all.SelectMany(s => s.Element!.Elements()).FirstOrDefault(e => names.Contains(e.Name.LocalName));
        float Length(string attribute) => all.Select(s => s.Element.Points(attribute)).FirstOrDefault(v => v is not null) ?? 0;

        var pieces = new List<Piece>();
        Look? first = null;
        foreach (var item in p.Elements())
        {
            switch (item.Name.LocalName)
            {
                case "r" or "fld" when Said(item) is { Length: > 0 } text:
                    var look = LookOf(item.Kid("rPr"), part, letters, scale);
                    first ??= look;
                    AddText(pieces, text, look, item.Kid("rPr"), part, letters);
                    break;
                case "br":
                    pieces.Add(new LinePiece(LookOf(item.Kid("rPr"), part, letters, scale)));
                    break;
                case "m" or "oMathPara" or "oMath":
                    pieces.Add(new TextPiece(string.Concat(item.DescendantsAndSelf().Where(e => e.Name.LocalName == "t").Select(e => e.Value)), LookOf(null, part, letters, scale)));
                    break;
            }
        }

        var end = LookOf(p.Kid("endParaRPr"), part, letters, scale);
        var size = pieces.OfType<TextPiece>().Select(t => t.Look.Size).DefaultIfEmpty(end.Size).Max();
        var rtl = all.Select(s => s.Element.Flag("rtl")).FirstOrDefault(v => v is not null) == true;
        var side = all.Select(s => s.Element.Text("algn")).FirstOrDefault(v => v is not null) switch
        {
            "l" => Side.Left,
            "ctr" => Side.Center,
            "r" => Side.Right,
            "just" or "justLow" or "dist" or "thaiDist" => Side.Justify,
            _ => Side.Start,
        };
        var (left, right) = (Math.Max(0, Length("marL")), Math.Max(0, Length("marR")));
        var spacing = First("lnSpc");
        var line = spacing.Kid("spcPts").Number("val") is { } exact ? (float)exact / 100 : Math.Max(0.1f, (spacing.Kid("spcPct").Part("val") ?? 1) - tighter);
        var setting = new Setting
        {
            Side = side,
            RightToLeft = rtl,
            Left = rtl ? right : left,
            Right = rtl ? left : right,
            First = Math.Max(Length("indent"), -left),
            Rule = spacing.Kid("spcPts") is not null ? LineRule.Exact : LineRule.Multiple,
            Line = line,
            LetterHeight = LetterHeight,
            DefaultTab = Math.Max(1, all.Select(s => s.Element.Points("defTabSz")).FirstOrDefault(v => v is not null) ?? 72),
            Tabs = [.. First("tabLst").Kids("tab").Take(64).Select(t => new TabStop(t.Points("pos") ?? 0, t.Text("algn") switch { "ctr" => TabKind.Center, "r" => TabKind.Right, "dec" => TabKind.Decimal, _ => TabKind.Left }))],
        };

        return new SlideParagraph(pieces)
        {
            Setting = setting,
            End = end,
            Before = Gap(First("spcBef"), size) * (1 - tighter),
            After = Gap(First("spcAft"), size) * (1 - tighter),
            Level = level,
            List = Mark(all, First("buNone", "buChar", "buAutoNum", "buBlip"), first ?? end, level, pieces.Count > 0, counters, kinds),
        };
    }

    private static float Gap(XElement? spacing, float size) =>
        spacing.Kid("spcPts").Number("val") is { } points ? Math.Clamp((float)points / 100, 0, 2000) : Math.Clamp((spacing.Kid("spcPct").Part("val") ?? 0) * size * LetterHeight, 0, 2000);

    private ListMark? Mark(List<Source> all, XElement? kind, Look text, int level, bool shown, int[] counters, string?[] kinds)
    {
        var automatic = kind?.Name.LocalName == "buAutoNum";
        if (shown)
        {
            // Text that is further out ends the lists inside it.
            Array.Clear(counters, level + 1, 8 - level);
            if (!automatic)
            {
                counters[level] = 0;
            }
        }

        if (kind is null or { Name.LocalName: "buNone" } || !shown)
        {
            return null;
        }

        var look = text with { Underline = false, Strike = false, Back = null, Script = Script.None, Link = null, Rise = 0, Spacing = 0, Case = Case.AsIs };
        foreach (var source in all)
        {
            if (source.Element!.Elements().FirstOrDefault(e => e.Name.LocalName is "buClr" or "buClrTx") is { } color)
            {
                look = color.Name.LocalName == "buClr" && _theme.Color(color, source.Holder) is { } own ? look with { Color = own } : look;
                break;
            }
        }

        var size = all.SelectMany(s => s.Element!.Elements()).FirstOrDefault(e => e.Name.LocalName is "buSzPct" or "buSzPts" or "buSzTx");
        look = size?.Name.LocalName switch
        {
            "buSzPct" => look with { Size = look.Size * Math.Clamp(size.Part("val") ?? 1, 0.25f, 4) },
            "buSzPts" => look with { Size = Math.Clamp((float)(size.Number("val") ?? 1800) / 100, 1, 400) },
            _ => look,
        };
        var font = all.SelectMany(s => s.Element!.Elements()).FirstOrDefault(e => e.Name.LocalName is "buFont" or "buFontTx");
        var face = font?.Name.LocalName == "buFont" ? _theme.Font(font.Text("typeface")) : null;

        if (automatic)
        {
            var type = kind.Text("type") ?? "arabicPeriod";
            var start = Math.Clamp(kind.Whole("startAt") ?? 1, 1, 32767);
            var key = type + start.ToString(CultureInfo.InvariantCulture);
            counters[level] = counters[level] > 0 && kinds[level] == key ? counters[level] + 1 : start;
            kinds[level] = key;
            var (number, numbers) = ListNumbers.Write(type, counters[level]);
            return new ListMark(number, face is null ? look : look with { Font = face }, 0, level, true, counters[level], numbers);
        }

        if (kind.Name.LocalName == "buBlip")
        {
            return new ListMark("•", look, 0, level);
        }

        var sign = kind.Text("char") is { Length: > 0 } c ? c : "•";
        if (SymbolFonts.IsOne(face))
        {
            var (plain, fitted) = SymbolFonts.Bullet(sign, face, look);
            return new ListMark(plain, fitted, 0, level);
        }

        return new ListMark(sign, face is null ? look : look with { Font = face }, 0, level);
    }

    /// <summary>Numbers and dates are kept as the file last had them, as today's date would change what the slide says.</summary>
    private string? Said(XElement run)
    {
        var text = run.Kid("t")?.Value;
        if (run.Name.LocalName == "fld")
        {
            var type = run.Text("type") ?? string.Empty;
            if (type == "slidenum")
            {
                return facts.Number.ToString(CultureInfo.InvariantCulture);
            }

            if (type.StartsWith("datetime", StringComparison.Ordinal) && string.IsNullOrWhiteSpace(text))
            {
                return DateTime.Now.ToString("d", CultureInfo.CurrentCulture);
            }
        }

        return text?.Replace("_x000D_", string.Empty, StringComparison.Ordinal);
    }

    private Look LookOf(XElement? own, Part part, List<Source> inherited, float scale)
    {
        var all = own is null ? inherited : [new Source(own, part), .. inherited];
        string? First(string name) => all.Select(s => s.Element.Text(name)).FirstOrDefault(v => v is not null);
        XElement? Kid(string name) => all.Select(s => s.Element.Kid(name)).FirstOrDefault(e => e is not null);

        var size = (float)Math.Clamp((Xml.Number(First("sz")) ?? (DefaultSize * 100)) / 100, 1, 4000) * scale;
        var paint = paints.Fill(all);
        var color = ShapePainter.Plain(paint);
        if (color is null && all.Any(s => s.Element.Kid("noFill") is not null))
        {
            // Hollow letters: only their outline can be seen, so they get its colour.
            color = ShapePainter.Plain(paints.Fill(all.Select(s => s with { Element = s.Element.Kid("ln") }))) ?? SKColors.Transparent;
        }

        var rise = Xml.Number(First("baseline")) is { } raised ? raised > 1000 ? raised / 1000 : raised : 0;
        var link = Link(own.Kid("hlinkClick"), part);
        return new Look
        {
            Font = _theme.Font(Kid("latin").Text("typeface")) ?? _theme.Font("+mn-lt") ?? FontBook.Default,
            Size = size,
            Color = (link is null ? null : _theme.Named("hlink")) ?? color ?? _theme.Named("tx1") ?? SKColors.Black,
            Bold = First("b") is "1" or "true",
            Italic = First("i") is "1" or "true",
            Underline = link is not null || First("u") is not (null or "none"),
            Strike = First("strike") is "sngStrike" or "dblStrike",
            Case = First("cap") switch { "all" => Case.Upper, "small" => Case.Small, _ => Case.AsIs },
            Script = rise > 0 ? Script.Super : rise < 0 ? Script.Sub : Script.None,
            Spacing = (float)Math.Clamp((Xml.Number(First("spc")) ?? 0) / 100, -100, 1000) * scale,
            Back = _theme.Color(own.Kid("highlight")),
            Link = link,
        };
    }

    public string? Link(XElement? click, Part part)
    {
        if (click is null || part.Find(click.Relation("id")) is not { } relation)
        {
            return null;
        }

        return relation.Outside ? Uri.TryCreate(relation.Target, UriKind.Absolute, out _) ? relation.Target : null : facts.Jump(relation);
    }

    /// <summary>Chinese, Japanese, Korean, Arabic and the like have fonts of their own next to the Latin one.</summary>
    private void AddText(List<Piece> pieces, string text, Look look, XElement? own, Part part, List<Source> inherited)
    {
        var all = own is null ? inherited : [new Source(own, part), .. inherited];
        string? Face(string name) => all.Select(s => s.Element.Kid(name).Text("typeface")).FirstOrDefault(v => v is not null);
        if (_theme.Font(Face("sym")) is { } symbols && SymbolFonts.IsOne(symbols) && text.Any(c => c is >= '\uF000' and <= '\uF0FF'))
        {
            pieces.Add(new TextPiece(SymbolFonts.Plain(text, symbols), look));
            return;
        }

        if (SymbolFonts.IsOne(look.Font))
        {
            pieces.Add(new TextPiece(SymbolFonts.Plain(text, look.Font), look with { Font = _theme.Font("+mn-lt") ?? FontBook.Default }));
            return;
        }

        var start = 0;
        var script = 0;
        for (var i = 0; i <= text.Length;)
        {
            var rune = i < text.Length ? Rune.TryGetRuneAt(text, i, out var there) ? there : Rune.ReplacementChar : default;
            var now = i == text.Length ? -1 : Kind(rune.Value);
            if (now != 0 && now != script)
            {
                if (i > start)
                {
                    pieces.Add(new TextPiece(text[start..i], Faced(script)));
                }

                start = i;
                script = now;
            }

            i += i < text.Length ? rune.Utf16SequenceLength : 1;
        }

        Look Faced(int kind) => kind switch
        {
            2 or 3 or 4 when _theme.Font(Face("ea") ?? "+mn-ea", kind == 3 ? "Jpan" : kind == 4 ? "Hang" : "Hans") is { } east => look with { Font = east },
            5 when _theme.Font(Face("cs") ?? "+mn-cs", "Arab") is { } complex => look with { Font = complex },
            _ => look,
        };

        // 0 fits with whatever is around it, 1 has the Latin font.
        static int Kind(int c) => c switch
        {
            ' ' or (>= 0x2000 and <= 0x206F) or (>= '0' and <= '9') => 0,
            (>= 0x590 and <= 0x8FF) or (>= 0xFB1D and <= 0xFDFF) or (>= 0xFE70 and <= 0xFEFC) => 5,
            >= 0x3040 and <= 0x30FF => 3,
            (>= 0xAC00 and <= 0xD7A3) or (>= 0x1100 and <= 0x11FF) => 4,
            (>= 0x2E80 and <= 0x9FFF) or (>= 0xF900 and <= 0xFAFF) or (>= 0xFF00 and <= 0xFFEF) or (>= 0x20000 and <= 0x3FFFF) => 2,
            _ => 1,
        };
    }
}
