using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace ConvertUltimator.Core.Infrastructure;

/// <summary>Runs a program with an argument list (no shell), capturing output, with a timeout.</summary>
public sealed class ProcessRunner : IProcessRunner
{
    /// <summary>
    /// How long to keep reading output after the program exits. Long, because on a busy computer the last of it can
    /// arrive late, and half an answer looks like a damaged file.
    /// </summary>
    public static readonly TimeSpan DefaultOutputGrace = TimeSpan.FromSeconds(30);

    private readonly TimeSpan _outputGrace;

    public ProcessRunner()
        : this(DefaultOutputGrace)
    {
    }

    /// <summary>For tests: a shorter wait for output after exit.</summary>
    internal ProcessRunner(TimeSpan outputGrace) => _outputGrace = outputGrace;

    private static readonly Lazy<Encoding> ConsoleEncoding = new(GetConsoleEncoding);

    /// <summary>Runs the program and waits for it, up to <paramref name="timeout"/>.</summary>
    /// <param name="outputEncoding">
    /// How the program writes its output. Null means the console code page: on Windows the OEM code page
    /// (what cmd, expand, pnputil and PowerShell 5 write to a pipe), elsewhere UTF-8.
    /// </param>
    public async Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct, string? workingDirectory = null, Encoding? outputEncoding = null, Action<string>? onOutput = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentNullException.ThrowIfNull(arguments);
        ct.ThrowIfCancellationRequested();

        var encoding = outputEncoding ?? ConsoleEncoding.Value;
        var psi = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = encoding,
            StandardErrorEncoding = encoding,
        };
        if (workingDirectory is not null)
        {
            psi.WorkingDirectory = workingDirectory;
        }

        foreach (var arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        // Force English, parse-friendly output from Linux tools.
        if (!OperatingSystem.IsWindows())
        {
            psi.Environment["LC_ALL"] = "C.UTF-8";
            psi.Environment["LANG"] = "C.UTF-8";
        }

        using var process = new Process { StartInfo = psi };
        process.Start();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        // Output is read piece by piece so that whatever arrived can be kept when the pipes never close.
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token);
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var pumps = Task.WhenAll(
            PumpAsync(process.StandardOutput, stdout, readCts.Token, onOutput),
            PumpAsync(process.StandardError, stderr, readCts.Token));
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            KillTree(process);
            await readCts.CancelAsync().ConfigureAwait(false);
            if (ct.IsCancellationRequested)
            {
                throw;
            }

            throw new TimeoutException($"{Path.GetFileName(fileName)} did not finish within {timeout.TotalSeconds:0} seconds.");
        }

        // A program that was started by this one and left running inherits the output pipes and can keep
        // them open for ever, so the wait has an end.
        try
        {
            await pumps.WaitAsync(_outputGrace, CancellationToken.None).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Not awaited: a read blocked on a pipe may ignore cancellation; it ends when the pipe closes or
            // the process object is disposed, and the reader only appends under the lock below.
            await readCts.CancelAsync().ConfigureAwait(false);
        }

        return new ProcessResult(process.ExitCode, Snapshot(stdout), Snapshot(stderr));
    }

    private static void KillTree(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // Already exited.
        }
        catch (Win32Exception)
        {
            // Not allowed, e.g. an elevated child: still report the timeout or cancellation, not this.
        }
        catch (AggregateException)
        {
            // Part of the tree could not be stopped; same.
        }
        catch (NotSupportedException)
        {
            // Same.
        }
    }

    private static Encoding GetConsoleEncoding()
    {
        if (!OperatingSystem.IsWindows())
        {
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        }

        // A program started with no window gets a new console in the OEM code page. .NET would otherwise use
        // this app's console code page, which a windowed app doesn't have, and fall back to UTF-8, so
        // "Geräte" from pnputil or cmd came back garbled.
        try
        {
            var codePage = (int)NativeMethods.GetOEMCP();
            return CodePagesEncodingProvider.Instance.GetEncoding(codePage) ?? Encoding.GetEncoding(codePage);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or EntryPointNotFoundException or DllNotFoundException)
        {
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        }
    }

    private static async Task PumpAsync(StreamReader reader, StringBuilder sink, CancellationToken ct, Action<string>? onOutput = null)
    {
        var buffer = new char[4096];
        try
        {
            int read;
            while ((read = await reader.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                lock (sink)
                {
                    sink.Append(buffer, 0, read);
                }

                onOutput?.Invoke(new string(buffer, 0, read));
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
            // Stopped waiting, or the pipe was closed under us: keep what was read.
        }
    }

    private static string Snapshot(StringBuilder sink)
    {
        lock (sink)
        {
            return sink.ToString();
        }
    }

    private static class NativeMethods
    {
        [DllImport("kernel32.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern uint GetOEMCP();
    }
}
