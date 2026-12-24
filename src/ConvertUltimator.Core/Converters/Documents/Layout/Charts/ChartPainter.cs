using System.Globalization;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Layout.Charts;

/// <summary>Draws one chart into one area.</summary>
internal sealed class ChartPainter(Chart chart, DrawnPage page, SKRect area)
{
    private const float Edge = 7;
    private const float TickSize = 3;

    private readonly bool _lying = chart.Plots.Any(p => p.Kind == ChartKind.Bar);
    private readonly bool _round = chart.Plots.All(p => p.Kind is ChartKind.Pie or ChartKind.Doughnut);
    private readonly bool _numbers = chart.Plots.Any(p => p.Kind is ChartKind.Scatter or ChartKind.Bubble);

    /// <summary>What is still free.</summary>
    private SKRect _free;
    private SKRect _plot;
    private ChartScale _up = ChartScale.One;
    private ChartScale _second = ChartScale.One;
    private ChartScale _across = ChartScale.One;
    private int _count;
    private bool _onMarks;

    /// <summary>The letters of the names along the axis: smaller than asked for when they would fill the chart.</summary>
    private Look _names = chart.Across.Look;

    public void Draw()
    {
        page.Clip(area);
        Box(area, chart.Back);
        _free = area;
        _free.Inflate(-Math.Min(Edge, area.Width * 0.03f), -Math.Min(Edge, area.Height * 0.03f));
        DrawTitle();
        DrawLegend();
        if (_free.Width > 10 && _free.Height > 10)
        {
            if (_round)
            {
                DrawPies();
            }
            else if (chart.Plots.Any(p => p.Kind == ChartKind.Radar))
            {
                DrawRadar();
            }
            else
            {
                DrawAxesAndPoints();
            }
        }

        page.Restore();
    }

    private static List<SetLine> Set(string text, Look look, float width = 100_000, Side side = Side.Left) => new SetText([new TextPiece(text, look)], new Setting { Side = side }, look).Lines(width);

    private static float Wide(string text, Look look) => text.Length == 0 ? 0 : Set(text, look).Max(l => l.Width);

    private static float Tall(Look look) => look.Size * 1.22f;

    /// <summary>Words with their middle at x and their top at y.</summary>
    /// <returns>Where they end.</returns>
    private float Middle(IReadOnlyList<SetLine> lines, float x, float y)
    {
        foreach (var line in lines)
        {
            line.Draw(page, x - line.Left - (line.Width / 2), y);
            y += line.Height;
        }

        return y;
    }

    private void Box(SKRect place, ChartInk ink)
    {
        if (ink.Fill is { Alpha: > 0 } fill && !ink.Empty)
        {
            page.Fill(place, fill);
        }

        if (ink.Line is { } line)
        {
            var half = line.Thick / 2;
            page.Add(canvas =>
            {
                using var paint = Stroke(line);
                canvas.DrawRect(new SKRect(place.Left + half, place.Top + half, place.Right - half, place.Bottom - half), paint);
            });
        }
    }

    private static SKPaint Stroke(ChartLine line)
    {
        using var effect = line.Dashes is null ? null : SKPathEffect.CreateDash(line.Dashes, 0);
        return new SKPaint { Color = line.Color, StrokeWidth = line.Thick, Style = SKPaintStyle.Stroke, IsAntialias = true, PathEffect = effect, StrokeJoin = SKStrokeJoin.Round };
    }

    private SKRect Part(SKRect place) => SKRect.Create(area.Left + (place.Left * area.Width), area.Top + (place.Top * area.Height), place.Width * area.Width, place.Height * area.Height);

    private void DrawTitle()
    {
        if (chart.Title is not { } title)
        {
            return;
        }

        // A title made for a big chart takes too much of a small one.
        var pieces = title.Pieces.ToList();
        var lines = Lines();
        for (var i = 0; i < 6 && lines.Sum(l => l.Height) > area.Height * 0.3f; i++)
        {
            pieces = [.. pieces.Select(p => p is TextPiece t ? t with { Look = t.Look with { Size = t.Look.Size * 0.85f } } : p)];
            lines = Lines();
        }

        var height = lines.Sum(l => l.Height);
        var top = _free.Top;
        if (title.Place is { } place)
        {
            var at = Part(place);
            top = at.Top + 2;
            Middle(lines, at.Left + (lines.Max(l => l.Width) / 2) + 3, top);
        }
        else
        {
            Middle(lines, area.MidX, top);
        }

        if (!title.Over)
        {
            _free.Top = Math.Max(_free.Top, Math.Min(top, _free.Top + (area.Height * 0.2f)) + height + 5);
        }

        List<SetLine> Lines() => new SetText(pieces, new Setting { Side = Side.Left }).Lines(Math.Max(20, _free.Width * 0.9f));
    }

    private sealed record Entry(string Name, ChartInk Ink, ChartPlot Plot, ChartSeries Series, int Place);

    private List<Entry> Entries()
    {
        var all = new List<Entry>();
        foreach (var plot in chart.Plots)
        {
            var round = plot.Kind is ChartKind.Pie or ChartKind.Doughnut;
            if (round || (plot.Colorful && plot.Series.Count == 1 && plot.Kind is ChartKind.Column or ChartKind.Bar or ChartKind.Bubble))
            {
                // Each point is something else, so each has a name.
                var series = plot.Series[0];
                for (var i = 0; i < Math.Min(series.Values.Count, 200); i++)
                {
                    all.Add(new Entry(i < chart.Categories.Count ? chart.Categories[i] : (i + 1).ToString(CultureInfo.InvariantCulture), InkOf(plot, series, i), plot, series, i));
                }
            }
            else
            {
                all.AddRange(plot.Series.Select((s, i) => new Entry(NameOf(s), InkOf(plot, s, -1), plot, s, i)));
            }
        }

        all = [.. all.Where((_, i) => chart.Legend?.Hidden.Contains(i) != true)];

        // On the side, the names of stacked columns stand in the order of the columns.
        if (chart.Legend is { Below: false, Above: false } && chart.Plots is [{ Kind: ChartKind.Column, Stack: not ChartStack.None }])
        {
            all.Reverse();
        }

        return all;
    }

    private static string NameOf(ChartSeries series) => string.IsNullOrEmpty(series.Name) ? "Series" + (series.Number + 1).ToString(CultureInfo.InvariantCulture) : series.Name;

    private static bool IsLine(ChartPlot plot) => plot.Kind is ChartKind.Line or ChartKind.Scatter || (plot.Kind == ChartKind.Radar && !plot.Filled);

    private void DrawLegend()
    {
        if (chart.Legend is not { } legend || Entries() is not { Count: > 0 } entries)
        {
            return;
        }

        var look = legend.Look;
        var given = legend.Place is { } own && own.Width > 0.02f ? Part(own) : (SKRect?)null;
        var most = given is { } g ? Math.Max(30, g.Width) : legend.Below || legend.Above ? _free.Width : _free.Width * 0.4f;
        var key = entries.Exists(e => IsLine(e.Plot)) ? 22f : look.Size * 0.65f;
        var texts = entries.Select(e => Set(e.Name, look, Math.Max(20, most - key - 8))).ToList();
        var widths = texts.Select(t => t.Max(l => l.Width) + key + 4).ToList();
        var line = Tall(look) + 2;
        if (legend.Below || legend.Above || (given is { } flat && flat.Width > flat.Height * 2.5f && flat.Height < line * 3))
        {
            LegendRows(legend, entries, texts, widths, given, most, line, key);
            return;
        }

        var width = Math.Min(most, widths.Max());
        var pad = 2f;
        var total = texts.Sum(t => t.Sum(l => l.Height) + pad);
        var room = given?.Height ?? _free.Height;
        if (total > room + 2)
        {
            // Smaller letters first; what doesn't fit even then is left out, as in Office.
            look = look with { Size = Math.Max(look.Size * 0.6f, look.Size * room / total) };
            texts = [.. entries.Select(e => Set(e.Name, look, Math.Max(20, most - key - 8)))];
            pad = 0.5f;
            total = Math.Min(room, texts.Sum(t => t.Sum(l => l.Height) + pad));
        }

        var left = given?.Left ?? (legend.Side == Side.Left ? _free.Left : _free.Right - width);
        var top = given is { } b ? b.Top + ((b.Height - total) / 2) : _free.MidY - (total / 2);
        var end = top + total + 2;
        for (var i = 0; i < entries.Count && top + texts[i].Sum(l => l.Height) <= end; i++)
        {
            DrawEntry(entries[i], texts[i], left, top, key, look);
            top += texts[i].Sum(l => l.Height) + pad;
        }

        if (legend.Over)
        {
            return;
        }

        if (given is { } box ? box.MidX < area.MidX : legend.Side == Side.Left)
        {
            _free.Left = Math.Max(_free.Left, left + width + 8);
        }
        else
        {
            _free.Right = Math.Min(_free.Right, left - 8);
        }
    }

