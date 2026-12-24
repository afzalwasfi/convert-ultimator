using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ConvertUltimator.Core;

namespace ConvertUltimator.App.Services;

/// <summary>
/// Appends to a daily log file in <see cref="AppPaths.LogDirectory"/>. Thread-safe. A day's file that grows past
/// <see cref="DefaultMaxFileBytes"/> is rolled over to a ".1" file, logs older than <see cref="DefaultRetainDays"/>
/// days are deleted, and the user's profile folder is written as "%USERPROFILE%" (Windows) or "~", and the account
/// name as a path segment as "%USERNAME%" or "$USER", so log files shared in a bug report don't carry the account name.
/// </summary>
public sealed class FileAppLog : IAppLog
{
    public const long DefaultMaxFileBytes = 4 * 1024 * 1024;

    public const int DefaultRetainDays = 14;

    public const long DefaultMaxTotalBytes = 32 * 1024 * 1024;

    private const string Prefix = "convert-ultimator-";

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private readonly Lock _gate = new();
    private readonly string? _directory;
    private readonly TimeProvider _time;
    private readonly long _maxFileBytes;
    private readonly int _retainDays;
    private readonly long _maxTotalBytes;
    private readonly IReadOnlyList<(Regex Pattern, string Replacement)> _redactions;
    private DateOnly _day;
    private string _path;
    private long _size;

    public FileAppLog(string? directory = null)
        : this(directory, TimeProvider.System, DefaultMaxFileBytes, DefaultRetainDays, DefaultMaxTotalBytes, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Environment.UserName)
    {
    }

    internal FileAppLog(string? directory, TimeProvider time, long maxFileBytes, int retainDays, long maxTotalBytes, string? profileDirectory, string? userName)
    {
        ArgumentNullException.ThrowIfNull(time);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxFileBytes, 1024);
        ArgumentOutOfRangeException.ThrowIfLessThan(retainDays, 1);
        _time = time;
        _maxFileBytes = maxFileBytes;
        _retainDays = retainDays;
        _maxTotalBytes = maxTotalBytes;
        _redactions = RedactionRules(profileDirectory, userName, OperatingSystem.IsWindows());

        var dir = directory ?? AppPaths.LogDirectory;
        try
        {
            Directory.CreateDirectory(dir);
            _directory = dir;
        }
        catch (Exception ex) when (IsFileSystemError(ex))
        {
            // No log file then; LineWritten still shows the lines in the app.
            _directory = null;
        }

