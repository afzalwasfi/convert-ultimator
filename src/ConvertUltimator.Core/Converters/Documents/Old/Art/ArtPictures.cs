using System.Buffers.Binary;
using ConvertUltimator.Core.Converters.Documents.Layout;

namespace ConvertUltimator.Core.Converters.Documents.Old.Art;

/// <summary>The pictures of a file, which its shapes name by number.</summary>
internal sealed class ArtPictures
{
    private readonly byte[] _bytes;
    private readonly byte[] _elsewhere;
    private readonly List<ArtRecord> _entries = [];
    private readonly Dictionary<int, byte[]?> _made = [];

    /// <param name="all">A record of the type 0xF000 that describes all drawings of the file, or null.</param>
    /// <param name="elsewhere">The stream that holds the pictures when the list only says where they are: "Pictures" in PowerPoint, "WordDocument" in Word.</param>
    public ArtPictures(byte[] bytes, ArtRecord? all, byte[]? elsewhere)
    {
        _bytes = bytes;
        _elsewhere = elsewhere ?? [];
        if (all is not { } box)
        {
            return;
        }

        foreach (var record in ArtRecords.Read(bytes, box))
        {
            if (record.Kind == 0xF001)
            {
                _entries.AddRange(ArtRecords.Read(bytes, record).Take(100_000));
            }
            else if (record.Kind is 0xF00B or 0xF121 or 0xF122)
            {
                Usual.Read(bytes, record);
            }
        }
    }

    /// <summary>What counts for shapes that say nothing else.</summary>
    public ArtSettings Usual { get; } = new();

    public int Count => _entries.Count;

    /// <param name="number">Counted from 1.</param>
    /// <returns>A picture file, or null when there is none or it can't be read.</returns>
    public byte[]? Get(int number)
    {
        if (number < 1 || number > _entries.Count)
        {
            return null;
        }

        if (!_made.TryGetValue(number, out var picture))
        {
            try
            {
                picture = Entry(_entries[number - 1]);
            }
            catch (ArgumentException)
            {
                picture = null;
            }

            _made[number] = picture;
        }

        return picture;
    }

    private byte[]? Entry(ArtRecord entry)
    {
        if (entry.Kind != 0xF007)
        {
            return File(_bytes, entry);
        }

        var view = ArtRecords.View(_bytes, entry);
        var inside = 36 + view.U8(33);
        if (inside + 8 < entry.Length)
        {
            return File(_bytes, ArtRecords.At(_bytes, entry.Body + inside, entry.End));
        }

        var at = view.U32(28);
        return at < _elsewhere.Length - 8 ? File(_elsewhere, ArtRecords.At(_elsewhere, (int)at, _elsewhere.Length)) : null;
    }

    /// <summary>The picture in a record, with what Office leaves out of the file put back.</summary>
    public static byte[]? File(byte[] bytes, ArtRecord record)
    {
        var view = ArtRecords.View(bytes, record);

        // One or two checksums come first; the number of the record tells.
        var second = record.Number is 0x3D5 or 0x217 or 0x543 or 0x46B or 0x6E3 or 0x6E1 or 0x7A9 or 0x6E5;
        var start = second ? 32 : 16;
        switch (record.Kind)
        {
            case 0xF01A or 0xF01B or 0xF01C:
                var head = view.Part(start, 34);
                var packed = view.Bytes.Slice(start + 34, Math.Min(head.I32(28), view.Length - start - 34));
                var plain = head.U8(32) == 0 ? Metafile.Unpack(packed) : packed.ToArray();
                return plain is not null && record.Kind == 0xF01B ? Placed(plain, head) : plain;
            case 0xF01D or 0xF01E or 0xF029 or 0xF02A:
                return view.Bytes[(start + 1)..].ToArray();
            case 0xF01F:
                return Bitmap(view.Bytes[(start + 1)..]);
            default:
                return null;
        }
    }

    /// <summary>Drawings lose the part that says how large they are; Office keeps that beside them.</summary>
    private static byte[] Placed(byte[] wmf, ByteView head)
    {
        int left = head.I32(4), top = head.I32(8), right = head.I32(12), bottom = head.I32(16), wide = head.I32(20);
        if (wmf.Length < 18 || BinaryPrimitives.ReadUInt32LittleEndian(wmf) == 0x9AC6CDD7 || right <= left || bottom <= top || wide <= 0
            || left < short.MinValue || top < short.MinValue || right > short.MaxValue || bottom > short.MaxValue)
        {
            return wmf;
        }

        var file = new byte[22 + wmf.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(file, 0x9AC6CDD7);
        BinaryPrimitives.WriteInt16LittleEndian(file.AsSpan(6), (short)left);
        BinaryPrimitives.WriteInt16LittleEndian(file.AsSpan(8), (short)top);
        BinaryPrimitives.WriteInt16LittleEndian(file.AsSpan(10), (short)right);
        BinaryPrimitives.WriteInt16LittleEndian(file.AsSpan(12), (short)bottom);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(14), (ushort)Math.Clamp((right - left) * 914400L / wide, 1, ushort.MaxValue));
        wmf.CopyTo(file, 22);
        return file;
    }

    private static byte[]? Bitmap(ReadOnlySpan<byte> dib)
    {
        var view = new ByteView(dib);
        var size = view.I32(0);
        if (size is < 12 or > 200)
        {
            return null;
        }

        var depth = view.U16(size == 12 ? 10 : 14);
        var used = size >= 40 ? view.I32(32) : 0;
        var colors = depth > 8 ? 0 : used is > 0 and <= 256 ? used : 1 << depth;
        var masks = size == 40 && view.I32(16) == 3 ? 12 : 0;
        var file = new byte[14 + dib.Length];
        file[0] = (byte)'B';
        file[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(2), file.Length);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(10), 14 + size + masks + (colors * (size == 12 ? 3 : 4)));
        dib.CopyTo(file.AsSpan(14));
        return file;
    }
}
