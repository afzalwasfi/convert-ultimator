using System.Text;
using ConvertUltimator.Core.Converters.Documents.Old;

namespace ConvertUltimator.Core.Converters.Documents.Sheets;

/// <summary>A record of an old Excel file. Records that didn't fit in one go on in the next ones, which are its other parts.</summary>
/// <param name="Next">Where the record after it starts.</param>
internal readonly record struct BiffRecord(int Id, int At, int Length, int Next);

/// <summary>Old Excel files are one long row of records: a number, a length and what is in it.</summary>
internal sealed class BiffStream(byte[] bytes)
{
    public const int Continue = 0x3C;

    public byte[] Bytes => bytes;

    public BiffRecord? Read(int at)
    {
        if (at < 0 || at + 4 > bytes.Length)
        {
            return null;
        }

        ReadOnlySpan<byte> all = bytes;
        var length = Math.Min(all.U16(at + 2), bytes.Length - at - 4);
        return new BiffRecord(all.U16(at), at + 4, length, at + 4 + length);
    }

    public ReadOnlySpan<byte> Body(BiffRecord record) => bytes.AsSpan(record.At, record.Length);

    /// <summary>The record with all that continues it.</summary>
    public BiffText Text(BiffRecord record, int skip = 0)
    {
        var parts = new List<(int At, int End)> { (record.At + Math.Min(skip, record.Length), record.At + record.Length) };
        for (var next = Read(record.Next); next is { Id: Continue } more; next = Read(more.Next))
        {
            parts.Add((more.At, more.At + more.Length));
        }

        return new BiffText(bytes, parts);
    }
}

/// <summary>Reads text that can go on in a next record, where every part says anew how its letters are stored.</summary>
internal sealed class BiffText(byte[] bytes, List<(int At, int End)> parts)
{
    private int _part;
    private int _at = parts[0].At;

    public bool Ended => _part >= parts.Count;

    private int Left => Ended ? 0 : parts[_part].End - _at;

    public int U8()
    {
        Step();
        return Ended ? 0 : bytes[_at++];
    }

    public int U16() => U8() | (U8() << 8);

    public uint U32() => (uint)U16() | ((uint)U16() << 16);

    public void Skip(long count)
    {
        while (count > 0 && !Ended)
        {
            Step();
            var now = (int)Math.Min(count, Left);
            _at += now;
            count -= now;
        }
    }

    /// <summary>Text with its length first, and the places where its look changes.</summary>
    /// <param name="wide">Whether the length takes two bytes.</param>
    public string Words(bool wide, List<(int At, int Font)>? looks = null)
    {
        var count = wide ? U16() : U8();
        var flags = U8();
        var runs = (flags & 8) != 0 ? U16() : 0;
        var more = (flags & 4) != 0 ? U32() : 0;
        var text = Letters(count, (flags & 1) != 0);
        for (var i = 0; i < runs && !Ended; i++)
        {
            var at = U16();
            var font = U16();
            looks?.Add((at, font));
        }

        Skip(more);
        return text;
    }

    public string Letters(int count, bool wide)
    {
        var text = new StringBuilder(Math.Min(count, 4096));
        while (count > 0 && !Ended)
        {
            if (Left == 0)
            {
                Step();
                wide = !Ended && (bytes[_at++] & 1) != 0;
                continue;
            }

            var now = Math.Min(count, wide ? Left / 2 : Left);
            if (now == 0)
            {
                // Half a letter at the end of a part.
                _at = parts[_part].End;
                continue;
            }

            if (wide)
            {
                text.Append(Encoding.Unicode.GetString(bytes, _at, now * 2));
            }
            else
            {
                text.Append(Encoding.Latin1.GetString(bytes, _at, now));
            }

            _at += wide ? now * 2 : now;
            count -= now;
        }

        return text.ToString();
    }

    private void Step()
    {
        while (!Ended && _at >= parts[_part].End)
        {
            if (++_part < parts.Count)
            {
                _at = parts[_part].At;
            }
        }
    }
}
