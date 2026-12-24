namespace ConvertUltimator.Core.Converters.Documents.Sheets;

/// <summary>The numbers Windows gives to sizes of paper.</summary>
internal static class PaperSizes
{
    private const float Millimetre = 72 / 25.4f;

    private static readonly Dictionary<int, (float Width, float Height)> Known = new()
    {
        [1] = (612, 792), [2] = (612, 792), [3] = (792, 1224), [4] = (1224, 792), [5] = (612, 1008), [6] = (396, 612), [7] = (522, 756),
        [8] = Metric(297, 420), [9] = Metric(210, 297), [10] = Metric(210, 297), [11] = Metric(148, 210), [12] = Metric(257, 364), [13] = Metric(182, 257), [14] = (612, 936), [15] = Metric(215, 275),
        [16] = (720, 1008), [17] = (792, 1224), [18] = (612, 792), [19] = (279, 639), [20] = (297, 684), [21] = (324, 747), [22] = (342, 792), [23] = (360, 828),
        [27] = Metric(110, 220), [28] = Metric(162, 229), [29] = Metric(324, 458), [30] = Metric(229, 324), [31] = Metric(114, 162), [32] = Metric(114, 229), [33] = Metric(250, 353), [34] = Metric(176, 250),
        [37] = (279, 540), [38] = (261, 468), [39] = (1071, 792), [40] = (612, 864), [41] = (612, 936), [42] = Metric(250, 353), [43] = Metric(100, 148),
        [66] = Metric(420, 594), [70] = Metric(105, 148), [88] = Metric(128, 182),
    };

    public static (float Width, float Height)? Get(int number) => Known.TryGetValue(number, out var size) ? size : null;

    /// <returns>The number of the size nearest to this one, or 0 when there is none within a few millimetres.</returns>
    public static int Find(float width, float height)
    {
        foreach (var number in (int[])[9, 1, 5, 8, 11, 3, 7, 12, 13, .. Known.Keys])
        {
            if (Math.Abs(Known[number].Width - width) < 4 && Math.Abs(Known[number].Height - height) < 4)
            {
                return number;
            }
        }

        return 0;
    }

    private static (float Width, float Height) Metric(float width, float height) => (width * Millimetre, height * Millimetre);
}
