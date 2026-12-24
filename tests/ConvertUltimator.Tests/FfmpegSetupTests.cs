using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using ConvertUltimator.Core;
using ConvertUltimator.Core.Converters.Media;

namespace ConvertUltimator.Tests;

/// <summary>Uses made-up downloads and folders only: no network, and nothing in the user's real data folder.</summary>
public sealed class FfmpegSetupTests : IDisposable
{
    private static readonly string Exe = OperatingSystem.IsWindows() ? ".exe" : string.Empty;

    private readonly string _folder = Directory.CreateTempSubdirectory("cu-setup-").FullName;

    private string Data => Path.Combine(_folder, "data");

    private string App => Path.Combine(_folder, "app");

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private sealed class Server(Func<HttpContent> content, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = content() });
    }

    /// <summary>Sends a little, then nothing more.</summary>
    private sealed class Stuck : Stream
    {
        private bool _sent;

        public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => 0; set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_sent)
            {
                _sent = true;
                return 10;
            }

            Waiting.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class Seen : IProgress<double>
    {
        public List<double> Values { get; } = [];

        public void Report(double value) => Values.Add(value);
    }

    private static byte[] Zip(params (string Name, string Text)[] entries)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, text) in entries)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(text);
            }
        }

        return stream.ToArray();
    }

    private static readonly byte[] Good = Zip(
        ("ffmpeg-9/bin/ffmpeg.exe", "main"), ("ffmpeg-9/bin/ffplay.exe", "player"), ("ffmpeg-9/bin/ffprobe.exe", "probe"), ("ffmpeg-9/LICENSE", "GPL"),
        ("ffmpeg-9/../../escaped.txt", "bad"), ("../../bin/ffmpeg.exe", "bad"));

    private FfmpegSetup Setup(byte[] zip, string? digest = null, HttpMessageHandler? server = null) =>
        new(Data, App, path: null, new FfmpegDownload(new Uri("https://example.invalid/ffmpeg.zip"), zip.Length, digest ?? Convert.ToHexString(SHA256.HashData(zip))),
            () => server ?? new Server(() => new ByteArrayContent(zip)), windows: true);

    private static Task Install(FfmpegSetup setup, IProgress<double>? progress = null, CancellationToken? ct = null) =>
        setup.Needed!.InstallAsync!(progress ?? new Seen(), ct ?? TestContext.Current.CancellationToken);

    private string[] Left() => Directory.Exists(_folder) ? [.. Directory.GetFileSystemEntries(_folder, "*", SearchOption.AllDirectories).Select(p => Path.GetRelativePath(_folder, p).Replace('\\', '/')).Order(StringComparer.Ordinal)] : [];

    [Fact]
    public async Task Installs_only_the_two_programs_and_the_licence()
    {
        var setup = Setup(Good);
        var seen = new Seen();
        await Install(setup, seen);
        Assert.Null(setup.Needed);
        Assert.Equal(["data", "data/ffmpeg", "data/ffmpeg/LICENSE.txt", "data/ffmpeg/ffmpeg.exe", "data/ffmpeg/ffprobe.exe"], Left());
        Assert.Equal("main", await File.ReadAllTextAsync(setup.Find()!.Ffmpeg, TestContext.Current.CancellationToken));
        Assert.Equal(seen.Values.Order(), seen.Values);
        Assert.Equal(1, seen.Values[^1]);
    }

    [Fact]
    public async Task Repairs_an_incomplete_copy()
    {
        Directory.CreateDirectory(Path.Combine(Data, "ffmpeg"));
        await File.WriteAllTextAsync(Path.Combine(Data, "ffmpeg", "ffmpeg.exe"), "old", TestContext.Current.CancellationToken);
        var setup = Setup(Good);
        await Install(setup);
        Assert.Equal("main", await File.ReadAllTextAsync(setup.Find()!.Ffmpeg, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_changed_download_is_never_unpacked()
    {
        var setup = Setup(Good, new string('0', 64));
        Assert.Contains("damaged", (await Assert.ThrowsAsync<ConversionException>(() => Install(setup))).Message, StringComparison.Ordinal);
        Assert.NotNull(setup.Needed);
        Assert.Equal(["data"], Left());
    }

    [Fact]
    public async Task Odd_downloads_are_refused_and_leave_nothing()
    {
        foreach (var zip in new[]
        {
            Zip(("ffmpeg-9/bin/ffmpeg.exe", "main"), ("ffmpeg-9/LICENSE", "GPL")),
            Zip(("a/bin/ffmpeg.exe", "1"), ("b/bin/ffmpeg.exe", "2"), ("a/bin/ffprobe.exe", "1"), ("a/LICENSE", "1")),
            [1, 2, 3],
        })
        {
            var setup = Setup(zip);
            await Assert.ThrowsAsync<ConversionException>(() => Install(setup));
            Assert.Equal(["data"], Left());
        }

        // More than was announced.
        var large = new FfmpegSetup(Data, App, null, new FfmpegDownload(new Uri("https://example.invalid/x"), 10, new string('0', 64)), () => new Server(() => new ByteArrayContent(Good)), windows: true);
        await Assert.ThrowsAsync<ConversionException>(() => Install(large));
        var offline = Setup(Good, server: new Server(() => new ByteArrayContent([]), HttpStatusCode.NotFound));
        Assert.Contains("internet", (await Assert.ThrowsAsync<ConversionException>(() => Install(offline))).Message, StringComparison.Ordinal);
        Assert.Equal(["data"], Left());
    }

    [Fact]
    public async Task Can_be_stopped_while_downloading()
    {
        using var stuck = new Stuck();
        using var stop = new CancellationTokenSource();
        var setup = Setup(Good, server: new Server(() => new StreamContent(stuck)));
        var running = Install(setup, ct: stop.Token);
        await stuck.Waiting.Task.WaitAsync(TestContext.Current.CancellationToken);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.Equal(["data"], Left());
    }

    [Fact]
    public void Its_own_copy_comes_before_the_app_folder_and_path()
    {
        string Put(string folder, bool both = true)
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "ffmpeg" + Exe), "x");
            if (both)
            {
                File.WriteAllText(Path.Combine(folder, "ffprobe" + Exe), "x");
            }

            return folder;
        }

        FfmpegSetup New(string? path) => new(Data, App, path);
        var half = Put(Path.Combine(_folder, "half"), both: false);
        var onPath = Put(Path.Combine(_folder, "tools"));
        var path = string.Join(Path.PathSeparator, "relative", ".", half, onPath);
        Assert.NotNull(New(half).Needed);
        Assert.Equal(Path.Combine(onPath, "ffmpeg" + Exe), New(path).Find()!.Ffmpeg);
        Assert.Equal(Path.Combine(Put(App), "ffprobe" + Exe), New(path).Find()!.Ffprobe);
        Assert.Equal(Path.Combine(Put(Path.Combine(Data, "ffmpeg")), "ffmpeg" + Exe), New(path).Find()!.Ffmpeg);
    }

    [Theory]
    [InlineData("ID=ubuntu\nID_LIKE=debian", "sudo apt install ffmpeg")]
    [InlineData("ID=\"fedora\"", "sudo dnf install ffmpeg")]
    [InlineData("ID=manjaro\nID_LIKE=arch", "sudo pacman -S ffmpeg")]
    [InlineData("ID=opensuse-tumbleweed\nID_LIKE=\"opensuse suse\"", "sudo zypper install ffmpeg")]
    public void Linux_is_told_which_package_to_install(string release, string command)
    {
        var needed = new FfmpegSetup(Data, App, null, windows: false, osRelease: release).Needed!;
        Assert.Null(needed.InstallAsync);
        Assert.EndsWith(command, needed.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void The_real_download_is_one_fixed_release()
    {
        Assert.StartsWith("https://github.com/GyanD/codexffmpeg/releases/download/", FfmpegSetup.Pinned.Url.AbsoluteUri, StringComparison.Ordinal);
        Assert.Matches("^[0-9a-f]{64}$", FfmpegSetup.Pinned.Sha256);
    }
}
