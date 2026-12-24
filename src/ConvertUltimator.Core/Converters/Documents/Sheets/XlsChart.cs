using System.Buffers.Binary;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Layout.Charts;
using ConvertUltimator.Core.Converters.Documents.Old;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Sheets;

/// <summary>Reads the charts of old Excel files: records inside of each other, with the numbers in the cells of a sheet.</summary>
internal sealed class XlsChart
{
    private const int MostRecords = 200_000;
    private const int MostDepth = 30;
    private const int MostPoints = 65_536;

    /// <summary>Where the colours for areas and for lines start when Excel chose them.</summary>
    private const int AreaColors = 24;
    private const int LineColors = 32;

    private readonly BiffStream _file;
    private readonly XlsBook _all;
    private readonly Workbook _book;
    private readonly Dictionary<(int Kind, int Series), SortedDictionary<int, object>> _kept = [];
    private int _count;

    private XlsChart(BiffStream file, XlsBook all, Workbook book)
    {
        _file = file;
        _all = all;
        _book = book;
    }

    /// <param name="Parts">What stands between its beginning and its end.</param>
    private sealed record Node(BiffRecord Record, List<Node> Parts)
    {
        public int Id => Record.Id;

        public Node? Get(int id) => Parts.Find(p => p.Id == id);
    }

    /// <returns>Null when it has nothing that can be drawn.</returns>
    public static Chart? Read(BiffStream file, BiffRecord start, XlsBook all, Workbook book)
    {
        var chart = new XlsChart(file, all, book);
        return chart.Tree(start) is { } root ? chart.Make(root) : null;
    }

    private Node? Tree(BiffRecord start)
    {
        var root = new Node(start, []);
        var open = new Stack<Node>([root]);
        var kind = 0;
        for (var next = _file.Read(start.Next); next is { } record && record.Id != 0x0A && ++_count < MostRecords; next = _file.Read(record.Next))
        {
            var body = _file.Body(record);
            switch (record.Id)
            {
                case 0x1033:
                    if (open.Peek().Parts is not { Count: > 0 } parts || open.Count > MostDepth)
                    {
                        return null;
                    }

                    open.Push(parts[^1]);
                    break;
                case 0x1034:
                    if (open.Count > 1)
                    {
                        open.Pop();
                    }

                    break;
                case 0x1065:
                    kind = body.U16(0);
                    break;
                case 0x203 when body.Length >= 14 && kind > 0:
                    Keep(body, BinaryPrimitives.ReadDoubleLittleEndian(body[6..]));
                    break;
                case 0x204 when body.Length >= 8 && kind > 0:
                    Keep(body, _all.IsOld ? _all.Letters.GetString(body.Part(8, body.U16(6))) : _file.Text(record, 6).Words(true));
                    break;
                default:
                    open.Peek().Parts.Add(new Node(record, []));
                    break;
            }
        }

        return root.Get(0x1002);

        void Keep(ReadOnlySpan<byte> body, object value)
        {
            var key = (kind, body.U16(2));
            if (!_kept.TryGetValue(key, out var points))
            {
                _kept[key] = points = [];
            }

            points[body.U16(0)] = value;
        }
    }

