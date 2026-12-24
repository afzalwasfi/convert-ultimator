using ConvertUltimator.Core;
using ConvertUltimator.Core.Converters.Media;
using ConvertUltimator.Core.Formats;
using ConvertUltimator.Core.Infrastructure;

[assembly: AssemblyFixture(typeof(ConvertUltimator.Tests.MediaClips))]

namespace ConvertUltimator.Tests;

/// <summary>
/// Small clips made once with FFmpeg and shared by all media tests. Without FFmpeg those tests are skipped.
/// When CU_TEST_FFMPEG names a folder, only the copy in it is used and it has to be there: that is how the
/// Windows build makes sure that the copy it ships is the one that was tested.
/// </summary>
public sealed class MediaClips : IDisposable
{
    public const double Seconds = 1.2;

    private static readonly string? Only = Environment.GetEnvironmentVariable("CU_TEST_FFMPEG") is { Length: > 0 } folder ? folder : null;

    private readonly string _folder = Directory.CreateTempSubdirectory("cu-media-").FullName;
    private readonly Lazy<Task> _made;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<Task<string>>> _shared = new();
    private int _jobs;

    public MediaClips()
    {
        Finder = new FfmpegFinder(Path.Combine(_folder, "app"), Only ?? Environment.GetEnvironmentVariable("PATH"));
        Converter = new FfmpegConverter(new ProcessRunner(), Log, Finder);
        _made = new Lazy<Task>(MakeAllAsync);
    }

    /// <summary>Waits longer for the last output than the app does, because the test PC can be very busy.</summary>
    public ProcessRunner Runner { get; } = new(TimeSpan.FromSeconds(30));

    public Lines Log { get; } = new();

    public FfmpegFinder Finder { get; }

    /// <summary>The programs that the tests use. Skips the test when there are none.</summary>
    public FfmpegTools Tools
    {
        get
        {
            var tools = Finder.Find();
            Assert.False(tools is null && Only is not null, $"FFmpeg is not in {Only}.");
            Assert.SkipWhen(tools is null, "FFmpeg is not installed.");
            return tools!;
        }
    }

    public FfmpegConverter Converter { get; }

    /// <summary>Kept so that a failed test can show what FFmpeg said.</summary>
    public sealed class Lines : IAppLog
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _all = new();

        public void Info(string message) => _all.Enqueue(message);

        public void Warn(string message) => _all.Enqueue(message);

        public void Error(string message, Exception? exception = null) => _all.Enqueue($"{message} {exception?.Message}");

