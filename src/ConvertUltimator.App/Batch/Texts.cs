using System.Globalization;

namespace ConvertUltimator.App.Batch;

/// <summary>Sizes, counts and times in words, the same in the window and the terminal.</summary>
public static class Texts
{
    public static string Size(long bytes)
    {
        string[] units = ["bytes", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1000 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        // Three figures say enough: 3.42 MB, 34.2 MB, 342 MB.
        var format = unit == 0 || value >= 100 ? "0" : value >= 10 ? "0.#" : "0.##";
        return string.Create(CultureInfo.InvariantCulture, $"{value.ToString(format, CultureInfo.InvariantCulture)} {units[unit]}");
    }

    public static string Number(int n) => n.ToString("N0", CultureInfo.InvariantCulture);

    public static string Files(int n) => n == 1 ? "1 file" : $"{Number(n)} files";

    /// <summary>"66 % smaller", or null when there is no difference worth a word.</summary>
    public static string? Change(long before, long after)
    {
        if (before <= 0 || after <= 0)
        {
            return null;
        }

        var change = (int)Math.Round(100.0 * (after - before) / before);
        return change switch
        {
            0 => "same size",
            < 0 => $"{-change} % smaller",
            >= 200 => $"{(100 + change) / 100.0:0.#} times the size".Replace(',', '.'),
            _ => $"{change} % larger",
        };
    }

    public static string TimeLeft(TimeSpan time) => time.TotalSeconds switch
    {
        < 10 => "a few seconds left",
        < 55 => $"about {(int)Math.Ceiling(time.TotalSeconds / 10) * 10} seconds left",
        < 90 => "about a minute left",
        < 3600 => $"about {(int)Math.Round(time.TotalMinutes)} minutes left",
        _ => string.Create(CultureInfo.InvariantCulture, $"about {time.TotalHours:0.#} hours left"),
    };
}
