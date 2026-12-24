using System.IO.Compression;
using ConvertUltimator.Core.Converters.Documents.Old;
using ConvertUltimator.Core.Converters.Documents.TextFiles;

namespace ConvertUltimator.Core.Converters.Documents.Office;

/// <summary>
/// What an office file really is. Web sites and other programs often save web pages, rich text or plain text under a
/// Word or Excel name, and newer files under the older name.
/// </summary>
internal static class RealKind
{
    /// <param name="format">The format its name says.</param>
    /// <returns>A format id, or null for something that no office program would open.</returns>
    public static string? Of(string path, string format)
    {
        using var file = SourceStream.Open(path);
        Span<byte> buffer = stackalloc byte[4096];
        var start = buffer[..file.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false)];
        if (CompoundFile.IsOne(start))
        {
            return Compound(path);
        }

        if (start.StartsWith("PK"u8))
        {
            file.Position = 0;
            return Package(file, format);
        }

        var text = TextFile.Decode(start, html: true).TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        if (text.StartsWith(@"{\rtf", StringComparison.Ordinal))
        {
            return "rtf";
        }

        // The oldest Word and Excel files have their own marks; their readers say what they can't read.
        if (start is [0xDB, 0xA5, ..] or [0x31, 0xBE, ..] or [9, 0 or 2 or 4 or 8, ..])
        {
            return format;
        }

        if (text.Length == 0 || text.Contains('\0'))
        {
            return null;
        }

        if (text[0] == '<')
        {
            return Has("urn:schemas-microsoft-com:office:spreadsheet") && !Has("<html") || Has("schemas.microsoft.com/office/word/2003/wordml")
                ? throw new ConversionException("This is an XML file of Office 2003, which can't be read, so open it in Office and save it in a newer format.")
                : "html";
        }

        if (text.StartsWith("MIME-Version:", StringComparison.OrdinalIgnoreCase))
        {
            throw new ConversionException("This is a web archive (MHT), which can't be read, so open it in Office and save it in a newer format.");
        }

        return format switch
        {
            "doc" or "rtf" => "txt",
            "xls" => "tsv",
            _ => null,
        };

        bool Has(string part) => text.Contains(part, StringComparison.OrdinalIgnoreCase);
    }

    private static string? Compound(string path)
    {
        try
        {
            var inside = CompoundFile.Open(path);
            return inside.Has("WordDocument") ? "doc" : inside.Has("Workbook") || inside.Has("Book") ? "xls" : inside.Has("PowerPoint Document") ? "ppt" : null;
        }
        catch (Exception ex) when (ex is ConversionException or InvalidDataException or IOException)
        {
            return null;
        }
    }

    private static string Package(Stream file, string format)
    {
        try
        {
            using var zip = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
            if (zip.GetEntry("mimetype") is { Length: < 200 } type)
            {
                using var reader = new StreamReader(type.Open());
                var name = reader.ReadToEnd();
                return name.Contains("opendocument.text", StringComparison.Ordinal) ? "odt"
                    : name.Contains("opendocument.spreadsheet", StringComparison.Ordinal) ? "ods"
                    : name.Contains("opendocument.presentation", StringComparison.Ordinal) ? "odp" : format;
            }

            return zip.GetEntry("word/document.xml") is not null ? "docx"
                : zip.GetEntry("xl/workbook.xml") is not null ? "xlsx"
                : zip.GetEntry("ppt/presentation.xml") is not null ? "pptx" : format;
        }
        catch (InvalidDataException)
        {
            // The reader says what is wrong with it.
            return format;
        }
    }
}
