using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Layout.Charts;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Words;

/// <summary>Reads the charts of OpenDocument files. The numbers are the ones the chart keeps in a table of its own.</summary>
internal sealed partial class OdfChart
{
    private const int MostRows = 20_000;
    private const int MostColumns = 1000;
    private const int MostCells = 200_000;

    private readonly Dictionary<string, XElement> _styles = [];
    private readonly Dictionary<string, string> _formats = [];
    private readonly List<List<(string Text, double? Number)>> _rows = [];
    private readonly Look _usual;

    private OdfChart(XElement document, XElement chart)
    {
        foreach (var style in document.Child("automatic-styles")?.Elements() ?? [])
        {
            if (style.Attr("name") is { } name)
            {
                if (style.Name.LocalName == "style")
                {
                    _styles[name] = style;
                }
                else if (style.Name.LocalName is "number-style" or "percentage-style")
                {
                    _formats[name] = Format(style);
                }
            }
        }

        var cells = 0;
        foreach (var row in chart.Child("table")?.Descendants().Where(e => e.Name.LocalName == "table-row").Take(MostRows) ?? [])
        {
            var values = new List<(string, double?)>();
            foreach (var cell in row.Elements().Where(e => e.Name.LocalName is "table-cell" or "covered-table-cell"))
            {
                double? number = double.TryParse(cell.Attr("value"), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && double.IsFinite(n) ? n : null;
                for (var i = Math.Clamp(WordXml.Whole(cell.Attr("number-columns-repeated"), 1), 1, MostColumns); i > 0 && values.Count < MostColumns && cells < MostCells; i--, cells++)
                {
                    values.Add((string.Join(' ', cell.Children("p").Select(p => p.Value)), number));
                }
            }

            _rows.Add(values);
        }

        _usual = LookOf(chart, new Look { Font = "Liberation Sans", Size = 10 });
    }

    /// <returns>Null when there is nothing in it this app can draw.</returns>
    public static Chart? Read(XElement document) =>
        document.Descendants().FirstOrDefault(e => e.Name.LocalName == "chart" && e.Attr("class") is not null) is { } chart ? new OdfChart(document, chart).Make(chart) : null;

    /// <summary>What a chart says, for formats and people that can't see it.</summary>
    public static string Words(Chart chart)
    {
        var parts = new List<string>();
        if (chart.Title is { } title)
        {
            parts.Add(string.Concat(title.Pieces.OfType<TextPiece>().Select(t => t.Text)));
        }

        foreach (var series in chart.Plots.SelectMany(p => p.Series).Take(12))
        {
            var values = series.Values.Take(12).Select((v, i) => (chart.Categories.ElementAtOrDefault(i) is { Length: > 0 } name ? name + " " : string.Empty) + (v?.ToString("0.##", CultureInfo.InvariantCulture) ?? "-"));
            parts.Add((series.Name is { Length: > 0 } called ? called + ": " : string.Empty) + string.Join(", ", values));
        }

        return string.Join("; ", parts.Where(p => p.Length > 0));
    }

    private Chart? Make(XElement chart)
    {
        var area = chart.Child("plot-area");
        var axes = area.Children("axis").ToList();
        XElement? Axis(string name) => axes.FirstOrDefault(a => a.Attr("name") == name) ?? (name.StartsWith("primary", StringComparison.Ordinal) ? axes.FirstOrDefault(a => a.Attr("dimension") == name[^1..]) : null);
        var (across, up, second) = (Axis("primary-x"), Axis("primary-y"), Axis("secondary-y"));
        string? Set(string name) => Chart_(area, name) ?? Chart_(up, name) ?? Chart_(chart, name);

        var plots = new List<ChartPlot>();
        var domain = (IReadOnlyList<double?>)[];
        var number = 0;
        foreach (var e in area.Children("series").Take(500))
        {
            if (Kind(e.Attr("class") ?? chart.Attr("class"), Set("vertical") == "true") is not { } kind)
            {
                continue;
            }

            var domains = e.Children("domain").Select(d => Numbers(d.Attr("cell-range-address"), 0)).ToList();
            var values = Numbers(e.Attr("values-cell-range-address"), number + 1);
            var series = new ChartSeries
            {
                Name = Cells(e.Attr("label-cell-address"), number + 1, true).Select(c => c.Text).FirstOrDefault(),
                Values = kind == ChartKind.Bubble && domains.Count > 0 ? domains[0] : values,
                Sizes = kind == ChartKind.Bubble ? values : [],
                Ink = Ink(e, kind),
                Points = Points(e, kind),
                Marker = Marker(e),
                Smooth = Set("interpolation") is "cubic-spline" or "b-spline",
                Labels = Labels(e),
                Number = number,
                Pulled = Math.Clamp(WordXml.Whole(Chart_(e, "pie-offset")), 0, 100) / 100f,
            };
            number++;
            if (kind is ChartKind.Scatter or ChartKind.Bubble)
            {
                // Series without numbers of their own share those of the first.
                var own = domains.Count > (kind == ChartKind.Bubble ? 1 : 0) ? domains[^1] : domain;
                domain = domain.Count == 0 ? own : domain;
                series = series with { Across = own };
            }

            var onSecond = e.Attr("attached-axis") == "secondary-y" && second is not null;
            if (plots.Count > 0 && plots[^1].Kind == kind && plots[^1].Second == onSecond)
            {
                plots[^1] = plots[^1] with { Series = [.. plots[^1].Series, series] };
                continue;
            }

            var axis = onSecond ? second : up;
            plots.Add(new ChartPlot(kind, [series])
            {
                Stack = Set("percentage") == "true" ? ChartStack.Full : Set("stacked") == "true" ? ChartStack.Stacked : ChartStack.None,
                Gap = Math.Clamp(WordXml.Whole(Chart_(axis, "gap-width"), 100), 0, 500) / 100f,
                Overlap = Math.Clamp(WordXml.Whole(Chart_(axis, "overlap")), -100, 100) / 100f,
                Colorful = kind is ChartKind.Pie or ChartKind.Doughnut,
                Markers = kind is ChartKind.Line or ChartKind.Scatter or ChartKind.Radar && Set("symbol-type") is not (null or "none"),
                Joined = kind != ChartKind.Scatter || Set("lines") == "true" || Drawing(e, "stroke") is not (null or "none"),
                Start = (((90 - WordXml.Whole(Set("angle-offset"), 90)) % 360) + 360) % 360,
                Filled = (e.Attr("class") ?? chart.Attr("class"))?.EndsWith("filled-radar", StringComparison.Ordinal) == true,
                Second = onSecond,
            });
        }

        if (plots.Count == 0)
        {
            return null;
        }

        var back = Ink(chart, ChartKind.Column);
        return new Chart
        {
            Title = Title(chart),
            Plots = plots,
            Categories = [.. Cells(across.Child("categories").Attr("cell-range-address"), 0, false).Select(c => c.Text)],
            Across = AxisOf(across),
            Up = AxisOf(up),
            SecondUp = second is null ? null : AxisOf(second) with { AtEnd = true },
            Legend = Legend(chart.Child("legend")),
            Back = back.Fill is null && !back.Empty ? back with { Fill = SKColors.White } : back,
            Inside = area.Child("wall") is { } wall ? Ink(wall, ChartKind.Column) : new ChartInk(),

            // The colours LibreOffice gives to series that have none.
            Colors = [new(0x00, 0x45, 0x86), new(0xFF, 0x42, 0x0E), new(0xFF, 0xD3, 0x20), new(0x57, 0x9D, 0x1C), new(0x7E, 0x00, 0x21), new(0x83, 0xCA, 0xFF)],
            Look = _usual,
            GapsAreZero = Set("treat-empty-cells") == "use-zero",
            GapsAreJoined = Set("treat-empty-cells") == "ignore",
        };
    }

    private static ChartKind? Kind(string? name, bool lying) => name?[(name.IndexOf(':') + 1)..] switch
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

    // Numbers.

    [GeneratedRegex(@"\$?([A-Z]{1,3})\$?([0-9]{1,7})(?![A-Za-z0-9])", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex CellName();

    private IReadOnlyList<double?> Numbers(string? range, int column) => [.. Cells(range, column, false).Select(c => c.Number)];

    /// <param name="column">Where it is when the range means a sheet of another file: the table has the series side by side.</param>
    private List<(string Text, double? Number)> Cells(string? range, int column, bool heading)
    {
        if (range is null)
        {
            return [];
        }

        if (!range.StartsWith("local-table", StringComparison.Ordinal) || CellName().Matches(range["local-table".Length..]) is not { Count: > 0 } names)
        {
            return heading ? [At(0, column)] : [.. Enumerable.Range(1, Math.Max(0, _rows.Count - 1)).Select(r => At(r, column))];
        }

        var (c1, r1) = Place(names[0]);
        var (c2, r2) = Place(names[names.Count - 1]);
        var found = new List<(string, double?)>();
        for (var r = r1; r <= Math.Min(r2, _rows.Count - 1); r++)
        {
            for (var c = c1; c <= Math.Min(c2, MostColumns); c++)
            {
                found.Add(At(r, c));
            }
        }

        return found;

        static (int Column, int Row) Place(Match name) => (name.Groups[1].Value.Aggregate(0, (sum, letter) => (sum * 26) + letter - 'A' + 1) - 1, int.Parse(name.Groups[2].ValueSpan, CultureInfo.InvariantCulture) - 1);
    }

    private (string Text, double? Number) At(int row, int column) => row >= 0 && row < _rows.Count && column < _rows[row].Count ? _rows[row][column] : (string.Empty, null);

    private static string Format(XElement style)
    {
        var number = style.Child("number");
        var places = Math.Clamp(WordXml.Whole(number.Attr("decimal-places")), 0, 10);
        var code = (number.Attr("grouping") == "true" ? "#,##0" : "0") + (places > 0 ? "." + new string('0', places) : string.Empty);
        return style.Name.LocalName == "percentage-style" ? code + "%" : number.Attr("decimal-places") is null && number.Attr("grouping") != "true" ? NumberCode.General : code;
    }

    // Looks.

    private XElement? Style(XElement? e, string group) => e.Attr("style-name") is { } name ? _styles.GetValueOrDefault(name).Child(group) : null;

    private string? Chart_(XElement? e, string name) => Style(e, "chart-properties").Attr(name);

    private string? Drawing(XElement? e, string name) => Style(e, "graphic-properties").Attr(name);

    private Look LookOf(XElement? e, Look look)
    {
        var text = Style(e, "text-properties");
        return text is null ? look : look with
        {
            Font = (text.Attr("font-family") ?? text.Attr("font-name"))?.Trim('\'') is { Length: > 0 } font ? font : look.Font,
            Size = Math.Clamp(OdtLook.Points(text.Attr("font-size")) ?? look.Size, 1, 200),
            Bold = text.Attr("font-weight") is { } weight ? weight == "bold" : look.Bold,
            Italic = text.Attr("font-style") is { } slant ? slant == "italic" : look.Italic,
            Color = OdtLook.Color(text.Attr("color")) ?? look.Color,
        };
    }

    private ChartInk Ink(XElement e, ChartKind kind)
    {
        var fill = Drawing(e, "fill");
        var part = OdtLook.Percent(Drawing(e, "opacity")) ?? 1;
        var color = OdtLook.Color(Drawing(e, "fill-color"));
        var stroke = Drawing(e, "stroke");
        var pen = OdtLook.Color(Drawing(e, "stroke-color"));
        var line = pen is { } ink && stroke is not "none" ? new ChartLine(ink, Math.Clamp(OdtLook.Points(Drawing(e, "stroke-width")) ?? 0.75f, 0.25f, 40), stroke == "dash" ? [4, 3] : null) : null;
        var isLine = kind is ChartKind.Line or ChartKind.Scatter or ChartKind.Radar;
        return new ChartInk(fill == "none" ? null : color?.WithAlpha((byte)(Math.Clamp(part, 0, 1) * 255)), line, fill == "none", stroke == "none" || (line is null && !isLine));
    }

    private Dictionary<int, ChartInk> Points(XElement series, ChartKind kind)
    {
        var points = new Dictionary<int, ChartInk>();
        var at = 0;
        foreach (var point in series.Children("data-point").Take(MostRows))
        {
            var count = Math.Clamp(WordXml.Whole(point.Attr("repeated"), 1), 1, MostRows);
            if (Style(point, "graphic-properties") is not null)
            {
                var ink = Ink(point, kind);
                for (var i = 0; i < count && at + i < MostRows; i++)
                {
                    points[at + i] = ink;
                }
            }

            at = Math.Min(MostRows, at + count);
        }

        return points;
    }

    private ChartMarker? Marker(XElement e)
    {
        if (Chart_(e, "symbol-type") is not { } type)
        {
            return null;
        }

        var kind = type == "none" ? MarkerKind.None : Chart_(e, "symbol-name") switch
        {
            "diamond" => MarkerKind.Diamond,
            "circle" => MarkerKind.Circle,
            "x" or "asterisk" or "star" => MarkerKind.Cross,
            "plus" => MarkerKind.Plus,
            "horizontal-bar" => MarkerKind.Dash,
            { } arrow when arrow.StartsWith("arrow", StringComparison.Ordinal) => MarkerKind.Triangle,
            _ => MarkerKind.Square,
        };
        return new ChartMarker(kind, Math.Clamp(OdtLook.Points(Chart_(e, "symbol-width")) ?? 7, 2, 72));
    }

    private ChartLabels? Labels(XElement e)
    {
        var number = Chart_(e, "data-label-number");
        var words = Chart_(e, "data-label-text") == "true";
        return number is null or "none" && !words ? null : new ChartLabels
        {
            Value = number is "value" or "value-and-percentage",
            Percent = number is "percentage" or "value-and-percentage",
            Category = words,
            Series = Chart_(e, "data-label-series") == "true",
            Look = LookOf(e, _usual),
            Place = Chart_(e, "label-position") switch
            {
                "center" => LabelPlace.Center,
                "inside" => LabelPlace.InsideEnd,
                "near-origin" => LabelPlace.InsideBase,
                "outside" => LabelPlace.OutsideEnd,
                "top" => LabelPlace.Above,
                "bottom" => LabelPlace.Below,
                "left" => LabelPlace.Left,
                "right" => LabelPlace.Right,
                _ => LabelPlace.Best,
            },
        };
    }

    private ChartText? Title(XElement parent)
    {
        var pieces = new List<Piece>();
        foreach (var title in parent.Elements().Where(e => e.Name.LocalName is "title" or "subtitle"))
        {
            var look = LookOf(title, _usual);
            foreach (var paragraph in title.Children("p"))
            {
                if (pieces.Count > 0)
                {
                    pieces.Add(new LinePiece(look));
                }

                foreach (var node in paragraph.Nodes())
                {
                    var text = node switch { XText plain => plain.Value, XElement span => span.Value, _ => string.Empty };
                    if (text.Length > 0)
                    {
                        pieces.Add(new TextPiece(text, node is XElement styled ? LookOf(styled, look) : look));
                    }
                }
            }
        }

        return pieces.OfType<TextPiece>().Any() ? new ChartText(pieces) : null;
    }

    private ChartLegend? Legend(XElement? legend)
    {
        if (legend is null)
        {
            return null;
        }

        var place = legend.Attr("legend-position") ?? "end";
        return new ChartLegend(place.EndsWith("start", StringComparison.Ordinal) ? Side.Left : Side.Right, LookOf(legend, _usual)) { Below = place == "bottom", Above = place == "top" };
    }

    private ChartAxis AxisOf(XElement? axis)
    {
        if (axis is null)
        {
            return new ChartAxis { Hidden = true };
        }

        double? Value(string name) => double.TryParse(Chart_(axis, name), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && double.IsFinite(n) ? n : null;
        var grid = axis.Children("grid").FirstOrDefault(g => g.Attr("class") is null or "major");
        var hidden = Chart_(axis, "visible") == "false";
        return new ChartAxis
        {
            Hidden = hidden && Chart_(axis, "display-label") != "true",
            Least = Value("minimum"),
            Most = Value("maximum"),
            Step = Value("interval-major") is > 0 and var step ? step : null,
            Log = Chart_(axis, "logarithmic") == "true" ? 10 : 0,
            Reversed = Chart_(axis, "reverse-direction") == "true",
            Title = Title(axis),
            Format = axis.Attr("style-name") is { } name && _styles.GetValueOrDefault(name).Attr("data-style-name") is { } format ? _formats.GetValueOrDefault(format) : null,
            Grid = grid is null ? null : Ink(grid, ChartKind.Line).Line ?? new ChartLine(new SKColor(0xB3, 0xB3, 0xB3)),
            Line = Drawing(axis, "stroke") == "none" || hidden ? null : Ink(axis, ChartKind.Line).Line ?? new ChartLine(new SKColor(0xB3, 0xB3, 0xB3)),
            Ticks = Chart_(axis, "tick-marks-major-outer") != "false" || Chart_(axis, "tick-marks-major-inner") == "true",
            Labels = Chart_(axis, "display-label") == "false" ? AxisLabels.None : AxisLabels.NextTo,
            Look = LookOf(axis, _usual),
            Turn = Chart_(axis, "rotation-angle") is { } turn ? (float)Math.IEEERemainder(WordXml.Whole(turn), 360) : null,
        };
    }
}
