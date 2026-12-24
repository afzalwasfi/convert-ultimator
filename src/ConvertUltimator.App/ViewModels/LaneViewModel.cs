using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ConvertUltimator.App.Batch;
using ConvertUltimator.App.Controls;
using ConvertUltimator.Core;
using ConvertUltimator.Core.Engine;
using ConvertUltimator.Core.Formats;

namespace ConvertUltimator.App.ViewModels;

/// <summary>Files of one kind that become one format: a header that is always in sight, and the list under it.</summary>
public sealed partial class LaneViewModel : ObservableObject
{
    private readonly MainViewModel _owner;
    private readonly Dictionary<FileFormat, Decision> _decisions = [];

    /// <summary>What the user picked, for each job on its own.</summary>
    internal Dictionary<Job, FileFormat?> Choices { get; } = [];

    internal LaneViewModel(MainViewModel owner, FileKind kind)
    {
        _owner = owner;
        Kind = kind;
        Picker = new FormatPicker(this);
    }

    public FileKind Kind { get; }

    public FormatPicker Picker { get; }

    /// <summary>Every file of the lane.</summary>
    public IReadOnlyList<FileRow> All { get; private set; } = [];

    /// <summary>What the list shows: everything, or only what failed.</summary>
    public BulkList<FileRow> Rows { get; } = [];

    public IReadOnlyList<FileFormat> Formats { get; private set; } = [];

    public IReadOnlyList<FileFormat> Targets { get; private set; } = [];

    /// <summary>Null keeps each file's own format.</summary>
    public FileFormat? Target { get; private set; }

    public bool CanKeep { get; private set; }

    public bool Joins { get; private set; }

    [ObservableProperty]
    public partial string Title { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial string Summary { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial string FormatsText { get; private set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TargetAccessibleName))]
    public partial string TargetText { get; private set; } = string.Empty;

    /// <summary>Not part of this job, such as a video while resizing images.</summary>
    [ObservableProperty]
    public partial bool IsIdle { get; private set; }

