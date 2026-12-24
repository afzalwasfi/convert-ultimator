using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Layout;

/// <summary>Draws the most common forms by their DrawingML names. Anything else becomes a box.</summary>
internal static class SimpleShape
{
    private const float Corner = 0.16667f;

    public static void Draw(DrawnPage page, SKRect area, string preset, SKColor? fill, Edge? line, bool flipX = false, bool flipY = false)
    {
        var isLine = preset is "line" or "straightConnector1";
        page.Add(canvas =>
        {
            using var builder = new SKPathBuilder();
            if (isLine)
            {
                var (top, bottom) = flipX == flipY ? (area.Top, area.Bottom) : (area.Bottom, area.Top);
                builder.MoveTo(area.Left, top);
                builder.LineTo(area.Right, bottom);
            }
            else if (preset is "ellipse" or "flowChartConnector")
            {
                builder.AddOval(area);
            }
            else if (preset is "roundRect" or "flowChartAlternateProcess")
            {
                var round = Math.Min(area.Width, area.Height) * Corner;
                builder.AddRoundRect(new SKRoundRect(area, round));
            }
            else
            {
                builder.AddRect(area);
            }

            using var path = builder.Detach();
            if (fill is { } color && !isLine)
            {
                using var paint = new SKPaint { Color = color, IsAntialias = true };
                canvas.DrawPath(path, paint);
            }

            if (line is { Width: > 0 })
            {
                float[]? dashes = line.Kind switch
                {
                    EdgeKind.Dotted => [line.Width, line.Width * 1.5f],
                    EdgeKind.Dashed => [line.Width * 4, line.Width * 3],
                    _ => null,
                };
                using var effect = dashes is null ? null : SKPathEffect.CreateDash(dashes, 0);
                using var paint = new SKPaint { Color = line.Color, IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = line.Width, PathEffect = effect };
                canvas.DrawPath(path, paint);
            }
        });
    }
}
