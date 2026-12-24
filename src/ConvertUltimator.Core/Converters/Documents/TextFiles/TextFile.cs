using System.Buffers;
using System.Text;
using System.Text.RegularExpressions;

namespace ConvertUltimator.Core.Converters.Documents.TextFiles;

/// <summary>Reads text of unknown encoding: a mark at the start, then UTF-8 if it is valid, then what the PC's older programs use.</summary>
internal static partial class TextFile
{
    private const long MostBytes = 300L << 20;

    public static string Read(string path, bool html = false)
    {
        using var file = SourceStream.Open(path);
        if (file.Length > MostBytes)
        {
            throw new ConversionException("This text file is larger than 300 MB, which is too much to convert at once.");
        }

        var bytes = new byte[file.Length];
        var count = file.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
        return Decode(bytes.AsSpan(0, count), html);
    }

    public static string Decode(ReadOnlySpan<byte> bytes, bool html = false)
    {
        var (encoding, skip) = Detect(bytes, html);
        return encoding.GetString(bytes[skip..]);
    }

    private static (Encoding Encoding, int Skip) Detect(ReadOnlySpan<byte> bytes, bool html)
    {
        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
        {
            return (Encoding.UTF8, 3);
        }

        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE, 0, 0]))
        {
            return (Encoding.UTF32, 4);
        }

        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]))
        {
            return (Encoding.Unicode, 2);
        }

        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF]))
        {
            return (Encoding.BigEndianUnicode, 2);
        }

        if (WideWithoutMark(bytes) is { } wide)
        {
            return (wide, 0);
        }

        if (System.Text.Unicode.Utf8.IsValid(bytes))
        {
            return (Encoding.UTF8, 0);
        }

        if (html && Charset().Match(Encoding.Latin1.GetString(bytes[..Math.Min(bytes.Length, 4096)])) is { Success: true } named && ByName(named.Groups[1].Value) is { } said)
        {
            return (said, 0);
        }

        // One bad byte in a long UTF-8 file, or a file that was cut off, is still UTF-8.
        return (MostlyUtf8(bytes) ? Encoding.UTF8 : Ansi, 0);
    }

    private static Encoding Ansi => CodePagesEncodingProvider.Instance.GetEncoding(0) is { CodePage: not 65001 } system ? system : CodePagesEncodingProvider.Instance.GetEncoding(1252)!;

    private static Encoding? ByName(string name)
    {
        try
        {
            // A page that says UTF-8 but isn't gets the PC's own encoding instead.
            var found = CodePagesEncodingProvider.Instance.GetEncoding(name) ?? Encoding.GetEncoding(name);
            return found.CodePage == 65001 ? null : found;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>UTF-16 without a mark: every other byte of ordinary text is zero.</summary>
    private static Encoding? WideWithoutMark(ReadOnlySpan<byte> bytes)
    {
        var some = bytes[..(Math.Min(bytes.Length, 4096) & ~1)];
        var (even, odd) = (0, 0);
        for (var i = 0; i + 1 < some.Length; i += 2)
        {
            even += some[i] == 0 ? 1 : 0;
            odd += some[i + 1] == 0 ? 1 : 0;
        }

        var many = some.Length / 2 * 4 / 10;
        return some.Length < 4 ? null : odd > many && even == 0 ? Encoding.Unicode : even > many && odd == 0 ? Encoding.BigEndianUnicode : null;
    }

    private static bool MostlyUtf8(ReadOnlySpan<byte> bytes)
    {
        var (good, bad) = (0, 0);
        while (bytes.Length > 0)
        {
            var status = Rune.DecodeFromUtf8(bytes, out var rune, out var used);
            good += status == OperationStatus.Done && !rune.IsAscii ? 1 : 0;
            bad += status == OperationStatus.Done ? 0 : 1;
            bytes = bytes[Math.Max(1, used)..];
        }

        return good > bad * 20;
    }

    [GeneratedRegex("""(?:charset|encoding)\s*=\s*["']?\s*([A-Za-z0-9_.:-]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex Charset();
}
