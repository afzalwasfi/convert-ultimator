using System.Globalization;
using ConvertUltimator.Core.Converters.Documents.Layout;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Sheets;

/// <summary>Decides for each cell what conditional formatting makes of it.</summary>
internal sealed class RuleBook
{
    private readonly WorkSheet _sheet;
    private readonly List<Rule> _rules;
    private readonly FormulaMath _math;
    private readonly Dictionary<Rule, Facts> _facts = [];
    private readonly int _first = int.MaxValue;
    private readonly int _last = -1;

    public RuleBook(Workbook book, WorkSheet sheet)
    {
        _sheet = sheet;
        _rules = [.. sheet.Rules.OrderBy(r => r.Priority)];
        _math = new FormulaMath(book, DateTime.Now);
        foreach (var area in _rules.SelectMany(r => r.Areas))
        {
            (_first, _last) = (Math.Min(_first, area.Row), Math.Max(_last, area.LastRow));
        }
    }

    public bool Covers(int row) => row >= _first && row <= _last;

    public (CellStyle Style, CellExtra? Extra) Apply(int row, int column, SheetCell cell, CellStyle style)
    {
        StylePatch? patch = null;
        CellExtra? extra = null;
        foreach (var rule in _rules)
        {
            if (!Within(rule, row, column))
            {
                continue;
            }

            if (rule.Kind is RuleKind.Scale or RuleKind.Bar or RuleKind.Icons)
            {
                if (cell.Kind == CellKind.Number)
                {
                    Measure(rule, cell.Number, ref patch, ref extra);
                }

                continue;
            }

            if (Holds(rule, row, column, cell))
            {
                patch = rule.Patch is null ? patch : patch is null ? rule.Patch : patch.Over(rule.Patch);
                if (rule.Stop)
                {
                    break;
                }
            }
        }

        return (patch?.Apply(style) ?? style, extra);
    }

    private static bool Within(Rule rule, int row, int column)
    {
        foreach (var area in rule.Areas)
        {
            if (area.Has(row, column))
            {
                return true;
            }
        }

        return false;
    }

    private bool Holds(Rule rule, int row, int column, in SheetCell cell)
    {
        var blank = cell.Kind == CellKind.Empty || (cell.Kind == CellKind.Text && cell.Text.Length == 0);
        switch (rule.Kind)
        {
            case RuleKind.Formula: return FormulaMath.IsTrue(Work(rule, 0, row, column));
            case RuleKind.Compare:
                var own = FormulaMath.Value(cell);
                var other = Work(rule, 0, row, column);
                if (own is FormulaError || other is FormulaError || (blank && other is null && rule.Operator != "equal"))
                {
                    return false;
                }

                if (rule.Operator is "between" or "notBetween")
                {
                    var end = Work(rule, 1, row, column);
                    if (end is FormulaError)
                    {
                        return false;
                    }

                    var (low, high) = FormulaMath.Compare(other, end) > 0 ? (end, other) : (other, end);
                    return (FormulaMath.Compare(own, low) >= 0 && FormulaMath.Compare(own, high) <= 0) == (rule.Operator == "between");
                }

                var order = FormulaMath.Compare(own, other);
                return rule.Operator switch
                {
                    "equal" => order == 0,
                    "notEqual" => order != 0,
                    "lessThan" => order < 0,
                    "lessThanOrEqual" => order <= 0,
                    "greaterThan" => order > 0,
                    "greaterThanOrEqual" => order >= 0,
                    _ => false,
                };
            case RuleKind.Contains or RuleKind.ContainsNot or RuleKind.Begins or RuleKind.Ends:
                // The text may be written out or come from another cell, which only the formula knows.
                if (rule.Formulas.Count > 0 && Work(rule, 0, row, column) is bool known)
                {
                    return known;
                }

                var text = cell.Kind == CellKind.Number ? NumberCode.Usual(cell.Number, CultureInfo.InvariantCulture) : cell.Text;
                var wanted = rule.Text ?? string.Empty;
                return wanted.Length > 0 && rule.Kind switch
                {
                    RuleKind.Contains => text.Contains(wanted, StringComparison.OrdinalIgnoreCase),
                    RuleKind.ContainsNot => !text.Contains(wanted, StringComparison.OrdinalIgnoreCase),
                    RuleKind.Begins => text.StartsWith(wanted, StringComparison.OrdinalIgnoreCase),
                    _ => text.EndsWith(wanted, StringComparison.OrdinalIgnoreCase),
                };
            case RuleKind.Blank: return blank || (cell.Kind == CellKind.Text && string.IsNullOrWhiteSpace(cell.Text));
            case RuleKind.NotBlank: return !blank && !(cell.Kind == CellKind.Text && string.IsNullOrWhiteSpace(cell.Text));
            case RuleKind.Errors: return cell.Kind == CellKind.Error;
            case RuleKind.NoErrors: return cell.Kind != CellKind.Error;
            case RuleKind.Double or RuleKind.Unique:
                return !blank && Know(rule).Times.GetValueOrDefault(Key(cell)) > 1 == (rule.Kind == RuleKind.Double);
            case RuleKind.Top when cell.Kind == CellKind.Number:
                var sorted = Know(rule).Sorted;
                var many = rule.Percent ? Math.Max(1, (int)(sorted.Length * Math.Min(100, rule.Rank) / 100L)) : Math.Min(rule.Rank, sorted.Length);
                return many > 0 && (rule.Low ? cell.Number <= sorted[many - 1] : cell.Number >= sorted[^many]);
            case RuleKind.Average when cell.Kind == CellKind.Number:
                var facts = Know(rule);
                var limit = facts.Mean + (rule.Deviations * facts.Deviation * (rule.Low ? -1 : 1));
                return rule.Low ? cell.Number < limit || (rule.OrEqual && cell.Number == limit) : cell.Number > limit || (rule.OrEqual && cell.Number == limit);
            default: return false;
        }
    }

