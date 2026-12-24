using System.Runtime.Versioning;
using Microsoft.Win32;

namespace ConvertUltimator.Core.Converters.Documents.Office;

/// <summary>How to start LibreOffice.</summary>
/// <param name="Prefix">Arguments that come before LibreOffice's own, for Flatpak.</param>
/// <param name="DataFolder">A folder it may write to when it can't see the usual one.</param>
public sealed record OfficeProgram(string FileName, IReadOnlyList<string> Prefix, string? DataFolder = null);

/// <summary>Finds LibreOffice where it is normally installed.</summary>
public static class OfficeLocator
{
    private const string FlatpakId = "org.libreoffice.LibreOffice";

    public static OfficeProgram? Find() => OperatingSystem.IsWindows() ? FindOnWindows() : FindOnLinux();

    /// <summary>The first program with one of these names on PATH. Relative entries are ignored: they depend on the current folder.</summary>
    public static string? OnPath(params ReadOnlySpan<string> names)
    {
        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var name in names)
            {
                if (Path.IsPathFullyQualified(folder) && File.Exists(Path.Combine(folder, name)))
                {
                    return Path.Combine(folder, name);
                }
            }
        }

        return null;
    }

    [SupportedOSPlatform("windows")]
    private static OfficeProgram? FindOnWindows()
    {
        var folders = new List<string?>();
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
            {
                folders.Add(ReadRegistry(hive, view, @"SOFTWARE\LibreOffice\UNO\InstallPath"));
                folders.Add(Path.GetDirectoryName(ReadRegistry(hive, view, @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\soffice.exe")?.Trim('"')));
            }
        }

        foreach (var root in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 }.Select(Environment.GetFolderPath).Where(r => r.Length > 0).Distinct())
        {
            folders.AddRange(FoldersLike(root, "LibreOffice*").Select(f => Path.Combine(f, "program")));
        }

        // The .com version waits for the work to finish and writes to our pipe; the .exe does neither.
        var found = folders.Where(f => !string.IsNullOrWhiteSpace(f) && Path.IsPathFullyQualified(f)).Select(f => Path.Combine(f!, "soffice.com")).FirstOrDefault(File.Exists) ?? OnPath("soffice.com");
        return found is null ? null : new OfficeProgram(found, []);
    }

    [SupportedOSPlatform("windows")]
    private static string? ReadRegistry(RegistryHive hive, RegistryView view, string key)
    {
        try
        {
            using var root = RegistryKey.OpenBaseKey(hive, view);
            using var opened = root.OpenSubKey(key);
            return opened?.GetValue(null) as string;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }

    private static OfficeProgram? FindOnLinux()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var direct = new[] { "/usr/bin/soffice", "/usr/bin/libreoffice", "/usr/lib/libreoffice/program/soffice", "/usr/lib64/libreoffice/program/soffice", "/usr/local/bin/soffice" }
            .Concat(FoldersLike("/opt", "libreoffice*").Select(f => Path.Combine(f, "program", "soffice")));
        if ((OnPath("soffice", "libreoffice") ?? direct.FirstOrDefault(File.Exists)) is { } found && !found.StartsWith("/snap/", StringComparison.Ordinal))
        {
            return new OfficeProgram(found, []);
        }

        var installed = new[] { "/var/lib/flatpak/exports/bin", Path.Combine(home, ".local/share/flatpak/exports/bin") }.Any(f => File.Exists(Path.Combine(f, FlatpakId)));
        if (installed && OnPath("flatpak") is { } flatpak)
        {
            return new OfficeProgram(flatpak, ["run", "--die-with-parent", "--unshare=network", "--command=soffice", FlatpakId]);
        }

        // A snap can't see hidden folders, only its own.
        return File.Exists("/snap/bin/libreoffice") ? new OfficeProgram("/snap/bin/libreoffice", [], Path.Combine(home, "snap/libreoffice/common/ConvertUltimator")) : null;
    }

    private static IEnumerable<string> FoldersLike(string root, string pattern)
    {
        try
        {
            return Directory.Exists(root) ? Directory.GetDirectories(root, pattern).OrderDescending(StringComparer.OrdinalIgnoreCase) : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
