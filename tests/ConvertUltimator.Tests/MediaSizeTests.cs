using System.Net;
using System.Net.Sockets;
using System.Text;
using ConvertUltimator.Core;
using ConvertUltimator.Core.Converters.Media;
using ConvertUltimator.Core.Engine;
using ConvertUltimator.Core.Formats;
using ConvertUltimator.Core.Infrastructure;

namespace ConvertUltimator.Tests;

/// <summary>Compressing, a chosen file size, and resizing.</summary>
public sealed class MediaSizeTests(MediaClips clips) : MediaTestBase(clips)
{
    [Theory]
    [InlineData("mp4")]
    [InlineData("webm")]
    [InlineData("mkv")]
    [InlineData("avi")]
    [InlineData("wmv")]
    [InlineData("mpg")]
    [InlineData("mov")]
    [InlineData("flv")]
    [InlineData("ts")]
    [InlineData("3gp")]
    [InlineData("ogv")]
    public async Task Compressing_a_video_is_clearly_smaller_and_still_good(string format)
    {
        await Clips.ClipAsync("clip.mp4");
        string[] codec = format switch
        {
            "webm" => ["-c:v", "libvpx-vp9", "-deadline", "realtime", "-cpu-used", "8", "-b:v", "0", "-crf", "15"],
            "avi" => ["-c:v", "mpeg4", "-q:v", "2"],
            "wmv" => ["-c:v", "wmv2", "-q:v", "2"],
            "ogv" => ["-c:v", "libtheora", "-q:v", "10"],
            "mpg" => ["-c:v", "mpeg2video", "-q:v", "2"],
            _ => [.. H264, "-crf", "12"],
        };
        var source = await Clips.MakeAsync(Clips.Free("big." + format), ["-f", "lavfi", "-i", "mandelbrot=size=320x240:rate=25", "-t", "1.5", "-pix_fmt", "yuv420p", .. codec]);
        var (path, _) = await Clips.ConvertAsync(source, format, new ConvertOptions(Compress: true));
        Assert.InRange(new FileInfo(path).Length, 1000, new FileInfo(source).Length * 0.7);
        Assert.Equal((320, 240), (await Clips.ProbeAsync(path)).Video!.Shown);
        Assert.InRange(await SimilarityAsync(path, source), 0.9, 1);
    }

    [Fact]
    public async Task Compressing_what_is_already_small_changes_nothing()
    {
        await Clips.ClipAsync("clip.mp4");
        var source = await Clips.MakeAsync(Clips.Free("small.mp4"), [.. Picture("160x120"), "-pix_fmt", "yuv420p", "-c:v", "libx264", "-preset", "slow", "-crf", "42", "-metadata", "title=Private"]);
        var last = new List<JobReport>();
        await new ConversionEngine([Clips.Converter], NullAppLog.Instance, Path.Combine(Path.GetDirectoryName(source)!, "temp")).RunAsync(
            [new SourceFile(source, FileFormats.Get("mp4"), 1)], null, new ConvertOptions(Compress: true), new OutputPlace(null), last.Add, TestContext.Current.CancellationToken);
        Assert.Equal(JobStage.AlreadySmall, last[^1].Stage);

        // Private details are removed all the same, without touching the picture.
        var (clean, _) = await Clips.ConvertAsync(source, "mp4", new ConvertOptions(Compress: true, RemoveMetadata: true));
        Assert.DoesNotContain("Private", await Clips.DescribeAsync(clean), StringComparison.Ordinal);
        await SameAsync(source, clean, "0:v");
    }

    [Theory]
    [InlineData("mp3")]
    [InlineData("m4a")]
    [InlineData("ogg")]
    [InlineData("opus")]
    [InlineData("wma")]
    [InlineData("flac")]
    [InlineData("wav")]
    [InlineData("aac")]
    [InlineData("ac3")]
    [InlineData("aiff")]
    public async Task Compressing_sound_is_smaller(string format)
    {
        await Clips.ClipAsync("clip.mp4");
        var lossless = format is "flac" or "wav" or "aiff";
        var source = await Clips.MakeAsync(Clips.Free("a." + format), ["-f", "lavfi", "-i", "anoisesrc=color=pink:amplitude=0.3:duration=2:sample_rate=48000", "-ac", "2", .. lossless
            ? (string[])["-c:a", format switch { "wav" => "pcm_s24le", "aiff" => "pcm_s24be", _ => "flac" }, "-sample_fmt", "s32"]
            : ["-b:a", "256k"]]);
        var (path, _) = await Clips.ConvertAsync(source, format, new ConvertOptions(Compress: true));
        Assert.InRange(new FileInfo(path).Length, 1000, new FileInfo(source).Length * 0.8);
        Assert.InRange((await Clips.ProbeAsync(path)).Duration, 1.9, 2.1);
    }

