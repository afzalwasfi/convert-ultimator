using System.Buffers.Binary;
using System.Text;

namespace ConvertUltimator.Core.Converters.Documents.Old;

/// <param name="Path">Folders and name with slashes between them, such as "ObjectPool/_1234/Contents".</param>
/// <param name="Class">Which program a storage belongs to; empty when it doesn't say.</param>
internal sealed record CompoundEntry(string Path, bool IsStorage, long Size, Guid Class)
{
    public string Name => Path[(Path.LastIndexOf('/') + 1)..];
}

/// <summary>
/// The container of doc, xls and ppt files: a small file system in one file, with sectors in chains like on an old disk.
/// Nothing in it is trusted: chains may loop, run past the end or claim any size.
/// </summary>
internal sealed class CompoundFile
{
    private const string Damaged = "This file is damaged or is not what its name says.";
    private const long MostBytes = 1L << 30;
    private const int MostEntries = 1 << 15;
    private const int MostNested = 32;

    /// <summary>Numbers from here on mean the end of a chain, a free sector and the like.</summary>
    private const uint LastSector = 0xFFFFFFFA;

    private const int SmallStream = 4096;

    private readonly byte[] _file;
    private readonly int _shift;
    private readonly uint[] _fat;
    private readonly uint[] _smallFat;
    private readonly byte[] _small;
    private readonly List<CompoundEntry> _entries = [];
    private readonly Dictionary<string, (uint Start, long Size)> _streams = new(StringComparer.OrdinalIgnoreCase);

    private CompoundFile(byte[] file)
    {
        _file = file;
        if (file.Length < 512 || !IsOne(file))
        {
            throw new ConversionException(Damaged);
        }

        _shift = U16(30) == 12 ? 12 : 9;
        _fat = ReadFat();
        var folder = Chain(U32(48), (long)MostEntries * 128);
        if (folder.Length < 128)
        {
            throw new ConversionException(Damaged);
        }

        var root = Entry(folder, 0);
        _small = Chain(root.Start, root.Size);
        _smallFat = Numbers(Chain(U32(60), long.MaxValue));
        Walk(folder);
    }

    public static ReadOnlySpan<byte> Signature => [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];

    /// <summary>Every storage and stream, each storage before what is in it.</summary>
    public IReadOnlyList<CompoundEntry> Entries => _entries;

    public static bool IsOne(ReadOnlySpan<byte> start) => start.StartsWith(Signature);

