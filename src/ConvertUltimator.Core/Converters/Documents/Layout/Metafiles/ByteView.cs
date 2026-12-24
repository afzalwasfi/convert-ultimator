using System.Buffers.Binary;

namespace ConvertUltimator.Core.Converters.Documents.Layout;

/// <summary>Numbers out of a block of an old binary file. Reading past the end throws ArgumentOutOfRangeException, which readers treat as damage.</summary>
internal readonly ref struct ByteView(ReadOnlySpan<byte> bytes)
{
    public ReadOnlySpan<byte> Bytes { get; } = bytes;

    public int Length => Bytes.Length;

    public byte U8(int at) => Bytes.Slice(at, 1)[0];

    public short I16(int at) => BinaryPrimitives.ReadInt16LittleEndian(Bytes.Slice(at, 2));

    public ushort U16(int at) => BinaryPrimitives.ReadUInt16LittleEndian(Bytes.Slice(at, 2));

    public int I32(int at) => BinaryPrimitives.ReadInt32LittleEndian(Bytes.Slice(at, 4));

    public uint U32(int at) => BinaryPrimitives.ReadUInt32LittleEndian(Bytes.Slice(at, 4));

    /// <summary>Numbers that are not finite would spread through every position after them.</summary>
    public float F32(int at)
    {
        var value = BinaryPrimitives.ReadSingleLittleEndian(Bytes.Slice(at, 4));
        return float.IsFinite(value) ? Math.Clamp(value, -1e9f, 1e9f) : 0;
    }

    public ByteView From(int at) => new(Bytes[at..]);

    public ByteView Part(int at, int length) => new(Bytes.Slice(at, length));

    /// <summary>A count that the file promises, checked against what is really there.</summary>
    public int Count(int at, int start, int size)
    {
        var count = I32(at);
        return count < 0 || start + ((long)count * size) > Length ? throw new ArgumentOutOfRangeException(nameof(at)) : count;
    }
}
