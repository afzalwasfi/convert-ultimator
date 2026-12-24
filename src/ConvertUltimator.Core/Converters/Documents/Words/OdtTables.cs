using System.Globalization;
using System.Xml.Linq;
using ConvertUltimator.Core.Converters.Documents.Layout;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Words;

internal sealed partial class OdtFlowReader
{
    private const int MostColumns = 500;
    private const int MostRows = 200_000;

    private void Table(XElement table, Sink sink, int depth)
    {
        if (depth + 1 > MostDepth)
        {
            return;
        }

        var style = _styles.Find("table", table.Attr("style-name"));
        var look = style.Own;
        if (look["display"] == "false" || table.Attr("display") == "false")
        {
            return;
        }

        if (Break(sink, style, look))
        {
            sink.Blocks.Add(Nothing([]) with { NewPage = true });
        }

        // Widths.
        var room = _room;
        var defaults = new List<string?>();
        var (own, shares) = (new List<float>(), new List<float>());
        foreach (var column in ColumnsOf(table, 0))
        {
            var about = _styles.Find("table-column", column.Attr("style-name")).Own;
            for (var n = Math.Clamp(WordXml.Whole(column.Attr("number-columns-repeated"), 1), 1, MostColumns); n > 0 && own.Count < MostColumns; n--)
            {
                own.Add(Math.Max(0, about.Length("column-width") ?? 0));
                shares.Add(float.TryParse(about["rel-column-width"]?.TrimEnd('*'), NumberStyles.Float, CultureInfo.InvariantCulture, out var share) && share > 0 ? share : 0);
                defaults.Add(column.Attr("default-cell-style-name"));
            }
        }

        var (left, right) = (look.Length("margin-left") ?? 0, look.Length("margin-right") ?? 0);
        var align = look["align"] ?? (look.Length("width") is null ? "margins" : "left");
        var wide = OdtLook.Percent(look["rel-width"]) is > 0 and var part ? room * Math.Min(part, 1)
            : align == "margins" ? room - left - right
            : look.Length("width") is > 1 and var width ? width : own.Sum() is > 1 and var sum ? sum : room;
        wide = Math.Max(5, wide);

        // Cells first, since rows can have more of them than there are columns.
        var rows = new List<(XElement Row, bool Header)>();
        RowsOf(table, false, rows, 0);
        var count = Math.Max(own.Count, 1);
        var widths = own.Count > 0 && own.All(w => w > 0) ? own : own.Count > 0 && shares.All(s => s > 0) ? shares : [.. Enumerable.Repeat(1f, count)];
        var scale = wide / widths.Sum();
        var columns = widths.Select(w => Math.Max(0.5f, w * scale)).ToList();

        var shade = OdtLook.Color(look["background-color"]);
        var (down, covers) = (new int[MostColumns], new int[MostColumns]);
        var made = new List<FlowRow>();
        foreach (var (row, header) in rows)
        {
            for (var n = Math.Clamp(WordXml.Whole(row.Attr("number-rows-repeated"), 1), 1, 1000); n > 0 && made.Count < MostRows; n--)
            {
                _ct.ThrowIfCancellationRequested();
                made.Add(Row(row, header, columns, defaults, shade, down, covers, depth));
            }
        }

        if (made.Count == 0)
        {
            return;
        }

        if (look["may-break-between-rows"] == "false" && made.Count < 60)
        {
            made = [.. made.Select(r => r with { KeepTogether = true })];
        }

        var side = align switch { "center" => Side.Center, "right" => Side.Right, _ => Side.Left };
        var above = look.Length("margin-top") ?? 0;
        if (above > 0.5f)
        {
            sink.Blocks.Add(Nothing([]) with { Before = above });
        }

        sink.Blocks.Add(new FlowTable(columns, made) { Side = side, Indent = side == Side.Left ? left : 0, RightToLeft = look["writing-mode"] is "rl-tb" or "rl" });
        if (look.Length("margin-bottom") is > 0.5f and var below)
        {
            sink.Blocks.Add(Nothing([]) with { After = below, KeepWithNext = false });
        }
    }

    private static IEnumerable<XElement> ColumnsOf(XElement parent, int depth)
    {
        foreach (var element in parent.Elements())
        {
            if (element.Name.LocalName == "table-column")
            {
                yield return element;
            }
            else if (depth < 10 && element.Name.LocalName is "table-columns" or "table-header-columns" or "table-column-group")
            {
                foreach (var inner in ColumnsOf(element, depth + 1))
                {
                    yield return inner;
                }
            }
        }
    }

