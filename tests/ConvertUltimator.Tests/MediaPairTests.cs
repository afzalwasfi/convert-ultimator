using ConvertUltimator.Core.Converters.Media;
using ConvertUltimator.Core.Formats;

namespace ConvertUltimator.Tests;

/// <summary>Every pair that is offered: right codec, size, length and streams, and the whole result can be decoded.</summary>
public abstract class MediaPairs(MediaClips clips)
{
    private static readonly Dictionary<string, (string Container, string[] Video, string[] Audio)> Expected = new()
    {
        ["mp4"] = ("mov", ["h264"], ["aac", "mp3", "ac3"]),
        ["mov"] = ("mov", ["h264"], ["aac", "mp3"]),
        ["mkv"] = ("matroska", ["h264", "vp9", "mpeg2video", "theora"], ["aac", "mp3", "opus", "vorbis", "mp2"]),
        ["webm"] = ("matroska", ["vp9"], ["opus", "vorbis"]),
        ["avi"] = ("avi", ["mpeg4"], ["mp3"]),
        ["wmv"] = ("asf", ["wmv2"], ["wmav2"]),
        ["flv"] = ("flv", ["h264"], ["aac"]),
        ["mpg"] = ("mpeg", ["mpeg2video"], ["mp2"]),
        ["ts"] = ("mpegts", ["h264", "mpeg2video"], ["aac", "mp3", "mp2"]),
        ["3gp"] = ("mov", ["h264"], ["aac"]),
        ["ogv"] = ("ogg", ["theora"], ["vorbis", "opus"]),
        ["gif"] = ("gif", ["gif"], []),
        ["mp3"] = ("mp3", [], ["mp3"]),
        ["wav"] = ("wav", [], ["pcm_s16le"]),
        ["m4a"] = ("mov", [], ["aac"]),
        ["aac"] = ("aac", [], ["aac"]),
        ["flac"] = ("flac", [], ["flac"]),
        ["ogg"] = ("ogg", [], ["vorbis"]),
        ["opus"] = ("ogg", [], ["opus"]),
        ["wma"] = ("asf", [], ["wmav2"]),
        ["aiff"] = ("aiff", [], ["pcm_s16be"]),
        ["ac3"] = ("ac3", [], ["ac3"]),
    };

    public static IEnumerable<string> Formats(FormatGroup group) => FileFormats.All.Where(f => f.Group == group).Select(f => f.Id);

    public static TheoryData<string> Videos => [.. Formats(FormatGroup.Video)];

    public static TheoryData<string> Sounds => [.. Formats(FormatGroup.Audio)];

    private protected async Task CheckAsync(string name, string[] targets)
    {
        var source = await clips.ClipAsync(name);
        var before = await clips.ProbeAsync(source);
        var bytes = await File.ReadAllBytesAsync(source, TestContext.Current.CancellationToken);
        var failures = new System.Collections.Concurrent.ConcurrentBag<string>();
        await Parallel.ForEachAsync(targets, new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = TestContext.Current.CancellationToken }, async (to, _) =>
        {
            try
            {
                var (path, _) = await clips.ConvertAsync(source, to);
                await CheckOneAsync(path, to, before);
            }
            catch (Exception ex)
            {
                failures.Add($"{name} to {to}: {ex.Message} {clips.Log.About(source)}");
            }
        });
        Assert.True(failures.IsEmpty, string.Join(Environment.NewLine, failures));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(source, TestContext.Current.CancellationToken));
    }

    private async Task CheckOneAsync(string path, string to, MediaInfo before)
    {
        var (container, video, audio) = Expected[to];
        var after = await clips.ProbeAsync(path);
        Assert.Equal(container, after.Container.Split(',')[0]);
        Assert.True(Math.Abs(after.Duration - MediaClips.Seconds) < 0.25, $"It is {after.Duration} seconds long.");
        Assert.Empty(after.Of(StreamKind.Other));
        if (video.Length == 0)
        {
            Assert.Null(after.Video);
        }
        else
        {
            Assert.Contains(after.Video!.Codec, video);
            Assert.Equal(before.Video!.Shown, after.Video.Shown);
            Assert.InRange(after.Video.Packets, to == "gif" ? 9 : 10, 45);
        }

        if (audio.Length == 0 || before.Audio is null)
        {
            Assert.Null(after.Audio);
        }
        else
        {
            Assert.Contains(after.Audio!.Codec, audio);
            Assert.Equal(before.Audio.Channels, after.Audio.Channels);
        }
    }
}

public sealed class MediaVideoPairTests(MediaClips clips) : MediaPairs(clips)
{
    [Theory]
    [MemberData(nameof(Videos))]
    public async Task From_video(string from)
    {
        var writable = FileFormats.All.Where(f => f.CanWrite && f.Id != from && (f.Group is FormatGroup.Video or FormatGroup.Audio || f.Id == "gif"));
        await CheckAsync("clip." + from, [.. writable.Select(f => f.Id)]);
    }
}

public sealed class MediaSoundPairTests(MediaClips clips) : MediaPairs(clips)
{
    [Theory]
    [MemberData(nameof(Sounds))]
    public async Task From_audio(string from) =>
        await CheckAsync("song." + from, [.. FileFormats.All.Where(f => f.CanWrite && f.Id != from && f.Group == FormatGroup.Audio).Select(f => f.Id)]);

    [Fact]
    public async Task From_animated_gif() => await CheckAsync("clip.gif", ["mp4", "webm"]);
}
