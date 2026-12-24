using System.Globalization;
using System.Xml.Linq;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Layout.Charts;

/// <summary>Reads the chart parts of Word, Excel and PowerPoint files, which are all written the same way. The numbers are the ones the file keeps with the chart.</summary>
internal static class ChartReader
{
    private const int MostPoints = 100_000;
    private const int MostSeries = 1000;

    private static readonly SKColor Gray = new(0x86, 0x86, 0x86);

    /// <param name="space">The root of the part, c:chartSpace.</param>
    /// <param name="cells">Finds the numbers or words behind a formula such as Sheet1!$B$2:$B$9 when the file didn't keep them.</param>
    /// <returns>Null when there is nothing in it this app can draw.</returns>
    public static Chart? Read(XElement space, ThemeColors theme, Func<string, IReadOnlyList<object?>?>? cells = null)
    {
        var root = Child(space, "chart");
        var area = Child(root, "plotArea");
        if (area is null)
        {
            return null;
        }

        var usual = Words(Child(space, "txPr"), new Look { Font = theme.Body ?? FontBook.Default, Size = 10, Color = theme["tx1"] ?? SKColors.Black }, theme);
        var axes = area.Elements().Where(e => e.Name.LocalName is "catAx" or "valAx" or "dateAx" or "serAx").Where(a => Text(a, "axId") is not null).GroupBy(a => Text(a, "axId")!).ToDictionary(g => g.Key, g => g.First());
        var plots = new List<ChartPlot>();
        XElement? across = null, up = null, secondUp = null;
        List<string> categories = [];
        List<IReadOnlyList<(int, string)>> groups = [];
        var dates = false;
        foreach (var e in area.Elements())
        {
            if (Kind(e) is not { } kind)
            {
                continue;
            }

            var own = e.Elements().Where(a => a.Name.LocalName == "axId").Select(a => axes.GetValueOrDefault((string?)a.Attribute("val") ?? string.Empty)).OfType<XElement>().ToList();
            var cross = own.FirstOrDefault(a => a.Name.LocalName is "catAx" or "dateAx") ?? own.FirstOrDefault(a => Text(a, "axPos") is "b" or "t") ?? own.FirstOrDefault();
            var upright = own.FirstOrDefault(a => a != cross && a.Name.LocalName == "valAx");
            var second = up is not null && upright is not null && upright != up;
            across ??= cross;
            up ??= upright;
            secondUp ??= second ? upright : null;
            var series = e.Elements().Where(s => s.Name.LocalName == "ser").Take(MostSeries).Select((s, i) => Series(s, i, kind, theme, usual, cells)).ToList();
            if (series.Count == 0)
            {
                continue;
            }

            if (kind is not (ChartKind.Scatter or ChartKind.Bubble))
            {
                foreach (var one in e.Elements().Where(s => s.Name.LocalName == "ser"))
                {
                    var (names, levels, numbers) = Categories(Child(one, "cat"), cells, Child(cross, "numFmt"));
                    if (names.Count > categories.Count)
                    {
                        (categories, groups, dates) = (names, levels, numbers);
                    }
                }
            }

            var style = Text(e, "scatterStyle");
            plots.Add(new ChartPlot(kind, series)
            {
                Stack = Text(e, "grouping") switch { "stacked" => ChartStack.Stacked, "percentStacked" => ChartStack.Full, _ => ChartStack.None },
                Gap = (float)Math.Clamp(Number(e, "gapWidth") ?? 150, 0, 500) / 100,
                Overlap = (float)Math.Clamp(Number(e, "overlap") ?? 0, -100, 100) / 100,
                Colorful = On(e, "varyColors") ?? kind is ChartKind.Pie or ChartKind.Doughnut,
                Markers = kind == ChartKind.Scatter || (kind == ChartKind.Line && On(e, "marker") == true) || (kind == ChartKind.Radar && Text(e, "radarStyle") == "marker"),
                Joined = kind != ChartKind.Scatter || style is not ("none" or "marker"),
                Hole = (float)Math.Clamp(Number(e, "holeSize") ?? 50, 1, 90) / 100,
                Start = (float)(Number(e, "firstSliceAng") ?? 0),
                Filled = Text(e, "radarStyle") == "filled",
                Second = second,
                Labels = Labels(Child(e, "dLbls"), theme, usual),
                HighLow = Child(e, "hiLowLines") is { } line ? Ink(line, theme).Line ?? new ChartLine(usual.Color) : null,
                BubbleScale = (float)Math.Clamp(Number(e, "bubbleScale") ?? 100, 1, 300) / 100,
            });
        }

        if (plots.Count == 0)
        {
            return null;
        }

        var gone = On(root, "autoTitleDeleted") == true;
        var title = Child(root, "title") is { } head ? Title(head, plots.Count == 1 && plots[0].Series.Count == 1 ? plots[0].Series[0].Name : "Chart Title", theme, usual, Child(space, "txPr")?.Descendants().Any(d => d.Attribute("sz") is not null) == true ? usual.Size * 1.2f : 18, cells)
            : !gone && plots.Count == 1 && plots[0].Series is [{ Name: { } only }] && Child(root, "autoTitleDeleted") is null ? new ChartText([new TextPiece(only, usual with { Size = usual.Size * 1.8f, Bold = true })]) : null;
        var back = Ink(space, theme);
        var layout = Child(area, "layout");
        return new Chart
        {
            Title = title,
            Plots = plots,
            Categories = categories,
            Groups = groups,
            Across = Axis(across, theme, usual, cells, null) with { Format = dates ? null : (string?)Child(across, "numFmt")?.Attribute("formatCode") },
            Up = Axis(up, theme, usual, cells, across),
            SecondUp = secondUp is null ? null : Axis(secondUp, theme, usual, cells, null),
            Legend = Child(root, "legend") is { } legend ? Legend(legend, theme, usual) : null,
            Back = back.Fill is null && !back.Empty ? back with { Fill = theme["bg1"] ?? SKColors.White } : back,
            Inside = Ink(area, theme),
            Place = Place(layout),
            PlaceHasLabels = Text(Child(layout, "manualLayout"), "layoutTarget") != "inner",
            Colors = [.. Enumerable.Range(1, 6).Select(i => theme["accent" + (char)('0' + i)] ?? Chart.UsualColors[i - 1])],
            Look = usual,
            GapsAreZero = Text(root, "dispBlanksAs") == "zero",
            GapsAreJoined = Text(root, "dispBlanksAs") == "span",
            From1904 = On(space, "date1904") == true,
        };
    }