    private static void RowsOf(XElement parent, bool header, List<(XElement Row, bool Header)> rows, int depth)
    {
        foreach (var element in parent.Elements())
        {
            if (element.Name.LocalName == "table-row")
            {
                rows.Add((element, header));
            }
            else if (depth < 10 && element.Name.LocalName is "table-rows" or "table-header-rows" or "table-row-group")
            {
                RowsOf(element, header || element.Name.LocalName == "table-header-rows", rows, depth + 1);
            }
        }
    }

    /// <param name="down">For each column, how many rows the cell above still reaches down.</param>
    /// <param name="covers">How many columns that cell is wide, at its first column.</param>
    private FlowRow Row(XElement row, bool header, List<float> columns, List<string?> defaults, SKColor? shade, int[] down, int[] covers, int depth)
    {
        var look = _styles.Find("table-row", row.Attr("style-name")).Own;
        shade = OdtLook.Color(look["background-color"]) ?? shade;
        var cells = new List<FlowCell>();
        var (at, owed) = (0, 0);
        foreach (var cell in row.Elements().Where(e => e.Name.LocalName is "table-cell" or "covered-table-cell"))
        {
            for (var n = Math.Clamp(WordXml.Whole(cell.Attr("number-columns-repeated"), 1), 1, MostColumns); n > 0; n--)
            {
                if (cell.Name.LocalName == "covered-table-cell")
                {
                    if (owed > 0)
                    {
                        // Under the wide cell before it.
                        owed--;
                    }
                    else if (at < columns.Count && down[at] > 0)
                    {
                        owed = Covered(ref at) - 1;
                    }
                    else if (at < columns.Count)
                    {
                        cells.Add(new FlowCell([]) { Shade = shade });
                        at++;
                    }

                    continue;
                }

                owed = 0;
                while (at < columns.Count && down[at] > 0)
                {
                    Covered(ref at);
                }

                if (at >= columns.Count)
                {
                    break;
                }

                var span = Math.Clamp(WordXml.Whole(cell.Attr("number-columns-spanned"), 1), 1, columns.Count - at);
                var tall = Math.Clamp(WordXml.Whole(cell.Attr("number-rows-spanned"), 1), 1, MostRows);
                cells.Add(Cell(cell, cell.Attr("style-name") ?? row.Attr("default-cell-style-name") ?? defaults.ElementAtOrDefault(at), columns.Skip(at).Take(span).Sum(), span, tall, shade, depth));
                if (tall > 1)
                {
                    (down[at], covers[at]) = (tall, span);
                }

                at += span;
                owed = span - 1;
            }
        }

        while (at < columns.Count && down[at] > 0)
        {
            Covered(ref at);
        }

        for (var i = 0; i < columns.Count; i++)
        {
            down[i] = Math.Max(0, down[i] - 1);
        }

        return new FlowRow(cells)
        {
            Height = Math.Clamp(look.Length("row-height") ?? look.Length("min-row-height") ?? 0, 0, 10_000),
            Exact = look.Length("row-height") is > 0,
            Header = header,
            KeepTogether = look["keep-together"] == "always",
        };

        int Covered(ref int at)
        {
            var span = Math.Max(1, covers[at]);
            cells.Add(new FlowCell([]) { Covered = true, Columns = span });
            at += span;
            return span;
        }
    }

    private FlowCell Cell(XElement cell, string? name, float width, int span, int tall, SKColor? shade, int depth)
    {
        var look = _styles.Find("table-cell", name).Own;
        var padding = look.Padding();
        var fill = OdtLook.Color(look["background-color"]) ?? shade;
        var (room, behind) = (_room, _behind);
        _room = Math.Max(5, width - padding.Left - padding.Right);
        _behind = fill ?? behind;
        var sink = new Sink(main: false);
        Walk(cell, sink, null, depth + 1);
        (_room, _behind) = (room, behind);
        var turn = look["writing-mode"] is "tb-rl" ? 90 : look["writing-mode"] is "bt-lr" ? 270 : (360 - WordXml.Whole(look["rotation-angle"])) % 360;
        return new FlowCell(sink.Blocks)
        {
            Columns = span,
            Rows = tall,
            Border = look.Edges() ?? Edges.None,
            Shade = fill,
            Padding = padding,
            TextAt = look["vertical-align"] switch { "middle" => Side.Center, "bottom" => Side.Right, _ => Side.Left },
            Turn = turn is 90 or 270 ? turn : 0,
        };
    }
}
