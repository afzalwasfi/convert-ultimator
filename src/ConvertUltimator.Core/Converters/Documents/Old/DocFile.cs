using System.Text;

namespace ConvertUltimator.Core.Converters.Documents.Old;

/// <summary>Where the parts of a Word file are, in the order in which its head lists them.</summary>
internal enum DocPart
{
    Styles = 1,
    NoteRefs = 2,
    NoteTexts = 3,
    Sections = 6,
    Headers = 11,
    LetterPages = 12,
    ParagraphPages = 13,
    Fonts = 15,
    Fields = 16,
    HeaderFields = 17,
    NoteFields = 18,
    Bookmarks = 21,
    BookmarkStarts = 22,
    Options = 31,
    Pieces = 33,
    Shapes = 40,
    HeaderShapes = 41,
    EndNoteRefs = 46,
    EndNoteTexts = 47,
    EndNoteFields = 48,
    Drawings = 50,
    Boxes = 56,
    BoxFields = 57,
    HeaderBoxes = 58,
    HeaderBoxFields = 59,
    Lists = 73,
    ListUses = 74,
}

/// <summary>The stretches of text in a Word file, one after the other.</summary>
internal enum DocStory
{
    Main,
    Notes,
    Headers,
    Macros,
    Comments,
    EndNotes,
    Boxes,
    HeaderBoxes,
}

/// <summary>The outer shape of a Word 6 to 2003 file: its text in one string, and which formatting belongs to which letters.</summary>
internal sealed class DocFile
{
    private const string Damaged = "This file is damaged or is not what its name says.";
    private const int MostLetters = 60_000_000;
    private const int PageSize = 512;

    private readonly byte[] _main;
    private readonly byte[] _table;
    private readonly int _parts;
    private readonly int _partCount;
    private readonly int[] _lengths = new int[8];
    private readonly List<(int Start, int End, int File, int Width, byte[] Changes)> _pieces = [];
    private readonly List<(int Start, int End, int At, int Length)> _letterRuns = [];
    private readonly List<(int Start, int End, int At, int Length)> _paragraphRuns = [];

    /// <summary>Where the runs keep their changes: the file itself, or a translation for older ones.</summary>
    private byte[] _changes;

    private DocFile(byte[] main, byte[] table, byte[] data, CompoundFile? container, bool isOld)
    {
        (_main, _table, Data, Container, IsOld) = (main, table, data, container, isOld);
        _changes = main;
        ReadOnlySpan<byte> head = main;
        if (isOld)
        {
            _parts = 0x58;
            _partCount = 34;
            for (var i = 0; i < 8; i++)
            {
                _lengths[i] = Math.Max(0, head.I32(0x34 + (i * 4)));
            }
        }
        else
        {
            _parts = 0x9A;
            _partCount = Math.Max(93, (int)head.U16(0x98));
            for (var i = 0; i < 8; i++)
            {
                _lengths[i] = Math.Max(0, head.I32(0x4C + (i * 4)));
            }
        }

        // The language of the bytes is only known from the fonts; this is the one most files have.
        CodePage = 1252;
        Changes = [];
        Text = ReadText();
        ReadRuns(DocPart.LetterPages, _letterRuns, 1);
        ReadRuns(DocPart.ParagraphPages, _paragraphRuns, isOld ? 7 : 13);
    }

    public bool IsOld { get; }

    public CompoundFile? Container { get; }

    /// <summary>Pictures and long lists of changes.</summary>
    public byte[] Data { get; }

    public ReadOnlySpan<byte> Main => _main;

    public byte[] MainBytes => _main;

    public string Text { get; }

    public int CodePage { get; private set; }

    /// <summary>Lists of changes that pieces of text refer to by number.</summary>
    public List<byte[]> Changes { get; }

    public static DocFile Open(string path)
    {
        var container = CompoundFile.Open(path);
        if (container.Stream("WordDocument") is not { Length: > 0x60 } main)
        {
            throw new ConversionException(container.Has("EncryptedPackage") ? Office.PasswordCheck.Message : "This is not a Word document, although its name says so.");
        }

        ReadOnlySpan<byte> head = main;
        var flags = head.U16(10);
        if ((flags & 0x100) != 0)
        {
            throw new ConversionException(Office.PasswordCheck.Message);
        }

        var mark = head.U16(0);
        var version = head.U16(2);
        if (mark is not (0xA5EC or 0xA5DC) || version < 100)
        {
            throw new ConversionException("This file is from a very old Word, so open it in Word, save it as docx and convert that.");
        }

        if (mark == 0xA5DC || version < 0xC0)
        {
            return new DocFile(main, main, container.Stream("Data") ?? main, container, isOld: true);
        }

        // The other table, if there is one, is left over from before.
        var table = container.Stream((flags & 0x200) != 0 ? "1Table" : "0Table") ?? throw new ConversionException(Damaged);
        return new DocFile(main, table, container.Stream("Data") ?? [], container, isOld: false);
    }