    private Chart? Make(Node root)
    {
        // Each series says to which group of the same kind it belongs.
        var series = root.Parts.Where(p => p.Id == 0x1003).Select((node, i) => (Node: node, Number: i, Group: node.Get(0x1045) is { } to ? _file.Body(to.Record).U16(0) : 0)).ToList();
        var labels = root.Parts.Concat(root.Parts.Where(p => p.Id == 0x1041).SelectMany(p => p.Parts)).Where(p => p.Id == 0x1025).ToList();
        IReadOnlyList<string> names = [];
        var plots = new List<ChartPlot>();
        var axes = root.Parts.Where(p => p.Id == 0x1041).ToList();
        var lying = false;
        foreach (var pair in axes)
        {
            var second = _file.Body(pair.Record).U16(0) == 1;
            foreach (var group in pair.Parts.Where(p => p.Id == 0x1014))
            {
                if (Kind(group) is not { } kind)
                {
                    continue;
                }

                lying |= kind == ChartKind.Bar;
                var number = _file.Body(group.Record).U16(18);
                var own = new List<ChartSeries>();
                foreach (var (node, at, _) in series.Where(s => s.Group == number && s.Node.Get(0x104A) is null))
                {
                    own.Add(Series(node, at, kind, group, labels, ref names));
                }

                if (own.Count > 0)
                {
                    plots.Add(Plot(group, kind, own, second));
                }
            }
        }

        if (plots.Count == 0)
        {
            return null;
        }

        var first = axes[0];
        var last = axes.Find(a => _file.Body(a.Record).U16(0) == 1);
        var title = labels.Find(t => Linked(t) is (1, _, _));
        var legend = first.Parts.Concat(axes.SelectMany(a => a.Parts)).Concat(axes.SelectMany(a => a.Parts).SelectMany(p => p.Parts)).FirstOrDefault(p => p.Id == 0x1015);
        var area = first.Parts.SkipWhile(p => p.Id != 0x1035).Skip(1).FirstOrDefault(p => p.Id == 0x1032);
        var sheet = root.Get(0x1044) is { } settings ? _file.Body(settings.Record).U8(2) : 0;
        return new Chart
        {
            Title = title is null ? null : Text(title),
            Categories = names,
            Plots = plots,
            Colors = [.. Enumerable.Range(0, 56).Select(i => _all.ColorAt(8 + ((i + AreaColors - 8) % 56)) ?? SKColors.Gray)],
            Look = _all.LookAt(0) with { Size = 10 },
            Back = Frame(root.Get(0x1032)) ?? new ChartInk(SKColors.White, new ChartLine(SKColors.Black)),
            Inside = Frame(area) ?? new ChartInk(Empty: true),
            Across = Axis(first, 0, labels, 3) ?? new ChartAxis { Hidden = true },
            Up = Axis(first, 1, labels, 2) ?? new ChartAxis { Hidden = true },
            SecondUp = plots.Exists(p => p.Second) && last is not null ? (Axis(last, 1, labels, -1) ?? new ChartAxis()) with { AtEnd = true, Grid = null } : null,
            Legend = legend is null ? null : Legend(legend),
            GapsAreZero = sheet == 1,
            GapsAreJoined = sheet == 2,
            From1904 = _book.From1904,
        };
    }

    private ChartKind? Kind(Node group)
    {
        foreach (var part in group.Parts)
        {
            var body = _file.Body(part.Record);
            switch (part.Id)
            {
                case 0x1017: return (body.U16(4) & 1) != 0 ? ChartKind.Bar : ChartKind.Column;
                case 0x1018: return ChartKind.Line;
                case 0x1019: return body.U16(2) > 0 ? ChartKind.Doughnut : ChartKind.Pie;
                case 0x101A or 0x103F: return ChartKind.Area;
                case 0x101B: return (body.U16(4) & 1) != 0 && body.Length >= 6 ? ChartKind.Bubble : ChartKind.Scatter;
                case 0x103E or 0x1040: return ChartKind.Radar;
            }
        }

        return null;
    }

    private ChartPlot Plot(Node group, ChartKind kind, List<ChartSeries> series, bool second)
    {
        var plot = new ChartPlot(kind, series) { Second = second, Colorful = kind is ChartKind.Pie or ChartKind.Doughnut || (series.Count == 1 && (_file.Body(group.Record).U16(16) & 1) != 0), Labels = null };
        var part = group.Parts.First(p => p.Id is 0x1017 or 0x1018 or 0x1019 or 0x101A or 0x101B or 0x103E or 0x103F or 0x1040);
        var body = _file.Body(part.Record);
        return part.Id switch
        {
            // Here room between the columns is below 0, not above.
            0x1017 => plot with { Overlap = Math.Clamp(-body.I16(0) / 100f, -1, 1), Gap = Math.Clamp(body.I16(2) / 100f, 0, 5), Stack = Stack(body.U16(4) >> 1) },
            0x1018 or 0x101A => plot with { Stack = Stack(body.U16(0)), Markers = part.Id == 0x1018 },
            0x1019 => plot with { Start = body.U16(0) % 360, Hole = Math.Clamp(body.U16(2) / 100f, 0, 0.9f) },
            0x101B => plot with { BubbleScale = Math.Clamp(body.U16(0) / 100f, 0.05f, 3), Markers = true },
            0x1040 => plot with { Filled = true },
            _ => plot,
        };

        static ChartStack Stack(int flags) => (flags & 1) == 0 ? ChartStack.None : (flags & 2) != 0 ? ChartStack.Full : ChartStack.Stacked;
    }

