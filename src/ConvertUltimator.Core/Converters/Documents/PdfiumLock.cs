namespace ConvertUltimator.Core.Converters.Documents;

/// <summary>PDFium keeps global state, so only one thread in the whole app may be inside it.</summary>
internal static class PdfiumLock
{
    public static readonly Lock Gate = new();
}
