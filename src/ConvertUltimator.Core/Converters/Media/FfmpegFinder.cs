namespace ConvertUltimator.Core.Converters.Media;

public sealed record FfmpegTools(string Ffmpeg, string Ffprobe);

/// <summary>
/// Finds the FFmpeg programs. They ship in a folder next to the app, with the libraries that both share. The .deb uses the system's instead,
/// and so does a build made without the packaging scripts.
/// </summary>
public sealed class FfmpegFinder
{
    private readonly string _appFolder;
    private readonly string? _path;

    public FfmpegFinder()
        : this(AppContext.BaseDirectory, Environment.GetEnvironmentVariable("PATH"))
    {
    }

    internal FfmpegFinder(string appFolder, string? path) => (_appFolder, _path) = (appFolder, path);

    /// <summary>The app's own copy, then the one on PATH, or null. Always looked up again, because it can be removed at any time.</summary>
    public FfmpegTools? Find() => Places().Select(InFolder).FirstOrDefault(t => t is not null);

    private IEnumerable<string> Places()
    {
        yield return Path.Combine(_appFolder, "ffmpeg", "bin");
        foreach (var entry in (_path ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            // A relative entry would run whatever lies in the current folder.
            var folder = entry.Trim('"');
            if (Path.IsPathFullyQualified(folder))
            {
                yield return folder;
            }
        }
    }

    private static FfmpegTools? InFolder(string folder)
    {
        var suffix = OperatingSystem.IsWindows() ? ".exe" : string.Empty;
        var tools = new FfmpegTools(Path.Combine(folder, "ffmpeg" + suffix), Path.Combine(folder, "ffprobe" + suffix));
        return File.Exists(tools.Ffmpeg) && File.Exists(tools.Ffprobe) ? tools : null;
    }
}