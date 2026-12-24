using System.Collections.Frozen;
using System.Xml;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Office;
using ConvertUltimator.Core.Converters.Documents.Old;
using ConvertUltimator.Core.Converters.Documents.Sheets;
using ConvertUltimator.Core.Converters.Documents.Slides;
using ConvertUltimator.Core.Converters.Documents.Slides.Odp;
using ConvertUltimator.Core.Converters.Documents.Slides.Ppt;
using ConvertUltimator.Core.Converters.Documents.Slides.Pptx;
using ConvertUltimator.Core.Converters.Documents.Tables;
using ConvertUltimator.Core.Converters.Documents.Words;
using ConvertUltimator.Core.Formats;

namespace ConvertUltimator.Core.Converters.Documents;

/// <summary>
/// Word, Excel, PowerPoint and OpenDocument files. Each kind is read into one model (<see cref="Flow"/>, <see cref="Workbook"/>
/// or <see cref="Deck"/>) and written, or laid out on pages, from there.
/// </summary>
public sealed class OfficeConverter(IAppLog log) : IConverter
{
    private static readonly FrozenSet<string> Texts = ["txt", "md", "html", "epub"];
    private static readonly FrozenSet<string> Lists = ["csv", "tsv"];
    private static readonly FrozenSet<string> Words = ["docx", "doc", "odt", "rtf"];
    private static readonly FrozenSet<string> Books = ["xlsx", "xls", "ods"];
    private static readonly FrozenSet<string> Slides = ["pptx", "ppt", "odp"];
    private static readonly FrozenSet<string> Pictures = ["jpg", "png", "webp", "tiff"];

    private readonly PdfConverter _pdf = new(log);

    /// <summary>A file that takes longer than this is broken or made to hang programs.</summary>
    internal TimeSpan Limit { get; init; } = TimeSpan.FromMinutes(20);

    public string Id => "office";