        _day = Today();
        _path = PathFor(dir, _day);
        lock (_gate)
        {
            StartDay(_day);
        }
    }

    /// <summary>Today's log file. Changes at midnight.</summary>
    public string FilePath => _path;

    public event Action<string>? LineWritten;

    public void Info(string message) => Write("INFO", message);

    public void Warn(string message) => Write("WARN", message);

    public void Error(string message, Exception? exception = null) =>
        Write("ERROR", exception is null ? message : $"{message}: {exception}");

    /// <summary>Replaces the user's profile folder and account name in <paramref name="text"/>.</summary>
    internal string Redact(string text)
    {
        try
        {
            foreach (var (pattern, replacement) in _redactions)
            {
                text = pattern.Replace(text, replacement);
            }

            return text;
        }
        catch (RegexMatchTimeoutException)
        {
            return text;
        }
    }

    private void Write(string level, string message)
    {
        var now = _time.GetLocalNow();
        var line = Redact(string.Create(CultureInfo.InvariantCulture, $"{now:HH:mm:ss.fff} {level,-5} {message}"));
        lock (_gate)
        {
            var day = DateOnly.FromDateTime(now.DateTime);
            if (day != _day)
            {
                StartDay(day);
            }

            Append(line);
        }

        LineWritten?.Invoke(line);
    }

    private void Append(string line)
    {
        if (_directory is null)
        {
            return;
        }

        var bytes = Utf8.GetBytes(line + Environment.NewLine);
        if (_size > 0 && _size + bytes.Length > _maxFileBytes)
        {
            RollOver();
        }

        try
        {
            // Shared for writing and deleting: a command in the terminal logs here too.
            using (var stream = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            {
                stream.Write(bytes);
                _size = stream.Length;
            }
        }
        catch (Exception ex) when (IsFileSystemError(ex))
        {
            // Logging must never break the app.
        }
    }

    private void RollOver()
    {
        try
        {
            File.Move(_path, Path.ChangeExtension(_path, ".1.log"), overwrite: true);
            _size = 0;
        }
        catch (Exception ex) when (IsFileSystemError(ex))
        {
            // Another program holds the file without sharing; keep appending and try again next line.
        }
    }

    private void StartDay(DateOnly day)
    {
        _day = day;
        if (_directory is null)
        {
            return;
        }

        _path = PathFor(_directory, day);
        try
        {
            var info = new FileInfo(_path);
            _size = info.Exists ? info.Length : 0;
        }
        catch (Exception ex) when (IsFileSystemError(ex))
        {
            _size = 0;
        }

        DeleteOldLogs(day);
    }

    /// <summary>Deletes logs older than the retention period, then the oldest until the total fits.</summary>
    private void DeleteOldLogs(DateOnly today)
    {
        try
        {
            var cutoff = today.AddDays(-_retainDays);
            var files = new DirectoryInfo(_directory!).GetFiles(Prefix + "*.log")
                .Where(f => !string.Equals(f.FullName, _path, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .ToList();
            var total = _size;
            foreach (var file in files)
            {
                total += file.Length;
                if (DayOf(file) < cutoff || total > _maxTotalBytes)
                {
                    TryDelete(file);
                }
            }
        }
        catch (Exception ex) when (IsFileSystemError(ex))
        {
            // Best effort; tried again tomorrow.
        }
    }

    private static DateOnly DayOf(FileInfo file)
    {
        // "convert-ultimator-2026-12-23.log" or "convert-ultimator-2026-12-23.1.log"; anything else by its date.
        var name = file.Name.AsSpan(Prefix.Length);
        return name.Length >= 10 && DateOnly.TryParseExact(name[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            ? day
            : DateOnly.FromDateTime(file.LastWriteTime);
    }

    private static void TryDelete(FileInfo file)
    {
        try
        {
            file.Delete();
        }
        catch (Exception ex) when (IsFileSystemError(ex))
        {
            // In use or not ours to delete.
        }
    }

    private DateOnly Today() => DateOnly.FromDateTime(_time.GetLocalNow().DateTime);

    private static string PathFor(string directory, DateOnly day) =>
        Path.Combine(directory, $"{Prefix}{day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}.log");

    internal static IReadOnlyList<(Regex Pattern, string Replacement)> RedactionRules(string? profileDirectory, string? userName, bool windows)
    {
        var rules = new List<(Regex, string)>();
        var options = RegexOptions.CultureInvariant | (windows ? RegexOptions.IgnoreCase : RegexOptions.None);

        // Only whole names: "C:\Users\Al" must not match inside "C:\Users\Alice".
        const string NotFollowedByName = @"(?![\w.\-])";
        const string Separator = @"[\\/]+";
        var profile = profileDirectory?.Trim();
        if (!string.IsNullOrEmpty(profile) && Path.IsPathRooted(profile))
        {
            // Either slash style, and doubled backslashes as in escaped or JSON text.
            var parts = profile.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 0)
            {
                var leading = profile[0] is '\\' or '/' ? Separator : string.Empty;
                var pattern = leading + string.Join(Separator, parts.Select(Regex.Escape)) + NotFollowedByName;
                rules.Add((new Regex(pattern, options, TimeSpan.FromSeconds(1)), windows ? "%USERPROFILE%" : "~"));
            }
        }

        // The account name as a folder of its own anywhere else (another drive, a network share, a temp path).
        // Very short names are skipped: they would hit ordinary folder names.
        var name = userName?.Trim();
        if (!string.IsNullOrEmpty(name) && name.Length >= 3)
        {
            var pattern = "(?<=[\\\\/])" + Regex.Escape(name) + NotFollowedByName;
            rules.Add((new Regex(pattern, options, TimeSpan.FromSeconds(1)), windows ? "%USERNAME%" : "$$USER"));
        }

        return rules;
    }

    private static bool IsFileSystemError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException or ArgumentException;
}
