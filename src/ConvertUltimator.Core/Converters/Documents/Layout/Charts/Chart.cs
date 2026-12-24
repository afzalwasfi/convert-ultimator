using SkiaSharp;
namespace ConvertUltimator.Core.Converters.Documents.Layout.Charts;
internal sealed record Chart { public void Draw(DrawnPage page, SKRect area) { } }
internal static class ChartReader { public static Chart? Read(System.Xml.Linq.XElement space, ThemeColors theme) => new(); }
