using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using SkiaSharp;
using static ConvertUltimator.Core.Converters.Documents.Sheets.OdsStyles;

namespace ConvertUltimator.Core.Converters.Documents.Sheets;

/// <summary>Reads the conditional formatting of OpenDocument files.</summary>
internal static partial class OdsRules
{
    private const int MostRules = 10_000;

    public static void Read(XElement holder, WorkSheet sheet, OdsStyles styles)
    {
        foreach (var format in holder.Elements().Take(MostRules))
        {
            var areas = OpenFormula.Split(Get(format, "target-range-address")).Select(OpenFormula.Area).Where(a => a is not null).Select(a => a!.Value.Area).ToList();
            if (areas.Count == 0)
            {
                continue;
            }

            foreach (var e in format.Elements())
            {
                var priority = sheet.Rules.Count + 1;
                switch (e.Name.LocalName)
                {
                    case "condition" when Rule(Get(e, "value") ?? string.Empty, areas, priority) is { } rule:
                        sheet.Rules.Add(rule with { Patch = styles.Patch(Get(e, "apply-style-name") ?? string.Empty), Stop = true });
                        break;
                    case "color-scale":
                        sheet.Rules.Add(new Rule(RuleKind.Scale, areas, priority) { Points = [.. e.Elements().Select(p => Point(p, Color(Get(p, "color")) ?? SKColors.White))] });
                        break;
                    case "data-bar":
                        var color = Color(Get(e, "positive-color")) ?? SKColors.SteelBlue;
                        sheet.Rules.Add(new Rule(RuleKind.Bar, areas, priority) { Points = [.. e.Elements().Select(p => Point(p, color))], Gradient = Get(e, "gradient") != "false", ShowValue = Get(e, "show-value") != "false" });
                        break;
                    case "icon-set":
                        sheet.Rules.Add(new Rule(RuleKind.Icons, areas, priority) { Icons = Get(e, "icon-set-type") ?? string.Empty, ShowValue = Get(e, "show-value") != "false", Points = [.. e.Elements().Select(p => Point(p, SKColors.White))] });
                        break;
                }
            }
        }
    }

    /// <summary>Rules that stand in the style of a cell.</summary>
    public static void Read(IEnumerable<(string Condition, string Style)> maps, List<CellArea> areas, WorkSheet sheet, OdsStyles styles)
    {
        foreach (var (condition, style) in maps)
        {
            if (sheet.Rules.Count < MostRules && Rule(condition.Replace("cell-content()", string.Empty, StringComparison.Ordinal).Replace("is-true-formula(", "formula-is(", StringComparison.Ordinal).Replace("cell-content-is-", string.Empty, StringComparison.Ordinal), areas, sheet.Rules.Count + 1) is { } rule)
            {
                sheet.Rules.Add(rule with { Patch = styles.Patch(style), Stop = true });
            }
        }
    }

    private static RulePoint Point(XElement p, SKColor color) => new(Get(p, "type") switch
    {
        "minimum" or "auto-minimum" => PointKind.Least,
        "maximum" or "auto-maximum" => PointKind.Most,
        "percent" => PointKind.Percent,
        "percentile" => PointKind.Percentile,
        "formula" => PointKind.Formula,
        _ => PointKind.Number,
    }, Get(p, "type") == "formula" ? OpenFormula.ToExcel("=" + Get(p, "value")) : Get(p, "value"), color);

    private static Rule? Rule(string text, List<CellArea> areas, int priority)
    {
        text = text.Trim();
        var sign = Sign().Match(text);
        if (sign.Success)
        {
            return Compare(sign.Groups[1].Value switch { "=" => "equal", "!=" or "<>" => "notEqual", ">" => "greaterThan", "<" => "lessThan", ">=" => "greaterThanOrEqual", _ => "lessThanOrEqual" }, sign.Groups[2].Value);
        }

        var open = text.IndexOf('(');
        var name = open < 0 ? text : text[..open];
var inside = open < 0 ? string.Empty : text.EndsWith(')') ? text[(open + 1)..^1] : text[(open + 1)..];
        var rule = new Rule(RuleKind.Formula, areas, priority);
        var number = int.TryParse(inside, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 10;
        switch (name)
        {
            case "between" or "not-between" or "is-between" or "is-not-between":
                return Compare(name.Contains("not", StringComparison.Ordinal) ? "notBetween" : "between", Split(inside));
            case "formula-is":
                return OpenFormula.ToExcel("=" + inside) is { } formula ? rule with { Formulas = [formula] } : null;
            case "duplicate": return rule with { Kind = RuleKind.Double };
            case "unique": return rule with { Kind = RuleKind.Unique };
            case "top-elements": return rule with { Kind = RuleKind.Top, Rank = number };
            case "bottom-elements": return rule with { Kind = RuleKind.Top, Rank = number, Low = true };
            case "top-percent": return rule with { Kind = RuleKind.Top, Rank = number, Percent = true };
            case "bottom-percent": return rule with { Kind = RuleKind.Top, Rank = number, Percent = true, Low = true };
            case "above-average": return rule with { Kind = RuleKind.Average };
            case "below-average": return rule with { Kind = RuleKind.Average, Low = true };
            case "above-equal-average": return rule with { Kind = RuleKind.Average, OrEqual = true };
            case "below-equal-average": return rule with { Kind = RuleKind.Average, Low = true, OrEqual = true };
            case "is-error": return rule with { Kind = RuleKind.Errors };
            case "is-no-error": return rule with { Kind = RuleKind.NoErrors };
            case "begins-with": return rule with { Kind = RuleKind.Begins, Text = inside.Trim('"') };
            case "ends-with": return rule with { Kind = RuleKind.Ends, Text = inside.Trim('"') };
            case "contains-text": return rule with { Kind = RuleKind.Contains, Text = inside.Trim('"') };
            case "not-contains-text": return rule with { Kind = RuleKind.ContainsNot, Text = inside.Trim('"') };
            default: return null;
        }

        Rule? Compare(string how, params string[] values)
        {
            var formulas = values.Select(v => OpenFormula.ToExcel("=" + v)).OfType<string>().ToList();
            return formulas.Count == values.Length ? new Rule(RuleKind.Compare, areas, priority) { Operator = how, Formulas = formulas } : null;
        }
    }

    /// <summary>Cuts at commas that are not in words or brackets.</summary>
    private static string[] Split(string text)
    {
        var (deep, quoted) = (0, false);
        for (var i = 0; i < text.Length; i++)
        {
            quoted ^= text[i] == '"';
            deep += quoted ? 0 : text[i] is '(' or '[' ? 1 : text[i] is ')' or ']' ? -1 : 0;
            if (text[i] == ',' && !quoted && deep == 0)
            {
                return [text[..i], text[(i + 1)..]];
            }
        }

        return [text];
    }

    [GeneratedRegex("^(<=|>=|!=|<>|=|<|>)(.+)$", RegexOptions.Singleline, 1000)]
    private static partial Regex Sign();
}
