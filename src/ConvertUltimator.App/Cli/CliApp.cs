using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using ConvertUltimator.App.Batch;
using ConvertUltimator.App.ViewModels;
using ConvertUltimator.Core;
using ConvertUltimator.Core.Engine;
using ConvertUltimator.Core.Formats;

namespace ConvertUltimator.App.Cli;

public sealed record CliFile(string Input, string Result, string? Output, long BytesBefore, long? BytesAfter, string? Message);

public sealed record CliReport(IReadOnlyList<CliFile> Files, int Done, int AlreadySmall, int Skipped, int Failed, int Stopped, long BytesBefore, long BytesAfter);

public sealed record CliFormat(string Id, string Name, string Group, IReadOnlyList<string> Extensions, bool CanWrite, IReadOnlyList<string> To);

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(CliReport))]
[JsonSerializable(typeof(IReadOnlyList<CliFormat>))]
internal sealed partial class CliJsonContext : JsonSerializerContext;

/// <summary>The same work without a window.</summary>
public static class CliApp
{
    public const int Ok = 0;
    public const int SomeFailed = 1;
    public const int WrongUsage = 2;
    public const int SetupNeeded = 3;

    /// <summary>What a shell reports for a program that ended with Ctrl+C.</summary>
    public const int StoppedByUser = 130;

    private const string Help = """
        Convert Ultimator converts, compresses and resizes files on this computer. Originals are never changed.

        Usage:
          convert-ultimator                                    open the window
          convert-ultimator convert <files or folders> --to <format>
          convert-ultimator compress <files or folders>        make them smaller, same format
          convert-ultimator resize <files or folders> --resize <size>
          convert-ultimator formats [<format>]                 list the formats, or what one can become
          convert-ultimator --version

        Options:
          --to webp            the new format; with several, "--to jpg,mp4", each file gets the one that suits it
          --out <folder>       save there instead of next to the originals
          --quality 80         1 (small) to 100 (best)
          --max-size 10MB      keep each file under this size
          --resize 1920x1080   fit images inside this size; "1920x" for any height, "50%" for half
          --fill               with --resize: exactly that size, cropping what sticks out
          --strip              remove location, camera and author details
          --merge              with --to pdf: join images or PDFs into one file
          --setup              set up a free program such as LibreOffice when files need it
          --json               print the result as JSON
          --quiet              print only problems
          --                   everything after this is a file name, even when it starts with a dash

        Exit codes: 0 done, 1 some files failed, 2 wrong usage, 3 a program has to be set up first, 130 stopped.
        """;

    public static bool IsCommand(IReadOnlyList<string> args) =>
        args.Count > 0 && args[0] is "convert" or "compress" or "resize" or "formats" or "help" or "--help" or "-h" or "--version";

    public static string Version =>
        typeof(CliApp).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "unknown";

    public static async Task<int> RunAsync(IReadOnlyList<string> args, Func<bool, ConversionEngine> createEngine, TextWriter output, TextWriter error, CancellationToken ct)
    {
        switch (args[0])
        {
            case "--version":
                await output.WriteLineAsync(Version);
                return Ok;
            case "help" or "--help" or "-h":
                await output.WriteLineAsync(Help);
                return Ok;
            case "formats":
                return await FormatsAsync([.. args.Skip(1)], createEngine, output, error);
        }

        var job = Enum.Parse<Job>(args[0], ignoreCase: true);
        var typed = CliArguments.Parse(job, [.. args.Skip(1)]);
        if (typed.Error is { } problem)
        {
            await error.WriteLineAsync($"{problem}\n\nRun \"convert-ultimator help\" to see how it works.");
            return WrongUsage;
        }

        if (typed.Paths.FirstOrDefault(p => !Path.Exists(p)) is { } missing)
        {
            await error.WriteLineAsync($"There is no file or folder called {missing}.");
            return WrongUsage;
        }

        try
        {
            await using var engine = createEngine(typed.Demo);
            return await RunAsync(typed, engine, output, error, ct);
        }
        catch (OperationCanceledException)
        {
            await error.WriteLineAsync("Stopped.");
            return StoppedByUser;
        }
    }

