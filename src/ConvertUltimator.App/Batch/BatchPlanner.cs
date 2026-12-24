using ConvertUltimator.Core;
using ConvertUltimator.Core.Engine;
using ConvertUltimator.Core.Formats;

namespace ConvertUltimator.App.Batch;

public enum Job
{
    Convert,
    Compress,
    Resize,
}

/// <summary>What the user chose for the whole batch.</summary>
public sealed record BatchOptions(
    Job Job,
    int? Quality = null,
    long? TargetBytes = null,
    ResizeMode Resize = ResizeMode.None,
    int Width = 0,
    int Height = 0,
    bool RemoveMetadata = false)
{
    public ConvertOptions ForEngine(bool join = false) => new(Job == Job.Compress, Quality, TargetBytes, Resize, Width, Height, RemoveMetadata, join);

    /// <summary>True when even a file that already has the right format would come out different.</summary>
    public bool ChangesContent => Job != Job.Convert || TargetBytes is not null || Resize != ResizeMode.None || RemoveMetadata;
}

public enum Verdict
{
    Ready,

    /// <summary>A free program has to be set up first.</summary>
    NeedsSetup,

    /// <summary>It already is what was asked for.</summary>
    Already,
    Impossible,
}

/// <param name="To">The format it gets. Null when nothing will happen.</param>
/// <param name="Reason">Why nothing will happen, in words for the user.</param>
public sealed record Decision(Verdict Verdict, FileFormat? To = null, IConverter? Converter = null, EngineSetup? Setup = null, string? Reason = null);

/// <summary>Files that share one target format.</summary>
/// <param name="To">Null keeps each file's own format.</param>
/// <param name="Join">One file with everything in it, in list order.</param>
public sealed record PlannedGroup(IReadOnlyList<SourceFile> Files, FileFormat? To, bool Join = false);

/// <summary>One call to the engine.</summary>
public sealed record Run(IReadOnlyList<SourceFile> Files, FileFormat To, ConvertOptions Options);

/// <summary>
/// Decides what happens to each file and in which order, for the window and the terminal alike.
/// Answers are remembered per format, so ten thousand files cost as much as ten.
/// </summary>
public sealed class BatchPlanner(ConversionEngine engine)
{
    // For Compress and Resize: what a format that can only be read turns into.
    private static readonly Dictionary<FormatGroup, string[]> WritableInstead = new()
    {
        [FormatGroup.Image] = ["jpg", "png"],
        [FormatGroup.Audio] = ["m4a", "mp3"],
    };

    private readonly Dictionary<(FileFormat, FileFormat?, BatchOptions), Decision> _decisions = [];
    private readonly Dictionary<(string, BatchOptions), IReadOnlyList<FileFormat>> _targets = [];

    /// <summary>Call when a converter may have become ready.</summary>
    public void Forget()
    {
        _decisions.Clear();
        _targets.Clear();
    }

    public Decision Decide(FileFormat from, FileFormat? to, BatchOptions options)
    {
        var key = (from, to, options);
        if (!_decisions.TryGetValue(key, out var decision))
        {
            decision = _decisions[key] = Work(from, to, options);
        }

        return decision;
    }

    private Decision Work(FileFormat from, FileFormat? to, BatchOptions options)
    {
        if (options.Job == Job.Resize && from.Group != FormatGroup.Image)
        {
            return new Decision(Verdict.Impossible, Reason: "Only images are resized.");
        }

        if (to is null)
        {
            if (options.Job == Job.Convert)
            {
                return new Decision(Verdict.Impossible, Reason: "Choose a format first.");
            }

            to = from.CanWrite ? from : WritableInstead.GetValueOrDefault(from.Group, [])
                .Select(FileFormats.Get)
                .FirstOrDefault(f => engine.Pick(from, f, options.ForEngine()) is not null);
            if (to is null)
            {
                return new Decision(Verdict.Impossible, Reason: $"{from.Label} files can only be read. Choose another format for them.");
            }
        }

        if (from == to && !options.ChangesContent)
        {
            return new Decision(Verdict.Already, Reason: $"Already {to.Label}, so it is left as it is.");
        }

        if (engine.Pick(from, to, options.ForEngine()) is not { } converter)
        {
            return new Decision(Verdict.Impossible, Reason: from != to ? $"{from.Label} can't be turned into {to.Label}."
                : options.Job == Job.Compress ? $"{from.Label} files can't be made smaller." : $"{from.Label} can't be saved again with these options.");
        }

        return converter.NeedsSetup is { } setup
            ? new Decision(Verdict.NeedsSetup, to, converter, setup, $"Waits for {setup.Name}.")
            : new Decision(Verdict.Ready, to, converter);
    }