    /// <summary>Where a stretch of text is in <see cref="Text"/>.</summary>
    public (int Start, int End) Story(DocStory story)
    {
        long start = 0;
        for (var i = 0; i < (int)story; i++)
        {
            start += _lengths[i];
        }

        return ((int)Math.Min(start, Text.Length), (int)Math.Min(start + _lengths[(int)story], Text.Length));
    }

    public ReadOnlySpan<byte> Part(DocPart part)
    {
        if ((int)part >= _partCount || (IsOld && part > DocPart.Pieces && part is not (DocPart.EndNoteRefs or DocPart.EndNoteTexts)))
        {
            return default;
        }

        var at = _parts + ((int)part * 8);
        if (IsOld && part > DocPart.Pieces)
        {
            // These came later and stand elsewhere in the older head.
            at = part == DocPart.EndNoteRefs ? 0x1D2 : 0x1DA;
        }

        ReadOnlySpan<byte> table = _table;
        return table.Part(Main.U32(at), Main.U32(at + 4));
    }

    /// <summary>A part and everything after it, for parts that go on further than they say.</summary>
    public ReadOnlySpan<byte> PartAndRest(DocPart part)
    {
        ReadOnlySpan<byte> table = _table;
        return table.Part(Main.U32(_parts + ((int)part * 8)), table.Length);
    }

    /// <summary>A table of positions with something of a fixed size for each stretch between them.</summary>
    public (int[] At, byte[][] Items) Places(DocPart part, int size) => Places(Part(part), size);

    public static (int[] At, byte[][] Items) Places(ReadOnlySpan<byte> bytes, int size)
    {
        var count = Math.Max(0, (bytes.Length - 4) / (4 + size));
        if (bytes.Length < 4)
        {
            return ([], []);
        }

        var at = new int[count + 1];
        var items = new byte[count][];
        for (var i = 0; i <= count; i++)
        {
            at[i] = bytes.I32(i * 4);
        }

        for (var i = 0; i < count; i++)
        {
            items[i] = bytes.Slice(((count + 1) * 4) + (i * size), size).ToArray();
        }

        return (at, items);
    }

    /// <summary>The formatting of the paragraph that ends with a letter: its style (first two bytes) and the changes to it, and then those of the piece of text.</summary>
    public (ReadOnlyMemory<byte> Own, byte[] Piece) ParagraphAt(int end)
    {
        if (PieceAt(end) is not { } piece)
        {
            return default;
        }

        var run = Find(_paragraphRuns, piece.File + ((end - piece.Start) * piece.Width));
        return (run < 0 ? default : _changes.AsMemory(_paragraphRuns[run].At, _paragraphRuns[run].Length), piece.Changes);
    }

    /// <summary>Stretches of letters with the same formatting.</summary>
    public IEnumerable<(int Start, int End, ReadOnlyMemory<byte> Own, byte[] Piece)> Runs(int start, int end)
    {
        while (start < end)
        {
            if (PieceAt(start) is not { } piece)
            {
                yield return (start, end, default, []);
                yield break;
            }

            var file = piece.File + ((start - piece.Start) * piece.Width);
            var run = Find(_letterRuns, file);
            ReadOnlyMemory<byte> own = default;
            var stop = Math.Min(end, piece.End);
            if (run >= 0)
            {
                own = _changes.AsMemory(_letterRuns[run].At, _letterRuns[run].Length);
                stop = Math.Min(stop, start + Math.Max(1, (_letterRuns[run].End - file + piece.Width - 1) / piece.Width));
            }
            else if (~run < _letterRuns.Count)
            {
                stop = Math.Min(stop, start + Math.Max(1, (_letterRuns[~run].Start - file + piece.Width - 1) / piece.Width));
            }

            yield return (start, stop, own, piece.Changes);
            start = stop;
        }
    }