    public static CompoundFile Open(string path)
    {
        using var file = SourceStream.Open(path);
        if (file.Length > MostBytes)
        {
            throw new ConversionException("This file is too big to be opened.");
        }

        var bytes = new byte[file.Length];
        return new CompoundFile(file.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false) is var read && read < bytes.Length ? bytes[..read] : bytes);
    }

    /// <summary>For a container inside another file, such as an embedded object.</summary>
    public static CompoundFile Open(byte[] bytes) => new(bytes);

    public bool Has(string path) => _streams.ContainsKey(path);

    /// <summary>What is directly in a storage; "" for the top.</summary>
    public IEnumerable<CompoundEntry> In(string storage) => _entries.Where(e =>
        storage.Length == 0 ? !e.Path.Contains('/') : e.Path.Length > storage.Length && e.Path[storage.Length] == '/' && e.Path.StartsWith(storage, StringComparison.OrdinalIgnoreCase) && e.Path.IndexOf('/', storage.Length + 1) < 0);

    /// <summary>The whole stream, or null when there is none. Capitals don't matter. Shorter than its size when the file was cut off.</summary>
    public byte[]? Stream(string name)
    {
        if (!_streams.TryGetValue(name, out var stream))
        {
            return null;
        }

        return stream.Size >= SmallStream ? Chain(stream.Start, stream.Size) : SmallChain(stream.Start, (int)stream.Size);
    }

    private uint[] ReadFat()
    {
        // The first 109 places of the table are in the header, the rest in a chain of its own.
        var sectors = Math.Max(1, (_file.Length + (1 << _shift) - 1) >> _shift);
        var most = (sectors >> (_shift - 2)) + 1;
        var places = new List<uint>();
        for (var i = 0; i < 109; i++)
        {
            Place(U32(76 + (i * 4)));
        }

        var next = U32(68);
        for (var n = 0; n <= most && places.Count < most && Sector(next) is { Length: > 0 } more; n++)
        {
            var numbers = more.Length / 4;
            for (var i = 0; i < Math.Min(numbers, (1 << (_shift - 2)) - 1); i++)
            {
                Place(BinaryPrimitives.ReadUInt32LittleEndian(more[(i * 4)..]));
            }

            next = more.Length == 1 << _shift ? BinaryPrimitives.ReadUInt32LittleEndian(more[^4..]) : uint.MaxValue;
        }

        var perSector = 1 << (_shift - 2);
        var fat = new uint[places.Count * perSector];
        Array.Fill(fat, uint.MaxValue);
        for (var p = 0; p < places.Count; p++)
        {
            var sector = Sector(places[p]);
            for (var i = 0; i < sector.Length / 4; i++)
            {
                fat[(p * perSector) + i] = BinaryPrimitives.ReadUInt32LittleEndian(sector[(i * 4)..]);
            }
        }

        return fat;

        void Place(uint sector)
        {
            if (sector < LastSector && places.Count < most)
            {
                places.Add(sector);
            }
        }
    }

    private byte[] Chain(uint start, long size)
    {
        // First the length, so a loop or a false size never takes more memory than the file itself has.
        var limit = Math.Min(size, _file.Length);
        var count = 0;
        long length = 0;
        for (var next = start; length < limit && count <= _fat.Length && Sector(next) is { Length: > 0 } sector; next = next < _fat.Length ? _fat[next] : uint.MaxValue)
        {
            length += sector.Length;
            count++;
        }

        var result = new byte[Math.Min(length, limit)];
        var at = 0;
        for (var next = start; at < result.Length; next = next < _fat.Length ? _fat[next] : uint.MaxValue)
        {
            var sector = Sector(next);
            sector = sector[..Math.Min(sector.Length, result.Length - at)];
            sector.CopyTo(result.AsSpan(at));
            at += sector.Length;
        }

        return result;
    }

    private byte[] SmallChain(uint start, int size)
    {
        // Small streams are kept in 64-byte pieces inside a stream of the root.
        var result = new byte[size];
        var at = 0;
        for (var next = start; at < size && next < _smallFat.Length && next * 64L < _small.Length; next = _smallFat[next])
        {
            var piece = _small.AsSpan((int)next * 64);
            piece = piece[..Math.Min(Math.Min(64, piece.Length), size - at)];
            piece.CopyTo(result.AsSpan(at));
            at += piece.Length;
        }

        return at == size ? result : result[..at];
    }

    /// <summary>Goes through the tree of names. Every entry is taken once, so a tree that bites its own tail ends too.</summary>
    private void Walk(byte[] folder)
    {
        var count = folder.Length / 128;
        var seen = new bool[count];
        seen[0] = true;
        var todo = new Stack<(uint Index, string Storage, int Depth)>();
        todo.Push((BinaryPrimitives.ReadUInt32LittleEndian(folder.AsSpan(76)), "", 0));
        while (todo.TryPop(out var next))
        {
            if (next.Index >= count || seen[next.Index])
            {
                continue;
            }

            seen[next.Index] = true;
            var at = (int)next.Index * 128;
            var path = Add(folder, at, next.Storage);
            todo.Push((BinaryPrimitives.ReadUInt32LittleEndian(folder.AsSpan(at + 72)), next.Storage, next.Depth));
            todo.Push((BinaryPrimitives.ReadUInt32LittleEndian(folder.AsSpan(at + 68)), next.Storage, next.Depth));

            // Long names in deep folders would add up to a lot of memory.
            if (folder[at + 66] == 1 && next.Depth < MostNested)
            {
                todo.Push((BinaryPrimitives.ReadUInt32LittleEndian(folder.AsSpan(at + 76)), path, next.Depth + 1));
            }
        }

        // Streams that a damaged tree doesn't reach are still worth having.
        for (var i = 1; i < count; i++)
        {
            if (!seen[i] && folder[(i * 128) + 66] == 2)
            {
                Add(folder, i * 128, "");
            }
        }
    }

    private string Add(byte[] folder, int at, string storage)
    {
        var length = Math.Clamp(BinaryPrimitives.ReadUInt16LittleEndian(folder.AsSpan(at + 64)) - 2, 0, 62) & ~1;
        var name = Encoding.Unicode.GetString(folder, at, length).Replace('/', '_');
        var path = storage.Length == 0 ? name : storage + "/" + name;
        var (start, size) = Entry(folder, at);
        if (folder[at + 66] == 1)
        {
            _entries.Add(new CompoundEntry(path, true, 0, new Guid(folder.AsSpan(at + 80, 16))));
        }
        else if (folder[at + 66] == 2 && _streams.TryAdd(path, (start, size)))
        {
            _entries.Add(new CompoundEntry(path, false, size, Guid.Empty));
        }

        return path;
    }

    private (uint Start, long Size) Entry(byte[] folder, int at)
    {
        // Version 3 files may have rubbish in the upper half of the size.
        long size = BinaryPrimitives.ReadUInt32LittleEndian(folder.AsSpan(at + 120));
        if (_shift == 12)
        {
            size |= (long)(BinaryPrimitives.ReadUInt32LittleEndian(folder.AsSpan(at + 124)) & 0x7FFFFFFF) << 32;
        }

        return (BinaryPrimitives.ReadUInt32LittleEndian(folder.AsSpan(at + 116)), size);
    }

    /// <summary>Empty when it is outside the file; the last one may be cut short.</summary>
    private ReadOnlySpan<byte> Sector(uint number)
    {
        var at = (number + 1L) << _shift;
        return number >= LastSector || at >= _file.Length ? default : _file.AsSpan((int)at, (int)Math.Min(1 << _shift, _file.Length - at));
    }

    private static uint[] Numbers(byte[] bytes)
    {
        var result = new uint[bytes.Length / 4];
        for (var i = 0; i < result.Length; i++)
        {
            result[i] = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(i * 4));
        }

        return result;
    }

    private uint U32(int at) => BinaryPrimitives.ReadUInt32LittleEndian(_file.AsSpan(at));

    private int U16(int at) => BinaryPrimitives.ReadUInt16LittleEndian(_file.AsSpan(at));
}
