using System.Buffers.Binary;
using ConvertUltimator.App.Batch;
using ConvertUltimator.App.Controls;
using ConvertUltimator.App.Services;
using ConvertUltimator.App.Services.Demo;
using ConvertUltimator.App.Settings;
using ConvertUltimator.App.ViewModels;
using ConvertUltimator.Core;
using ConvertUltimator.Core.Engine;
using ConvertUltimator.Core.Formats;
using ImageMagick;

namespace ConvertUltimator.Tests;

/// <summary>The view models behind the window, with converters that only pretend.</summary>
public sealed class WindowTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("cu-window-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string Make(string name, int size = 1000)
    {
        var path = Path.Combine(_folder, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[size]);
        return path;
    }

    private SettingsStore Store => new(Path.Combine(_folder, "settings", "settings.json"), NullAppLog.Instance);

    private MainViewModel Window(IReadOnlyList<IConverter>? converters = null) =>
        new(new ConversionEngine(converters ?? DemoConverter.CreateSet(speed: 100), NullAppLog.Instance, Path.Combine(_folder, "temp")), NullAppLog.Instance, Store);

    private static LaneViewModel Lane(MainViewModel vm, FileKind kind) => vm.Lanes.Single(l => l.Kind == kind);

    /// <summary>Waits at every file until it is let go, and counts how often each was asked for.</summary>
    private sealed class Gate : IConverter
    {
        public SemaphoreSlim Open { get; } = new(0);

        public List<string> Asked { get; } = [];

        public Func<string, bool> Fails { get; set; } = _ => false;

        public string Id => "gate";

        public int MaxParallel => 2;

        public EngineSetup? NeedsSetup => null;

        public int Score(FileFormat from, FileFormat to, ConvertOptions options) => 1;

        public async Task<ConversionOutput> ConvertAsync(ConversionRequest request, IProgress<double> progress, CancellationToken ct)
        {
            var name = Path.GetFileName(request.Input);
            lock (Asked)
            {
                Asked.Add(name);
            }

            await Open.WaitAsync(ct);
            if (Fails(name))
            {
                throw new ConversionException("The file is damaged.");
            }

            await File.WriteAllBytesAsync(request.Output, new byte[10], ct);
            return new ConversionOutput([request.Output]);
        }
    }

    [Fact]
    public async Task Mixed_files_are_grouped_by_kind_and_each_gets_a_sensible_format()
    {
        var vm = Window();
        await vm.AddAsync([Make("a.png"), Make("b.heic"), Make("c.mov"), Make("d.wav"), Make("e.txt"), Make("f.unknown")]);

        Assert.Equal([(FileKind.Images, "jpg", 2), (FileKind.Video, "mp4", 1), (FileKind.Audio, "mp3", 1), (FileKind.Documents, "pdf", 1)],
            vm.Lanes.Select(l => (l.Kind, l.Target!.Id, l.All.Count)));
        Assert.Equal("Convert 5 files", vm.PrimaryText);
        Assert.Equal("1 file was left out because its format isn't known.", vm.Note);
        Assert.Single(vm.Lanes, l => l.IsExpanded);
    }

    [Fact]
    public async Task A_kind_without_a_common_format_is_split()
    {
        var vm = Window();
        await vm.AddAsync([Make("a.csv"), Make("b.pdf"), Make("c.md")]);

        // Nothing here can become the same thing except by luck, so every lane must offer something real.
        Assert.All(vm.Lanes, l => Assert.NotEmpty(l.Targets));
        Assert.All(vm.Lanes, l => Assert.All(l.All, r => Assert.Contains(r.Decision.Verdict, new[] { Verdict.Ready, Verdict.NeedsSetup, Verdict.Already })));
        Assert.Equal(3, vm.Lanes.Sum(l => l.All.Count));
    }

    [Fact]
    public async Task The_same_file_is_only_added_once()
    {
        var vm = Window();
        var a = Make("in/a.png");
        await Task.WhenAll(vm.AddAsync([a]), vm.AddAsync([Path.Combine(_folder, "in")]), vm.AddAsync([a]));
        Assert.Single(vm.Rows);
        Assert.Equal("These files are already in the list.", vm.Note);
        Assert.False(vm.IsScanning);

        vm.Remove(vm.Rows.ToList());
        Assert.True(vm.IsEmpty);
        await vm.AddAsync([a]);
        Assert.Single(vm.Rows);
    }

    [Fact]
    public async Task Files_that_already_have_the_format_are_left_alone()
    {
        var vm = Window();
        await vm.AddAsync([Make("a.jpg"), Make("b.png")]);
        Assert.Equal("Convert 1 file", vm.PrimaryText);
        Assert.Equal("1 more already has the right format", vm.DetailText);

        // Removing details changes the file, so now it is worked on as well.
        vm.Options.RemoveDetails = true;
        Assert.Equal("Convert 2 files", vm.PrimaryText);
    }

    [Fact]
    public async Task The_format_list_shows_popular_ones_first_and_can_be_searched()
    {
        var vm = Window();
        await vm.AddAsync([Make("a.png"), Make("b.heic")]);
        var lane = vm.Lanes[0];
        var picker = lane.Picker;
        picker.IsOpen = true;
        Assert.Equal("Popular", picker.Items[0].Label);
        Assert.Equal("JPG", picker.Highlighted!.Label);
        Assert.DoesNotContain(picker.Items, i => i.Format is { CanWrite: false } or { Group: FormatGroup.Video });

        picker.Query = ".jpeg";
        Assert.Equal("JPG", picker.Highlighted!.Label);
        picker.Query = "webp";
        picker.Choose(picker.Highlighted);
        Assert.Equal(("webp", false), (lane.Target!.Id, picker.IsOpen));

        picker.IsOpen = true;
        picker.Query = "zzz";
        Assert.True(picker.IsEmpty);

        // Remembered for the next time.
        Assert.Equal("webp", Store.Load().Targets[FileKind.Images]);
    }

    [Fact]
    public async Task Compress_keeps_the_format_and_resize_only_takes_images()
    {
        var vm = Window();
        await vm.AddAsync([Make("a.png"), Make("b.heic"), Make("c.mp4")]);
        vm.Options.Job = Job.Compress;
        Assert.Equal("Compress 3 files", vm.PrimaryText);
        Assert.Null(Lane(vm, FileKind.Images).Target);

        // A photo from an iPhone can only be read, so it becomes a JPG.
        Assert.Equal(["png", "jpg"], Lane(vm, FileKind.Images).All.OrderBy(r => r.Name).Select(r => r.Decision.To!.Id));

        vm.Options.Job = Job.Resize;
        Assert.Equal("Resize 2 images", vm.PrimaryText);
        Assert.True(Lane(vm, FileKind.Video).IsIdle);
    }

    [Fact]
    public async Task Ten_thousand_reports_cost_one_update_for_each_file()
    {
        var file = new SourceFile(Make("a.png"), FileFormats.Get("png"), 1000);
        var others = Enumerable.Range(0, 99).Select(i => file with { Path = $"{file.Path}{i}" }).Append(file).ToList();
        var pump = new ReportPump();
        await Task.WhenAll(others.Select(f => Task.Run(() =>
        {
            for (var i = 1; i <= 100; i++)
            {
                pump.Post(new JobReport(f, JobStage.Running, i / 100.0));
            }

            pump.Post(new JobReport(f, JobStage.Done, 1));

            // Late progress must not reopen it.
            pump.Post(new JobReport(f, JobStage.Running, 0.5));
        }, TestContext.Current.CancellationToken)));

        var drained = pump.Drain();
        Assert.Equal(100, drained.Count);
        Assert.All(drained, r => Assert.Equal(JobStage.Done, r.Stage));
        Assert.Empty(pump.Drain());
    }

    [Fact]
    public async Task Ten_thousand_files_are_planned_and_shown_quickly()
    {
        Directory.CreateDirectory(Path.Combine(_folder, "many"));
        for (var i = 0; i < 10_000; i++)
        {
            await File.WriteAllBytesAsync(Path.Combine(_folder, "many", $"{i}.png"), [1], TestContext.Current.CancellationToken);
        }

        var vm = Window();
        await vm.AddAsync([Path.Combine(_folder, "many")]);
        var changes = 0;
        vm.Lanes[0].Rows.CollectionChanged += (_, _) => changes++;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        vm.Options.Job = Job.Compress;
        clock.Stop();
        Assert.Equal("Compress 10,000 files", vm.PrimaryText.Replace(vm.PrimaryText.First(c => !char.IsAsciiLetterOrDigit(c) && c != ' '), ','));

        // Never one event for each file. The limit is generous, because other work may share the machine.
        Assert.InRange(changes, 0, 3);
        Assert.InRange(clock.ElapsedMilliseconds, 0, 10_000);
    }

    [Fact]
    public async Task Done_shows_what_was_saved_and_only_the_failed_ones_are_tried_again()
    {
        var gate = new Gate { Fails = n => n.StartsWith("bad", StringComparison.Ordinal) };
        gate.Open.Release(100);
        var vm = Window([gate]);
        await vm.AddAsync([Make("a.png"), Make("b.png"), Make("bad.png")]);
        await vm.StartAsync();

        Assert.Equal((AppPhase.Done, 2, 1), (vm.Phase, vm.Totals.Done, vm.Totals.Failed));
        Assert.Equal((2000L, 20L), (vm.Totals.Before, vm.Totals.After));
        Assert.Equal("2 files converted, 1 failed", vm.StatusText);
        Assert.Equal("Open folder", vm.PrimaryText);
        vm.ShowOnlyFailed = true;
        Assert.Equal(["bad.png"], vm.Lanes[0].Rows.Select(r => r.Name));
        Assert.Equal("The file is damaged.", vm.Lanes[0].Rows[0].Caption);

        gate.Asked.Clear();
        gate.Fails = _ => false;
        await vm.RetryAsync();
        Assert.Equal(["bad.png"], gate.Asked);
        Assert.Equal((3, 0), (vm.Totals.Done, vm.Totals.Failed));
        Assert.All(vm.Rows, r => Assert.Equal(1000, new FileInfo(r.File.Path).Length));
    }

    [Fact]
    public async Task Stop_keeps_what_is_done_and_the_rest_can_go_on()
    {
        var gate = new Gate();
        var vm = Window([gate]);
        await vm.AddAsync([.. Enumerable.Range(0, 20).Select(i => Make($"{i}.png"))]);
        var run = vm.StartAsync();
        Assert.True(vm.IsRunning);
        gate.Open.Release(3);
        while (vm.Totals.Done < 3)
        {
            vm.Tick();
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }

        vm.Stop();
        await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal((3, 17), (vm.Totals.Done, vm.Totals.Stopped));
        Assert.Equal("Convert 17 files", vm.PrimaryText);

        gate.Open.Release(100);
        await vm.StartAsync();
        Assert.Equal((20, 0), (vm.Totals.Done, vm.Totals.Pending));
        Assert.Equal(20, Directory.GetFiles(_folder, "*.jpg").Length);
    }

    [Fact]
    public async Task A_missing_program_is_offered_and_never_set_up_by_itself()
    {
        var vm = Window();
        await vm.AddAsync([Make("a.docx"), Make("b.txt")]);
        var offer = Assert.Single(vm.Offers);
        Assert.Equal(("LibreOffice", 1, "Set up LibreOffice"), (offer.Name, offer.Files, offer.ButtonText));
        Assert.Contains("about 350 MB", offer.Text, StringComparison.Ordinal);
        Assert.Equal("Convert 1 file", vm.PrimaryText);

        await vm.StartAsync();
        Assert.Equal((1, 1), (vm.Totals.Done, vm.Totals.Setup));
        Assert.Single(vm.Offers);

        await offer.InstallAsync();
        Assert.Empty(vm.Offers);
        await vm.StartAsync();
        Assert.Equal(2, vm.Totals.Done);
    }

    [Fact]
    public async Task A_failed_set_up_says_why_and_can_be_repeated()
    {
        var tries = 0;
        var setup = new EngineSetup("Tool", "needed for this", "1 MB", "https://example.org", (_, _) => ++tries == 1 ? throw new IOException("socket 10054") : Task.CompletedTask);
        var finished = 0;
        var offer = new SetupOffer(setup, NullAppLog.Instance, () => finished++, _ => { });
        await offer.InstallAsync();
        Assert.Equal(("Try again", true, "Tool could not be set up. Check your internet connection and try again."), (offer.ButtonText, offer.CanInstall, offer.Text));
        await offer.InstallAsync();
        Assert.Equal((false, 2), (offer.HasError, finished));
    }

    [Fact]
    public async Task Pictures_are_joined_into_one_pdf()
    {
        var vm = Window();
        await vm.AddAsync([Make("1.png"), Make("2.jpg"), Make("3.png")]);
        vm.Lanes[0].ChooseTarget(FileFormats.Get("pdf"));
        Assert.True(vm.Options.CanJoin);
        vm.Options.Join = true;
        Assert.Equal("Join 3 files into one PDF", vm.PrimaryText);
        await vm.StartAsync();
        Assert.Single(Directory.GetFiles(_folder, "*.pdf"));
        Assert.Equal((3, 3000L), (vm.Totals.Done, vm.Totals.Before));

        // The one result counts once.
        Assert.Equal(new FileInfo(Directory.GetFiles(_folder, "*.pdf")[0]).Length, vm.Totals.After);
    }

    [Fact]
    public void Work_for_one_converter_is_one_queue()
    {
        var planner = new BatchPlanner(new ConversionEngine(DemoConverter.CreateSet(), NullAppLog.Instance));
        SourceFile File(string name) => new(Make(name), FileFormats.Get(Path.GetExtension(name)[1..]), 1);
        var plan = planner.Plan([new([File("a.mov")], FileFormats.Get("mp4")), new([File("b.wav")], FileFormats.Get("mp3")), new([File("c.png")], FileFormats.Get("jpg"))], new BatchOptions(Job.Convert));
        Assert.Equal([1, 2], plan.Select(chain => chain.Count).Order());
    }

    [Fact]
    public async Task Nothing_starts_while_a_choice_is_missing()
    {
        var vm = Window();
        await vm.AddAsync([Make("a.png")]);
        vm.Options.UseFolder = true;
        Assert.Equal("Choose a folder to save in.", vm.DetailText);
        Assert.False(vm.PrimaryCommand.CanExecute(null));
        vm.Options.OutputFolder = Path.Combine(_folder, "out");
        Assert.True(vm.PrimaryCommand.CanExecute(null));
        vm.ScanText = "Looking";
        Assert.False(vm.PrimaryCommand.CanExecute(null));
        vm.ScanText = null;
        await vm.StartAsync();
        Assert.True(File.Exists(Path.Combine(_folder, "out", "a.jpg")));
    }

    [Fact]
    public void Every_kind_keeps_a_visible_part_of_the_tape()
    {
        var bands = Tape.Lay([1_000_000, 1, 1], 1_000_002, 400);
        Assert.All(bands, b => Assert.True(b.Width >= 6));
        Assert.Equal(400, bands[^1].Start + bands[^1].Width, 3);

        // Results of a third of the size take a third of the track.
        Assert.Equal(100, Tape.Lay([100], 300, 300)[0].Width, 3);
        Assert.Empty(Tape.Lay([], 1, 100));
    }

    [Fact]
    public void A_tiny_file_that_claims_to_be_huge_gets_no_preview()
    {
        // Only headers: 60,000 x 60,000 pixels in under a hundred bytes.
        byte[] tga = [0, 0, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x60, 0xEA, 0x60, 0xEA, 24, 0, 0, 0, 0];
        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        void Chunk(string name, byte[] data)
        {
            byte[] body = [.. System.Text.Encoding.ASCII.GetBytes(name), .. data];
            var (length, sum) = (new byte[4], new byte[4]);
            BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
            BinaryPrimitives.WriteUInt32BigEndian(sum, Crc(body));
            png.Write([.. length, .. body, .. sum]);
        }

        Chunk("IHDR", [0, 0, 0xEA, 0x60, 0, 0, 0xEA, 0x60, 8, 2, 0, 0, 0]);
        Chunk("IDAT", [0x78, 0x9C, 3, 0, 0, 0, 0, 1]);
        png.Position = 0;
        Assert.False(Thumbnails.IsSafe(png, FileFormats.Get("png")));
        Assert.False(Thumbnails.IsSafe(new MemoryStream(tga), FileFormats.Get("tga")));

        using var small = new MagickImage(MagickColors.Red, 10, 10);
        foreach (var (id, format) in new[] { ("png", MagickFormat.Png), ("jpg", MagickFormat.Jpeg), ("webp", MagickFormat.WebP), ("tiff", MagickFormat.Tiff), ("tga", MagickFormat.Tga) })
        {
            using var ok = new MemoryStream(small.ToByteArray(format));
            Assert.True(Thumbnails.IsSafe(ok, FileFormats.Get(id)), id);
            Assert.Equal(0, ok.Position);
        }

        // Named after another format than it has.
        Assert.True(Thumbnails.IsSafe(new MemoryStream(small.ToByteArray(MagickFormat.Jpeg)), FileFormats.Get("heic")));
        png.Position = 0;
        Assert.False(Thumbnails.IsSafe(png, FileFormats.Get("heic")));
    }

    private static uint Crc(byte[] data) => ~data.Aggregate(uint.MaxValue, (crc, b) =>
    {
        crc ^= b;
        for (var i = 0; i < 8; i++)
        {
            crc = (crc & 1) == 1 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
        }

        return crc;
    });

    [Fact]
    public void Settings_survive_and_a_broken_file_means_defaults()
    {
        var store = Store;
        store.Save(new AppSettings { Theme = ThemePreference.Dark, TextSize = 150, Targets = new Dictionary<FileKind, string> { [FileKind.Audio] = "flac" } });
        Assert.Equal((ThemePreference.Dark, 150, "flac"), (store.Load().Theme, store.Load().TextSize, store.Load().Targets[FileKind.Audio]));
        File.WriteAllText(Path.Combine(_folder, "settings", "settings.json"), "{ nonsense");
        Assert.Equal(ThemePreference.System, store.Load().Theme);
    }

    [Theory]
    [InlineData(null, "/home/a/.config/ConvertUltimator/settings.json")]
    [InlineData("relative", "/home/a/.config/ConvertUltimator/settings.json")]
    [InlineData("/cfg", "/cfg/ConvertUltimator/settings.json")]
    public void Linux_folders_follow_the_desktop_rules(string? config, string expected) =>
        Assert.Equal(expected, AppPathLayout.Resolve(false, n => n == "XDG_CONFIG_HOME" ? config : null, null, "/home/a", "/tmp", "a").SettingsFile);
}