    private (int Start, int End, int File, int Width, byte[] Changes)? PieceAt(int at)
    {
        var (low, high) = (0, _pieces.Count - 1);
        while (low <= high)
        {
            var middle = (low + high) / 2;
            if (at < _pieces[middle].Start)
            {
                high = middle - 1;
            }
            else if (at >= _pieces[middle].End)
            {
                low = middle + 1;
            }
            else
            {
                return _pieces[middle];
            }
        }

        return null;
    }

    /// <returns>The run with this place, or the opposite of the number of the next one.</returns>
    private static int Find(List<(int Start, int End, int At, int Length)> runs, int file)
    {
        var (low, high) = (0, runs.Count - 1);
        while (low <= high)
        {
            var middle = (low + high) / 2;
            if (file < runs[middle].Start)
            {
                high = middle - 1;
            }
            else if (file >= runs[middle].End)
            {
                low = middle + 1;
            }
            else
            {
                return middle;
            }
        }

        return ~low;
    }

    private string ReadText()
    {
        var total = _lengths.Sum(l => (long)l);
        ReadOnlySpan<byte> main = _main;
        if (total > MostLetters)
        {
            throw new ConversionException(Damaged);
        }

        // One more paragraph end follows when there is anything besides the main text.
        var pieces = new List<(int Start, int End, uint File, ushort Change)>();
        var list = Part(DocPart.Pieces);
        for (var at = 0; at < list.Length;)
        {
            if (list[at] == 1)
            {
                var length = list.U16(at + 1);
                Changes.Add(IsOld ? OldChanges.Translate(list.Part(at + 3, length)) : list.Part(at + 3, length).ToArray());
                at += 3 + length;
            }
            else if (list[at] == 2)
            {
                var (places, items) = Places(list.Part(at + 5, list.U32(at + 1)), 8);
                for (var i = 0; i < items.Length; i++)
                {
                    ReadOnlySpan<byte> item = items[i];
                    pieces.Add((places[i], places[i + 1], item.U32(2), item.U16(6)));
                }

                break;
            }
            else
            {
                break;
            }
        }

        if (pieces.Count == 0)
        {
            if (!IsOld)
            {
                throw new ConversionException(Damaged);
            }

            var first = main.U32(0x18);
            pieces.Add((0, (int)Math.Min(total + 1, Math.Max(0, main.U32(0x1C) - (long)first)), first, 0));
        }

        var isWide = IsOld && (main.U16(10) & 0x1000) != 0;
        if (IsOld)
        {
            CodePage = OldCodePage();
        }

        var narrow = CodePagesEncodingProvider.Instance.GetEncoding(CodePage) ?? Encoding.Latin1;
        var oneByte = narrow.IsSingleByte;
        var text = new StringBuilder((int)total);
        foreach (var (start, end, file, change) in pieces)
        {
            if (start != text.Length || end <= start || end > MostLetters)
            {
                if (end <= start)
                {
                    continue;
                }

                throw new ConversionException(Damaged);
            }

            // One bit says that letters take one byte instead of two.
            var width = IsOld ? (isWide ? 2 : 1) : (file & 0x40000000) != 0 ? 1 : 2;
            var from = IsOld ? file : width == 1 ? (file & 0x3FFFFFFF) / 2 : file & 0x3FFFFFFF;
            var bytes = main.Part(from, (long)(end - start) * width);
            var letters = width == 2 ? Encoding.Unicode.GetString(bytes) : oneByte ? narrow.GetString(bytes) : Narrow(narrow, bytes);
            text.Append(letters);
            if (letters.Length < end - start)
            {
                // Cut off: what is there is still worth reading.
                if (bytes.Length == 0 && text.Length == 0)
                {
                    throw new ConversionException(Damaged);
                }

                _pieces.Add((start, text.Length, (int)from, width, ChangesOf(change)));
                break;
            }

            _pieces.Add((start, end, (int)from, width, ChangesOf(change)));
        }

        return text.ToString();
    }