    /// <summary>Names next to each other in rows, each row in the middle.</summary>
    private void LegendRows(ChartLegend legend, List<Entry> entries, List<List<SetLine>> texts, List<float> widths, SKRect? given, float most, float line, float key)
    {
        var rows = new List<List<int>> { new() };
        var used = 0f;
        for (var i = 0; i < entries.Count; i++)
        {
            if (used + widths[i] > most + 1 && rows[^1].Count > 0)
            {
                rows.Add([]);
                used = 0;
            }

            rows[^1].Add(i);
            used += widths[i] + 10;
        }

        float Height(List<int> row) => row.Max(i => texts[i].Sum(l => l.Height)) + 2;
        if (rows.Sum(Height) > area.Height * 0.4f)
        {
            rows = [.. rows.Take((int)Math.Max(1, area.Height * 0.4f / line))];
        }

        var tall = rows.Sum(Height);
        var top = given?.Top ?? (legend.Below ? _free.Bottom - tall : _free.Top);
        var y = top;
        foreach (var row in rows)
        {
            var x = (given?.MidX ?? area.MidX) - ((row.Sum(i => widths[i]) + (10 * (row.Count - 1))) / 2);
            foreach (var i in row)
            {
                DrawEntry(entries[i], texts[i], x, y, key, legend.Look);
                x += widths[i] + 10;
            }

            y += Height(row);
        }

        if (legend.Over)
        {
            return;
        }

        if (given is { } box ? box.MidY > area.MidY : legend.Below)
        {
            _free.Bottom = Math.Min(_free.Bottom, top - 5);
        }
        else
        {
            _free.Top = Math.Max(_free.Top, y + 5);
        }
    }

    private void DrawEntry(Entry entry, List<SetLine> text, float x, float y, float key, Look look)
    {
        var middle = y + (text[0].Height / 2);
        if (IsLine(entry.Plot))
        {
            if (LineOf(entry.Plot, entry.Series) is { } stroke)
            {
                page.Line(x, middle, x + key - 2, middle, Math.Min(stroke.Thick, 3), stroke.Color, stroke.Dashes);
            }

            if (MarkerOf(entry.Plot, entry.Series, entry.Place) is { } marker)
            {
                Marker(marker with { Size = Math.Min(marker.Size, 7) }, x + (key / 2) - 1, middle, SeriesColor(entry.Plot, entry.Series));
            }
        }
        else
        {
            var size = look.Size * 0.6f;
            Box(SKRect.Create(x + ((key - size) / 2), middle - (size / 2), size, size), entry.Ink);
        }

        foreach (var line in text)
        {
            line.Draw(page, x + key + 3 - line.Left, y);
            y += line.Height;
        }
    }

    private SKColor SeriesColor(ChartPlot plot, ChartSeries series) => (IsLine(plot) ? series.Ink.Line?.Color ?? series.Marker?.Ink?.Fill : series.Ink.Fill) ?? chart.ColorOf(series.Number);

    /// <summary>The look of a series, or of one of its points.</summary>
    private ChartInk InkOf(ChartPlot plot, ChartSeries series, int point)
    {
        var own = series.Points.GetValueOrDefault(point);
        var usual = plot.Colorful && point >= 0 && (plot.Series.Count == 1 || plot.Kind is ChartKind.Pie or ChartKind.Doughnut) ? chart.ColorOf(point) : chart.ColorOf(series.Number);
        var empty = own?.Fill is null && (own?.Empty == true || (series.Ink.Empty && series.Ink.Fill is null));
        return new ChartInk(empty ? null : own?.Fill ?? series.Ink.Fill ?? usual, own?.Line ?? (own?.NoLine == true ? null : series.Ink.Line), empty);
    }

    private ChartLine? LineOf(ChartPlot plot, ChartSeries series) => series.Ink.NoLine || (!plot.Joined && series.Ink.Line is null) ? null : series.Ink.Line ?? new ChartLine(chart.ColorOf(series.Number), 2.25f);

    private static ChartMarker? MarkerOf(ChartPlot plot, ChartSeries series, int place) => series.Marker is { } marker ? marker.Kind == MarkerKind.None ? null : marker : plot.Markers ? new ChartMarker(ChartReader.Auto(place), 6) : null;

    private void Marker(ChartMarker marker, float x, float y, SKColor color)
    {
        var half = marker.Size / 2;
        var thin = marker.Kind is MarkerKind.Cross or MarkerKind.Plus or MarkerKind.Dash;
        var fill = thin || marker.Ink?.Empty == true ? (SKColor?)null : marker.Ink?.Fill ?? color;
        var line = marker.Ink?.NoLine == true ? null : marker.Ink?.Line ?? (thin ? new ChartLine(color, 1) : null);
        page.Add(canvas =>
        {
            using var made = new SKPathBuilder();
            switch (marker.Kind)
            {
                case MarkerKind.Circle: made.AddOval(new SKRect(x - half, y - half, x + half, y + half)); break;
                case MarkerKind.Square: made.AddRect(new SKRect(x - half, y - half, x + half, y + half)); break;
                case MarkerKind.Diamond: made.AddPoly([new(x, y - half), new(x + half, y), new(x, y + half), new(x - half, y)], true); break;
                case MarkerKind.Triangle: made.AddPoly([new(x, y - half), new(x + half, y + half), new(x - half, y + half)], true); break;
                case MarkerKind.Cross:
                    made.AddPoly([new(x - half, y - half), new(x + half, y + half)], false);
                    made.AddPoly([new(x + half, y - half), new(x - half, y + half)], false);
                    break;
                case MarkerKind.Plus:
                    made.AddPoly([new(x - half, y), new(x + half, y)], false);
                    made.AddPoly([new(x, y - half), new(x, y + half)], false);
                    break;
                default: made.AddPoly([new(x - half, y), new(x + half, y)], false); break;
            }

            using var path = made.Detach();
            Paint(canvas, path, fill, line);
        });
    }

    private static void Paint(SKCanvas canvas, SKPath path, SKColor? fill, ChartLine? line)
    {
        if (fill is { } inside)
        {
            using var paint = new SKPaint { Color = inside, IsAntialias = true };
            canvas.DrawPath(path, paint);
        }

        if (line is not null)
        {
            using var paint = Stroke(line);
            paint.StrokeCap = line.Dashes is null ? SKStrokeCap.Round : SKStrokeCap.Butt;
            canvas.DrawPath(path, paint);
        }
    }

