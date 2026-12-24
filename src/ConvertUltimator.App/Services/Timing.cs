using System.Diagnostics;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using ConvertUltimator.App.ViewModels;

namespace ConvertUltimator.App.Services;

/// <summary>Measures the start and the adding of files in the real window (hidden flag --timing).</summary>
internal static class Timing
{
    public static async Task RunAsync(Window window, MainViewModel vm, IReadOnlyList<string> files, string path, IClassicDesktopStyleApplicationLifetime desktop)
    {
        // Loaded priority comes after the first layout and drawing.
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        var started = (DateTime.Now - Process.GetCurrentProcess().StartTime).TotalMilliseconds;
        var clock = Stopwatch.StartNew();

        // The longest time the window could not answer while files were being added.
        double longest = 0, last = 0;
        var beat = new DispatcherTimer(TimeSpan.FromMilliseconds(5), DispatcherPriority.Input, (_, _) =>
        {
            var now = clock.Elapsed.TotalMilliseconds;
            longest = Math.Max(longest, now - last);
            last = now;
        });
        beat.Start();
        await vm.AddAsync(files);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        var added = clock.Elapsed.TotalMilliseconds;
        await Task.Delay(300);
        beat.Stop();
        window.UpdateLayout();
        var memory = Process.GetCurrentProcess().WorkingSet64 / 1024 / 1024;
        await File.WriteAllTextAsync(path, string.Create(CultureInfo.InvariantCulture, $"window ready {started:0} ms, {vm.Rows.Count} files added in {added:0} ms, longest pause {longest:0} ms, {memory} MB\n"));
        desktop.Shutdown(0);
    }
}
