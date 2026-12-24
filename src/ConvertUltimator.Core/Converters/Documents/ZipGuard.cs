using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;

namespace ConvertUltimator.Core.Converters.Documents;

/// <summary>Reads docx, xlsx, epub and OpenDocument packages without trusting them: a few kilobytes can claim to be gigabytes.</summary>
internal sealed class ZipGuard : IDisposable
{
    private const long MostUnpacked = 4L << 30;
    private const long Harmless = 256L << 20;
    private const int MostRatio = 200;
    private const int MostEntries = 50_000;

    /// <summary>For parts that are read into memory as a whole.</summary>
    private const long MostPart = 256L << 20;

    /// <summary>How many elements can stand in one another. Real documents stay far below a hundred.</summary>
    private const int MostDepth = 1000;

    private readonly ZipArchive _zip;
    private readonly Dictionary<string, ZipArchiveEntry> _entries = new(StringComparer.OrdinalIgnoreCase);

    public ZipGuard(string path)
    {
        var file = SourceStream.Open(path);
        try
        {
            _zip = new ZipArchive(file, ZipArchiveMode.Read);
            Check(_zip, file.Length);
        }
        catch (InvalidDataException ex)
        {
            file.Dispose();
            throw new ConversionException(Office.PasswordCheck.IsLocked(path) ? Office.PasswordCheck.Message : "This file is damaged or is not what its name says.", ex);
        }
        catch
        {
            file.Dispose();
            throw;
        }

        foreach (var entry in _zip.Entries)
        {
            _entries.TryAdd(entry.FullName.Replace('\\', '/').TrimStart('/'), entry);
        }
    }

    /// <summary>Checks a file that something else is going to read. Files that aren't packages are fine.</summary>
    public static void CheckFile(string path)
    {
        using var file = SourceStream.Open(path);
        Span<byte> start = stackalloc byte[4];
        if (file.ReadAtLeast(start, 4, throwOnEndOfStream: false) == 4 && start.SequenceEqual("PK\x3\x4"u8))
        {
            file.Dispose();
            using var _ = new ZipGuard(path);
        }
    }

    public static void Check(ZipArchive zip, long packed)
    {
        var total = zip.Entries.Sum(e => Math.Min(e.Length, long.MaxValue / MostEntries / 2));
        if (zip.Entries.Count > MostEntries || total > MostUnpacked || (total > Harmless && total / Math.Max(packed, 1) > MostRatio))
        {
            throw new ConversionException("This file unpacks to far more than its size, so it was not opened.");
        }
    }

    public bool Has(string name) => _entries.ContainsKey(name);

    public IEnumerable<string> Names => _entries.Keys;

    /// <summary>Stops when a part turns out longer than it claimed.</summary>
    public Stream Open(string name, long most = MostUnpacked) => _entries.TryGetValue(name, out var entry)
        ? new Limited(entry.Open(), Math.Min(entry.Length, most))
        : throw new ConversionException("This file is damaged: a part of it is missing.");

    public byte[] Bytes(string name)
    {
        using var part = Open(name, MostPart);
        using var copy = new MemoryStream();
        part.CopyTo(copy);
        return copy.ToArray();
    }

    /// <summary>Null when there is no such part.</summary>
    public XDocument? Xml(string name)
    {
        if (!Has(name))
        {
            return null;
        }

        // Whatever reads a tree goes from level to level by calling itself, and running out of room for that can't be caught.
        using (var check = XmlReader(name, MostPart))
        {
            while (check.Read())
            {
                if (check.Depth > MostDepth)
                {
                    throw new ConversionException("This file is nested far deeper than any real document, so it was not opened.");
                }
            }
        }

        using var reader = XmlReader(name, MostPart);
        return XDocument.Load(reader, LoadOptions.PreserveWhitespace);
    }

    /// <summary>No DTD is read, so entities can neither grow without end nor pull in other files.</summary>
    public XmlReader XmlReader(string name, long most = MostUnpacked) => System.Xml.XmlReader.Create(Open(name, most), new XmlReaderSettings
    {
        DtdProcessing = DtdProcessing.Ignore,
        XmlResolver = null,
        CloseInput = true,
        CheckCharacters = false,
    });

    /// <summary>Where a relationship or link in one part points: "word/document.xml" and "../media/a.png".</summary>
    public static string Resolve(string part, string target)
    {
        if (target.StartsWith('/'))
        {
            return target[1..];
        }

        var parts = new List<string>(part.Split('/')[..^1]);
        foreach (var piece in target.Split('/'))
        {
            if (piece == "..")
            {
                parts.RemoveRange(Math.Max(0, parts.Count - 1), Math.Min(1, parts.Count));
            }
            else if (piece is not ("." or ""))
            {
                parts.Add(piece);
            }
        }

        return string.Join('/', parts);
    }

    public void Dispose() => _zip.Dispose();

    private sealed class Limited(Stream inner, long left) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(Span<byte> buffer)
        {
            var read = inner.Read(buffer);
            left -= read;
            return left >= 0 ? read : throw new ConversionException("This file unpacks to more than it says, so it was not opened.");
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