    private object? Work(Rule rule, int which, int row, int column)
    {
        if (which >= rule.Formulas.Count)
        {
            return FormulaError.Unknown;
        }

        // Relative places count from the first cell the rule covers.
        var facts = Know(rule, light: true);
        return _math.Work(rule.Formulas[which], _sheet, row, column, row - facts.Row, column - facts.Column);
    }

    private static string Key(in SheetCell cell) => cell.Kind == CellKind.Number ? cell.Number.ToString("R", CultureInfo.InvariantCulture) : "t" + cell.Text.ToUpperInvariant();

    /// <param name="light">Without looking at the cells.</param>
    private Facts Know(Rule rule, bool light = false)
    {
        if (!_facts.TryGetValue(rule, out var facts))
        {
            _facts[rule] = facts = new Facts { Row = rule.Areas.Min(a => a.Row), Column = rule.Areas.Min(a => a.Column) };
        }

        if (light || facts.Full)
        {
            return facts;
        }

        facts.Full = true;
        var numbers = new List<double>();
        foreach (var row in _sheet.Rows)
        {
            foreach (var cell in row.Cells)
            {
                if (cell.Kind != CellKind.Empty && Within(rule, row.Index, cell.Column))
                {
                    if (cell.Kind == CellKind.Number)
                    {
                        numbers.Add(cell.Number);
                    }

                    if (rule.Kind is RuleKind.Double or RuleKind.Unique)
                    {
                        facts.Times[Key(cell)] = facts.Times.GetValueOrDefault(Key(cell)) + 1;
                    }
                }
            }
        }

        numbers.Sort();
        facts.Sorted = [.. numbers];
        facts.Mean = numbers.Count == 0 ? 0 : numbers.Average();
        facts.Deviation = numbers.Count < 2 ? 0 : Math.Sqrt(numbers.Sum(n => (n - facts.Mean) * (n - facts.Mean)) / (numbers.Count - 1));
        return facts;
    }

