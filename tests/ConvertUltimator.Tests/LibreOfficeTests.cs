using System.Buffers.Binary;
using System.Text;

namespace ConvertUltimator.Tests;

public sealed class LibreOfficeTests
{
    /// <summary>The old Office container with one stream in it.</summary>
    internal static byte[] Compound(string name, byte[] content)
    {
        var sectors = (content.Length + 511) / 512;
        var file = new byte[512 * (3 + sectors)];
        ((ReadOnlySpan<byte>)[0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1]).CopyTo(file);
        void U32(int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(at), value);
        file[30] = 9;
        file[32] = 6;
        U32(44, 1);
        U32(48, 1);
        U32(56, 4096);
        U32(60, 0xFFFFFFFE);
        U32(68, 0xFFFFFFFE);
        file.AsSpan(76, 436).Fill(0xFF);
        U32(76, 0);

        // Sector 0 is the table of chains, 1 the folder, the rest the stream.
        file.AsSpan(512, 512).Fill(0xFF);
        U32(512, 0xFFFFFFFD);
        U32(516, 0xFFFFFFFE);
        for (var i = 0; i < sectors; i++)
        {
            U32(520 + (i * 4), i == sectors - 1 ? 0xFFFFFFFE : (uint)(i + 3));
        }

        void Entry(int at, string title, byte kind, uint child, uint start, uint size)
        {
            Encoding.Unicode.GetBytes(title).CopyTo(file, at);
            BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(at + 64), (ushort)((title.Length + 1) * 2));
            file[at + 66] = kind;
            file[at + 67] = 1;
            U32(at + 68, 0xFFFFFFFF);
            U32(at + 72, 0xFFFFFFFF);
            U32(at + 76, child);
            U32(at + 116, start);
            U32(at + 120, size);
        }

        Entry(1024, "Root Entry", 5, 1, 0xFFFFFFFE, 0);
        Entry(1152, name, 2, 0xFFFFFFFF, 2, (uint)content.Length);
        content.CopyTo(file, 1536);
        return file;
    }
}
