using System.Buffers.Binary;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Layout;

/// <summary>
/// Makes a copy of a font that holds only the letters a document uses. A PDF carries its fonts with it, and one Chinese or Japanese font is
/// bigger than most documents. Letters keep their numbers; the ones not used become empty.
/// </summary>
internal static class FontTrim
{
    private const int MaxDepth = 8;

    /// <summary>What a PDF reader needs. Without the rest nothing is lost, as the letters are already in place.</summary>
    private static readonly string[] Kept = ["cvt ", "fpgm", "head", "hhea", "hmtx", "maxp", "name", "OS/2", "prep"];

    /// <returns>Null when it can't be made smaller; the whole font is then used.</returns>
    public static SKTypeface? Make(SKTypeface face, IReadOnlySet<ushort> used)
    {
        // A font with sliding weights has its letters worked out as it is opened, and colour letters are drawn as pictures.
        if (face.VariationDesignParameterCount > 0)
        {
            return null;
        }

        try
        {
            var tags = face.GetTableTags().Select(Name).ToHashSet(StringComparer.Ordinal);
            if (tags.Contains("COLR") || tags.Contains("CBDT") || tags.Contains("sbix") || !tags.Contains("head") || !tags.Contains("maxp"))
            {
                return null;
            }

            var tables = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (var tag in Kept.Where(tags.Contains))
            {
                tables[tag] = Table(face, tag);
            }

            var count = BinaryPrimitives.ReadUInt16BigEndian(tables["maxp"].AsSpan(4));
            var outlines = tags.Contains("glyf") && tags.Contains("loca");
            if (outlines)
            {
                var wide = BinaryPrimitives.ReadInt16BigEndian(tables["head"].AsSpan(50)) != 0;
                (tables["glyf"], tables["loca"]) = Outlines(Table(face, "glyf"), Table(face, "loca"), wide, count, used);

                // The new list of places is always the wide kind.
                BinaryPrimitives.WriteInt16BigEndian(tables["head"].AsSpan(50), 1);
            }
            else if (tags.Contains("CFF ") && CompactOutlines.Trim(Table(face, "CFF "), used) is { } compact)
            {
                tables["CFF "] = compact;
            }
            else
            {
                return null;
            }

            if (tables.TryGetValue("hhea", out var line) && tables.TryGetValue("hmtx", out var widths))
            {
                // Unused widths become zeros, which pack to nothing.
                var full = BinaryPrimitives.ReadUInt16BigEndian(line.AsSpan(34));
                for (var g = 1; g < full - 1; g++)
                {
                    if (!used.Contains((ushort)g))
                    {
                        widths.AsSpan(g * 4, 4).Clear();
                    }
                }
            }

            tables["cmap"] = Characters(face, used);
            tables["post"] = NoNames();

            using var data = SKData.CreateCopy(File(tables, outlines ? 0x00010000u : 0x4F54544Fu));
            var made = SKTypeface.FromData(data);
            if (made is not null && made.GlyphCount != face.GlyphCount)
            {
                made.Dispose();
                return null;
            }

            return made;
        }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or OverflowException or InvalidDataException or InvalidOperationException)
        {
            // An unusual font. It is used whole.
            return null;
        }
    }

    /// <summary>Which character each letter in use stands for.</summary>
    private static byte[] Characters(SKTypeface face, IReadOnlySet<ushort> used)
    {
        using var font = new SKFont(face);
        var pairs = new List<(int Point, ushort Glyph)>();
        var points = new int[0x1000];
        for (var from = 0; from < 0x32000; from += points.Length)
        {
            for (var i = 0; i < points.Length; i++)
            {
                points[i] = from + i;
            }

            var glyphs = font.GetGlyphs(points);
            for (var i = 0; i < glyphs.Length; i++)
            {
                if (glyphs[i] != 0 && used.Contains(glyphs[i]))
                {
                    pairs.Add((from + i, glyphs[i]));
                }
            }
        }

        // One table for all of Unicode, one group for each character.
        var table = new byte[12 + 16 + (pairs.Count * 12)];
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(4), 3);
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(6), 10);
        BinaryPrimitives.WriteUInt32BigEndian(table.AsSpan(8), 12);
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(12), 12);
        BinaryPrimitives.WriteUInt32BigEndian(table.AsSpan(16), (uint)(table.Length - 12));
        BinaryPrimitives.WriteUInt32BigEndian(table.AsSpan(24), (uint)pairs.Count);
        for (var i = 0; i < pairs.Count; i++)
        {
            var group = table.AsSpan(28 + (i * 12));
            BinaryPrimitives.WriteUInt32BigEndian(group, (uint)pairs[i].Point);
            BinaryPrimitives.WriteUInt32BigEndian(group[4..], (uint)pairs[i].Point);
            BinaryPrimitives.WriteUInt32BigEndian(group[8..], pairs[i].Glyph);
        }

        return table;
    }

    private static byte[] NoNames()
    {
        var table = new byte[32];
        BinaryPrimitives.WriteUInt32BigEndian(table, 0x00030000);
        return table;
    }

    private static byte[] Table(SKTypeface face, string tag) => face.GetTableData(Number(tag));

    private static uint Number(string tag) => (uint)((tag[0] << 24) | (tag[1] << 16) | (tag[2] << 8) | tag[3]);

    private static string Name(uint tag) => new([(char)(tag >> 24), (char)((tag >> 16) & 255), (char)((tag >> 8) & 255), (char)(tag & 255)]);

    private static (byte[] Glyphs, byte[] Places) Outlines(byte[] glyphs, byte[] places, bool wide, int count, IReadOnlySet<ushort> used)
    {
        int Place(int i) => wide ? checked((int)BinaryPrimitives.ReadUInt32BigEndian(places.AsSpan(i * 4))) : BinaryPrimitives.ReadUInt16BigEndian(places.AsSpan(i * 2)) * 2;

        var keep = new HashSet<int> { 0 };
        foreach (var glyph in used)
        {
            Add(glyph, 0);
        }

        using var made = new MemoryStream();
        var newPlaces = new byte[(count + 1) * 4];
        for (var i = 0; i < count; i++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(newPlaces.AsSpan(i * 4), (uint)made.Length);
            if (keep.Contains(i))
            {
                var start = Place(i);
                made.Write(glyphs, start, Place(i + 1) - start);
                while (made.Length % 4 != 0)
                {
                    made.WriteByte(0);
                }
            }
        }

        BinaryPrimitives.WriteUInt32BigEndian(newPlaces.AsSpan(count * 4), (uint)made.Length);
        return (made.ToArray(), newPlaces);

        // Letters such as é are put together from others.
        void Add(int glyph, int depth)
        {
            if (glyph >= count || depth > MaxDepth || !keep.Add(glyph))
            {
                return;
            }

            var at = Place(glyph);
            if (Place(glyph + 1) - at < 12 || BinaryPrimitives.ReadInt16BigEndian(glyphs.AsSpan(at)) >= 0)
            {
                return;
            }

            at += 10;
            while (true)
            {
                var flags = BinaryPrimitives.ReadUInt16BigEndian(glyphs.AsSpan(at));
                Add(BinaryPrimitives.ReadUInt16BigEndian(glyphs.AsSpan(at + 2)), depth + 1);
                at += 4 + ((flags & 1) != 0 ? 4 : 2) + ((flags & 8) != 0 ? 2 : (flags & 0x40) != 0 ? 4 : (flags & 0x80) != 0 ? 8 : 0);
                if ((flags & 0x20) == 0)
                {
                    return;
                }
            }
        }
    }

    private static byte[] File(SortedDictionary<string, byte[]> tables, uint kind)
    {
        var head = 12 + (tables.Count * 16);
        var size = head + tables.Values.Sum(t => (t.Length + 3) & ~3);
        var file = new byte[size];
        BinaryPrimitives.WriteUInt32BigEndian(file, kind);
        BinaryPrimitives.WriteUInt16BigEndian(file.AsSpan(4), (ushort)tables.Count);
        var power = (int)Math.Log2(tables.Count);
        BinaryPrimitives.WriteUInt16BigEndian(file.AsSpan(6), (ushort)(16 << power));
        BinaryPrimitives.WriteUInt16BigEndian(file.AsSpan(8), (ushort)power);
        BinaryPrimitives.WriteUInt16BigEndian(file.AsSpan(10), (ushort)((tables.Count * 16) - (16 << power)));

        var entry = 12;
        var at = head;
        foreach (var (tag, data) in tables)
        {
            data.CopyTo(file, at);
            BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(entry), Number(tag));
            BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(entry + 4), Sum(file.AsSpan(at, (data.Length + 3) & ~3)));
            BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(entry + 8), (uint)at);
            BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(entry + 12), (uint)data.Length);
            entry += 16;
            at += (data.Length + 3) & ~3;
        }

        return file;
    }

    private static uint Sum(ReadOnlySpan<byte> data)
    {
        var sum = 0u;
        for (var i = 0; i < data.Length; i += 4)
        {
            sum = unchecked(sum + BinaryPrimitives.ReadUInt32BigEndian(data[i..]));
        }

        return sum;
    }
}

