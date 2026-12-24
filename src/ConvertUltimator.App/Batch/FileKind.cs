using ConvertUltimator.Core.Formats;

namespace ConvertUltimator.App.Batch;

/// <summary>What people call a file. Each kind gets its own target format.</summary>
public enum FileKind
{
    Images,
    Video,
    Audio,
    Documents,
}

public static class FileKinds
{
    public static IReadOnlyList<FileKind> All { get; } = Enum.GetValues<FileKind>();

    public static FileKind Of(FileFormat format) => format.Group switch
    {
        FormatGroup.Image => FileKind.Images,
        FormatGroup.Video => FileKind.Video,
        FormatGroup.Audio => FileKind.Audio,
        _ => FileKind.Documents,
    };

    public static string Title(FormatGroup group) => group switch
    {
        FormatGroup.Spreadsheet => "Spreadsheets",
        FormatGroup.Presentation => "Presentations",
        FormatGroup.Ebook => "E-books",
        FormatGroup.Image => "Images",
        FormatGroup.Video => "Video",
        FormatGroup.Audio => "Audio",
        _ => "Documents",
    };
}
