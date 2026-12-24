using System.Globalization;
using ConvertUltimator.Core.Formats;

namespace ConvertUltimator.Core.Converters.Media;

/// <summary>A command line for ffmpeg, and what it does.</summary>
/// <param name="Fragile">It copies streams or keeps extras, which a strange file can refuse; encoding only picture and sound may still work.</param>
internal sealed record MediaPlan(IReadOnlyList<string> Arguments, bool CopiesPicture, bool CopiesSound, bool Fragile, string? Note = null);

/// <summary>For a wanted file size.</summary>
/// <param name="Scale">Shrinks the picture when there are too few bits for every pixel.</param>
internal sealed record VideoBudget(int VideoKbps, int SoundKbps, double Scale);

/// <summary>Decides what ffmpeg should do. Starts nothing, so every decision can be tested on its own.</summary>
internal static class MediaPlanner
{
    public const int NormalQuality = 60;
    public const int NormalVideoQuality = 70;
    public const int CompressQuality = 40;
    public const int CompressVideoQuality = 45;

    /// <summary>GIF stores hundredths of a second, so only 100/n frames per second play evenly.</summary>
    private const double GifFps = 12.5;
    private const int GifSize = 640;
    private const int MaxSize = 16384;

    private static readonly string[] TextSubtitles = ["subrip", "ass", "ssa", "mov_text", "webvtt", "text"];
    private static readonly string[] PictureSubtitles = ["hdmv_pgs_subtitle", "dvd_subtitle", "dvb_subtitle"];
    private static readonly double[] UsualFps = [24000 / 1001.0, 24, 25, 30000 / 1001.0, 30, 50, 60000 / 1001.0, 60];
    private static readonly string[] UsualFpsText = ["24000/1001", "24", "25", "30000/1001", "30", "50", "60000/1001", "60"];

    /// <summary>The limits that both ffprobe and ffmpeg open a user's file with: only this file, and only as real media.</summary>
    public static IReadOnlyList<string> SafeInput(string path) =>
    [
        "-protocol_whitelist", "file", "-format_whitelist", MediaInfo.AllowedContainers,
        "-probesize", "20M", "-analyzeduration", "10M", "-i", Path.GetFullPath(path),
    ];

    private static List<string> Start(string input) =>
        ["-hide_banner", "-nostdin", "-v", "error", "-y", "-max_alloc", "1073741824", "-progress", "pipe:1", "-fflags", "+genpts", .. SafeInput(input)];

    // ---- Video ----