    private void DrawPies()
    {
        var place = chart.Place is { Width: > 0.05f } own ? Part(own) : _free;
        foreach (var plot in chart.Plots)
        {
            var rings = plot.Kind == ChartKind.Pie ? plot.Series.Take(1).ToList() : [.. plot.Series];
            var labels = rings.Select(s => s.Labels ?? plot.Labels).FirstOrDefault(l => l?.Any == true);
            var outside = plot.Kind == ChartKind.Pie && labels is not null && (labels.Place == LabelPlace.OutsideEnd || (labels.Place == LabelPlace.Best && labels.Category));
            var pulled = rings.Max(r => r.Pulled);
            var edge = outside ? Math.Min(place.Width, place.Height) * 0.16f : 4;
            var radius = Math.Max(4, Math.Min(place.Width - (edge * (outside ? 3 : 2)), place.Height - (edge * 2)) / 2 / (1 + pulled));
            var hole = plot.Kind == ChartKind.Doughnut ? radius * plot.Hole : 0;
            var thick = (radius - hole) / rings.Count;
            for (var r = 0; r < rings.Count; r++)
            {
                Ring(plot, rings[r], place.MidX, place.MidY, hole + (r * thick), hole + ((r + 1) * thick), rings[r].Labels ?? plot.Labels, outside, place);
            }
        }
    }

    private void Ring(ChartPlot plot, ChartSeries series, float x, float y, float inner, float outer, ChartLabels? labels, bool outside, SKRect room)
    {
        var total = series.Values.Sum(v => Math.Abs(v ?? 0));
        if (total <= 0)
        {
            return;
        }

        var texts = new List<(IReadOnlyList<SetLine> Lines, float X, float Y)>();
        var at = plot.Start - 90d;
        for (var i = 0; i < series.Values.Count; i++)
        {
            var part = Math.Abs(series.Values[i] ?? 0) / total;
            if (part <= 0)
            {
                continue;
            }

            var sweep = (float)(part * 360);
            var middle = (at + (sweep / 2)) * Math.PI / 180;
            var (dx, dy) = ((float)Math.Cos(middle), (float)Math.Sin(middle));
            var (cx, cy) = (x + (dx * outer * series.Pulled), y + (dy * outer * series.Pulled));
            var ink = InkOf(plot, series, i);

            // A thin line keeps slices apart where the file says nothing.
            Slice(cx, cy, inner, outer, (float)at, sweep, ink.Fill, ink.Line ?? new ChartLine(chart.Back.Fill ?? SKColors.White));
            if (LabelOf(labels, series, i, part) is { } text)
            {
                var lines = Set(text, labels!.Look ?? chart.Look, outside ? Math.Max(30, (room.Width / 2) - outer) : Math.Max(20, outer * 0.9f));
                var (w, h) = (lines.Max(l => l.Width), lines.Sum(l => l.Height));
                var far = outside ? outer + 4 : inner > 0 ? (inner + outer) / 2 : outer * (labels.Place == LabelPlace.InsideEnd ? 0.78f : 0.62f);
                var (tx, ty) = (cx + (dx * far), cy + (dy * far));
                if (outside)
                {
                    (tx, ty) = (tx + (dx * w / 2), ty + (dy * h / 2));
                    tx = Math.Clamp(tx, room.Left + (w / 2), Math.Max(room.Left + (w / 2), room.Right - (w / 2)));
                }

                texts.Add((lines, tx, ty - (h / 2)));
            }

            at += sweep;
        }

        // Labels of thin slices would lie on each other.
        var taken = new List<SKRect>();
        foreach (var (lines, tx, ty) in texts)
        {
            var (w, h) = (lines.Max(l => l.Width), lines.Sum(l => l.Height));
            var box = SKRect.Create(tx - (w / 2), ty, w, h);
            for (var tries = 0; tries < 12 && outside && taken.Exists(t => t.IntersectsWith(box)); tries++)
            {
                box.Offset(0, (tx > x ? 1 : -1) * h * 0.35f);
            }

            taken.Add(box);
            Middle(lines, tx, box.Top);
        }
    }

    private void Slice(float x, float y, float inner, float outer, float start, float sweep, SKColor? fill, ChartLine line) => page.Add(canvas =>
    {
        using var made = new SKPathBuilder();
        var (big, small) = (new SKRect(x - outer, y - outer, x + outer, y + outer), new SKRect(x - inner, y - inner, x + inner, y + inner));
        if (sweep > 359.99f)
        {
            made.FillType = SKPathFillType.EvenOdd;
            made.AddOval(big);
            if (inner > 0)
            {
                made.AddOval(small);
            }
        }
        else
        {
            if (inner > 0)
            {
                made.ArcTo(small, start + sweep, -sweep, true);
            }
            else
            {
                made.MoveTo(x, y);
            }

            made.ArcTo(big, start, sweep, false);
            made.Close();
        }

        using var path = made.Detach();
        Paint(canvas, path, fill, line);
    });

    private string? LabelOf(ChartLabels? labels, ChartSeries series, int point, double part = 0)
    {
        if (labels is not null && labels.Points.TryGetValue(point, out var own))
        {
            labels = own;
        }

        if (labels is null || !labels.Any || point >= series.Values.Count || series.Values[point] is not { } value)
        {
            return null;
        }

        if (labels.Text is { Length: > 0 } typed)
        {
            return typed;
        }

        var parts = new List<string>();
        if (labels.Series)
        {
            parts.Add(NameOf(series));
        }

        if (labels.Category && point < chart.Categories.Count)
        {
            parts.Add(chart.Categories[point]);
        }

        if (labels.Value)
        {
            parts.Add(Number(value, labels.Percent && labels.Format?.Contains('%') == true ? series.Format : labels.Format ?? series.Format));
        }

        if (labels.Percent)
        {
            parts.Add(Number(part, labels.Format?.Contains('%') == true ? labels.Format : "0%"));
        }

        var text = string.Join(labels.Separator, parts);
        return text.Trim().Length == 0 ? null : text;
    }

    private string Number(double value, string? format) => NumberCode.Get(format ?? NumberCode.General).Show(value, chart.From1904, CultureInfo.CurrentCulture).Text.Trim();

    private void DrawAxesAndPoints()
    {
        _count = Math.Max(1, Math.Max(chart.Categories.Count, chart.Plots.SelectMany(p => p.Series).Max(s => (int?)s.Values.Count) ?? 1));
        _onMarks = !_lying && chart.Up.OnMarks && chart.Plots.All(p => p.Kind is ChartKind.Line or ChartKind.Area) && _count > 1;
        FitUp(_lying ? _free.Width : _free.Height);
        if (_numbers)
        {
            _across = FitAcross(_free.Width);
        }

        FitNames();
        Place();
        Box(_plot, chart.Inside);
        Grid();
        page.Clip(new SKRect(_plot.Left - 0.5f, _plot.Top - 0.5f, _plot.Right + 0.5f, _plot.Bottom + 0.5f));
        foreach (var plot in chart.Plots.Where(p => p.Kind == ChartKind.Area))
        {
            Areas(plot);
        }

        foreach (var plot in chart.Plots.Where(p => p.Kind is ChartKind.Column or ChartKind.Bar))
        {
            Columns(plot);
        }

        page.Restore();
        AxisLines();
        foreach (var plot in chart.Plots.Where(p => p.Kind is ChartKind.Line or ChartKind.Scatter or ChartKind.Bubble))
        {
            Lines(plot);
        }

        foreach (var plot in chart.Plots)
        {
            PointLabels(plot);
        }
    }

    private void FitUp(float length)
    {
        _up = Fit(chart.Plots.Where(p => !p.Second), chart.Up, length);
        _second = chart.SecondUp is { } more ? Fit(chart.Plots.Where(p => p.Second), more, length) : _up;
    }

