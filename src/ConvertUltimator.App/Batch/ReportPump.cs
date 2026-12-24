using ConvertUltimator.Core.Engine;

namespace ConvertUltimator.App.Batch;

/// <summary>
/// Stands between the engine, which reports from many threads, and the window. Only the latest report of each
/// file is kept until the window asks for it, so a flood of progress costs one update per file and tick.
/// </summary>
public sealed class ReportPump
{
    private readonly Lock _gate = new();
    private Dictionary<SourceFile, JobReport> _waiting = new(ReferenceEqualityComparer.Instance);

    public static bool IsFinal(JobStage stage) => stage is not (JobStage.Waiting or JobStage.Running);

    /// <summary>From any thread.</summary>
    public void Post(JobReport report)
    {
        lock (_gate)
        {
            // Progress that was still on its way must not reopen a finished file.
            if (_waiting.TryGetValue(report.File, out var last) && IsFinal(last.Stage) && !IsFinal(report.Stage))
            {
                return;
            }

            _waiting[report.File] = report;
        }
    }

    public IReadOnlyCollection<JobReport> Drain()
    {
        lock (_gate)
        {
            if (_waiting.Count == 0)
            {
                return [];
            }

            var taken = _waiting;
            _waiting = new Dictionary<SourceFile, JobReport>(ReferenceEqualityComparer.Instance);
            return taken.Values;
        }
    }
}
