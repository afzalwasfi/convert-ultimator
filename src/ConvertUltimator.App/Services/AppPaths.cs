using System.Collections.Concurrent;

namespace ConvertUltimator.App.Services;

/// <summary>
/// Where the app keeps its logs and settings. On Windows everything lives in
/// %LOCALAPPDATA%\ConvertUltimator. On Linux the XDG base directories are used: settings in
/// $XDG_CONFIG_HOME, logs in $XDG_STATE_HOME.
/// A folder that can't be created or written to is replaced by one in the temporary folder,
/// so a read-only profile never stops the app from starting.
/// </summary>
public static class AppPaths
{
    private static readonly Lazy<AppPathLayout> Layout = new(() => AppPathLayout.Resolve(
        OperatingSystem.IsWindows(),
        Environment.GetEnvironmentVariable,
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify),
        Path.GetTempPath(),
        Environment.UserName));

    private static readonly ConcurrentDictionary<string, string> Checked = new(StringComparer.Ordinal);

    public static string LogDirectory => Ensure(Layout.Value.LogDirectory, "logs");

    public static string SettingsFile
    {
        get
        {
            var layout = Layout.Value;
            var folder = Ensure(Path.GetDirectoryName(layout.SettingsFile)!, "config");
            return Path.Combine(folder, Path.GetFileName(layout.SettingsFile));
        }
    }

    private static string Ensure(string path, string fallbackName)
    {
        if (Checked.TryGetValue(path, out var known))
        {
            TryCreate(known);
            return known;
        }

        var usable = EnsureWritable(path, Path.Combine(Layout.Value.FallbackRoot, fallbackName));
        Checked[path] = usable;
        return usable;
    }

    /// <summary>
    /// Creates <paramref name="preferred"/> and checks a file can be written in it; otherwise creates and
    /// returns <paramref name="fallback"/>. When neither works the preferred path is returned and callers
    /// see the error when they write.
    /// </summary>
    internal static string EnsureWritable(string preferred, string fallback)
    {
        if (IsWritable(preferred))
        {
            return preferred;
        }

        return IsWritable(fallback) ? fallback : preferred;
    }

    private static bool IsWritable(string directory)
    {
        if (!TryCreate(directory))
        {
            return false;
        }

        try
        {
            var probe = Path.Combine(directory, $".write-test-{Guid.NewGuid():N}");
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
            {
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    private static bool TryCreate(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }
}

/// <summary>The app's folders for one OS and environment. Pure, so every rule can be tested on any OS.</summary>
internal sealed record AppPathLayout(
    string LogDirectory,
    string SettingsFile,
    string FallbackRoot)
{
    private const string AppFolder = "ConvertUltimator";

    public static AppPathLayout Resolve(bool isWindows, Func<string, string?> environment, string? localAppData, string? home, string tempDirectory, string? userName)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentException.ThrowIfNullOrWhiteSpace(tempDirectory);

        // Joined by hand so the Linux rules give Linux paths when tested on Windows too.
        string Join(params string[] parts) =>
            isWindows ? Path.Combine(parts) : string.Join('/', parts.Select((p, i) => i == 0 ? p.TrimEnd('/') : p.Trim('/')));
        bool IsAbsolute(string? path) =>
            !string.IsNullOrWhiteSpace(path) && (isWindows ? Path.IsPathFullyQualified(path) : path.StartsWith('/'));

        // Without a usable home the temporary folder is used, per user so two accounts never share it.
        var fallback = Join(tempDirectory, string.IsNullOrWhiteSpace(userName) ? AppFolder : $"{AppFolder}-{SafeName(userName)}");

        if (isWindows)
        {
            var root = IsAbsolute(localAppData) ? Join(localAppData!, AppFolder) : fallback;
            return new AppPathLayout(Join(root, "logs"), Join(root, "settings.json"), fallback);
        }

        // An XDG variable counts only when it holds an absolute path, as the specification says;
        // otherwise its default under the home folder is used.
        string? Xdg(string variable, params string[] defaultUnderHome)
        {
            var value = environment(variable);
            if (IsAbsolute(value))
            {
                return Join(value!, AppFolder);
            }

            return IsAbsolute(home) ? Join([home!, .. defaultUnderHome, AppFolder]) : null;
        }

        var config = Xdg("XDG_CONFIG_HOME", ".config") ?? fallback;
        var state = Xdg("XDG_STATE_HOME", ".local", "state") ?? fallback;
        return new AppPathLayout(
            Join(state, "logs"),
            Join(config, "settings.json"),
            fallback);
    }

    private static string SafeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string([.. name.Select(c => invalid.Contains(c) || c is '/' or '\\' or ':' ? '_' : c)]);
    }
}