    private double Point(Rule rule, RulePoint point, Facts facts, bool last)
    {
        var sorted = facts.Sorted;
        if (sorted.Length == 0)
        {
            return 0;
        }

        var part = double.TryParse(point.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : (_math.Work(point.Value ?? "0", _sheet, facts.Row, facts.Column, 0, 0) as double?) ?? 0;
        return point.Kind switch
        {
            // A bar for the lowest number starts at 0 unless some are below it.
            PointKind.Least => rule.Kind == RuleKind.Bar ? Math.Min(0, sorted[0]) : sorted[0],
            PointKind.Most => rule.Kind == RuleKind.Bar ? Math.Max(0, sorted[^1]) : sorted[^1],
            PointKind.Percent => sorted[0] + ((sorted[^1] - sorted[0]) * part / 100),
            PointKind.Percentile => Percentile(sorted, part / 100),
            _ => point.Value is null ? last ? sorted[^1] : sorted[0] : part,
        };
    }

    private static double Percentile(double[] sorted, double part)
    {
        var at = Math.Clamp(part, 0, 1) * (sorted.Length - 1);
        var low = (int)at;
        return low + 1 < sorted.Length ? sorted[low] + ((sorted[low + 1] - sorted[low]) * (at - low)) : sorted[low];
    }

    private void Measure(Rule rule, double number, ref StylePatch? patch, ref CellExtra? extra)
    {
        var facts = Know(rule);
        var limits = facts.Limits ??= [.. rule.Points.Select((p, i) => Point(rule, p, facts, i == rule.Points.Count - 1))];
        if (limits.Length < 2)
        {
            return;
        }

        switch (rule.Kind)
        {
            case RuleKind.Scale when patch?.Fill is null:
                var at = 0;
                while (at < limits.Length - 2 && number > limits[at + 1])
                {
                    at++;
                }

                var part = limits[at + 1] <= limits[at] ? (number >= limits[at + 1] ? 1 : 0) : Math.Clamp((number - limits[at]) / (limits[at + 1] - limits[at]), 0, 1);
                patch = new StylePatch { Fill = XlsxStyles.Mix(rule.Points[at].Color, rule.Points[at + 1].Color, (float)part) }.Over(patch);
                break;
            case RuleKind.Bar when extra is null:
                var (low, high) = (limits[0], limits[1]);
                if (high > low)
                {
                    // Bars for negative numbers go the other way from where zero is.
                    var zero = low < 0 ? Math.Clamp(-low / (high - low), 0, 1) : 0;
                    var end = Math.Clamp((number - low) / (high - low), 0, 1);
                    extra = new CellExtra((float)Math.Min(zero, end), (float)Math.Max(zero, end), number < 0 && low < 0 ? SKColors.Red : rule.Points[0].Color, rule.Gradient, ShowValue: rule.ShowValue);
                }

                break;
            case RuleKind.Icons when extra is null:
                var icon = 0;
                for (var i = 1; i < limits.Length; i++)
                {
                    icon = number > limits[i] || (rule.Points[i].OrEqual && number == limits[i]) ? i : icon;
                }

                extra = new CellExtra(Icon: rule.Reverse ? limits.Length - 1 - icon : icon, Icons: limits.Length, Set: rule.Icons, ShowValue: rule.ShowValue);
                break;
        }
    }

    private sealed class Facts
    {
        public int Row { get; init; }

        public int Column { get; init; }

        public bool Full { get; set; }

        public double[] Sorted { get; set; } = [];

        public double Mean { get; set; }

        public double Deviation { get; set; }

        public double[]? Limits { get; set; }

        public Dictionary<string, int> Times { get; } = [];
    }
}

/// <summary>The small signs of conditional formatting: arrows, lights, flags and so on.</summary>
internal static class RuleIcons
{
    private static readonly SKColor Red = new(0xD6, 0x49, 0x3B);
    private static readonly SKColor Yellow = new(0xEA, 0xB3, 0x2E);
    private static readonly SKColor Green = new(0x4C, 0xA1, 0x5A);
    private static readonly SKColor Gray = new(0x80, 0x80, 0x80);