    [Theory]
    [InlineData("mp4", 120_000)]
    [InlineData("webm", 100_000)]
    [InlineData("mkv", 60_000)]
    [InlineData("avi", 200_000)]
    [InlineData("mpg", 250_000)]
    [InlineData("wmv", 200_000)]
    [InlineData("ogv", 200_000)]
    [InlineData("ts", 150_000)]
    [InlineData("gif", 150_000)]
    [InlineData("mp3", 20_000)]
    [InlineData("opus", 12_000)]
    [InlineData("ogg", 20_000)]
    [InlineData("ac3", 20_000)]
    public async Task Ends_below_the_chosen_size(string to, long bytes)
    {
        await Clips.ClipAsync("clip.mp4");
        var source = await Clips.SharedAsync("fractal.mov", p => Clips.MakeAsync(p, ["-f", "lavfi", "-i", "mandelbrot=size=320x180:rate=25", .. Sound(3), "-t", "3", .. H264, "-crf", "10", "-c:a", "aac"]));
        var (path, _) = await Clips.ConvertAsync(source, to, new ConvertOptions(TargetBytes: bytes));
        Assert.InRange(new FileInfo(path).Length, bytes * 0.3, bytes);
        Assert.InRange((await Clips.ProbeAsync(path)).Duration, 2.7, 3.3);
    }

    [Fact]
    public async Task A_size_that_cannot_be_reached_is_explained()
    {
        var clip = await Clips.ClipAsync("clip.mp4");
        Assert.Contains("too small", await Refused(clip, "mp4", new ConvertOptions(TargetBytes: 5000)), StringComparison.Ordinal);
        Assert.Contains("too small", await Refused(clip, "mp3", new ConvertOptions(TargetBytes: 2000)), StringComparison.Ordinal);
        Assert.Contains("Choose MP3", await Refused(clip, "wav", new ConvertOptions(TargetBytes: 20_000)), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("mp4", ResizeMode.Fit, 100, 100, 100, 74)] // 320x240 in 100x100 is 100x75, made even.
    [InlineData("mp4", ResizeMode.Fit, 0, 120, 160, 120)]
    [InlineData("mp4", ResizeMode.Fit, 1000, 1000, 320, 240)]
    [InlineData("webm", ResizeMode.Fill, 100, 200, 100, 200)]
    [InlineData("avi", ResizeMode.Percent, 50, 0, 160, 120)]
    [InlineData("mov", ResizeMode.Percent, 200, 0, 640, 480)]
    [InlineData("gif", ResizeMode.Fill, 99, 55, 99, 55)]
    public async Task Resizes(string to, ResizeMode mode, int width, int height, int expectedWidth, int expectedHeight)
    {
        await Clips.ClipAsync("clip.mp4");
        var source = await Clips.SharedAsync("resize.mp4", p => Clips.MakeAsync(p, [.. Picture("320x240", 0.5), .. H264]));
        var after = await Clips.ProbeAsync((await Clips.ConvertAsync(source, to, new ConvertOptions(Resize: mode, Width: width, Height: height))).Path);
        Assert.Equal((expectedWidth, expectedHeight), after.Video!.Shown);
        Assert.Equal(1, after.Video.PixelShape);
    }

    [Theory]
    [InlineData("mp4", "161x121", 160, 120)]
    [InlineData("webm", "33x17", 32, 16)]
    [InlineData("mpg", "101x99", 100, 100)]
    [InlineData("wmv", "101x99", 100, 100)]
    [InlineData("ogv", "101x99", 100, 100)]
    public async Task Odd_sizes_work(string to, string size, int width, int height)
    {
        await Clips.ClipAsync("clip.mp4");
        var source = await Clips.MakeAsync(Clips.Free("a.mkv"), [.. Picture(size, 0.6, 15), "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv444p"]);
        var after = (await Clips.ProbeAsync((await Clips.ConvertAsync(source, to)).Path)).Video!;
        Assert.InRange(after.Width, width - 2, width + 2);
        Assert.InRange(after.Height, height - 2, height + 2);
        Assert.Equal(("yuv420p", 0), (after.PixelFormat, after.Width % 2));
    }

    [Fact]
    public async Task Wide_pixels_become_square()
    {
        await Clips.ClipAsync("clip.mp4");
        var dvd = await Clips.MakeAsync(Clips.Free("a.mpg"), [.. Picture("720x576", 0.4), "-vf", "setsar=64/45", "-c:v", "mpeg2video", "-aspect", "16:9"]);
        Assert.Equal((1024, 576), (await Clips.ProbeAsync((await Clips.ConvertAsync(dvd, "mp4")).Path)).Video!.Shown);
    }

    [Fact]
    public async Task Browser_recordings_without_a_length_can_reach_a_size()
    {
        await Clips.ClipAsync("clip.mp4");
        var live = await Clips.MakeAsync(Clips.Free("a.webm"), [.. Picture("320x240", 3), "-c:v", "libvpx-vp9", "-deadline", "realtime", "-cpu-used", "8", "-live", "1"]);
        Assert.Equal(0, (await Clips.ProbeAsync(live)).Duration);
        var (path, _) = await Clips.ConvertAsync(live, "mp4", new ConvertOptions(TargetBytes: 80_000));
        Assert.InRange(new FileInfo(path).Length, 20_000, 80_000);
        Assert.InRange((await Clips.ProbeAsync(path)).Duration, 2.8, 3.2);
    }
}
