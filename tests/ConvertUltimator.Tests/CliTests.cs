using System.Text.Json;
using ConvertUltimator.App.Batch;
using ConvertUltimator.App.Cli;
using ConvertUltimator.App.Services.Demo;
using ConvertUltimator.Core;
using ConvertUltimator.Core.Engine;
using ConvertUltimator.Core.Formats;

namespace ConvertUltimator.Tests;

public sealed class CliTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("cu-cli-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string Make(string name, int size = 1000)
    {
        var path = Path.Combine(_folder, name);
        File.WriteAllBytes(path, new byte[size]);
        return path;
    }

    private async Task<(int Code, string Out, string Error)> Run(CancellationToken? ct, IReadOnlyList<IConverter>? converters, params string[] args)
    {
        var (output, error) = (new StringWriter(), new StringWriter());
        var code = await CliApp.RunAsync(args, _ => new ConversionEngine(converters ?? DemoConverter.CreateSet(speed: 100), NullAppLog.Instance, Path.Combine(_folder, "temp")), output, error, ct ?? TestContext.Current.CancellationToken);
        return (code, output.ToString(), error.ToString());
    }

    private Task<(int Code, string Out, string Error)> Run(params string[] args) => Run(null, null, args);

    [Fact]
    public void Options_are_understood_in_any_order()
    {
        var a = CliArguments.Parse(Job.Convert, ["--fill", "a.png", "--to=webp", "--quality", "80", "--max-size", "1.5MB", "--resize", "1920x1080", "--strip", "--", "-b.png"]);
        Assert.Null(a.Error);
        Assert.Equal(["a.png", "-b.png"], a.Paths);
        Assert.Equal(new BatchOptions(Job.Convert, 80, 1_572_864, ResizeMode.Fill, 1920, 1080, true), a.Options);
        Assert.Equal("webp", Assert.Single(a.To).Id);
    }

    [Theory]
    [InlineData("50%", ResizeMode.Percent, 50, 0)]
    [InlineData("1920x", ResizeMode.Fit, 1920, 0)]
    [InlineData("x1080", ResizeMode.Fit, 0, 1080)]
    public void Sizes_are_understood(string text, ResizeMode mode, int width, int height)
    {
        Assert.True(CliArguments.TryParseResize(text, out var m, out var w, out var h));
        Assert.Equal((mode, width, height), (m, w, h));
    }

    [Theory]
    [InlineData("--to", "webp")]
    [InlineData("a.png")]
    [InlineData("a.png", "--to", "nonsense")]
    [InlineData("a.png", "--to", "heic")]
    [InlineData("a.png", "--to", "webp", "--quality", "0")]
    [InlineData("a.png", "--to", "webp", "--max-size", "big")]
    [InlineData("a.png", "--to", "webp", "--resize", "x")]
    [InlineData("a.png", "--to", "webp", "--resize", "50%", "--fill")]
    [InlineData("a.png", "--to", "webp", "--merge")]
    [InlineData("a.png", "--to", "webp", "--wrong")]
    public void Wrong_use_is_explained(params string[] args) => Assert.NotNull(CliArguments.Parse(Job.Convert, args).Error);

    [Fact]
    public async Task Wrong_use_ends_with_2()
    {
        Assert.Equal(2, (await Run("convert")).Code);
        Assert.Equal(2, (await Run("convert", Path.Combine(_folder, "none.png"), "--to", "jpg")).Code);
        Assert.Equal(2, (await Run("resize", Make("a.png"))).Code);
        Assert.Equal(2, (await Run("formats", "nonsense")).Code);
    }

    [Fact]
    public async Task Json_is_the_only_thing_on_the_output()
    {
        var (code, text, _) = await Run("convert", Make("a.png"), Make("damaged.png"), Make("b.jpg"), "--to", "jpg", "--json");
        Assert.Equal(CliApp.SomeFailed, code);
        var json = JsonDocument.Parse(text).RootElement;
        Assert.Equal((1, 1, 1), (json.GetProperty("done").GetInt32(), json.GetProperty("failed").GetInt32(), json.GetProperty("skipped").GetInt32()));
        Assert.Equal(["done", "failed", "skipped"], json.GetProperty("files").EnumerateArray().Select(f => f.GetProperty("result").GetString()).Order());
    }

    [Fact]
    public async Task Each_file_gets_the_first_format_that_fits()
    {
        var output = Path.Combine(_folder, "out");
        var (code, _, _) = await Run("convert", Make("a.png"), Make("b.mov"), "--to", "webp,mp4", "--out", output);
        Assert.Equal(0, code);
        Assert.Equal(["a.webp", "b.mp4"], Directory.GetFiles(output).Select(Path.GetFileName).Order());
    }

    [Fact]
    public async Task A_missing_program_ends_with_3_and_can_be_set_up()
    {
        var file = Make("a.docx");
        var (code, _, error) = await Run("convert", file, "--to", "pdf");
        Assert.Equal(CliApp.SetupNeeded, code);
        Assert.Contains("Add --setup to set it up", error, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(_folder, "a.pdf")));

        Assert.Equal(0, (await Run("convert", file, "--to", "pdf", "--setup")).Code);
        Assert.True(File.Exists(Path.Combine(_folder, "a.pdf")));
    }

    [Fact]
    public async Task Merging_needs_files_that_go_together()
    {
        var (a, b, pdf) = (Make("a.png"), Make("b.jpg"), Make("c.pdf"));
        var (code, _, error) = await Run("convert", a, pdf, "--to", "pdf", "--merge");
        Assert.Equal(CliApp.SomeFailed, code);
        Assert.Contains("can't be joined into one PDF together", error, StringComparison.Ordinal);

        Assert.Equal(0, (await Run("convert", a, b, "--to", "pdf", "--merge")).Code);
        Assert.Equal(2, Directory.GetFiles(_folder, "*.pdf").Length);
    }

    [Fact]
    public async Task Stopping_ends_with_130_and_leaves_no_halves()
    {
        using var stop = new CancellationTokenSource(150);
        var files = Enumerable.Range(0, 40).Select(i => Make($"{i}.png")).ToArray();
        var (code, _, _) = await Run(stop.Token, DemoConverter.CreateSet(), ["convert", .. files, "--to", "jpg"]);
        Assert.Equal(CliApp.StoppedByUser, code);
        Assert.True(Directory.GetFiles(_folder, "*.jpg").Length < 40);
        Assert.False(Directory.Exists(Path.Combine(_folder, "temp")) && Directory.EnumerateFileSystemEntries(Path.Combine(_folder, "temp")).Any());
    }

    [Fact]
    public async Task Formats_says_what_one_can_become()
    {
        var (code, text, _) = await Run("formats", "heic", "--json");
        Assert.Equal(0, code);
        var to = JsonDocument.Parse(text).RootElement[0].GetProperty("to").EnumerateArray().Select(t => t.GetString()).ToList();
        Assert.Contains("jpg", to);
        Assert.DoesNotContain("heic", to);
        Assert.Contains("Images", (await Run("formats")).Out, StringComparison.Ordinal);
    }
}