    private static ChartKind? Kind(XElement e) => e.Name.LocalName switch
    {
        "barChart" or "bar3DChart" => Text(e, "barDir") == "bar" ? ChartKind.Bar : ChartKind.Column,
        "lineChart" or "line3DChart" or "stockChart" => ChartKind.Line,
        "areaChart" or "area3DChart" => ChartKind.Area,
        "pieChart" or "pie3DChart" or "ofPieChart" => ChartKind.Pie,
        "doughnutChart" => ChartKind.Doughnut,
        "scatterChart" => ChartKind.Scatter,
        "bubbleChart" => ChartKind.Bubble,
        "radarChart" => ChartKind.Radar,
        _ => null,
    };

    private static ChartSeries Series(XElement e, int place, ChartKind kind, ThemeColors theme, Look usual, Func<string, IReadOnlyList<object?>?>? cells)
    {
        var values = Child(e, kind is ChartKind.Scatter or ChartKind.Bubble ? "yVal" : "val");
        var points = new Dictionary<int, ChartInk>();
        foreach (var point in e.Elements().Where(p => p.Name.LocalName == "dPt").Take(MostPoints))
        {
            points[(int)(Number(point, "idx") ?? 0)] = Ink(point, theme);
        }

        ChartMarker? marker = null;
        if (Child(e, "marker") is { } mark)
        {
            marker = new ChartMarker(Text(mark, "symbol") switch
            {
                "none" => MarkerKind.None,
                "square" => MarkerKind.Square,
                "diamond" => MarkerKind.Diamond,
                "triangle" => MarkerKind.Triangle,
                "x" or "star" => MarkerKind.Cross,
                "plus" => MarkerKind.Plus,
                "dash" or "dot" => MarkerKind.Dash,
                null => Auto(place),
                _ => MarkerKind.Circle,
            }, (float)Math.Clamp(Number(mark, "size") ?? 5, 2, 72), Ink(mark, theme));
        }

        return new ChartSeries
        {
            Name = Child(e, "tx") is { } name ? Child(name, "v")?.Value ?? string.Join(' ', Strings(name, cells).OfType<string>()) : null,
            Values = Numbers(values, cells),
            Across = Numbers(Child(e, "xVal"), cells),
            Sizes = Numbers(Child(e, "bubbleSize"), cells),
            Ink = Ink(e, theme),
            Points = points,
            Marker = marker,
            Smooth = Child(e, "smooth") is not null && On(e, "smooth") == true,
            Labels = Labels(Child(e, "dLbls"), theme, usual),
            Format = values?.Descendants().FirstOrDefault(d => d.Name.LocalName == "formatCode")?.Value ?? NumberCode.General,
            Number = (int)Math.Clamp(Number(e, "idx") ?? place, 0, 10_000),
            Pulled = (float)Math.Clamp(Number(e, "explosion") ?? 0, 0, 100) / 100,
        };
    }

