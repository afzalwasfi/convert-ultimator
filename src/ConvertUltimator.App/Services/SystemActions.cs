using System.Diagnostics;
using System.Runtime.InteropServices;
using ConvertUltimator.Core;

namespace ConvertUltimator.App.Services;

/// <summary>Small OS actions the app needs that Core does not cover.</summary>
internal static class SystemActions
{
    private const uint SpiGetClientAreaAnimation = 0x1042;

    /// <summary>True when the OS asks apps to cut down on animation.</summary>
    public static bool OsPrefersReducedMotion()
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                return SystemParametersInfo(SpiGetClientAreaAnimation, 0, out var enabled, 0) && !enabled;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                return false;
            }
        }

        return Environment.GetEnvironmentVariable("GTK_ENABLE_ANIMATIONS") == "0";
    }

    /// <summary>The text size the user asked the system for, in percent.</summary>
    public static int OsTextSize()
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Accessibility");
                return key?.GetValue("TextScaleFactor") is int percent ? Math.Clamp(percent, 100, 225) : 100;
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or IOException or UnauthorizedAccessException)
            {
                return 100;
            }
        }

        return double.TryParse(Environment.GetEnvironmentVariable("GDK_DPI_SCALE"), System.Globalization.CultureInfo.InvariantCulture, out var scale)
            ? (int)Math.Clamp(scale * 100, 100, 225)
            : 100;
    }

    /// <summary>Opens a folder, or a file with the program the user chose for it.</summary>
    public static void Open(string path, IAppLog log)
    {
        // A missing file would make Windows ask what to do with a name that means nothing.
        if (Path.Exists(path))
        {
            Start(OperatingSystem.IsWindows()
                ? Directory.Exists(path) ? new ProcessStartInfo("explorer.exe", [path]) : new ProcessStartInfo(path) { UseShellExecute = true }
                : new ProcessStartInfo("xdg-open", [path]), path, log);
        }
    }

    /// <summary>Opens the folder of a file with the file selected, where the system can do that.</summary>
    public static void Show(string path, IAppLog log)
    {
        if (OperatingSystem.IsWindows() && File.Exists(path))
        {
            // Explorer reads its command line itself: the path is quoted, not the whole argument. A path can't hold a quote.
            Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\""), path, log);
        }
        else
        {
            Open(Directory.Exists(path) ? path : Path.GetDirectoryName(path)!, log);
        }
    }

    private static void Start(ProcessStartInfo start, string path, IAppLog log)
    {
        try
        {
            using var _ = Process.Start(start);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            log.Error($"Could not open {path}", ex);
        }
    }

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfo(uint action, uint param, [MarshalAs(UnmanagedType.Bool)] out bool value, uint winIni);
}