    /// <summary>Two-byte letters of old Asian files: positions count bytes, so the second byte becomes a letter that shows nothing.</summary>
    private static string Narrow(Encoding encoding, ReadOnlySpan<byte> bytes)
    {
        var text = new StringBuilder(bytes.Length);
        Span<char> letters = stackalloc char[4];
        for (var i = 0; i < bytes.Length; i++)
        {
            var two = bytes[i] >= 0x81 && i + 1 < bytes.Length && bytes[i + 1] >= 0x40;
            var count = encoding.GetChars(bytes.Slice(i, two ? 2 : 1), letters);
            if (two && count == 1 && letters[0] != '\uFFFD' && letters[0] != '?')
            {
                text.Append(letters[0]).Append('\u200B');
                i++;
            }
            else
            {
                text.Append(encoding.GetChars(bytes.Slice(i, 1), letters) > 0 ? letters[0] : '?');
            }
        }

        return text.ToString();
    }

    /// <summary>Before Word 97 the letters depend on the language of the first font that has one.</summary>
    private int OldCodePage()
    {
        foreach (var (_, charset) in DocFonts.Read(Part(DocPart.Fonts), isOld: true))
        {
            if (charset is not (0 or 1 or 2 or 255))
            {
                return DocFonts.CodePage(charset);
            }
        }

        return 1252;
    }

    /// <summary>A piece may bring one short change or point to a list of them.</summary>
    private byte[] ChangesOf(ushort change)
    {
        if (change == 0)
        {
            return [];
        }

        if ((change & 1) != 0)
        {
            return change >> 1 < Changes.Count ? Changes[change >> 1] : [];
        }

        if (IsOld)
        {
            return OldChanges.Translate([(byte)((change >> 1) & 0x7F), (byte)(change >> 8)]);
        }

        ushort code = ((change >> 1) & 0x7F) switch
        {
            0x04 => 0x2602,
            0x05 => 0x2403,
            0x07 => 0x2405,
            0x08 => 0x2406,
            0x09 => 0x2407,
            0x0C => 0x260A,
            0x18 => 0x2416,
            0x19 => 0x2417,
            0x1D => 0x261B,
            0x25 => 0x2423,
            0x33 => 0x2431,
            0x41 => 0x0800,
            0x42 => 0x0801,
            0x43 => 0x0802,
            0x47 => 0x0806,
            0x4B => 0x080A,
            0x4D => 0x2A0C,
            0x4E => 0x0858,
            0x53 => 0x2A33,
            0x55 => 0x0835,
            0x56 => 0x0836,
            0x57 => 0x0837,
            0x58 => 0x0838,
            0x59 => 0x0839,
            0x5A => 0x083A,
            0x5B => 0x083B,
            0x5C => 0x083C,
            0x5E => 0x2A3E,
            0x62 => 0x2A42,
            0x68 => 0x2A48,
            0x73 => 0x2A53,
            0x74 => 0x0854,
            0x75 => 0x0855,
            0x76 => 0x0856,
            0x78 => 0x2640,
            _ => 0,
        };
        return code == 0 ? [] : [(byte)code, (byte)(code >> 8), (byte)(change >> 8)];
    }

    private void ReadRuns(DocPart part, List<(int Start, int End, int At, int Length)> runs, int size)
    {
        ReadOnlySpan<byte> main = _main;
        var pages = new List<long>();
        var bytes = Part(part);
        if (IsOld)
        {
            var (at, items) = Places(bytes, 2);
            pages.AddRange(items.Select(i => (long)BitConverter.ToUInt16(i)));

            // The list may leave out pages that simply follow.
            var (first, all) = part == DocPart.LetterPages ? (main.U16(0x18A), main.U16(0x18E)) : (main.U16(0x18C), main.U16(0x190));
            if (pages.Count > 0 && pages.Count < all && first > 0)
            {
                pages = [.. Enumerable.Range(first, all).Select(p => (long)p)];
            }
        }
        else
        {
            var (at, items) = Places(bytes, 4);
            pages.AddRange(items.Select(i => (long)(BitConverter.ToUInt32(i) & 0x3FFFFF)));
        }

        var seen = new HashSet<long>();
        foreach (var number in pages)
        {
            if (!seen.Add(number) || (number + 1) * PageSize > main.Length)
            {
                continue;
            }

            var start = (int)number * PageSize;
            var page = main.Slice(start, PageSize);
            var count = page[PageSize - 1];
            var places = (count + 1) * 4;
            for (var i = 0; i < count && places + ((i + 1) * size) <= PageSize; i++)
            {
                var from = page.I32(i * 4);
                var to = page.I32((i + 1) * 4);
                if (to <= from || from < 0)
                {
                    continue;
                }

                var at = page[places + (i * size)] * 2;
                var (own, length) = (0, 0);
                if (at > 0 && at < PageSize - 1)
                {
                    if (size == 1)
                    {
                        (own, length) = (at + 1, page[at]);
                    }
                    else if (IsOld)
                    {
                        (own, length) = (at + 1, page[at] * 2);
                    }
                    else
                    {
                        (own, length) = page[at] != 0 ? (at + 1, (page[at] * 2) - 1) : (at + 2, page[at + 1] * 2);
                    }

                    length = Math.Min(length, PageSize - own);
                }

                runs.Add((from, to, start + own, Math.Max(0, length)));
            }
        }

        if (IsOld)
        {
            Translate(runs, size == 1 ? 0 : 2);
        }

        runs.Sort((a, b) => a.Start.CompareTo(b.Start));
    }

