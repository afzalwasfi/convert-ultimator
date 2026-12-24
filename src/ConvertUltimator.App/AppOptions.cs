using System.Globalization;
using Avalonia;
using Avalonia.Styling;

namespace ConvertUltimator.App;

/// <summary>What the screenshot mode captures.</summary>
public enum ScreenshotState
{
    Ready,
    Empty,
    Scanning,
    Compress,
    Resize,
    Advanced,
    Join,
    Picker,
    PickerSearch,
    Setup,
    Running,
    Stopped,
    Done,
    Failed,
    Drop,
    Settings,
    Options,
}

/// <summary>Command-line flags of the window. Unknown arguments are ignored; files and folders are added to the list.</summary>
public sealed record AppOptions
{
    public bool Demo { get; init; }

    /// <summary>Theme forced from the command line. Not saved to settings.</summary>
    public ThemeVariant? Theme { get; init; }

    public string? ScreenshotPath { get; init; }

    public ScreenshotState ScreenshotState { get; init; } = ScreenshotState.Ready;

    /// <summary>Window size, "900x600".</summary>
    public Size? Size { get; init; }

    /// <summary>Text size in percent, instead of the system's.</summary>
    public int? TextSize { get; init; }

    public string? RenderIconDirectory { get; init; }

    /// <summary>Hidden: with --render-icon, also write a contact sheet of every size here.</summary>
    public string? IconSheetPath { get; init; }

    /// <summary>Hidden: adds the files, writes how long the start and the adding took to this file, and exits.</summary>
    public string? TimingPath { get; init; }

    public IReadOnlyList<string> Files { get; init; } = [];

    public bool IsScreenshot => ScreenshotPath is not null;

    public static AppOptions Parse(IReadOnlyList<string> args)
    {
        var options = new AppOptions();
        var files = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            string? Next() => i + 1 < args.Count ? args[++i] : null;

            switch (arg.ToLowerInvariant())
            {
                case "--demo":
                    options = options with { Demo = true };
                    break;
                case "--theme":
                    options = options with
                    {
                        Theme = Next()?.ToLowerInvariant() switch
                        {
                            "light" => ThemeVariant.Light,
                            "dark" => ThemeVariant.Dark,
                            _ => null,
                        },
                    };
                    break;
                case "--screenshot":
                    options = options with { ScreenshotPath = Next() };
                    break;
                case "--screenshot-state":
                    options = options with
                    {
                        ScreenshotState = Enum.TryParse<ScreenshotState>(Next()?.Replace("-", string.Empty, StringComparison.Ordinal), ignoreCase: true, out var state) ? state : ScreenshotState.Ready,
                    };
                    break;
                case "--size":
                    options = options with { Size = ParseSize(Next()) };
                    break;
                case "--text-size":
                    options = options with { TextSize = int.TryParse(Next()?.TrimEnd('%'), CultureInfo.InvariantCulture, out var percent) ? Math.Clamp(percent, 100, 225) : null };
                    break;
                case "--render-icon":
                    options = options with { RenderIconDirectory = Next() };
                    break;
                case "--icon-sheet":
                    options = options with { IconSheetPath = Next() };
                    break;
                case "--timing":
                    options = options with { TimingPath = Next() };
                    break;
                default:
                    if (!arg.StartsWith('-') && Path.Exists(arg))
                    {
                        files.Add(arg);
                    }

                    break;
            }
        }

        return options with { Files = files };
    }

    private static Size? ParseSize(string? text) =>
        text?.Split('x', 'X') is [var w, var h] && int.TryParse(w, CultureInfo.InvariantCulture, out var width) && int.TryParse(h, CultureInfo.InvariantCulture, out var height)
            ? new Size(width, height)
            : null;
}
