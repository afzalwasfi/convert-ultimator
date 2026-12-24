using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace ConvertUltimator.Core.Converters.Documents.Office;

/// <summary>Tells whether an office file needs a password, by looking for the marks each format puts in the clear.</summary>
internal static class PasswordCheck
{
    public const string Message = "This file has a password, so open it, save a copy without one and convert that.";

    public static bool IsLocked(string path)
    {
        try
        {
            using var file = SourceStream.Open(path);
            Span<byte> start = stackalloc byte[8];
            if (file.ReadAtLeast(start, 8, throwOnEndOfStream: false) < 8)
            {
                return false;
            }

            file.Position = 0;
            return start[..2].SequenceEqual("PK"u8) ? IsLockedZip(file) : start.SequenceEqual(CompoundFile.Signature) && IsLockedCompound(new CompoundFile(file));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>LibreOffice opens anything it doesn't know as text, and would make pages of nonsense from it.</summary>
    public static bool IsUnreadable(string path, string format)
    {
        if (format is not ("doc" or "xls" or "ppt" or "docx" or "xlsx" or "pptx" or "odt" or "ods" or "odp"))
        {
            return false;
        }

        try
        {
            using var file = SourceStream.Open(path);
            Span<byte> start = stackalloc byte[512];
            start = start[..file.ReadAtLeast(start, start.Length, throwOnEndOfStream: false)];
            if (start.StartsWith(CompoundFile.Signature))
            {
                var inside = new CompoundFile(file);
                return !new[] { "WordDocument", "Workbook", "Book", "PowerPoint Document", "EncryptedPackage" }.Any(inside.Has);
            }

            // Packages; web pages and rich text under a Word name, which are text; Word 2 and Excel 4 files, which have their own marks.
            return !start.StartsWith("PK"u8) && !start.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]) && !start.StartsWith((ReadOnlySpan<byte>)[0xDB, 0xA5])
                && !(start.Length > 1 && start[0] == 9 && start[1] is 0 or 2 or 4) && start.Contains((byte)0);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException)
        {
            // Whoever reads it next says what is wrong.
            return false;
        }
    }

    /// <summary>OpenDocument lists how each part is encrypted.</summary>
    private static bool IsLockedZip(Stream file)
    {
        using var zip = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
        if (zip.GetEntry("META-INF/manifest.xml") is not { Length: < 16_000_000 } manifest)
        {
            return false;
        }

        using var reader = new StreamReader(manifest.Open());
        return reader.ReadToEnd().Contains("encryption-data", StringComparison.Ordinal);
    }

    private static bool IsLockedCompound(CompoundFile file)
    {
        // docx, xlsx and pptx with a password are wrapped in the old container.
        if (file.Has("EncryptedPackage") || file.Has("EncryptedSummary"))
        {
            return true;
        }

        if (file.Read("WordDocument", 12) is { Length: 12 } word)
        {
            return (word[11] & 1) != 0;
        }

        if (file.Read("Current User", 16) is { Length: 16 } user)
        {
            return BinaryPrimitives.ReadUInt32LittleEndian(user.AsSpan(12)) == 0xF3D1C4DF;
        }

        // Excel: a FILEPASS record near the start of the book.
        var book = file.Read("Workbook", 4096) ?? file.Read("Book", 4096) ?? [];
        for (var at = 0; at + 4 <= book.Length;)
        {
            var type = BinaryPrimitives.ReadUInt16LittleEndian(book.AsSpan(at));
            if (type is 0x2F or 0x0A)
            {
                return type == 0x2F;
            }

            at += 4 + BinaryPrimitives.ReadUInt16LittleEndian(book.AsSpan(at + 2));
        }

        return false;
    }

    /// <summary>Just enough of the old Office container (a small file system) to read the start of a stream.</summary>
    private sealed class CompoundFile
    {
        private const uint LastSector = 0xFFFFFFFA;

        private readonly Stream _file;
        private readonly int _sector;
        private readonly uint[] _fat;
        private readonly Dictionary<string, (uint Start, long Size)> _streams = new(StringComparer.OrdinalIgnoreCase);
        private readonly uint _smallFat;
        private readonly (uint Start, long Size) _root;

        public CompoundFile(Stream file)
        {
            _file = file;
            var header = ReadAt(0, 512);
            _sector = 1 << Math.Clamp((int)header[30], 9, 12);
            _smallFat = U32(header, 60);

            // The first 109 places are in the header; that covers files up to about 7 MB, the rest is a chain.
            var places = Enumerable.Range(0, 109).Select(i => U32(header, 76 + (i * 4))).Where(s => s < LastSector).ToList();
            for (var (next, n) = (U32(header, 68), 0); next < LastSector && n < 4096; n++)
            {
                var more = Sector(next);
                places.AddRange(Enumerable.Range(0, (_sector / 4) - 1).Select(i => U32(more, i * 4)).Where(s => s < LastSector));
                next = U32(more, _sector - 4);
            }

            _fat = [.. places.SelectMany(p => Numbers(Sector(p)))];
            var folder = Chain(U32(header, 48), 1 << 20);
            for (var at = 0; at + 128 <= folder.Length; at += 128)
            {
                var length = Math.Clamp(BinaryPrimitives.ReadUInt16LittleEndian(folder.AsSpan(at + 64)) - 2, 0, 62);
                var entry = (U32(folder, at + 116), (long)U32(folder, at + 120));
                if (folder[at + 66] == 5)
                {
                    _root = entry;
                }
                else if (folder[at + 66] == 2)
                {
                    _streams.TryAdd(Encoding.Unicode.GetString(folder, at, length), entry);
                }
            }
        }

        public static ReadOnlySpan<byte> Signature => [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];

        public bool Has(string name) => _streams.ContainsKey(name);

        /// <summary>Up to <paramref name="count"/> bytes from the start, or null without such a stream.</summary>
        public byte[]? Read(string name, int count)
        {
            if (!_streams.TryGetValue(name, out var stream))
            {
                return null;
            }

            count = (int)Math.Min(count, stream.Size);
            if (stream.Size >= 4096)
            {
                return Chain(stream.Start, count)[..count];
            }

            // Small streams live in 64-byte pieces inside the root's stream.
            var fat = Numbers(Chain(_smallFat, 1 << 20)).ToArray();
            var pieces = Chain(_root.Start, 1 << 22);
            var result = new List<byte>();
            for (var next = stream.Start; next < fat.Length && result.Count < count; next = fat[next])
            {
                result.AddRange(pieces.Skip((int)next * 64).Take(64));
            }

            return [.. result.Take(count)];
        }

        private byte[] Chain(uint start, int most)
        {
            var result = new MemoryStream();
            for (var next = start; next < _fat.Length && result.Length < most; next = _fat[next])
            {
                result.Write(Sector(next));
            }

            return result.ToArray();
        }

        private byte[] Sector(uint number) => ReadAt((number + 1L) * _sector, _sector);

        private byte[] ReadAt(long position, int count)
        {
            var bytes = new byte[count];
            _file.Position = position;
            _file.ReadAtLeast(bytes, count, throwOnEndOfStream: false);
            return bytes;
        }

        private static uint U32(byte[] bytes, int at) => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at));

        private static IEnumerable<uint> Numbers(byte[] bytes) => Enumerable.Range(0, bytes.Length / 4).Select(i => U32(bytes, i * 4));
    }
}