    [ObservableProperty]
    public partial string IdleText { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial bool CanPick { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToggleName))]
    public partial bool IsExpanded { get; set; }

    [ObservableProperty]
    public partial bool HasFailures { get; private set; }

    public string TargetAccessibleName => $"Format for {Title.ToLowerInvariant()}: {TargetText}";

    public string ToggleName => $"{Title}, {Summary}";

    public long Bytes { get; private set; }

    public int Pending { get; private set; }

    public LaneTotals Totals { get; private set; }

    /// <summary>What has to be set up for some of these files.</summary>
    public EngineSetup? Setup { get; private set; }

    public int WaitingForSetup { get; private set; }

    /// <summary>The formats are the same, so the choice of target can stay.</summary>
    internal bool Covers(IReadOnlyList<FileFormat> formats) => Formats.Any(formats.Contains);

    internal void SetFiles(string title, IReadOnlyList<FileFormat> formats, IReadOnlyList<FileRow> rows)
    {
        Title = title;
        Formats = formats;
        All = rows;
        Bytes = rows.Sum(r => r.File.Bytes);
        FormatsText = string.Join(", ", formats.OrderBy(f => f.Label, StringComparer.Ordinal).Select(f => f.Label));
    }

    /// <summary>Works out the possible formats and what happens to every file.</summary>
    internal void Plan(BatchPlanner planner, BatchOptions options, FileFormat? wanted, bool join)
    {
        CanKeep = options.Job != Job.Convert;
        IsIdle = options.Job == Job.Resize && Kind != FileKind.Images;
        Targets = IsIdle ? [] : planner.TargetsFor(Formats, options);
        Target = wanted is not null && Targets.Contains(wanted) ? wanted : CanKeep ? null : Default(Targets);
        Joins = join && All.Count > 1 && planner.CanJoin(Formats, Target, options);
        IdleText = IsIdle ? "Not resized" : Targets.Count == 0 && !CanKeep ? "No format fits" : string.Empty;
        TargetText = Target?.Label ?? (CanKeep ? "Keep format" : "Choose");
        CanPick = Targets.Count > 0;

        _decisions.Clear();
        var joinSetup = Joins ? planner.JoinNeeds(Formats, Target!, options) : null;
        foreach (var format in Formats)
        {
            _decisions[format] = !Joins ? planner.Decide(format, Target, options)
                : joinSetup is null ? new Decision(Verdict.Ready, Target)
                : new Decision(Verdict.NeedsSetup, Target, Setup: joinSetup, Reason: $"Waits for {joinSetup.Name}.");
        }

        Setup = _decisions.Values.Select(d => d.Setup).FirstOrDefault(s => s is not null);
        foreach (var row in All)
        {
            row.Plan(_decisions[row.File.Format], Joins);
        }

        Refresh(running: false);
    }

    /// <summary>JPG, MP4, MP3 and PDF open everywhere; when that is what the files already are, the next best.</summary>
    private FileFormat? Default(IReadOnlyList<FileFormat> targets)
    {
        string[] order = Kind switch
        {
            FileKind.Images => ["jpg", "webp", "png"],
            FileKind.Video => ["mp4", "webm", "mkv"],
            FileKind.Audio => ["mp3", "m4a", "flac"],
            _ => ["pdf", "docx", "xlsx", "txt"],
        };
        return order.Select(id => targets.FirstOrDefault(t => t.Id == id)).FirstOrDefault(t => t is not null && Formats.Any(f => f != t))
            ?? targets.FirstOrDefault();
    }

    internal void Refresh(bool running)
    {
        var totals = default(LaneTotals);
        var outputs = Joins ? new HashSet<string>(StringComparer.Ordinal) : null;
        foreach (var row in All)
        {
            if (running && !row.IsInRun)
            {
                continue;
            }

            totals.Add(row, countOutput: outputs is null || row.Output is null || outputs.Add(row.Output));
        }

        Totals = totals;
        Pending = totals.Pending;
        WaitingForSetup = totals.Setup;
        HasFailures = totals.Failed > 0;
        Summary = running && totals.InRun > 0 ? $"{Texts.Number(totals.Finished)} of {Texts.Number(totals.InRun)}"
            : totals.Done + totals.Failed + totals.AlreadySmall > 0 ? Join(
                totals.Done > 0 ? $"{Texts.Number(totals.Done)} done" : null,
                totals.AlreadySmall > 0 ? $"{Texts.Number(totals.AlreadySmall)} already small" : null,
                totals.Failed > 0 ? $"{Texts.Number(totals.Failed)} failed" : null,
                totals.Pending > 0 ? $"{Texts.Number(totals.Pending)} waiting" : null)
            : $"{Texts.Files(All.Count)}, {Texts.Size(Bytes)}";
        OnPropertyChanged(nameof(ToggleName));
    }

    internal void Show(bool onlyFailed) => Rows.ReplaceAll(onlyFailed ? [.. All.Where(r => r.IsFailed)] : All);

    internal void ChooseTarget(FileFormat? format)
    {
        if (format != Target)
        {
            _owner.SetTarget(this, format);
        }
    }

    [RelayCommand]
    private void OpenPicker() => Picker.IsOpen = CanPick && !Picker.IsOpen;

    [RelayCommand]
    private void Toggle() => _owner.Expand(this);

    [RelayCommand]
    private void RemoveAll() => _owner.Remove(All);

    private static string Join(params string?[] parts) => string.Join(", ", parts.Where(p => p is not null));
}

/// <summary>Counts over the files of a lane, and of the whole batch.</summary>
public struct LaneTotals
{
    public int Pending;
    public int Setup;
    public int InRun;
    public int Finished;
    public int Done;
    public int Failed;
    public int Stopped;
    public int AlreadySmall;
    public long Before;
    public long After;
    public double Work;
    public double DoneWork;

    /// <summary>A tiny file still takes a moment, so bytes alone would let a thousand icons look like nothing.</summary>
    public static double WorkOf(FileRow row) => row.File.Bytes + 200_000;

    public void Add(FileRow row, bool countOutput)
    {
        Pending += row.IsPending ? 1 : 0;
        Setup += row.Decision.Verdict == Verdict.NeedsSetup && row.Stage == JobStage.Waiting ? 1 : 0;
        if (row.Decision.Verdict != Verdict.Ready)
        {
            return;
        }

        var work = WorkOf(row);
        InRun++;
        Work += work;
        DoneWork += work * row.Progress;
        switch (row.Stage)
        {
            case JobStage.Done:
                Done++;
                Before += row.File.Bytes;
                After += countOutput ? row.After : 0;
                break;
            case JobStage.Failed:
                Failed++;
                break;
            case JobStage.Stopped:
                Stopped++;
                break;
            case JobStage.AlreadySmall:
                AlreadySmall++;
                break;
            default:
                return;
        }

        Finished++;
    }

    public void Add(LaneTotals other)
    {
        Pending += other.Pending;
        Setup += other.Setup;
        InRun += other.InRun;
        Finished += other.Finished;
        Done += other.Done;
        Failed += other.Failed;
        Stopped += other.Stopped;
        AlreadySmall += other.AlreadySmall;
        Before += other.Before;
        After += other.After;
        Work += other.Work;
        DoneWork += other.DoneWork;
    }
}