    public static MarkerKind Auto(int place) => (place % 5) switch { 0 => MarkerKind.Diamond, 1 => MarkerKind.Square, 2 => MarkerKind.Triangle, 3 => MarkerKind.Cross, _ => MarkerKind.Circle };

    private static (List<string> Names, List<IReadOnlyList<(int, string)>> Groups, bool Dates) Categories(XElement? holder, Func<string, IReadOnlyList<object?>?>? cells, XElement? format)
    {
        var groups = new List<IReadOnlyList<(int, string)>>();
        if (holder is null)
        {
            return ([], groups, false);
        }

        if (holder.Descendants().FirstOrDefault(d => d.Name.LocalName == "multiLvlStrCache") is { } many)
        {
            var count = Count(many);
            var levels = many.Elements().Where(l => l.Name.LocalName == "lvl").ToList();
            foreach (var level in levels.Skip(1))
            {
                groups.Add([.. level.Elements().Where(p => p.Name.LocalName == "pt").Select(p => ((int)Math.Clamp(Real(p, "idx") ?? 0, 0, MostPoints), Child(p, "v")?.Value ?? string.Empty)).OrderBy(p => p.Item1)]);
            }

            return ([.. Points(levels.FirstOrDefault(), count).Select(p => p ?? string.Empty)], groups, false);
        }

        // Numbers, such as dates, with the format of the axis or their own.
        if (holder.Descendants().FirstOrDefault(d => d.Name.LocalName is "numCache" or "numLit") is { } numbers)
        {
            var code = (string?)format?.Attribute("formatCode");
            code = code is null || (string?)format?.Attribute("sourceLinked") is "1" or "true" ? Child(numbers, "formatCode")?.Value ?? code : code;
            var shown = NumberCode.Get(code ?? NumberCode.General);
            return ([.. Points(numbers, Count(numbers)).Select(p => double.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? shown.Show(n, false, CultureInfo.CurrentCulture).Text : p ?? string.Empty)], groups, shown.IsDate);
        }

        return ([.. Strings(holder, cells).Select(s => s switch { string text => text, double n => NumberCode.Get((string?)format?.Attribute("formatCode") ?? NumberCode.General).Show(n, false, CultureInfo.CurrentCulture).Text, _ => string.Empty })], groups, false);
    }

    private static int Count(XElement cache) => (int)Math.Clamp(Number(cache, "ptCount") ?? cache.Descendants().Count(p => p.Name.LocalName == "pt"), 0, MostPoints);

