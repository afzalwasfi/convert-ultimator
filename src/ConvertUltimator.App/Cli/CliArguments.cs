using System.Globalization;
using ConvertUltimator.App.Batch;
using ConvertUltimator.Core;
using ConvertUltimator.Core.Formats;

namespace ConvertUltimator.App.Cli;

/// <summary>What was typed after the command.</summary>
/// <param name="Error">What is wrong with it, or null.</param>
public sealed record CliArguments(
    IReadOnlyList<string> Paths,
    IReadOnlyList<FileFormat> To,
    BatchOptions Options,
    string? Out = null,
    bool Merge = false,
    bool Json = false,
    bool Setup = false,
    bool Demo = false,
    bool Quiet = false,
    string? Error = null)
{
    public static CliArguments Parse(Job job, IReadOnlyList<string> args)
    {
        var result = new CliArguments([], [], new BatchOptions(job));
        var paths = new List<string>();
        var onlyPaths = false;
        var fill = false;
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (onlyPaths || !arg.StartsWith('-') || arg.Length == 1)
            {
                paths.Add(arg);
                continue;
            }

            // "--to=webp" and "--to webp" mean the same.
            var equals = arg.IndexOf('=', StringComparison.Ordinal);
            var name = equals > 0 ? arg[..equals] : arg;
            var inline = equals > 0 ? arg[(equals + 1)..] : null;
            string? Value() => inline ?? (i + 1 < args.Count ? args[++i] : null);

            string? problem = null;
            switch (name)
            {
                case "--":
                    onlyPaths = true;
                    break;
                case "--to":
                    var formats = (Value() ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    var unknown = formats.FirstOrDefault(f => FileFormats.Find(f) is null);
                    result = result with { To = [.. formats.Select(FileFormats.Find).OfType<FileFormat>()] };
                    problem = formats.Length == 0 ? "--to needs a format, such as --to webp."
                        : unknown is not null ? $"\"{unknown}\" is not a format this app knows."
                        : result.To.FirstOrDefault(f => !f.CanWrite) is { } read ? $"{read.Label} files can be read but not made." : null;
                    break;
                case "--out":
                    result = result with { Out = Value() };
                    problem = string.IsNullOrWhiteSpace(result.Out) ? "--out needs a folder." : null;
                    break;
                case "--quality":
                    problem = int.TryParse(Value(), NumberStyles.None, CultureInfo.InvariantCulture, out var quality) && quality is >= 1 and <= 100 ? null : "--quality needs a number from 1 to 100.";
                    result = result with { Options = result.Options with { Quality = quality } };
                    break;
                case "--max-size":
                    var bytes = ParseBytes(Value());
                    problem = bytes is null ? "--max-size needs a size, such as 10MB or 500KB." : null;
                    result = result with { Options = result.Options with { TargetBytes = bytes } };
                    break;
                case "--resize":
                    problem = TryParseResize(Value(), out var mode, out var width, out var height) ? null : "--resize needs a size, such as 1920x1080, 1920x (any height) or 50%.";
                    result = result with { Options = result.Options with { Resize = mode, Width = width, Height = height } };
                    break;
                case "--fill":
                    fill = true;
                    break;
                case "--strip":
                    result = result with { Options = result.Options with { RemoveMetadata = true } };
                    break;
                case "--merge" when job == Job.Convert:
                    result = result with { Merge = true };
                    break;
                case "--json":
                    result = result with { Json = true };
                    break;
                case "--setup":
                    result = result with { Setup = true };
                    break;
                case "--quiet":
                    result = result with { Quiet = true };
                    break;
                case "--demo":
                    result = result with { Demo = true };
                    break;
                default:
                    problem = $"Unknown option {name}.";
                    break;
            }

            if (problem is not null)
            {
                return result with { Error = problem };
            }
        }

        // Only now, so --fill may also come before --resize.
        if (fill)
        {
            result = result with { Options = result.Options with { Resize = ResizeMode.Fill, Height = result.Options.Resize == ResizeMode.Percent ? 0 : result.Options.Height } };
        }

        var o = result.Options;
        return result with
        {
            Paths = paths,
            Error = paths.Count == 0 ? "Name the files or folders."
                : job == Job.Convert && result.To.Count == 0 ? "Say what to convert to, such as --to webp."
                : result.Merge && result.To is not [{ Id: "pdf" }] ? "--merge joins images or PDFs into one PDF, so it needs --to pdf."
                : job == Job.Resize && o.Resize == ResizeMode.None ? "Say the new size, such as --resize 1920x1080 or --resize 50%."
                : o.Resize == ResizeMode.Fill && (o.Width == 0 || o.Height == 0) ? "--fill needs --resize with a width and a height."
                : null,
        };
    }

    internal static long? ParseBytes(string? text)
    {
        if (text is null)
        {
            return null;
        }

        var digits = text.TakeWhile(c => char.IsAsciiDigit(c) || c == '.').Count();
        long? unit = text[digits..].Trim().ToUpperInvariant() switch
        {
            "" or "B" => 1,
            "K" or "KB" => 1024,
            "M" or "MB" => 1024 * 1024,
            "G" or "GB" => 1024L * 1024 * 1024,
            _ => null,
        };
        return unit is { } u && double.TryParse(text[..digits], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number) && number * u is >= 1 and < 1e15 ? (long)(number * u) : null;
    }

    internal static bool TryParseResize(string? text, out ResizeMode mode, out int width, out int height)
    {
        (mode, width, height) = (ResizeMode.None, 0, 0);
        static bool Side(string part, out int value)
        {
            value = 0;
            return part.Length == 0 || (int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value is >= 1 and <= 30000);
        }

        if (text?.EndsWith('%') == true)
        {
            mode = ResizeMode.Percent;
            return int.TryParse(text[..^1], NumberStyles.None, CultureInfo.InvariantCulture, out width) && width is >= 1 and <= 1000;
        }

        mode = ResizeMode.Fit;
        return text?.ToLowerInvariant().Split('x') is [var w, var h] && Side(w, out width) && Side(h, out height) && width + height > 0;
    }
}
