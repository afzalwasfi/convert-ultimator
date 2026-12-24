using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Layout;

/// <summary>The ready-made patterns of GDI+, which are also those of Office: eight by eight dots each.</summary>
internal static class EmfPlusHatch
{
    // In the order of their numbers, from lines (0) to diamonds (52). A set bit is a dot of the front colour, rows from the top.
    private static readonly ulong[] Dots =
    [
        0xFF00000000000000, 0x8080808080808080, 0x8040201008040201, 0x0102040810204080, 0xFF80808080808080, 0x8142241818244281,
        0x8000000008000000, 0x8000080080000800, 0x8800220088002200, 0x8822882288228822, 0xAA44AA11AA44AA11, 0xAA55AA51AA55AA15,
        0xAA55AA55AA55AA55, 0xEE55BB55EE55BB55, 0x77DD77DD77DD77DD, 0x77FFDDFF77FFDDFF, 0xEFFFFEFFEFFFFEFF, 0xFFFFFFF7FFFFFF7F,
        0x8844221188442211, 0x1122448811224488, 0xCC663399CC663399, 0x3366CC993366CC99, 0xC1E070381C0E0783, 0x83070E1C3870E0C1,
        0x8888888888888888, 0xFF000000FF000000, 0x5555555555555555, 0xFF00FF00FF00FF00, 0xCCCCCCCCCCCCCCCC, 0xFFFF0000FFFF0000,
        0x0000884422110000, 0x0000112244880000, 0xF00000000F000000, 0x8080808008080808, 0x8008400210012004, 0xB130031BD8C00C8D,
        0x8142241881422418, 0x001825C0001825C0, 0x0102040818244281, 0xFF808080FF080808, 0x8854224588142251, 0xAA55AA55F0F0F0F0,
        0x0010081000800180, 0xAA00800080008000, 0x8000220008002200, 0x038448300C020101, 0xFF66FF99FF66FF99, 0x77898F8F7798F8F8,
        0xFF888888FF888888, 0x9966669999666699, 0xF0F0F0F00F0F0F0F, 0x8244281028448201, 0x10387CFE7C381000,
    ];

    public static bool Set(int style, int x, int y) => (Dots[style >= 0 && style < Dots.Length ? style : 12] >> (63 - (y * 8) - x) & 1) != 0;

    /// <param name="dot">How large each dot is in points.</param>
    public static SKShader Shade(int style, SKColor color, float dot)
    {
        // Each dot is made of many, or viewers leave out thin lines when they show the page small.
        const int Fine = 6;
        var side = 8 * Fine;
        var dots = new uint[side * side];
        for (var i = 0; i < dots.Length; i++)
        {
            dots[i] = Set(style, i % side / Fine, i / side / Fine) ? (uint)color : 0;
        }

        return SKShader.CreateImage(new Raster(side, side, dots, true).Image, SKShaderTileMode.Repeat, SKShaderTileMode.Repeat, new SKSamplingOptions(SKFilterMode.Linear), SKMatrix.CreateScale(dot / Fine, dot / Fine));
    }
}
