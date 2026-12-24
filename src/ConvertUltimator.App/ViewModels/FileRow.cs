using CommunityToolkit.Mvvm.ComponentModel;
using ConvertUltimator.App.Batch;
using ConvertUltimator.App.Controls;
using ConvertUltimator.Core.Engine;

namespace ConvertUltimator.App.ViewModels;

/// <summary>One file. Texts are made when a visible row asks for them, so rows out of sight cost almost nothing.</summary>
public sealed class FileRow(SourceFile file) : ObservableObject
{
    private JobReport _report = new(file, JobStage.Waiting);

    public SourceFile File => file;

    public string Name { get; } = Path.GetFileName(file.Path);

    /// <summary>Set by its lane.</summary>
    public Decision Decision { get; private set; } = new(Verdict.Impossible);

    public bool IsJoined { get; private set; }

    /// <summary>Part of the run that is going on.</summary>
    public bool IsInRun { get; set; }

    public JobStage Stage => _report.Stage;

    public double Progress => ReportPump.IsFinal(Stage) ? 1 : _report.Progress;

    public string? Output => _report.Output;

    public long After => _report.Bytes;

    public string? Message => _report.Message;

    /// <summary>Would be worked on when the button is pressed.</summary>
    public bool IsPending => Decision.Verdict == Verdict.Ready && Stage is JobStage.Waiting or JobStage.Stopped;

    public bool IsRunning => Stage == JobStage.Running;

    public bool IsFailed => Stage == JobStage.Failed;

    public double Percent => Math.Round(Progress * 100);

    public StatusTone Tone => Stage switch
    {
        JobStage.Done => StatusTone.Done,
        JobStage.Failed => StatusTone.Failed,
        JobStage.AlreadySmall or JobStage.Stopped => StatusTone.Skipped,
        JobStage.Waiting when Decision.Verdict is Verdict.Already or Verdict.Impossible => StatusTone.Skipped,
        JobStage.Waiting when Decision.Verdict == Verdict.NeedsSetup => StatusTone.Setup,
        _ => StatusTone.None,
    };

    /// <summary>Under the name: what went wrong, what the user should know, or else where the file is.</summary>
    public string Caption => Stage switch
    {
        JobStage.Failed or JobStage.AlreadySmall or JobStage.Done when Message is not null => Message,
        JobStage.Stopped => "Stopped",
        JobStage.Waiting when Decision.Verdict != Verdict.Ready => Decision.Reason ?? string.Empty,
        _ => Place,
    };

    /// <summary>The folder: below the one that was added, or just its name.</summary>
    private string Place
    {
        get
        {
            var folder = Path.GetDirectoryName(file.Path) ?? string.Empty;
            if (file.Root is not { } root)
            {
                return Path.GetFileName(folder) is { Length: > 0 } name ? name : folder;
            }

            var top = Path.GetFileName(Path.TrimEndingDirectorySeparator(root));
            var below = Path.GetRelativePath(root, folder);
            return below == "." ? top : Path.Combine(top, below);
        }
    }

    /// <summary>Right side, first line.</summary>
    public string Headline => Stage switch
    {
        JobStage.Running => $"{Percent:0} %",
        JobStage.Done when IsJoined => "Joined",
        JobStage.Done => Texts.Size(After),
        JobStage.AlreadySmall => Texts.Size(file.Bytes),
        _ when Decision.To is { } to && to != file.Format && Decision.Verdict != Verdict.Already => $"{file.Format.Label} to {to.Label}",
        _ => file.Format.Label,
    };

    /// <summary>Right side, second line.</summary>
    public string Detail => Stage switch
    {
        JobStage.Done when IsJoined => string.Empty,
        JobStage.Done => Texts.Change(file.Bytes, After) ?? string.Empty,
        JobStage.AlreadySmall => "Already small",
        _ => Texts.Size(file.Bytes),
    };

    public bool IsSaving => Stage == JobStage.Done && !IsJoined && After < file.Bytes;

    public string AccessibleName => $"{Name}, {Headline}, {Detail}, {(IsRunning ? "running" : Tone == StatusTone.None ? "waiting" : Tone == StatusTone.Done ? "done" : Caption)}";

    public void Plan(Decision decision, bool joined)
    {
        if (Decision == decision && IsJoined == joined)
        {
            return;
        }

        Decision = decision;
        IsJoined = joined;
        ChangeAll();
    }

    public void Apply(JobReport report)
    {
        _report = report;
        ChangeAll();
    }

    /// <summary>Forgets the last result.</summary>
    public void Reset()
    {
        if (Stage != JobStage.Waiting)
        {
            Apply(new JobReport(file, JobStage.Waiting));
        }
    }

    // An empty name means every property; only rows on screen are listening.
    private void ChangeAll() => OnPropertyChanged(string.Empty);
}