    public static void Draw(DrawnPage page, CellExtra extra, SKRect cell, float size)
    {
        size = Math.Min(size * 0.95f, cell.Height - 1);
        var box = SKRect.Create(cell.Left + 2, cell.Bottom - 1.5f - size, size, size);
        var part = extra.Icons < 2 ? 1 : (float)extra.Icon / (extra.Icons - 1);
        var color = extra.Set.Contains("Gray", StringComparison.OrdinalIgnoreCase) ? Gray : part < 0.34f ? Red : part < 0.67f ? Yellow : Green;
        page.Add(canvas =>
        {
            using var paint = new SKPaint { Color = color, IsAntialias = true };
            if (extra.Set.Contains("Arrows", StringComparison.OrdinalIgnoreCase) || extra.Set.Contains("Triangles", StringComparison.OrdinalIgnoreCase))
            {
                // Down for the lowest, up for the highest, and turned in between.
                canvas.Save();
                canvas.RotateDegrees(180 * (1 - part), box.MidX, box.MidY);
                using var made = new SKPathBuilder();
                float x = box.MidX, top = box.Top + (size * 0.08f), bottom = box.Bottom - (size * 0.08f), w = size * 0.42f;
                made.MoveTo(x, top);
                made.LineTo(x + w, box.MidY);
                made.LineTo(x + (w * 0.42f), box.MidY);
                made.LineTo(x + (w * 0.42f), bottom);
                made.LineTo(x - (w * 0.42f), bottom);
                made.LineTo(x - (w * 0.42f), box.MidY);
                made.LineTo(x - w, box.MidY);
                made.Close();
                using var path = made.Detach();
                canvas.DrawPath(path, paint);
                canvas.Restore();
            }
            else if (extra.Set.Contains("Rating", StringComparison.OrdinalIgnoreCase) || extra.Set.Contains("Quarters", StringComparison.OrdinalIgnoreCase))
            {
                paint.Color = new SKColor(0x4A, 0x78, 0xB5);
                for (var i = 0; i < 4; i++)
                {
                    var height = size * (i + 1) / 4 * 0.9f;
                    paint.Color = i <= part * 4 - 0.01f ? new SKColor(0x4A, 0x78, 0xB5) : new SKColor(0xCF, 0xD5, 0xDE);
                    canvas.DrawRect(SKRect.Create(box.Left + (i * size / 4), box.Bottom - height, size / 5, height), paint);
                }
            }
            else if (extra.Set.Contains("Flags", StringComparison.OrdinalIgnoreCase))
            {
                using var made = new SKPathBuilder();
                made.MoveTo(box.Left + (size * 0.2f), box.Top);
                made.LineTo(box.Right, box.Top + (size * 0.28f));
                made.LineTo(box.Left + (size * 0.2f), box.Top + (size * 0.56f));
                made.Close();
                using var path = made.Detach();
                canvas.DrawPath(path, paint);
                paint.Color = Gray;
                canvas.DrawRect(SKRect.Create(box.Left + (size * 0.12f), box.Top, size * 0.08f, size), paint);
            }
            else
            {
                canvas.DrawCircle(box.MidX, box.MidY, size * 0.45f, paint);
                if (extra.Set.Contains("Symbols", StringComparison.OrdinalIgnoreCase))
                {
                    using var line = new SKPaint { Color = SKColors.White, IsAntialias = true, StrokeWidth = size * 0.13f, StrokeCap = SKStrokeCap.Round, Style = SKPaintStyle.Stroke };
                    float x = box.MidX, y = box.MidY, s = size * 0.2f;
                    if (part < 0.34f)
                    {
                        canvas.DrawLine(x - s, y - s, x + s, y + s, line);
                        canvas.DrawLine(x + s, y - s, x - s, y + s, line);
                    }
                    else if (part < 0.67f)
                    {
                        canvas.DrawLine(x, y - (s * 1.2f), x, y + (s * 0.3f), line);
                        canvas.DrawPoint(x, y + (s * 1.2f), line);
                    }
                    else
                    {
                        canvas.DrawLine(x - s, y, x - (s * 0.2f), y + (s * 0.8f), line);
                        canvas.DrawLine(x - (s * 0.2f), y + (s * 0.8f), x + s, y - (s * 0.8f), line);
                    }
                }
            }
        });
    }
}