    /// <param name="allowCopy">False after copying failed: then only picture and sound are kept, both encoded.</param>
    /// <param name="pass">0 for one pass, or 1 and 2.</param>
    public static MediaPlan ToVideo(MediaInfo info, ConversionRequest request, bool allowCopy = true, VideoBudget? budget = null, int pass = 0)
    {
        var target = MediaTargets.Video[request.To.Id];
        var options = request.Options;
        var video = info.Video ?? throw new ConversionException(info.Audio is null
            ? "There is no video in this file."
            : "This file has only sound and no picture. Choose an audio format instead.");
        var size = Size(video, options, request.To, budget?.Scale ?? 1);
        var copyVideo = allowCopy && budget is null && !options.Compress && options.Quality is null && size is null && CanCopy(info, video, target, request);

        var args = Start(request.Input);
        args.AddRange(["-map", $"0:{video.Index}"]);
        if (pass == 1)
        {
            AddPicture(args, video, target, size, options, budget, pass, request, toned: allowCopy);
            args.AddRange(["-an", "-sn", "-dn", "-f", "null", "-"]);
            return new MediaPlan(args, false, false, false);
        }

        var sounds = info.Audio is not { } first ? [] : target.AllSound && budget is null ? info.Of(StreamKind.Audio).ToList() : [first];
        foreach (var sound in sounds)
        {
            args.AddRange(["-map", $"0:{sound.Index}"]);
        }

        var notes = new List<string>();
        if (sounds.Count < info.Of(StreamKind.Audio).Count())
        {
            notes.Add("Only the main sound track was kept.");
        }

        var subtitles = allowCopy ? Subtitles(info, target, budget is null) : [];
        if (subtitles.Count < info.Of(StreamKind.Subtitle).Count())
        {
            notes.Add(subtitles.Count == 0 ? "The subtitles were left out." : "Some subtitles were left out.");
        }

        foreach (var (stream, _) in subtitles)
        {
            args.AddRange(["-map", $"0:{stream.Index}"]);
        }

        // Fonts for styled subtitles.
        var fonts = allowCopy && target.Muxer == "matroska" && subtitles.Any(s => s.Codec == "copy" && s.Stream.Codec is "ass" or "ssa") && info.Of(StreamKind.Attachment).Any();
        if (fonts)
        {
            args.AddRange(["-map", "0:t", "-c:t", "copy"]);
        }

        if (copyVideo)
        {
            args.AddRange(["-c:v", "copy"]);
            if (video.Codec == "hevc" && target.Muxer is "mp4" or "mov")
            {
                // Apple players only open HEVC under this name.
                args.AddRange(["-tag:v", "hvc1"]);
            }
        }
        else
        {
            AddPicture(args, video, target, size, options, budget, pass, request, toned: allowCopy);
        }

        var copiesSound = false;
        for (var i = 0; i < sounds.Count; i++)
        {
            copiesSound |= AddSound(args, sounds[i], $":a:{i}", target.Sound, target.CopySound, info, request, allowCopy, budget?.SoundKbps, SoundQuality(options));
            if (target.Muxer is "avi" or "vob" or "asf" && args[^1] != "copy")
            {
                // These store no gaps, so silence has to be filled in or the sound drifts away from the picture.
                args.AddRange([$"-filter:a:{i}", "aresample=async=1000:first_pts=0"]);
            }
        }

        for (var i = 0; i < subtitles.Count; i++)
        {
            args.AddRange([$"-c:s:{i}", subtitles[i].Codec]);
        }

        args.Add("-dn");
        AddTags(args, info, options, [(video, "v:0"), .. sounds.Select((s, i) => (s, $"a:{i}")), .. subtitles.Select((s, i) => (s.Stream, $"s:{i}"))]);
        if (fonts && options.RemoveMetadata)
        {
            // An attached font has to keep its file name.
            args.AddRange(["-map_metadata:s:t", "0:s:t"]);
        }

        if (target.Muxer is "mp4" or "mov" or "3gp")
        {
            args.AddRange(["-movflags", "+faststart", "-write_tmcd", "0"]);
        }

        // A sound track that is much longer or late must not make the muxer keep everything in memory.
        args.AddRange(["-max_muxing_queue_size", "4096", "-f", target.Muxer, Path.GetFullPath(request.Output)]);
        return new MediaPlan(args, copyVideo, copiesSound, copyVideo || copiesSound || subtitles.Count > 0 || video.IsHdr, notes.Count == 0 ? null : string.Join(' ', notes));
    }

    private static bool CanCopy(MediaInfo info, MediaStream video, VideoTarget target, ConversionRequest request)
    {
        if (request.From.Id == "gif" || (video.Rotation != 0 && request.To.Id is not ("mp4" or "mov" or "3gp")))
        {
            // Other containers can't say "turn this", so the picture itself has to be turned.
            return false;
        }

        if (request.From == request.To && info.Container.Split(',').Contains(request.To.Id == "mkv" ? "matroska" : request.To.Id))
        {
            return true;
        }

        if (!target.CopyVideo.Contains(video.Codec) || (video.Codec == "mpeg4" && info.Container == "avi" && target.Muxer != "avi"))
        {
            // DivX in AVI is packed in a way that stutters elsewhere.
            return false;
        }

        // Players' chips open 8 bit 4:2:0 H.264 and up to 10 bit HEVC; MKV is for computers and takes everything.
        return target.Muxer == "matroska" || video.Codec switch
        {
            "h264" => video.PixelFormat is "yuv420p" or "yuvj420p",
            "hevc" => video.PixelFormat is "yuv420p" or "yuvj420p" or "yuv420p10le",
            _ => true,
        };
    }