    /// <summary>All work and no waiting, but a large document takes real memory.</summary>
    public int MaxParallel { get; } = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);

    public int Score(FileFormat from, FileFormat to, ConvertOptions options) =>
        options.MergeIntoOne || from == to ? 0 : Targets(from.Id).Contains(to.Id) ? 50 : 0;

    public async Task<ConversionOutput> ConvertAsync(ConversionRequest request, IProgress<double> progress, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Limit);
        try
        {
            return await RunAsync(request, progress, limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Converting the document took too long.", ex);
        }
        catch (Exception ex) when (ex is XmlException or InvalidDataException)
        {
            throw new ConversionException($"This {request.From.Name} is damaged and could not be read.", ex);
        }
    }

    private static string[] Targets(string from) => from switch
    {
        // What these can become besides this needs only TextConverter.
        "txt" or "md" or "html" or "epub" => ["pdf", "odt", "rtf", .. Pictures],
        "docx" => ["pdf", "odt", "rtf", .. Pictures],
        "csv" or "tsv" or "xlsx" => ["pdf", "xls", "ods"],
        "doc" or "odt" or "rtf" => ["pdf", "docx", "odt", "rtf", "txt", "html", "md", "epub", .. Pictures],
        "xls" or "ods" => ["pdf", "xlsx", "xls", "ods", "csv", "tsv", "html", "md"],
        "pptx" or "ppt" or "odp" => ["pdf", "pptx", "odp", .. Pictures],
        _ => [],
    };

    private async Task<ConversionOutput> RunAsync(ConversionRequest request, IProgress<double> progress, CancellationToken ct)
    {
        var (from, to, input) = (request.From.Id, request.To.Id, request.Input);
        if (PasswordCheck.IsLocked(input))
        {
            throw new ConversionException(PasswordCheck.Message);
        }

        if (!Texts.Contains(from) && !Lists.Contains(from))
        {
            // What is inside counts, not the name: exports of web sites are often pages or text called .doc or .xls.
            var real = RealKind.Of(input, from);
            if (real is null || !(Family(real) == Family(from) || (Family(real) == "any" && Family(from) != "slides")))
            {
                throw new ConversionException("This file is damaged or is not what its name says.");
            }

            from = real;
        }

        var name = Path.GetFileNameWithoutExtension(input);
        if (Lists.Contains(from) || (from == "html" && Family(request.From.Id) == "tables"))
        {
            var path = Path.Combine(request.WorkFolder, "bridge.xlsx");
            await Task.Run(() => MakeBook(input, FileFormats.Get(from), path, request.WorkFolder, name, ct), ct).ConfigureAwait(false);
            (input, from) = (path, "xlsx");
        }

        ZipGuard.CheckFile(input);
        if (from == to)
        {
            // Only its name was wrong, or it was made for this just now.
            File.Copy(input, request.Output, overwrite: true);
            return new ConversionOutput([request.Output]);
        }

        // Pages are drawn once, as a PDF; pictures and smaller PDFs are made from that.
        var options = request.Options;
        var again = Pictures.Contains(to) || (to == "pdf" && (options.Compress || options.Quality is not null || options.TargetBytes is not null || options.RemoveMetadata));
        if (again)
        {
            var pages = Path.Combine(request.WorkFolder, "pages.pdf");
            await Task.Run(() => Write(input, from, "pdf", pages, name, new Part(progress, 0, 0.7), ct), ct).ConfigureAwait(false);
            return await _pdf.ConvertAsync(request with { Inputs = [pages], From = FileFormats.Get("pdf"), Options = options with { Compress = options.Compress || options.Quality is not null } }, new Part(progress, 0.7, 1), ct).ConfigureAwait(false);
        }

        // Tables in plain formats are written by TextConverter, so they look the same whatever they were made from.
        if (Books.Contains(from) && !Books.Contains(to) && to != "pdf")
        {
            return await Task.Run(
                () =>
                {
                    var path = from == "xlsx" ? input : Path.Combine(request.WorkFolder, "middle.xlsx");
                    if (path != input)
                    {
                        Write(input, from, "xlsx", path, name, new Part(progress, 0, 0.8), ct);
                    }

                    var made = TextConverter.Convert(path, FileFormats.Get("xlsx"), request.To, request.Output, request.WorkFolder, ct, name);
                    progress.Report(1);
                    return made;
                },
                ct).ConfigureAwait(false);
        }

        await Task.Run(() => Write(input, from, to, request.Output, name, progress, ct), ct).ConfigureAwait(false);
        progress.Report(1);
        return new ConversionOutput([request.Output]);
    }

    /// <summary>Which model a format is read into. Web pages can hold both text and tables.</summary>
    private static string Family(string format) => format switch
    {
        "html" => "any",
        _ when Words.Contains(format) || Texts.Contains(format) => "text",
        _ when Books.Contains(format) || Lists.Contains(format) => "tables",
        _ => "slides",
    };

    /// <summary>Lists, and web pages under an Excel name.</summary>
    private static void MakeBook(string input, FileFormat from, string path, string workFolder, string name, CancellationToken ct)
    {
        if (from.Id != "html")
        {
            TextConverter.Convert(input, from, FileFormats.Get("xlsx"), path, workFolder, ct, name);
            return;
        }

        var rows = PageRows.Of(TextConverter.ReadText(input, "html", ct)).ToList();
        if (rows.Count == 0)
        {
            throw new ConversionException("There is no text in this file.");
        }

        XlsxWriter.Write(rows, path, ct);
    }

    private static void Write(string input, string from, string to, string output, string name, IProgress<double> progress, CancellationToken ct)
    {
        if (Words.Contains(from) || Texts.Contains(from))
        {
            WriteFlow(ReadFlow(input, from, ct), to, output, name, progress, ct);
        }
        else if (Books.Contains(from))
        {
            WriteBook(ReadBook(input, from, ct), to, output, name, progress, ct);
        }
        else
        {
            WriteDeck(ReadDeck(input, from, ct), to, output, progress, ct);
        }
    }

    private static Flow ReadFlow(string input, string from, CancellationToken ct) => from switch
    {
        "docx" => DocxFlowReader.Read(input, ct),
        "doc" => DocReader.Read(input, ct),
        "odt" => OdtFlowReader.Read(input, ct),
        "rtf" => RtfReader.Read(input, ct),
        "txt" or "md" or "html" or "epub" => SimpleToFlow.Make(TextConverter.ReadText(input, from, ct), ct),
        _ => throw new NotSupportedException(from),
    };

    private static void WriteFlow(Flow flow, string to, string output, string name, IProgress<double> progress, CancellationToken ct)
    {
        switch (to)
        {
            case "pdf":
                var pages = FlowPages.Lay(flow, new Part(progress, 0, 0.8), ct);
                PdfPress.Write(pages, output, flow.Title is { Length: > 0 } title ? title : name, flow.Author, new Part(progress, 0.8, 1), ct);
                break;
            case "docx":
                DocxFlowWriter.Write(flow, output, name, ct);
                break;
            case "odt":
                OdtFlowWriter.Write(flow, output, name, ct);
                break;
            case "rtf":
                RtfWriter.Write(flow, output, name, ct);
                break;
            case "txt" or "md" or "html" or "epub":
                TextConverter.WriteText(FlowToSimple.Make(flow, ct), to, output, name, ct);
                break;
            default:
                throw new NotSupportedException(to);
        }
    }

    private static Workbook ReadBook(string input, string from, CancellationToken ct) => from switch
    {
        "xlsx" => XlsxBook.Read(input, ct),
        "xls" => XlsBook.Read(input, ct),
        "ods" => OdsBook.Read(input, ct),
        _ => throw new NotSupportedException(from),
    };

    private static void WriteBook(Workbook book, string to, string output, string name, IProgress<double> progress, CancellationToken ct)
    {
        switch (to)
        {
            case "pdf":
                SheetPrinter.WritePdf(book, output, name, progress, ct);
                break;
            case "xlsx":
                XlsxBookWriter.Write(book, output, ct);
                break;
            case "xls":
                XlsBookWriter.Write(book, output, ct);
                break;
            case "ods":
                OdsBookWriter.Write(book, output, ct);
                break;
            default:
                throw new NotSupportedException(to);
        }
    }

    private static Deck ReadDeck(string input, string from, CancellationToken ct) => from switch
    {
        "pptx" => PptxReader.Read(input, ct),
        "ppt" => PptReader.Read(input, ct),
        "odp" => OdpReader.Read(input, ct),
        _ => throw new NotSupportedException(from),
    };

    private static void WriteDeck(Deck deck, string to, string output, IProgress<double> progress, CancellationToken ct)
    {
        switch (to)
        {
            case "pdf":
                DeckPages.WritePdf(deck, output, progress, ct);
                break;
            case "pptx":
                PptxWriter.Write(deck, output, ct);
                break;
            case "odp":
                OdpWriter.Write(deck, output, ct);
                break;
            default:
                throw new NotSupportedException(to);
        }
    }

    private sealed class Part(IProgress<double> whole, double from, double to) : IProgress<double>
    {
        public void Report(double value) => whole.Report(from + (value * (to - from)));
    }
}
