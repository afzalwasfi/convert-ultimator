using System.Xml.Linq;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Layout.Shapes;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Slides.Pptx;

/// <summary>Reads tables with the look that their style gives to each cell.</summary>
internal sealed class Tables(Paints paints, Texts texts, Part? styles, IReadOnlyList<Source> levels)
{
    private const int MostCells = 100_000;

    /// <summary>The styles PowerPoint gives to new tables. Programs that write files often name one without including it.</summary>
    private static readonly Dictionary<string, string> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        ["{5C22544A-7EE6-4342-B048-85BDC9FD1C3A}"] = "accent1",
        ["{21E4AEA4-8DFA-4A89-87EB-49C32662AFE0}"] = "accent2",
        ["{F5AB1C69-6EDB-4FF4-983F-18BD219EF322}"] = "accent3",
        ["{00A15C55-8517-42AA-B614-E9B94910E393}"] = "accent4",
        ["{7DF18680-E054-41AD-8BC1-D1AEF772440D}"] = "accent5",
        ["{93296810-A885-4BE3-A3E7-6D5BEEA58F35}"] = "accent6",
        ["{073A0DAA-6AF3-43AB-8588-CEC1D06C72B9}"] = "dk1",
        ["{5940675A-B579-460E-94D1-54222C63F5DA}"] = "grid",
    };

    public SlideTable Read(XElement table, Part part, SKRect place)
    {
        var columns = table.Kid("tblGrid").Kids("gridCol").Take(1000).Select(c => Math.Clamp(c.Points("w") ?? 0, 0, 10_000)).ToList();
        var rows = table.Kids("tr").Take(MostCells / Math.Max(1, columns.Count)).ToList();
        if (columns.Sum() < 1 && columns.Count > 0)
        {
            columns = [.. columns.Select(_ => place.Width / columns.Count)];
        }

        var properties = table.Kid("tblPr");
        var look = new StyleOf(Style(properties), properties, rows.Count, columns.Count);
        var made = new List<SlideRow>();
        for (var r = 0; r < rows.Count; r++)
        {
            var cells = rows[r].Kids("tc").Take(columns.Count).ToList();
            made.Add(new SlideRow(Math.Clamp(rows[r].Points("h") ?? 0, 0, 10_000), [.. cells.Select((c, i) => Cell(c, part, look, r, i))]));
        }

        return new SlideTable(SKRect.Create(place.Left, place.Top, columns.Sum(), Math.Max(made.Sum(r => r.Height), 1)), columns, made) { RightToLeft = properties.Flag("rtl") == true };
    }

    private SlideCell Cell(XElement cell, Part part, StyleOf look, int row, int column)
    {
        if (cell.Flag("hMerge") == true || cell.Flag("vMerge") == true)
        {
            return new SlideCell { Covered = true };
        }

        var own = cell.Kid("tcPr");
        var wide = Math.Clamp(cell.Whole("gridSpan") ?? 1, 1, 1000);
        var high = Math.Clamp(cell.Whole("rowSpan") ?? 1, 1, 10_000);
        var stylePart = styles ?? part;
        var sections = look.Sections(row, column).ToList();
        var text = texts.Read(cell.Kid("txBody"), part, new TextStyles([.. sections.Select(s => new Source(Levels(s.Section.Kid("tcTxStyle")), stylePart)), .. levels], []));

        // The text body has settings of its own that PowerPoint ignores here.
        text = text is null ? null : text with
        {
            Padding = new SKRect(own.Points("marL") ?? 7.2f, own.Points("marT") ?? 3.6f, own.Points("marR") ?? 7.2f, own.Points("marB") ?? 3.6f),
            At = own.Text("anchor") switch { "ctr" => Side.Center, "b" => Side.Right, _ => Side.Left },
            Turn = own.Text("vert") switch { "vert" or "eaVert" => 90, "vert270" => 270, _ => 0 },
            Fit = TextFit.None,
            Columns = 1,
            Wrap = true,
        };

        return new SlideCell
        {
            Text = text,
            Columns = wide,
            Rows = high,
            Fill = Fill(own, part, sections, stylePart),
            Border = new Edges(
                Border("lnT", "top", "insideH", row == 0, s => row == s.Top),
                Border("lnR", "right", "insideV", column + wide >= look.Columns, s => column + wide - 1 >= s.Right),
                Border("lnB", "bottom", "insideH", row + high >= look.Rows, s => row + high - 1 >= s.Bottom),
                Border("lnL", "left", "insideV", column == 0, s => column == s.Left)),
            Falling = One("lnTlToBr"),
            Rising = One("lnBlToTr"),
        };

        Edge? One(string name) => own.Kid(name) is { } line ? EdgeOf([new Source(line, part)]) : null;

        Edge Border(string name, string outer, string inner, bool atEnd, Func<Region, bool> isEdge)
        {
            if (own.Kid(name) is { HasElements: true } line)
            {
                return EdgeOf([new Source(line, part)]) ?? Edge.None;
            }

            foreach (var section in sections)
            {
                if (section.Section.Kid("tcStyle", "tcBdr").Kid(isEdge(section) ? outer : inner) is { } border)
                {
                    var reference = border.Kid("lnRef");
                    return EdgeOf([new Source(border.Kid("ln"), stylePart), new Source(paints.Theme.Format("lnStyleLst", reference.Whole("idx") ?? 0), paints.Theme.Part ?? stylePart, paints.Theme.Color(reference))]) ?? Edge.None;
                }
            }

            return Edge.None;
        }
    }

    private Paint? Fill(XElement? own, Part part, List<Region> sections, Part stylePart)
    {
        var sources = new List<Source> { new(own, part) };
        foreach (var section in sections)
        {
            var style = section.Section.Kid("tcStyle");
            sources.Add(new Source(style.Kid("fill"), stylePart));
            if (style.Kid("fillRef") is { } reference && paints.Theme.Format("fillStyleLst", reference.Whole("idx") ?? 0) is { } format)
            {
                sources.Add(new Source(new XElement("fill", format), paints.Theme.Part ?? stylePart, paints.Theme.Color(reference)));
            }
        }

        return paints.Fill(sources);
    }

    private Edge? EdgeOf(IReadOnlyList<Source> sources)
    {
        if (paints.Line(sources) is not { } pen)
        {
            return null;
        }

        var twice = sources.Any(s => s.Element.Text("cmpd") == "dbl");
        return new Edge(Math.Max(0.25f, pen.Width), pen.Color, twice ? EdgeKind.Double : pen.Dashes.Count == 0 ? EdgeKind.Solid : pen.Dashes[0] <= 1 ? EdgeKind.Dotted : EdgeKind.Dashed);
    }

    /// <summary>The text look of a table style, written as a list of levels like all others.</summary>
    private static XElement? Levels(XElement? style)
    {
        if (style is null)
        {
            return null;
        }

        var run = new XElement("defRPr");
        foreach (var name in new[] { "b", "i" })
        {
            if (style.Text(name) is "on" or "off")
            {
                run.SetAttributeValue(name, style.Text(name) == "on" ? "1" : "0");
            }
        }

        if (style.Elements().FirstOrDefault(e => e.Name.LocalName.EndsWith("Clr", StringComparison.Ordinal)) is { } color)
        {
            run.Add(new XElement("solidFill", color));
        }

        return AllLevels(run);
    }

    public static XElement AllLevels(XElement run) => new("levels", Enumerable.Range(1, 9).Select(i => new XElement($"lvl{i}pPr", new XElement(run))));

    private XElement? Style(XElement? properties)
    {
        if (properties.Kid("tableStyle") is { } inside)
        {
            return inside;
        }

        if (properties.Kid("tableStyleId")?.Value.Trim() is not { Length: > 0 } id)
        {
            return null;
        }

        return styles?.Root.Kids("tblStyle").FirstOrDefault(s => string.Equals(s.Text("styleId"), id, StringComparison.OrdinalIgnoreCase))
            ?? (Known.TryGetValue(id, out var name) ? Usual(name) : null);
    }

    private static XElement Usual(string accent)
    {
        static XElement Fill(string name, int? tint = null) => new("solidFill", new XElement("schemeClr", new XAttribute("val", name), tint is { } t ? new XElement("tint", new XAttribute("val", t)) : null));
        static XElement Edge(string side, string color, int width) => new(side, new XElement("ln", new XAttribute("w", width), Fill(color)));
        static XElement Text(string color, bool bold) => new("tcTxStyle", bold ? new XAttribute("b", "on") : null, new XElement("schemeClr", new XAttribute("val", color)));
        var sides = new[] { "left", "right", "top", "bottom", "insideH", "insideV" };
        if (accent == "grid")
        {
            return new XElement("tblStyle", new XElement("wholeTbl", Text("tx1", false), new XElement("tcStyle", new XElement("tcBdr", sides.Select(s => Edge(s, "tx1", 12700))))));
        }

        XElement Strong(string name, XElement? border) => new(name, Text("lt1", true), new XElement("tcStyle", new XElement("tcBdr", border), new XElement("fill", Fill(accent))));
        return new XElement(
            "tblStyle",
            new XElement("wholeTbl", Text("dk1", false), new XElement("tcStyle", new XElement("tcBdr", sides.Select(s => Edge(s, "lt1", 12700))), new XElement("fill", Fill(accent, 20000)))),
            new XElement("band1H", new XElement("tcStyle", new XElement("fill", Fill(accent, 40000)))),
            new XElement("band1V", new XElement("tcStyle", new XElement("fill", Fill(accent, 40000)))),
            Strong("firstRow", Edge("bottom", "lt1", 38100)),
            Strong("lastRow", Edge("top", "lt1", 38100)),
            Strong("firstCol", null),
            Strong("lastCol", null));
    }

    /// <summary>The part of a table that a section of its style is for.</summary>
    private readonly record struct Region(XElement Section, int Left, int Top, int Right, int Bottom);

    private sealed class StyleOf(XElement? style, XElement? use, int rows, int columns)
    {
        public int Rows => rows;

        public int Columns => columns;

        /// <summary>What applies to a cell, beginning with what counts most.</summary>
        public IEnumerable<Region> Sections(int row, int column)
        {
            if (style is null)
            {
                yield break;
            }

            bool On(string name) => use.Flag(name) == true;
            var (top, bottom) = (On("firstRow") && row == 0, On("lastRow") && row == rows - 1);
            var (left, right) = (On("firstCol") && column == 0, On("lastCol") && column == columns - 1);
            var found = new List<(string Name, int Left, int Top, int Right, int Bottom)>();
            if ((top || bottom) && (left || right))
            {
                found.Add((top ? left ? "nwCell" : "neCell" : left ? "swCell" : "seCell", column, row, column, row));
            }

            if (top || bottom)
            {
                found.Add((top ? "firstRow" : "lastRow", 0, row, columns - 1, row));
            }

            if (left || right)
            {
                found.Add((left ? "firstCol" : "lastCol", column, 0, column, rows - 1));
            }

            if (On("bandRow") && !top && !bottom)
            {
                found.Add(((row - (On("firstRow") ? 1 : 0)) % 2 == 0 ? "band1H" : "band2H", 0, row, columns - 1, row));
            }

            if (On("bandCol") && !left && !right)
            {
                found.Add(((column - (On("firstCol") ? 1 : 0)) % 2 == 0 ? "band1V" : "band2V", column, 0, column, rows - 1));
            }

            found.Add(("wholeTbl", 0, 0, columns - 1, rows - 1));
            foreach (var (name, l, t, r, b) in found)
            {
                if (style.Kid(name) is { } section)
                {
                    yield return new Region(section, l, t, r, b);
                }
            }
        }
    }
}
