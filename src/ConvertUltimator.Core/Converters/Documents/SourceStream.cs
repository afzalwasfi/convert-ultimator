namespace ConvertUltimator.Core.Converters.Documents;

internal static class SourceStream
{
    /// <summary>Opens an original for reading, also while Word or Excel has it open.</summary>
    public static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);
}
