using System.Text;
using ConvertUltimator.Core.Formats;

namespace ConvertUltimator.Core;

public interface IAppLog
{
    void Info(string message);

    void Warn(string message);

    void Error(string message, Exception? exception = null);
}

public sealed class NullAppLog : IAppLog
{
    public static readonly NullAppLog Instance = new();

    public void Info(string message)
    {
    }

    public void Warn(string message)
    {
    }

    public void Error(string message, Exception? exception = null)
    {
    }
}

public sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError);

public interface IProcessRunner
{
    /// <summary>Runs a program without a shell and returns its output.</summary>
    /// <param name="onOutput">Gets each piece of standard output as it arrives, for progress.</param>
    Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct, string? workingDirectory = null, Encoding? outputEncoding = null, Action<string>? onOutput = null);
}

/// <summary>A reason the user can read and act on. Anything else that is thrown is logged and shown in general words.</summary>
public sealed class ConversionException(string message, Exception? inner = null) : Exception(message, inner);

public enum ResizeMode
{
    None,

    /// <summary><see cref="ConvertOptions.Width"/> is a percentage.</summary>
    Percent,

    /// <summary>Keeps the shape and fits inside Width x Height; 0 means no limit on that side. Never enlarges.</summary>
    Fit,

    /// <summary>Exactly Width x Height, cropping what sticks out so nothing is stretched.</summary>
    Fill,
}

/// <summary>The same options are used for a whole batch; a converter ignores the ones that mean nothing to it.</summary>
/// <param name="Compress">Make the file smaller, keeping its format where possible.</param>
/// <param name="Quality">1 to 100, or null for the converter's own good default.</param>
/// <param name="TargetBytes">Try to end below this size; wins over Quality.</param>
/// <param name="RemoveMetadata">Drop camera, location and author details.</param>
/// <param name="MergeIntoOne">Images or PDFs to PDF: one file with a page for each, in list order.</param>
public sealed record ConvertOptions(
    bool Compress = false,
    int? Quality = null,
    long? TargetBytes = null,
    ResizeMode Resize = ResizeMode.None,
    int Width = 0,
    int Height = 0,
    bool RemoveMetadata = false,
    bool MergeIntoOne = false);

/// <summary>One piece of work for a converter.</summary>
/// <param name="Inputs">Normally one file; several only when merging.</param>
/// <param name="Output">A temporary file with the right extension. The converter creates it.</param>
/// <param name="WorkFolder">An empty folder for this job alone, deleted afterwards.</param>
public sealed record ConversionRequest(IReadOnlyList<string> Inputs, FileFormat From, FileFormat To, string Output, string WorkFolder, ConvertOptions Options)
{
    public string Input => Inputs[0];
}

/// <param name="Outputs">
/// Files the converter made, first the main one. More than one when, for example, every page of a PDF becomes a picture;
/// they are then moved into a folder named after the original.
/// </param>
/// <param name="Note">Something the user should know, such as "Scanned pages stay pictures."</param>
public sealed record ConversionOutput(IReadOnlyList<string> Outputs, string? Note = null);

/// <summary>Turns files of some formats into others with one engine.</summary>
public interface IConverter
{
    string Id { get; }

    /// <summary>How many files may be converted at the same time.</summary>
    int MaxParallel { get; }

    /// <summary>The program that has to be set up first, or null when this can be used now.</summary>
    EngineSetup? NeedsSetup { get; }

    /// <summary>0 when it can't; otherwise the converter with the highest number is used.</summary>
    int Score(FileFormat from, FileFormat to, ConvertOptions options);

    Task<ConversionOutput> ConvertAsync(ConversionRequest request, IProgress<double> progress, CancellationToken ct);
}

/// <summary>A free program that a converter needs, and how to get it.</summary>
/// <param name="Name">"LibreOffice"</param>
/// <param name="Reason">"needed for Word, Excel and PowerPoint files"</param>
/// <param name="Size">"about 350 MB"</param>
/// <param name="InstallAsync">Null when it can only be installed by hand.</param>
public sealed record EngineSetup(string Name, string Reason, string Size, string Website, Func<IProgress<double>, CancellationToken, Task>? InstallAsync);