    private static List<(MediaStream Stream, string Codec)> Subtitles(MediaInfo info, VideoTarget target, bool pictures)
    {
        var kept = new List<(MediaStream, string)>();
        foreach (var s in info.Of(StreamKind.Subtitle))
        {
            var codec = target.Subtitles is null ? null
                : target.Muxer == "matroska" && (s.Codec is "subrip" or "ass" or "ssa" || (pictures && PictureSubtitles.Contains(s.Codec))) ? "copy"
                : TextSubtitles.Contains(s.Codec) ? target.Subtitles
                : null;
            if (codec is not null)
            {
                kept.Add((s, codec));
            }
        }

        return kept;
    }

    private static void AddPicture(List<string> args, MediaStream video, VideoTarget target, FrameSize? size, ConvertOptions options, VideoBudget? budget, int pass, ConversionRequest request, bool toned)
    {
        var filters = Filters(video, size ?? Even(video.Shown.Width, video.Shown.Height), toned);
        var fromRgb = video.PixelFormat.Contains("rgb", StringComparison.Ordinal) || video.PixelFormat.Contains("bgr", StringComparison.Ordinal) || video.PixelFormat is "pal8";
        if (fromRgb && target.Codec is VideoCodec.H264 or VideoCodec.Vp9)
        {
            // Without this the colours of a GIF shift a little, because players guess how they were stored.
            filters.Add("scale=out_color_matrix=bt709:out_range=tv");
            args.AddRange(["-colorspace", "bt709", "-color_primaries", "bt709", "-color_trc", "bt709"]);
        }

        filters.Add("format=yuv420p");
        args.AddRange(["-filter:v", string.Join(',', filters)]);
        if (target.FixedRate)
        {
            args.AddRange(["-r", FixedRate(video.Fps, onlyUsual: target.Codec == VideoCodec.Mpeg2)]);
        }

        var quality = Math.Clamp(options.Quality ?? (options.Compress ? CompressVideoQuality : NormalVideoQuality), 1, 100);
        switch (target.Codec)
        {
            case VideoCodec.H264:
                args.AddRange(["-c:v", "libx264", "-preset", "veryfast"]);
                if (target.Muxer == "3gp")
                {
                    args.AddRange(["-profile:v", "baseline"]);
                }

                AddRate(args, budget, "-crf", 38 - (0.22 * quality));
                break;
            case VideoCodec.Vp9:
                args.AddRange(["-c:v", "libvpx-vp9", "-row-mt", "1", "-tile-columns", "2"]);

                // Real time mode was over four times as fast as "good" at the same similarity, for files a quarter larger.
                args.AddRange(budget is not null ? ["-deadline", "good", "-cpu-used", "4"] : ["-deadline", "realtime", "-cpu-used", options.Compress ? "5" : "8"]);
                AddRate(args, budget, "-crf", Math.Round(60 - (0.4 * quality)));
                if (budget is null)
                {
                    args.AddRange(["-b:v", "0"]);
                }

                break;
            case VideoCodec.Theora:
                args.AddRange(["-c:v", "libtheora"]);
                AddRate(args, budget, "-q:v", quality / 10.0);
                break;
            default:
                args.AddRange(["-c:v", target.Codec switch { VideoCodec.Mpeg4 => "mpeg4", VideoCodec.Wmv2 => "wmv2", _ => "mpeg2video" }]);
                if (target.Codec == VideoCodec.Mpeg4)
                {
                    args.AddRange(["-tag:v", "XVID"]);
                }

                AddRate(args, budget, "-q:v", 1.5 + ((100 - quality) / 13.0));
                break;
        }

        if (pass > 0)
        {
            args.AddRange(["-pass", Text(pass), "-passlogfile", Path.Combine(Path.GetFullPath(request.WorkFolder), "pass")]);
        }
    }

