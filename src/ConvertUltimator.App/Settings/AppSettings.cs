using System.Text.Json;
using System.Text.Json.Serialization;
using ConvertUltimator.App.Batch;
using ConvertUltimator.Core;

namespace ConvertUltimator.App.Settings;

public enum ThemePreference
{
    System,
    Light,
    Dark,
}

/// <summary>User settings, saved as JSON next to the logs.</summary>
public sealed record AppSettings
{
    public ThemePreference Theme { get; init; } = ThemePreference.System;

    /// <summary>Null until the user chooses; then the operating system's setting is used.</summary>
    public bool? ReduceMotion { get; init; }

    /// <summary>Percent. Null follows the operating system.</summary>
    public int? TextSize { get; init; }

    public Job Job { get; init; } = Job.Convert;

    /// <summary>The format last chosen for each kind of file.</summary>
    public IReadOnlyDictionary<FileKind, string> Targets { get; init; } = new Dictionary<FileKind, string>();

    public bool RemoveDetails { get; init; }

    /// <summary>The last folder chosen for results, and whether it is in use.</summary>
    public string? OutputFolder { get; init; }

    public bool UseOutputFolder { get; init; }
}

[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AppSettings))]
internal sealed partial class SettingsJsonContext : JsonSerializerContext;

/// <summary>Loads and saves <see cref="AppSettings"/>. A missing or broken file means defaults.</summary>
public sealed class SettingsStore(string path, IAppLog log, bool readOnly = false)
{
    public AppSettings Load()
    {
        if (readOnly || !File.Exists(path))
        {
            return new AppSettings();
        }

        try
        {
            using var stream = File.OpenRead(path);
            return JsonSerializer.Deserialize(stream, SettingsJsonContext.Default.AppSettings) ?? new AppSettings();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            log.Warn($"Settings file could not be read, using defaults: {ex.Message}");
            return new AppSettings();
        }
    }

    public void Save(AppSettings settings)
    {
        if (readOnly)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(settings, SettingsJsonContext.Default.AppSettings));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Warn($"Settings could not be saved: {ex.Message}");
        }
    }
}
