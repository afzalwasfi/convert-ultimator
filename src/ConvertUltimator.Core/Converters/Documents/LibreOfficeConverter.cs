using System.Collections.Frozen;
using ConvertUltimator.Core.Converters.Documents.Office;
using ConvertUltimator.Core.Formats;

namespace ConvertUltimator.Core.Converters.Documents;

/// <summary>Word, Excel, PowerPoint and OpenDocument files, through a LibreOffice that is installed on the PC.</summary>
/// <param name="locate">Finds LibreOffice; tests pass their own.</param>
/// <param name="dataFolder">Where LibreOffice's own settings and copies of the files being converted go.</param>
public sealed class LibreOfficeConverter(IProcessRunner runner, IAppLog log, Func<OfficeProgram?>? locate = null, string? dataFolder = null) : IConverter, IAsyncDisposable
{
    // Text formats are made into docx or xlsx first: LibreOffice reads those better than it guesses at encodings and separators.
    private static readonly FrozenSet<string> Texts = ["txt", "md", "html", "epub"];
    private static readonly FrozenSet<string> Lists = ["csv", "tsv"];
    private static readonly FrozenSet<string> Pictures = ["jpg", "png", "webp", "tiff"];

    private static readonly FrozenDictionary<string, string> Documents = new Dictionary<string, string>
    {
        ["docx"] = "docx:MS Word 2007 XML", ["doc"] = "doc:MS Word 97", ["odt"] = "odt:writer8", ["rtf"] = "rtf:Rich Text Format",
    }.ToFrozenDictionary();

    private static readonly FrozenDictionary<string, string> Sheets = new Dictionary<string, string>
    {
        ["xlsx"] = "xlsx:Calc MS Excel 2007 XML", ["xls"] = "xls:MS Excel 97", ["ods"] = "ods:calc8",
    }.ToFrozenDictionary();

    private static readonly FrozenDictionary<string, string> Slides = new Dictionary<string, string>
    {
        ["pptx"] = "pptx:Impress MS PowerPoint 2007 XML", ["ppt"] = "ppt:MS PowerPoint 97", ["odp"] = "odp:impress8",
    }.ToFrozenDictionary();

    private readonly OfficeQueue _queue = new(runner, log, dataFolder ?? DefaultFolder);
    private readonly Func<OfficeProgram?> _locate = locate ?? OfficeLocator.Find;
    private readonly PdfConverter _pdf = new(log);
    private readonly SemaphoreSlim _drawing = new(new PdfConverter(log).MaxParallel);
    private readonly Lock _finding = new();
    private OfficeProgram? _program;
    private long _nextLook;

    public string Id => "libreoffice";

    /// <summary>
    /// Not how many really run (that is two at most) but how many are handed over at once: the more files share
    /// one start of LibreOffice, the less each one costs.
    /// </summary>
    public int MaxParallel => 96;

