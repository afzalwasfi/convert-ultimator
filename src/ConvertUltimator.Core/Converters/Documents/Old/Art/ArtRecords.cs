using ConvertUltimator.Core.Converters.Documents.Layout;

namespace ConvertUltimator.Core.Converters.Documents.Old.Art;

/// <summary>One record of the kind that PowerPoint files and all Office drawings are made of: eight bytes about it, then its content.</summary>
/// <param name="Body">Where its content starts in the whole block of bytes.</param>
internal readonly record struct ArtRecord(int Kind, int Version, int Number, int Body, int Length)
{
    /// <summary>Holds other records.</summary>
    public bool IsBox => Version == 15;

    public int End => Body + Length;
}

internal static class ArtRecords
{
    /// <summary>The records in a part of the bytes. One that claims more than there is gets what is left.</summary>
    public static IEnumerable<ArtRecord> Read(byte[] bytes, int start, int length)
    {
        var end = (int)Math.Min(bytes.Length, Math.Max(0L, start) + Math.Max(0, length));
        for (var at = Math.Max(0, start); at + 8 <= end;)
        {
            var record = At(bytes, at, end);
            yield return record;
            at = record.End;
        }
    }

    public static IEnumerable<ArtRecord> Read(byte[] bytes, ArtRecord box) => Read(bytes, box.Body, box.Length);

    public static ArtRecord? Find(byte[] bytes, ArtRecord box, int kind)
    {
        foreach (var record in Read(bytes, box))
        {
            if (record.Kind == kind)
            {
                return record;
            }
        }

        return null;
    }

    public static ArtRecord At(byte[] bytes, int at, int end)
    {
        var view = new ByteView(bytes);
        var first = view.U16(at);
        return new ArtRecord(view.U16(at + 2), first & 15, first >> 4, at + 8, (int)Math.Min(view.U32(at + 4), end - at - 8L));
    }

    public static ByteView View(byte[] bytes, ArtRecord record) => new(bytes.AsSpan(record.Body, record.Length));
}
