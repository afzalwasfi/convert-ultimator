using System.Net;
using System.Net.Sockets;
using System.Text;
using ConvertUltimator.Core;
using ConvertUltimator.Core.Converters.Media;
using ConvertUltimator.Core.Engine;
using ConvertUltimator.Core.Formats;
using ConvertUltimator.Core.Infrastructure;

namespace ConvertUltimator.Tests;

/// <summary>Hostile and damaged files, stopping, and what is offered.</summary>
public sealed class MediaSafetyTests(MediaClips clips) : MediaTestBase(clips)
{
    [Fact]
    public async Task Names_that_look_like_options_or_patterns_are_only_names()
    {
        var clip = await Clips.ClipAsync("clip.mp4");
        var odd = Clips.Free("-i %03d 'ü' [1];#&.mp4");
        File.Copy(clip, odd);
        Assert.Equal("h264", (await Clips.ProbeAsync((await Clips.ConvertAsync(odd, "mkv")).Path)).Video!.Codec);
        Assert.Equal("gif", (await Clips.ProbeAsync((await Clips.ConvertAsync(odd, "gif")).Path)).Video!.Codec);
    }

    /// <summary>FFmpeg on its own does open the second file through these, which is checked first.</summary>
    [Theory]
    [InlineData("a.mp3", "ffconcat version 1.0\nfile 'secret.mp4'\n", "concat")]
    [InlineData("a.mkv", "<?xml version=\"1.0\"?><MPD xmlns=\"urn:mpeg:dash:schema:mpd:2011\" profiles=\"urn:mpeg:dash:profile:isoff-on-demand:2011\" type=\"static\" mediaPresentationDuration=\"PT1S\" minBufferTime=\"PT1S\"><Period><AdaptationSet mimeType=\"video/mp4\" contentType=\"video\"><Representation id=\"1\" bandwidth=\"1000\" codecs=\"avc1.42c01e\" width=\"160\" height=\"120\"><BaseURL>secret.mp4</BaseURL></Representation></AdaptationSet></Period></MPD>", "dash")]
    public async Task A_playlist_in_disguise_reaches_no_other_file(string name, string text, string kind)
    {
        var clip = await Clips.ClipAsync("clip.mp4");
        var trap = Clips.Free(name);
        await Clips.MakeAsync(Path.Combine(Path.GetDirectoryName(trap)!, "secret.mp4"), "-i", clip, "-c", "copy", "-movflags", "+frag_keyframe+empty_moov+default_base_moof");
        await File.WriteAllTextAsync(trap, text, TestContext.Current.CancellationToken);
        var open = await Clips.DescribeAsync(trap);
        Assert.SkipWhen(!open.Contains("h264", StringComparison.Ordinal), $"This FFmpeg does not open {kind} by itself.");
        Assert.Contains("isn't a real", await Refused(trap, kind == "concat" ? "wav" : "webm"), StringComparison.Ordinal);
    }

    /// <summary>FFmpeg 9.1 already refuses these without help; older ones that a Linux system brings may not.</summary>
    [Theory]
    [InlineData("a.mp4")]
    [InlineData("a.avi")]
    [InlineData("a.ts")]
    public async Task A_web_playlist_in_disguise_reaches_no_server(string name)
    {
        await Clips.ClipAsync("clip.mp4");
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var trap = Clips.Free(name);
        await File.WriteAllTextAsync(trap, $"#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:2\n#EXTINF:1.2,\nhttp://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}/x.ts\n#EXT-X-ENDLIST\n", TestContext.Current.CancellationToken);
        Assert.Contains("isn't a real", await Refused(trap, "webm"), StringComparison.Ordinal);
        Assert.False(server.Pending());
    }