    private static string?[] Points(XElement? cache, int count)
    {
        var all = new string?[count];
        foreach (var point in cache?.Elements().Where(p => p.Name.LocalName == "pt") ?? [])
        {
            if (Real(point, "idx") is { } at and >= 0 && at < count)
            {
                all[(int)at] = Child(point, "v")?.Value;
            }
        }

        return all;
    }

    private static IReadOnlyList<object?> Strings(XElement holder, Func<string, IReadOnlyList<object?>?>? cells)
    {
        if (holder.Descendants().FirstOrDefault(d => d.Name.LocalName is "strCache" or "strLit" or "numCache" or "numLit") is { } cache)
        {
            return Points(cache, Count(cache));
        }

        return holder.Descendants().FirstOrDefault(d => d.Name.LocalName == "f")?.Value is { } formula ? cells?.Invoke(formula) ?? [] : [];
    }

    private static IReadOnlyList<double?> Numbers(XElement? holder, Func<string, IReadOnlyList<object?>?>? cells)
    {
        if (holder is null)
        {
            return [];
        }

        if (holder.Descendants().FirstOrDefault(d => d.Name.LocalName is "numCache" or "numLit") is { } cache)
        {
            return [.. Points(cache, Count(cache)).Select(p => double.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && double.IsFinite(n) ? n : (double?)null)];
        }

        // Words where numbers should be count 1, 2, 3.
        if (holder.Descendants().Any(d => d.Name.LocalName is "strCache" or "strLit"))
        {
            return [];
        }

        return holder.Descendants().FirstOrDefault(d => d.Name.LocalName == "f")?.Value is { } formula && cells?.Invoke(formula) is { } found ? [.. found.Take(MostPoints).Select(v => v as double?)] : [];
    }

    private static ChartLabels? Labels(XElement? e, ThemeColors theme, Look usual)
    {
        if (e is null)
        {
            return null;
        }

        var points = new Dictionary<int, ChartLabels?>();
        foreach (var one in e.Elements().Where(p => p.Name.LocalName == "dLbl").Take(MostPoints))
        {
            points[(int)(Number(one, "idx") ?? 0)] = On(one, "delete") == true ? null : Labels(one, theme, usual);
        }

        var typed = Child(Child(e, "tx"), "rich");
        return On(e, "delete") == true ? new ChartLabels { Points = points } : new ChartLabels
        {
            Value = On(e, "showVal") == true,
            Category = On(e, "showCatName") == true,
            Series = On(e, "showSerName") == true,
            Percent = On(e, "showPercent") == true,
            Separator = Child(e, "separator")?.Value ?? ", ",
            Format = On2(Child(e, "numFmt"), "sourceLinked") == true ? null : (string?)Child(e, "numFmt")?.Attribute("formatCode"),
            Look = Words(Child(e, "txPr"), usual, theme),
            Place = Text(e, "dLblPos") switch
            {
                "ctr" => LabelPlace.Center,
                "inEnd" => LabelPlace.InsideEnd,
                "inBase" => LabelPlace.InsideBase,
                "outEnd" => LabelPlace.OutsideEnd,
                "t" => LabelPlace.Above,
                "b" => LabelPlace.Below,
                "l" => LabelPlace.Left,
                "r" => LabelPlace.Right,
                _ => LabelPlace.Best,
            },
            Points = points,
            Text = typed is null ? null : string.Join('\n', typed.Elements().Where(p => p.Name.LocalName == "p").Select(p => string.Concat(p.Descendants().Where(t => t.Name.LocalName == "t").Select(t => t.Value)))),
        };
    }

    private static bool? On2(XElement? e, string name) => (string?)e?.Attribute(name) is { } value ? value is "1" or "true" : null;

