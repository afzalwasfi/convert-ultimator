using System.Net;
using System.Net.Sockets;
using System.Text;
using ConvertUltimator.Core;
using ConvertUltimator.Core.Converters.Media;
using ConvertUltimator.Core.Engine;
using ConvertUltimator.Core.Formats;
using ConvertUltimator.Core.Infrastructure;

namespace ConvertUltimator.Tests;

/// <summary>What is kept, copied or changed in files that are not as simple as the ones in <see cref="MediaVideoPairTests"/>.</summary>
public sealed class MediaTests(MediaClips clips) : MediaTestBase(clips)
{
    [Theory]
    [InlineData("mp4", "mkv")]
    [InlineData("mov", "mp4")]
    [InlineData("mkv", "ts")]
    [InlineData("flv", "mov")]
    public async Task Streams_that_fit_are_moved_without_loss(string from, string to)
    {
        var source = await Clips.ClipAsync("clip." + from);
        var (path, note) = await Clips.ConvertAsync(source, to);
        Assert.Null(note);
        await SameAsync(source, path, "0:v");
        await SameAsync(source, path, "0:a");
    }

    [Fact]
    public async Task Sound_in_a_video_is_taken_out_without_loss()
    {
        var source = await Clips.ClipAsync("clip.mp4");
        await SameAsync(source, (await Clips.ConvertAsync(source, "m4a")).Path, "0:a");
    }

    [Fact]
    public async Task Only_the_picture_is_encoded_when_the_sound_fits()
    {
        await Clips.ClipAsync("clip.mp4");
        var source = await Clips.MakeAsync(Clips.Free("a.mkv"), [.. Picture("160x120"), .. Sound(), "-c:v", "mpeg4", "-c:a", "aac"]);
        var (path, _) = await Clips.ConvertAsync(source, "mp4");
        Assert.Equal("h264", (await Clips.ProbeAsync(path)).Video!.Codec);
        await SameAsync(source, path, "0:a");
    }

    [Theory]
    [InlineData("mov", true)]
    [InlineData("mkv", false)]
    [InlineData("webm", false)]
    [InlineData("gif", false)]
    public async Task A_phone_video_stays_upright(string to, bool copied)
    {
        // Left half red, right half blue, marked to be turned: red ends up at the top or bottom, never left.
        await Clips.ClipAsync("clip.mp4");
        var flat = await Clips.MakeAsync(Clips.Free("flat.mp4"), ["-f", "lavfi", "-i", "color=red:size=80x90:rate=10:duration=1", "-f", "lavfi", "-i", "color=blue:size=80x90:rate=10:duration=1", "-filter_complex", "hstack", .. H264]);
        var source = await Clips.MakeAsync(Clips.Free("a.mp4"), "-display_rotation", "90", "-i", flat, "-c", "copy");
        Assert.Equal((90, 160), (await Clips.ProbeAsync(source)).Video!.Shown);

        var (path, _) = await Clips.ConvertAsync(source, to);
        var after = await Clips.ProbeAsync(path);
        Assert.Equal((90, 160, copied), (after.Video!.Shown.Width, after.Video.Shown.Height, after.Video.Rotation != 0));
        Assert.Equal(await TopPixelAsync(source), await TopPixelAsync(path));

        var small = await Clips.ProbeAsync((await Clips.ConvertAsync(source, "mp4", new ConvertOptions(Resize: ResizeMode.Fit, Height: 80))).Path);
        Assert.Equal((44, 80), small.Video!.Shown);
    }