    [Fact]
    public async Task Every_start_of_ffmpeg_is_locked_down()
    {
        var clip = await Clips.ClipAsync("clip.mp4");
        var spy = new Spy(Clips.Runner);
        var output = Clips.Free("result.gif");
        var work = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(output)!, "work")).FullName;
        await new FfmpegConverter(spy, NullAppLog.Instance, Clips.Finder).ConvertAsync(
            new ConversionRequest([clip], FileFormats.Get("mp4"), FileFormats.Get("gif"), output, work, new ConvertOptions()), new Seen(), TestContext.Current.CancellationToken);
        Assert.Equal(3, spy.Calls.Count);
        Assert.All(spy.Calls, call =>
        {
            var list = call.ToList();
            var input = list.IndexOf("-i");
            Assert.Equal(Path.GetFullPath(clip), list[input + 1]);
            Assert.Equal("file", list[list.IndexOf("-protocol_whitelist") + 1]);
            Assert.InRange(list.IndexOf("-format_whitelist"), 0, input);
        });
        Assert.All(spy.Calls.Skip(1), call => Assert.Contains("-nostdin", call));
    }

    /// <summary>Loses the first answers, as an overloaded PC can.</summary>
    private sealed class Forgetful(IProcessRunner inner, int times) : IProcessRunner
    {
        public async Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct, string? workingDirectory = null, Encoding? outputEncoding = null, Action<string>? onOutput = null)
        {
            var result = await inner.RunAsync(fileName, arguments, timeout, ct, workingDirectory, outputEncoding, onOutput);
            return times-- > 0 ? result with { StandardOutput = result.StandardOutput[..(result.StandardOutput.Length / 2)] } : result;
        }
    }

    [Theory]
    [InlineData(2, null)]
    [InlineData(3, "FFmpeg did not answer. Close some programs and try again.")]
    public async Task A_lost_answer_never_blames_the_file(int times, string? message)
    {
        var clip = await Clips.ClipAsync("clip.mp4");
        var output = Clips.Free("result.mkv");
        var converting = new FfmpegConverter(new Forgetful(Clips.Runner, times), NullAppLog.Instance, Clips.Finder).ConvertAsync(
            new ConversionRequest([clip], FileFormats.Get("mp4"), FileFormats.Get("mkv"), output, Path.GetDirectoryName(output)!, new ConvertOptions()), new Seen(), TestContext.Current.CancellationToken);
        Assert.Equal(message, (await Record.ExceptionAsync(() => converting))?.Message);
    }

    [Fact]
    public async Task Damaged_and_unsuitable_files_are_explained()
    {
        var clip = await Clips.ClipAsync("clip.mp4");
        var ct = TestContext.Current.CancellationToken;
        var bad = Clips.Free("bad.mp4");
        await File.WriteAllBytesAsync(bad, [.. Enumerable.Range(0, 5000).Select(i => (byte)(i * 31))], ct);
        Assert.Equal("This file is damaged or isn't a real MP4 file.", await Refused(bad, "mkv"));
        var empty = Clips.Free("empty.mp4");
        await File.WriteAllBytesAsync(empty, [], ct);
        Assert.Equal("The file is empty.", await Refused(empty, "mkv"));

        var silent = await Clips.MakeAsync(Clips.Free("silent.mp4"), "-i", clip, "-an", "-c", "copy");
        Assert.Equal("There is no sound in this file.", await Refused(silent, "mp3"));
        Assert.Null((await Clips.ProbeAsync((await Clips.ConvertAsync(silent, "webm")).Path)).Audio);
        var blind = await Clips.MakeAsync(Clips.Free("blind.mp4"), "-i", clip, "-vn", "-c", "copy");
        Assert.Contains("only sound", await Refused(blind, "webm"), StringComparison.Ordinal);
        var still = await Clips.MakeAsync(Clips.Free("still.gif"), "-i", clip, "-frames:v", "1");
        Assert.Contains("single picture", await Refused(still, "mp4"), StringComparison.Ordinal);
        await Assert.ThrowsAsync<FileNotFoundException>(() => Clips.ConvertAsync(Clips.Free("gone.mp4"), "mkv"));
    }

    [Theory]
    [InlineData("mkv")]
    [InlineData("webm")]
    public async Task A_cut_off_file_gives_what_is_left_and_says_so(string to)
    {
        await Clips.ClipAsync("clip.mp4");
        var whole = await Clips.MakeAsync(Clips.Free("a.mp4"), [.. Picture("160x120", 12, 10), .. H264, "-g", "10", "-movflags", "+faststart"]);
        var cut = Clips.Free("cut.mp4");
        await File.WriteAllBytesAsync(cut, (await File.ReadAllBytesAsync(whole, TestContext.Current.CancellationToken))[..(int)(new FileInfo(whole).Length / 2)], TestContext.Current.CancellationToken);
        var (path, note) = await Clips.ConvertAsync(cut, to);
        Assert.Contains("seems to be damaged. Only the first", note, StringComparison.Ordinal);
        Assert.True(new FileInfo(path).Length > 1000);
    }

    [Fact]
    public async Task Progress_only_goes_up_and_ends_at_one()
    {
        await Clips.ClipAsync("clip.mp4");
        var source = await Clips.MakeAsync(Clips.Free("a.mp4"), [.. Picture("640x360", 8), .. H264]);
        var seen = new Seen();
        await Clips.ConvertAsync(source, "webm", new ConvertOptions(TargetBytes: 400_000), seen);
        Assert.Equal(seen.Values.Order(), seen.Values);
        Assert.Equal(1, seen.Values[^1]);
        Assert.Contains(seen.Values, v => v is > 0.05 and < 0.95);
    }

    [Fact]
    public async Task Stopping_is_quick()
    {
        await Clips.ClipAsync("clip.mp4");
        var source = await Clips.MakeAsync(Clips.Free("a.mp4"), [.. Picture("1280x720", 20), .. H264]);
        using var stop = new CancellationTokenSource();
        var output = Clips.Free("result.webm");
        var work = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(output)!, "work")).FullName;
        var running = Clips.Converter.ConvertAsync(new ConversionRequest([source], FileFormats.Get("mp4"), FileFormats.Get("webm"), output, work, new ConvertOptions(Quality: 100)), new Seen(), stop.Token);
        while (!File.Exists(output) && !running.IsCompleted)
        {
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        var watch = System.Diagnostics.Stopwatch.StartNew();
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);

        // Usually well under half a second; more is allowed for a busy test machine.
        Assert.InRange(watch.ElapsedMilliseconds, 0, 1500);

        // Nothing holds the files any more, so the engine can clean up.
        Directory.Delete(Path.GetDirectoryName(output)!, recursive: true);
    }

    [Fact]
    public void Only_real_conversions_are_offered()
    {
        var converter = Clips.Converter;
        int Score(string from, string to, ConvertOptions? options = null) => converter.Score(FileFormats.Get(from), FileFormats.Get(to), options ?? new ConvertOptions());
        Assert.True(Score("m4v", "3g2") > 0 && Score("m4b", "mp3") > 0 && Score("vob", "webm") > 0 && Score("gif", "mp4") > 0 && Score("mkv", "gif") > 0);
        Assert.All(new[] { ("mp3", "mp4"), ("png", "mp4"), ("mp4", "png"), ("gif", "gif"), ("mp3", "amr"), ("mp3", "gif"), ("gif", "mp3"), ("mp4", "mp4"), ("pdf", "mp3") }, p => Assert.Equal(0, Score(p.Item1, p.Item2)));
        Assert.True(Score("mp4", "mp4", new(Compress: true)) > 0 && Score("mp4", "mp4", new(Resize: ResizeMode.Percent, Width: 50)) > 0 && Score("mp3", "mp3", new(Compress: true)) > 0);
        Assert.Equal(0, Score("mp3", "mp3", new(Resize: ResizeMode.Percent, Width: 50)));
    }

    [Fact]
    public void Progress_survives_lines_cut_in_half()
    {
        var seen = new Seen();
        var reader = new ProgressReader(10, seen);
        foreach (var piece in new[] { "frame=1\nout_time_us=N/A\nout_ti", "me_us=25000", "00\r\nprogress=continue\n", "out_time_us=5000000\n" })
        {
            reader.Add(piece);
        }

        Assert.Equal([0.25, 0.5], seen.Values);
        Assert.Equal(5, reader.Reached);
    }
}