/// <summary>The same for the other way fonts store their letters ("CFF"), found in many .otf files. Every offset is rewritten in place, so nothing else moves.</summary>
internal static class CompactOutlines
{
    private const byte EndOfLetter = 14;

    /// <summary>
    /// The list of letters is one block of data with a table of places in front. Unused letters are overwritten with "end of letter" and zeros, so the file keeps its
    /// length but packs to almost nothing inside the PDF, which is what counts.
    /// </summary>
    public static byte[]? Trim(byte[] font, IReadOnlySet<ushort> used)
    {
        var data = (byte[])font.Clone();
        var at = (int)data[2];
        at = Skip(data, at);
        var (topStart, topEnd) = Item(data, at, 0);
        var letters = 0;
        var numbers = new List<int>();
        for (var i = topStart; i < topEnd;)
        {
            var b = data[i];
            if (b <= 21)
            {
                var command = b == 12 ? 1200 + data[++i] : b;
                if (command == 17 && numbers.Count > 0)
                {
                    letters = numbers[^1];
                }

                numbers.Clear();
                i++;
            }
            else
            {
                numbers.Add(Number(data, ref i));
            }
        }

        if (letters <= 0)
        {
            return null;
        }

        var count = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(letters));
        for (var g = 1; g < count; g++)
        {
            if (!used.Contains((ushort)g))
            {
                var (start, end) = Item(data, letters, g);
                data.AsSpan(start, end - start).Clear();
                if (end > start)
                {
                    data[start] = EndOfLetter;
                }
            }
        }

