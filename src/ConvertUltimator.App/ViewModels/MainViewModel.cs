using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ConvertUltimator.App.Batch;
using ConvertUltimator.App.Cli;
using ConvertUltimator.App.Controls;
using ConvertUltimator.App.Services;
using ConvertUltimator.App.Settings;
using ConvertUltimator.Core;
using ConvertUltimator.Core.Engine;
using ConvertUltimator.Core.Formats;

namespace ConvertUltimator.App.ViewModels;

public enum AppPhase
{
    Empty,
    Ready,
    Running,
    Done,
}

/// <summary>The whole window: files in, one button, results out.</summary>
public sealed partial class MainViewModel : ObservableObject
{
    private readonly ConversionEngine _engine;
    private readonly BatchPlanner _planner;
    private readonly IAppLog _log;
    private readonly SettingsStore _store;
    private readonly TimeProvider _time;
    private readonly Func<Action, IDisposable>? _every;
    private readonly ReportPump _pump = new();
    private readonly List<FileRow> _rows = [];
    private readonly HashSet<string> _known = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private Dictionary<SourceFile, FileRow> _byFile = new(ReferenceEqualityComparer.Instance);
    private List<(double Work, FileRow[] Rows)> _chains = [];
    private AppSettings _settings;
    private readonly SemaphoreSlim _scanTurn = new(1, 1);
    private CancellationTokenSource? _scan;
    private CancellationTokenSource? _stop;
    private long _startedAt;
    private double? _secondsLeft;

