using System.Text;
using ConvertUltimator.Core.Converters.Documents.Layout;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Old;

/// <summary>Reads Word files from before 2007 (doc and dot), as Microsoft describes them in MS-DOC, and simpler ones from Word 6 and 95.</summary>
internal sealed class DocReader
{
    private const string Damaged = "This file is damaged or is not what its name says.";

    /// <summary>Boxes may point at each other in a damaged file.</summary>
    private const int MostBoxes = 5000;
    private const int MostNested = 4;

    private readonly DocFile _file;
    private readonly DocStyles _styles;
    private readonly DocDrawings _drawings;
    private readonly CancellationToken _ct;
    private readonly HashSet<int> _sectionEnds = [];
    private readonly Dictionary<int, List<string>> _names = [];
    private readonly Dictionary<int, (int Index, bool Counted)> _notes = [];
    private readonly Dictionary<int, (int Index, bool Counted)> _endNotes = [];
    private readonly int[] _noteTexts;
    private readonly int[] _endNoteTexts;
    private readonly int[] _boxes;
    private readonly int[] _headerBoxes;
    private readonly float _tab;
    private readonly bool _larger;
    private NumberKind _noteKind;
    private NumberKind _endNoteKind = NumberKind.LowerRoman;
    private readonly Dictionary<int, byte> _fieldKinds = [];
    private int _note;
    private int _endNote;
    private int _boxesRead;
    private int _depth;

    private DocReader(DocFile file, CancellationToken ct)
    {
        (_file, _ct) = (file, ct);
        _styles = new DocStyles(file);
        _drawings = new DocDrawings(file);
        var options = file.Part(DocPart.Options);
        _tab = options.U16(10) is > 0 and < 31680 and var tab ? tab / 20f : 36;
        _larger = options.Length >= 544 && (options.U8(512) & 4) == 0;
        _note = Math.Max(1, options.U16(2) >> 2) - 1;
        _endNote = Math.Max(1, options.U16(52) >> 2) - 1;
        _noteTexts = file.Places(DocPart.NoteTexts, 0).At;
        _endNoteTexts = file.Places(DocPart.EndNoteTexts, 0).At;
        _boxes = file.Places(DocPart.Boxes, 22).At;
        _headerBoxes = file.Places(DocPart.HeaderBoxes, 22).At;
        ReadNotes(DocPart.NoteRefs, _notes);
        ReadNotes(DocPart.EndNoteRefs, _endNotes);
        ReadNames();
        (DocPart Part, DocStory Story)[] fields =
        [
            (DocPart.Fields, DocStory.Main), (DocPart.HeaderFields, DocStory.Headers), (DocPart.NoteFields, DocStory.Notes),
            (DocPart.EndNoteFields, DocStory.EndNotes), (DocPart.BoxFields, DocStory.Boxes), (DocPart.HeaderBoxFields, DocStory.HeaderBoxes),
        ];
        foreach (var (part, story) in fields)
        {
            var from = file.Story(story).Start;
            var (at, items) = file.Places(part, 2);
            for (var i = 0; i < items.Length; i++)
            {
                if ((items[i][0] & 0x1F) == 0x13)
                {
                    _fieldKinds.TryAdd(unchecked(from + at[i]), items[i][1]);
                }
            }
        }
    }

