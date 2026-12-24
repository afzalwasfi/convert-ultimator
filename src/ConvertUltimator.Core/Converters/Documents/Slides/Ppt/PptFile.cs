using System.Text;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Old;
using ConvertUltimator.Core.Converters.Documents.Old.Art;

namespace ConvertUltimator.Core.Converters.Documents.Slides.Ppt;

/// <summary>
/// The parts of an old PowerPoint file. Every save adds the changed parts and a list of where they are to the end,
/// so the newest list counts, and older ones for whatever it doesn't name.
/// </summary>
internal sealed class PptFile
{
    private const int MostEdits = 10_000;
    private const int MostObjects = 1_000_000;

    private readonly Dictionary<int, int> _places = [];

    private PptFile(byte[] bytes, byte[]? pictures)
    {
        Bytes = bytes;
        Pictures = pictures;
    }

    public byte[] Bytes { get; }

    public byte[]? Pictures { get; }

    public ArtRecord Document { get; private set; }

    public string? Title { get; private init; }

    public string? Author { get; private init; }

    public static PptFile Open(CompoundFile file)
    {
        // Files for PowerPoint 95 and 97 at once have the newer version in a storage of its own.
        var folder = file.Has("PP97_DUALSTORAGE/PowerPoint Document") ? "PP97_DUALSTORAGE/" : string.Empty;
        if (file.Stream(folder + "PowerPoint Document") is not { } bytes)
        {
            throw new ConversionException(file.Has("PP40") || file.Has("PP30") ? TooOld : file.Has("WordDocument") || file.Has("Workbook") ? "This file is not a presentation, although its name says so." : Damaged);
        }

        var (title, author) = About(file.Stream("\u0005SummaryInformation"));
        var result = new PptFile(bytes, file.Stream(folder + "Pictures")) { Title = title, Author = author };
        var user = file.Stream(folder + "Current User");
        if (user is { Length: >= 20 } && new ByteView(user).U32(12) == 0xF3D1C4DF)
        {
            throw new ConversionException(Office.PasswordCheck.Message);
        }

        // Without a good hint the last edit is searched for, as it is near the end.
        if ((user is not { Length: >= 20 } || !result.Follow(new ByteView(user).U32(16))) && !result.Search())
        {
            // Newer files start with a record of kind 1000, also when their end is missing.
            throw new ConversionException(user is null && !(bytes.Length >= 4 && new ByteView(bytes).U16(2) == 1000) ? TooOld : Damaged);
        }

        return result;
    }

    public const string Damaged = "This presentation is damaged and can't be read.";
    private const string TooOld = "This presentation was made by PowerPoint 95 or older. Open it in PowerPoint or LibreOffice, save it as pptx and convert that.";

    /// <summary>A part by its number, such as a slide.</summary>
    public ArtRecord? Object(int number) => _places.TryGetValue(number, out var at) && at >= 0 && at + 8 <= Bytes.Length ? ArtRecords.At(Bytes, at, Bytes.Length) : null;

    public IEnumerable<ArtRecord> Inside(ArtRecord record) => ArtRecords.Read(Bytes, record);

    public ArtRecord? Find(ArtRecord record, int kind) => ArtRecords.Find(Bytes, record, kind);

    public ByteView View(ArtRecord record) => ArtRecords.View(Bytes, record);

    /// <summary>Text that is stored as a record of its own, such as an address.</summary>
    public string Text(ArtRecord record)
    {
        var text = Encoding.Unicode.GetString(Bytes, record.Body, record.Length & ~1);
        var end = text.IndexOf('\0');
        return end >= 0 ? text[..end] : text;
    }

    private bool Follow(uint start)
    {
        var document = 0;
        var seen = new HashSet<uint>();
        for (var at = start; at != 0 && seen.Count < MostEdits && seen.Add(at);)
        {
            if (at + 36 > Bytes.Length || ArtRecords.At(Bytes, (int)at, Bytes.Length) is not { Kind: 0xFF5, Length: >= 28 } edit)
            {
                break;
            }

            var view = View(edit);
            var list = view.U32(12);
            document = document == 0 ? view.I32(16) : document;
            if (edit.Length >= 32 && view.U32(28) != 0)
            {
                throw new ConversionException(Office.PasswordCheck.Message);
            }

            if (list + 8 <= Bytes.Length && ArtRecords.At(Bytes, (int)list, Bytes.Length) is { Kind: 0x1772 } places)
            {
                Places(places);
            }

            at = view.U32(8);
        }

        if (Object(document) is { Kind: 0x3E8 } found)
        {
            Document = found;
            return true;
        }

        return false;
    }

    private void Places(ArtRecord record)
    {
        var view = View(record);
        for (var at = 0; at + 4 <= view.Length;)
        {
            var head = view.U32(at);
            at += 4;
            var number = (int)(head & 0xFFFFF);
            for (var count = head >> 20; count > 0 && at + 4 <= view.Length && _places.Count < MostObjects; count--, number++, at += 4)
            {
                _places.TryAdd(number, (int)Math.Min(view.U32(at), int.MaxValue));
            }
        }
    }

    private bool Search()
    {
        // The head of such a record: version 0, type 0x0FF5 and a length of 28 or 32.
        ReadOnlySpan<byte> bytes = Bytes;
        ReadOnlySpan<byte> kind = [0, 0, 0xF5, 0x0F];
        for (var left = bytes; left.LastIndexOf(kind) is >= 0 and var at; left = left[..at])
        {
            if (at + 36 <= bytes.Length && new ByteView(bytes).U32(at + 4) is 28 or 32)
            {
                _places.Clear();
                if (Follow((uint)at))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Title and author, which all Office files keep in the same place.</summary>
    private static (string? Title, string? Author) About(byte[]? bytes)
    {
        string? title = null, author = null;
        try
        {
            if (bytes is null)
            {
                return default;
            }

            var view = new ByteView(bytes);
            var set = view.From(view.I32(44));
            var count = Math.Clamp(set.I32(4), 0, 100);
            var page = 1252;
            for (var pass = 0; pass < 2; pass++)
            {
                for (var i = 0; i < count; i++)
                {
                    var (name, at) = (set.I32(8 + (i * 8)), set.I32(12 + (i * 8)));
                    if (pass == 0 && name == 1)
                    {
                        page = set.U16(at + 4);
                    }
                    else if (pass == 1 && name is 2 or 4 && set.I32(at) is 30 or 31)
                    {
                        var wide = set.I32(at) == 31 || page == 1200;
                        var length = Math.Clamp(set.I32(at + 4) * (set.I32(at) == 31 ? 2 : 1), 0, 2000);
                        var text = (wide ? Encoding.Unicode : page == 65001 ? Encoding.UTF8 : CodePages.Get(page)).GetString(set.Part(at + 8, length).Bytes).TrimEnd('\0').Trim();
                        text = text.Length == 0 ? null : text;
                        (title, author) = name == 2 ? (text, author) : (title, text);
                    }
                }
            }
        }
        catch (ArgumentException)
        {
            // Nothing that anyone would miss in the slides.
        }

        return (title, author);
    }
}
