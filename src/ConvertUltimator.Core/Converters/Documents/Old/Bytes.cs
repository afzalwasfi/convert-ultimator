using System.Buffers.Binary;

namespace ConvertUltimator.Core.Converters.Documents.Old;

/// <summary>Reads numbers out of untrusted bytes. Everything outside them reads as 0, so a wrong offset does no harm.</summary>
internal static class Bytes
{
    public static byte U8(this ReadOnlySpan<byte> bytes, int at) => (uint)at < (uint)bytes.Length ? bytes[at] : (byte)0;

    public static ushort U16(this ReadOnlySpan<byte> bytes, int at) => at >= 0 && at <= bytes.Length - 2 ? BinaryPrimitives.ReadUInt16LittleEndian(bytes[at..]) : (ushort)0;

    public static short I16(this ReadOnlySpan<byte> bytes, int at) => (short)bytes.U16(at);

    public static uint U32(this ReadOnlySpan<byte> bytes, int at) => at >= 0 && at <= bytes.Length - 4 ? BinaryPrimitives.ReadUInt32LittleEndian(bytes[at..]) : 0;

    public static int I32(this ReadOnlySpan<byte> bytes, int at) => (int)bytes.U32(at);

    /// <summary>As much of it as there is.</summary>
    public static ReadOnlySpan<byte> Part(this ReadOnlySpan<byte> bytes, long at, long count)
    {
        if (at < 0 || at >= bytes.Length || count <= 0)
        {
            return default;
        }

        return bytes.Slice((int)at, (int)Math.Min(count, bytes.Length - at));
    }
}
