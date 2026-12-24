using System.Globalization;
using System.Text.RegularExpressions;

namespace ConvertUltimator.Core.Converters.Documents.Office;

/// <summary>
/// Hands files to LibreOffice many at a time. Starting it takes seconds and a small document only a fraction of one,
/// so files that arrive together and want the same format share one start. Two run side by side when there is enough
/// to do; a third gained nothing when measured.
/// </summary>
internal sealed partial class OfficeQueue(IProcessRunner runner, IAppLog log, string dataFolder) : IAsyncDisposable
{
    private const int MaxLanes = 2;
    private const int MaxFiles = 100;

    /// <summary>Below this many files one start is quicker than two side by side.</summary>
    private const int WorthSplitting = 24;

    private static readonly TimeSpan Linger = TimeSpan.FromMilliseconds(50);

    private readonly Lock _gate = new();
    private readonly List<Item> _waiting = [];
    private readonly List<Task> _lanes = [];
    private readonly CancellationTokenSource _closing = new();
    private int _busy;

    /// <summary>How long one file may take. Every sign of life starts it again.</summary>
    public TimeSpan Patience { get; init; } = TimeSpan.FromMinutes(5);

    private sealed class Item(OfficeProgram program, string input, string from, string target, string to, string output, IProgress<double> progress, CancellationToken ct)
    {
        public OfficeProgram Program => program;

        public string Input => input;

        public string From => from;

        public string Target => target;

        public string To => to;

        public string Output => output;

        public IProgress<double> Progress => progress;

        public CancellationToken Token => ct;

        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>It stopped a whole group before, so it gets a second try by itself.</summary>
        public bool Alone { get; set; }

        /// <summary>LibreOffice has opened it.</summary>
        public bool Opened { get; set; }

        public string Made { get; set; } = string.Empty;
    }

