using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Layout.Charts;
using ConvertUltimator.Core.Converters.Documents.TextFiles;

namespace ConvertUltimator.Core.Converters.Documents.Slides;

/// <summary>The words of slides without their looks.</summary>
internal static class SlideWords
{
    /// <summary>What a chart says: its title, its categories and the names of its series.</summary>
    public static IReadOnlyList<string> Of(Chart? chart, string title) => chart is null
        ? title.Length > 0 ? [title] : []
        : [.. new[] { title }.Concat(chart.Categories).Concat(chart.Plots.SelectMany(p => p.Series).Select(s => s.Name ?? string.Empty)).Where(w => !string.IsNullOrWhiteSpace(w)).Distinct()];
}
