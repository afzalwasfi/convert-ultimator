using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Layout.Charts;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Slides.Odp;

/// <summary>Reads the charts of OpenDocument files, which keep their numbers in a small table of their own.</summary>
internal sealed partial class OdfCharts
{
    private const int MostSeries = 256;
    private const int MostPoints = 20_000;
    private const int MostRows = 20_000;
    private const int MostColumns = 1024;

    private static readonly SKColor[] Usual = [new(0x00, 0x45, 0x86), new(0xFF, 0x42, 0x0E), new(0xFF, 0xD3, 0x20), new(0x57, 0x9D, 0x1C), new(0x7E, 0x00, 0x21), new(0x83, 0xCA, 0xFF)];

    private readonly OdfStyles _styles;
    private readonly List<List<(double? Number, string Text)>> _table = [];

    private OdfCharts(XElement root, XElement? table)
    {
        _styles = new OdfStyles(null, root);
        foreach (var row in table?.Descendants(Odf.Name("table:table-row")).Take(MostRows) ?? [])
        {
            var cells = new List<(double?, string)>();
            foreach (var cell in row.All("table:table-cell"))
            {
                for (var i = Math.Clamp(Odf.Number(cell.Get("table:number-columns-repeated")) ?? 1, 1, MostColumns); i > 0 && cells.Count < MostColumns; i--)
                {
                    cells.Add((Odf.Number(cell.Get("office:value")), string.Join(' ', cell.All("text:p").Select(p => p.Value))));
                }
            }

            _table.Add(cells);
        }
    }

    /// <param name="root">Of the content part of the chart.</param>
    /// <returns>Null when there is nothing in it this app can draw.</returns>
    public static Chart? Read(XElement? root)
    {
        var chart = root.One("office:body").One("office:chart").One("chart:chart");
        var area = chart.One("chart:plot-area");
        return root is null || chart is null || area is null ? null : new OdfCharts(root, chart.One("table:table")).Read(chart, area);
    }

    private Chart? Read(XElement chart, XElement area)
    {
        var plot = Look(area);
        var axes = area.All("chart:axis").ToList();
        var across = axes.FirstOrDefault(a => a.Get("chart:dimension") == "x");
        var ups = axes.Where(a => a.Get("chart:dimension") == "y").ToList();
        var categories = Cells(across.One("chart:categories").Get("table:cell-range-address")).Select(c => c.Text).ToList();
        var main = chart.Get("chart:class") ?? "chart:bar";
        var lying = plot.Get("chart-properties", "chart:vertical") == "true";
        var plots = new List<ChartPlot>();
        var number = 0;
        foreach (var group in area.All("chart:series").Take(MostSeries).GroupBy(s => (Class: s.Get("chart:class") ?? main, Second: s.Get("chart:attached-axis") is { } axis && axis != "primary-y")))
        {
            if (KindOf(group.Key.Class, lying) is not { } kind)
            {
                continue;
            }

            var up = ups.FirstOrDefault(a => (a.Get("chart:name") ?? "primary-y") != "primary-y" == group.Key.Second);
            var spacing = Look(up);
            var series = group.Select(s => Series(s, kind, number++, plot)).ToList();
            plots.Add(new ChartPlot(kind, series)
            {
                Stack = plot.Get("chart-properties", "chart:percentage") == "true" ? ChartStack.Full : plot.Get("chart-properties", "chart:stacked") == "true" ? ChartStack.Stacked : ChartStack.None,
                Gap = (float)Math.Clamp(Odf.Number(spacing.Get("chart-properties", "chart:gap-width")) ?? 100, 0, 500) / 100,
                Overlap = (float)Math.Clamp(Odf.Number(spacing.Get("chart-properties", "chart:overlap")) ?? 0, -100, 100) / 100,
                Colorful = kind is ChartKind.Pie or ChartKind.Doughnut,
                Start = Turned(90 - (Odf.Angle(plot.Get("chart-properties", "chart:angle-offset") is { } start ? start + "deg" : null) ?? 90)),
                Filled = group.Key.Class.EndsWith("filled-radar", StringComparison.Ordinal),
                Second = group.Key.Second,
            });
        }

        if (plots.Count == 0)
        {
            return null;
        }

        var back = Ink(Look(chart), true);
        var first = ups.FirstOrDefault(a => (a.Get("chart:name") ?? "primary-y") == "primary-y") ?? ups.FirstOrDefault();
        var second = ups.FirstOrDefault(a => a != first);
        return new Chart
        {
            Title = Words(chart.One("chart:title"), 13),
            Plots = plots,
            Categories = categories,
            Across = Axis(across) with { OnMarks = false },
            Up = Axis(first),
            SecondUp = second is null ? null : Axis(second) with { AtEnd = true },
            Legend = Legend(chart.One("chart:legend")),
            Back = back.Fill is null && !back.Empty ? back with { Empty = true, NoLine = true } : back,
            Inside = Ink(Look(area.One("chart:wall")), true),
            Colors = Usual,
        };
    }