    private static void AddRate(List<string> args, VideoBudget? budget, string qualityOption, double quality) =>
        args.AddRange(budget is null ? [qualityOption, Text(Math.Round(quality, 1))] : ["-b:v", $"{Text(budget.VideoKbps)}k"]);

    /// <summary>What changes the picture itself, in the order that is quickest: shrink first.</summary>
    private static List<string> Filters(MediaStream video, FrameSize? size, bool toned)
    {
        var filters = new List<string>();
        if (video.Interlaced)
        {
            filters.Add("bwdif=mode=send_frame:deint=interlaced");
        }

        // The usual case: already even, upright and with square pixels, so there is nothing to do.
        if (size is { } s && ((s.ScaledWidth, s.ScaledHeight) != video.Shown || video.PixelShape != 1))
        {
            filters.Add($"scale={Text(s.ScaledWidth)}:{Text(s.ScaledHeight)}");
            if ((s.ScaledWidth, s.ScaledHeight) != (s.Width, s.Height))
            {
                filters.Add($"crop={Text(s.Width)}:{Text(s.Height)}");
            }

            filters.Add("setsar=1");
        }

        if (video.IsHdr && toned)
        {
            // Phone HDR looks grey on ordinary screens unless the brightness is mapped.
            filters.Add($"zscale=tin={video.Transfer}:pin=bt2020:min=bt2020nc:rin=tv:t=linear:npl=203,format=gbrpf32le,zscale=p=bt709,tonemap=hable:desat=0,zscale=t=bt709:m=bt709:r=tv");
        }

        return filters;
    }

    private static string FixedRate(double fps, bool onlyUsual)
    {
        fps = fps is > 0 and < 1000 ? Math.Min(fps, 60) : 25;
        var nearest = Enumerable.Range(0, UsualFps.Length).MinBy(i => Math.Abs(UsualFps[i] - fps));
        if (Math.Abs(UsualFps[nearest] - fps) < 0.02)
        {
            return UsualFpsText[nearest];
        }

        // Going up to the next rate repeats frames, which is better than losing some.
        return onlyUsual ? UsualFpsText[Array.FindIndex(UsualFps, f => f >= fps - 0.02)] : Text(Math.Max(1, Math.Round(fps)));
    }

    // ---- Picture size ----

    /// <summary>Scaled to one size, then cropped to the other.</summary>
    internal readonly record struct FrameSize(int Width, int Height, int ScaledWidth, int ScaledHeight);