    /// <summary>
    /// The formats that every one of these files either can become or already has. At least one of them must change,
    /// except for files that can be joined.
    /// </summary>
    public IReadOnlyList<FileFormat> TargetsFor(IReadOnlyCollection<FileFormat> from, BatchOptions options)
    {
        if (from.Count == 0)
        {
            return [];
        }

        // The exact quality never decides what is possible, and a slider asks for a hundred of them.
        options = options with { Quality = null };
        var key = (string.Join(' ', from.Select(f => f.Id).Distinct().Order(StringComparer.Ordinal)), options);
        if (_targets.TryGetValue(key, out var known))
        {
            return known;
        }

        var forEngine = options.ForEngine();
        return _targets[key] = [.. FileFormats.All.Where(to => to.CanWrite && (options.ChangesContent
            ? from.All(f => engine.Pick(f, to, forEngine) is not null)
            : from.All(f => f == to || engine.Pick(f, to, forEngine) is not null) && (from.Any(f => f != to) || CanJoin(from, to, options))))];
    }

    /// <summary>True when one converter can put files of all these formats into one file.</summary>
    public bool CanJoin(IReadOnlyCollection<FileFormat> from, FileFormat? to, BatchOptions options) =>
        to?.Id == "pdf" && options.Job == Job.Convert && from.Count > 0
        && from.All(f => f.Group == FormatGroup.Image || f == to)
        && from.Select(f => engine.Pick(f, to, options.ForEngine(join: true))).Distinct().ToList() is [{ }];

    /// <summary>What has to be set up before a joined file can be made.</summary>
    public EngineSetup? JoinNeeds(IReadOnlyCollection<FileFormat> from, FileFormat to, BatchOptions options) =>
        engine.Pick(from.First(), to, options.ForEngine(join: true))?.NeedsSetup;

    /// <summary>
    /// One group per kind. When the files of a kind have no format in common, it is split until each part has one:
    /// a Word file and a spreadsheet can both become PDF, but maybe nothing else fits an e-book as well.
    /// </summary>
    public IReadOnlyList<IReadOnlyList<FileFormat>> Split(IReadOnlyCollection<FileFormat> formats, BatchOptions options)
    {
        var result = new List<IReadOnlyList<FileFormat>>();
        foreach (var kind in formats.Distinct().GroupBy(FileKinds.Of).OrderBy(g => g.Key))
        {
            var all = kind.ToList();
            if (options.Job != Job.Convert || Fits(all))
            {
                result.Add(all);
                continue;
            }

            foreach (var group in all.GroupBy(f => f.Group).Select(g => g.ToList()))
            {
                if (Fits(group))
                {
                    result.Add(group);
                }
                else
                {
                    result.AddRange(group.Select(f => (IReadOnlyList<FileFormat>)[f]));
                }
            }
        }

        return result;

        bool Fits(IReadOnlyCollection<FileFormat> some) => some.Count == 1 || TargetsFor(some, options).Count > 0;
    }

    /// <summary>
    /// The engine calls to make. Lists run side by side; the calls inside one list run one after another, because
    /// they share a converter and would otherwise each start as many files as it allows.
    /// </summary>
    public IReadOnlyList<IReadOnlyList<Run>> Plan(IEnumerable<PlannedGroup> groups, BatchOptions options)
    {
        var chains = new Dictionary<IConverter, List<Run>>();
        void Add(IConverter converter, Run run)
        {
            if (!chains.TryGetValue(converter, out var chain))
            {
                chains[converter] = chain = [];
            }

            chain.Add(run);
        }

        foreach (var group in groups)
        {
            if (group is { Join: true, To: { } one, Files.Count: > 1 })
            {
                var join = options.ForEngine(join: true);
                if (engine.Pick(group.Files[0].Format, one, join) is { NeedsSetup: null } converter)
                {
                    Add(converter, new Run(group.Files, one, join));
                }

                continue;
            }

            foreach (var part in group.Files
                .Select(f => (File: f, Decision: Decide(f.Format, group.To, options)))
                .Where(x => x.Decision.Verdict == Verdict.Ready)
                .GroupBy(x => (x.Decision.Converter, x.Decision.To)))
            {
                Add(part.Key.Converter!, new Run([.. part.Select(x => x.File)], part.Key.To!, options.ForEngine()));
            }
        }

        return [.. chains.Values];
    }

    public Task RunAsync(IReadOnlyList<IReadOnlyList<Run>> plan, OutputPlace place, Action<JobReport> report, CancellationToken ct) =>
        Task.WhenAll(plan.Select(chain => Task.Run(
            async () =>
            {
                // Calls after a stop still run: they only report their files as stopped.
                foreach (var run in chain)
                {
                    await engine.RunAsync(run.Files, run.To, run.Options, place, report, ct).ConfigureAwait(false);
                }
            },
            CancellationToken.None)));
}