    private static ChartAxis Axis(XElement? e, ThemeColors theme, Look usual, Func<string, IReadOnlyList<object?>?>? cells, XElement? other)
    {
        if (e is null)
        {
            return new ChartAxis { Look = usual };
        }

        var scaling = Child(e, "scaling");
        var ink = Ink(e, theme);
        var grid = Child(e, "majorGridlines");
        var format = Child(e, "numFmt");
        var turn = Real(Child(Child(e, "txPr"), "bodyPr"), "rot");
        return new ChartAxis
        {
            Hidden = On(e, "delete") == true,
            Least = Number(scaling, "min"),
            Most = Number(scaling, "max"),
            Step = Number(e, "majorUnit") is { } step and > 0 ? step : null,
            Log = Number(scaling, "logBase") ?? 0,
            Reversed = Text(scaling, "orientation") == "maxMin",
            Title = Child(e, "title") is { } title ? Title(title, "Axis Title", theme, usual, usual.Size, cells) : null,
            Format = On2(format, "sourceLinked") == true ? null : (string?)format?.Attribute("formatCode"),
            Grid = grid is null ? null : Ink(grid, theme) is var line && line.NoLine ? null : line.Line ?? new ChartLine(Gray),
            Line = ink.NoLine ? null : ink.Line ?? new ChartLine(Gray),
            Ticks = Text(e, "majorTickMark") != "none",
            Labels = Text(e, "tickLblPos") switch { "none" => AxisLabels.None, "low" => AxisLabels.Low, "high" => AxisLabels.High, _ => AxisLabels.NextTo },
            Look = Words(Child(e, "txPr"), usual, theme),
            Turn = turn is null or < -5_400_000 or > 5_400_000 ? null : (float)(-turn.Value / 60000),
            AtEnd = Text(e, "crosses") == "max",

            // Where this axis is crossed is written at the other one.
            CrossAt = other is null ? null : Text(other, "crosses") == "min" ? double.MinValue : Text(other, "crosses") == "max" ? double.MaxValue : Number(other, "crossesAt"),
            OnMarks = Text(e, "crossBetween") == "midCat",
            Every = Number(e, "tickLblSkip") is { } skip and >= 1 and < 100_000 ? (int)skip : null,
        };
    }

    private static ChartText? Title(XElement e, string? other, ThemeColors theme, Look usual, float size, Func<string, IReadOnlyList<object?>?>? cells)
    {
        var start = Words(Child(e, "txPr"), usual with { Size = size, Bold = true }, theme);
        var pieces = new List<Piece>();
        if (Child(Child(e, "tx"), "rich") is { } rich)
        {
            foreach (var p in rich.Elements().Where(p => p.Name.LocalName == "p"))
            {
                if (pieces.Count > 0)
                {
                    pieces.Add(new LinePiece(start));
                }

                var look = Words(Child(Child(p, "pPr"), "defRPr"), start, theme, true);
                foreach (var run in p.Elements())
                {
                    if (run.Name.LocalName is "r" or "fld")
                    {
                        pieces.Add(new TextPiece(string.Concat(run.Elements().Where(t => t.Name.LocalName == "t").Select(t => t.Value)), Words(Child(run, "rPr"), look, theme, true)));
                    }
                    else if (run.Name.LocalName == "br")
                    {
                        pieces.Add(new LinePiece(look));
                    }
                }
            }
        }
        else if (Child(e, "tx") is { } from)
        {
            pieces.Add(new TextPiece(string.Join(' ', Strings(from, cells).Select(s => s?.ToString())), start));
        }
        else if (other is not null)
        {
            pieces.Add(new TextPiece(other, start));
        }

        return pieces.OfType<TextPiece>().All(p => string.IsNullOrWhiteSpace(p.Text)) ? null : new ChartText(pieces, Place(Child(e, "layout")), On(e, "overlay") == true);
    }

    private static ChartLegend Legend(XElement e, ThemeColors theme, Look usual)
    {
        var side = Text(e, "legendPos");
        return new ChartLegend(side == "l" ? Side.Left : Side.Right, Words(Child(e, "txPr"), usual, theme))
        {
            Below = side == "b",
            Above = side == "t",
            Over = On(e, "overlay") == true,
            Hidden = e.Elements().Where(x => x.Name.LocalName == "legendEntry" && On(x, "delete") == true).Select(x => (int)(Number(x, "idx") ?? -1)).ToHashSet(),
            Place = Place(Child(e, "layout")),
        };
    }