    /// <summary>The size asked for, or null to leave it as it is.</summary>
    internal static FrameSize? Size(MediaStream video, ConvertOptions options, FileFormat to, double shrink = 1)
    {
        var (width, height) = video.Shown;
        if (width > MaxSize || height > MaxSize)
        {
            throw new ConversionException("The picture is too large to convert.");
        }

        double scale = shrink;
        var isGif = to.Id == "gif";
        switch (options.Resize)
        {
            case ResizeMode.Fill when options is { Width: > 0, Height: > 0 }:
                var w = isGif ? options.Width : EvenSide(options.Width);
                var h = isGif ? options.Height : EvenSide(options.Height);
                if (w > MaxSize || h > MaxSize)
                {
                    throw new ConversionException("The chosen size is too large for a video.");
                }

                var cover = Math.Max((double)w / width, (double)h / height);
                var fill = new FrameSize(w, h, Math.Max(w, EvenUp(width * cover)), Math.Max(h, EvenUp(height * cover)));
                return (w, h) == (width, height) && video.PixelShape == 1 ? null : fill;
            case ResizeMode.Fill or ResizeMode.Fit when options.Width > 0 || options.Height > 0:
                scale *= Math.Min(1, Math.Min(options.Width > 0 ? (double)options.Width / width : 1, options.Height > 0 ? (double)options.Height / height : 1));
                break;
            case ResizeMode.Percent when options.Width > 0:
                scale *= (options.Compress ? Math.Min(options.Width, 100) : options.Width) / 100.0;
                break;
            case ResizeMode.None:
                break;
            default:
                throw new ConversionException("Choose a width or a height first.");
        }

        if (isGif && options.Resize == ResizeMode.None)
        {
            scale = Math.Min(scale, (double)GifSize / Math.Max(width, height) * shrink);
        }
        else if (to.Id == "mpg")
        {
            // The most that MPEG-2 players take.
            scale = Math.Min(scale, 1920.0 / Math.Max(width, height));
        }

        if (scale == 1)
        {
            return null;
        }

        if (width * scale > MaxSize || height * scale > MaxSize)
        {
            throw new ConversionException("The chosen size is too large for a video.");
        }

        return isGif
            ? Whole(Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)))
            : Whole(EvenSide(width * scale), EvenSide(height * scale));
    }

    private static FrameSize Whole(int width, int height) => new(width, height, width, height);

    private static FrameSize Even(int width, int height) => Whole(EvenSide(width), EvenSide(height));

    /// <summary>Video stores colour for blocks of 2 by 2 pixels, and some encoders need at least 16. Rounded down, to stay inside a chosen box.</summary>
    private static int EvenSide(double side) => Math.Max(16, (int)Math.Floor(Math.Round(side, 3) / 2) * 2);

    private static int EvenUp(double side) => (int)Math.Ceiling(Math.Round(side, 3) / 2) * 2;

    // ---- GIF ----

    /// <summary>
    /// Two steps through a small palette picture. The usual single command keeps every frame in memory
    /// until the end, which stops the PC on a long video.
    /// </summary>
    public static (MediaPlan Palette, MediaPlan Gif) ToGif(MediaInfo info, ConversionRequest request, double shrink = 1, double maxFps = GifFps)
    {
        var video = info.Video ?? throw new ConversionException("There is no picture in this file, so it can't become a GIF.");
        var options = request.Options;
        var quality = options.Quality ?? (options.Compress ? CompressQuality : 80);
        var fps = Math.Min(maxFps, video.Fps > 0 ? video.Fps : GifFps);
        var size = Size(video, options, request.To, shrink);
        var filters = Filters(video, size ?? Whole(video.Shown.Width, video.Shown.Height), toned: true);
        filters.Insert(video.Interlaced ? 1 : 0, $"fps={Text(options.Compress ? Math.Min(fps, 10) : fps)}");
        var chain = string.Join(',', filters);
        var colours = Math.Clamp((int)(quality * 3.2), 16, 256);
        var palette = Path.Combine(Path.GetFullPath(request.WorkFolder), "palette.png");

        List<string> first = [.. Start(request.Input), "-map", $"0:{video.Index}", "-filter:v", $"{chain},palettegen=stats_mode=diff:max_colors={Text(colours)}", "-frames:v", "1", "-update", "1", "-f", "image2", palette];
        List<string> second =
        [
            .. Start(request.Input), "-f", "image2", "-pattern_type", "none", "-i", palette,

            // An ordered pattern stays still between frames; the others shimmer and make the file far larger.
            "-filter_complex", $"[0:{video.Index}]{chain}[a];[a][1:v]paletteuse=dither=bayer:bayer_scale={(options.Compress ? "5" : "3")}:diff_mode=rectangle[out]",
            "-map", "[out]", "-map_metadata", "-1", "-loop", "0", "-f", "gif", Path.GetFullPath(request.Output),
        ];
        var note = size is not null && options.Resize == ResizeMode.None && shrink == 1 ? $"The picture was made smaller ({size.Value.Width} x {size.Value.Height}), because GIF files get very large." : null;
        return (new MediaPlan(first, false, false, false), new MediaPlan(second, false, false, false, note));
    }

    // ---- Sound ----

    public static MediaPlan ToSound(MediaInfo info, ConversionRequest request, bool allowCopy = true, int? kbps = null)
    {
        var target = MediaTargets.Sound[request.To.Id];
        var options = request.Options;
        var sound = info.Audio ?? throw new ConversionException("There is no sound in this file.");
        var args = Start(request.Input);
        args.AddRange(["-map", $"0:{sound.Index}"]);

        // An album cover, but not when the original is a real video.
        var cover = allowCopy && target.Cover && !options.RemoveMetadata && kbps is null && info.Video is null
            ? info.Of(StreamKind.Cover).FirstOrDefault(c => c.Codec is "mjpeg" or "png")
            : null;
        if (cover is not null)
        {
            args.AddRange(["-map", $"0:{cover.Index}", "-c:v", "copy", "-disposition:v:0", "attached_pic"]);
        }

        var quality = SoundQuality(options);
        var copies = target.Codec is { } codec
            ? AddSound(args, sound, ":a:0", codec, target.Copy, info, request, allowCopy, kbps, quality)
            : AddLossless(args, sound, target, info, request, allowCopy);
        args.AddRange(["-sn", "-dn"]);
        AddTags(args, info, options, [(sound, "a:0")]);
        args.AddRange(target.Muxer switch
        {
            "mp3" => ["-id3v2_version", "3"],
            "aiff" when !options.RemoveMetadata => ["-write_id3v2", "1"],
            "ipod" => ["-movflags", "+faststart"],
            "wav" => ["-rf64", "auto"],
            _ => [],
        });
        args.AddRange(["-f", target.Muxer, Path.GetFullPath(request.Output)]);
        return new MediaPlan(args, false, copies, copies || cover is not null);
    }

    private static int SoundQuality(ConvertOptions options) => Math.Clamp(options.Quality ?? (options.Compress ? CompressQuality : NormalQuality), 1, 100);

    /// <summary>Returns whether the sound is copied as it is.</summary>
    private static bool AddSound(List<string> args, MediaStream sound, string which, SoundCodec codec, string[] copy, MediaInfo info, ConversionRequest request, bool allowCopy, int? kbps, int quality)
    {
        var options = request.Options;
        var wanted = kbps ?? Kbps(codec, sound, quality, options);
        var fits = copy.Contains(sound.Codec)

            // Raw AAC has no room for the newest kinds, and 3GP and FLV players expect the plain one.
            && (sound.Codec != "aac" || sound.Profile is "LC" or "" || request.To.Id is "mp4" or "mov" or "mkv" or "m4a" or "ts");
        var small = sound.BitRate > 0 && sound.BitRate / 1000 <= wanted * 1.15;

        // A new, equally large encode would only lose quality.
        if (allowCopy && fits && (kbps is not null || options.Compress ? small : options.Quality is null || request.To.Group == FormatGroup.Video || small))
        {
            args.AddRange([$"-c{which}", "copy"]);
            return true;
        }

        var channels = Channels(sound.Channels, codec.MaxChannels);
        args.AddRange([$"-c{which}", codec.Encoder, $"-ac{which}", Text(channels)]);
        if (codec.Encoder == "mp2" || sound.SampleRate > 48000)
        {
            args.AddRange([$"-ar{which}", "48000"]);
        }

        if (codec.Encoder == "libvorbis" && kbps is null)
        {
            // Its fixed rates fail for some combinations; its quality scale works for all (4 is about 128 kbps).
            args.AddRange([$"-q{which}", Text(Math.Round(Math.Clamp(Cap(quality * codec.Max / 100.0, sound, options) / 32, 0, 10), 1))]);
        }
        else
        {
            args.AddRange([$"-b{which}", $"{Text(wanted)}k"]);
        }

        return false;
    }

    private static bool AddLossless(List<string> args, MediaStream sound, SoundTarget target, MediaInfo info, ConversionRequest request, bool allowCopy)
    {
        var options = request.Options;
        if (allowCopy && !options.Compress && target.Copy.Contains(sound.Codec))
        {
            args.AddRange(["-c:a:0", "copy"]);
            return true;
        }

        // MP3 and the like have no real bits beyond 16; storing more only makes the file larger.
        var deep = sound.Bits > 16 && IsLossless(sound.Codec) && !options.Compress;
        if (target.Muxer == "flac")
        {
            args.AddRange(["-c:a:0", "flac", "-sample_fmt:a:0", deep ? "s32" : "s16", "-compression_level", options.Compress ? "12" : "5"]);
        }
        else
        {
            args.AddRange(["-c:a:0", $"pcm_{(deep ? "s24" : "s16")}{(target.Muxer == "wav" ? "le" : "be")}"]);
        }

        if (sound.Channels > 8)
        {
            args.AddRange(["-ac:a:0", "8"]);
        }

        if (options.Compress && sound.SampleRate > 48000)
        {
            args.AddRange(["-ar:a:0", "48000"]);
        }

        return false;
    }

    private static bool IsLossless(string codec) => codec.StartsWith("pcm_", StringComparison.Ordinal) || codec is "flac" or "alac" or "truehd" or "wmalossless" or "ape" or "wavpack";

    /// <summary>Layouts every encoder and player knows: mono, stereo, 5.1 and 7.1.</summary>
    private static int Channels(int source, int most) => source switch
    {
        <= 0 => 2,
        <= 2 => Math.Min(source, most),
        < 6 => Math.Min(2, most),
        < 8 => Math.Min(6, most),
        _ => most,
    };

    internal static int Kbps(SoundCodec codec, MediaStream sound, int quality, ConvertOptions options)
    {
        var channels = Channels(sound.Channels, codec.MaxChannels);
        var most = codec.Max * (channels switch { 1 => 0.6, 2 => 1, 6 => 2, _ => 2.6 });
        var rate = Cap(most * quality / 100, sound, options);

        // Speech recordings hold less to store.
        rate *= sound.SampleRate switch { > 0 and <= 12000 => 0.3, <= 24000 and > 0 => 0.5, _ => 1 };
        rate = Math.Max(rate, 24 * Math.Max(1, channels / 2.0));
        return codec.Steps?.Where(s => s >= 32).MinBy(s => Math.Abs(s - rate)) ?? (int)Math.Round(rate);
    }

    /// <summary>Below this it is noise, or the encoder refuses.</summary>
    internal static int LeastKbps(SoundCodec codec, MediaStream sound) => codec.Encoder switch
    {
        "libvorbis" => 48,
        "ac3" when sound.Channels > 5 => 128,
        "libopus" => 16,
        _ => 32,
    };

    /// <summary>More bits than the original had can't bring anything back.</summary>
    private static double Cap(double kbps, MediaStream sound, ConvertOptions options)
    {
        if (sound.BitRate <= 0 || options.Quality is not null || IsLossless(sound.Codec))
        {
            return kbps;
        }

        var source = sound.BitRate / 1000.0;
        return Math.Min(kbps, options.Compress ? source * 0.75 : Math.Max(64, source * 1.5));
    }

    // ---- Tags ----

    private static void AddTags(List<string> args, MediaInfo info, ConvertOptions options, IEnumerable<(MediaStream Stream, string Place)> streams)
    {
        if (!options.RemoveMetadata)
        {
            if (info.Container == "ogg" && info.Audio is { HasTitle: true } sound)
            {
                // Ogg keeps title and artist with the sound, everyone else with the file.
                args.AddRange(["-map_metadata", $"0:s:{sound.Index}"]);
            }

            return;
        }

        args.AddRange(["-map_metadata", "-1"]);
        foreach (var (stream, place) in streams)
        {
            // Which language a track is in isn't private, and players need it.
            if (stream.Language is { } language)
            {
                args.AddRange([$"-metadata:s:{place}", $"language={language}"]);
            }
        }
    }

    private static string Text(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
}