    [Theory]
    [InlineData("mp4", "mov_text")]
    [InlineData("mov", "mov_text")]
    [InlineData("webm", "webvtt")]
    [InlineData("avi", null)]
    public async Task Subtitles_chapters_languages_and_tags_are_kept(string to, string? subtitles)
    {
        var (path, note) = await Clips.ConvertAsync(await Clips.SharedAsync("film.mkv", FilmAsync), to);
        var after = await Clips.ProbeAsync(path);
        Assert.Equal(subtitles, after.Of(StreamKind.Subtitle).SingleOrDefault()?.Codec);
        Assert.Equal(subtitles is null ? "The subtitles were left out." : null, note);
        Assert.Equal(2, after.Of(StreamKind.Audio).Count());
        var all = await Clips.DescribeAsync(path);
        Assert.Contains("\"Film\"", all, StringComparison.Ordinal);
        if (subtitles is not null)
        {
            Assert.Equal(["ger", "eng"], after.Of(StreamKind.Audio).Select(a => a.Language));
            Assert.Contains("\"Two\"", all, StringComparison.Ordinal);
            var text = await Clips.MakeAsync(Clips.Free("back.srt"), "-i", path, "-map", "0:s");
            Assert.Contains("Grüße", await File.ReadAllTextAsync(text, TestContext.Current.CancellationToken), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("mp4")]
    [InlineData("mov")]
    [InlineData("3gp")]
    public async Task Starts_to_play_at_once_and_has_no_time_code_track(string to)
    {
        await Clips.ClipAsync("clip.mp4");
        var camera = await Clips.SharedAsync("camera.mov", p => Clips.MakeAsync(p, [.. Picture("160x120"), .. H264, "-timecode", "01:00:00:00"]));
        Assert.NotEmpty((await Clips.ProbeAsync(camera)).Of(StreamKind.Other));
        var (path, _) = await Clips.ConvertAsync(camera, to, new ConvertOptions(Compress: true));
        Assert.Empty((await Clips.ProbeAsync(path)).Of(StreamKind.Other));
        var text = Encoding.Latin1.GetString(await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken));
        Assert.InRange(text.IndexOf("moov", StringComparison.Ordinal), 1, text.IndexOf("mdat", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Leaving_out_a_sound_track_is_mentioned()
    {
        var (path, note) = await Clips.ConvertAsync(await Clips.SharedAsync("film.mkv", FilmAsync), "flv");
        Assert.Equal("Only the main sound track was kept. The subtitles were left out.", note);
        Assert.Single((await Clips.ProbeAsync(path)).Of(StreamKind.Audio));
    }

    [Fact]
    public async Task Details_are_removed_but_languages_stay()
    {
        await Clips.ClipAsync("clip.mp4");
        var phone = await Clips.MakeAsync(Clips.Free("a.mov"),
            [.. Picture("160x120", 0.5), .. Sound(0.5), .. H264, "-c:a", "aac", "-metadata", "title=Private", "-metadata", "location=+51.5-000.1/", "-metadata", "creation_time=2024-05-06T07:08:09Z", "-metadata:s:a:0", "language=ger"]);
        Assert.Contains("+51.5", await Clips.DescribeAsync(phone), StringComparison.Ordinal);
        foreach (var to in new[] { "mov", "mp4", "mkv" })
        {
            var (path, _) = await Clips.ConvertAsync(phone, to, new ConvertOptions(RemoveMetadata: true));
            var all = await Clips.DescribeAsync(path);
            Assert.DoesNotContain("+51.5", all, StringComparison.Ordinal);
            Assert.DoesNotContain("Private", all, StringComparison.Ordinal);
            Assert.DoesNotContain("2024-05", all, StringComparison.Ordinal);
            Assert.Equal("ger", (await Clips.ProbeAsync(path)).Audio!.Language);
        }

        var film = await Clips.DescribeAsync((await Clips.ConvertAsync(await Clips.SharedAsync("film.mkv", FilmAsync), "mp3", new ConvertOptions(RemoveMetadata: true))).Path);
        Assert.DoesNotContain("Someone", film, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("song.ogg")]
    [InlineData("song.mp3")]
    [InlineData("song.flac")]
    public async Task Title_and_artist_follow_the_sound(string from)
    {
        var source = await Clips.ClipAsync(from);
        foreach (var to in new[] { "mp3", "m4a", "flac", "ogg", "opus", "wma", "aiff" }.Where(t => !from.EndsWith(t, StringComparison.Ordinal)))
        {
            var all = await Clips.DescribeAsync((await Clips.ConvertAsync(source, to)).Path);
            Assert.True(all.Contains("Holiday", StringComparison.Ordinal) && all.Contains("Someone", StringComparison.Ordinal), $"{from} to {to} lost its tags.");
        }
    }

    [Fact]
    public async Task An_album_cover_is_kept_where_it_fits_and_never_in_the_way()
    {
        var song = await Clips.ClipAsync("song.wav");
        var cover = await Clips.MakeAsync(Clips.Free("cover.jpg"), [.. Picture("64x64", 0.04), "-frames:v", "1", "-update", "1"]);
        var mp3 = await Clips.MakeAsync(Clips.Free("a.mp3"), "-i", song, "-i", cover, "-map", "0:a", "-map", "1:v", "-c:v", "copy", "-disposition:v", "attached_pic");
        foreach (var to in new[] { "m4a", "flac", "aiff", "ogg", "opus", "wav", "wma", "aac", "ac3" })
        {
            var after = await Clips.ProbeAsync((await Clips.ConvertAsync(mp3, to)).Path);
            Assert.Null(after.Video);
            Assert.Equal(to is "m4a" or "flac" or "aiff" ? 1 : 0, after.Of(StreamKind.Cover).Count());
        }
    }

    [Theory]
    [InlineData(6, 48000)]
    [InlineData(3, 96000)]
    [InlineData(8, 48000)]
    [InlineData(1, 8000)]
    public async Task Surround_and_unusual_rates_work_everywhere(int channels, int rate)
    {
        await Clips.ClipAsync("clip.mp4");
        var layout = channels switch { 6 => "5.1(side)", 3 => "2.1", 8 => "7.1", _ => "mono" };
        var source = await Clips.MakeAsync(Clips.Free("a.flac"), "-f", "lavfi", "-i", $"anoisesrc=duration=0.5:sample_rate={rate}:amplitude=0.2,aformat=channel_layouts={layout}", "-sample_fmt", "s32");
        foreach (var to in FileFormats.All.Where(f => f.Group == FormatGroup.Audio && f.CanWrite && f.Id != "flac").Select(f => f.Id))
        {
            var after = (await Clips.ProbeAsync((await Clips.ConvertAsync(source, to)).Path)).Audio!;
            var most = to switch { "mp3" or "wma" => 2, "ac3" or "aac" => 6, _ => 8 };
            var expected = to is "wav" or "aiff" ? channels : Math.Min(channels == 3 ? 2 : channels, most);
            Assert.True(expected == after.Channels, $"{to} has {after.Channels} channels.");
            Assert.True(to is not ("wav" or "aiff") || (after.Bits == 24 && after.SampleRate == rate), to);
        }
    }

    [Fact]
    public async Task Hdr_becomes_ordinary_colour()
    {
        await Clips.ClipAsync("clip.mp4");
        var source = await Clips.MakeAsync(Clips.Free("a.mov"), [.. Picture("160x120", 0.4), "-c:v", "libx265", "-x265-params", "log-level=none:colorprim=bt2020:transfer=arib-std-b67:colormatrix=bt2020nc", "-pix_fmt", "yuv420p10le", "-color_primaries", "bt2020", "-color_trc", "arib-std-b67", "-colorspace", "bt2020nc", "-tag:v", "hvc1"]);
        Assert.True((await Clips.ProbeAsync(source)).Video!.IsHdr);
        var after = (await Clips.ProbeAsync((await Clips.ConvertAsync(source, "webm")).Path)).Video!;
        Assert.Equal(("yuv420p", false), (after.PixelFormat, after.IsHdr));

        // Phone HEVC is moved over as it is, under the name that Apple players need.
        var copy = (await Clips.ProbeAsync((await Clips.ConvertAsync(source, "mp4")).Path)).Video!;
        Assert.Equal(("hevc", "hvc1", true), (copy.Codec, copy.Tag, copy.IsHdr));
    }
}