    private static float Turned(float angle) => ((angle % 360) + 360) % 360;

    private static ChartKind? KindOf(string name, bool lying) => name[(name.IndexOf(':') + 1)..] switch
    {
        "bar" => lying ? ChartKind.Bar : ChartKind.Column,
        "line" or "stock" => ChartKind.Line,
        "area" => ChartKind.Area,
        "circle" => ChartKind.Pie,
        "ring" => ChartKind.Doughnut,
        "scatter" => ChartKind.Scatter,
        "bubble" => ChartKind.Bubble,
        "radar" or "filled-radar" => ChartKind.Radar,
        _ => null,
    };

    private StyleChain Look(XElement? element) => _styles.Chain("chart", element.Get("chart:style-name"), false);

    private ChartSeries Series(XElement element, ChartKind kind, int number, StyleChain plot)
    {
        var look = Look(element);
        var all = look.Then(plot);
        string? Get(string name) => all.Get("chart-properties", name);
        var points = new Dictionary<int, ChartInk>();
        var at = 0;
        foreach (var point in element.All("chart:data-point"))
        {
            var own = Look(point);
            var count = (int)Math.Clamp(Odf.Number(point.Get("chart:repeated")) ?? 1, 1, MostPoints);
            if (own.Styles.Count > 0)
            {
                var ink = Ink(own, true);
                for (var i = 0; i < count && at + i < MostPoints; i++)
                {
                    points[at + i] = ink;
                }
            }

            at = Math.Min(MostPoints, at + count);
        }

        var domains = element.All("chart:domain").Select(d => Cells(d.Get("table:cell-range-address")).Select(c => c.Number).ToList()).ToList();
        var lines = kind is ChartKind.Line or ChartKind.Scatter or ChartKind.Radar;
        var symbol = Get("chart:symbol-type");
        var size = Odf.Length(Get("chart:symbol-width")) ?? 5;
        var ink2 = Ink(look, !lines);
        var marker = symbol switch
        {
            null or "none" => new ChartMarker(MarkerKind.None),
            "automatic" => new ChartMarker(ChartReader.Auto(number), size),
            _ => new ChartMarker(Named(Get("chart:symbol-name")), size),
        };
        var value = Get("chart:data-label-number") ?? "none";
        var labels = new ChartLabels
        {
            Value = value.StartsWith("value", StringComparison.Ordinal),
            Percent = value.Contains("percentage", StringComparison.Ordinal),
            Category = Get("chart:data-label-text") == "true",
            Series = Get("chart:data-label-series") == "true",
            Separator = all.Parts("chart-properties").Select(p => p.One("chart:label-separator")).FirstOrDefault(e => e is not null)?.Value is { Length: > 0 } between ? between : " ",
            Place = Get("chart:label-position") switch { "center" => LabelPlace.Center, "inside" => LabelPlace.InsideEnd, "near-origin" => LabelPlace.InsideBase, "outside" => LabelPlace.OutsideEnd, "top" => LabelPlace.Above, "bottom" => LabelPlace.Below, "left" => LabelPlace.Left, "right" => LabelPlace.Right, _ => LabelPlace.Best },
            Look = Letters(look, 10),
        };
        return new ChartSeries
        {
            Name = Cells(element.Get("chart:label-cell-address")).Select(c => c.Text).FirstOrDefault(),
            Values = [.. Cells(element.Get("chart:values-cell-range-address")).Select(c => c.Number)],
            Across = kind == ChartKind.Bubble && domains.Count > 1 ? domains[1] : domains.FirstOrDefault() ?? [],
            Sizes = kind == ChartKind.Bubble ? [.. Cells(element.Get("chart:values-cell-range-address")).Select(c => c.Number)] : [],
            Ink = ink2,
            Points = points,
            Marker = lines ? marker : null,
            Smooth = (Get("chart:interpolation") ?? "none") is not ("none" or "step-start" or "step-end"),
            Labels = labels.Any ? labels : null,
            Format = Format(look),
            Number = number,
            Pulled = (float)Math.Clamp((Odf.Number(Get("chart:pie-offset")) ?? 0) / 100, 0, 2),
        };
    }