    private static async Task<int> RunAsync(CliArguments typed, ConversionEngine engine, TextWriter output, TextWriter error, CancellationToken ct)
    {
        var options = typed.Options;
        var planner = new BatchPlanner(engine);
        var collected = FileCollector.Collect(typed.Paths, ct: ct);
        if (collected.Unknown > 0)
        {
            await error.WriteLineAsync($"{Texts.Files(collected.Unknown)} left out, because the format isn't known.");
        }

        if (collected.Files.Count == 0)
        {
            await error.WriteLineAsync("There is nothing to work on.");
            return SomeFailed;
        }

        // One converter has to read everything that goes into the joined file.
        if (typed.Merge && collected.Files.Select(f => f.Format).Distinct().Where(f => planner.CanJoin([f], typed.To[0], options)).ToList() is { Count: > 1 } mixed
            && !planner.CanJoin(mixed, typed.To[0], options))
        {
            await error.WriteLineAsync($"{string.Join(", ", mixed.Select(f => f.Label))} files can't be joined into one PDF together. Turn them into PDFs first, then join those.");
            return SomeFailed;
        }

        // Each file gets the first of the wanted formats that it can become.
        FileFormat? TargetFor(FileFormat from) => typed.To.Count == 0 ? null
            : typed.To.OrderBy(to => FileKinds.Of(to) == FileKinds.Of(from) ? 0 : 1).FirstOrDefault(to => planner.Decide(from, to, options).Verdict != Verdict.Impossible) ?? typed.To[0];

        List<PlannedGroup> Groups() => typed.Merge
            ? [new PlannedGroup([.. collected.Files.Where(f => planner.CanJoin([f.Format], typed.To[0], options))], typed.To[0], Join: true)]
            : [.. collected.Files.GroupBy(f => TargetFor(f.Format)).Select(g => new PlannedGroup([.. g], g.Key))];

        EngineSetup? Missing(SourceFile f) => typed.Merge
            ? planner.CanJoin([f.Format], typed.To[0], options) ? planner.JoinNeeds([f.Format], typed.To[0], options) : null
            : planner.Decide(f.Format, TargetFor(f.Format), options).Setup;

        var refused = false;
        foreach (var setup in collected.Files.Select(f => f.Format).Distinct().Select(f => Missing(collected.Files.First(x => x.Format == f))).OfType<EngineSetup>().DistinctBy(s => s.Name).ToList())
        {
            if (typed.Setup && setup.InstallAsync is { } install)
            {
                await error.WriteLineAsync($"Setting up {setup.Name} ({setup.Size})");
                try
                {
                    await install(new Progress<double>(), ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    await error.WriteLineAsync($"{setup.Name} could not be set up. {(ex is ConversionException ? ex.Message : "Check your internet connection.")}");
                    refused = true;
                }

                planner.Forget();
            }
            else
            {
                await error.WriteLineAsync($"{setup.Name} is {setup.Reason} ({setup.Size}, free). {(setup.InstallAsync is null ? $"Get it from {setup.Website}" : "Add --setup to set it up")}.");
                refused = true;
            }
        }

        var rows = collected.Files.ToDictionary(f => f, f => new FileRow(f), ReferenceEqualityComparer.Instance as IEqualityComparer<SourceFile>);
        foreach (var file in collected.Files)
        {
            var joins = typed.Merge && planner.CanJoin([file.Format], typed.To[0], options);
            rows[file].Plan(
                joins ? new Decision(Missing(file) is null ? Verdict.Ready : Verdict.NeedsSetup, typed.To[0], Setup: Missing(file), Reason: "Waits for a program.")
                : typed.Merge ? new Decision(Verdict.Impossible, Reason: $"{file.Format.Label} files can't be joined into a PDF.")
                : planner.Decide(file.Format, TargetFor(file.Format), options),
                joins);
        }

        // A single file has nothing to be joined with, but still becomes a PDF.
        var plan = planner.Plan(Groups(), options);
        var total = plan.Sum(chain => chain.Sum(r => r.Files.Count));
        var finished = 0;
        var gate = new Lock();
        await planner.RunAsync(plan, new OutputPlace(typed.Out), report =>
        {
            if (!ReportPump.IsFinal(report.Stage))
            {
                return;
            }

            lock (gate)
            {
                rows[report.File].Apply(report);
                finished++;
                if (!typed.Json && (!typed.Quiet || report.Stage == JobStage.Failed))
                {
                    (report.Stage == JobStage.Failed ? error : output).WriteLine($"[{finished}/{total}] {Line(report)}");
                }
            }
        }, ct);

        var all = collected.Files.Select(f => rows[f]).ToList();
        var skipped = all.Where(r => r.Stage == JobStage.Waiting).ToList();
        if (!typed.Json)
        {
            foreach (var group in skipped.GroupBy(r => r.Decision.Reason))
            {
                await error.WriteLineAsync($"{Texts.Files(group.Count())} left out: {group.Key}");
            }
        }

        var done = all.Where(r => r.Stage == JobStage.Done).ToList();
        var (before, after) = (done.Sum(r => r.File.Bytes), done.DistinctBy(r => r.Output).Sum(r => r.After));
        int Count(JobStage stage) => all.Count(r => r.Stage == stage);
        if (typed.Json)
        {
            await output.WriteLineAsync(JsonSerializer.Serialize(
                new CliReport(
                    [.. all.Select(r => new CliFile(r.File.Path, r.Stage == JobStage.Waiting ? "skipped" : JsonNamingPolicy.CamelCase.ConvertName(r.Stage.ToString()), r.Output, r.File.Bytes, r.Stage == JobStage.Done ? r.After : null, r.Stage == JobStage.Waiting ? r.Decision.Reason : r.Message))],
                    done.Count, Count(JobStage.AlreadySmall), skipped.Count, Count(JobStage.Failed), Count(JobStage.Stopped), before, after),
                CliJsonContext.Default.CliReport));
        }
        else if (!typed.Quiet)
        {
            var (failed, stopped) = (Count(JobStage.Failed), Count(JobStage.Stopped));
            await output.WriteLineAsync($"{Texts.Files(done.Count)} done{(failed > 0 ? $", {Texts.Number(failed)} failed" : "")}{(stopped > 0 ? $", {Texts.Number(stopped)} stopped" : "")}. {(Texts.Change(before, after) is { } change ? $"{Texts.Size(before)} became {Texts.Size(after)}, {change}." : "")}".TrimEnd());
        }

        return ct.IsCancellationRequested ? StoppedByUser
            : refused ? SetupNeeded
            : Count(JobStage.Failed) > 0 || (total == 0 && skipped.Any(r => r.Decision.Verdict != Verdict.Already)) ? SomeFailed : Ok;
    }

    private static string Line(JobReport r) => r.Stage switch
    {
        JobStage.Done => $"{Path.GetFileName(r.File.Path)} -> {r.Output} ({Texts.Size(r.File.Bytes)} -> {Texts.Size(r.Bytes)}){(r.Message is null ? "" : $" {r.Message}")}",
        JobStage.AlreadySmall => $"{Path.GetFileName(r.File.Path)}: already small, nothing saved",
        JobStage.Stopped => $"{Path.GetFileName(r.File.Path)}: stopped",
        _ => $"{Path.GetFileName(r.File.Path)}: failed. {r.Message}",
    };

    private static async Task<int> FormatsAsync(IReadOnlyList<string> args, Func<bool, ConversionEngine> createEngine, TextWriter output, TextWriter error)
    {
        var (json, demo) = (args.Contains("--json"), args.Contains("--demo"));
        var names = args.Where(a => a is not ("--json" or "--demo")).ToList();
        var chosen = names.Count == 1 ? FileFormats.Find(names[0]) : null;
        if (names.Count > 1 || (names.Count == 1 && chosen is null))
        {
            await error.WriteLineAsync(names.Count == 1 ? $"\"{names[0]}\" is not a format this app knows." : "Name one format, or none.");
            return WrongUsage;
        }

        var planner = new BatchPlanner(createEngine(demo));
        var rows = (chosen is null ? FileFormats.All : [chosen]).Select(f => new CliFormat(
            f.Id, f.Name, FileKinds.Title(f.Group), [f.Id, .. f.Aliases], f.CanWrite,
            [.. planner.TargetsFor([f], new BatchOptions(Job.Convert)).Select(t => t.Id)])).ToList();
        if (json)
        {
            await output.WriteLineAsync(JsonSerializer.Serialize(rows, CliJsonContext.Default.IReadOnlyListCliFormat));
            return Ok;
        }

        foreach (var group in rows.GroupBy(r => r.Group))
        {
            await output.WriteLineAsync(group.Key);
            foreach (var f in group)
            {
                await output.WriteLineAsync($"  {f.Id,-5} {f.Name,-30} {(f.To.Count == 0 ? "can't be converted yet" : $"to {string.Join(", ", f.To)}")}");
            }
        }

        return Ok;
    }

    /// <summary>A windowed program starts without a console; this borrows the terminal it was started from.</summary>
    public static void AttachConsole()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // Also when the output goes to a file: without a console Ctrl+C would never arrive.
        int[] names = [-10, -11, -12];
        var given = names.Select(GetStdHandle).ToArray();
        if (AttachConsole(-1))
        {
            for (var i = 0; i < names.Length; i++)
            {
                if (given[i] is not (0 or -1))
                {
                    SetStdHandle(names[i], given[i]);
                }
            }
        }
    }

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint GetStdHandle(int handle);

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetStdHandle(int handle, nint value);

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachConsole(int processId);
}
