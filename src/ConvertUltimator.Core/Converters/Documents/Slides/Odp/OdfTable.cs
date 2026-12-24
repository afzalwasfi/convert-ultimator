using System.Xml.Linq;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Layout.Shapes;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Slides.Odp;

/// <summary>Reads a table on a slide.</summary>
internal sealed class OdfTable(OdfStyles styles, OdfPaints paints, OdfTexts texts, bool master, SKColor behind)
{
    private const int MostColumns = 1000;
    private const int MostRows = 10_000;

    public SlideTable Read(XElement table, SKRect area)
    {
        var columns = new List<float?>();
        foreach (var column in Deep(table, "table:table-column", "table:table-columns", "table:table-column-group", "table:table-header-columns"))
        {
            var width = Odf.Length(styles.Chain("table-column", column.Get("table:style-name"), master).Get("table-column-properties", "style:column-width"));
            for (var i = Repeated(column, "table:number-columns-repeated"); i > 0 && columns.Count < MostColumns; i--)
            {
                columns.Add(width);
            }
        }

        var lines = new List<XElement>();
        foreach (var row in Deep(table, "table:table-row", "table:table-rows", "table:table-row-group", "table:table-header-rows"))
        {
            for (var i = Repeated(row, "table:number-rows-repeated"); i > 0 && lines.Count < MostRows; i--)
            {
                lines.Add(row);
            }
        }

        var rows = new List<SlideRow>();
        for (var i = 0; i < lines.Count; i++)
        {
            rows.Add(Row(table, lines[i], i, lines.Count, Math.Max(1, columns.Count)));
        }

        var known = columns.Sum(c => c ?? 0);
        var unknown = columns.Count(c => c is null);
        var rest = unknown == 0 ? 0 : Math.Max(10, (area.Width - known) / unknown);
        return new SlideTable(area, columns.Count == 0 ? [area.Width] : [.. columns.Select(c => c ?? rest)], rows);
    }

    private static int Repeated(XElement element, string name) => (int)Math.Clamp(Odf.Number(element.Get(name)) ?? 1, 1, MostRows);

    /// <summary>The columns or rows, also those inside groups and headers.</summary>
    private static IEnumerable<XElement> Deep(XElement holder, string name, params string[] groups) =>
        holder.Elements().SelectMany(e => e.Is(name) ? [e] : groups.Any(e.Is) ? e.Elements(Odf.Name(name)) : []);

    private SlideRow Row(XElement table, XElement row, int index, int count, int wide)
    {
        var look = styles.Chain("table-row", row.Get("table:style-name"), master);
        var height = Odf.Length(look.Get("table-row-properties", "style:row-height")) ?? Odf.Length(look.Get("table-row-properties", "style:min-row-height")) ?? 0;
        var cells = new List<SlideCell>();
        foreach (var cell in row.Elements().Where(e => e.Is("table:table-cell") || e.Is("table:covered-table-cell")))
        {
            for (var i = Repeated(cell, "table:number-columns-repeated"); i > 0 && cells.Count < wide; i--)
            {
                cells.Add(cell.Is("table:covered-table-cell") ? new SlideCell { Covered = true } : Cell(table, row, cell, index, count, cells.Count, wide));
            }
        }

        while (cells.Count < wide)
        {
            cells.Add(new SlideCell());
        }

        return new SlideRow(height, cells);
    }

    private SlideCell Cell(XElement table, XElement row, XElement cell, int line, int lines, int column, int columns)
    {
        var own = styles.Chain("table-cell", cell.Get("table:style-name") ?? row.Get("table:default-cell-style-name"), master);
        var look = new StyleChain([.. own.Styles, .. Template(table, line, lines, column, columns)]);
        var all = look.Then(styles.Default("table-cell"));
        string? Get(string name) => all.Graphic(name) ?? all.Get("table-cell-properties", name) ?? all.Get("paragraph-properties", name);

        var fill = paints.Fill(all, false) ?? (Odf.Color(Get("fo:background-color")) is { } color ? new SolidPaint(color) : null);
        var back = ShapePainter.Plain(fill) is { Alpha: > 127 } there ? there : behind;
        var automatic = ((back.Red * 0.299) + (back.Green * 0.587) + (back.Blue * 0.114)) < 98 ? SKColors.White : SKColors.Black;
        float Padding(string side) => Odf.Length(Get("fo:padding-" + side)) ?? Odf.Length(Get("fo:padding")) ?? (side is "left" or "right" ? 7.1f : 3.55f);
        var body = texts.Read(cell, new OdfTextStyles(look, null, automatic, master));
        return new SlideCell
        {
            Columns = (int)Math.Clamp(Odf.Number(cell.Get("table:number-columns-spanned")) ?? 1, 1, columns - column),
            Rows = (int)Math.Clamp(Odf.Number(cell.Get("table:number-rows-spanned")) ?? 1, 1, lines - line),
            Fill = fill,
            Border = new Edges(Side("top"), Side("right"), Side("bottom"), Side("left")),
            Text = body.Count == 0 ? null : new SlideText(body)
            {
                Padding = new SKRect(Padding("left"), Padding("top"), Padding("right"), Padding("bottom")),
                At = (Get("draw:textarea-vertical-align") ?? Get("style:vertical-align")) switch { "middle" => Layout.Side.Center, "bottom" => Layout.Side.Right, _ => Layout.Side.Left },
            },
        };

        Edge Side(string side)
        {
            // "0.48pt solid #000000", or "none".
            var words = (Get("fo:border-" + side) ?? Get("fo:border") ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var width = words.Select(Odf.Length).FirstOrDefault(l => l is not null);
            return words.Length < 2 || width is null or <= 0 || words.Contains("none") ? Edge.None : EdgeOf(width.Value, words);
        }
    }

    private static Edge EdgeOf(float width, string[] words) => new(Math.Min(width, 100), words.Select(Odf.Color).FirstOrDefault(c => c is not null) ?? SKColors.Black, words.Contains("dashed") ? EdgeKind.Dashed : words.Contains("dotted") ? EdgeKind.Dotted : words.Contains("double") ? EdgeKind.Double : EdgeKind.Solid);

    /// <summary>What the design of the table gives to this cell, beginning with what counts most.</summary>
    private IEnumerable<XElement> Template(XElement table, int line, int lines, int column, int columns)
    {
        if (styles.Named("table-template", table.Get("table:template-name")) is not { } template)
        {
            return [];
        }

        bool Uses(string what) => table.Get("table:use-" + what) == "true";
        var parts = new List<string>();
        void When(bool fits, string part)
        {
            if (fits)
            {
                parts.Add(part);
            }
        }

        When(Uses("first-row-styles") && line == 0, "first-row");
        When(Uses("last-row-styles") && line == lines - 1, "last-row");
        When(Uses("first-column-styles") && column == 0, "first-column");
        When(Uses("last-column-styles") && column == columns - 1, "last-column");
        var row = line - (Uses("first-row-styles") ? 1 : 0);
        When(Uses("banding-rows-styles"), row % 2 == 0 ? "even-rows" : "odd-rows");
        When(Uses("banding-columns-styles"), column % 2 == 0 ? "even-columns" : "odd-columns");
        parts.AddRange(["body", "background"]);
        return parts.Select(p => template.One("table:" + p)).Select(p => p.Get("table:style-name") ?? p.Get("text:style-name")).SelectMany(n => styles.Chain("table-cell", n, master).Styles);
    }
}
