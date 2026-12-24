using ConvertUltimator.Core.Formats;

namespace ConvertUltimator.Core.Engine;

/// <param name="Unknown">How many files were left out because their format isn't known.</param>
public sealed record CollectedFiles(IReadOnlyList<SourceFile> Files, int Unknown);

/// <summary>Turns dropped files and folders into a list of files to convert.</summary>
public static class FileCollector
{
    public static CollectedFiles Collect(IEnumerable<string> paths, bool subfolders = true, CancellationToken ct = default)
    {
        var files = new List<SourceFile>();
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var unknown = 0;

        void Add(FileInfo file, string? root)
        {
            ct.ThrowIfCancellationRequested();
            if (FileFormats.OfFile(file.Name) is not { } format)
            {
                unknown++;
            }
            else if (seen.Add(file.FullName))
            {
                files.Add(new SourceFile(file.FullName, format, file.Length, root));
            }
        }

        foreach (var path in paths)
        {
            var full = Path.GetFullPath(path);
            if (Directory.Exists(full))
            {
                // Links are not followed: they can lead out of the folder or round in circles.
                var options = new EnumerationOptions
                {
                    RecurseSubdirectories = subfolders,
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint,
                };
                foreach (var file in new DirectoryInfo(full).EnumerateFiles("*", options).OrderBy(f => f.FullName, StringComparer.CurrentCultureIgnoreCase))
                {
                    Add(file, full);
                }
            }
            else if (File.Exists(full))
            {
                Add(new FileInfo(full), null);
            }
        }

        return new CollectedFiles(files, unknown);
    }
}