    /// <summary>Finds the highest and lowest sums that have to fit.</summary>
    private ChartScale Fit(IEnumerable<ChartPlot> plots, ChartAxis axis, float length)
    {
        double low = double.MaxValue, high = double.MinValue;
        var (full, fromZero) = (false, false);
        foreach (var plot in plots)
        {
            fromZero |= plot.Kind is ChartKind.Column or ChartKind.Bar or ChartKind.Area;
            if (plot.Stack == ChartStack.None)
            {
                foreach (var value in plot.Series.SelectMany(s => s.Values).OfType<double>())
                {
                    (low, high) = (Math.Min(low, value), Math.Max(high, value));
                }

                continue;
            }

            full |= plot.Stack == ChartStack.Full;
            for (var i = 0; i < _count; i++)
            {
                double plus = 0, minus = 0;
                foreach (var series in plot.Series)
                {
                    var value = Stacked(plot, series, i);
                    (plus, minus) = value > 0 ? (plus + value, minus) : (plus, minus + value);
                }

                (low, high) = (Math.Min(low, minus), Math.Max(high, plus));
            }
        }

        if (low > high)
        {
            (low, high) = (0, 1);
        }

        var marks = length / (_lying ? 45 : 26);
        return full ? ChartScale.Make(axis with { Least = axis.Least ?? (low < 0 ? -1 : 0), Most = axis.Most ?? (high > 0 ? 1 : 0) }, low, high, marks, false) : ChartScale.Make(axis, low, high, marks, fromZero);
    }

    private ChartScale FitAcross(float length)
    {
        var all = chart.Plots.SelectMany(p => p.Series).SelectMany(s => s.Across.Count > 0 ? s.Across.OfType<double>() : Enumerable.Range(1, Math.Max(1, s.Values.Count)).Select(i => (double)i)).ToList();
        return ChartScale.Make(chart.Across, all.DefaultIfEmpty(0).Min(), all.DefaultIfEmpty(1).Max(), length / 45, false);
    }

    /// <summary>The value of a point in a stack; parts of 1 when the stack is always full.</summary>
    private static double Stacked(ChartPlot plot, ChartSeries series, int point)
    {
        var value = point < series.Values.Count ? series.Values[point] ?? 0 : 0;
        if (plot.Stack != ChartStack.Full)
        {
            return value;
        }

        var total = plot.Series.Sum(s => point < s.Values.Count ? Math.Abs(s.Values[point] ?? 0) : 0);
        return total == 0 ? 0 : value / total;
    }

    /// <summary>Finds the room for the points once the labels of the axes have theirs.</summary>
    private void Place()
    {
        var given = chart.Place is { Width: > 0.05f, Height: > 0.05f } own ? Part(own) : (SKRect?)null;
        if (given is { } inner && !chart.PlaceHasLabels)
        {
            _plot = inner;
        }
        else
        {
            var room = given ?? _free;
            var upWide = LabelsWide(_up, chart.Up);
            var secondWide = chart.SecondUp is { } more ? LabelsWide(_second, more) : 0;
            float left, right, top = 2, bottom = 3;
            if (_lying)
            {
                left = NamesWide(room.Width) + 6 + TitleRoom(chart.Across.Title);
                right = Math.Max(3, upWide / 2);
                var under = (upWide > 0 ? Tall(chart.Up.Look) + 5 : 3) + TitleRoom(chart.Up.Title);
                (top, bottom) = UpAtEnd() ? (under, bottom) : (top, under);
                if (chart.SecondUp is { Hidden: false } second)
                {
                    top = Math.Max(top, Tall(second.Look) + 5 + TitleRoom(second.Title));
                }
            }
            else
            {
                var side = (upWide > 0 ? upWide + 6 : 2) + TitleRoom(chart.Up.Title);
                var other = (secondWide > 0 ? secondWide + 6 : 2) + TitleRoom(chart.SecondUp?.Title);
                (left, right) = UpAtEnd() ? (other, side) : (side, other);
                top = upWide > 0 ? Tall(chart.Up.Look) / 2 : 2;
                right = Math.Max(right, _numbers ? 12 : _onMarks ? 8 : 2);
                bottom = AcrossRoom(Math.Max(10, room.Width - left - right)) + TitleRoom(chart.Across.Title);
            }

            _plot = new SKRect(room.Left + left, room.Top + top, Math.Max(room.Left + left + 10, room.Right - right), Math.Max(room.Top + top + 10, room.Bottom - bottom));
        }

        // With the real size there may be room for fewer steps.
        FitUp(_lying ? _plot.Width : _plot.Height);
        if (_numbers)
        {
            _across = FitAcross(_plot.Width);
        }
    }

    private float LabelsWide(ChartScale scale, ChartAxis axis) => axis.Hidden || axis.Labels == AxisLabels.None ? 0 : UpLabels(scale, axis).Select(l => Wide(l, axis.Look)).DefaultIfEmpty(0).Max();

    /// <summary>The widest name of a category, for lying columns.</summary>
    private float NamesWide(float width) => chart.Across.Hidden || chart.Across.Labels == AxisLabels.None ? 0 : Math.Min(width * 0.4f, chart.Categories.Take(500).Select(c => Wide(c, _names)).DefaultIfEmpty(0).Max());

    /// <summary>The axis with numbers stands on the far side when it crosses there, or when the other one runs backwards.</summary>
    private bool UpAtEnd() => chart.Up.AtEnd != (chart.Across.Reversed && !_numbers);

    private static float TitleRoom(ChartText? title) => title is null || title.Over ? 0 : new SetText(title.Pieces, Setting.Default).Lines(100_000).Sum(l => l.Height) + 4;

    private List<string> UpLabels(ChartScale scale, ChartAxis axis)
    {
        var plots = chart.Plots.Where(p => p.Second == ReferenceEquals(axis, chart.SecondUp)).ToList();
        var format = axis.Format ?? (plots.Exists(p => p.Stack == ChartStack.Full) ? "0%" : plots.SelectMany(p => p.Series).FirstOrDefault()?.Format);
        return [.. scale.Marks().Select(m => Number(m, format))];
    }

    /// <summary>Long names in big letters would leave no room for the points.</summary>
    private void FitNames()
    {
        if (_lying || _numbers || chart.Across.Hidden || chart.Categories.Count == 0)
        {
            return;
        }

        for (var i = 0; i < 6 && _names.Size > 5; i++)
        {
            var (turn, _, _) = Names(_free.Width * 0.9f);
            var longest = chart.Categories.Take(2000).Max(c => Wide(c, _names));
            if (turn == 0 || (turn == 90 ? longest : (longest + (Tall(_names) * 0.8f)) * 0.71f) <= MostNames)
            {
                return;
            }

            _names = _names with { Size = _names.Size * 0.88f };
        }
    }

    /// <summary>How far down names may reach. A plot with a place of its own leaves what is under it.</summary>
    private float MostNames => chart is { Place: { Width: > 0.05f, Height: > 0.05f } own, PlaceHasLabels: false } ? Math.Max(12, area.Bottom - Part(own).Bottom - 6) : area.Height * 0.3f;

    /// <summary>The text cut off with dots where it gets too long.</summary>
    private SetLine Short(string text, float most)
    {
        var line = Set(text, _names)[0];
        if (line.Width <= most)
        {
            return line;
        }

        var keep = Math.Clamp((int)(text.Length * most / line.Width), 1, text.Length);
        for (; keep > 1; keep--)
        {
            line = Set(text[..(keep - (char.IsHighSurrogate(text[keep - 1]) ? 1 : 0))].TrimEnd() + "\u2026", _names)[0];
            if (line.Width <= most)
            {
                break;
            }
        }

        return line;
    }

    private float AcrossRoom(float width)
    {
        if (chart.Across.Hidden || chart.Across.Labels == AxisLabels.None)
        {
            return 3;
        }

        var tall = Tall(_names);
        if (_numbers || chart.Categories.Count == 0)
        {
            return tall + 5;
        }

        var (turn, lines, _) = Names(width);
        var longest = chart.Categories.Take(2000).Max(c => Wide(c, _names));
        var height = turn == 0 ? lines * tall : turn == 90 ? longest : (longest + tall) * 0.71f;
        return Math.Min(height, turn == 0 ? area.Height * 0.4f : MostNames + 4) + 5 + (chart.Groups.Count * (tall + 2));
    }

