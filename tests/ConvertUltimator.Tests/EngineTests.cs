using ConvertUltimator.Core;
using ConvertUltimator.Core.Engine;
using ConvertUltimator.Core.Formats;

namespace ConvertUltimator.Tests;

public sealed class EngineTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("cu-test-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    /// <summary>Writes files of the given size, or throws.</summary>
    private sealed class Fake(int files = 1, int size = 10, Exception? error = null) : IConverter
    {
        private int _running;

        public int Peak { get; private set; }

        public string Id => "fake";

        public int MaxParallel => 3;

        public EngineSetup? NeedsSetup { get; init; }

        public int Score(FileFormat from, FileFormat to, ConvertOptions options) => 1;

        public async Task<ConversionOutput> ConvertAsync(ConversionRequest request, IProgress<double> progress, CancellationToken ct)
        {
            lock (this)
            {
                Peak = Math.Max(Peak, ++_running);
            }

            progress.Report(0.5);
            await Task.Delay(20, ct);
            Interlocked.Decrement(ref _running);
            if (error is not null)
            {
                throw error;
            }

            var made = Enumerable.Range(0, files).Select(i => files == 1 ? request.Output : Path.Combine(request.WorkFolder, $"{i}{request.To.Extension}")).ToList();
            made.ForEach(p => File.WriteAllBytes(p, new byte[size]));
            return new ConversionOutput(made);
        }
    }

    private string Make(string name, int size = 100)
    {
        var path = Path.Combine(_folder, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[size]);
        return path;
    }

    private async Task<Dictionary<string, JobReport>> Run(IConverter converter, string[] paths, string? to, ConvertOptions? options = null, string? output = null, CancellationTokenSource? stop = null)
    {
        var temp = Path.Combine(_folder, ".temp");
        var last = new Dictionary<string, JobReport>();
        await new ConversionEngine([converter], NullAppLog.Instance, temp).RunAsync(
            FileCollector.Collect(paths, ct: CancellationToken.None).Files, to is null ? null : FileFormats.Get(to), options ?? new ConvertOptions(), new OutputPlace(output), r =>
            {
                lock (last)
                {
                    last[Path.GetFileName(r.File.Path)] = r;
                }
            }, stop?.Token ?? TestContext.Current.CancellationToken);
        Assert.False(Directory.Exists(temp) && Directory.EnumerateFileSystemEntries(temp).Any(), "Temporary files are left.");
        return last;
    }

    [Fact]
    public async Task Never_overwrites_and_keeps_the_original()
    {
        var photo = Make("a.png");
        var taken = Make("a.jpg", 7);
        var last = await Run(new Fake(), [photo], "jpg");
        Assert.Equal((JobStage.Done, Path.Combine(_folder, "a (2).jpg")), (last["a.png"].Stage, last["a.png"].Output));
        Assert.Equal((100, 7), (new FileInfo(photo).Length, new FileInfo(taken).Length));
    }

    [Fact]
    public async Task Same_names_from_a_folder_get_their_own_places()
    {
        Make("in/a.png");
        Make("in/a.bmp");
        Make("in/deep/a.png");
        Make("in/notes.xyz");
        var output = Path.Combine(_folder, "out");
        await Run(new Fake(), [Path.Combine(_folder, "in")], "jpg", output: output);
        Assert.Equal(["a (2).jpg", "a.jpg", Path.Combine("deep", "a.jpg")], Directory.GetFiles(output, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(output, f)).Order(StringComparer.Ordinal));
        Assert.Equal(1, FileCollector.Collect([Path.Combine(_folder, "in")], ct: TestContext.Current.CancellationToken).Unknown);
    }

    [Fact]
    public async Task Pages_go_into_a_folder_in_order()
    {
        var last = await Run(new Fake(files: 11), [Make("book.pdf")], "png");
        var folder = Path.Combine(_folder, "book");
        Assert.Equal(folder, last["book.pdf"].Output);
        Assert.True(File.Exists(Path.Combine(folder, "book 01.png")) && File.Exists(Path.Combine(folder, "book 11.png")));
    }

    [Theory]
    [InlineData(99, JobStage.Done)]
    [InlineData(100, JobStage.AlreadySmall)]
    public async Task Compressing_only_saves_something_smaller(int size, JobStage expected)
    {
        var last = await Run(new Fake(size: size), [Make("a.jpg")], null, new ConvertOptions(Compress: true));
        Assert.Equal(expected, last["a.jpg"].Stage);
        Assert.Equal(expected == JobStage.Done, File.Exists(Path.Combine(_folder, "a (smaller).jpg")));
    }

    [Fact]
    public async Task One_bad_file_does_not_stop_the_rest_and_says_why()
    {
        var bad = await Run(new Fake(error: new ConversionException("It has a password.")), [Make("a.pdf"), Make("b.pdf")], "docx");
        Assert.All(bad.Values, r => Assert.Equal((JobStage.Failed, "It has a password."), (r.Stage, r.Message)));
        var damaged = await Run(new Fake(error: new InvalidOperationException("internal detail")), [Make("c.pdf")], "docx");
        Assert.DoesNotContain("internal", damaged["c.pdf"].Message);
    }

    [Fact]
    public async Task Works_in_parallel_up_to_the_limit_and_merges_into_one()
    {
        var fake = new Fake();
        var files = Enumerable.Range(0, 12).Select(i => Make($"{i}.png")).ToArray();
        await Run(fake, files, "jpg");
        Assert.Equal(3, fake.Peak);
        var last = await Run(new Fake(), files, "pdf", new ConvertOptions(MergeIntoOne: true));
        Assert.Single(last.Values.Select(r => r.Output).Distinct());
    }

    [Fact]
    public void Only_old_folders_of_its_own_are_tidied()
    {
        var old = Directory.CreateDirectory(Path.Combine(_folder, Guid.NewGuid().ToString("N"))).FullName;
        var fresh = Directory.CreateDirectory(Path.Combine(_folder, Guid.NewGuid().ToString("N"))).FullName;
        var other = Directory.CreateDirectory(Path.Combine(_folder, "something else")).FullName;
        Directory.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-2));
        Directory.SetLastWriteTimeUtc(other, DateTime.UtcNow.AddDays(-2));
        new ConversionEngine([], NullAppLog.Instance, _folder).RemoveAbandoned();
        Assert.Equal((false, true, true), (Directory.Exists(old), Directory.Exists(fresh), Directory.Exists(other)));
    }

    [Fact]
    public async Task Stopping_leaves_nothing_behind()
    {
        using var stop = new CancellationTokenSource();
        await stop.CancelAsync();
        var last = await Run(new Fake(), [Make("a.png")], "jpg", stop: stop);
        Assert.Equal(JobStage.Stopped, last["a.png"].Stage);
        Assert.False(File.Exists(Path.Combine(_folder, "a.jpg")));
    }
}
