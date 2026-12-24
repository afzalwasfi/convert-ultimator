using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Layout;

internal static class Paths
{
    /// <param name="place">Applied to the finished path.</param>
    public static SKPath Make(Action<SKPathBuilder> add, SKMatrix? place = null, SKPathFillType fill = SKPathFillType.EvenOdd)
    {
        using var builder = new SKPathBuilder { FillType = fill };
        add(builder);
        if (place is not { } matrix || matrix.IsIdentity)
        {
            return builder.Detach();
        }

        using var plain = builder.Detach();
        return plain.Moved(matrix);
    }

    public static SKPath Box(SKRect area) => Make(p => p.AddRect(area));

    public static SKPath Moved(this SKPath path, SKMatrix matrix)
    {
        using var builder = new SKPathBuilder { FillType = path.FillType };
        builder.AddPath(path, in matrix);
        return builder.Detach();
    }

    public static SKPath Filled(this SKPath path, SKPathFillType fill)
    {
        if (path.FillType == fill)
        {
            return path;
        }

        using var builder = new SKPathBuilder(path) { FillType = fill };
        return builder.Detach();
    }
}