    private static string DefaultFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "ConvertUltimator", "LibreOffice");

    public EngineSetup? NeedsSetup => Program() is not null ? null : new EngineSetup(
        "LibreOffice",
        OperatingSystem.IsWindows()
            ? "needed for Word, Excel and PowerPoint files"
            : "needed for Word, Excel and PowerPoint files; install the package \"libreoffice\", or \"org.libreoffice.LibreOffice\" from Flathub",
        "about 350 MB",
        "https://www.libreoffice.org/download/",
        OperatingSystem.IsWindows() ? InstallAsync : null);

    public int Score(FileFormat from, FileFormat to, ConvertOptions options) =>
        options.MergeIntoOne || from == to ? 0 : Targets(from.Id).Contains(to.Id) ? 50 : 0;

    public async Task<ConversionOutput> ConvertAsync(ConversionRequest request, IProgress<double> progress, CancellationToken ct)
    {
        var program = Program() ?? throw new ConversionException("LibreOffice is needed for this file and is not installed.");
        var (from, to) = (request.From.Id, request.To.Id);
        var input = request.Input;

        // xls and xlsx are left to LibreOffice, which knows Excel's built-in password for read-only books.
        if (from is not ("xls" or "xlsx") && PasswordCheck.IsLocked(input))
        {
            throw new ConversionException(PasswordCheck.Message);
        }

        if (PasswordCheck.IsUnreadable(input, from))
        {
            throw new ConversionException("This file is damaged or is not what its name says.");
        }

        if (Texts.Contains(from) || Lists.Contains(from))
        {
            var bridge = Texts.Contains(from) ? FileFormats.Get("docx") : FileFormats.Get("xlsx");
            var path = Path.Combine(request.WorkFolder, "bridge" + bridge.Extension);
            TextConverter.Convert(input, request.From, bridge, path, request.WorkFolder, ct);
            (input, from) = (path, bridge.Id);
        }

        // LibreOffice itself has no limits on what a small file may unpack to.
        ZipGuard.CheckFile(input);

        // LibreOffice's own web, text and CSV files lose pictures and sheets, so those are written by ours.
        var after = Pictures.Contains(to) ? "pdf"
            : Sheets.ContainsKey(from) && !Sheets.ContainsKey(to) && to != "pdf" ? "xlsx"
            : Documents.ContainsKey(from) && !Documents.ContainsKey(to) && to != "pdf" ? "docx"
            : null;

        var middle = after is null ? request.Output : Path.Combine(request.WorkFolder, "middle." + after);
        await RunAsync(program, request.Input, input, from, Target(from, after ?? to, request.Options), middle, new Part(progress, 0, after is null ? 1 : 0.8), ct).ConfigureAwait(false);
        return after switch
        {
            null => new ConversionOutput([request.Output]),
            "pdf" => await DrawAsync(request with { Inputs = [middle], From = FileFormats.Get("pdf") }, new Part(progress, 0.8, 1), ct).ConfigureAwait(false),
            _ => TextConverter.Convert(middle, FileFormats.Get(after), request.To, request.Output, request.WorkFolder, ct, Path.GetFileNameWithoutExtension(request.Input)),
        };
    }

    /// <summary>Many files wait for LibreOffice at once, but pages take real memory while they are drawn.</summary>
    private async Task<ConversionOutput> DrawAsync(ConversionRequest request, IProgress<double> progress, CancellationToken ct)
    {
        await _drawing.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await _pdf.ConvertAsync(request, progress, ct).ConfigureAwait(false);
        }
        finally
        {
            _drawing.Release();
        }
    }

    public ValueTask DisposeAsync() => _queue.DisposeAsync();

    private static IEnumerable<string> Targets(string from)
    {
        if (Texts.Contains(from))
        {
            return ["pdf", "doc", "odt", "rtf", .. Pictures];
        }

        if (Lists.Contains(from))
        {
            return ["pdf", "xls", "ods"];
        }

        return from switch
        {
            // The rest of what these two can become needs no LibreOffice.
            "docx" => ["pdf", "doc", "odt", "rtf", .. Pictures],
            "xlsx" => ["pdf", "xls", "ods"],
            "doc" or "odt" or "rtf" => ["pdf", "docx", "doc", "odt", "rtf", "txt", "html", "md", "epub", .. Pictures],
            "xls" or "ods" => ["pdf", "xlsx", "xls", "ods", "csv", "tsv", "html", "md"],
            _ => Slides.ContainsKey(from) ? ["pdf", "pptx", "ppt", "odp", .. Pictures] : [],
        };
    }

    /// <summary>The words after --convert-to.</summary>
    private static string Target(string from, string to, ConvertOptions options)
    {
        if (to != "pdf")
        {
            return (Documents.GetValueOrDefault(to) ?? Sheets.GetValueOrDefault(to) ?? Slides.GetValueOrDefault(to))!;
        }

        // Without a filter LibreOffice picks the right one for each file, so mixed files can share one start.
        if (options is { Compress: false, Quality: null })
        {
            return "pdf";
        }

        var app = Documents.ContainsKey(from) ? "writer" : Sheets.ContainsKey(from) ? "calc" : "impress";
        var quality = Math.Clamp(options.Quality ?? 70, 1, 100);
        var smaller = options.Compress ? """,  "ReduceImageResolution":{"type":"boolean","value":"true"},"MaxImageResolution":{"type":"long","value":"150"}""".Replace(" ", string.Empty, StringComparison.Ordinal) : string.Empty;
        return $$$"""pdf:{{{app}}}_pdf_Export:{"Quality":{"type":"long","value":"{{{quality}}}"}{{{smaller}}}}""";
    }

    private async Task RunAsync(OfficeProgram program, string original, string input, string from, string target, string output, IProgress<double> progress, CancellationToken ct)
    {
        try
        {
            await _queue.ConvertAsync(program, input, from, target, output, progress, ct).ConfigureAwait(false);
        }
        catch (OfficeRefusedException ex)
        {
            throw new ConversionException(
                PasswordCheck.IsLocked(original) ? PasswordCheck.Message
                : ex.WasOpened ? "LibreOffice could read this file but not save it in the new format."
                : "LibreOffice could not open this file, so it may be damaged.", ex);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new ConversionException("LibreOffice could not be started, so it may need to be installed again.", ex);
        }
    }

    private async Task InstallAsync(IProgress<double> progress, CancellationToken ct)
    {
        await OfficeInstaller.InstallAsync(runner, OfficeInstaller.FindWinget(), progress, ct).ConfigureAwait(false);
        lock (_finding)
        {
            _nextLook = 0;
        }

        if (Program() is null)
        {
            throw new ConversionException("LibreOffice was installed but can't be found, so please restart Convert Ultimator.");
        }
    }

    /// <summary>Asked for every format the window offers, so a missing LibreOffice is only looked for now and then.</summary>
    private OfficeProgram? Program()
    {
        lock (_finding)
        {
            if (_program is null && Environment.TickCount64 >= _nextLook)
            {
                _program = _locate();
                _nextLook = Environment.TickCount64 + 3000;
            }

            return _program;
        }
    }

    private sealed class Part(IProgress<double> whole, double from, double to) : IProgress<double>
    {
        public void Report(double value) => whole.Report(from + (value * (to - from)));
    }
}