    /// <summary>How the names under the axis fit: next to each other, on several lines, slanted or upright; and one of how many is shown.</summary>
    private (int Turn, int Lines, int Every) Names(float width)
    {
        var look = _names;
        var step = width / Math.Max(1, _onMarks ? _count - 1 : _count);
        var tall = Tall(look);
        if (chart.Across.Turn is { } asked && Math.Abs(asked) > 1)
        {
            return (Math.Abs(asked) > 67 ? 90 : 45, 1, chart.Across.Every ?? Math.Max(1, (int)Math.Ceiling(tall / step)));
        }

        var every = chart.Across.Every ?? 1;
        var names = chart.Categories.Where((_, i) => i % every == 0).Take(2000).ToList();
        var longest = names.Select(c => Wide(c, look)).DefaultIfEmpty(0).Max();
        if (longest + 4 <= step * every)
        {
            return (0, 1, every);
        }

        var words = names.SelectMany(n => n.Split(' ', '\n')).Select(w => Wide(w, look)).DefaultIfEmpty(0).Max();
        if (words + 2 <= step * every && names.Max(n => Set(n, look, (step * every) - 2).Count) is <= 4 and var lines)
        {
            return (0, lines, every);
        }

        // Many numbers and dates are shown less often; names are turned so all can be read.
        var fewer = (int)Math.Ceiling((longest + 6) / step);
        if (chart.Across.Every is null && (chart.Across.Turn is not null || (step * 2 < longest && names.TrueForAll(n => n.Length > 0 && (char.IsAsciiDigit(n[0]) || n[0] == '-')))))
        {
            return (0, 1, fewer);
        }

        return (step * every < tall * 1.2f ? 90 : 45, 1, Math.Max(every, (int)Math.Ceiling(tall * 0.95f / step)));
    }

    private float Y(double value, bool second = false) => _plot.Bottom - ((second ? _second : _up).Part(value) * _plot.Height);

    private float X(double value, bool second = false) => _plot.Left + ((second ? _second : _up).Part(value) * _plot.Width);

    /// <summary>Where a category is along its axis, as a part of 1. Lying charts start at the bottom.</summary>
    private float Along(double place)
    {
        var part = (float)(_onMarks ? place / (_count - 1) : (place + 0.5) / _count);
        return chart.Across.Reversed ? 1 - part : part;
    }

    private void Grid()
    {
        if (chart.Up.Grid is { } grid)
        {
            foreach (var mark in _up.Marks())
            {
                var at = _lying ? X(mark) : Y(mark);
                Cross(grid, at, _lying);
            }
        }

        if (chart.Across.Grid is { } other)
        {
            var parts = _numbers ? _across.Marks().Select(m => _across.Part(m))
                : Enumerable.Range(0, _count + 1).Where(i => i % ((_count / 100) + 1) == 0).Select(i => _onMarks ? Math.Min(1, i / (float)(_count - 1)) : i / (float)_count);
            foreach (var part in parts)
            {
                Cross(other, _lying ? _plot.Bottom - (part * _plot.Height) : _plot.Left + (part * _plot.Width), !_lying);
            }
        }

        void Cross(ChartLine line, float at, bool upright) => Line(line, upright ? at : _plot.Left, upright ? _plot.Top : at, upright ? at : _plot.Right, upright ? _plot.Bottom : at);
    }

    private void AxisLines()
    {
        UpAxis(_up, chart.Up, UpAtEnd());
        if (chart.SecondUp is { } second)
        {
            UpAxis(_second, second, !UpAtEnd());
        }

        if (chart.Across.Hidden)
        {
            return;
        }

        // The axis with names lies where the numbers are 0, if that can be seen.
        var zero = Math.Clamp(chart.Up.CrossAt ?? 0, _up.Low, _up.High);
        if (_lying)
        {
            NamesBeside(X(zero));
        }
        else
        {
            NamesBelow(Y(zero), _up.Reversed && zero == _up.Low);
        }
    }

    private void NamesBeside(float x)
    {
        var axis = chart.Across;
        Line(axis.Line, x, _plot.Top, x, _plot.Bottom);
        if (axis.Title is { } title)
        {
            Sideways(title, Math.Max(area.Left + 2, _plot.Left - NamesWide(area.Width) - 6 - TitleRoom(title)), _plot.MidY);
        }

        if (axis.Labels == AxisLabels.None)
        {
            return;
        }

        var every = axis.Every ?? Math.Max(1, (int)Math.Ceiling(Tall(_names) * 0.8f / (_plot.Height / _count)));
        var high = axis.Labels == AxisLabels.High;
        var from = high ? _plot.Right : axis.Labels == AxisLabels.Low ? _plot.Left : x;
        for (var i = 0; i < Math.Min(_count, chart.Categories.Count); i += every)
        {
            var lines = Set(chart.Categories[i], _names, Math.Max(20, high ? area.Right - from - 4 : from - area.Left - 6));
            var y = _plot.Bottom - (Along(i) * _plot.Height) - (lines.Sum(l => l.Height) / 2);
            foreach (var line in lines)
            {
                line.Draw(page, (high ? from + 4 : from - 4 - line.Width) - line.Left, y);
                y += line.Height;
            }
        }
    }

    private void NamesBelow(float level, bool atTop)
    {
        var axis = chart.Across;
        var look = _names;
        Line(axis.Line, _plot.Left, level, _plot.Right, level);
        var above = _plot.Top - Tall(look) - 2;
        var top = axis.Labels == AxisLabels.High || (atTop && axis.Labels == AxisLabels.NextTo) ? above : (axis.Labels == AxisLabels.Low ? _plot.Bottom : level) + 4;
        var end = top;
        if (axis.Labels == AxisLabels.None)
        {
            end = _plot.Bottom;
        }
        else if (_numbers)
        {
            foreach (var mark in _across.Marks())
            {
                var x = _plot.Left + (_across.Part(mark) * _plot.Width);
                if (axis.Ticks)
                {
                    Line(axis.Line, x, level, x, level + TickSize);
                }

                end = Middle(Set(Number(mark, axis.Format), look), x, top);
            }
        }
        else
        {
            end = Names(top, level);
            foreach (var group in chart.Groups)
            {
                for (var i = 0; i < group.Count && group[i].Start < _count; i++)
                {
                    var next = i + 1 < group.Count ? Math.Min(group[i + 1].Start, _count) : _count;
                    var (x1, x2) = (_plot.Left + (group[i].Start * _plot.Width / _count), _plot.Left + (next * _plot.Width / _count));
                    Middle([Set(group[i].Name, look)[0]], (x1 + x2) / 2, end + 2);
                    Line(axis.Line, x1, level, x1, end + Tall(look) + 2);
                    Line(axis.Line, x2, level, x2, end + Tall(look) + 2);
                }

                end += Tall(look) + 2;
            }
        }

        if (axis.Title is { } title)
        {
            Middle(new SetText(title.Pieces, Setting.Default).Lines(Math.Max(50, _plot.Width)), _plot.MidX, Math.Max(end, _plot.Bottom) + 3);
        }
    }

