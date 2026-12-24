using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ConvertUltimator.App.Batch;
using ConvertUltimator.App.Services.Demo;
using ConvertUltimator.App.ViewModels;
using ConvertUltimator.App.Views;
using ConvertUltimator.Core.Formats;

namespace ConvertUltimator.App.Services;

/// <summary>
/// Drives the window into a state, renders it to a PNG and exits (--screenshot). Exit code 0 on
/// success, 2 if the watchdog fires, 3 if rendering fails.
/// </summary>
internal static class ScreenshotRunner
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(60);

    public static async Task RunAsync(MainWindow window, MainViewModel vm, AppOptions options, DemoFiles? demo, IClassicDesktopStyleApplicationLifetime desktop)
    {
        var watchdog = new DispatcherTimer(Watchdog, DispatcherPriority.Normal, (_, _) => desktop.Shutdown(2));
        watchdog.Start();
        try
        {
            // Without motion a picture can't catch something halfway.
            vm.ReduceMotion = true;
            await Task.Delay(200);
            demo?.Create();
            await DriveAsync(window, vm, options.ScreenshotState, demo?.Paths ?? options.Files);

            // Running is caught in the act; everything else gets time to settle and load its pictures.
            await (options.ScreenshotState == ScreenshotState.Running ? Task.Delay(60) : SettleAsync());
            Capture(window, options.ScreenshotPath!);

            // Ended properly, a run leaves nothing in the temporary folder.
            vm.Stop();
            while (vm.IsRunning)
            {
                await Task.Delay(20);
            }

            desktop.Shutdown(0);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Screenshot failed: {ex}");
            desktop.Shutdown(3);
        }
        finally
        {
            watchdog.Stop();
        }
    }

    /// <summary>Waits until everything is drawn and no preview has been loading for a while, also on a busy computer.</summary>
    private static async Task SettleAsync()
    {
        for (var calm = 0; calm < 8; calm++)
        {
            await Task.Delay(120);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            calm = Thumbnails.Busy > 0 ? -1 : calm;
        }
    }

    private static async Task DriveAsync(MainWindow window, MainViewModel vm, ScreenshotState state, IReadOnlyList<string> files)
    {
        if (state == ScreenshotState.Empty)
        {
            return;
        }

        if (state == ScreenshotState.Join)
        {
            await vm.AddAsync([.. files.Take(1)]);
            vm.Remove([.. vm.Rows.Where(r => r.File.Format.Group != FormatGroup.Image || r.Name.Contains("damaged", StringComparison.Ordinal))]);
            vm.Options.Join = true;
            vm.Lanes[0].ChooseTarget(FileFormats.Get("pdf"));
            return;
        }

        vm.Options.Job = state switch
        {
            ScreenshotState.Compress => Job.Compress,
            ScreenshotState.Resize => Job.Resize,
            _ => vm.Options.Job,
        };
        if (state == ScreenshotState.Scanning)
        {
            await vm.AddAsync(files);
            vm.ScanText = "Looking through Holiday videos";
            return;
        }

        await vm.AddAsync(files);
        LaneViewModel Lane(FileKind kind) => vm.Lanes.First(l => l.Kind == kind);
        switch (state)
        {
            case ScreenshotState.Compress:
                vm.Options.UseTargetSize = true;
                break;
            case ScreenshotState.Advanced:
                window.UpdateLayout();
                vm.Options.ExactQuality = 73;
                window.GetVisualDescendants().OfType<Expander>().First().IsExpanded = true;
                break;
            case ScreenshotState.Picker or ScreenshotState.PickerSearch:
                await Task.Delay(700);
                Lane(FileKind.Images).Picker.IsOpen = true;
                Lane(FileKind.Images).Picker.Query = state == ScreenshotState.PickerSearch ? "we" : string.Empty;
                break;
            case ScreenshotState.Setup:
                Lane(FileKind.Documents).ToggleCommand.Execute(null);
                _ = vm.Offers[0].InstallAsync();
                await Task.Delay(1400);
                break;
            case ScreenshotState.Settings:
                vm.IsSettingsOpen = true;
                break;
            case ScreenshotState.Options:
                vm.IsOptionsOpen = true;
                break;
            case ScreenshotState.Drop:
                window.ShowDropSign();
                break;
            case ScreenshotState.Running or ScreenshotState.Stopped:
                // Let the pictures load first.
                await SettleAsync();
                var run = vm.StartAsync();
                while (vm.Totals.Finished < 27 && !run.IsCompleted)
                {
                    await Task.Delay(20);
                }

                if (state == ScreenshotState.Stopped)
                {
                    vm.Stop();
                    await run;
                }

                break;
            case ScreenshotState.Done or ScreenshotState.Failed:
                await vm.Offers[0].InstallAsync();
                await vm.StartAsync();
                vm.ShowOnlyFailed = state == ScreenshotState.Failed;
                break;
        }
    }

    private static void Capture(Window window, string path)
    {
        var size = new PixelSize((int)Math.Round(window.ClientSize.Width), (int)Math.Round(window.ClientSize.Height));
        using var bitmap = new RenderTargetBitmap(size, new Vector(96, 96));

        // The root above the window's content also holds the layer that popups are drawn in.
        bitmap.Render(window.GetVisualAncestors().LastOrDefault() ?? window);
        var full = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        bitmap.Save(full, PngBitmapEncoderOptions.Default);
    }
}
