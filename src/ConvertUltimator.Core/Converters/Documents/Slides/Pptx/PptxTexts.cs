using System.Globalization;
using System.Xml.Linq;
using ConvertUltimator.Core.Converters.Documents.Layout;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Slides.Pptx;

/// <summary>Writes the text of shapes and cells. Everything is said outright, so nothing depends on a master.</summary>
/// <param name="link">Makes the hlinkClick element of a link, or null when it can't be followed.</param>
internal sealed class PptxTexts(string? language, Func<string, XElement?> link)
{
    private static readonly XNamespace A = Dml.A;

    /// <param name="number">The number of the slide where the text is known to show it; it becomes a field.</param>
    /// <param name="said">What the field shows.</param>
    public XElement Body(XName name, SlideText? text, int? number = null, string? said = null)
    {
        var body = new XElement(name, Box(text), new XElement(A + "lstStyle"));
        var counters = new int[9];
        var starts = new (string Type, int From)[9];
        foreach (var paragraph in text?.Paragraphs ?? [])
        {
            body.Add(Paragraph(paragraph, counters, starts, number, said));
        }

        if (text is not { Paragraphs.Count: > 0 })
        {
            body.Add(new XElement(A + "p"));
        }

        return body;
    }

    /// <summary>Which way text goes: across, on its side or upright under each other.</summary>
    public static string? Way(SlideText? text) => text is null ? null : text.Stacked ? "wordArtVert" : Math.Round(((text.Turn % 360) + 360) % 360) switch { 90 => "vert", 270 => "vert270", _ => null };

    private static XElement Box(SlideText? text)
    {
        if (text is null)
        {
            return new XElement(A + "bodyPr");
        }

        static long Room(float points) => Dml.Within(points * 12700.0, int.MinValue, int.MaxValue);
        var way = Way(text);
        return new XElement(A + "bodyPr",
            way is null && text.Turn != 0 ? Dml.At("rot", Dml.Angle(text.Turn)) : null,
            Dml.At("vert", way ?? "horz"),
            Dml.At("wrap", text.Wrap ? "square" : "none"),
            Dml.At("lIns", Room(text.Padding.Left)), Dml.At("tIns", Room(text.Padding.Top)), Dml.At("rIns", Room(text.Padding.Right)), Dml.At("bIns", Room(text.Padding.Bottom)),
            Dml.At("numCol", Math.Clamp(text.Columns, 1, 16)), Dml.At("spcCol", Dml.Within(text.ColumnGap * 12700.0, 0, int.MaxValue)), Dml.At("rtlCol", 0),
            Dml.At("anchor", Anchor(text)), Dml.At("anchorCtr", text.Middle ? 1 : 0),
            new XElement(A + (text.Fit switch { TextFit.Shrink => "normAutofit", TextFit.Grow => "spAutoFit", _ => "noAutofit" })));
    }

    public static string Anchor(SlideText? text) => text?.At switch { Side.Center => "ctr", Side.Right => "b", _ => "t" };

    private XElement Paragraph(SlideParagraph paragraph, int[] counters, (string Type, int From)[] starts, int? number, string? said)
    {
        var set = paragraph.Setting;
        var level = Math.Clamp(paragraph.Level, 0, 8);
        var (left, right) = set.RightToLeft ? (set.Right, set.Left) : (set.Left, set.Right);
        var written = paragraph.List is { Ordered: true } own && !ListNumbers.Counts(own) ? own : null;
        var look = paragraph.Pieces.OfType<TextPiece>().Select(t => t.Look).FirstOrDefault() ?? paragraph.End;
        var bullet = written is null ? Bullet(paragraph, level, counters, starts, look) : null;

        var element = new XElement(A + "p", new XElement(A + "pPr",
            Dml.At("marL", Room(left)), Dml.At("marR", Room(right)),
            level > 0 ? Dml.At("lvl", level) : null,
            Dml.At("indent", Dml.Within(set.First * 12700.0, -51_206_400, 51_206_400)),
            Dml.At("algn", set.Side switch { Side.Left => "l", Side.Center => "ctr", Side.Right => "r", Side.Justify => "just", _ => set.RightToLeft ? "r" : "l" }),
            Dml.At("defTabSz", Room(set.DefaultTab)),
            Dml.At("rtl", set.RightToLeft ? 1 : 0),
            new XElement(A + "lnSpc", set.Rule == LineRule.Exact ? Points(set.Line) : new XElement(A + "spcPct", Dml.At("val", set.Rule == LineRule.Multiple ? Dml.Within(set.Line * 100_000.0, 1000, 13_200_000) : 100_000))),
            new XElement(A + "spcBef", Points(paragraph.Before)),
            new XElement(A + "spcAft", Points(paragraph.After)),
            bullet is null ? new XElement(A + "buNone") : bullet,
            set.Tabs.Count == 0 ? null : new XElement(A + "tabLst", set.Tabs.Take(32).Select(t => new XElement(A + "tab", Dml.At("pos", Dml.Emu(t.At)), Dml.At("algn", t.Kind switch { TabKind.Center => "ctr", TabKind.Right => "r", TabKind.Decimal => "dec", _ => "l" }))))));

        if (written is not null && paragraph.Pieces.Count > 0)
        {
            // No list counts like "2.1.3", so the number becomes part of the text.
            element.Add(Run(written.Text + "\t", written.Look));
        }

        foreach (var piece in paragraph.Pieces)
        {
            switch (piece)
            {
                case TextPiece { Text.Length: > 0 } text:
                    element.Add(number is { } n && text.Text.Trim() == n.ToString(CultureInfo.InvariantCulture)
                        ? new XElement(A + "fld", Dml.At("id", "{B6F15528-21DE-4FAA-801E-634DDDAF4B2B}"), Dml.At("type", "slidenum"), Letters("rPr", text.Look), new XElement(A + "t", said ?? text.Text.Trim()))
                        : Run(SlideParts.Line(text.Text), text.Look));
                    break;
                case TabPiece tab:
                    element.Add(Run("\t", tab.Look));
                    break;
                case LinePiece line:
                    element.Add(new XElement(A + "br", Letters("rPr", line.Look)));
                    break;
            }
        }

        element.Add(Letters("endParaRPr", paragraph.Pieces.Count > 0 ? look with { Link = null } : paragraph.End));
        return element;
    }

