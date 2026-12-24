using System.Collections.Concurrent;
using ConvertUltimator.Core.Formats;

namespace ConvertUltimator.Core.Engine;

/// <summary>A file to convert.</summary>
/// <param name="Root">The folder that was added, when it came from one, so its subfolders can be recreated in the output.</param>
public sealed record SourceFile(string Path, FileFormat Format, long Bytes, string? Root = null);

/// <param name="Folder">Null to save next to each original.</param>
public sealed record OutputPlace(string? Folder);

public enum JobStage
{
    Waiting,
    Running,
    Done,

    /// <summary>Compressing did not make it smaller, so nothing was saved.</summary>
    AlreadySmall,
    Failed,
    Stopped,
}

/// <param name="Progress">0 to 1.</param>
/// <param name="Output">The saved file, or the folder when there are several.</param>
/// <param name="Bytes">Size of everything that was saved.</param>
public sealed record JobReport(SourceFile File, JobStage Stage, double Progress = 0, string? Output = null, long Bytes = 0, string? Message = null);

/// <summary>
/// Converts many files at once. Originals are only ever read, and an existing file is never overwritten:
/// each result is made in a temporary folder and moved into place under a free name when it is complete.
/// </summary>
public sealed class ConversionEngine(IReadOnlyList<IConverter> converters, IAppLog log, string? tempRoot = null) : IAsyncDisposable
{
    private readonly string _tempRoot = tempRoot ?? Path.Combine(Path.GetTempPath(), "ConvertUltimator");
    private readonly Lock _naming = new();
    private int _cleaned;

    public IReadOnlyList<IConverter> Converters { get; } = converters;

    /// <summary>Ends programs that a converter keeps running, such as LibreOffice.</summary>
    public async ValueTask DisposeAsync()
    {
        foreach (var converter in Converters.OfType<IAsyncDisposable>())
        {
            await converter.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>The best converter for this, or null when it can't be done.</summary>
    public IConverter? Pick(FileFormat from, FileFormat to, ConvertOptions options)
    {
        if (!to.CanWrite)
        {
            return null;
        }

        // One that is ready wins over a better one that still has to be set up.
        return Converters
            .Select(c => (Converter: c, Score: c.Score(from, to, options)))
            .Where(x => x.Score > 0)
            .OrderBy(x => x.Converter.NeedsSetup is null ? 0 : 1)
            .ThenByDescending(x => x.Score)
            .Select(x => x.Converter)
            .FirstOrDefault();
    }

    /// <summary>What every one of these formats can become.</summary>
    public IReadOnlyList<FileFormat> TargetsFor(IEnumerable<FileFormat> from, ConvertOptions options)
    {
        var sources = from.Distinct().ToList();
        return sources.Count == 0 ? [] : [.. FileFormats.All.Where(to => sources.All(s => Pick(s, to, options) is not null))];
    }

    /// <summary>Converts everything. <paramref name="to"/> null keeps each file's own format, for compressing and resizing.</summary>
    /// <param name="report">Called from several threads.</param>
    public async Task RunAsync(IReadOnlyList<SourceFile> files, FileFormat? to, ConvertOptions options, OutputPlace place, Action<JobReport> report, CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _cleaned, 1) == 0)
        {
            _ = Task.Run(RemoveAbandoned, CancellationToken.None);
        }

        if (options.MergeIntoOne && to is not null && files.Count > 1)
        {
            await MergeAsync(files, to, options, place, report, ct).ConfigureAwait(false);
            return;
        }

        var work = new List<(SourceFile File, FileFormat To, IConverter Converter)>();
        foreach (var file in files)
        {
            var target = to ?? file.Format;
            var converter = Pick(file.Format, target, options);
            if (converter is null)
            {
                report(new JobReport(file, JobStage.Failed, Message: $"{file.Format.Label} can't be turned into {target.Label}."));
            }
            else if (converter.NeedsSetup is { } setup)
            {
                report(new JobReport(file, JobStage.Failed, Message: $"{setup.Name} is needed for this."));
            }
            else
            {
                work.Add((file, target, converter));
            }
        }

        // Each engine has its own limit, so a long video doesn't hold up a folder of pictures.
        await Task.WhenAll(work.GroupBy(w => w.Converter).Select(async group =>
        {
            var queue = new ConcurrentQueue<(SourceFile File, FileFormat To, IConverter Converter)>(group);
            await Task.WhenAll(Enumerable.Range(0, Math.Clamp(group.Key.MaxParallel, 1, queue.Count)).Select(_ => Task.Run(async () =>
            {
                while (queue.TryDequeue(out var item))
                {
                    await RunOneAsync([item.File], item.File, item.To, item.Converter, options, place, report, ct).ConfigureAwait(false);
                }
            }, CancellationToken.None))).ConfigureAwait(false);
        })).ConfigureAwait(false);
    }

    private async Task MergeAsync(IReadOnlyList<SourceFile> files, FileFormat to, ConvertOptions options, OutputPlace place, Action<JobReport> report, CancellationToken ct)
    {
        var fits = files.Select(f => Pick(f.Format, to, options)).Distinct().ToList();
        if (fits is not [{ NeedsSetup: null } converter])
        {
            foreach (var file in files)
            {
                report(new JobReport(file, JobStage.Failed, Message: $"These files can't be joined into one {to.Label}."));
            }

            return;
        }

        await RunOneAsync([.. files.Select(f => f.Path)], files, to, converter, options, place, report, ct).ConfigureAwait(false);
    }