    private ChartSeries Series(Node node, int number, ChartKind kind, Node group, List<Node> labels, ref IReadOnlyList<string> names)
    {
        var links = node.Parts.Where(p => p.Id == 0x1051).ToList();
        var values = Values(1);
        var across = Values(2);
        var lines = kind is ChartKind.Line or ChartKind.Scatter or ChartKind.Radar;
        if (names.Count == 0 && kind is not (ChartKind.Scatter or ChartKind.Bubble))
        {
            names = [.. across.Select(v => v switch { double n => NumberCode.Get(Code(2) ?? NumberCode.General).Show(n, _book.From1904, _book.Culture).Text, string s => s, _ => string.Empty })];
        }

        ChartInk ink = new();
        ChartMarker? marker = null;
        var smooth = false;
        float pulled = 0;
        var points = new Dictionary<int, ChartInk>();
        ChartLabels? shown = null;

        // What the group says counts for its series, unless they say something else.
        var usual = group.Get(0x1006);
        foreach (var look in (IEnumerable<Node?>)[usual, .. node.Parts.Where(p => p.Id == 0x1006)])
        {
            if (look is null)
            {
                continue;
            }

            int point = _file.Body(look.Record).U16(0), order = _file.Body(look.Record).U16(4);
            if (point != 0xFFFF && look != usual)
            {
                points[point] = Ink(look, points.Count > 1000 ? 0 : kind is ChartKind.Pie or ChartKind.Doughnut ? point : order, lines);
                continue;
            }

            order = look == usual ? number : order;
            ink = Ink(look, order, lines);
            marker = look.Get(0x1009) is { } mark ? Marker(mark, order) : marker;
            smooth |= look.Get(0x105D) is { } more && (_file.Body(more.Record).U16(0) & 1) != 0;
            pulled = look.Get(0x100B) is { } pie ? Math.Clamp(_file.Body(pie.Record).U16(0) / 100f, 0, 4) : pulled;
            if (look.Get(0x100C) is { } what && _file.Body(what.Record).U16(0) is var flags and not 0)
            {
                shown = new ChartLabels { Value = (flags & 1) != 0, Percent = (flags & 6) != 0, Category = (flags & 0x14) != 0, Series = (flags & 0x40) != 0, Look = Font(labels.Find(l => Linked(l) is (4, _, _))) };
            }
        }

        // Words next to points can also be texts of the chart that belong to them.
        foreach (var text in labels.Where(l => Linked(l) is (4, var to, _) && to == number))
        {
            var flags = _file.Body(text.Record).U16(24);
            var own = new ChartLabels { Value = (flags & 4) != 0, Percent = (flags & 0x1800) != 0, Category = (flags & 0x4800) != 0, Look = Font(text), Text = text.Get(0x100D) is { } typed && (flags & 0x10) == 0 ? Words(typed) : null };
            var point = Linked(text)!.Value.Point;
            if (point == 0xFFFF)
            {
                shown = own.Any ? own with { Points = shown?.Points ?? own.Points } : null;
            }
            else
            {
                shown ??= new ChartLabels();
                shown = shown with { Points = new Dictionary<int, ChartLabels?>(shown.Points) { [point] = (flags & 0x40) != 0 || !own.Any ? null : own } };
            }
        }

        // A chart with no looks at all has the colours of Excel.
        ink = ink == new ChartInk() ? lines ? new ChartInk(null, new ChartLine(Auto(LineColors, number), 0.75f)) : new ChartInk(Auto(AreaColors, number), new ChartLine(SKColors.Black)) : ink;
        return new ChartSeries
        {
            Name = Name(),
            Values = [.. values.Select(v => v as double?)],
            Across = kind is ChartKind.Scatter or ChartKind.Bubble && across.Any(v => v is double) ? [.. across.Select(v => v as double?)] : [],
            Sizes = kind == ChartKind.Bubble ? [.. Values(3).Select(v => v as double?)] : [],
            Ink = ink,
            Marker = marker,
            Points = points,
            Smooth = smooth,
            Pulled = pulled,
            Labels = shown,
            Format = Code(1) ?? NumberCode.General,
            Number = number,
        };

        Node? Link(int id) => links.Find(l => _file.Body(l.Record).U8(0) == id);

        string? Name()
        {
            if (node.Get(0x100D) is { } words)
            {
                return Words(words);
            }

            return Link(0) is { } link && Formula(link) is { } formula && ChartCells.Find(_book, formula) is { } cells ? string.Join(' ', cells.OfType<object>().Select(c => c is double n ? NumberCode.Usual(n, _book.Culture) : c)) : null;
        }

        string? Code(int id)
        {
            if (Link(id) is not { } link)
            {
                return null;
            }

            var body = _file.Body(link.Record);
            if ((body.U16(2) & 1) != 0)
            {
                return _all.FormatAt(body.U16(4));
            }

            // Otherwise as the first cell looks.
            return Formula(link) is { } formula && ChartCells.First(_book, formula) is { } cell ? _book.StyleAt(cell.Style).Format : null;
        }

        IReadOnlyList<object?> Values(int id)
        {
            if (Link(id) is { } link && _file.Body(link.Record).U8(1) == 2 && Formula(link) is { } formula && ChartCells.Find(_book, formula) is { Count: > 0 } found && found.Any(v => v is not null))
            {
                return found;
            }

            // The numbers Excel kept with the chart, for cells in other files.
            return _kept.TryGetValue((id, number), out var kept) ? [.. Enumerable.Range(0, Math.Min(MostPoints, kept.Keys.Last() + 1)).Select(i => kept.GetValueOrDefault(i))] : [];
        }
    }