    private static long Room(float points) => Dml.Within(points * 12700.0, 0, 51_206_400);

    private static XElement Points(float points) => new(A + "spcPts", Dml.At("val", Dml.Within(points * 100.0, 0, 158_400)));

    private static object?[]? Bullet(SlideParagraph paragraph, int level, int[] counters, (string Type, int From)[] starts, Look text)
    {
        if (paragraph.Pieces.Count > 0)
        {
            Array.Clear(counters, level + 1, 8 - level);
            if (paragraph.List is not { Ordered: true })
            {
                counters[level] = 0;
            }
        }

        if (paragraph.List is not { Text.Length: > 0 } mark)
        {
            return null;
        }

        XElement kind;
        if (mark.Ordered)
        {
            // Programs count for themselves as long as neither the type nor the first number changes.
            var type = ListNumbers.TypeOf(mark);
            if (counters[level] == 0 || starts[level].Type != type || counters[level] + 1 != mark.Number)
            {
                starts[level] = (type, mark.Number);
            }

            counters[level] = mark.Number;
            kind = new XElement(A + "buAutoNum", Dml.At("type", type), starts[level].From == 1 ? null : Dml.At("startAt", starts[level].From));
        }
        else
        {
            kind = new XElement(A + "buChar", Dml.At("char", SlideParts.Line(mark.Text)));
        }

        return
        [
            new XElement(A + "buClr", Dml.Color(mark.Look.Color)),
            new XElement(A + "buSzPct", Dml.At("val", Dml.Within(mark.Look.Size / Math.Max(1, text.Size) * 100_000.0, 25_000, 400_000))),
            new XElement(A + "buFont", Dml.At("typeface", SlideParts.Line(mark.Look.Font))),
            kind,
        ];
    }

    private XElement Run(string text, Look look) => new(A + "r", Letters("rPr", look), new XElement(A + "t", text));

    private XElement Letters(string name, Look look)
    {
        var rise = look.Script switch { Script.Super => 30_000, Script.Sub => -25_000, _ => look.Rise == 0 ? 0 : Dml.Within(look.Rise / Math.Max(1, look.Size) * 100_000.0, -400_000, 400_000) };
        var font = SlideParts.Line(look.Font);
        XElement? Face(string kind) => font.Length == 0 ? null : new XElement(A + kind, Dml.At("typeface", font));
        return new XElement(A + name,
            language is null ? null : Dml.At("lang", language),
            Dml.At("sz", Dml.Within(look.Size * 100.0, 100, 400_000)),
            Dml.At("b", look.Bold ? 1 : 0), Dml.At("i", look.Italic ? 1 : 0),
            Dml.At("u", look.Underline ? "sng" : "none"),
            Dml.At("strike", look.Strike ? "sngStrike" : "noStrike"),
            look.Case switch { Case.Upper => Dml.At("cap", "all"), Case.Small => Dml.At("cap", "small"), _ => null },
            look.Spacing == 0 ? null : Dml.At("spc", Dml.Within(look.Spacing * 100.0, -400_000, 400_000)),
            rise == 0 ? null : Dml.At("baseline", rise),
            Dml.Solid(look.Color),
            look.Back is { Alpha: > 0 } back ? new XElement(A + "highlight", Dml.Color(back)) : null,
            Face("latin"), Face("ea"), Face("cs"),
            look.Link is null ? null : link(look.Link));
    }
}