    /// <returns>Where the names end.</returns>
    private float Names(float top, float level)
    {
        var axis = chart.Across;
        var (turn, _, every) = Names(_plot.Width);
        var step = _plot.Width / Math.Max(1, _onMarks ? _count - 1 : _count);
        var most = area.Height * 0.4f;
        var end = top;
        for (var i = 0; axis.Ticks && _count <= 200 && i <= (_onMarks ? _count - 1 : _count); i += every)
        {
            Line(axis.Line, _plot.Left + (i * step), level, _plot.Left + (i * step), level + TickSize);
        }

        for (var i = 0; i < Math.Min(_count, chart.Categories.Count); i += every)
        {
            var x = _plot.Left + (Along(i) * _plot.Width);
            if (turn == 0)
            {
                var lines = Set(chart.Categories[i], _names, Math.Max(10, (step * every) - 2));
                end = Math.Max(end, Middle(lines.Count <= 4 ? lines : Set(chart.Categories[i], _names), x, top));
                continue;
            }

            // Turned names end under their mark when they are read upwards, and start there otherwise.
            var upward = axis.Turn is null or > 0;
            var side = upward ? x - area.Left - 2 : area.Right - x - 2;
            var line = Short(chart.Categories[i], turn == 90 ? MostNames : Math.Min(MostNames, side) / 0.71f);
            page.Save(SKMatrix.CreateRotationDegrees(upward ? -turn : turn, x, top));
            line.Draw(page, x + (upward ? -line.Width : 0) - line.Left, top - (line.Height * (turn == 90 ? 0.5f : 0.2f)));
            page.Restore();
            end = Math.Max(end, top + Math.Min(most, turn == 90 ? line.Width : (line.Width + line.Height) * 0.71f));
        }

        return end;
    }

    private void Line(ChartLine? line, float x1, float y1, float x2, float y2)
    {
        if (line is not null)
        {
            page.Line(x1, y1, x2, y2, line.Thick, line.Color, line.Dashes);
        }
    }

    private void UpAxis(ChartScale scale, ChartAxis axis, bool far)
    {
        if (axis.Hidden)
        {
            return;
        }

        var labels = axis.Labels == AxisLabels.None ? null : UpLabels(scale, axis);
        var marks = scale.Marks().ToList();
        if (_lying)
        {
            var y = far ? _plot.Top : _plot.Bottom;
            var tall = Tall(axis.Look);
            var high = axis.Labels == AxisLabels.High || (far && axis.Labels != AxisLabels.Low);
            var top = high ? _plot.Top - tall - 4 : _plot.Bottom + 4;
            Line(axis.Line, _plot.Left, y, _plot.Right, y);
            for (var i = 0; i < marks.Count; i++)
            {
                var x = _plot.Left + (scale.Part(marks[i]) * _plot.Width);
                if (axis.Ticks)
                {
                    Line(axis.Line, x, y, x, y + (far ? -TickSize : TickSize));
                }

                if (labels is not null)
                {
                    Middle(Set(labels[i], axis.Look), x, top);
                }
            }

            if (axis.Title is { } title)
            {
                var lines = new SetText(title.Pieces, Setting.Default).Lines(Math.Max(50, _plot.Width));
                Middle(lines, _plot.MidX, high ? top - lines.Sum(l => l.Height) - 2 : top + (labels is null ? 0 : tall) + 2);
            }

            return;
        }

        var at = far ? _plot.Right : _numbers ? _plot.Left + (_across.Part(Math.Clamp(chart.Across.CrossAt ?? 0, _across.Low, _across.High)) * _plot.Width) : _plot.Left;
        Line(axis.Line, at, _plot.Top, at, _plot.Bottom);
        var toRight = axis.Labels == AxisLabels.High || (axis.Labels == AxisLabels.NextTo && far);
        var from = axis.Labels switch { AxisLabels.Low => _plot.Left, AxisLabels.High => _plot.Right, _ => at };
        var wide = 0f;
        for (var i = 0; i < marks.Count; i++)
        {
            var y = _plot.Bottom - (scale.Part(marks[i]) * _plot.Height);
            if (axis.Ticks)
            {
                Line(axis.Line, at, y, at + (far ? TickSize : -TickSize), y);
            }

            if (labels is not null && Set(labels[i], axis.Look) is [var line, ..])
            {
                line.Draw(page, (toRight ? from + 5 : from - 5 - line.Width) - line.Left, y - (line.Height / 2));
                wide = Math.Max(wide, line.Width + 5);
            }
        }

        if (axis.Title is { } name)
        {
            var tall = TitleRoom(name);
            Sideways(name, toRight ? Math.Min(area.Right - tall, from + wide + 3) : Math.Max(area.Left + 2, from - wide - tall), _plot.MidY);
        }
    }

    /// <summary>A title that is read from the bottom to the top.</summary>
    private void Sideways(ChartText title, float left, float middle)
    {
        page.Save(SKMatrix.CreateRotationDegrees(-90, left, middle));
        Middle(new SetText(title.Pieces, Setting.Default).Lines(Math.Max(50, _plot.Height)), left, middle);
        page.Restore();
    }

    private void Areas(ChartPlot plot)
    {
        var below = new double[_count];
        foreach (var series in plot.Series)
        {
            var (points, back) = (new SKPoint[_count], new SKPoint[_count]);
            for (var i = 0; i < _count; i++)
            {
                var stacked = plot.Stack != ChartStack.None;
                var value = stacked ? below[i] + Stacked(plot, series, i) : i < series.Values.Count ? series.Values[i] ?? 0 : 0;
                var x = _plot.Left + (Along(i) * _plot.Width);
                points[i] = new SKPoint(x, Y(value, plot.Second));
                back[_count - 1 - i] = new SKPoint(x, Y(stacked ? below[i] : 0, plot.Second));
                below[i] = value;
            }

            var ink = InkOf(plot, series, -1);
            page.Add(canvas =>
            {
                using var made = new SKPathBuilder();
                made.AddPoly([.. points, .. back], true);
                using var path = made.Detach();
                Paint(canvas, path, ink.Fill, ink.Line);
            });
        }
    }

    /// <summary>The box of a column.</summary>
    /// <param name="plus">How high each stack is already; it grows with every call.</param>
    private SKRect? Column(ChartPlot plot, int index, int point, double[] plus, double[] minus)
    {
        var series = plot.Series[index];
        if (point >= series.Values.Count || series.Values[point] is not { } value)
        {
            return null;
        }

        // Columns share what the gap leaves, and overlap by a part of their width.
        var stacked = plot.Stack != ChartStack.None;
        var many = stacked ? 1 : plot.Series.Count;
        var overlap = stacked ? 1 : plot.Overlap;
        var band = (_lying ? _plot.Height : _plot.Width) / _count;
        var thick = band / Math.Max(0.1f, many - ((many - 1) * overlap) + plot.Gap);
        var start = (thick * plot.Gap / 2) + ((stacked ? 0 : index) * thick * (1 - overlap));
        var along = chart.Across.Reversed ? ((_count - point) * band) - start - thick : (point * band) + start;

        double from, to;
        if (stacked)
        {
            var part = Stacked(plot, series, point);
            var sums = part >= 0 ? plus : minus;
            (from, to) = (sums[point], sums[point] + part);
            sums[point] = to;
        }
        else
        {
            var scale = plot.Second ? _second : _up;
            (from, to) = (Math.Clamp(chart.Up.CrossAt ?? 0, scale.Low, scale.High), value);
        }

        if (_lying)
        {
            var (x1, x2) = (X(from, plot.Second), X(to, plot.Second));
            return new SKRect(Math.Min(x1, x2), _plot.Bottom - along - thick, Math.Max(x1, x2), _plot.Bottom - along);
        }

        var (y1, y2) = (Y(from, plot.Second), Y(to, plot.Second));
        return new SKRect(_plot.Left + along, Math.Min(y1, y2), _plot.Left + along + thick, Math.Max(y1, y2));
    }

