using System.Xml.Linq;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Layout.Charts;
using ConvertUltimator.Core.Converters.Documents.Layout.Shapes;
using SkiaSharp;
using static ConvertUltimator.Core.Converters.Documents.Sheets.OdsStyles;

namespace ConvertUltimator.Core.Converters.Documents.Sheets;

/// <summary>Reads the charts of OpenDocument files, which are small documents of their own.</summary>
internal static class OdsChart
{
    private const int MostPoints = 100_000;

    private static readonly SKColor[] Colors =
    [
        new(0x00, 0x45, 0x86), new(0xFF, 0x42, 0x0E), new(0xFF, 0xD3, 0x20), new(0x57, 0x9D, 0x1C), new(0x7E, 0x00, 0x21), new(0x83, 0xCA, 0xFF),
        new(0x31, 0x40, 0x04), new(0xAE, 0xCF, 0x00), new(0x4B, 0x1F, 0x6F), new(0xFF, 0x95, 0x0E), new(0xC5, 0x00, 0x0B), new(0x00, 0x84, 0xD1),
    ];

    public static Chart? Read(XElement root, XElement? styleRoot, Workbook book)
    {
        var chart = root.Descendants().FirstOrDefault(e => e.Name.LocalName == "chart" && Get(e, "class") is not null);
        var area = Child(chart, "plot-area");
        if (chart is null || area is null)
        {
            return null;
        }

        var styles = new OdsStyles();
        styles.Add(styleRoot);
        styles.Add(root);
        var whole = new SKSize(Math.Max(1, Length(Get(chart, "width")) ?? 1), Math.Max(1, Length(Get(chart, "height")) ?? 1));
        var table = new Local(Child(chart, "table"));
        var usual = Kind(Get(chart, "class"));
        var plotLook = Look(area);
        var axes = area.Elements().Where(e => e.Name.LocalName == "axis").ToList();
        var categories = axes.Select(a => Child(a, "categories")).FirstOrDefault(c => c is not null);
        var sourceNames = Get(categories, "cell-range-address");
        var names = Cells(sourceNames)?.Select((v, i) => v is null ? string.Empty : Shown(v)).ToList() ?? table.Names;

        var plots = new List<(ChartKind Kind, bool Second, List<ChartSeries> Series)>();
        var number = 0;
        IReadOnlyList<double?>? across = null;
        foreach (var e in area.Elements().Where(e => e.Name.LocalName == "series").Take(1000))
        {
            var kind = Get(e, "class") is { } own ? Kind(own) : usual;
            var second = Get(e, "attached-axis") == "secondary-y";
            if (plots.Count == 0 || plots[^1].Kind != kind || plots[^1].Second != second)
            {
                plots.Add((kind, second, []));
            }

            var domain = Child(e, "domain");
            across = domain is null ? across : Numbers(Get(domain, "cell-range-address"), -1) ?? across;
            var look = Look(e);
            var values = Numbers(Get(e, "values-cell-range-address"), number) ?? table.Values(number);
            var ink = Ink(look, false);
            var points = new Dictionary<int, ChartInk>();
            var at = 0;
            foreach (var point in e.Elements().Where(p => p.Name.LocalName == "data-point"))
            {
                var times = Math.Clamp(Whole(Get(point, "repeated"), 1), 1, MostPoints);
                if (Get(point, "style-name") is not null)
                {
                    var changed = Ink(Look(point), false);
                    for (var i = 0; i < Math.Min(times, 1000); i++)
                    {
                        points[at + i] = changed;
                    }
                }

                at = Math.Min(at + times, MostPoints);
            }

            plots[^1].Series.Add(new ChartSeries
            {
                Name = Cells(Get(e, "label-cell-address"))?.Select(v => v is null ? null : Shown(v)).FirstOrDefault() ?? table.Title(number),
                Values = values,
                Across = kind is ChartKind.Scatter or ChartKind.Bubble ? across ?? [] : [],
                Sizes = kind == ChartKind.Bubble ? values : [],
                Ink = ink with { Fill = ink.Fill ?? Colors[number % Colors.Length], Line = kind is ChartKind.Line or ChartKind.Scatter ? ink.Line ?? (ink.NoLine ? null : new ChartLine(ink.Fill ?? Colors[number % Colors.Length], 2.25f)) : ink.Line },
                Points = points,
                Marker = Marker(look),
                Smooth = (look["chart/interpolation"] ?? plotLook["chart/interpolation"]) is { } line && line != "none",
                Labels = Labels(look),
                Format = look.Data is { } data ? styles.Code(data) : NumberCode.General,
                Number = number,
            });
            number++;
        }

        if (plots.Count == 0)
        {
            return null;
        }

        var lying = plotLook["chart/vertical"] == "true";
        var stack = plotLook["chart/percentage"] == "true" ? ChartStack.Full : plotLook["chart/stacked"] == "true" ? ChartStack.Stacked : ChartStack.None;
        var upLook = axes.FirstOrDefault(a => Get(a, "dimension") == "y") is { } y ? Look(y) : plotLook;
        var made = new Chart
        {
            Title = Text(Child(chart, "title")),
            Categories = names,
            Colors = Colors,
            From1904 = book.From1904,
            Back = Get(chart, "style-name") is null ? new ChartInk(SKColors.White) : Ink(Look(chart), true),
            Inside = Child(area, "wall") is { } wall ? Ink(Look(wall), false) : new ChartInk(),
            Plots = [.. plots.Select(p => new ChartPlot(lying && p.Kind == ChartKind.Column ? ChartKind.Bar : p.Kind, p.Series)
            {
                Stack = p.Kind is ChartKind.Column or ChartKind.Area or ChartKind.Line ? stack : ChartStack.None,
                Gap = (float)Math.Clamp((Real(upLook["chart/gap-width"]) ?? 100) / 100, 0, 5),
                Overlap = stack != ChartStack.None ? 1 : (float)Math.Clamp((Real(upLook["chart/overlap"]) ?? 0) / 100, -1, 1),
                Colorful = p.Kind is ChartKind.Pie or ChartKind.Doughnut,
                Second = p.Second,
                Filled = Get(chart, "class")?.EndsWith("filled-radar", StringComparison.Ordinal) == true,
            })],
            Across = Axis("x", null) ?? new ChartAxis { Hidden = true },
            Up = Axis("y", "primary-y") ?? new ChartAxis { Hidden = true },
            SecondUp = plots.Exists(p => p.Second) ? (Axis("y", "secondary-y") ?? new ChartAxis()) with { AtEnd = true } : null,
            Legend = Child(chart, "legend") is { } legend ? Legend(legend) : null,
        };
        return made;

        OdsLook Look(XElement e) => styles.Look("chart", Get(e, "style-name"));

        string Shown(object value) => value as string ?? NumberCode.Usual((double)value, book.Culture);

        IReadOnlyList<object?>? Cells(string? place) => place is not null && OpenFormula.Place(place) is { } formula ? ChartCells.Find(book, formula) : null;

        IReadOnlyList<double?>? Numbers(string? place, int column) => Cells(place)?.Select(v => v as double?).ToList() is { } found && (found.Exists(v => v is not null) || column < 0) ? found : null;

        ChartInk Ink(OdsLook look, bool usual)
        {
            var fill = ShapePainter.Plain(OdsDrawings.Fill(look, styles, false)) ?? (look["graphic/fill"] is null ? Color(look["graphic/fill-color"]) : null);
            var pen = look["graphic/stroke"] == "none" ? null : Color(look["graphic/stroke-color"]) is { } color ? new ChartLine(color, Math.Clamp(look.Points("graphic/stroke-width") ?? 0.75f, 0.5f, 50), look["graphic/stroke"] == "dash" ? [4, 3] : null) : look["graphic/stroke"] is not null && usual ? new ChartLine(SKColors.Black) : null;
            return new ChartInk(fill ?? (usual ? SKColors.White : null), pen, look["graphic/fill"] == "none", look["graphic/stroke"] == "none");
        }

        ChartMarker? Marker(OdsLook look)
        {
            var size = Math.Clamp(look.Points("chart/symbol-width") ?? 6, 2, 50);
            return (look["chart/symbol-type"] ?? plotLook["chart/symbol-type"]) switch
            {
                "named-symbol" => new ChartMarker(look["chart/symbol-name"] switch
                {
                    "circle" => MarkerKind.Circle,
                    "diamond" => MarkerKind.Diamond,
                    "x" or "asterisk" => MarkerKind.Cross,
                    "plus" => MarkerKind.Plus,
                    "horizontal-bar" => MarkerKind.Dash,
                    { } name when name.StartsWith("arrow", StringComparison.Ordinal) => MarkerKind.Triangle,
                    _ => MarkerKind.Square,
                }, size),
                "automatic" => null,
                _ => new ChartMarker(MarkerKind.None),
            };
        }

        ChartLabels? Labels(OdsLook look)
        {
            var kind = look["chart/data-label-number"];
            var labels = new ChartLabels
            {
                Value = kind is "value" or "value-and-percentage",
                Percent = kind is "percentage" or "value-and-percentage",
                Category = look["chart/data-label-text"] == "true",
                Series = look["chart/data-label-series"] == "true",
                Look = styles.Font(look, new Look { Size = 10 }),
                Place = look["chart/label-position"] switch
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
            return labels.Any ? labels : null;
        }

        ChartText? Text(XElement? title)
        {
            if (title is null)
            {
                return null;
            }

            var start = styles.Font(Look(title), new Look { Size = 13 });
            var pieces = new List<Piece>();
            foreach (var p in title.Elements().Where(p => p.Name.LocalName == "p").Take(50))
            {
                if (pieces.Count > 0)
                {
                    pieces.Add(new LinePiece(start));
                }

                foreach (var node in p.Nodes())
                {
                    if (node is XText text)
                    {
                        pieces.Add(new TextPiece(text.Value, start));
                    }
                    else if (node is XElement e)
                    {
                        pieces.Add(new TextPiece(e.Value, styles.Font(styles.Look("text", Get(e, "style-name")), start)));
                    }
                }
            }

            return pieces.Count == 0 ? null : new ChartText(pieces);
        }

        ChartAxis? Axis(string dimension, string? name)
        {
            var e = axes.Find(a => Get(a, "dimension") == dimension && (name is null || Get(a, "name") == name));
            if (e is null)
            {
                return null;
            }

            var look = Look(e);
            var grid = e.Elements().FirstOrDefault(g => g.Name.LocalName == "grid" && Get(g, "class") != "minor");
            var pen = Ink(look, false);
            return new ChartAxis
            {
                Hidden = look["chart/visible"] == "false" || (look["chart/display-label"] == "false" && pen.NoLine),
                Least = Real(look["chart/minimum"]),
                Most = Real(look["chart/maximum"]),
                Step = Real(look["chart/interval-major"]),
                Log = look["chart/logarithmic"] == "true" ? 10 : 0,
                Reversed = look["chart/reverse-direction"] == "true",
                Title = Text(Child(e, "title")),
                Format = look.Data is { } data ? styles.Code(data) : null,
                Grid = grid is null ? null : Ink(Look(grid), false).Line ?? new ChartLine(new SKColor(0xB3, 0xB3, 0xB3)),
                Line = pen.NoLine ? null : pen.Line ?? new ChartLine(new SKColor(0xB3, 0xB3, 0xB3)),
                Labels = look["chart/display-label"] == "false" ? AxisLabels.None : look["chart/axis-label-position"] switch { "outside-start" => AxisLabels.Low, "outside-end" => AxisLabels.High, _ => AxisLabels.NextTo },
                Look = styles.Font(look, new Look { Size = 10 }),
                Turn = Real(look["chart/rotation-angle"]?.Replace("deg", string.Empty, StringComparison.Ordinal)) is { } turn ? (float)(turn > 180 ? turn - 360 : turn) : null,
                AtEnd = look["chart/axis-position"] == "end",
                CrossAt = Real(look["chart/axis-position"]),
            };
        }

        ChartLegend Legend(XElement e)
        {
            var place = Get(e, "legend-position");
            return new ChartLegend(place is "start" ? Side.Left : Side.Right, styles.Font(Look(e), new Look { Size = 10 })) { Below = place == "bottom", Above = place == "top" };
        }
    }

    private static ChartKind Kind(string? name) => name?[(name.IndexOf(':') + 1)..] switch
    {
        "line" => ChartKind.Line,
        "area" => ChartKind.Area,
        "circle" => ChartKind.Pie,
        "ring" => ChartKind.Doughnut,
        "scatter" => ChartKind.Scatter,
        "bubble" => ChartKind.Bubble,
        "radar" or "filled-radar" => ChartKind.Radar,
        _ => ChartKind.Column,
    };

    /// <summary>The copy of the numbers that a chart keeps for itself. The first column has the names.</summary>
    private sealed class Local
    {
        private readonly List<List<XElement>> _rows = [];
        private readonly List<XElement> _head = [];

        public Local(XElement? table)
        {
            foreach (var row in table?.Descendants().Where(e => e.Name.LocalName == "table-row").Take(MostPoints) ?? [])
            {
                var cells = row.Elements().Where(c => c.Name.LocalName == "table-cell").Take(1000).ToList();
                if (row.Parent?.Name.LocalName == "table-header-rows")
                {
                    _head = cells;
                }
                else
                {
                    _rows.Add(cells);
                }
            }
        }

        public List<string> Names => [.. _rows.Select(r => Words(r.ElementAtOrDefault(0)))];

        public string? Title(int number) => Words(_head.ElementAtOrDefault(number + 1)) is { Length: > 0 } name ? name : null;

        public List<double?> Values(int number) => [.. _rows.Select(r => Real(Get(r.ElementAtOrDefault(number + 1), "value")))];

        private static string Words(XElement? cell) => string.Join(' ', cell?.Elements().Where(p => p.Name.LocalName == "p").Select(p => p.Value) ?? []);
    }
}
