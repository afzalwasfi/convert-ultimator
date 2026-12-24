using System.Buffers.Binary;
using System.Text;

namespace ConvertUltimator.Core.Converters.Documents.Sheets;

/// <summary>Writes the records of old Excel files. Long ones go on in records of their own.</summary>
internal sealed class BiffWriter
{
    /// <summary>What fits into one record.</summary>
    public const int Most = 8224;

    private const ushort Continue = 0x3C;

    private byte[] _bytes = new byte[1 << 16];
    private int _start;

    public int Length { get; private set; }

    public ReadOnlyMemory<byte> Bytes => _bytes.AsMemory(0, Length);

    /// <summary>How much of this record is taken.</summary>
    private int Taken => Length - _start - 4;

    public BiffWriter Start(int id)
    {
        _start = Length;
        return U16(id).U16(0);
    }

    public void End() => BinaryPrimitives.WriteUInt16LittleEndian(_bytes.AsSpan(_start + 2), (ushort)Taken);

    /// <summary>A record with only small numbers in it.</summary>
    public void Record(int id, params ReadOnlySpan<int> values)
    {
        Start(id);
        foreach (var value in values)
        {
            U16(value);
        }

        End();
    }

    public BiffWriter U8(int value)
    {
        Room(1)[0] = (byte)value;
        return this;
    }

    public BiffWriter U16(int value)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(Room(2), (ushort)value);
        return this;
    }

    public BiffWriter U32(long value)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(Room(4), (uint)value);
        return this;
    }

    public BiffWriter Real(double value)
    {
        BinaryPrimitives.WriteDoubleLittleEndian(Room(8), value);
        return this;
    }

    public BiffWriter Put(ReadOnlySpan<byte> bytes)
    {
        bytes.CopyTo(Room(bytes.Length));
        return this;
    }

    public BiffWriter Zeros(int count)
    {
        Room(count).Clear();
        return this;
    }

    /// <summary>Changes a number that was written before.</summary>
    public void Fix(int at, int value) => BinaryPrimitives.WriteInt32LittleEndian(_bytes.AsSpan(at), value);

    public void Short(int at, int value) => BinaryPrimitives.WriteUInt16LittleEndian(_bytes.AsSpan(at), (ushort)value);

    /// <summary>Short words: how many letters, whether they take two bytes each, and the letters.</summary>
    public BiffWriter Name(string text, bool longCount = false)
    {
        var wide = IsWide(text);
        _ = longCount ? U16(text.Length) : U8(text.Length);
        return U8(wide ? 1 : 0).Letters(text, wide);
    }

    public BiffWriter Letters(ReadOnlySpan<char> text, bool wide)
    {
        if (wide)
        {
            Encoding.Unicode.GetBytes(text, Room(text.Length * 2));
        }
        else
        {
            Encoding.Latin1.GetBytes(text, Room(text.Length));
        }

        return this;
    }

    /// <summary>Words of any length, which may go on in the next record.</summary>
    /// <param name="looks">From which letter on which font is used.</param>
    public void Text(string text, IReadOnlyList<(int At, int Font)>? looks = null)
    {
        var wide = IsWide(text);
        var rich = looks is { Count: > 0 };
        More(6);
        U16(text.Length).U8((wide ? 1 : 0) | (rich ? 8 : 0));
        if (rich)
        {
            U16(looks!.Count);
        }

        for (var at = 0; at < text.Length;)
        {
            var now = Math.Min(text.Length - at, (Most - Taken) / (wide ? 2 : 1));
            if (now <= 0)
            {
                Next();
                U8(wide ? 1 : 0);
                continue;
            }

            Letters(text.AsSpan(at, now), wide);
            at += now;
        }

        foreach (var (at, font) in looks ?? [])
        {
            More(4);
            U16(at).U16(font);
        }
    }

    /// <summary>Goes on in a new record when this many bytes don't fit any more.</summary>
    private void More(int count)
    {
        if (Taken + count > Most)
        {
            Next();
        }
    }

    private void Next()
    {
        End();
        Start(Continue);
    }

    private static bool IsWide(string text) => text.AsSpan().ContainsAnyExceptInRange('\0', '\u00FF');

    private Span<byte> Room(int count)
    {
        if (Length + count > _bytes.Length)
        {
            if (Length + (long)count > Array.MaxLength)
            {
                throw new ConversionException("This workbook is too big for an old Excel file. Use xlsx instead.");
            }

            Array.Resize(ref _bytes, (int)Math.Min(Array.MaxLength, Math.Max(Length + (long)count, _bytes.Length * 2L)));
        }

        Length += count;
        return _bytes.AsSpan(Length - count, count);
    }
}