    private void Columns(ChartPlot plot)
    {
        var (plus, minus) = (new double[_count], new double[_count]);
        var boxes = new List<(SKRect Box, ChartInk Ink)>();
        for (var s = 0; s < plot.Series.Count; s++)
        {
            for (var i = 0; i < _count; i++)
            {
                if (Column(plot, s, i, plus, minus) is { } box)
                {
                    boxes.Add((box, InkOf(plot, plot.Series[s], i)));
                }
            }
        }

        page.Add(canvas =>
        {
            foreach (var (box, ink) in boxes)
            {
                if (ink.Fill is { } fill)
                {
                    using var paint = new SKPaint { Color = fill, IsAntialias = true };
                    canvas.DrawRect(box, paint);
                }

                if (ink.Line is { } line)
                {
                    using var paint = Stroke(line);
                    canvas.DrawRect(box, paint);
                }
            }
        });
    }

    /// <summary>Where a point of a line is; null when it is missing.</summary>
    private SKPoint? Point(ChartPlot plot, int index, int point, double[]? sums)
    {
        var series = plot.Series[index];
        var value = point < series.Values.Count ? series.Values[point] : null;
        value ??= chart.GapsAreZero && plot.Kind == ChartKind.Line ? 0 : null;
        if (value is null)
        {
            return null;
        }

        if (sums is not null)
        {
            value = sums[point] += Stacked(plot, series, point);
        }

        if (plot.Kind == ChartKind.Line)
        {
            return new SKPoint(_plot.Left + (Along(point) * _plot.Width), Y(value.Value, plot.Second));
        }

        var x = series.Across.Count == 0 ? point + 1 : point < series.Across.Count ? series.Across[point] : null;
        return x is null ? null : new SKPoint(_plot.Left + (_across.Part(x.Value) * _plot.Width), Y(value.Value, plot.Second));
    }

    private void Lines(ChartPlot plot)
    {
        var sums = plot.Stack == ChartStack.None ? null : new double[_count];
        var all = plot.Series.Select((s, n) => Enumerable.Range(0, plot.Kind == ChartKind.Line ? _count : s.Values.Count).Select(i => Point(plot, n, i, sums)).ToList()).ToList();
        for (var i = 0; plot.HighLow is not null && plot.Kind == ChartKind.Line && i < _count; i++)
        {
            var here = all.Select(p => p[i]).OfType<SKPoint>().ToList();
            if (here.Count > 1)
            {
                Line(plot.HighLow, here[0].X, here.Min(p => p.Y), here[0].X, here.Max(p => p.Y));
            }
        }

        var largest = plot.Series.SelectMany(s => s.Sizes).OfType<double>().Select(Math.Abs).DefaultIfEmpty(1).Max();
        for (var n = 0; n < plot.Series.Count; n++)
        {
            var series = plot.Series[n];
            if (plot.Kind != ChartKind.Bubble && LineOf(plot, series) is { } line)
            {
                var parts = new List<List<SKPoint>> { new() };
                foreach (var point in all[n])
                {
                    if (point is { } at)
                    {
                        parts[^1].Add(at);
                    }
                    else if (!chart.GapsAreJoined && parts[^1].Count > 0)
                    {
                        parts.Add([]);
                    }
                }

                page.Clip(new SKRect(_plot.Left - 3, _plot.Top - 3, _plot.Right + 3, _plot.Bottom + 3));
                foreach (var part in parts.Where(p => p.Count > 1))
                {
                    Curve(part, line, series.Smooth);
                }

                page.Restore();
            }

            var marker = plot.Kind == ChartKind.Bubble ? null : MarkerOf(plot, series, n);
            for (var i = 0; i < all[n].Count; i++)
            {
                if (all[n][i] is not { } at || at.X < _plot.Left - 1 || at.X > _plot.Right + 1 || at.Y < _plot.Top - 1 || at.Y > _plot.Bottom + 1)
                {
                    continue;
                }

                if (plot.Kind == ChartKind.Bubble)
                {
                    // The area says how much, not the width.
                    var share = Math.Sqrt(Math.Abs(i < series.Sizes.Count ? series.Sizes[i] ?? 0 : largest) / Math.Max(1e-300, largest));
                    var ink = InkOf(plot, series, i);
                    Marker(new ChartMarker(MarkerKind.Circle, (float)share * Math.Min(_plot.Width, _plot.Height) * 0.25f * plot.BubbleScale, ink), at.X, at.Y, ink.Fill ?? chart.ColorOf(series.Number));
                }
                else if (marker is not null)
                {
                    Marker(marker, at.X, at.Y, series.Points.GetValueOrDefault(i)?.Fill ?? SeriesColor(plot, series));
                }
            }
        }
    }

    private void Curve(List<SKPoint> points, ChartLine line, bool smooth, bool closed = false, SKColor? fill = null) => page.Add(canvas =>
    {
        using var made = new SKPathBuilder();
        made.MoveTo(points[0]);
        for (var i = 1; i < points.Count; i++)
        {
            if (!smooth)
            {
                made.LineTo(points[i]);
                continue;
            }

            // Through all points, bending the way their neighbours lie.
            var (a, b, c, d) = (points[Math.Max(0, i - 2)], points[i - 1], points[i], points[Math.Min(points.Count - 1, i + 1)]);
            made.CubicTo(new SKPoint(b.X + ((c.X - a.X) / 6), b.Y + ((c.Y - a.Y) / 6)), new SKPoint(c.X - ((d.X - b.X) / 6), c.Y - ((d.Y - b.Y) / 6)), c);
        }

        if (closed)
        {
            made.Close();
        }

        using var path = made.Detach();
        Paint(canvas, path, fill, line);
    });

    private void PointLabels(ChartPlot plot)
    {
        if (plot.Labels is null && plot.Series.All(s => s.Labels is null))
        {
            return;
        }

        var (plus, minus) = (new double[_count], new double[_count]);
        var sums = plot.Stack == ChartStack.None ? null : new double[_count];
        for (var n = 0; n < plot.Series.Count; n++)
        {
            var series = plot.Series[n];
            var labels = series.Labels ?? plot.Labels;
            for (var i = 0; i < _count; i++)
            {
                // Also without a label, as the next one of a stack lies on top.
                var box = plot.Kind switch
                {
                    ChartKind.Column or ChartKind.Bar => Column(plot, n, i, plus, minus),
                    ChartKind.Area => AreaPoint(plot, series, i, plus),
                    _ => Point(plot, n, i, sums) is { } at ? new SKRect(at.X, at.Y, at.X, at.Y) : null,
                };
                if (box is { } place && LabelOf(labels, series, i) is { } text)
                {
                    PutLabel(text, labels!.Points.GetValueOrDefault(i) ?? labels, plot, place, series.Values[i] < 0);
                }
            }
        }
    }

    /// <summary>The middle of an area at a point.</summary>
    private SKRect AreaPoint(ChartPlot plot, ChartSeries series, int point, double[] below)
    {
        var from = plot.Stack == ChartStack.None ? 0 : below[point];
        var value = Stacked(plot, series, point);
        below[point] += value;
        var (x, y) = (_plot.Left + (Along(point) * _plot.Width), Y(from + (value / 2), plot.Second));
        return new SKRect(x, y, x, y);
    }

