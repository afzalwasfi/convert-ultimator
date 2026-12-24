namespace ConvertUltimator.Core.Converters.Media;

/// <param name="Max">Kilobits per second for stereo at quality 100.</param>
/// <param name="Steps">The only rates the format knows, when it has a fixed list.</param>
internal sealed record SoundCodec(string Encoder, int Max, int MaxChannels, int[]? Steps = null);

/// <param name="Copy">Codecs that can be moved over as they are.</param>
/// <param name="Codec">Null for lossless formats.</param>
/// <param name="Cover">Whether an album cover can be put in.</param>
internal sealed record SoundTarget(string Muxer, string[] Copy, SoundCodec? Codec, bool Cover = false);

internal enum VideoCodec
{
    H264,
    Vp9,
    Mpeg4,
    Wmv2,
    Mpeg2,
    Theora,
}

/// <param name="CopyVideo">Codecs that can be moved over as they are and that ordinary players then open.</param>
/// <param name="Subtitles">The codec for text subtitles, or null when they can't be kept.</param>
/// <param name="AllSound">False when only one sound track fits.</param>
/// <param name="FixedRate">Needs the same time between all frames.</param>
internal sealed record VideoTarget(string Muxer, VideoCodec Codec, string[] CopyVideo, SoundCodec Sound, string[] CopySound, string? Subtitles = null, bool AllSound = true, bool FixedRate = false);

internal static class MediaTargets
{
    private static readonly SoundCodec Mp3 = new("libmp3lame", 320, 2, [8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320]);
    private static readonly SoundCodec Mp2 = new("mp2", 384, 2, [32, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384]);
    private static readonly SoundCodec Ac3 = new("ac3", 320, 6, [32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384, 448, 512, 576, 640]);
    private static readonly SoundCodec Aac = new("aac", 320, 8);

    /// <summary>The older AAC header in these files has no code for 7.1.</summary>
    private static readonly SoundCodec Aac51 = Aac with { MaxChannels = 6 };
    private static readonly SoundCodec Opus = new("libopus", 210, 8);
    private static readonly SoundCodec Vorbis = new("libvorbis", 320, 8);
    private static readonly SoundCodec Wma = new("wmav2", 320, 2);

    // VP9 and AV1 are allowed in MP4, but many players and all older phones don't open that, so they are encoded again.
    public static readonly IReadOnlyDictionary<string, VideoTarget> Video = new Dictionary<string, VideoTarget>
    {
        ["mp4"] = new("mp4", VideoCodec.H264, ["h264", "hevc"], Aac, ["aac", "mp3", "ac3", "eac3", "alac"], "mov_text"),
        ["mov"] = new("mov", VideoCodec.H264, ["h264", "hevc", "prores"], Aac, ["aac", "mp3", "ac3", "alac", "pcm_s16le", "pcm_s24le", "pcm_s16be"], "mov_text"),
        ["mkv"] = new("matroska", VideoCodec.H264, ["h264", "hevc", "av1", "vp8", "vp9", "mpeg4", "mpeg2video", "mpeg1video", "theora", "prores"], Aac,
            ["aac", "mp3", "mp2", "ac3", "eac3", "dts", "truehd", "flac", "alac", "opus", "vorbis", "pcm_s16le", "pcm_s24le"], "subrip"),
        ["webm"] = new("webm", VideoCodec.Vp9, ["vp8", "vp9", "av1"], Opus, ["opus", "vorbis"], "webvtt"),
        ["avi"] = new("avi", VideoCodec.Mpeg4, ["mpeg4", "msmpeg4v3", "mjpeg"], Mp3, ["mp3", "ac3", "pcm_s16le"], FixedRate: true),
        ["wmv"] = new("asf", VideoCodec.Wmv2, ["wmv1", "wmv2", "wmv3", "vc1"], Wma, ["wmav1", "wmav2", "wmapro"], FixedRate: true),
        ["flv"] = new("flv", VideoCodec.H264, ["h264", "flv1"], Aac51, ["aac"], AllSound: false),
        ["mpg"] = new("vob", VideoCodec.Mpeg2, ["mpeg1video", "mpeg2video"], Mp2, ["mp2", "ac3"], FixedRate: true),
        ["ts"] = new("mpegts", VideoCodec.H264, ["h264", "hevc", "mpeg2video"], Aac51, ["aac", "mp3", "mp2", "ac3", "eac3"]),
        ["3gp"] = new("3gp", VideoCodec.H264, ["h264", "h263", "mpeg4"], Aac51, ["aac", "amr_nb"], AllSound: false),
        ["ogv"] = new("ogv", VideoCodec.Theora, ["theora"], Vorbis, ["vorbis", "opus"], AllSound: false, FixedRate: true),
    };

    public static readonly IReadOnlyDictionary<string, SoundTarget> Sound = new Dictionary<string, SoundTarget>
    {
        ["mp3"] = new("mp3", ["mp3"], Mp3, Cover: true),
        ["wav"] = new("wav", ["pcm_s16le", "pcm_s24le"], null),
        ["m4a"] = new("ipod", ["aac", "alac"], Aac, Cover: true),
        ["aac"] = new("adts", ["aac"], Aac51),
        ["flac"] = new("flac", ["flac"], null, Cover: true),
        ["ogg"] = new("ogg", ["vorbis"], Vorbis),
        ["opus"] = new("opus", ["opus"], Opus),
        ["wma"] = new("asf", ["wmav1", "wmav2"], Wma),
        ["aiff"] = new("aiff", ["pcm_s16be", "pcm_s24be"], null, Cover: true),
        ["ac3"] = new("ac3", ["ac3"], Ac3),
    };
}
