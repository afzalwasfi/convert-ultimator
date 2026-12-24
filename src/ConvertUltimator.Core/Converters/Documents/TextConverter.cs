using System.Collections.Frozen;
using System.Text;
using System.Xml;
using ConvertUltimator.Core.Converters.Documents.Tables;
using ConvertUltimator.Core.Converters.Documents.TextFiles;
using ConvertUltimator.Core.Formats;

namespace ConvertUltimator.Core.Converters.Documents;

/// <summary>Text, web pages, Markdown, Word, e-books and simple tables, without any other program. Also makes office files smaller.</summary>
public sealed class TextConverter(IAppLog log) : IConverter
{
    private static readonly FrozenSet<string> Texts = ["txt", "md", "html", "docx", "epub"];
    private static readonly FrozenSet<string> Tables = ["csv", "tsv", "xlsx"];
    private static readonly FrozenSet<string> Packages = ["docx", "xlsx", "pptx", "odt", "ods", "odp", "epub"];

    public string Id => "text";

    /// <summary>All work and no waiting, so one for each core but one, which stays free for the window.</summary>
    public int MaxParallel { get; } = Math.Clamp(Environment.ProcessorCount - 1, 1, 8);

    public int Score(FileFormat from, FileFormat to, ConvertOptions options)
    {
        if (options.MergeIntoOne)
        {
            return 0;
        }

        if (from == to)
        {
            return (options.Compress || options.RemoveMetadata) && Packages.Contains(from.Id) ? 80 : 0;
        }

        return (Texts.Contains(from.Id) && Texts.Contains(to.Id)) || (Tables.Contains(from.Id) && (Tables.Contains(to.Id) || to.Id is "html" or "md")) ? 80 : 0;
    }

    public Task<ConversionOutput> ConvertAsync(ConversionRequest request, IProgress<double> progress, CancellationToken ct) => Task.Run(
        () =>
        {
            var output = request.From == request.To
                ? PackageCompressor.Compress(request.Input, request.Output, request.From, request.Options, log, progress, ct)
                : Convert(request.Input, request.From, request.To, request.Output, request.WorkFolder, ct);
            progress.Report(1);
            return output;
        },
        ct);

    /// <param name="name">What to call it when the file itself has no title; by default its file name.</param>
    internal static ConversionOutput Convert(string input, FileFormat from, FileFormat to, string output, string workFolder, CancellationToken ct, string? name = null)
    {
        name ??= Path.GetFileNameWithoutExtension(input);
        try
        {
            return Tables.Contains(from.Id) ? ConvertTable(input, from.Id, to, output, workFolder, name, ct) : ConvertText(input, from.Id, to.Id, output, name, ct);
        }
        catch (Exception ex) when (ex is XmlException or InvalidDataException)
        {
            throw new ConversionException($"This {from.Name} is damaged and could not be read.", ex);
        }
    }

    private static ConversionOutput ConvertText(string input, string from, string to, string output, string name, CancellationToken ct)
    {
        var document = ReadText(input, from, ct);
        ct.ThrowIfCancellationRequested();
        WriteText(document, to, output, name, ct);
        return new ConversionOutput([output]);
    }

    internal static Document ReadText(string input, string from, CancellationToken ct)
    {
        var document = from switch
        {
            "txt" => PlainText.Read(TextFile.Read(input)),
            "md" => Markdown.Read(TextFile.Read(input), ct),
            "html" => HtmlReader.Read(TextFile.Read(input, html: true), ct),
            "docx" => DocxReader.Read(input, ct),
            "epub" => EpubReader.Read(input, ct),
            _ => throw new ArgumentException(from, nameof(from)),
        };
        return document.Blocks.Count > 0 ? document : throw new ConversionException("There is no text in this file.");
    }

    internal static void WriteText(Document document, string to, string output, string name, CancellationToken ct)
    {
        switch (to)
        {
            case "docx":
                DocxWriter.Write(document, output, name, ct);
                break;
            case "epub":
                EpubWriter.Write(document, output, name, ct);
                break;
            default:
                Save(output, to switch
                {
                    "txt" => PlainText.Write(document),
                    "md" => Markdown.Write(document),
                    "html" => HtmlWriter.Page(document, name),
                    _ => throw new ArgumentException(to, nameof(to)),
                });
                break;
        }
    }

    private static void Save(string path, string text) => File.WriteAllText(path, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

    private static ConversionOutput ConvertTable(string input, string from, FileFormat to, string output, string workFolder, string name, CancellationToken ct)
    {
        if (from != "xlsx")
        {
            var text = TextFile.Read(input);
            var rows = DelimitedText.Rows(text, DelimitedText.Detect(text, tabs: from == "tsv"));
            switch (to.Id)
            {
                case "xlsx":
                    return new ConversionOutput([output], XlsxWriter.Write(rows, output, ct));
                case "csv" or "tsv":
                    using (var writer = DelimitedText.Create(output))
                    {
                        foreach (var row in rows)
                        {
                            ct.ThrowIfCancellationRequested();
                            DelimitedText.Write(writer, row, Separator(to));
                        }
                    }

                    return new ConversionOutput([output]);
                default:
                    return Page([new Sheet(name, [.. rows], [])]);
            }
        }

        var sheets = XlsxReader.Read(input, ct);
        if (sheets.Count == 0 || sheets.All(s => s.Rows.Count == 0))
        {
            throw new ConversionException("There is nothing in this workbook.");
        }

        if (to.Id is not ("csv" or "tsv"))
        {
            return Page(sheets);
        }

        var made = new List<string>();
        for (var i = 0; i < sheets.Count; i++)
        {
            var path = sheets.Count == 1 ? output : Path.Combine(workFolder, $"sheet-{i + 1}{to.Extension}");
            WriteSheet(sheets[i], path, Separator(to), ct);
            made.Add(path);
        }

        return new ConversionOutput(made, made.Count == 1 ? null : $"One file for each sheet: {string.Join(", ", sheets.Take(10).Select(s => s.Name))}{(sheets.Count > 10 ? " and more" : string.Empty)}.");

        ConversionOutput Page(List<Sheet> all)
        {
            var document = SheetPages.Read(all, name, ct);
            Save(output, to.Id == "md" ? Markdown.Write(document) : HtmlWriter.Page(document, name));
            return new ConversionOutput([output]);
        }
    }

    private static char Separator(FileFormat to) => to.Id == "tsv" ? '\t' : ',';

    private static void WriteSheet(Sheet sheet, string path, char separator, CancellationToken ct)
    {
        using var writer = DelimitedText.Create(path);
        for (var r = 0; r < sheet.Rows.Count; r++)
        {
            ct.ThrowIfCancellationRequested();
            var row = sheet.Rows[r];
            if (sheet.Fills && row.Length < sheet.Width)
            {
                Array.Resize(ref row, sheet.Width);
            }

            var cells = row.Select((cell, c) =>

                // In the workbook this was plain text. In a CSV a spreadsheet would run it, unless it starts with an apostrophe.
                sheet.Guarded.Contains((r, c)) ? "'" + cell : cell ?? string.Empty).ToList();
            DelimitedText.Write(writer, cells, separator);
        }
    }
}
