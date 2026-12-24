using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Layout.Shapes;

/// <summary>The two-colour patterns of Office, 8 by 8 dots each.</summary>
internal static class Patterns
{
    private static readonly int[] Spread =
    [
        0, 32, 8, 40, 2, 34, 10, 42, 48, 16, 56, 24, 50, 18, 58, 26, 12, 44, 4, 36, 14, 46, 6, 38, 60, 28, 52, 20, 62, 30, 54, 22,
        3, 35, 11, 43, 1, 33, 9, 41, 51, 19, 59, 27, 49, 17, 57, 25, 15, 47, 7, 39, 13, 45, 5, 37, 63, 31, 55, 23, 61, 29, 53, 21,
    ];

    /// <summary>The caller disposes it.</summary>
    public static SKBitmap Tile(PatternPaint pattern)
    {
        var tile = new SKBitmap(new SKImageInfo(8, 8, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        for (var y = 0; y < 8; y++)
        {
            for (var x = 0; x < 8; x++)
            {
                tile.SetPixel(x, y, IsFore(pattern.Name, x, y) ? pattern.Fore : pattern.Back);
            }
        }

        return tile;
    }

    private static bool IsFore(string name, int x, int y)
    {
        if (name.StartsWith("pct", StringComparison.Ordinal) && int.TryParse(name.AsSpan(3), out var percent))
        {
            return Spread[(y * 8) + x] * 100 < percent * 64;
        }

        var (down, up) = ((x - y + 8) % 8, (x + y) % 8);
        return name switch
        {
            "horz" => y == 0,
            "vert" => x == 0,
            "ltHorz" => y % 4 == 0,
            "ltVert" => x % 4 == 0,
            "dkHorz" => y % 4 < 2,
            "dkVert" => x % 4 < 2,
            "narHorz" => y % 2 == 0,
            "narVert" => x % 2 == 0,
            "dashHorz" => (y == 0 && x < 4) || (y == 4 && x >= 4),
            "dashVert" => (x == 0 && y < 4) || (x == 4 && y >= 4),
            "cross" or "lgGrid" => x == 0 || y == 0,
            "smGrid" => x % 4 == 0 || y % 4 == 0,
            "dotGrid" => (x == 0 && y % 2 == 0) || (y == 0 && x % 2 == 0),
            "dnDiag" => down == 0,
            "upDiag" => up == 7,
            "ltDnDiag" => down % 4 == 0,
            "ltUpDiag" => up % 4 == 3,
            "dkDnDiag" => down % 4 < 2,
            "dkUpDiag" => up % 4 > 1,
            "wdDnDiag" => down < 3,
            "wdUpDiag" => up > 4,
            "dashDnDiag" => down % 4 == 0 && y < 4,
            "dashUpDiag" => up % 4 == 3 && y < 4,
            "diagCross" or "openDmnd" => down == 0 || up == 7,
            "smCheck" => ((x / 2) + (y / 2)) % 2 == 0,
            "lgCheck" => ((x / 4) + (y / 4)) % 2 == 0,
            "horzBrick" => y % 4 == 0 || (y < 4 ? x == 0 : x == 4),
            "diagBrick" => up == 7 || (down == 0 && y < 4),
            "solidDmnd" => Math.Abs(x - 4) + Math.Abs(y - 4) < 4,
            "dotDmnd" => (down == 0 || up == 0) && x % 2 == 0,
            "plaid" => y < 4 ? (x + y) % 2 == 0 : x < 4,
            "sphere" => ((x - 2) * (x - 2)) + ((y - 2) * (y - 2)) < 5 || ((x - 6) * (x - 6)) + ((y - 6) * (y - 6)) < 5,
            "weave" => down % 4 == 0 || (up == 7 && y % 4 < 2),
            "divot" => (x == 1 && y is 1 or 3) || (x == 2 && y == 2) || (x == 6 && y is 5 or 7) || (x == 5 && y == 6),
            "shingle" => up == 7 || (y > 4 && down == 0),
            "wave" => (y % 4 == 1 && x is 1 or 2 or 5) || (y % 4 == 2 && x is 0 or 3 or 4 or 6 or 7),
            "trellis" => y % 2 == 0 || (y % 4 == 1 ? x % 4 is 1 or 2 : x % 4 is 0 or 3),
            "zigZag" => (y % 4) == (x < 4 ? x : 7 - x),
            "smConfetti" => (x, y) is (0, 0) or (4, 1) or (1, 2) or (6, 3) or (3, 4) or (7, 5) or (2, 6) or (5, 7),
            "lgConfetti" => (x / 2, y / 2) is (0, 0) or (2, 1) or (1, 2) or (3, 3),
            _ => (x + y) % 2 == 0,
        };
    }
}
