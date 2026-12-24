using System.Globalization;
using System.Text.Json;

namespace ConvertUltimator.Core.Converters.Media;

internal enum StreamKind
{
    Video,
    Cover,
    Audio,
    Subtitle,
    Attachment,
    Other,
}

/// <summary>One stream, as ffprobe describes it.</summary>
internal sealed record MediaStream(int Index, StreamKind Kind, string Codec)
{
    public string Tag { get; init; } = string.Empty;

    public string Profile { get; init; } = string.Empty;

    public string PixelFormat { get; init; } = string.Empty;

    /// <summary>As stored, before turning.</summary>
    public int Width { get; init; }

    public int Height { get; init; }

    public int Rotation { get; init; }

    /// <summary>Width of one pixel divided by its height; not 1 on DVDs and old camcorders.</summary>
    public double PixelShape { get; init; } = 1;

    public double Fps { get; init; }

    public bool Interlaced { get; init; }

    public string Transfer { get; init; } = string.Empty;

    public int Channels { get; init; }

    public int SampleRate { get; init; }

    /// <summary>Bits per sample of lossless sound; 0 for the rest.</summary>
    public int Bits { get; init; }

    public long BitRate { get; init; }

    public long Packets { get; init; }

    public bool IsDefault { get; init; }

    public string? Language { get; init; }

    public bool HasTitle { get; init; }

    public bool IsHdr => Transfer is "smpte2084" or "arib-std-b67";

    /// <summary>The size on screen: turned upright and with square pixels.</summary>
    public (int Width, int Height) Shown
    {
        get
        {
            var width = Math.Max(1, (int)Math.Round(Width * PixelShape));
            return Rotation % 180 == 0 ? (width, Height) : (Height, width);
        }
    }
}

internal sealed record MediaInfo(string Container, double Duration, long BitRate, IReadOnlyList<MediaStream> Streams)
{
    /// <summary>The names ffprobe gives real media files. Playlists (hls, dash, concat, imf) and scripts are not here, on purpose: they can point at other files.</summary>
    public const string AllowedContainers = "mov,mp4,m4a,3gp,3g2,mj2,matroska,webm,avi,asf,asf_o,flv,mpeg,mpegts,mpegvideo,ogg,mp3,wav,w64,aac,flac,aiff,ac3,eac3,amr,amrnb,amrwb,gif";

    private static readonly HashSet<string> Allowed = [.. AllowedContainers.Split(',')];

    public bool IsMedia => Container.Split(',').All(Allowed.Contains);

    public IEnumerable<MediaStream> Of(StreamKind kind) => Streams.Where(s => s.Kind == kind);

    public MediaStream? Video => Of(StreamKind.Video).FirstOrDefault(s => s.IsDefault) ?? Of(StreamKind.Video).FirstOrDefault();

    public MediaStream? Audio => Of(StreamKind.Audio).FirstOrDefault(s => s.IsDefault) ?? Of(StreamKind.Audio).FirstOrDefault();

    public static MediaInfo Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var format = root.TryGetProperty("format", out var f) ? f : default;
        var streams = new List<MediaStream>();
        if (root.TryGetProperty("streams", out var list))
        {
            foreach (var s in list.EnumerateArray())
            {
                if (ParseStream(s) is { } stream)
                {
                    streams.Add(stream);
                }
            }
        }

        var duration = Number(format, "duration");
        if (duration <= 0 && root.TryGetProperty("streams", out list))
        {
            duration = list.EnumerateArray().Select(s => Number(s, "duration")).DefaultIfEmpty(0).Max();
        }

        return new MediaInfo(Text(format, "format_name"), Math.Max(0, duration), (long)Number(format, "bit_rate"), streams);
    }

    private static MediaStream? ParseStream(JsonElement s)
    {
        var codec = Text(s, "codec_name");
        var disposition = s.TryGetProperty("disposition", out var d) ? d : default;
        var kind = Text(s, "codec_type") switch
        {
            "video" => Number(disposition, "attached_pic") > 0 ? StreamKind.Cover : StreamKind.Video,
            "audio" => StreamKind.Audio,
            "subtitle" => StreamKind.Subtitle,
            "attachment" => StreamKind.Attachment,
            _ => StreamKind.Other,
        };

        // A stream FFmpeg has no name for can't be decoded, such as the spatial sound track of new iPhones.
        if (codec.Length == 0 || codec is "unknown" or "none")
        {
            kind = StreamKind.Other;
        }

        var tags = s.TryGetProperty("tags", out var t) ? t : default;
        var language = Text(tags, "language");
        var bits = (int)Number(s, "bits_per_raw_sample");
        var rate = Fraction(Text(s, "avg_frame_rate"));
        return new MediaStream((int)Number(s, "index"), kind, codec)
        {
            Tag = Text(s, "codec_tag_string"),
            Profile = Text(s, "profile"),
            PixelFormat = Text(s, "pix_fmt"),
            Width = (int)Number(s, "width"),
            Height = (int)Number(s, "height"),
            Rotation = Rotated(s),
            PixelShape = Fraction(Text(s, "sample_aspect_ratio").Replace(':', '/')) is > 0.1 and < 10 and var shape ? shape : 1,
            Fps = rate > 0 ? rate : Fraction(Text(s, "r_frame_rate")),
            Interlaced = Text(s, "field_order") is "tt" or "bb" or "tb" or "bt",
            Transfer = Text(s, "color_transfer"),
            Channels = (int)Number(s, "channels"),
            SampleRate = (int)Number(s, "sample_rate"),
            Bits = bits > 0 ? bits : (int)Number(s, "bits_per_sample"),
            BitRate = (long)Number(s, "bit_rate"),
            Packets = (long)Number(s, "nb_read_packets"),
            IsDefault = Number(disposition, "default") > 0,

            // Goes back into a command line, so only a plain code is taken.
            Language = language.Length is 2 or 3 && language.All(char.IsAsciiLetter) && language != "und" ? language : null,
            HasTitle = Text(tags, "title").Length > 0 || Text(tags, "TITLE").Length > 0 || Text(tags, "ARTIST").Length > 0 || Text(tags, "artist").Length > 0,
        };
    }

    private static int Rotated(JsonElement s)
    {
        if (s.TryGetProperty("side_data_list", out var list))
        {
            foreach (var data in list.EnumerateArray())
            {
                if (data.TryGetProperty("rotation", out _))
                {
                    return (((int)Math.Round(Number(data, "rotation")) % 360) + 360) % 360;
                }
            }
        }

        return 0;
    }

    private static string Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty;

    /// <summary>ffprobe writes some numbers as text, and "N/A" for what it doesn't know.</summary>
    private static double Number(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v))
        {
            return 0;
        }

        return v.ValueKind == JsonValueKind.Number ? v.GetDouble()
            : v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number) ? number
            : 0;
    }

    private static double Fraction(string text)
    {
        var parts = text.Split('/');
        return parts.Length == 2
            && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var top)
            && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var bottom)
            && bottom > 0 ? top / bottom : 0;
    }
}
