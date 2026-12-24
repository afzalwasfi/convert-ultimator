using System.Buffers;
using System.IO.Compression;
using System.Security.Cryptography;

namespace ConvertUltimator.Core.Converters.Media;

public sealed record FfmpegTools(string Ffmpeg, string Ffprobe);

/// <summary>What to download. <paramref name="Sha256"/> is checked before anything is unpacked.</summary>
public sealed record FfmpegDownload(Uri Url, long Bytes, string Sha256);

/// <summary>
/// Finds FFmpeg, or fetches it. It is a separate GPL program that is not part of this app:
/// the user's PC downloads it straight from its Windows builder, and only when asked to.
/// </summary>
public sealed class FfmpegSetup
{
    /// <summary>One fixed release. To update, change all three values together; the digest is on the release page.</summary>
    public static readonly FfmpegDownload Pinned = new(
        new Uri("https://github.com/GyanD/codexffmpeg/releases/download/9.1/ffmpeg-9.1-essentials_build.zip"),
        119_467_219,
        "b9bbbb3acece000cbeec994f856649354e52c773807841e78908374b24d658fd");

    /// <summary>Far above the real sizes (about 110 MB); stops a zip that unpacks without end.</summary>
    private const long MaxEntryBytes = 400L * 1024 * 1024;

    private static readonly TimeSpan StallLimit = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan SearchAgain = TimeSpan.FromSeconds(3);

    private readonly string _home;
    private readonly string _appFolder;
    private readonly string? _path;
    private readonly bool _windows;
    private readonly FfmpegDownload _download;
    private readonly Func<HttpMessageHandler> _http;
    private readonly SemaphoreSlim _installing = new(1, 1);
    private readonly Lock _lock = new();
    private readonly EngineSetup _setup;
    private FfmpegTools? _found;
    private long _searchedAt = long.MinValue;

    public FfmpegSetup()
        : this(DefaultDataFolder, AppContext.BaseDirectory, Environment.GetEnvironmentVariable("PATH"))
    {
    }

    /// <summary>Everything outside can be replaced, so tests never touch the real folders or the network.</summary>
    internal FfmpegSetup(string dataFolder, string appFolder, string? path, FfmpegDownload? download = null, Func<HttpMessageHandler>? http = null, bool? windows = null, string? osRelease = null)
    {
        _home = Path.Combine(dataFolder, "ffmpeg");
        _appFolder = appFolder;
        _path = path;
        _windows = windows ?? OperatingSystem.IsWindows();
        _download = download ?? Pinned;
        _http = http ?? (() => new SocketsHttpHandler());
        _setup = _windows
            ? new EngineSetup("FFmpeg", "needed for video and audio files", "about 120 MB to download, 220 MB on disk", "https://ffmpeg.org", InstallAsync)
            : new EngineSetup("FFmpeg", $"needed for video and audio files. Install the package \"ffmpeg\", for example with: {LinuxCommand(osRelease ?? ReadOsRelease())}", "about 100 MB", "https://ffmpeg.org/download.html", null);
    }

