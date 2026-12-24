using ConvertUltimator.Core;
using ConvertUltimator.Core.Formats;

namespace ConvertUltimator.App.Services.Demo;

/// <summary>
/// Pretends to convert: it takes a believable time and writes a file of a believable size, without reading the input.
/// For --demo, screenshots and tests.
/// </summary>
public sealed class DemoConverter(string id, int maxParallel, TimeSpan perFile, double sizeFactor, Func<FileFormat, FileFormat, ConvertOptions, int> score, EngineSetup? setup = null) : IConverter
{
    private volatile bool _ready;

    public string Id => id;

    public int MaxParallel => maxParallel;

    public EngineSetup? NeedsSetup => setup is null || _ready ? null : setup with { InstallAsync = InstallAsync };

    public int Score(FileFormat from, FileFormat to, ConvertOptions options) => score(from, to, options);

    /// <summary>The same division of work as the real converters. LibreOffice still has to be set up.</summary>
    public static IReadOnlyList<IConverter> CreateSet(double speed = 1)
    {
        TimeSpan Ms(double ms) => TimeSpan.FromMilliseconds(ms / speed);
        return
        [
            new DemoConverter("images", 4, Ms(420), 0.31, (from, to, _) =>
                from.Group == FormatGroup.Image && (to.Group == FormatGroup.Image || to.Id == "pdf") ? 10 : 0),
            new DemoConverter("media", 2, Ms(3600), 0.38, (from, to, _) =>
                (from.Group == FormatGroup.Video && (to.Group is FormatGroup.Video or FormatGroup.Audio || to.Id == "gif"))
                || (from.Group == FormatGroup.Audio && to.Group == FormatGroup.Audio) ? 10 : 0),
            new DemoConverter("pdf", 2, Ms(800), 0.64, (from, to, options) =>
                from.Id == "pdf" && (to.Id is "docx" or "txt" or "html" or "jpg" or "png" || (to.Id == "pdf" && (options.Compress || options.MergeIntoOne || options.RemoveMetadata))) ? 10 : 0),
            new DemoConverter("text", 4, Ms(200), 0.9, (from, to, options) =>
                (from.Id is "txt" or "html" or "md" or "epub" && to.Id is "pdf" or "txt" or "html" or "md" or "docx" && from != to)
                || (from.Id is "csv" or "tsv" && to.Id is "xlsx" or "csv" or "tsv" or "html" && from != to) ? 5 : 0),
            new DemoConverter("office", 1, Ms(1100), 0.47, (from, to, options) =>
                from.Group is FormatGroup.Document or FormatGroup.Spreadsheet or FormatGroup.Presentation && from.Id != "pdf"
                && (to.Id == "pdf" || (to.Group == from.Group && (from != to || options.Compress))) ? 3 : 0,
                new EngineSetup("LibreOffice", "needed for Word, Excel and PowerPoint files", "about 350 MB", "https://www.libreoffice.org", null)),
        ];
    }

    public async Task<ConversionOutput> ConvertAsync(ConversionRequest request, IProgress<double> progress, CancellationToken ct)
    {
        var name = Path.GetFileName(request.Input);
        var length = request.Inputs.Sum(p => new FileInfo(p).Length);

        // The same file always takes the same time, so pictures of a run can be repeated.
        var steady = name.Aggregate(7u, (h, c) => (h * 31) + c) % 100 / 100.0;
        var steps = perFile > TimeSpan.FromMilliseconds(600) ? 20 : 4;
        for (var i = 1; i <= steps; i++)
        {
            await Task.Delay(perFile * (0.6 + (0.8 * steady)) / steps, ct).ConfigureAwait(false);
            progress.Report((double)i / steps);
        }

        if (name.Contains("damaged", StringComparison.OrdinalIgnoreCase))
        {
            throw new ConversionException("The file is damaged and can't be read.");
        }

        if (name.Contains("locked", StringComparison.OrdinalIgnoreCase))
        {
            throw new ConversionException("It has a password. Remove the password and try again.");
        }

        var factor = sizeFactor * (0.8 + (0.4 * steady)) * (request.Options.Quality is { } q ? 0.35 + (q / 115.0) : 1);
        var size = Math.Max(400, (long)(length * factor));
        await using (var output = File.Create(request.Output))
        {
            output.SetLength(request.Options.TargetBytes is { } limit ? Math.Min(size, limit * 95 / 100) : size);
        }

        return new ConversionOutput([request.Output]);
    }

    private async Task InstallAsync(IProgress<double> progress, CancellationToken ct)
    {
        for (var i = 0; i <= 40; i++)
        {
            progress.Report(i / 40.0);
            await Task.Delay(perFile / 11, ct).ConfigureAwait(false);
        }

        _ready = true;
    }
}