    private static MarkerKind Named(string? name) => name switch
    {
        "circle" => MarkerKind.Circle,
        "square" => MarkerKind.Square,
        "diamond" => MarkerKind.Diamond,
        "plus" => MarkerKind.Plus,
        "x" or "asterisk" or "star" => MarkerKind.Cross,
        "horizontal-bar" or "vertical-bar" => MarkerKind.Dash,
        null => MarkerKind.Square,
        _ => MarkerKind.Triangle,
    };

    /// <param name="area">For something with an area; lines take their colour from the line itself.</param>
    private static ChartInk Ink(StyleChain look, bool area)
    {
        var fill = look.Graphic("draw:fill");
        var color = Odf.Color(look.Graphic("draw:fill-color"));
        var stroke = look.Graphic("draw:stroke");
        var strokeColor = Odf.Color(look.Graphic("svg:stroke-color"));
        var width = Odf.Length(look.Graphic("svg:stroke-width"));

        // Without a word about the kind of line it is a full one, once anything else about it is said.
        var line = stroke == "none" || (stroke is null && width is null && strokeColor is null) ? null : new ChartLine(strokeColor ?? SKColors.Black, Math.Max(0.5f, width ?? 0.75f), stroke == "dash" ? [3, 3] : null);
        return new ChartInk(fill == "none" || !area ? null : color, line, area && fill == "none", stroke == "none");
    }

    private Look Letters(StyleChain look, float usual)
    {
        string? Get(string name) => look.Get("text-properties", name);
        return new Look
        {
            Font = Get("fo:font-family") is { } family ? OdfStyles.Family(family) : _styles.Font(Get("style:font-name")) ?? FontBook.Default,
            Size = Math.Clamp(Odf.Length(Get("fo:font-size")) ?? usual, 1, 400),
            Color = Odf.Color(Get("fo:color")) ?? SKColors.Black,
            Bold = Get("fo:font-weight") == "bold",
            Italic = Get("fo:font-style") == "italic",
        };
    }

    private ChartText? Words(XElement? title, float size)
    {
        if (title is null)
        {
            return null;
        }

        var look = Letters(Look(title), size);
        var pieces = new List<Piece>();
        foreach (var p in title.All("text:p"))
        {
            if (pieces.Count > 0)
            {
                pieces.Add(new LinePiece(look));
            }

            foreach (var node in p.Nodes())
            {
                var text = node is XText plain ? plain.Value : (node as XElement)?.Value ?? string.Empty;
                var own = node is XElement span ? _styles.Chain("text", span.Get("text:style-name"), false).Then(Look(title)) : Look(title);
                if (text.Length > 0)
                {
                    pieces.Add(new TextPiece(text, Letters(own, size)));
                }
            }
        }

        return pieces.Count == 0 ? null : new ChartText(pieces);
    }