    public static string DefaultDataFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify), "ConvertUltimator");

    /// <summary>Null when FFmpeg is there.</summary>
    public EngineSetup? Needed => Find() is null ? _setup : null;

    /// <summary>The app's own copy, then one next to the app, then the one on PATH. Asked very often, so the answer is kept.</summary>
    public FfmpegTools? Find()
    {
        lock (_lock)
        {
            if (_found is not null)
            {
                return _found;
            }

            var now = Environment.TickCount64;
            if (_searchedAt != long.MinValue && now - _searchedAt < SearchAgain.TotalMilliseconds)
            {
                return null;
            }

            _searchedAt = now;
            return _found = Places().Select(InFolder).FirstOrDefault(t => t is not null);
        }
    }

    /// <summary>Looks again, for when the program has been removed since.</summary>
    public void Forget()
    {
        lock (_lock)
        {
            _found = null;
            _searchedAt = long.MinValue;
        }
    }

    private IEnumerable<string> Places()
    {
        yield return _home;
        yield return _appFolder;
        yield return Path.Combine(_appFolder, "ffmpeg");
        foreach (var entry in (_path ?? string.Empty).Split(_windows ? ';' : ':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            // A relative entry would run whatever lies in the current folder.
            var folder = entry.Trim('"');
            if (Path.IsPathFullyQualified(folder))
            {
                yield return folder;
            }
        }
    }

    private FfmpegTools? InFolder(string folder)
    {
        var suffix = _windows ? ".exe" : string.Empty;
        var tools = new FfmpegTools(Path.Combine(folder, "ffmpeg" + suffix), Path.Combine(folder, "ffprobe" + suffix));
        return File.Exists(tools.Ffmpeg) && File.Exists(tools.Ffprobe) ? tools : null;
    }

    private async Task InstallAsync(IProgress<double> progress, CancellationToken ct)
    {
        await _installing.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Forget();
            if (Find() is not null)
            {
                progress.Report(1);
                return;
            }

            // A sibling of the final folder, so the last step is one rename on the same drive.
            var staging = _home + ".new-" + Guid.NewGuid().ToString("N");
            try
            {
                var unpacked = Directory.CreateDirectory(Path.Combine(staging, "ffmpeg")).FullName;
                var zip = Path.Combine(staging, "download.zip");
                await DownloadAsync(zip, new Part(progress, 0, 0.9), ct).ConfigureAwait(false);
                await UnpackAsync(zip, unpacked, new Part(progress, 0.9, 0.99), ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();

                // Only an incomplete copy can be here, because a complete one would have been found.
                if (Directory.Exists(_home))
                {
                    Directory.Move(_home, Path.Combine(staging, "old"));
                }

                Directory.Move(unpacked, _home);
            }
            catch (HttpRequestException ex)
            {
                throw new ConversionException("FFmpeg could not be downloaded. Check the internet connection and try again.", ex);
            }
            catch (InvalidDataException ex)
            {
                throw new ConversionException("The FFmpeg download was damaged, so it was not installed. Try again.", ex);
            }
            catch (IOException ex)
            {
                throw new ConversionException("FFmpeg could not be saved. Check that there is enough free space and an internet connection, then try again.", ex);
            }
            finally
            {
                TryDelete(staging);
            }

            Forget();
            if (Find() is null)
            {
                throw new ConversionException("FFmpeg was downloaded but can't be found. Your antivirus may have removed it.");
            }

            progress.Report(1);
        }
        finally
        {
            _installing.Release();
        }
    }

    private async Task DownloadAsync(string path, IProgress<double> progress, CancellationToken ct)
    {
        using var client = new HttpClient(_http()) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ConvertUltimator");
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stall.CancelAfter(StallLimit);
        var buffer = ArrayPool<byte>.Shared.Rent(1 << 17);
        try
        {
            using var response = await client.GetAsync(_download.Url, HttpCompletionOption.ResponseHeadersRead, stall.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var input = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
            await using (input.ConfigureAwait(false))
            {
                var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, useAsync: true);
                await using (output.ConfigureAwait(false))
                {
                    long total = 0;
                    int read;
                    while ((read = await input.ReadAsync(buffer, stall.Token).ConfigureAwait(false)) > 0)
                    {
                        stall.CancelAfter(StallLimit);
                        total += read;
                        if (total > _download.Bytes)
                        {
                            throw new InvalidDataException("The download is larger than expected.");
                        }

                        hash.AppendData(buffer, 0, read);
                        await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                        progress.Report((double)total / _download.Bytes);
                    }
                }
            }

            if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(_download.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("The download does not have the expected SHA-256.");
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new HttpRequestException("The download stalled.");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Takes three known files. They get fixed names here, so no path from the zip is ever used.</summary>
    private static async Task UnpackAsync(string zip, string folder, IProgress<double> progress, CancellationToken ct)
    {
        using var archive = ZipFile.OpenRead(zip);
        (string InZip, string Name)[] wanted = [("bin/ffmpeg.exe", "ffmpeg.exe"), ("bin/ffprobe.exe", "ffprobe.exe"), ("LICENSE", "LICENSE.txt")];
        for (var i = 0; i < wanted.Length; i++)
        {
            // Exactly one folder deep: "ffmpeg-9.1-essentials_build/bin/ffmpeg.exe".
            var matches = archive.Entries.Where(e => e.FullName.IndexOf('/', StringComparison.Ordinal) is > 0 and var slash && e.FullName[(slash + 1)..] == wanted[i].InZip).ToList();
            if (matches is not [var entry] || entry.Length is 0 or > MaxEntryBytes)
            {
                throw new InvalidDataException($"The download has no usable {wanted[i].Name}.");
            }

            var input = await entry.OpenAsync(ct).ConfigureAwait(false);
            await using (input.ConfigureAwait(false))
            {
                var output = new FileStream(Path.Combine(folder, wanted[i].Name), FileMode.CreateNew, FileAccess.Write, FileShare.None);
                await using (output.ConfigureAwait(false))
                {
                    // .NET stops at the size the zip states, which was checked above.
                    await input.CopyToAsync(output, 1 << 17, ct).ConfigureAwait(false);
                    if (output.Length != entry.Length)
                    {
                        throw new InvalidDataException($"{wanted[i].Name} is not complete.");
                    }
                }
            }

            progress.Report((i + 1.0) / wanted.Length);
        }
    }

    private static void TryDelete(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An antivirus may still be reading it. A leftover here is harmless.
        }
    }

    private static string ReadOsRelease()
    {
        try
        {
            return OperatingSystem.IsLinux() ? File.ReadAllText("/etc/os-release") : string.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    private static string LinuxCommand(string osRelease)
    {
        var ids = osRelease.Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.StartsWith("ID=", StringComparison.Ordinal) || l.StartsWith("ID_LIKE=", StringComparison.Ordinal))
            .SelectMany(l => l[(l.IndexOf('=', StringComparison.Ordinal) + 1)..].Trim('"', '\'').Split(' '))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return ids.Overlaps(["fedora", "rhel", "centos"]) ? "sudo dnf install ffmpeg"
            : ids.Contains("arch") ? "sudo pacman -S ffmpeg"
            : ids.Overlaps(["suse", "opensuse"]) ? "sudo zypper install ffmpeg"
            : ids.Contains("alpine") ? "sudo apk add ffmpeg"
            : "sudo apt install ffmpeg";
    }
}

/// <summary>Reports one step of a longer job as its share of the whole.</summary>
internal sealed class Part(IProgress<double> whole, double from, double to) : IProgress<double>
{
    public void Report(double value) => whole.Report(from + ((to - from) * Math.Clamp(value, 0, 1)));
}