    /// <param name="every">Calls back about ten times a second on the window's thread until disposed. Null in tests, which call <see cref="Tick"/>.</param>
    public MainViewModel(ConversionEngine engine, IAppLog log, SettingsStore store, bool isDemo = false, Func<Action, IDisposable>? every = null, TimeProvider? time = null)
    {
        _engine = engine;
        _planner = new BatchPlanner(engine);
        _log = log;
        _store = store;
        _every = every;
        _time = time ?? TimeProvider.System;
        IsDemo = isDemo;
        _settings = store.Load();
        Theme = _settings.Theme;
        ReduceMotion = _settings.ReduceMotion ?? SystemActions.OsPrefersReducedMotion();
        TextSize = _settings.TextSize;
        Options = new OptionsViewModel
        {
            Job = _settings.Job,
            RemoveDetails = _settings.RemoveDetails,
            OutputFolder = _settings.OutputFolder,
            UseFolder = _settings.UseOutputFolder && _settings.OutputFolder is not null,
        };
        Options.Changed += () =>
        {
            Remember();
            ResetResults(_rows);
            Rebuild();
        };
        Options.PlaceChanged += () =>
        {
            Remember();
            UpdateTexts();
        };
        Options.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(OptionsViewModel.Job))
            {
                OnPropertyChanged(nameof(EmptyTitle));
            }
        };
        UpdateTexts();
    }

    public bool IsDemo { get; }

    public OptionsViewModel Options { get; }

    public ObservableCollection<LaneViewModel> Lanes { get; } = [];

    public ObservableCollection<SetupOffer> Offers { get; } = [];

    public IReadOnlyList<FileRow> Rows => _rows;

    public LaneTotals Totals { get; private set; }

    /// <summary>Set by the window: opens a web page or a folder, shows a file.</summary>
    public Action<string> OpenUrl { get; set; } = _ => { };

    public Action<string> OpenPath { get; set; } = _ => { };

    public Action<string> ShowFile { get; set; } = _ => { };

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFiles), nameof(IsEmpty), nameof(IsRunning), nameof(IsEditable), nameof(IsDone), nameof(ShowOptions), nameof(ShowLanes), nameof(ShowOptionsToggle))]
    [NotifyCanExecuteChangedFor(nameof(PrimaryCommand), nameof(ClearCommand), nameof(RetryCommand))]
    public partial AppPhase Phase { get; private set; }

    public bool HasFiles => Phase != AppPhase.Empty;

    public bool IsEmpty => !HasFiles;

    public bool IsRunning => Phase == AppPhase.Running;

    public bool IsEditable => !IsRunning;

    public bool IsDone => Phase == AppPhase.Done;

    /// <summary>Too narrow for the options beside the files: one or the other is shown.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWide), nameof(ShowOptions), nameof(ShowLanes), nameof(ShowOptionsToggle))]
    public partial bool IsNarrow { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowOptions), nameof(ShowLanes), nameof(OptionsToggleText))]
    public partial bool IsOptionsOpen { get; set; }

    public bool IsWide => !IsNarrow;

    public bool ShowOptions => HasFiles && (IsWide || IsOptionsOpen);

    public bool ShowLanes => HasFiles && (IsWide || !IsOptionsOpen);

    public bool ShowOptionsToggle => HasFiles && IsNarrow;

    public string OptionsToggleText => IsOptionsOpen ? "Files" : "Options";

    [RelayCommand]
    private void ToggleOptions() => IsOptionsOpen = !IsOptionsOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsScanning))]
    public partial string? ScanText { get; internal set; }

    public bool IsScanning => ScanText is not null;

    /// <summary>Something about the last drop the user should know, such as files that were left out.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNote))]
    public partial string? Note { get; private set; }

    public bool HasNote => Note is not null;

    [ObservableProperty]
    public partial string StatusText { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial string DetailText { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial string PrimaryText { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial string? SecondaryText { get; private set; }

    [ObservableProperty]
    public partial string? RetryText { get; private set; }

    [ObservableProperty]
    public partial string? ShowFailedText { get; private set; }

    [ObservableProperty]
    public partial bool ShowOnlyFailed { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<TapeSegment> Tape { get; private set; } = [];

    [ObservableProperty]
    public partial string TapeName { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial string WindowTitle { get; private set; } = "Convert Ultimator";

    [ObservableProperty]
    public partial bool IsStopping { get; private set; }

    public string EmptyTitle => Options.Job switch
    {
        Job.Compress => "Drop files to make smaller",
        Job.Resize => "Drop images to resize",
        _ => "Drop files or folders to convert",
    };

    /// <summary>What can be read, for the empty window: the kinds and their formats.</summary>
    public IReadOnlyList<KindInfo> Kinds { get; } = [.. FileKinds.All.Select(k =>
    {
        var formats = FileFormats.All.Where(f => FileKinds.Of(f) == k).OrderBy(f => f.Popular ? 0 : 1).Select(f => f.Label).ToList();
        return new KindInfo(k, k.ToString(), string.Join("  ", formats.Take(k == FileKind.Documents ? 9 : 8)), $"and {formats.Count - (k == FileKind.Documents ? 9 : 8)} more", string.Join(", ", formats));
    })];

    // ---- Files ----

    public async Task AddAsync(IReadOnlyList<string> paths)
    {
        if (IsRunning || paths.Count == 0)
        {
            return;
        }

        // A second drop while the first is still being read waits its turn.
        await _scanTurn.WaitAsync();
        using var stop = _scan = new CancellationTokenSource();
        ScanText = paths.Count == 1 && Path.GetFileName(Path.TrimEndingDirectorySeparator(paths[0])) is { Length: > 0 } name ? $"Looking through {name}" : "Looking through your files";
        Note = null;
        try
        {
            var found = await Task.Run(() =>
            {
                var collected = FileCollector.Collect(paths, ct: stop.Token);
                return (Files: collected.Files.Select(f => new FileRow(f)).ToList(), collected.Unknown);
            });
            if (!IsRunning)
            {
                AddRows(found.Files, found.Unknown);
            }
        }
        catch (OperationCanceledException)
        {
            // Nothing is added then.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            _log.Error("Adding files", ex);
            Note = "These files could not be read.";
        }
        finally
        {
            ScanText = null;
            _scan = null;
            _scanTurn.Release();
            UpdateTexts();
        }
    }

    partial void OnScanTextChanged(string? value)
    {
        PrimaryCommand.NotifyCanExecuteChanged();
        RetryCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void CancelScan() => _scan?.Cancel();

    private void AddRows(IReadOnlyList<FileRow> found, int unknown)
    {
        var fresh = found.Where(r => _known.Add(r.File.Path)).ToList();
        _rows.AddRange(fresh);
        foreach (var row in fresh)
        {
            _byFile[row.File] = row;
        }

        _log.Info($"Added {fresh.Count} files, {unknown} unknown");
        Note = (fresh.Count, unknown) switch
        {
            (0, 0) when found.Count > 0 => "These files are already in the list.",
            (0, 0) => "There are no files in there.",
            (_, 0) => null,
            (0, _) => $"{(unknown == 1 ? "That file has a format" : "Those files have formats")} the app doesn't know.",
            (_, 1) => "1 file was left out because its format isn't known.",
            _ => $"{Texts.Number(unknown)} files were left out because their format isn't known.",
        };
        ShowOnlyFailed = false;
        Rebuild();
    }

    public void Remove(IReadOnlyCollection<FileRow> rows)
    {
        if (IsRunning || rows.Count == 0)
        {
            return;
        }

        var gone = rows.ToHashSet();
        _rows.RemoveAll(gone.Contains);
        foreach (var row in gone)
        {
            _known.Remove(row.File.Path);
            _byFile.Remove(row.File);
        }

        Rebuild();
    }

    [RelayCommand(CanExecute = nameof(IsEditable))]
    private void Clear()
    {
        Note = null;
        ShowOnlyFailed = false;
        Remove([.. _rows]);
    }

    [RelayCommand]
    private void DismissNote() => Note = null;

    // ---- Lanes ----

    /// <summary>Sorts the files into lanes and works out what happens to each.</summary>
    private void Rebuild()
    {
        var options = Options.ToBatch();
        var byFormat = _rows.GroupBy(r => r.File.Format).ToDictionary(g => g.Key, g => g.ToList());
        var groups = _planner.Split(byFormat.Keys, options);
        var old = Lanes.ToList();
        var fresh = new List<LaneViewModel>();
        foreach (var formats in groups)
        {
            var kind = FileKinds.Of(formats[0]);
            var lane = old.FirstOrDefault(l => l.Kind == kind && l.Covers(formats));
            if (lane is null)
            {
                lane = new LaneViewModel(this, kind);
                if (_settings.Targets.TryGetValue(kind, out var id) && FileFormats.Find(id) is { } last)
                {
                    lane.Choices[Job.Convert] = last;
                }
            }

            old.Remove(lane);
            var inLane = formats.ToHashSet();
            var isWhole = byFormat.Keys.All(f => FileKinds.Of(f) != kind || inLane.Contains(f));
            var title = isWhole ? kind.ToString()
                : byFormat.Keys.All(f => f.Group != formats[0].Group || inLane.Contains(f)) ? FileKinds.Title(formats[0].Group)
                : $"{formats[0].Label} files";
            lane.SetFiles(title, formats, formats.Count == 1 ? byFormat[formats[0]] : isWhole && groups.Count == 1 ? [.. _rows] : [.. _rows.Where(r => inLane.Contains(r.File.Format))]);
            lane.Plan(_planner, options, lane.Choices.GetValueOrDefault(options.Job), Options.Join);
            fresh.Add(lane);
        }

        // Only what changed, so an open list keeps its place.
        if (!fresh.SequenceEqual(Lanes))
        {
            Lanes.Clear();
            fresh.ForEach(Lanes.Add);
        }

        if (Lanes.Count > 0 && !Lanes.Any(l => l.IsExpanded))
        {
            Lanes[0].IsExpanded = true;
        }

        Options.CanJoin = Lanes.Any(l => l.All.Count > 1 && _planner.CanJoin(l.Formats, l.Target, options));
        ShowLists();
        UpdateOffers();
        UpdateTotals();
    }

    internal void Expand(LaneViewModel lane)
    {
        var open = !lane.IsExpanded;
        foreach (var other in Lanes)
        {
            other.IsExpanded = open && other == lane;
        }
    }

    internal void SetTarget(LaneViewModel lane, FileFormat? target)
    {
        if (IsRunning)
        {
            return;
        }

        lane.Choices[Options.Job] = target;
        if (Options.Job == Job.Convert && target is not null)
        {
            _settings = _settings with { Targets = new Dictionary<FileKind, string>(_settings.Targets) { [lane.Kind] = target.Id } };
            _store.Save(_settings);
        }

        // Joining PDFs is the only thing "PDF to PDF" can mean.
        if (target?.Id == "pdf" && lane.Formats.All(f => f.Id == "pdf") && Options.IsConvert)
        {
            Options.Join = true;
        }

        ResetResults(lane.All);
        Rebuild();
    }

    private static void ResetResults(IEnumerable<FileRow> rows)
    {
        foreach (var row in rows)
        {
            row.Reset();
        }
    }

    partial void OnShowOnlyFailedChanged(bool value)
    {
        ShowLists();
        if (value && Lanes.FirstOrDefault(l => l.HasFailures) is { } lane && !Lanes.Any(l => l is { IsExpanded: true, HasFailures: true }))
        {
            Expand(lane);
        }

        UpdateTexts();
    }

    private void ShowLists()
    {
        foreach (var lane in Lanes)
        {
            lane.Show(ShowOnlyFailed);
        }
    }

    // ---- Programs to set up ----

    private void UpdateOffers()
    {
        var needed = Lanes.Where(l => l.Setup is not null).GroupBy(l => l.Setup!.Name).ToDictionary(g => g.Key, g => (g.First().Setup, Files: g.Sum(l => l.WaitingForSetup)));
        foreach (var offer in Offers.Where(o => !o.IsInstalling && (!needed.TryGetValue(o.Name, out var n) || n.Files == 0)).ToList())
        {
            Offers.Remove(offer);
        }

        foreach (var (name, (setup, files)) in needed.Where(n => n.Value.Files > 0))
        {
            var offer = Offers.FirstOrDefault(o => o.Name == name);
            if (offer is null)
            {
                Offers.Add(offer = new SetupOffer(setup!, _log, EnginesChanged, u => OpenUrl(u)));
            }

            offer.Files = files;
        }
    }

    /// <summary>Asks the converters again what they can do, for example after a program was installed by hand.</summary>
    public void EnginesChanged()
    {
        if (!IsRunning)
        {
            _planner.Forget();
            Rebuild();
        }
    }

    // ---- Running ----

    [RelayCommand(CanExecute = nameof(CanUsePrimary))]
    private async Task PrimaryAsync()
    {
        if (Totals.Pending > 0)
        {
            await StartAsync();
        }
        else if (ResultFolder() is { } folder)
        {
            OpenPath(folder);
        }
    }

    private bool CanUsePrimary => !IsRunning && !IsScanning && (Totals.Pending > 0 ? Options.Problem is null : ResultFolder() is not null);

    [RelayCommand]
    private void Secondary()
    {
        // With files still waiting the main button starts them, so the results are opened from here.
        if (Totals.Pending > 0 && ResultFolder() is { } folder)
        {
            OpenPath(folder);
        }
        else if (IsEditable)
        {
            Clear();
        }
    }

    public Task StartAsync() => StartAsync(r => r.IsPending);

    private async Task StartAsync(Func<FileRow, bool> wanted)
    {
        if (IsRunning || Options.Problem is not null)
        {
            return;
        }

        var options = Options.ToBatch();
        var groups = Lanes.Select(l => new PlannedGroup([.. l.All.Where(r => l.Joins ? l.Pending > 0 : wanted(r)).Select(r => r.File)], l.Target, l.Joins)).Where(g => g.Files.Count > 0).ToList();
        var plan = _planner.Plan(groups, options);
        if (plan.Count == 0)
        {
            return;
        }

        ShowOnlyFailed = false;
        Note = null;
        foreach (var row in _rows)
        {
            row.IsInRun = false;
        }

        _chains = [.. plan.Select(chain =>
        {
            var rows = chain.SelectMany(r => r.Files).Select(f => _byFile[f]).ToArray();
            foreach (var row in rows)
            {
                row.Reset();
                row.IsInRun = true;
            }

            return (rows.Sum(LaneTotals.WorkOf), rows);
        })];

        using var stop = _stop = new CancellationTokenSource();
        IsStopping = false;
        _secondsLeft = null;
        _startedAt = _time.GetTimestamp();
        _log.Info($"Starting {options.Job}: {_chains.Sum(c => c.Rows.Length)} files");
        Phase = AppPhase.Running;
        UpdateTotals();
        var ticker = _every?.Invoke(Tick);
        try
        {
            await _planner.RunAsync(plan, new OutputPlace(Options.UseFolder ? Options.OutputFolder : null), _pump.Post, stop.Token);
        }
        catch (Exception ex)
        {
            _log.Error("The run ended early", ex);
        }
        finally
        {
            ticker?.Dispose();
            ApplyReports();

            // Whatever has no final report by now never will.
            foreach (var row in _chains.SelectMany(c => c.Rows).Where(r => !ReportPump.IsFinal(r.Stage)))
            {
                row.Apply(new JobReport(row.File, stop.IsCancellationRequested ? JobStage.Stopped : JobStage.Failed, Message: "This file could not be converted. The log has the details."));
            }

            _stop = null;
            IsStopping = false;
            Phase = AppPhase.Done;
            UpdateTotals();
            _log.Info($"Finished in {_time.GetElapsedTime(_startedAt).TotalSeconds:0.0} s: {Totals.Done} done, {Totals.Failed} failed, {Totals.Stopped} stopped");
        }
    }

    [RelayCommand]
    public void Stop()
    {
        if (_stop is { IsCancellationRequested: false } stop)
        {
            IsStopping = true;
            stop.Cancel();
            UpdateTexts();
        }
    }

    private bool CanRetry => IsEditable && !IsScanning;

    [RelayCommand(CanExecute = nameof(CanRetry))]
    public async Task RetryAsync()
    {
        // Only the failed ones: anything else that waits stays as it is.
        var failed = _rows.Where(r => r.IsFailed).ToHashSet();
        if (failed.Count == 0 || !CanRetry)
        {
            return;
        }

        ResetResults(failed);
        UpdateTotals();
        await StartAsync(failed.Contains);
    }

    /// <summary>Brings the reports of the last moment to the rows that have any.</summary>
    public void Tick()
    {
        if (ApplyReports())
        {
            UpdateTotals();
        }
    }

    private bool ApplyReports()
    {
        var reports = _pump.Drain();
        foreach (var report in reports)
        {
            if (_byFile.TryGetValue(report.File, out var row) && !(ReportPump.IsFinal(row.Stage) && !ReportPump.IsFinal(report.Stage)))
            {
                row.Apply(report);
            }
        }

        return reports.Count > 0;
    }

    private void UpdateTotals()
    {
        var totals = default(LaneTotals);
        foreach (var lane in Lanes)
        {
            lane.Refresh(IsRunning);
            totals.Add(lane.Totals);
        }

        Totals = totals;
        if (!IsRunning)
        {
            Phase = _rows.Count == 0 ? AppPhase.Empty : totals.Finished > 0 ? AppPhase.Done : AppPhase.Ready;
        }

        var done = IsDone && totals.Done > 0;
        Tape = [.. Lanes.Select(l => done
            ? new TapeSegment(l.Kind, l.Totals.Before, 1, l.Totals.After)
            : new TapeSegment(l.Kind, l.Totals.Work, IsRunning && l.Totals.Work > 0 ? l.Totals.DoneWork / l.Totals.Work : 0, null)).Where(s => s.Length > 0)];
        UpdateTexts();
    }

    /// <summary>The engines work side by side, so the slowest one decides when everything is done.</summary>
    private double? SecondsLeft()
    {
        var elapsed = _time.GetElapsedTime(_startedAt).TotalSeconds;
        if (elapsed < 1.5)
        {
            return null;
        }

        var longest = 0.0;
        foreach (var (work, rows) in _chains)
        {
            var done = rows.Sum(r => LaneTotals.WorkOf(r) * r.Progress);
            if (done / work < 0.02)
            {
                return null;
            }

            longest = Math.Max(longest, (work - done) * elapsed / done);
        }

        // Smoothed, because files differ a lot in how long they take.
        return _secondsLeft = _secondsLeft is { } last ? (last * 0.85) + (longest * 0.15) : longest;
    }

    // ---- Words ----

    private void UpdateTexts()
    {
        var t = Totals;
        var verb = Options.Job.ToString();
        var past = Options.Job switch
        {
            Job.Compress => "compressed",
            Job.Resize => "resized",
            _ => "converted",
        };
        string Count(int n) => Options.Job == Job.Resize ? n == 1 ? "1 image" : $"{Texts.Number(n)} images" : Texts.Files(n);

        if (IsRunning)
        {
            StatusText = $"{Texts.Number(t.Finished)} of {Count(t.InRun)}";
            DetailText = IsStopping ? "Stopping" : SecondsLeft() is { } left ? Capital(Texts.TimeLeft(TimeSpan.FromSeconds(left))) : "Working out how long it takes";
            PrimaryText = string.Empty;
            SecondaryText = RetryText = ShowFailedText = null;
            WindowTitle = $"{(t.Work > 0 ? (int)(100 * t.DoneWork / t.Work) : 0)} % - Convert Ultimator";
            TapeName = $"{StatusText}, {(t.Work > 0 ? 100 * t.DoneWork / t.Work : 0):0} percent";
        }
        else if (IsDone)
        {
            StatusText = string.Join(", ", new[]
            {
                t.Done > 0 ? $"{Count(t.Done)} {past}" : null,
                t.AlreadySmall > 0 ? $"{Texts.Number(t.AlreadySmall)} already small" : null,
                t.Failed > 0 ? $"{Texts.Number(t.Failed)} failed" : null,
                t.Stopped > 0 ? $"{Texts.Number(t.Stopped)} stopped" : null,
            }.Where(s => s is not null));
            DetailText = t.Done == 0 ? "Nothing was saved." : Texts.Change(t.Before, t.After) is { } change ? $"{Texts.Size(t.Before)} became {Texts.Size(t.After)}, {change}" : string.Empty;
            PrimaryText = t.Pending > 0 ? $"{verb} {Count(t.Pending)}" : "Open folder";
            SecondaryText = t.Pending == 0 ? "Clear list" : ResultFolder() is not null ? "Open folder" : null;
            RetryText = t.Failed > 0 ? "Try again" : null;
            ShowFailedText = t.Failed > 0 ? ShowOnlyFailed ? "Show all" : t.Failed == 1 ? "Show the failed one" : $"Show the {Texts.Number(t.Failed)} that failed" : null;
            WindowTitle = "Done - Convert Ultimator";
            TapeName = $"{StatusText}. {DetailText}";
        }
        else
        {
            var joined = Lanes.Where(l => l.Joins && l.Pending > 0).ToList();
            StatusText = _rows.Count == 0 ? string.Empty : $"{Texts.Files(_rows.Count)}, {Texts.Size(_rows.Sum(r => r.File.Bytes))}";
            var left = _rows.Count - t.Pending - t.Setup;
            var fine = _rows.Count(r => r.Decision.Verdict == Verdict.Already);
            DetailText = Options.Problem is { } problem && t.Pending > 0 ? problem
                : left <= 0 ? t.Setup > 0 ? $"{Texts.Number(t.Setup)} {(t.Setup == 1 ? "waits" : "wait")} for {Offers.FirstOrDefault()?.Name}" : string.Empty
                : left == fine ? left == 1 ? "1 more already has the right format" : $"{Texts.Number(left)} more already have the right format"
                : left == 1 ? "1 file is left as it is" : $"{Texts.Number(left)} files are left as they are";
            PrimaryText = t.Pending == 0 ? $"Nothing to {verb.ToLowerInvariant()}"
                : joined.Count == 1 && joined[0].Pending == t.Pending ? $"Join {Texts.Files(t.Pending)} into one PDF"
                : $"{verb} {Count(t.Pending)}";
            SecondaryText = RetryText = ShowFailedText = null;
            WindowTitle = "Convert Ultimator";
            TapeName = StatusText;
        }

        PrimaryCommand.NotifyCanExecuteChanged();
        RetryCommand.NotifyCanExecuteChanged();
    }

    private static string Capital(string text) => char.ToUpperInvariant(text[0]) + text[1..];

    /// <summary>The chosen folder, or where the first result went.</summary>
    private string? ResultFolder()
    {
        if (Totals.Done == 0)
        {
            return null;
        }

        if (Options is { UseFolder: true, OutputFolder: { } chosen })
        {
            return chosen;
        }

        return _rows.FirstOrDefault(r => r.Stage == JobStage.Done)?.Output is { } output ? Path.GetDirectoryName(output) : null;
    }

    // ---- Settings ----

    public event Action<ThemePreference>? ThemeChanged;

    public IReadOnlyList<TextSizeChoice> TextSizes { get; } = [new("Match my system", null), new("100 %", 100), new("125 %", 125), new("150 %", 150), new("175 %", 175), new("200 %", 200)];

    [ObservableProperty]
    public partial bool IsSettingsOpen { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ThemeIsSystem), nameof(ThemeIsLight), nameof(ThemeIsDark))]
    public partial ThemePreference Theme { get; set; }

    [ObservableProperty]
    public partial bool ReduceMotion { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChosenTextSize))]
    public partial int? TextSize { get; set; }

    public TextSizeChoice ChosenTextSize
    {
        get => TextSizes.FirstOrDefault(s => s.Percent == TextSize) ?? TextSizes[0];
        set => TextSize = value?.Percent;
    }

    public bool ThemeIsSystem
    {
        get => Theme == ThemePreference.System;
        set => Theme = value ? ThemePreference.System : Theme;
    }

    public bool ThemeIsLight
    {
        get => Theme == ThemePreference.Light;
        set => Theme = value ? ThemePreference.Light : Theme;
    }

    public bool ThemeIsDark
    {
        get => Theme == ThemePreference.Dark;
        set => Theme = value ? ThemePreference.Dark : Theme;
    }

    public string VersionText => $"Version {CliApp.Version}{(IsDemo ? ", demo with sample files" : string.Empty)}";

    [RelayCommand]
    private void ToggleSettings() => IsSettingsOpen = !IsSettingsOpen;

    [RelayCommand]
    private void OpenLogFolder() => OpenPath(AppPaths.LogDirectory);

    [RelayCommand]
    private void OpenProjectPage() => OpenUrl("https://github.com/afzalwasfi/convert-ultimator");

    partial void OnThemeChanged(ThemePreference value)
    {
        Change(_settings with { Theme = value });
        ThemeChanged?.Invoke(value);
    }

    partial void OnReduceMotionChanged(bool value)
    {
        // The system's own setting is followed until the user disagrees with it.
        if (value != SystemActions.OsPrefersReducedMotion() || _settings.ReduceMotion is not null)
        {
            Change(_settings with { ReduceMotion = value });
        }
    }

    partial void OnTextSizeChanged(int? value) => Change(_settings with { TextSize = value });

    private void Remember() => Change(_settings with
    {
        Job = Options.Job,
        RemoveDetails = Options.RemoveDetails,
        OutputFolder = Options.OutputFolder,
        UseOutputFolder = Options.UseFolder,
    });

    private void Change(AppSettings settings)
    {
        if (settings != _settings)
        {
            _settings = settings;
            _store.Save(settings);
        }
    }
}

public sealed record KindInfo(FileKind Kind, string Title, string Formats, string More, string AllFormats);

public sealed record TextSizeChoice(string Name, int? Percent)
{
    public override string ToString() => Name;
}