    private Task RunOneAsync(SourceFile[] inputs, SourceFile file, FileFormat to, IConverter converter, ConvertOptions options, OutputPlace place, Action<JobReport> report, CancellationToken ct) =>
        RunOneAsync([.. inputs.Select(i => i.Path)], [file], to, converter, options, place, report, ct);

    private async Task RunOneAsync(IReadOnlyList<string> inputs, IReadOnlyList<SourceFile> files, FileFormat to, IConverter converter, ConvertOptions options, OutputPlace place, Action<JobReport> report, CancellationToken ct)
    {
        void ReportAll(JobStage stage, double progress = 0, string? output = null, long bytes = 0, string? message = null)
        {
            foreach (var f in files)
            {
                report(new JobReport(f, stage, progress, output, bytes, message));
            }
        }

        if (ct.IsCancellationRequested)
        {
            ReportAll(JobStage.Stopped);
            return;
        }

        var first = files[0];
        var folder = Path.Combine(_tempRoot, Guid.NewGuid().ToString("N"));
        try
        {
            ReportAll(JobStage.Running);
            var workFolder = Directory.CreateDirectory(Path.Combine(folder, "work")).FullName;
            var temp = Path.Combine(folder, "result" + to.Extension);
            var request = new ConversionRequest(inputs, first.Format, to, temp, workFolder, options);
            var result = await converter.ConvertAsync(request, new Relay(p => ReportAll(JobStage.Running, Math.Clamp(p, 0, 1))), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            var made = result.Outputs.Where(File.Exists).ToList();
            var bytes = made.Sum(p => new FileInfo(p).Length);
            if (made.Count == 0 || bytes == 0)
            {
                throw new ConversionException("The converter finished without making a file.");
            }

            if (options.Compress && options.Resize == ResizeMode.None && files.Count == 1 && first.Format == to && bytes >= new FileInfo(first.Path).Length)
            {
                ReportAll(JobStage.AlreadySmall, 1, message: "It is already as small as it gets, so nothing was saved.");
                return;
            }

            ReportAll(JobStage.Done, 1, Save(made, first, to, options, place), bytes, result.Note);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            ReportAll(JobStage.Stopped);
        }
        catch (Exception ex)
        {
            log.Error($"{first.Path} to {to.Id} with {converter.Id}", ex);
            ReportAll(JobStage.Failed, message: ex switch
            {
                ConversionException => ex.Message,
                TimeoutException => "It took too long and was stopped.",
                UnauthorizedAccessException => "There is no permission to read the file or save here.",
                FileNotFoundException or DirectoryNotFoundException => "The file is no longer there.",
                IOException => $"The file could not be read or saved. {ex.Message}",
                _ => "This file could not be converted. It may be damaged.",
            });
        }
        finally
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.Warn($"{folder}: {ex.Message}");
            }
        }
    }

    /// <summary>Moves the results to a free name and returns the file, or the folder when there are several.</summary>
    private string Save(IReadOnlyList<string> made, SourceFile file, FileFormat to, ConvertOptions options, OutputPlace place)
    {
        var source = Path.GetDirectoryName(Path.GetFullPath(file.Path))!;
        var target = source;
        if (place.Folder is { } folderChosen && Path.GetFullPath(folderChosen) is var chosen)
        {
            var below = file.Root is { } root ? Path.GetRelativePath(root, source) : ".";
            target = below == "." || below.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(below) ? chosen : Path.Combine(chosen, below);
        }

        var name = Path.GetFileNameWithoutExtension(file.Path);
        if (file.Format == to && target.Equals(source, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            name += options.MergeIntoOne ? " (joined)" : options.Compress ? " (smaller)" : options.Resize != ResizeMode.None ? " (resized)" : " (converted)";
        }

        // Naming and moving together, so two files with the same name can't take the same place.
        lock (_naming)
        {
            Directory.CreateDirectory(target);
            if (made.Count == 1)
            {
                var path = FreeName(target, name, Path.GetExtension(made[0]));
                File.Move(made[0], path, overwrite: false);
                return path;
            }

            var folder = Directory.CreateDirectory(FreeName(target, name, string.Empty)).FullName;
            var digits = made.Count.ToString(System.Globalization.CultureInfo.InvariantCulture).Length;
            for (var i = 0; i < made.Count; i++)
            {
                var number = (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture).PadLeft(digits, '0');
                File.Move(made[i], Path.Combine(folder, $"{name} {number}{Path.GetExtension(made[i])}"), overwrite: false);
            }

            return folder;
        }
    }

    /// <summary>A run that was killed can't tidy up after itself. A day is longer than any run that is still going.</summary>
    internal void RemoveAbandoned()
    {
        try
        {
            foreach (var folder in Directory.Exists(_tempRoot) ? Directory.GetDirectories(_tempRoot) : [])
            {
                if (Guid.TryParseExact(Path.GetFileName(folder), "N", out _) && Directory.GetLastWriteTimeUtc(folder) < DateTime.UtcNow.AddDays(-1))
                {
                    Directory.Delete(folder, recursive: true);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Warn($"{_tempRoot}: {ex.Message}");
        }
    }

    private static string FreeName(string folder, string name, string extension)
    {
        var path = Path.Combine(folder, name + extension);
        for (var n = 2; File.Exists(path) || Directory.Exists(path); n++)
        {
            path = Path.Combine(folder, $"{name} ({n}){extension}");
        }

        return path;
    }

    /// <summary>Progress{T} posts to the thread pool, which can deliver "50%" after "done".</summary>
    private sealed class Relay(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
