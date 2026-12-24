using ConvertUltimator.Core;
using ConvertUltimator.Core.Converters.Media;
using ConvertUltimator.Core.Formats;
using ConvertUltimator.Core.Infrastructure;

namespace ConvertUltimator.Tests;

/// <summary>Uses made-up folders only.</summary>
public sealed class FfmpegFinderTests : IDisposable
{
    private static readonly string Exe = OperatingSystem.IsWindows() ? ".exe" : string.Empty;

    private readonly string _folder = Directory.CreateTempSubdirectory("cu-finder-").FullName;

    private string App => Path.Combine(_folder, "app");

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static string Put(string folder, bool both = true)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "ffmpeg" + Exe), "x");
        if (both)
        {
            File.WriteAllText(Path.Combine(folder, "ffprobe" + Exe), "x");
        }

        return folder;
    }

    [Fact]
    public void The_copy_in_the_app_comes_before_path()
    {
        var half = Put(Path.Combine(_folder, "half"), both: false);
        var onPath = Put(Path.Combine(_folder, "tools"));
        var finder = new FfmpegFinder(App, string.Join(Path.PathSeparator, "relative", ".", half, onPath));
        Assert.Equal(Path.Combine(onPath, "ffmpeg" + Exe), finder.Find()!.Ffmpeg);

        // Half a copy is no copy.
        var own = Put(Path.Combine(App, "ffmpeg", "bin"), both: false);
        Assert.Equal(Path.Combine(onPath, "ffprobe" + Exe), finder.Find()!.Ffprobe);
        Put(own);
        Assert.Equal(new FfmpegTools(Path.Combine(own, "ffmpeg" + Exe), Path.Combine(own, "ffprobe" + Exe)), finder.Find());
    }

    [Fact]
    public async Task Without_ffmpeg_there_is_one_clear_error_and_no_setup()
    {
        var input = Path.Combine(_folder, "a.mp4");
        await File.WriteAllTextAsync(input, "x", TestContext.Current.CancellationToken);
        var converter = new FfmpegConverter(new ProcessRunner(), NullAppLog.Instance, new FfmpegFinder(App, Put(Path.Combine(_folder, "half"), both: false)));
        Assert.Null(converter.NeedsSetup);
        var request = new ConversionRequest([input], FileFormats.Get("mp4"), FileFormats.Get("mp3"), Path.Combine(_folder, "a.mp3"), _folder, new ConvertOptions());
        var error = await Assert.ThrowsAsync<ConversionException>(() => converter.ConvertAsync(request, new Progress<double>(), TestContext.Current.CancellationToken));
        Assert.Equal("FFmpeg, the part that converts video and audio, is missing. Install Convert Ultimator again.", error.Message);
    }
}