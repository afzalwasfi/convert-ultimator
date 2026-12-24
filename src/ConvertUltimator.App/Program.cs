using System.Text;
using Avalonia;
using Avalonia.Media;
using ConvertUltimator.App.Cli;
using ConvertUltimator.App.Services;
using ConvertUltimator.Core.Engine;

namespace ConvertUltimator.App;

internal static class Program
{
    public static AppOptions Options { get; private set; } = new();

    // Don't touch Avalonia or anything that needs a SynchronizationContext before the app starts.
    [STAThread]
    public static int Main(string[] args)
    {
        if (CliApp.IsCommand(args))
        {
            return RunCommand(args);
        }

        Options = AppOptions.Parse(args);
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    private static int RunCommand(string[] args)
    {
        CliApp.AttachConsole();
        using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        using var error = new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true };
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            // The first Ctrl+C ends the running files cleanly; a second one ends the process.
            if (!stop.IsCancellationRequested)
            {
                e.Cancel = true;
                stop.Cancel();
            }
        };
        return CliApp.RunAsync(args, CreateEngine, output, error, stop.Token).GetAwaiter().GetResult();
    }

    private static ConversionEngine CreateEngine(bool demo)
    {
        var log = new FileAppLog();
        return new ConversionEngine(Converters.Create(demo, log), log);
    }

    // Also used by the visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
#if DEBUG
            .WithDeveloperTools()
#endif
            .With(new FontManagerOptions { DefaultFamilyName = "avares://ConvertUltimator/Assets/Fonts#IBM Plex Sans" })
            .LogToTrace();
}