    private static SKRect? Place(XElement? layout)
    {
        var manual = Child(layout, "manualLayout");
        if (manual is null || Number(manual, "x") is not { } x || Number(manual, "y") is not { } y)
        {
            return null;
        }

        // Without "edge" the numbers say how far it was moved from where it would be, which isn't known here.
        if (Text(manual, "xMode") != "edge" || Text(manual, "yMode") != "edge")
        {
            return null;
        }

        return SKRect.Create((float)Math.Clamp(x, 0, 1), (float)Math.Clamp(y, 0, 1), (float)Math.Clamp(Number(manual, "w") ?? 0, 0, 1), (float)Math.Clamp(Number(manual, "h") ?? 0, 0, 1));
    }

    /// <param name="holder">Something with c:spPr in it.</param>
    private static ChartInk Ink(XElement? holder, ThemeColors theme)
    {
        var shape = Child(holder, "spPr");
        if (shape is null)
        {
            return new ChartInk();
        }

        var fill = shape.Elements().FirstOrDefault(e => e.Name.LocalName is "noFill" or "solidFill" or "gradFill" or "pattFill" or "blipFill");
        var line = Child(shape, "ln");
        var stops = fill?.Name.LocalName == "gradFill" ? fill.Descendants().Where(g => g.Name.LocalName == "gs").ToList() : [];
        var color = fill?.Name.LocalName switch
        {
            "gradFill" => theme.Read(stops.ElementAtOrDefault(stops.Count / 2)),
            "pattFill" => theme.Read(Child(fill, "fgClr")),
            "blipFill" => Gray,
            _ => theme.Read(fill),
        };
        var thick = (float)Math.Clamp((Real(line, "w") ?? 9525) / 12700, 0.1, 100);
        var ink = line is null ? null : theme.Read(Child(line, "solidFill")) ?? theme.Read(Child(line, "gradFill")?.Descendants().FirstOrDefault(g => g.Name.LocalName == "gs"));
        return new ChartInk(color, ink is { } known ? new ChartLine(known, thick, Dashes(line, thick)) : null, fill?.Name.LocalName == "noFill", Child(line, "noFill") is not null);
    }

    private static float[]? Dashes(XElement? line, float thick) => (string?)Child(line, "prstDash")?.Attribute("val") switch
    {
        null or "solid" => null,
        "dot" or "sysDot" => [thick, thick * 2],
        "lgDash" => [thick * 8, thick * 3],
        "dashDot" or "sysDashDot" or "lgDashDot" => [thick * 4, thick * 3, thick, thick * 3],
        _ => [thick * 4, thick * 3],
    };

    /// <param name="e">c:txPr, or with <paramref name="direct"/> the properties themselves.</param>
    private static Look Words(XElement? e, Look start, ThemeColors theme, bool direct = false)
    {
        var look = direct ? e : e?.Descendants().FirstOrDefault(d => d.Name.LocalName == "defRPr");
        return look is null ? start : start with
        {
            Size = (float)Math.Clamp((Real(look, "sz") ?? (start.Size * 100)) / 100, 1, 400),
            Bold = On2(look, "b") ?? start.Bold,
            Italic = On2(look, "i") ?? start.Italic,
            Underline = (string?)look.Attribute("u") is { } line ? line != "none" : start.Underline,
            Color = theme.Read(Child(look, "solidFill")) ?? start.Color,
            Font = theme.Font((string?)Child(look, "latin")?.Attribute("typeface")) ?? start.Font,
        };
    }

    private static XElement? Child(XElement? e, string name) => e?.Elements().FirstOrDefault(c => c.Name.LocalName == name);

    private static string? Text(XElement? e, string name) => (string?)Child(e, name)?.Attribute("val");

    private static double? Number(XElement? e, string name) => Real(Child(e, name), "val");

    private static double? Real(XElement? e, string name) => double.TryParse(((string?)e?.Attribute(name))?.TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) ? value : null;

    /// <summary>An element without a value means yes.</summary>
    private static bool? On(XElement? e, string name) => Child(e, name) is { } child ? (string?)child.Attribute("val") is null or "1" or "true" : null;
}