    /// <summary>Converts one file and returns when <paramref name="output"/> is complete.</summary>
    /// <param name="target">What goes after --convert-to: "pdf", or "docx:Filter Name".</param>
    /// <exception cref="ConversionException">LibreOffice could not read or save it.</exception>
    public async Task ConvertAsync(OfficeProgram program, string input, string from, string target, string output, IProgress<double> progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var item = new Item(program, input, from, target, target.Split(':')[0], output, progress, ct);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closing.IsCancellationRequested, this);
            _waiting.Add(item);
            StartLane();
        }

        // The group goes on for the others, but whoever cancelled doesn't wait for it.
        await using (ct.Register(() => item.Done.TrySetCanceled(ct)).ConfigureAwait(false))
        {
            await item.Done.Task.ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task[] running;
        lock (_gate)
        {
            _closing.Cancel();
            running = [.. _lanes];
        }

        await Task.WhenAll(running).ConfigureAwait(false);
    }

    /// <summary>Call inside the lock.</summary>
    private void StartLane()
    {
        if (_lanes.Count < MaxLanes && _waiting.Count > 0)
        {
            Task? lane = null;
            lane = Task.Run(async () =>
            {
                try
                {
                    await RunLaneAsync().ConfigureAwait(false);
                }
                finally
                {
                    lock (_gate)
                    {
                        _lanes.Remove(lane!);

                        // Something may have arrived after the lane looked for the last time.
                        StartLane();
                    }
                }
            });
            _lanes.Add(lane);
        }
    }

    private async Task RunLaneAsync()
    {
        OfficeProfile? profile = null;
        List<Item> group = [];
        var busy = false;
        try
        {
            while ((group = await TakeAsync().ConfigureAwait(false)).Count > 0)
            {
                busy = true;
                profile ??= OfficeProfile.Take(group[0].Program.DataFolder ?? dataFolder);
                await RunGroupAsync(profile, group).ConfigureAwait(false);
                Interlocked.Decrement(ref _busy);
                busy = false;
            }
        }
        catch (Exception ex)
        {
            log.Error("LibreOffice", ex);
            group.ForEach(i => i.Done.TrySetException(ex));
        }
        finally
        {
            Interlocked.Add(ref _busy, busy ? -1 : 0);
            profile?.Dispose();
        }
    }

    private async Task<List<Item>> TakeAsync()
    {
        // The app hands over a batch one file after the other: wait until no more arrive.
        for (var (seen, round) = (0, 0); round < 10; round++)
        {
            await Task.Delay(Linger).ConfigureAwait(false);
            lock (_gate)
            {
                if (_waiting.Count == seen)
                {
                    break;
                }

                seen = _waiting.Count;
            }
        }

        lock (_gate)
        {
            if (_closing.IsCancellationRequested)
            {
                _waiting.ForEach(i => i.Done.TrySetCanceled(_closing.Token));
                _waiting.Clear();
            }

            _waiting.RemoveAll(i => i.Done.Task.IsCompleted);
            if (_waiting.Count == 0)
            {
                return [];
            }

            var first = _waiting[0];
            var same = first.Alone ? [first] : _waiting.Where(i => !i.Alone && i.Target == first.Target && i.Program == first.Program).ToList();
            var count = same.Count >= WorthSplitting && _busy < MaxLanes - 1 ? (same.Count + 1) / 2 : same.Count;
            var taken = same.Take(Math.Min(count, MaxFiles)).ToList();
            _waiting.RemoveAll(taken.Contains);
            Interlocked.Increment(ref _busy);
            StartLane();
            return taken;
        }
    }

    private async Task RunGroupAsync(OfficeProfile profile, List<Item> group)
    {
        var job = profile.NewJob();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
        var cancelled = new List<CancellationTokenRegistration>();
        try
        {
            var inputs = Directory.CreateDirectory(Path.Combine(job, "in")).FullName;
            var outputs = Directory.CreateDirectory(Path.Combine(job, "out")).FullName;
            var items = Stage(group, inputs, outputs);
            if (items.Count == 0)
            {
                return;
            }

            // Only when nobody is waiting any more.
            cancelled.AddRange(items.Select(i => i.Token.Register(() =>
            {
                if (items.All(x => x.Done.Task.IsCompleted || x.Token.IsCancellationRequested))
                {
                    stop.Cancel();
                }
            })));

            var program = items[0].Program;
            string[] arguments =
            [
                .. program.Prefix, "-env:UserInstallation=" + profile.Address,
                "--headless", "--norestore", "--nolockcheck", "--nodefault", "--nologo",
                "--convert-to", items[0].Target, "--outdir", outputs,
                .. items.Select((i, n) => Path.Combine(inputs, Name(n) + "." + i.From)),
            ];

            var gate = new Lock();
            var said = string.Empty;
            var current = 0;
            var over = false;
            void Listen(string text)
            {
                lock (gate)
                {
                    // The pipe can outlive the program by a moment.
                    if (over)
                    {
                        return;
                    }

                    stop.CancelAfter(Patience);
                    said += text;
                    foreach (Match m in Opened().Matches(said))
                    {
                        var n = int.Parse(m.Groups[1].ValueSpan, CultureInfo.InvariantCulture);
                        if (n >= items.Count)
                        {
                            continue;
                        }

                        // Files are done in order, so the ones before this are complete and needn't wait for the rest.
                        items[n].Opened = true;
                        items[n].Progress.Report(0.6);
                        for (; current < n; current++)
                        {
                            Deliver(items[current]);
                        }

                        said = said[(said.IndexOf(m.Value, StringComparison.Ordinal) + m.Length)..];
                    }
                }
            }

            items.ForEach(i => i.Progress.Report(0.2));
            stop.CancelAfter(Patience);
            ProcessResult? result = null;
            try
            {
                result = await runner.RunAsync(program.FileName, arguments, Timeout.InfiniteTimeSpan, stop.Token, inputs, onOutput: Listen).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (items.All(i => i.Done.Task.IsCompleted || i.Token.IsCancellationRequested) || _closing.IsCancellationRequested)
            {
                items.ForEach(i => i.Done.TrySetCanceled(i.Token.IsCancellationRequested ? i.Token : _closing.Token));
                return;
            }
            catch (OperationCanceledException)
            {
                log.Warn($"LibreOffice gave no sign of life for {Patience.TotalSeconds:0} seconds.");
            }

            lock (gate)
            {
                over = true;
            }

            Settle(profile, items, result, current);
        }
        finally
        {
            foreach (var registration in cancelled)
            {
                await registration.DisposeAsync().ConfigureAwait(false);
            }

            OfficeProfile.Remove(job);
        }
    }

    /// <summary>
    /// Copies the files in under plain numbers. That way names can't clash or look like options, and LibreOffice
    /// doesn't leave its lock files next to the originals.
    /// </summary>
    private static List<Item> Stage(List<Item> group, string inputs, string outputs)
    {
        var items = new List<Item>();
        foreach (var item in group)
        {
            try
            {
                var copy = Path.Combine(inputs, Name(items.Count) + "." + item.From);
                using (var from = SourceStream.Open(item.Input))
                using (var to = File.Create(copy))
                {
                    from.CopyTo(to);
                }

                item.Opened = false;
                item.Made = Path.Combine(outputs, Name(items.Count) + "." + item.To);
                items.Add(item);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                item.Done.TrySetException(ex);
            }
        }

        return items;
    }

    private static string Name(int n) => n.ToString("0000", CultureInfo.InvariantCulture);

    /// <summary>Its exit code says nothing about single files, so only a file that is there counts.</summary>
    private static bool Deliver(Item item)
    {
        if (item.Done.Task.IsCompleted)
        {
            return true;
        }

        try
        {
            if (!File.Exists(item.Made) || new FileInfo(item.Made).Length == 0)
            {
                return false;
            }

            File.Move(item.Made, item.Output, overwrite: true);
            item.Done.TrySetResult();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            item.Done.TrySetException(ex);
        }

        return true;
    }

    /// <summary>Decides what happens to files that are not delivered yet.</summary>
    /// <param name="result">Null when it was stopped for taking too long.</param>
    private void Settle(OfficeProfile profile, List<Item> items, ProcessResult? result, int current)
    {
        // It had gone on to the next one, so the ones before were refused.
        items.Take(current).Where(i => !Deliver(i)).ToList().ForEach(Refuse);

        // The file it was busy with when it was stopped may be half written.
        var left = items.Skip(current).Where(i => result is null ? !i.Done.Task.IsCompleted : !Deliver(i)).ToList();
        if (left.Count == 0)
        {
            return;
        }

        log.Warn($"LibreOffice left {left.Count} of {items.Count} files. Exit code {result?.ExitCode}. {result?.StandardError.Trim()}");
        if (result?.ExitCode is 0 or 1 && Refused().Count(result.StandardError + result.StandardOutput) >= left.Count)
        {
            // It looked at all of them and said no; trying again would give the same answer.
            left.ForEach(Refuse);
            return;
        }

        // It hung or crashed, or another LibreOffice took the call.
        profile.Reset();
        if (left[0].Alone)
        {
            if (result is null)
            {
                left[0].Done.TrySetException(new ConversionException("LibreOffice took too long with this file and was stopped."));
            }
            else
            {
                Refuse(left[0]);
            }

            return;
        }

        // The likely reason is the one it was on, or the one after if that was just finished.
        left.Take(2).ToList().ForEach(i => i.Alone = true);
        lock (_gate)
        {
            _waiting.InsertRange(0, left);
        }

        static void Refuse(Item item) => item.Done.TrySetException(new OfficeRefusedException(item.Opened));
    }

    /// <summary>"convert C:\...\0007.docx as a Writer document -> C:\...\0007.pdf using filter : writer_pdf_Export"</summary>
    [GeneratedRegex(@"[\\/](\d{4})\.\w+ using filter")]
    private static partial Regex Opened();

    [GeneratedRegex(@"Error: ", RegexOptions.IgnoreCase)]
    private static partial Regex Refused();
}

/// <param name="opened">It could be read but not saved.</param>
internal sealed class OfficeRefusedException(bool opened) : Exception
{
    public bool WasOpened { get; } = opened;
}
