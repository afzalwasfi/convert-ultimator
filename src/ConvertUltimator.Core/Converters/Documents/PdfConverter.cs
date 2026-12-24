using ConvertUltimator.Core.Converters.Documents.Pdf;
using ConvertUltimator.Core.Converters.Documents.Slides.Pptx;
using ConvertUltimator.Core.Formats;

namespace ConvertUltimator.Core.Converters.Documents;

/// <summary>
/// Everything that starts from a PDF. Text formats come from one model of the document with paragraphs, headings, lists
/// and tables, so a Word file can be edited like one that was typed.
/// </summary>
public sealed class PdfConverter(IAppLog log) : IConverter
{
    /// <summary>A file that takes longer than this is broken or made to hang programs.</summary>
    internal TimeSpan Limit { get; init; } = TimeSpan.FromMinutes(20);

    public string Id => "pdf";

    /// <summary>Pages are already read side by side, so two files keep the processor busy.</summary>
    public int MaxParallel => Environment.ProcessorCount >= 4 ? 2 : 1;

    public int Score(FileFormat from, FileFormat to, ConvertOptions options)
    {
        if (from.Id != "pdf")
        {
            return 0;
        }

        return to.Id switch
        {
            // Without one of these there would be nothing to do.
            "pdf" => options.Compress || options.MergeIntoOne || options.RemoveMetadata || options.TargetBytes is not null ? 100 : 0,
            "docx" or "txt" or "html" or "md" or "rtf" or "pptx" or "xlsx" or "csv" or "png" or "jpg" or "webp" or "tiff" => 100,
            _ => 0,
        };
    }

    public async Task<ConversionOutput> ConvertAsync(ConversionRequest request, IProgress<double> progress, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Limit);
        try
        {
            return request.To.Id switch
            {
                "pdf" => await PdfShrinker.ConvertAsync(request, progress, limit.Token).ConfigureAwait(false),
                "png" or "jpg" or "webp" or "tiff" => await PdfPictures.SaveAsync(request, progress, limit.Token).ConfigureAwait(false),
                "pptx" => await SlidesAsync(request, progress, limit.Token).ConfigureAwait(false),
                _ => await WriteAsync(request, progress, limit.Token).ConfigureAwait(false),
            };
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Reading the PDF took too long.", ex);
        }
    }

    private async Task<ConversionOutput> WriteAsync(ConversionRequest request, IProgress<double> progress, CancellationToken ct)
    {
        var to = request.To.Id;
        var pictures = to is "docx" or "html" or "rtf";
        var source = await PdfSource.OpenAsync(request.Input, ct).ConfigureAwait(false);
        var content = await DocumentReader.ReadAsync(source, pictures, log, new Part(progress, 0, 0.7), ct).ConfigureAwait(false);
        if (!pictures && content.ScannedPages == content.Pages.Count)
        {
            throw new ConversionException("This PDF has only pictures of pages and no text to read.");
        }

        if (to is "xlsx" or "csv")
        {
            return Sheets(request, content, ct);
        }

        if (pictures)
        {
            await PdfPictures.FillAsync(source.Bytes, content, log, new Part(progress, 0.7, 0.9), ct).ConfigureAwait(false);
        }

        var metadata = !request.Options.RemoveMetadata;
        await Task.Run(() =>
        {
            switch (to)
            {
                case "docx":
                    DocxWriter.Write(content, request.Output, metadata, ct);
                    break;
                case "html":
                    TextWriters.WriteHtml(content, request.Output, metadata, ct);
                    break;
                case "rtf":
                    TextWriters.WriteRtf(content, request.Output, metadata, ct);
                    break;
                case "md":
                    TextWriters.WriteMarkdown(content, request.Output, ct);
                    break;
                default:
                    TextWriters.WriteText(content, request.Output, ct);
                    break;
            }
        }, ct).ConfigureAwait(false);
        progress.Report(1);
        return new ConversionOutput([request.Output], NoteFor(content, pictures));
    }

    private async Task<ConversionOutput> SlidesAsync(ConversionRequest request, IProgress<double> progress, CancellationToken ct)
    {
        var source = await PdfSource.OpenAsync(request.Input, ct).ConfigureAwait(false);
        var pages = await source.ReadAsync(false, log, new Part(progress, 0, 0.4), ct).ConfigureAwait(false);
        var note = pages.Any(p => p.Scanned || p.Recognised) ? "Scanned pages stay pictures, because they have no text to read." : null;
        var deck = await SlideMaker.MakeAsync(source, pages, !request.Options.RemoveMetadata, log, new Part(progress, 0.4, 0.9), ct).ConfigureAwait(false);
        await Task.Run(() => PptxWriter.Write(deck, request.Output, ct), ct).ConfigureAwait(false);
        progress.Report(1);
        return new ConversionOutput([request.Output], note);
    }

    private static ConversionOutput Sheets(ConversionRequest request, PdfContent content, CancellationToken ct)
    {
        var tables = content.Tables.ToList();
        if (tables.Count == 0)
        {
            throw new ConversionException("There is no table in this PDF to put in a spreadsheet.");
        }

        if (request.To.Id == "csv")
        {
            return new ConversionOutput(SheetWriter.WriteCsv(tables, request.Output, request.WorkFolder, ct));
        }

        SheetWriter.WriteXlsx(tables, request.Output, ct);
        return new ConversionOutput([request.Output]);
    }

    private static string? NoteFor(PdfContent content, bool pictures)
    {
        if (content.ScannedPages > 0)
        {
            return pictures ? "Scanned pages stay pictures, because they have no text to read." : "Scanned pages are left out, because they have no text to read.";
        }

        return content.HasRecognisedText ? "This is a scan with recognised text. The text was used and may contain reading mistakes." : null;
    }

    /// <summary>One stage of the work, as a part of the whole.</summary>
    private sealed class Part(IProgress<double> whole, double from, double to) : IProgress<double>
    {
        public void Report(double value) => whole.Report(from + ((to - from) * value));
    }
}
