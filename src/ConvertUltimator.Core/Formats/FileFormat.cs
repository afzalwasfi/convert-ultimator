namespace ConvertUltimator.Core.Formats;

public enum FormatGroup
{
    Document,
    Spreadsheet,
    Presentation,
    Ebook,
    Image,
    Video,
    Audio,
}

/// <param name="Id">The extension without its dot, in lower case. Also the name used in the terminal.</param>
/// <param name="Name">"Word document"</param>
/// <param name="CanWrite">False for formats that can only be read, such as camera RAW.</param>
/// <param name="Popular">Shown first in the format list.</param>
public sealed record FileFormat(string Id, string Name, FormatGroup Group, bool CanWrite = true, bool Popular = false, params string[] Aliases)
{
    public string Extension => "." + Id;

    public string Label => Id.ToUpperInvariant();
}

/// <summary>Every format the app knows. What can be turned into what is decided by the converters.</summary>
public static class FileFormats
{
    public static IReadOnlyList<FileFormat> All { get; } =
    [
        new("pdf", "PDF", FormatGroup.Document, Popular: true),
        new("docx", "Word document", FormatGroup.Document, Popular: true),
        new("doc", "Word 97-2003 document", FormatGroup.Document),
        new("odt", "OpenDocument text", FormatGroup.Document),
        new("rtf", "Rich text", FormatGroup.Document),
        new("txt", "Plain text", FormatGroup.Document, Popular: true, Aliases: ["text", "log"]),
        new("html", "Web page", FormatGroup.Document, Popular: true, Aliases: ["htm", "xhtml"]),
        new("md", "Markdown", FormatGroup.Document, Aliases: ["markdown"]),

        new("xlsx", "Excel workbook", FormatGroup.Spreadsheet, Popular: true),
        new("xls", "Excel 97-2003 workbook", FormatGroup.Spreadsheet),
        new("ods", "OpenDocument spreadsheet", FormatGroup.Spreadsheet),
        new("csv", "Comma-separated values", FormatGroup.Spreadsheet, Popular: true),
        new("tsv", "Tab-separated values", FormatGroup.Spreadsheet),

        new("pptx", "PowerPoint presentation", FormatGroup.Presentation, Popular: true),
        new("ppt", "PowerPoint 97-2003 presentation", FormatGroup.Presentation),
        new("odp", "OpenDocument presentation", FormatGroup.Presentation),

        new("epub", "E-book", FormatGroup.Ebook, Popular: true),

        new("jpg", "JPEG image", FormatGroup.Image, Popular: true, Aliases: ["jpeg", "jpe", "jfif"]),
        new("png", "PNG image", FormatGroup.Image, Popular: true),
        new("webp", "WebP image", FormatGroup.Image, Popular: true),
        new("avif", "AVIF image", FormatGroup.Image),
        new("heic", "iPhone photo", FormatGroup.Image, CanWrite: false, Aliases: ["heif"]),
        new("gif", "GIF image", FormatGroup.Image, Popular: true),
        new("bmp", "Bitmap image", FormatGroup.Image, Aliases: ["dib"]),
        new("tiff", "TIFF image", FormatGroup.Image, Aliases: ["tif"]),
        new("ico", "Icon", FormatGroup.Image),
        new("svg", "SVG drawing", FormatGroup.Image, CanWrite: false),
        new("psd", "Photoshop image", FormatGroup.Image, CanWrite: false),
        new("jxl", "JPEG XL image", FormatGroup.Image),
        new("jp2", "JPEG 2000 image", FormatGroup.Image),
        new("tga", "Targa image", FormatGroup.Image),
        new("raw", "Camera RAW photo", FormatGroup.Image, CanWrite: false, Aliases: ["dng", "cr2", "cr3", "nef", "arw", "orf", "rw2", "raf", "pef", "srw"]),

        new("mp4", "MP4 video", FormatGroup.Video, Popular: true, Aliases: ["m4v"]),
        new("mov", "QuickTime video", FormatGroup.Video, Popular: true, Aliases: ["qt"]),
        new("mkv", "Matroska video", FormatGroup.Video, Popular: true),
        new("webm", "WebM video", FormatGroup.Video, Popular: true),
        new("avi", "AVI video", FormatGroup.Video),
        new("wmv", "Windows Media video", FormatGroup.Video, Aliases: ["asf"]),
        new("flv", "Flash video", FormatGroup.Video, Aliases: ["f4v"]),
        new("mpg", "MPEG video", FormatGroup.Video, Aliases: ["mpeg", "vob"]),
        new("ts", "Transport stream", FormatGroup.Video, Aliases: ["mts", "m2ts"]),
        new("3gp", "Phone video", FormatGroup.Video, Aliases: ["3g2"]),
        new("ogv", "Ogg video", FormatGroup.Video),

        new("mp3", "MP3 audio", FormatGroup.Audio, Popular: true),
        new("wav", "WAV audio", FormatGroup.Audio, Popular: true),
        new("m4a", "AAC audio in MP4", FormatGroup.Audio, Popular: true, Aliases: ["m4b"]),
        new("aac", "AAC audio", FormatGroup.Audio),
        new("flac", "FLAC lossless audio", FormatGroup.Audio, Popular: true),
        new("ogg", "Ogg Vorbis audio", FormatGroup.Audio, Aliases: ["oga"]),
        new("opus", "Opus audio", FormatGroup.Audio),
        new("wma", "Windows Media audio", FormatGroup.Audio),
        new("aiff", "AIFF audio", FormatGroup.Audio, Aliases: ["aif", "aifc"]),
        new("ac3", "Dolby Digital audio", FormatGroup.Audio),
        new("amr", "Phone recording", FormatGroup.Audio, CanWrite: false),
    ];

    private static readonly Dictionary<string, FileFormat> ByName = All
        .SelectMany(f => f.Aliases.Prepend(f.Id).Select(name => (name, f)))
        .ToDictionary(x => x.name, x => x.f, StringComparer.OrdinalIgnoreCase);

    /// <summary>By id, extension or other spelling, with or without a dot: "JPG", ".jpeg".</summary>
    public static FileFormat? Find(string name) => ByName.GetValueOrDefault(name.TrimStart('.'));

    public static FileFormat? OfFile(string path) => Find(Path.GetExtension(path));

    public static FileFormat Get(string id) => Find(id) ?? throw new ArgumentException($"Unknown format: {id}", nameof(id));
}