        return data;
    }

    private static int Number(byte[] data, ref int i)
    {
        var b = data[i];
        switch (b)
        {
            case >= 32 and <= 246:
                i++;
                return b - 139;
            case >= 247 and <= 250:
                i += 2;
                return ((b - 247) * 256) + data[i - 1] + 108;
            case >= 251 and <= 254:
                i += 2;
                return (-(b - 251) * 256) - data[i - 1] - 108;
            case 28:
                i += 3;
                return BinaryPrimitives.ReadInt16BigEndian(data.AsSpan(i - 2));
            case 29:
                i += 5;
                return BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(i - 4));
            case 30:
                i++;
                while ((data[i] & 15) != 15 && data[i] >> 4 != 15)
                {
                    i++;
                }

                i++;
                return 0;
            default:
                throw new InvalidDataException();
        }
    }

    private static int Offset(byte[] data, int at, int size)
    {
        var value = 0;
        for (var i = 0; i < size; i++)
        {
            value = checked((value << 8) | data[at + i]);
        }

        return value;
    }

    private static (int Start, int End) Item(byte[] data, int index, int item)
    {
        var count = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(index));
        var size = data[index + 2];
        var body = index + 3 + ((count + 1) * size) - 1;
        return (body + Offset(data, index + 3 + (item * size), size), body + Offset(data, index + 3 + ((item + 1) * size), size));
    }

    private static int Skip(byte[] data, int index)
    {
        var count = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(index));
        return count == 0 ? index + 2 : Item(data, index, count - 1).End;
    }
}