    private void Translate(List<(int Start, int End, int At, int Length)> runs, int head)
    {
        if (ReferenceEquals(_changes, _main))
        {
            _changes = [];
        }

        var all = new List<byte>(_changes);
        ReadOnlySpan<byte> main = _main;
        for (var i = 0; i < runs.Count; i++)
        {
            var own = main.Part(runs[i].At, runs[i].Length);
            var at = all.Count;
            all.AddRange(own.Part(0, head));
            all.AddRange(OldChanges.Translate(own.Length > head ? own[head..] : default));
            runs[i] = runs[i] with { At = at, Length = all.Count - at };
        }

        _changes = [.. all];
    }
}

internal static class DocFonts
{
    public static List<(string Name, int Charset)> Read(ReadOnlySpan<byte> bytes, bool isOld)
    {
        var fonts = new List<(string Name, int Charset)>();
        var at = isOld ? 2 : 4;
        while (at < bytes.Length && fonts.Count < 0x7FF0)
        {
            var font = bytes.Part(at + 1, bytes[at]);
            var name = font.Part(isOld ? 5 : 39, font.Length);
            string text;
            if (isOld)
            {
                var end = name.IndexOf((byte)0);
                text = (CodePagesEncodingProvider.Instance.GetEncoding(CodePage(font.U8(3))) ?? Encoding.Latin1).GetString(end < 0 ? name : name[..end]);
            }
            else
            {
                text = Encoding.Unicode.GetString(name);
                var end = text.IndexOf('\0');
                text = end < 0 ? text : text[..end];
            }

            // The other name comes right after, and the first byte tells the kind of letters.
            int other = font.U8(4);
            var more = isOld || other == 0 ? "" : Encoding.Unicode.GetString(name.Part(other * 2L, name.Length));
            fonts.Add((Known(text, more.Split('\0')[0], (font.U8(0) >> 4) & 7), font.U8(3)));
            at += 1 + bytes[at];
            if (bytes.U8(at) == 0 && isOld)
            {
                break;
            }
        }

        return fonts;
    }

    /// <summary>The name of a font, without what older Windows added for its language, and what to use when it is missing.</summary>
    /// <param name="kind">1 for fonts like Times, 2 like Arial, 3 like Courier.</param>
    public static string Known(string name, string? other, int kind)
    {
        name = name.Trim().TrimStart('@');
        foreach (var end in new[] { " CYR", " CE", " Greek", " TUR", " Baltic", " (Hebrew)", " (Arabic)", " (Vietnamese)", " (Thai)" })
        {
            if (name.EndsWith(end, StringComparison.OrdinalIgnoreCase) && name.Length > end.Length)
            {
                name = name[..^end.Length].Trim();
            }
        }

        var usual = kind switch
        {
            1 => "Times New Roman",
            2 => "Arial",
            3 => "Courier New",
            _ => null,
        };
        var instead = !string.IsNullOrWhiteSpace(other) && Layout.FontBook.Has(other.Trim()) ? other.Trim() : usual;
        if (name.Length > 0 && instead is not null)
        {
            Layout.FontBook.Suggest(name, instead);
        }

        return name;
    }

    public static int CodePage(int charset) => charset switch
    {
        77 => 10000,
        128 => 932,
        129 => 949,
        130 => 1361,
        134 => 936,
        136 => 950,
        161 => 1253,
        162 => 1254,
        163 => 1258,
        177 => 1255,
        178 => 1256,
        186 => 1257,
        204 => 1251,
        222 => 874,
        238 => 1250,
        255 => 850,
        _ => 1252,
    };
}