    private string? Formula(Node link)
    {
        var body = _file.Body(link.Record);
        return body.Length > 8 && body.U8(1) == 2 ? BiffFormula.Read(body[8..], body.U16(6), 0, 0, _all) : null;
    }

    private string Words(Node node)
    {
        var body = _file.Body(node.Record);
        return _all.IsOld ? _all.Letters.GetString(body.Part(3, body.U8(2))) : _file.Text(node.Record, 2).Words(false);
    }

    /// <summary>What a text belongs to: 1 the chart, 2 and 3 its axes, 4 points.</summary>
    private (int To, int Series, int Point)? Linked(Node text) => text.Get(0x1027) is { } link && _file.Body(link.Record) is var body ? (body.U16(0), body.U16(2), body.U16(4)) : null;

    private ChartText? Text(Node text)
    {
        var words = text.Get(0x100D) is { } typed ? Words(typed) : string.Empty;
        return words.Length == 0 ? null : new ChartText([.. words.ReplaceLineEndings("\n").Split('\n').SelectMany((line, i) => i == 0 ? new Piece[] { new TextPiece(line, Font(text)) } : [new LinePiece(Font(text)), new TextPiece(line, Font(text))])]);
    }

    private Look Font(Node? node)
    {
        var look = node?.Get(0x1026) is { } font ? _all.LookAt(_file.Body(font.Record).U16(0)) : _all.LookAt(0) with { Size = 10 };
        var body = node?.Id == 0x1025 ? _file.Body(node.Record) : default;

        // This number means the usual colour, whatever else stands there.
        return body.Length < 28 || body.U16(26) == 0x7FFF ? look with { Color = SKColors.Black } : look with { Color = Rgb(body, 4) };
    }

    private static SKColor Rgb(ReadOnlySpan<byte> body, int at) => new((byte)body.U8(at), (byte)body.U8(at + 1), (byte)body.U8(at + 2));

    /// <summary>The colours go round: after the last one comes the first again.</summary>
    private SKColor Auto(int first, int number) => _all.ColorAt(8 + ((first - 8 + number) % 56)) ?? SKColors.Gray;

    private ChartInk Ink(Node look, int number, bool lines)
    {
        var line = look.Get(0x1007) is { } own ? Line(own, lines ? Auto(LineColors, number) : SKColors.Black) : null;
        if (look.Get(0x100A) is not { } area)
        {
            return new ChartInk(null, line, NoLine: look.Get(0x1007) is not null && line is null);
        }

        var body = _file.Body(area.Record);
        var auto = (body.U16(10) & 1) != 0;
        var none = !auto && body.U16(8) == 0;
        return new ChartInk(none ? null : auto ? Auto(AreaColors, number) : Rgb(body, 0), line, none, look.Get(0x1007) is not null && line is null);
    }

    private ChartLine? Line(Node node, SKColor auto)
    {
        var body = _file.Body(node.Record);
        if ((body.U16(8) & 1) != 0)
        {
            return new ChartLine(auto);
        }

        return body.U16(4) == 5 ? null : new ChartLine(Rgb(body, 0), body.I16(6) switch { < 0 => 0.25f, 0 => 0.75f, 1 => 1.5f, _ => 2.25f }, body.U16(4) switch { 1 => [4, 3], 2 => [1, 2], 3 => [4, 3, 1, 3], 4 => [4, 3, 1, 3, 1, 3], _ => null });
    }

    private ChartInk? Frame(Node? frame)
    {
        if (frame is null)
        {
            return null;
        }

        var line = frame.Get(0x1007) is { } own ? Line(own, SKColors.Black) : null;
        if (frame.Get(0x100A) is not { } area)
        {
            return new ChartInk(null, line);
        }

        var body = _file.Body(area.Record);
        return body.U16(8) == 0 && (body.U16(10) & 1) == 0 ? new ChartInk(null, line, true) : new ChartInk((body.U16(10) & 1) != 0 ? SKColors.White : Rgb(body, 0), line);
    }