        public string About(string path) => string.Join(" | ", _all.Where(l => l.Contains(path, StringComparison.Ordinal)));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
            // A stopped program can hold a file a moment longer.
        }
    }

    public async Task<string> ClipAsync(string name)
    {
        _ = Tools;
        await _made.Value;
        return Path.Combine(_folder, name);
    }

    public string Free(string name) => Path.Combine(Directory.CreateDirectory(Path.Combine(_folder, "job" + Interlocked.Increment(ref _jobs))).FullName, name);

    /// <summary>A file that several tests read; made once.</summary>
    public Task<string> SharedAsync(string name, Func<string, Task<string>> make) =>
        _shared.GetOrAdd(name, n => new Lazy<Task<string>>(() => make(Free(n)))).Value;

    /// <summary>Runs ffmpeg as it is, to make an unusual file.</summary>
    public async Task<string> MakeAsync(string path, params string[] arguments)
    {
        var result = await Runner.RunAsync(Tools.Ffmpeg, ["-hide_banner", "-nostdin", "-v", "error", "-y", .. arguments, path], TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.True(result.ExitCode == 0, $"{Path.GetFileName(path)}: {result.StandardError}");
        return path;
    }

    /// <summary>Also decodes all of it, so a broken file can't pass.</summary>
    internal async Task<MediaInfo> ProbeAsync(string path)
    {
        var result = await Runner.RunAsync(Tools.Ffprobe, ["-v", "error", "-show_format", "-show_streams", "-count_packets", "-count_frames", "-of", "json", path], TimeSpan.FromMinutes(1), CancellationToken.None);

        // Ubuntu's older ffprobe says this at the end of every WebM, also of its own.
        var complaints = result.StandardError.Split('\n').Where(l => l.Trim().Length > 0 && !l.Contains("Error parsing Opus packet header", StringComparison.Ordinal));
        Assert.True(result.ExitCode == 0 && !complaints.Any(), $"{Path.GetFileName(path)}: {result.StandardError}");
        return MediaInfo.Parse(result.StandardOutput);
    }

    /// <summary>All of what ffprobe says, for tags and chapters.</summary>
    public async Task<string> DescribeAsync(string path) =>
        (await Runner.RunAsync(Tools.Ffprobe, ["-v", "error", "-show_format", "-show_streams", "-show_chapters", "-of", "json", path], TimeSpan.FromMinutes(1), CancellationToken.None, outputEncoding: System.Text.Encoding.UTF8)).StandardOutput;

    public async Task<(string Path, string? Note)> ConvertAsync(string input, string to, ConvertOptions? options = null, IProgress<double>? progress = null)
    {
        var format = FileFormats.Get(to);
        var output = Free("result" + format.Extension);
        var work = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(output)!, "work")).FullName;
        var request = new ConversionRequest([input], FileFormats.OfFile(input)!, format, output, work, options ?? new ConvertOptions());
        Assert.True(Converter.Score(request.From, format, request.Options) > 0, $"{request.From.Id} to {to} is not offered.");
        var result = await Converter.ConvertAsync(request, progress ?? new Progress<double>(), TestContext.Current.CancellationToken);
        Assert.Equal([output], result.Outputs);
        return (output, result.Note);
    }

    private async Task MakeAllAsync()
    {
        string At(string name) => Path.Combine(_folder, name);
        string[] picture = ["-f", "lavfi", "-i", $"testsrc2=size=160x120:rate=25:duration={Seconds}"];
        string[] sound = ["-f", "lavfi", "-i", $"sine=frequency=440:sample_rate=44100:duration={Seconds}"];
        string[] tags = ["-metadata", "title=Holiday", "-metadata", "artist=Someone"];
        await MakeAsync(At("clip.mp4"), [.. picture, .. sound, "-ac", "2", "-pix_fmt", "yuv420p", "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", .. tags]);
        await MakeAsync(At("song.wav"), [.. sound, "-ac", "2", .. tags]);

        // Ubuntu's FFmpeg can read phone sound but not write it. Then the song is silence made by hand.
        var writesPhoneSound = (await Runner.RunAsync(Setup.Find()!.Ffmpeg, ["-hide_banner", "-encoders"], TimeSpan.FromMinutes(1), CancellationToken.None)).StandardOutput.Contains("libopencore_amrnb", StringComparison.Ordinal);
        string[] phone = writesPhoneSound ? ["-c:a", "libopencore_amrnb", "-b:a", "12.2k"] : ["-c:a", "aac"];
        if (writesPhoneSound)
        {
            await MakeAsync(At("song.amr"), ["-i", At("song.wav"), "-ar", "8000", "-ac", "1", .. phone]);
        }
        else
        {
            byte[] frame = [0x3C, .. new byte[31]];
            await File.WriteAllBytesAsync(At("song.amr"), [.. "#!AMR\n"u8, .. Enumerable.Repeat(frame, (int)(Seconds * 50)).SelectMany(f => f)]);
        }

        (string Name, string[] Codecs)[] others =
        [
            ("clip.mov", ["-c", "copy"]),
            ("clip.mkv", ["-c", "copy"]),
            ("clip.flv", ["-c", "copy"]),
            ("clip.ts", ["-c", "copy"]),
            ("clip.webm", ["-c:v", "libvpx-vp9", "-deadline", "realtime", "-cpu-used", "8", "-c:a", "libopus"]),
            ("clip.avi", ["-c:v", "mpeg4", "-c:a", "libmp3lame"]),
            ("clip.wmv", ["-c:v", "wmv2", "-c:a", "wmav2"]),
            ("clip.mpg", ["-c:v", "mpeg2video", "-c:a", "mp2"]),
            ("clip.3gp", ["-s", "176x144", "-c:v", "h263", "-ar", "8000", "-ac", "1", .. phone]),
            ("clip.ogv", ["-c:v", "libtheora", "-c:a", "libvorbis"]),
            ("clip.gif", ["-vf", "fps=10"]),
        ];
        (string Name, string[] Codecs)[] songs =
        [
            ("song.mp3", ["-c:a", "libmp3lame"]),
            ("song.m4a", ["-c:a", "aac"]),
            ("song.aac", ["-c:a", "aac"]),
            ("song.flac", ["-c:a", "flac"]),
            ("song.ogg", ["-c:a", "libvorbis"]),
            ("song.opus", ["-c:a", "libopus"]),
            ("song.wma", ["-c:a", "wmav2"]),
            ("song.aiff", ["-write_id3v2", "1"]),
            ("song.ac3", ["-c:a", "ac3"]),
        ];
        await Parallel.ForEachAsync(others.Select(o => (o, "clip.mp4")).Concat(songs.Select(o => (o, "song.wav"))), new ParallelOptions { MaxDegreeOfParallelism = 4 }, async (x, _) =>
            await MakeAsync(At(x.o.Name), ["-i", At(x.Item2), .. x.o.Codecs]));
    }
}
