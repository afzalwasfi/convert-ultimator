using System.Net;
using System.Net.Sockets;
using System.Text;
using ConvertUltimator.Core;
using ConvertUltimator.Core.Converters.Media;
using ConvertUltimator.Core.Engine;
using ConvertUltimator.Core.Formats;
using ConvertUltimator.Core.Infrastructure;

namespace ConvertUltimator.Tests;

/// <summary>Shared helpers. The media tests are in several classes because xUnit runs classes side by side.</summary>
public abstract class MediaTestBase(MediaClips clips)
{
    private protected MediaClips Clips { get; } = clips;

    private protected static string[] Picture(string size, double seconds = 1, int rate = 25) => ["-f", "lavfi", "-i", $"testsrc2=size={size}:rate={rate}:duration={seconds}"];

    private protected static string[] Sound(double seconds = 1, int rate = 44100) => ["-f", "lavfi", "-i", $"sine=frequency=440:sample_rate={rate}:duration={seconds}"];

    private protected static readonly string[] H264 = ["-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p"];

    protected sealed class Seen : IProgress<double>
    {
        public List<double> Values { get; } = [];

        public void Report(double value)
        {
            lock (Values)
            {
                Values.Add(value);
            }
        }
    }

    /// <summary>Keeps the arguments, to see what was really asked of ffmpeg.</summary>
    protected sealed class Spy(IProcessRunner inner) : IProcessRunner
    {
        public List<IReadOnlyList<string>> Calls { get; } = [];

        public Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct, string? workingDirectory = null, Encoding? outputEncoding = null, Action<string>? onOutput = null)
        {
            lock (Calls)
            {
                Calls.Add(arguments);
            }

            return inner.RunAsync(fileName, arguments, timeout, ct, workingDirectory, outputEncoding, onOutput);
        }
    }

    private protected async Task<string> Refused(string input, string to, ConvertOptions? options = null) =>
        (await Assert.ThrowsAsync<ConversionException>(() => Clips.ConvertAsync(input, to, options))).Message;

    /// <summary>The same decoded frames. The first and last piece of sound may be cut differently by a container.</summary>
    private protected async Task SameAsync(string a, string b, string stream)
    {
        var (first, second) = (await HashAsync(a, stream), await HashAsync(b, stream));
        Assert.InRange(first.Intersect(second).Count(), Math.Max(10, first.Count - 3), first.Count);
    }

    private protected async Task<HashSet<string>> HashAsync(string path, string stream)
    {
        var hash = Clips.Free("hash.txt");
        await Clips.MakeAsync(hash, "-i", path, "-map", stream, "-f", "framemd5", "-bitexact");
        return [.. (await File.ReadAllLinesAsync(hash, TestContext.Current.CancellationToken)).Where(l => !l.StartsWith('#')).Select(l => l.Split(',')[^1].Trim())];
    }

    private protected async Task<double> SimilarityAsync(string a, string b)
    {
        var log = await Clips.Runner.RunAsync(Clips.Setup.Find()!.Ffmpeg, ["-hide_banner", "-nostdin", "-i", a, "-i", b, "-lavfi", "[0:v]settb=AVTB,setpts=N[x];[1:v]settb=AVTB,setpts=N[y];[x][y]ssim", "-f", "null", "-"], TimeSpan.FromMinutes(1), CancellationToken.None);
        var text = log.StandardError[(log.StandardError.LastIndexOf("All:", StringComparison.Ordinal) + 4)..];
        return double.Parse(text[..text.IndexOf(' ', StringComparison.Ordinal)], System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Whether the middle of the upper edge is red.</summary>
    private protected async Task<bool> TopPixelAsync(string path)
    {
        var raw = await Clips.MakeAsync(Clips.Free("p.rgb"), "-i", path, "-frames:v", "1", "-vf", "crop=2:2:iw/2:4,format=rgb24", "-f", "rawvideo");
        var pixel = await File.ReadAllBytesAsync(raw, TestContext.Current.CancellationToken);
        return pixel[0] > pixel[2];
    }

    private protected async Task<string> FilmAsync()
    {
        await Clips.ClipAsync("clip.mp4");
        var words = Clips.Free("words.srt");
        await File.WriteAllTextAsync(words, "1\n00:00:00,100 --> 00:00:00,900\nGrüße\n", TestContext.Current.CancellationToken);
        var chapters = Clips.Free("chapters.txt");
        await File.WriteAllTextAsync(chapters, ";FFMETADATA1\ntitle=Film\nartist=Someone\ncomment=Private\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=0\nEND=500\ntitle=One\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=500\nEND=1000\ntitle=Two\n", TestContext.Current.CancellationToken);
        return await Clips.MakeAsync(Clips.Free("film.mkv"),
            [.. Picture("160x120"), .. Sound(), .. Sound(), "-i", words, "-i", chapters, "-map", "0", "-map", "1", "-map", "2", "-map", "3", "-map_metadata", "4", "-map_chapters", "4",
                .. H264, "-c:a", "aac", "-c:s", "srt", "-metadata:s:a:0", "language=ger", "-metadata:s:a:1", "language=eng"]);
    }
}