    private void PutLabel(string text, ChartLabels labels, ChartPlot plot, SKRect box, bool negative)
    {
        var lines = Set(text, labels.Look ?? chart.Look, Math.Max(40, area.Width / 3));
        var (w, h) = (lines.Max(l => l.Width), lines.Sum(l => l.Height));
        var column = plot.Kind is ChartKind.Column or ChartKind.Bar;
        var where = labels.Place != LabelPlace.Best ? labels.Place
            : column ? plot.Stack == ChartStack.None ? LabelPlace.OutsideEnd : LabelPlace.Center
            : plot.Kind is ChartKind.Bubble or ChartKind.Area ? LabelPlace.Center : LabelPlace.Right;
        var (x, y) = (box.MidX, box.MidY - (h / 2));
        if (column && _lying)
        {
            x = where switch
            {
                LabelPlace.OutsideEnd => negative ? box.Left - 3 - (w / 2) : box.Right + 3 + (w / 2),
                LabelPlace.InsideEnd => negative ? box.Left + 3 + (w / 2) : box.Right - 3 - (w / 2),
                LabelPlace.InsideBase => negative ? box.Right - 3 - (w / 2) : box.Left + 3 + (w / 2),
                _ => x,
            };
        }
        else if (column)
        {
            y = where switch
            {
                LabelPlace.OutsideEnd => negative ? box.Bottom + 1 : box.Top - h - 1,
                LabelPlace.InsideEnd => negative ? box.Bottom - h - 1 : box.Top + 1,
                LabelPlace.InsideBase => negative ? box.Top + 1 : box.Bottom - h - 1,
                _ => y,
            };
        }
        else
        {
            (x, y) = where switch
            {
                LabelPlace.Above or LabelPlace.OutsideEnd => (x, box.Top - h - 4),
                LabelPlace.Below => (x, box.Bottom + 4),
                LabelPlace.Left => (box.Left - 5 - (w / 2), y),
                LabelPlace.Right => (box.Right + 5 + (w / 2), y),
                _ => (x, y),
            };
        }

        Middle(lines, Math.Clamp(x, area.Left + (w / 2), Math.Max(area.Left + (w / 2), area.Right - (w / 2))), Math.Clamp(y, area.Top, Math.Max(area.Top, area.Bottom - h)));
    }

    private void DrawRadar()
    {
        var plots = chart.Plots.Where(p => p.Kind == ChartKind.Radar).ToList();
        _count = Math.Max(3, Math.Max(chart.Categories.Count, plots.SelectMany(p => p.Series).Max(s => (int?)s.Values.Count) ?? 3));
        var look = chart.Across.Look;
        var place = chart.Place is { Width: > 0.05f } own ? Part(own) : _free;
        var radius = Math.Max(5, Math.Min((place.Width / 2) - NamesWide(place.Width * 0.6f) - 6, (place.Height / 2) - Tall(look) - 4));
        var (x, y) = (place.MidX, place.MidY);
        _up = Fit(plots, chart.Up, radius);
        SKPoint At(int i, float part) => new(x + (MathF.Sin(i * MathF.Tau / _count) * radius * part), y - (MathF.Cos(i * MathF.Tau / _count) * radius * part));
        var grid = chart.Up.Grid ?? new ChartLine(new SKColor(0xD9, 0xD9, 0xD9));
        foreach (var mark in _up.Marks())
        {
            Curve([.. Enumerable.Range(0, _count).Select(i => At(i, _up.Part(mark)))], grid, false, true);
        }

        for (var i = 0; i < _count; i++)
        {
            var end = At(i, 1);
            Line(grid, x, y, end.X, end.Y);
            if (i < chart.Categories.Count && chart.Across.Labels != AxisLabels.None && !chart.Across.Hidden)
            {
                var line = Set(chart.Categories[i], look)[0];
                var (sin, cos) = (MathF.Sin(i * MathF.Tau / _count), MathF.Cos(i * MathF.Tau / _count));
                Middle([line], end.X + (sin * ((line.Width / 2) + 5)), end.Y - (cos * ((line.Height / 2) + 2)) - (line.Height / 2));
            }
        }

        foreach (var plot in plots)
        {
            for (var n = 0; n < plot.Series.Count; n++)
            {
                var series = plot.Series[n];
                var points = Enumerable.Range(0, _count).Select(i => At(i, _up.Part(i < series.Values.Count ? series.Values[i] ?? _up.Low : _up.Low))).ToList();
                if ((plot.Filled ? series.Ink.Line ?? new ChartLine(SeriesColor(plot, series)) : LineOf(plot, series)) is { } line)
                {
                    Curve(points, line, false, true, plot.Filled ? InkOf(plot, series, -1).Fill : null);
                }

                if (MarkerOf(plot, series, n) is { } marker)
                {
                    points.ForEach(p => Marker(marker, p.X, p.Y, SeriesColor(plot, series)));
                }
            }
        }

        if (!chart.Up.Hidden && chart.Up.Labels != AxisLabels.None)
        {
            foreach (var (mark, label) in _up.Marks().Zip(UpLabels(_up, chart.Up)))
            {
                var line = Set(label, chart.Up.Look)[0];
                line.Draw(page, x - 4 - line.Width - line.Left, y - (_up.Part(mark) * radius) - (line.Height / 2));
            }
        }
    }
}

/// <summary>Values on an axis, with round numbers at its marks.</summary>
internal sealed record ChartScale(double Low, double High, double Step, bool Reversed, double Log)
{
    public static readonly ChartScale One = new(0, 1, 1, false, 0);

    /// <param name="marks">How many there is room for.</param>
    /// <param name="fromZero">Columns and areas mislead when they don't start at 0.</param>
    public static ChartScale Make(ChartAxis axis, double least, double most, float marks, bool fromZero)
    {
        marks = Math.Clamp(marks, 2, 11);
        if (axis.Log > 1)
        {
            var from = axis.Least is { } l and > 0 ? l : Math.Pow(axis.Log, Math.Floor(Math.Log(least > 0 ? least : 1, axis.Log)));
            var to = axis.Most is { } m && m > from ? m : Math.Pow(axis.Log, Math.Ceiling(Math.Log(Math.Max(most, from * axis.Log), axis.Log) - 1e-9));
            return new ChartScale(from, to, 1, axis.Reversed, axis.Log);
        }

        // As in Excel: an axis starts at 0 unless all numbers lie close together far from it.
        var range = most - least;
        double low, high;
        if (least >= 0)
        {
            low = range == 0 || fromZero || range / most > 1 / 6d ? 0 : least - (range / 2);
            high = most + (0.05 * (most - low));
        }
        else if (most <= 0)
        {
            high = range == 0 || fromZero || range / -least > 1 / 6d ? 0 : most + (range / 2);
            low = least - (0.05 * (high - least));
        }
        else
        {
            (low, high) = (least - (0.05 * range), most + (0.05 * range));
        }

        (low, high) = (axis.Least ?? low, axis.Most ?? high);
        if (!(high > low))
        {
            high = low + Math.Max(1, Math.Abs(low) * 0.1);
        }

        var step = axis.Step is { } given && (high - low) / given < 500 ? given : Round((high - low) / marks);
        return new ChartScale(axis.Least ?? (Math.Floor((low / step) + 1e-9) * step), axis.Most ?? (Math.Ceiling((high / step) - 1e-9) * step), step, axis.Reversed, 0);
    }

    /// <summary>1, 2, 5 or 10 times a power of ten, at least as large as this.</summary>
    private static double Round(double step)
    {
        var power = Math.Pow(10, Math.Floor(Math.Log10(step)));
        var digit = step / power;
        return power * (digit <= 1.0001 ? 1 : digit <= 2.0001 ? 2 : digit <= 5.0001 ? 5 : 10);
    }

    /// <summary>Where a value is between the lowest and the highest, 0 to 1.</summary>
    public float Part(double value)
    {
        var part = Log > 1 ? Math.Log(Math.Max(value, Low * 1e-9) / Low) / Math.Log(High / Low) : (value - Low) / (High - Low);
        return (float)Math.Clamp(Reversed ? 1 - part : part, -10, 10);
    }

    public IEnumerable<double> Marks()
    {
        if (Log > 1)
        {
            for (var mark = Low; mark <= High * 1.0001; mark *= Log)
            {
                yield return mark;
            }

            yield break;
        }

        for (var i = 0; i < 1000 && Low + (i * Step) <= High + (Step * 1e-6); i++)
        {
            // 0.1 + 0.2 isn't 0.3 for a computer.
            var mark = Low + (i * Step);
            yield return Math.Abs(mark) < Step * 1e-9 ? 0 : Math.Round(mark, Math.Clamp(6 - (int)Math.Floor(Math.Log10(Step)), 0, 15));
        }
    }
}