    private ChartMarker Marker(Node node, int number)
    {
        var body = _file.Body(node.Record);
        var (kinds, auto) = (body.U16(8), (body.U16(10) & 1) != 0);
        if (auto)
        {
            kinds = (number % 9) switch { 0 => 2, 1 => 1, 2 => 3, 3 => 4, 4 => 5, 5 => 8, 6 => 9, 7 => 6, _ => 7 };
        }

        var color = Auto(LineColors, number);
        var fill = auto ? color : (body.U16(10) & 0x10) != 0 ? (SKColor?)null : Rgb(body, 4);
        return new ChartMarker(kinds switch { 0 => MarkerKind.None, 1 => MarkerKind.Square, 2 => MarkerKind.Diamond, 3 => MarkerKind.Triangle, 4 or 5 => MarkerKind.Cross, 6 or 7 => MarkerKind.Dash, 9 => MarkerKind.Plus, _ => MarkerKind.Circle },
            body.Length >= 20 ? Math.Clamp(body.U32(16) / 20f, 2, 72) : 5, new ChartInk(fill, (body.U16(10) & 0x20) != 0 && !auto ? null : new ChartLine(auto ? color : Rgb(body, 0)), fill is null));
    }

    private ChartAxis? Axis(Node pair, int kind, List<Node> labels, int title)
    {
        // The two axes of a scatter chart are both for numbers: the first of them lies.
        var node = pair.Parts.Where(p => p.Id == 0x101D).FirstOrDefault(p => _file.Body(p.Record).U16(0) == kind);
        if (node is null)
        {
            return null;
        }

        var axis = new ChartAxis { Grid = null, Line = new ChartLine(SKColors.Black), Title = labels.Find(t => Linked(t)?.To == title) is { } text ? Text(text) : null, Look = Font(node) };
        for (var i = 0; i < node.Parts.Count; i++)
        {
            var part = node.Parts[i];
            var body = _file.Body(part.Record);
            switch (part.Id)
            {
                case 0x101F when body.Length >= 42:
                    var flags = body.U16(40);
                    var log = (flags & 0x20) != 0;
                    axis = axis with
                    {
                        Least = Number(body, 0, 1), Most = Number(body, 8, 2), Step = Number(body, 16, 4), Log = log ? 10 : 0,
                        Reversed = (flags & 0x40) != 0, CrossAt = (flags & 0x90) != 0 ? null : Number(body, 32, 0x10),
                    };
                    break;

                    double? Number(ReadOnlySpan<byte> bytes, int at, int auto)
                    {
                        var value = BinaryPrimitives.ReadDoubleLittleEndian(bytes[at..]);
                        return (flags & auto) != 0 || !double.IsFinite(value) ? null : log ? Math.Pow(10, Math.Clamp(value, -300, 300)) : value;
                    }

                case 0x1020:
                    axis = axis with { Every = body.U16(2) > 1 ? body.U16(2) : null, OnMarks = (body.U16(6) & 1) == 0, Reversed = (body.U16(6) & 4) != 0 };
                    break;
                case 0x101E:
                    axis = axis with { Ticks = body.U8(0) != 0, Labels = body.U8(2) switch { 0 => AxisLabels.None, 1 => AxisLabels.Low, 2 => AxisLabels.High, _ => AxisLabels.NextTo } };
                    if (body.Length >= 30 && (body.U16(24) & 0x20) == 0 && body.U16(28) is > 0 and <= 180 and var turn)
                    {
                        axis = axis with { Turn = turn <= 90 ? turn : 90 - turn };
                    }

                    break;
                case 0x104E:
                    axis = axis with { Format = _all.FormatAt(body.U16(0)) };
                    break;
                case 0x1021 when i + 1 < node.Parts.Count && node.Parts[i + 1].Id == 0x1007:
                    var line = Line(node.Parts[i + 1], SKColors.Black);
                    axis = body.U16(0) switch { 0 => axis with { Line = line }, 1 => axis with { Grid = line }, _ => axis };
                    break;
            }
        }

        return axis;
    }

    private ChartLegend Legend(Node node)
    {
        var place = _file.Body(node.Record).U8(16);
        return new ChartLegend(place == 4 ? Side.Left : Side.Right, Font(node.Get(0x1025))) { Below = place == 0, Above = place == 2 };
    }
}