    public static Flow Read(string path, CancellationToken ct)
    {
        try
        {
            if (RtfReader.IsOne(path))
            {
                // Many programs save rich text under the name of a Word file, and Word opens it without a word.
                return RtfReader.Read(path, ct);
            }

            return new DocReader(DocFile.Open(path), ct).Read();
        }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or InvalidOperationException or OverflowException or FormatException or InvalidCastException or InvalidDataException or KeyNotFoundException)
        {
            throw new ConversionException(Damaged, ex);
        }
    }

    private Flow Read()
    {
        var (start, end) = _file.Story(DocStory.Main);
        var sections = Sections(start, end);
        var (title, author) = _file.Container is { } container ? OldProperties.Read(container) : default;
        return new Flow(sections)
        {
            Title = title,
            Author = author,
            EvenAndOdd = (_file.Part(DocPart.Options).U8(0) & 1) != 0,
            DefaultTab = _tab,
            LargerGap = _larger,
            Language = Language(_file.Main.U16(6)),
        };
    }

    private static string? Language(int number)
    {
        try
        {
            return number is 0 or 0x400 ? null : System.Globalization.CultureInfo.GetCultureInfo(number).Name is { Length: > 0 } name ? name : null;
        }
        catch (Exception ex) when (ex is System.Globalization.CultureNotFoundException or ArgumentException)
        {
            return null;
        }
    }

    private List<Section> Sections(int start, int end)
    {
        var (at, items) = _file.Places(DocPart.Sections, 12);
        foreach (var place in at)
        {
            _sectionEnds.Add(place);
        }

        var sections = new List<Section>();
        var headers = _file.Places(DocPart.Headers, 0).At;
        var kept = new IReadOnlyList<FlowBlock>[6];
        Array.Fill(kept, []);
        var count = Math.Max(1, items.Length);
        for (var i = 0; i < count; i++)
        {
            _ct.ThrowIfCancellationRequested();
            var from = items.Length == 0 ? start : Math.Clamp(at[i], start, end);
            var to = i == count - 1 ? end : Math.Clamp(at[i + 1], from, end);
            var state = new SectionState();
            if (items.Length > 0)
            {
                ReadOnlySpan<byte> item = items[i];
                var place = item.U32(2);
                if (place != uint.MaxValue)
                {
                    var own = _file.Main.Part(place + 2L, _file.Main.Part(place, 2).U16(0));
                    DocRows.Apply(state, _file.IsOld ? OldChanges.Translate(own) : own);
                }
            }

            (_noteKind, _endNoteKind) = (state.NoteKind, state.EndNoteKind);
            if (state.NotesRestart && i > 0)
            {
                _note = 0;
            }

            if (to <= from && i > 0)
            {
                continue;
            }

            if (_file.IsOld)
            {
                OldHeaders(headers, state, i, kept);
            }
            else
            {
                for (var k = 0; k < 6; k++)
                {
                    if (Header(headers, 6 + (i * 6) + k) is { } story)
                    {
                        kept[k] = story;
                    }
                }
            }

            var blocks = Blocks(from, to, DocStory.Main);
            sections.Add(state.Build(blocks) with
            {
                Start = i == 0 ? SectionStart.NewPage : state.Start,
                EvenHeader = kept[0],
                Header = kept[1],
                EvenFooter = kept[2],
                Footer = kept[3],
                FirstHeader = kept[4],
                FirstFooter = kept[5],
            });
        }

        return sections;
    }

    /// <summary>Null when a section goes on with what the one before it had.</summary>
    private IReadOnlyList<FlowBlock>? Header(int[] headers, int index)
    {
        if (index + 1 >= headers.Length)
        {
            return null;
        }

        var (start, end) = _file.Story(DocStory.Headers);
        var from = (int)Math.Clamp(start + (long)headers[index], start, end);
        var to = (int)Math.Clamp(start + (long)headers[index + 1], from, end);

        // The last paragraph end only closes the story.
        return to <= from ? null : to - from == 1 ? [] : Blocks(from, to - 1, DocStory.Headers);
    }

    /// <summary>Before Word 97 only the stories that exist are listed. Which ones do is in the settings of the section, or else guessed from their number.</summary>
    private void OldHeaders(int[] headers, SectionState state, int section, IReadOnlyList<FlowBlock>[] kept)
    {
        if (section > 0)
        {
            return;
        }

        // Notes may have up to three separators first.
        var options = _file.Part(DocPart.Options);
        var skip = System.Numerics.BitOperations.PopCount((uint)(options.U8(1) & 7));
        var stories = Enumerable.Range(0, Math.Max(0, headers.Length - 2)).Select(i => Header(headers, i)).ToList();
        if (stories.Count > skip)
        {
            stories.RemoveRange(0, skip);
        }

        if (stories.Count >= 6)
        {
            for (var k = 0; k < 6; k++)
            {
                kept[k] = stories[k] ?? [];
            }
        }
        else if (stories.Count == 1)
        {
            kept[1] = stories[0] ?? [];
        }
        else if (stories.Count >= 2)
        {
            (kept[1], kept[3]) = (stories[0] ?? [], stories[1] ?? []);
            if (stories.Count >= 4 && state.FirstIsDifferent)
            {
                (kept[4], kept[5]) = (stories[2] ?? [], stories[3] ?? []);
            }
        }
    }

    private void ReadNotes(DocPart part, Dictionary<int, (int Index, bool Counted)> notes)
    {
        var (at, items) = _file.Places(part, 2);
        for (var i = 0; i < items.Length; i++)
        {
            notes.TryAdd(at[i], (i, ((ReadOnlySpan<byte>)items[i]).U16(0) != 0));
        }
    }

    private void ReadNames()
    {
        var list = _file.Part(DocPart.Bookmarks);
        if (list.U16(0) != 0xFFFF)
        {
            return;
        }

        var (places, _) = _file.Places(DocPart.BookmarkStarts, 4);
        int count = list.U16(2);
        int more = list.U16(4);
        var at = 6;
        for (var i = 0; i < count && i < places.Length - 1 && at + 2 <= list.Length; i++)
        {
            int length = list.U16(at);
            var name = Encoding.Unicode.GetString(list.Part(at + 2, length * 2L));
            at += 2 + (length * 2) + more;
            if (name.Length > 0)
            {
                if (!_names.TryGetValue(places[i], out var here))
                {
                    _names[places[i]] = here = [];
                }

                here.Add(name);
            }
        }
    }

    private List<FlowBlock> Blocks(int start, int end, DocStory story, string? mark = null)
    {
        if (_depth >= MostNested)
        {
            return [];
        }

        _depth++;
        try
        {
            return new Teller(this, start, end, story, mark).Tell();
        }
        finally
        {
            _depth--;
        }
    }

    private IReadOnlyList<FlowBlock> Box(ArtShape shape, bool isHeader)
    {
        var number = (int)(shape.Settings.GetValueOrDefault(0x80) >> 16);
        var places = isHeader ? _headerBoxes : _boxes;
        if (number < 1 || number >= places.Length || (shape.Settings[0x80] & 0xFFFF) != 0 || ++_boxesRead > MostBoxes)
        {
            // Linked boxes share one text; it is shown in the first.
            return [];
        }

        var (start, end) = _file.Story(isHeader ? DocStory.HeaderBoxes : DocStory.Boxes);
        var from = (int)Math.Clamp(start + (long)places[number - 1], start, end);
        var to = (int)Math.Clamp(start + (long)places[number], from, end);

        // One more paragraph end closes the text.
        return Blocks(from, to > from + 1 && _file.Text[to - 1] == '\r' ? to - 1 : to, isHeader ? DocStory.HeaderBoxes : DocStory.Boxes);
    }

    private (string Mark, IReadOnlyList<FlowBlock> Blocks) Note(int index, bool counted, bool atEnd, string own)
    {
        var mark = counted ? Numbering.Text(atEnd ? ++_endNote : ++_note, atEnd ? _endNoteKind : _noteKind) : own;
        var places = atEnd ? _endNoteTexts : _noteTexts;
        if (index + 1 >= places.Length)
        {
            return (mark, []);
        }

        var story = atEnd ? DocStory.EndNotes : DocStory.Notes;
        var (start, end) = _file.Story(story);
        var from = (int)Math.Clamp(start + (long)places[index], start, end);
        var to = (int)Math.Clamp(start + (long)places[index + 1], from, end);
        return (mark, Blocks(from, to, story, mark));
    }

    /// <summary>Goes through one stretch of text, letter by letter.</summary>
    private sealed class Teller(DocReader reader, int start, int end, DocStory story, string? noteMark)
    {
        private readonly BlockBuilder _blocks = new();
        private readonly TextMaker _text = new();
        private readonly List<Field> _fields = [];
        private readonly DocFile _file = reader._file;
        private readonly DocStyles _styles = reader._styles;
        private readonly int _storyStart = reader._file.Story(story).Start;

        /// <summary>Only the visible part of a field is text.</summary>
        private bool InCode => _fields.Exists(f => !f.Shown);

        private bool Silent => _fields.Exists(f => !f.Shown || f.Replaced);

        private string? Link => _fields.FindLast(f => f.Link is not null)?.Link;

        public List<FlowBlock> Tell()
        {
            var text = _file.Text;
            for (var at = start; at < end;)
            {
                reader._ct.ThrowIfCancellationRequested();
                var close = at;
                while (close < end && text[close] is not ('\r' or '\a') && !(text[close] == '\f' && story == DocStory.Main && reader._sectionEnds.Contains(close + 1)))
                {
                    close++;
                }

                Paragraph(at, Math.Min(close, end), close < end ? text[close] : '\r');
                at = close + 1;
            }

            return _blocks.Finish();
        }

        private void Paragraph(int from, int close, char last)
        {
            var (own, piece) = _file.ParagraphAt(Math.Min(close, _file.Text.Length - 1));
            var state = _styles.Paragraph(own.Span, piece, out var letters);
            if (state.InTable && state.Depth == 0)
            {
                state.Depth = 1;
            }

            if (_file.IsOld && state.Depth == 0 && last == '\a')
            {
                state.Depth = 1;
            }

            if ((last == '\a' && state.RowEnd) || state.InnerRowEnd)
            {
                _blocks.EndRow(state.Depth, _styles.Row(own.Span, piece));
                return;
            }

            if (state.Depth > 0)
            {
                // Frames around tables belong to the table.
                state.Frame = null;
            }

            _text.Behind = state.Shade;
            LetterState? first = null;
            foreach (var (runStart, runEnd, runOwn, runPiece) in _file.Runs(from, close))
            {
                var look = _styles.Letters(letters, runOwn.Span, runPiece);
                first ??= look;
                Run(runStart, runEnd, look);
            }

            var mark = letters;
            foreach (var (_, _, markOwn, markPiece) in _file.Runs(close, Math.Min(close + 1, _file.Text.Length)))
            {
                mark = _styles.Letters(letters, markOwn.Span, markPiece);
            }

            var isCell = last == '\a' || state.InnerCell;
            var pieces = _text.Take();
            if (pieces.Count == 0 && !isCell && ((mark.Hidden || mark.Deleted) || (last == '\f' && !_blocks.IsEmpty)))
            {
                return;
            }

            ListMark? list = null;
            if (state.List > 0 && _styles.List(state.List) is { } used && !(pieces.Count == 0 && isCell && first is null && from < close))
            {
                list = OldParagraphs.Mark(_styles.Counter, used.Counts, used.Levels, state.Level, mark, state.Shade);
            }

            var anchored = _blocks.TakeAnchored(state.Frame is { Placed: true } or { DropLines: > 0 } && state.Depth == 0 ? state.Frame : null);
            var paragraph = OldParagraphs.Make([.. anchored, .. pieces], state, _text.Look(mark), reader._tab) with
            {
                Style = _styles.Name(state.Style),
                Heading = _styles.Heading(state.Style) is > 0 and var heading ? heading : state.Outline is >= 0 and < 9 ? state.Outline + 1 : 0,
                List = list,
                Names = Names(from, close),
            };
            _blocks.Paragraph(paragraph, state);
            if (isCell)
            {
                _blocks.EndCell(state.Depth);
            }
        }

        private IReadOnlyList<string> Names(int from, int close)
        {
            if (story != DocStory.Main || reader._names.Count == 0)
            {
                return [];
            }

            List<string>? names = null;
            for (var at = from; at <= close; at++)
            {
                if (reader._names.TryGetValue(at, out var here))
                {
                    (names ??= []).AddRange(here);
                }
            }

            return names ?? [];
        }

        private void Run(int from, int to, LetterState look)
        {
            var text = _file.Text;
            var plain = from;
            for (var at = from; at < to; at++)
            {
                var letter = text[at];
                var note = story == DocStory.Main && (reader._notes.ContainsKey(at) || reader._endNotes.ContainsKey(at));
                if (letter >= ' ' && !note && !(look.Special && look.Symbol is not null))
                {
                    continue;
                }

                Plain(plain, at, look);
                plain = at + 1;
                if (note && !Silent)
                {
                    var atEnd = !reader._notes.TryGetValue(at, out var found);
                    found = atEnd ? reader._endNotes[at] : found;
                    if (look.Hidden || look.Deleted)
                    {
                        continue;
                    }

                    var (mark, blocks) = reader.Note(found.Index, found.Counted, atEnd, letter >= ' ' ? letter.ToString() : look.Symbol is { } sign ? (SymbolLetters.Find(sign.Font, sign.Letter) ?? '*').ToString() : "*");
                    _text.Add(new NotePiece(mark, _text.Look(look), blocks, atEnd));
                    continue;
                }

                Sign(letter, at, look);
            }

            Plain(plain, to, look);
        }

        private void Plain(int from, int to, LetterState look)
        {
            if (from >= to)
            {
                return;
            }

            var text = _file.Text.AsSpan(from, to - from);
            if (InCode)
            {
                if (_fields[^1] is { Shown: false, Code.Length: < 20_000 } field)
                {
                    field.Code.Append(text);
                }

                return;
            }

            if (_fields.FindLast(f => f.Replaced) is { } number)
            {
                Number(number, look);
                return;
            }

            _text.Text(text, look, Link);
        }

        /// <summary>The number of the page takes the look of the one that was there.</summary>
        private void Number(Field field, LetterState look)
        {
            if (!field.Done && field.Number is { } make && !look.Hidden && !look.Deleted)
            {
                field.Done = true;
                _text.Add(make(_text.Look(look, Link)));
            }
        }

        private void Sign(char letter, int at, LetterState look)
        {
            switch (letter)
            {
                case '\x13':
                    _fields.Add(new Field { Name = FieldCode.NameOf(reader._fieldKinds.GetValueOrDefault(at)) });
                    return;
                case '\x14':
                    if (_fields.Count > 0 && !_fields[^1].Shown)
                    {
                        Open(_fields[^1]);
                    }

                    return;
                case '\x15':
                    if (_fields.Count > 0)
                    {
                        Close(_fields[^1], look, at);
                    }

                    return;
            }

            if (Silent)
            {
                return;
            }

            if (look.Special && look.Symbol is not null)
            {
                _text.Text([letter], look, Link);
                return;
            }

            switch (letter)
            {
                case '\t':
                    _text.Tab(look);
                    break;
                case '\v':
                    _text.Line(look);
                    break;
                case '\f' when !look.Hidden:
                    _text.Add(new NewPagePiece());
                    break;
                case '\x0E' when !look.Hidden:
                    _text.Add(new NewColumnPiece());
                    break;
                case '\x1E':
                    _text.Text("\u2011", look, Link);
                    break;
                case '\x1F':
                    _text.Text("\u00AD", look, Link);
                    break;
                case '\x01' when look.PictureAt >= 0 && !look.Hidden && !look.Deleted:
                    if (!look.IsData && reader._drawings.InText(look.PictureAt, Link, s => reader.Box(s, IsHeader)) is { } picture)
                    {
                        _text.Add(picture);
                    }

                    break;
                case '\x02' when look.Special && noteMark is not null:
                    _text.Text(noteMark, look);
                    break;
                case '\x08' when !look.Hidden && !look.Deleted:
                    if (reader._drawings.At(at - _storyStart, IsHeader, s => reader.Box(s, IsHeader)) is { } box)
                    {
                        _text.Add(box);
                    }

                    break;
            }
        }

        private bool IsHeader => story is DocStory.Headers or DocStory.HeaderBoxes;

        private static void Open(Field field)
        {
            field.Shown = true;
            var code = field.Parsed();
            field.Link = code.Link();
            field.Number = Numbered(code);
            field.Replaced = field.Number is not null;
        }

        private static Func<Look, Piece>? Numbered(FieldCode code) => code.Name switch
        {
            "PAGE" => look => new PagePiece(look, Kind: OldParagraphs.PageKind(code)),
            "NUMPAGES" => look => new PagePiece(look, Total: true, OldParagraphs.PageKind(code)),
            _ => null,
        };

        private void Close(Field field, LetterState look, int at)
        {
            var hasResult = field.Shown;
            if (!hasResult)
            {
                Open(field);
            }

            _fields.RemoveAt(_fields.Count - 1);
            if (Silent)
            {
                return;
            }

            if (field.Number is not null)
            {
                Number(field, look);
            }
            else if (!hasResult)
            {
                WithoutResult(field, look, at);
            }
        }

        /// <summary>Some fields only have their order, and Word draws them by itself.</summary>
        private void WithoutResult(Field field, LetterState look, int at)
        {
            var code = field.Parsed();
            switch (code.Name)
            {
                case "FORMCHECKBOX":
                    var ticked = false;
                    for (var i = at; i > start && _file.Text[i] != '\x13'; i--)
                    {
                        if (_file.Text[i] == '\x01')
                        {
                            foreach (var (_, _, own, piece) in _file.Runs(i, i + 1))
                            {
                                ticked = reader._drawings.Ticked(_styles.Letters(new LetterState(), own.Span, piece).PictureAt) ?? false;
                            }

                            break;
                        }
                    }

                    _text.Text(ticked ? "\u2612" : "\u2610", look);
                    break;
                case "MACROBUTTON" or "GOTOBUTTON":
                    var words = field.Code.ToString().TrimStart().Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
                    _text.Text(words.Length > 2 ? words[2] : "", look);
                    break;
                case "SYMBOL" when code.Words.Count > 0:
                    var sign = code.Words[0];
                    var number = sign.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && int.TryParse(sign[2..], System.Globalization.NumberStyles.HexNumber, null, out var hex) ? hex : int.TryParse(sign, out var plain) ? plain : 0;
                    if (number is >= 32 and < 65536)
                    {
                        var own = look.Copy();
                        own.Symbol = (code.Switches.GetValueOrDefault('f', look.Font ?? ""), (char)number);
                        _text.Text(" ", own);
                    }

                    break;
            }
        }

        private sealed class Field
        {
            public StringBuilder Code { get; } = new();

            public string? Name { get; init; }

            /// <summary>Past its order, in what it shows.</summary>
            public bool Shown { get; set; }

            public string? Link { get; set; }

            public Func<Look, Piece>? Number { get; set; }

            /// <summary>What it shows is worked out anew.</summary>
            public bool Replaced { get; set; }

            public bool Done { get; set; }

            public FieldCode Parsed()
            {
                var code = FieldCode.Parse(Code.ToString());
                return Name is null ? code : code with { Name = Name };
            }
        }
    }
}
