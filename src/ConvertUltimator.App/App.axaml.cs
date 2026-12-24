using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Avalonia.Threading;
using ConvertUltimator.App.Branding;
using ConvertUltimator.App.Controls;
using ConvertUltimator.App.Services;
using ConvertUltimator.App.Services.Demo;
using ConvertUltimator.App.Settings;
using ConvertUltimator.App.ViewModels;
using ConvertUltimator.App.Views;
using ConvertUltimator.Core.Engine;

namespace ConvertUltimator.App;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            base.OnFrameworkInitializationCompleted();
            return;
        }

        var options = Program.Options;
        if (options.RenderIconDirectory is { } iconDir)
        {
            IconExporter.Export(iconDir);
            if (options.IconSheetPath is { } sheet)
            {
                IconExporter.WriteContactSheet(sheet);
            }

            Console.WriteLine("icon.ico sizes: " + string.Join(", ", IconExporter.ReadIcoSizes(Path.Combine(iconDir, "icon.ico"))));
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            desktop.Startup += (_, _) => Dispatcher.UIThread.Post(() => desktop.Shutdown(0));
            base.OnFrameworkInitializationCompleted();
            return;
        }

        var log = new FileAppLog();
        log.Info($"Convert Ultimator starting ({(options.Demo ? "demo" : "live")}){(options.IsScreenshot ? ", screenshot mode" : string.Empty)}");

        // Demo and screenshots leave the user's settings alone, and always look the same.
        var store = new SettingsStore(AppPaths.SettingsFile, log, readOnly: options.IsScreenshot || options.Demo || options.TimingPath is not null);
        var engine = new ConversionEngine(Converters.Create(options.Demo, log), log);
        var vm = new MainViewModel(engine, log, store, options.Demo, Every);
        ApplyTheme(options.Theme ?? ToVariant(vm.Theme));
        vm.ThemeChanged += t => ApplyTheme(ToVariant(t));

        var thumbnails = Thumbnail.Source = new Thumbnails(log);
        var window = new MainWindow(vm);
        vm.OpenUrl = async url => await window.Launcher.LaunchUriAsync(new Uri(url));
        vm.OpenPath = path => SystemActions.Open(path, log);
        vm.ShowFile = path => SystemActions.Show(path, log);

        void ApplyTextSize() => window.SetTextSize(options.TextSize ?? vm.TextSize ?? (options.IsScreenshot ? 100 : SystemActions.OsTextSize()));
        ApplyTextSize();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.TextSize))
            {
                ApplyTextSize();
            }
        };
        if (options.Size is { } size)
        {
            (window.Width, window.Height) = (size.Width, size.Height);
        }

        desktop.MainWindow = window;
        var demo = options.Demo ? new DemoFiles() : null;
        desktop.Exit += (_, _) =>
        {
            thumbnails.Dispose();
            demo?.Dispose();

            // Off this thread, which no longer runs the messages an await would need.
            Task.Run(async () => await engine.DisposeAsync()).Wait(TimeSpan.FromSeconds(5));
        };

        window.Opened += async (_, _) =>
        {
            if (options.IsScreenshot)
            {
                await ScreenshotRunner.RunAsync(window, vm, options, demo, desktop);
            }
            else if (options.TimingPath is { } timing)
            {
                await Timing.RunAsync(window, vm, options.Files, timing, desktop);
            }
            else
            {
                demo?.Create();
                await vm.AddAsync(demo?.Paths ?? options.Files);
            }
        };

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>About ten times a second: often enough to look alive, rare enough to cost nothing.</summary>
    private static IDisposable Every(Action tick)
    {
        var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Background, (_, _) => tick());
        timer.Start();
        return new Stopper(timer);
    }

    private void ApplyTheme(ThemeVariant variant) => RequestedThemeVariant = variant;

    private static ThemeVariant ToVariant(ThemePreference preference) => preference switch
    {
        ThemePreference.Light => ThemeVariant.Light,
        ThemePreference.Dark => ThemeVariant.Dark,
        _ => ThemeVariant.Default,
    };

    private sealed class Stopper(DispatcherTimer timer) : IDisposable
    {
        public void Dispose() => timer.Stop();
    }
}