    private ChartAxis Axis(XElement? axis)
    {
        if (axis is null)
        {
            return new ChartAxis { Hidden = true };
        }

        var look = Look(axis);
        string? Get(string name) => look.Get("chart-properties", name);
        var grid = axis.All("chart:grid").FirstOrDefault(g => g.Get("chart:class") != "minor");
        var ink = Ink(look, false);
        return new ChartAxis
        {
            Hidden = Get("chart:display-label") == "false" && ink.NoLine,
            Labels = Get("chart:display-label") == "false" ? AxisLabels.None : AxisLabels.NextTo,
            Least = Odf.Number(Get("chart:minimum")),
            Most = Odf.Number(Get("chart:maximum")),
            Step = Odf.Number(Get("chart:interval-major")),
            Log = Get("chart:logarithmic") == "true" ? 10 : 0,
            Reversed = Get("chart:reverse-direction") == "true",
            Title = Words(axis.One("chart:title"), 9),
            Grid = grid is null ? null : Ink(Look(grid), false) is { NoLine: false } lines ? lines.Line ?? new ChartLine(new SKColor(0xB3, 0xB3, 0xB3)) : null,
            Line = ink.NoLine ? null : ink.Line ?? new ChartLine(new SKColor(0xB3, 0xB3, 0xB3)),
            Look = Letters(look, 10),
            Turn = Get("style:rotation-angle") is { } turn && Odf.Angle(turn.EndsWith("deg", StringComparison.Ordinal) ? turn : turn + "deg") is { } angle ? angle > 180 ? angle - 360 : angle : null,
            Format = Format(look) is var format && format != NumberCode.General ? format : null,
        };
    }

    private ChartLegend? Legend(XElement? legend)
    {
        if (legend is null)
        {
            return null;
        }

        var side = legend.Get("chart:legend-position");
        return new ChartLegend(side == "start" ? Side.Left : Side.Right, Letters(Look(legend), 10)) { Below = side == "bottom", Above = side == "top" };
    }

    /// <summary>The numbers of these are written as code, as in Excel. Only the common ones.</summary>
    private string Format(StyleChain look)
    {
        var name = look.Styles.Select(s => s.Get("style:data-style-name")).FirstOrDefault(n => n is not null);
        foreach (var (kind, end) in new[] { ("number-style", string.Empty), ("percentage-style", "%") })
        {
            if (_styles.Own(kind, name).One("number:number") is { } number && number.Get("number:decimal-places") is { } places)
            {
                var decimals = (int)Math.Clamp(Odf.Number(places) ?? 0, 0, 15);
                return (number.Get("number:grouping") == "true" ? "#,##0" : "0") + (decimals > 0 ? "." + new string('0', decimals) : string.Empty) + end;
            }
        }

        return NumberCode.General;
    }

    [GeneratedRegex(@"\$?([A-Z]{1,3})\$?([0-9]{1,7})$")]
    private static partial Regex CellName();

    /// <summary>The cells of "local-table.$B$2:.$B$34", with an empty one where the table ends early.</summary>
    private List<(double? Number, string Text)> Cells(string? address)
    {
        var cells = new List<(double?, string)>();
        foreach (var range in (address ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(100))
        {
            var ends = range.Split(':').Select(e => CellName().Match(e)).ToList();
            if (ends.Any(e => !e.Success))
            {
                continue;
            }

            var (left, top) = Place(ends[0]);
            var (right, bottom) = Place(ends[^1]);
            for (var row = top; row <= Math.Min(bottom, top + MostPoints) && cells.Count < MostPoints; row++)
            {
                for (var column = left; column <= Math.Min(right, left + MostColumns) && cells.Count < MostPoints; column++)
                {
                    cells.Add(row < _table.Count && column < _table[row].Count ? _table[row][column] : (null, string.Empty));
                }
            }
        }

        return cells;

        static (int Column, int Row) Place(Match cell) => (
            cell.Groups[1].Value.Aggregate(0, (sum, c) => (sum * 26) + c - 'A' + 1) - 1,
            int.Parse(cell.Groups[2].Value, CultureInfo.InvariantCulture) - 1);
    }
}
