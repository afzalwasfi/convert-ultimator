using System.Xml.Linq;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Sheets;

/// <summary>Reads conditional formatting.</summary>
internal static class XlsxRules
{
    public static void Read(XElement holder, WorkSheet sheet, XlsxStyles styles)
    {
        var areas = ((string?)holder.Attribute("sqref") ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(a => CellUnits.Area(a)).OfType<CellArea>().ToList();
        if (areas.Count == 0)
        {
            return;
        }

        foreach (var e in holder.Elements().Where(e => e.Name.LocalName == "cfRule"))
        {
            RuleKind? kind = (string?)e.Attribute("type") switch
            {
                "cellIs" => RuleKind.Compare,
                "expression" => RuleKind.Formula,
                "colorScale" => RuleKind.Scale,
                "dataBar" => RuleKind.Bar,
                "iconSet" => RuleKind.Icons,
                "top10" => RuleKind.Top,
                "aboveAverage" => RuleKind.Average,
                "duplicateValues" => RuleKind.Double,
                "uniqueValues" => RuleKind.Unique,
                "containsText" => RuleKind.Contains,
                "notContainsText" => RuleKind.ContainsNot,
                "beginsWith" => RuleKind.Begins,
                "endsWith" => RuleKind.Ends,
                "containsBlanks" => RuleKind.Blank,
                "notContainsBlanks" => RuleKind.NotBlank,
                "containsErrors" => RuleKind.Errors,
                "notContainsErrors" => RuleKind.NoErrors,
                "timePeriod" => RuleKind.Formula,
                _ => null,
            };
            if (kind is null)
            {
                continue;
            }

            var look = e.Elements().FirstOrDefault(c => c.Name.LocalName is "colorScale" or "dataBar" or "iconSet");
            var colors = look?.Elements().Where(c => c.Name.LocalName == "color").Select(c => styles.Color(c) ?? SKColors.White).ToList() ?? [];
            var points = look?.Elements().Where(c => c.Name.LocalName == "cfvo").Select((p, i) => new RulePoint((string?)p.Attribute("type") switch
            {
                "min" => PointKind.Least,
                "max" => PointKind.Most,
                "percent" => PointKind.Percent,
                "percentile" => PointKind.Percentile,
                "formula" => PointKind.Formula,
                _ => PointKind.Number,
            }, (string?)p.Attribute("val"), kind == RuleKind.Bar ? colors.FirstOrDefault(SKColors.SteelBlue) : i < colors.Count ? colors[i] : SKColors.White, XlsxStyles.Flag(p, "gte") ?? true)).ToList() ?? [];
            sheet.Rules.Add(new Rule(kind.Value, areas, XlsxStyles.Int(e, "priority") ?? int.MaxValue)
            {
                Patch = XlsxStyles.Int(e, "dxfId") is { } id && id < styles.Patches.Count ? styles.Patches[id] : null,
                Stop = XlsxStyles.Flag(e, "stopIfTrue") == true,
                Operator = (string?)e.Attribute("operator") ?? string.Empty,
                Formulas = [.. e.Elements().Where(f => f.Name.LocalName == "formula").Select(f => f.Value)],
                Text = (string?)e.Attribute("text"),
                Points = points,
                Rank = XlsxStyles.Int(e, "rank") ?? 10,
                Percent = XlsxStyles.Flag(e, "percent") == true,
                Low = XlsxStyles.Flag(e, "bottom") == true || XlsxStyles.Flag(e, "aboveAverage") == false,
                OrEqual = XlsxStyles.Flag(e, "equalAverage") == true,
                Deviations = XlsxStyles.Int(e, "stdDev") ?? 0,
                Icons = (string?)look?.Attribute("iconSet") ?? "3TrafficLights1",
                Reverse = XlsxStyles.Flag(look, "reverse") == true,
                ShowValue = XlsxStyles.Flag(look, "showValue") ?? true,
            });
        }
    }
}
