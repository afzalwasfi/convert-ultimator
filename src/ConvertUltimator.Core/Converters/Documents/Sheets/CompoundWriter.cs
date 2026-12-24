using System.Buffers.Binary;
using System.Text;

namespace ConvertUltimator.Core.Converters.Documents.Sheets;

/// <summary>Writes the container of old Office files: a small file system of blocks of 512 bytes.</summary>
internal static class CompoundWriter
{
    private const int Block = 512;
    private const int Links = Block / 4;
    private const int InHeader = 109;

    /// <summary>Smaller streams would have to go into a container of their own, so they are made this long.</summary>
    private const int Least = 4096;

    private const uint End = 0xFFFFFFFE;
    private const uint Free = 0xFFFFFFFF;

    /// <param name="streams">Names in the order the format sorts them: shorter ones first.</param>
    public static void Write(Stream output, IReadOnlyList<(string Name, ReadOnlyMemory<byte> Bytes)> streams)
    {
        var sizes = streams.Select(s => Blocks(Math.Max(Least, (long)s.Bytes.Length), Block)).ToArray();
        var folder = Blocks((streams.Count + 1) * 128, Block);
        var own = sizes.Sum() + folder;

        // The table of blocks also lists itself and the list of its own blocks.
        long table = 0, list = 0;
        for (var again = true; again;)
        {
            var (moreTable, moreList) = (Blocks(own + table + list, Links), Blocks(Math.Max(0, table - InHeader), Links - 1));
            again = moreTable != table || moreList != list;
            (table, list) = (moreTable, moreList);
        }

        if ((own + table + list) * Block > int.MaxValue)
        {
            throw new ConversionException("This workbook is too big for an old Excel file. Use xlsx instead.");
        }

        Span<byte> header = stackalloc byte[Block];
        header.Clear();
        ((ReadOnlySpan<byte>)[0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1]).CopyTo(header);
        U16(header, 24, 0x3E);
        U16(header, 26, 3);
        U16(header, 28, 0xFFFE);
        U16(header, 30, 9);
        U16(header, 32, 6);
        U32(header, 44, (uint)table);
        U32(header, 48, (uint)(own - folder));
        U32(header, 56, Least);
        U32(header, 60, End);
        U32(header, 68, list == 0 ? End : (uint)(own + table));
        U32(header, 72, (uint)list);
        for (var i = 0; i < InHeader; i++)
        {
            U32(header, 76 + (i * 4), i < table ? (uint)(own + i) : Free);
        }

        output.Write(header);
        foreach (var (_, bytes) in streams)
        {
            output.Write(bytes.Span);
            Pad(output, bytes.Length < Least ? Least - bytes.Length : (int)((Block - (bytes.Length % Block)) % Block));
        }

        Folder(output, streams, sizes);

        // Which block follows which.
        var links = new uint[table * Links];
        Array.Fill(links, Free);
        var at = 0;
        foreach (var size in (IEnumerable<long>)[.. sizes, folder])
        {
            for (var i = 0; i < size; i++, at++)
            {
                links[at] = i + 1 < size ? (uint)(at + 1) : End;
            }
        }

        Array.Fill(links, 0xFFFFFFFD, at, (int)table);
        Array.Fill(links, 0xFFFFFFFC, at + (int)table, (int)list);
        Span<byte> four = stackalloc byte[4];
        foreach (var link in links)
        {
            Put(output, four, link);
        }

        for (var i = 0; i < list; i++)
        {
            for (var j = 0; j < Links - 1; j++)
            {
                var number = InHeader + ((long)i * (Links - 1)) + j;
                Put(output, four, number < table ? (uint)(own + number) : Free);
            }

            Put(output, four, i + 1 < list ? (uint)(own + table + i + 1) : End);
        }
    }

    private static void Folder(Stream output, IReadOnlyList<(string Name, ReadOnlyMemory<byte> Bytes)> streams, long[] sizes)
    {
        Entry("Root Entry", 5, Free, 1, End, 0);
        long start = 0;
        for (var i = 0; i < streams.Count; i++)
        {
            Entry(streams[i].Name, 2, i + 1 < streams.Count ? (uint)(i + 2) : Free, Free, (uint)start, Math.Max(Least, streams[i].Bytes.Length));
            start += sizes[i];
        }

        Span<byte> none = stackalloc byte[128];
        none.Clear();
        none[68..80].Fill(0xFF);
        for (var i = streams.Count + 1; i % 4 != 0; i++)
        {
            output.Write(none);
        }

        void Entry(string name, byte kind, uint next, uint child, uint first, long length)
        {
            Span<byte> entry = stackalloc byte[128];
            entry.Clear();
            U16(entry, 64, (ushort)((Encoding.Unicode.GetBytes(name, entry) / 2 * 2) + 2));
            entry[66] = kind;

            // Black, and the ones that come after another one red: they form a tree.
            entry[67] = (byte)(kind == 5 || first == 0 ? 1 : 0);
            U32(entry, 68, Free);
            U32(entry, 72, next);
            U32(entry, 76, child);
            U32(entry, 116, first);
            U32(entry, 120, (uint)length);
            output.Write(entry);
        }
    }

    private static long Blocks(long size, int block) => (size + block - 1) / block;

    private static void Pad(Stream output, int count)
    {
        Span<byte> none = stackalloc byte[Block];
        none.Clear();
        for (; count > 0; count -= Block)
        {
            output.Write(none[..Math.Min(count, Block)]);
        }
    }

    private static void Put(Stream output, Span<byte> four, uint value)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(four, value);
        output.Write(four);
    }

    private static void U16(Span<byte> bytes, int at, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(bytes[at..], value);

    private static void U32(Span<byte> bytes, int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(bytes[at..], value);
}
