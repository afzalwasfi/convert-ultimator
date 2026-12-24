using System.Buffers;
using System.Text;
using ConvertUltimator.Core.Converters.Documents.Layout;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Old;

/// <summary>Reads rich text (rtf), as Word, WordPad, LibreOffice and many other programs write it.</summary>
internal sealed class RtfReader
{
    private const string Damaged = "This file is damaged or is not what its name says.";
    private const long MostBytes = 1L << 30;
    private const int MostGroups = 10_000;

    /// <summary>Notes in boxes in headers and so on.</summary>
    private const int MostStories = 12;
    private const int MostCells = 512;

    private readonly RtfTokens _tokens;
    private readonly CancellationToken _ct;
    private readonly RtfTables _tables = new();
    private readonly ListCounter _counter = new();
    private readonly Stack<Group> _outer = new();
    private readonly ArrayBufferWriter<byte> _bytes = new();
    private readonly StringBuilder _letters = new();
    private readonly List<Section> _sections = [];
    private readonly IReadOnlyList<FlowBlock>?[] _headers = new IReadOnlyList<FlowBlock>?[6];
    private readonly RtfEdge _edge = new();
    private readonly SectionState _paper = new() { EndNoteKind = NumberKind.Decimal };
    private Group _group = new();
    private Story _story = new(null, null);
    private SectionState _section;
    private string? _title;
    private string? _author;
    private SKColor? _behind;
    private bool _showsBehind;
    private bool _leftAndRight;
    private bool _larger;
    private bool _noLonely;
    private int _tab = 720;
    private int _language;
    private int _note;
    private int _endNote;
    private int _skip;
    private int _stories;

    // Where the reader is in a table, a list, a picture or a shape.
    private int _red;
    private int _green;
    private int _blue;
    private bool _hasColor;
    private RtfFont _font = new();
    private int _styleNumber;
    private int _styleOutline;
    private RtfStyle _style = new();
    private bool _hasStyles;
    private List<RtfLevel> _levels = [];
    private RtfLevel _level = new();
    private int _listId;
    private int _useNumber;
    private Dictionary<int, RtfLevel> _ownLevels = [];
    private int _ownLevel;
    private RtfPicture? _picture;
    private bool _hadPicture;
    private RtfShape? _shape;
    private RtfOldShape? _oldShape;
    private string _settingName = "";
    private string _settingValue = "";
    private int _columnNumber;

    private RtfReader(byte[] bytes, CancellationToken ct)
    {
        _tokens = new RtfTokens(bytes);
        _ct = ct;
        _section = _paper.Copy();
    }

    private enum Place
    {
        Text,

        /// <summary>Nothing in here is shown.</summary>
        Skip,
        Fonts,
        OtherFont,
        Colors,
        Styles,
        Style,
        Lists,
        List,
        Level,
        LevelText,
        Uses,
        Use,
        OwnLevel,
        Info,

        /// <summary>Letters that are kept for whoever opened the group.</summary>
        Words,
        Picture,
        Shape,
        ShapeSetting,
        OldShape,
        Object,

        /// <summary>The number of a list as its program wrote it.</summary>
        Mark,
        OldList,
        Form,

        /// <summary>Two versions of the same: only the one in Unicode counts.</summary>
        Twice,
    }

    /// <summary>Whether a file is rich text, whatever its name says.</summary>
    public static bool IsOne(string path)
    {
        using var file = SourceStream.Open(path);
        Span<byte> start = stackalloc byte[16];
        start = start[..file.ReadAtLeast(start, start.Length, throwOnEndOfStream: false)];
        return IsOne(start);
    }

    private static bool IsOne(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
        {
            bytes = bytes[3..];
        }

        return bytes.TrimStart(" \t\r\n\0"u8).StartsWith("{\\rt"u8);
    }

    public static Flow Read(string path, CancellationToken ct)
    {
        byte[] bytes;
        using (var file = SourceStream.Open(path))
        {
            if (file.Length > MostBytes)
            {
                throw new ConversionException("This file is too large to convert.");
            }

            bytes = new byte[file.Length];
            file.ReadExactly(bytes);
        }

        return Read(bytes, ct);
    }

    internal static Flow Read(byte[] bytes, CancellationToken ct)
    {
        if (!IsOne(bytes))
        {
            throw new ConversionException(Damaged);
        }

        try
        {
            return new RtfReader(bytes, ct).Read();
        }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or InvalidOperationException or OverflowException or FormatException or InvalidCastException or InvalidDataException or KeyNotFoundException)
        {
            throw new ConversionException(Damaged, ex);
        }
    }

    private Flow Read()
    {
        StartLetters(_group);
        StartParagraph(_group);
        for (var count = 0; _tokens.Next(); count++)
        {
            if ((count & 1023) == 0)
            {
                _ct.ThrowIfCancellationRequested();
            }

            switch (_tokens.Kind)
            {
                case RtfKind.Open:
                    Flush();
                    _skip = 0;
                    if (_outer.Count >= MostGroups)
                    {
                        throw new ConversionException(Damaged);
                    }

                    _outer.Push(_group);
                    _group = _group.Inner();
                    break;
                case RtfKind.Close:
                    Flush();
                    _skip = 0;
                    if (_outer.Count > 0)
                    {
                        Leave();
                    }

                    break;
                case RtfKind.Data:
                    if (_skip > 0)
                    {
                        _skip--;
                    }
                    else if (_group.Place == Place.Picture)
                    {
                        _picture?.Data(_tokens.Text);
                    }

                    break;
                case RtfKind.Text:
                    Text(_tokens.Text);
                    break;
                case RtfKind.Byte:
                    if (_skip > 0)
                    {
                        _skip--;
                    }
                    else if (_group.Place == Place.LevelText && _tokens.Number < 32)
                    {
                        // Places for numbers, and the length in front.
                        Decode();
                        _letters.Append((char)_tokens.Number);
                    }
                    else if (_group.Place != Place.Skip)
                    {
                        Byte((byte)_tokens.Number);
                    }

                    break;
                case RtfKind.Sign:
                    Sign((char)_tokens.Number);
                    break;
                case RtfKind.Word:
                    if (_skip > 0)
                    {
                        _skip--;
                    }
                    else
                    {
                        Word(_tokens.Name, _tokens.Number, _tokens.HasNumber);
                    }

                    break;
            }

            if (_outer.Count == 0 && _tokens.Kind == RtfKind.Close)
            {
                break;
            }
        }

        // A file that was cut off still shows what it has.
        Flush();
        while (_outer.Count > 0)
        {
            Leave();
        }

        EndSection(isLast: true);
        if (_sections.Count == 0)
        {
            _sections.Add(_section.Build([]));
        }

        return new Flow(_sections)
        {
            Title = _title,
            Author = _author,
            EvenAndOdd = _leftAndRight,
            DefaultTab = Math.Clamp(_tab, 20, 31680) / 20f,
            LargerGap = _larger,
            Language = Language(_language),
            Paper = _showsBehind ? _behind : null,
        };
    }

    private static string? Language(int number)
    {
        try
        {
            return number is <= 0 or 0x400 or > 0xFFFF ? null : System.Globalization.CultureInfo.GetCultureInfo(number).Name is { Length: > 0 } name ? name : null;
        }
        catch (Exception ex) when (ex is System.Globalization.CultureNotFoundException or ArgumentException)
        {
            return null;
        }
    }

    private void Leave()
    {
        var end = _group.End;
        var inner = _group;
        _group = _outer.Pop();
        end?.Invoke(inner);
    }

    private void Byte(byte one)
    {
        _bytes.GetSpan(1)[0] = one;
        _bytes.Advance(1);
    }

    private void Text(ReadOnlySpan<byte> text)
    {
        if (_group.Place == Place.Picture)
        {
            _picture?.Hex(text);
            return;
        }

        if (_skip > 0)
        {
            var cut = Math.Min(_skip, text.Length);
            _skip -= cut;
            text = text[cut..];
        }

        if (_group.Place != Place.Skip)
        {
            _group.IsStar = false;
            _bytes.Write(text);
        }
    }

    private void Decode()
    {
        if (_bytes.WrittenCount > 0)
        {
            var encoding = _group.Place == Place.Text || _group.Place == Place.Mark ? _tables.Encoding(_group.Font ?? _tables.DefaultFont)
                : _group.Place == Place.Fonts && _font.CodePage is not null and not 42 ? Encoding(_font)
                : _tables.Encoding(-1);
            _letters.Append(encoding.GetString(_bytes.WrittenSpan));
            _bytes.Clear();
        }
    }

    private Encoding Encoding(RtfFont font)
    {
        // The name of a font is written in the letters of that font.
        _tables.Fonts[-2] = font;
        return _tables.Encoding(-2);
    }

    /// <summary>Takes the letters so far to where they belong. Has to happen before anything changes.</summary>
    private void Flush()
    {
        Decode();
        if (_letters.Length == 0)
        {
            return;
        }

        var text = _letters.ToString();
        _letters.Clear();
        switch (_group.Place)
        {
            case Place.Text:
                Plain(text);
                break;
            case Place.Mark:
                _group.Letters.Hidden = false;
                _story.MarkText.Text(text, _group.Letters);
                _group.OwnsLetters = false;
                break;
            case Place.Words or Place.LevelText or Place.OtherFont or Place.Style:
                if (_group.Words is { Length: < 1_000_000 } words)
                {
                    words.Append(text);
                }

                break;
            case Place.Fonts:
                _font.Name += _font.Name.Length < 200 ? text : "";
                if (text.Contains(';'))
                {
                    EndFont();
                }

                break;
            case Place.Colors:
                foreach (var _ in text.Where(c => c == ';'))
                {
                    if (_tables.Colors.Count < 100_000)
                    {
                        _tables.Colors.Add(_hasColor ? new SKColor((byte)_red, (byte)_green, (byte)_blue) : null);
                    }

                    (_red, _green, _blue, _hasColor) = (0, 0, 0, false);
                }

                break;
        }
    }

    private void EndFont()
    {
        _tables.AddFont(_font);
        _font = new RtfFont();
    }

    private void Plain(string text)
    {
        if (text.AsSpan().IndexOfAnyInRange('\0', '\x1F') >= 0)
        {
            foreach (var part in text.Split('\t').Select((p, i) => (Text: p, IsFirst: i == 0)))
            {
                if (!part.IsFirst)
                {
                    Tab();
                }

                Shown(string.Concat(part.Text.Where(c => c >= ' ')));
            }

            return;
        }

        Shown(text);
    }

    private void Shown(string text)
    {
        if (text.Length == 0)
        {
            return;
        }

        if (_story.Fields.FindLast(f => f.Number is not null) is { } field)
        {
            Number(field);
            return;
        }

        _story.Text.Behind = _group.ParagraphShade.Color;
        _story.Text.Text(text, _group.Letters, _story.Link);
        _group.OwnsLetters = false;
    }

    /// <summary>The number of the page takes the look of the one that was there.</summary>
    private void Number(Field field)
    {
        if (!field.Done && !_group.Letters.Hidden && !_group.Letters.Deleted)
        {
            field.Done = true;
            _story.Text.Add(field.Number!(_story.Text.Look(_group.Letters, _story.Link)));
            _group.OwnsLetters = false;
        }
    }

    private bool IsSilent => _story.Fields.Exists(f => f.Number is not null);

    private void Add(Piece piece)
    {
        if (!IsSilent && !_group.Letters.Hidden && !_group.Letters.Deleted)
        {
            _story.Text.Add(piece);
        }
    }

    private void Tab()
    {
        if (_group.Place == Place.Mark)
        {
            _story.MarkHasTab = true;
        }
        else if (!IsSilent)
        {
            _story.Text.Tab(_group.Letters);
            _group.OwnsLetters = false;
        }
    }

    private void Sign(char sign)
    {
        if (_skip > 0)
        {
            _skip--;
            return;
        }

        switch (sign)
        {
            case '*':
                _group.IsStar = true;
                break;
            case '~':
                Letter('\u00A0');
                break;
            case '_':
                Letter('\u2011');
                break;
            case '-':
                Letter('\u00AD');
                break;
            case '\\' or '{' or '}':
                if (_group.Place != Place.Skip)
                {
                    Byte((byte)sign);
                }

                break;
            case '\r' or '\n':
                Word("par", 0, false);
                break;
            case '\t':
                Word("tab", 0, false);
                break;
        }
    }

    private void Letter(char letter)
    {
        if (_group.Place != Place.Skip)
        {
            Decode();
            _letters.Append(letter);
        }
    }

    private void StartLetters(Group group)
    {
        group.Letters = new LetterState { Size = 24, BiSize = 24, Font = _tables.FontName(_tables.DefaultFont), BiFont = _tables.FontName(_tables.DefaultFont) };
        group.OwnsLetters = true;
        group.LetterShade = default;
        group.Font = null;
        (group.Way, group.Script) = (0, 0);
    }

    private void StartParagraph(Group group)
    {
        group.Paragraph = new ParagraphState { NoLonelyLines = _noLonely, Style = 0 };
        group.OwnsParagraph = true;
        group.ParagraphShade = default;
        group.HasIndent = false;
        (group.TabKind, group.TabLeader) = (TabKind.Left, null);
    }

    private void Word(string word, int number, bool hasNumber)
    {
        var isStar = _group.IsStar;
        _group.IsStar = false;
        if (_group.Place == Place.Skip)
        {
            return;
        }

        if (word is "u")
        {
            Decode();
            _letters.Append((char)(ushort)number);
            _skip = _group.After;
            return;
        }

        if (word is "uc")
        {
            _group.After = Math.Clamp(number, 0, 100);
            return;
        }

        if (Special(word) is { } letter)
        {
            Letter(letter);
            return;
        }

        Flush();
        if (_group.Place == Place.Twice)
        {
            _group.Place = word == "ud" ? _group.Real : Place.Skip;
            return;
        }

        if (word == "upr")
        {
            (_group.Real, _group.Place) = (_group.Place, Place.Twice);
            return;
        }

        var on = !hasNumber || number != 0;
        var isKnown = _group.Place switch
        {
            Place.Text => Destination(word) || TextWord(word, number, on),
            Place.Fonts => FontWord(word, number),
            Place.Colors => ColorWord(word, number),
            Place.Styles or Place.Style => StyleWord(word, number, hasNumber),
            Place.Lists or Place.List or Place.Level => ListWord(word, number, hasNumber),
            Place.Uses or Place.Use or Place.OwnLevel => UseWord(word, number, hasNumber),
            Place.Info => InfoWord(word),
            Place.Picture => PictureWord(word, number),
            Place.Shape or Place.ShapeSetting => ShapeWord(word, number),
            Place.OldShape => OldShapeWord(word, number),
            Place.Object => ObjectWord(word),
            Place.Mark => MarkWord(word, number, on),
            Place.OldList => OldListWord(word, number, hasNumber),
            Place.Form => FormWord(word, number),
            Place.Words => WordsWord(word),
            _ => false,
        };
        if (isStar && !isKnown)
        {
            // Something newer than this reader, which the file itself says can be left out.
            _group.Place = Place.Skip;
        }
    }

    private static char? Special(string word) => word switch
    {
        "emdash" => '\u2014',
        "endash" => '\u2013',
        "bullet" => '\u2022',
        "lquote" => '\u2018',
        "rquote" => '\u2019',
        "ldblquote" => '\u201C',
        "rdblquote" => '\u201D',
        "emspace" => '\u2003',
        "enspace" => '\u2002',
        "qmspace" => '\u2005',
        "zwj" => '\u200D',
        "zwnj" => '\u200C',
        "zwbo" => '\u200B',
        "zwnbo" => '\u2060',
        "ltrmark" => '\u200E',
        "rtlmark" => '\u200F',
        _ => null,
    };

    /// <summary>Words that open a group with something other than text.</summary>
    private bool Destination(string word)
    {
        switch (word)
        {
            case "fonttbl":
                _group.Place = Place.Fonts;
                _group.End = _ =>
                {
                    if (_font.Name.Length > 0)
                    {
                        EndFont();
                    }

                    // The text may have begun without saying a font.
                    foreach (var group in _outer.Append(_group))
                    {
                        group.Letters.Font ??= _tables.FontName(_tables.DefaultFont);
                        group.Letters.BiFont ??= _tables.FontName(_tables.DefaultFont);
                    }
                };
                return true;
            case "colortbl":
                _group.Place = Place.Colors;
                return true;
            case "stylesheet":
                _group.Place = Place.Styles;
                return true;
            case "generator":
                var program = new StringBuilder();
                (_group.Place, _group.Words) = (Place.Words, program);
                _group.End = _ => _hasStyles = program.ToString() is var made && (made.Contains("Office/", StringComparison.Ordinal) || made.Contains("Collabora", StringComparison.Ordinal)) && !made.Contains("Microsoft", StringComparison.OrdinalIgnoreCase);
                return true;
            case "listtable":
                _group.Place = Place.Lists;
                return true;
            case "listoverridetable":
                _group.Place = Place.Uses;
                return true;
            case "info":
                _group.Place = Place.Info;
                return true;
            case "header" or "headerr" or "headerl" or "headerf" or "footer" or "footerr" or "footerl" or "footerf":
                if (_story.Outer is not null)
                {
                    _group.Place = Place.Skip;
                    return true;
                }

                Enter(null, blocks => Header(word, blocks));
                return true;
            case "footnote":
                Footnote();
                return true;
            case "field":
                return StartField();
            case "fldinst":
                if (_story.Fields.Count > 0)
                {
                    (_group.Place, _group.Words) = (Place.Words, _story.Fields[^1].Code);
                }

                return true;
            case "fldrslt":
                if (_story.Fields.Count > 0)
                {
                    Open(_story.Fields[^1]);
                }

                return true;
            case "ffdata":
                _group.Place = Place.Form;
                return true;
            case "bkmkstart":
                var name = new StringBuilder();
                (_group.Place, _group.Words) = (Place.Words, name);
                _group.End = _ =>
                {
                    if (name.ToString().Trim() is { Length: > 0 } text && _story.Names.Count < 1000)
                    {
                        _story.Names.Add(text);
                    }
                };
                return true;
            case "pict":
                StartPicture(picture =>
                {
                    if (((Piece?)picture.Build(_story.Link) ?? picture.Rule(Room())) is { } piece)
                    {
                        _hadPicture = true;
                        Add(piece);
                    }
                });
                return true;
            case "shppict":
                _hadPicture = false;
                return true;
            case "nonshppict":
                // The same picture for older programs.
                _group.Place = _hadPicture ? Place.Skip : Place.Text;
                _hadPicture = false;
                return true;
            case "shp" or "shpgrp":
                StartShape(word == "shpgrp");
                return true;
            case "background":
                StartBackground();
                return true;
            case "do":
                StartOldShape();
                return true;
            case "object":
                _group.Place = Place.Object;
                return true;
            case "listtext" or "pntext":
                _story.MarkText.Take();
                _story.MarkHasTab = false;
                _group.Place = Place.Mark;
                return true;
            case "pn":
                _story.OldList = new RtfLevel { Format = 0, IsWhole = true };
                (_story.OldBefore, _story.OldAfter) = ("", "");
                _group.Place = Place.OldList;
                return true;
            case "nesttableprops":
                var row = (_story.Row, _story.RowIsUsed, _story.Cell, _story.CellShade);
                _group.End = _ => (_story.Row, _story.RowIsUsed, _story.Cell, _story.CellShade) = row;
                (_story.Row, _story.RowIsUsed, _story.Cell, _story.CellShade) = (new RowState(), false, new CellState(), default);
                return true;

            // Formulas: their letters one after the other are better than nothing.
            case "moMath" or "moMathPara" or "mr" or "mf" or "mnum" or "me" or "mrad" or "mnary" or "mfunc" or "mfName" or "mlim" or "mlimLow" or "mlimUpp" or "macc" or "mbar" or "mbox" or "mborderBox"
                or "mgroupChr" or "mphant" or "meqArr" or "mm" or "mmr" or "msPre" or "msSup" or "msSub" or "msSubSup" or "md" or "mmath":
                return true;
            case "mden":
                Shown("/");
                return true;
            case "msup" or "msub":
                OwnLetters().Script = word == "msup" ? Script.Super : Script.Sub;
                return true;
            case "nonesttables" or "shprslt" or "filetbl" or "revtbl" or "rsidtbl" or "xe" or "tc" or "tcn" or "rxe" or "template" or "bkmkend" or "atnid" or "atnauthor" or "annotation" or "ftnsep" or "ftnsepc"
                or "ftncn" or "aftnsep" or "aftnsepc" or "aftncn" or "private" or "comment" or "falt" or "panose" or "pntxta" or "pntxtb" or "mmathPict" or "objdata" or "objclass" or "objname" or "themedata"
                or "colorschememapping" or "latentstyles" or "datastore" or "userprops" or "xmlnstbl" or "wgrffmtfilter" or "defchp" or "defpap" or "docvar" or "mctrlPr":
                _group.Place = Place.Skip;
                return true;
            default:
                return false;
        }
    }

    /// <summary>Text with a life of its own, such as a header, a note or a box.</summary>
    private void Enter(string? noteMark, Action<IReadOnlyList<FlowBlock>> done)
    {
        if (_stories >= MostStories)
        {
            _group.Place = Place.Skip;
            return;
        }

        _stories++;
        var before = _group.End;
        _story = new Story(_story, noteMark);
        StartLetters(_group);
        StartParagraph(_group);
        _group.Place = Place.Text;
        _group.End = inner =>
        {
            // The last paragraph may end with the group.
            var outer = _group;
            _group = inner;
            EndParagraph(isLast: true);
            var blocks = _story.Blocks.Finish();
            _group = outer;
            _story = _story.Outer!;
            _stories--;
            done(blocks);
            before?.Invoke(inner);
        };
    }

    private void Header(string word, IReadOnlyList<FlowBlock> blocks)
    {
        var at = word switch
        {
            "headerl" => 0,
            "footerl" => 2,
            "headerf" => 4,
            "footerf" => 5,
            _ => word.StartsWith("header", StringComparison.Ordinal) ? 1 : 3,
        };
        _headers[at] = blocks;
    }

    private void Footnote()
    {
        // The number stands in front of the note; a mark of one's own is already in the text.
        var look = _story.NoteLook;
        _story.NoteLook = null;
        var atEnd = false;
        var place = _story;
        if (_stories >= MostStories || IsSilent)
        {
            _group.Place = Place.Skip;
            return;
        }

        var letters = _group.Letters;
        Enter("", blocks =>
        {
            if (!letters.Hidden && !letters.Deleted)
            {
                place.Text.Add(new NotePiece(_noteMark, look ?? place.Text.Look(letters), blocks, atEnd));
            }
        });
        var story = _story;
        story.IsNote = true;
        story.CountNote = isEnd =>
        {
            atEnd = isEnd;
            story.NoteMark = look is null ? "" : Numbering.Text(isEnd ? ++_endNote : ++_note, isEnd ? _section.EndNoteKind : _section.NoteKind);
        };
        var end = _group.End!;
        _group.End = inner =>
        {
            story.Count(false);
            var mark = story.NoteMark ?? "";
            _noteMark = mark;
            end(inner);
        };
    }

    private string _noteMark = "";

    private bool StartField()
    {
        var outer = _group.Place == Place.Words ? _group.Words : null;
        var field = new Field { OuterCode = outer };
        var story = _story;
        story.Fields.Add(field);
        _group.Place = Place.Text;
        _group.End = inner =>
        {
            if (!field.Shown)
            {
                _group = Swap(inner, () => WithoutResult(field));
            }
            else if (field.Number is not null)
            {
                _group = Swap(inner, () => Number(field));
            }

            story.Fields.Remove(field);
        };
        return true;

        // What is added at the end takes the look of the field, not of what is around it.
        Group Swap(Group own, Action act)
        {
            var kept = _group;
            _group = own;
            act();
            return kept;
        }
    }

    private void Open(Field field)
    {
        field.Shown = true;
        if (field.OuterCode is not null)
        {
            // The result of a field in the order of another one belongs to that order.
            (_group.Place, _group.Words) = (Place.Words, field.OuterCode);
            return;
        }

        var code = FieldCode.Parse(field.Code.ToString());
        field.Link = code.Link();
        field.Number = Numbered(code);
        _group.Place = Place.Text;
    }

    private static Func<Look, Piece>? Numbered(FieldCode code) => code.Name switch
    {
        "PAGE" => look => new PagePiece(look, Kind: OldParagraphs.PageKind(code)),
        "NUMPAGES" => look => new PagePiece(look, Total: true, OldParagraphs.PageKind(code)),
        _ => null,
    };

    private void WithoutResult(Field field)
    {
        var code = FieldCode.Parse(field.Code.ToString());
        if (field.OuterCode is not null)
        {
            return;
        }

        field.Number = Numbered(code);
        if (field.Number is not null)
        {
            Number(field);
            return;
        }

        _group.Place = Place.Text;
        switch (code.Name)
        {
            case "FORMCHECKBOX":
                Shown(field.IsTicked ? "\u2612" : "\u2610");
                break;
            case "MACROBUTTON" or "GOTOBUTTON":
                var words = field.Code.ToString().TrimStart().Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
                Shown(words.Length > 2 ? words[2] : "");
                break;
            case "SYMBOL" when code.Words.Count > 0:
                var sign = code.Words[0];
                var number = sign.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && int.TryParse(sign[2..], System.Globalization.NumberStyles.HexNumber, null, out var hex) ? hex : int.TryParse(sign, out var plain) ? plain : 0;
                if (number is >= 32 and < 65536)
                {
                    OwnLetters().Symbol = (code.Switches.GetValueOrDefault('f', _group.Letters.Font ?? ""), (char)number);
                    Shown(" ");
                }

                break;
        }
    }

    private bool FormWord(string word, int number)
    {
        if (_story.Fields.Count > 0)
        {
            var field = _story.Fields[^1];
            if (word == "ffres" && number is 0 or 1)
            {
                field.IsTicked = number == 1;
                field.HasTick = true;
            }
            else if (word == "ffdefres" && !field.HasTick)
            {
                field.IsTicked = number == 1;
            }
        }

        return true;
    }

    /// <summary>The width that text has here.</summary>
    private float Room()
    {
        var state = _group.Paragraph;
        var room = _section.PageWidth - _section.Left - _section.Right - state.Start - state.End;
        var (row, at) = (_story.Row, _story.Blocks.CellsDone);
        if (state.Depth > 0 && at < row.Cells.Count)
        {
            room = row.Cells[at].End - (at > 0 ? row.Cells[at - 1].End : row.Left) - (row.Padding[0] ?? row.Gap) - (row.Padding[2] ?? row.Gap);
        }

        return Math.Clamp(room, 20, 31680) / 20f;
    }

    private void StartPicture(Action<RtfPicture> done)
    {
        var (before, end) = (_picture, _group.End);
        var picture = new RtfPicture();
        _picture = picture;
        _group.Place = Place.Picture;
        _group.End = inner =>
        {
            _picture = before;
            done(picture);
            end?.Invoke(inner);
        };
    }

    private bool PictureWord(string word, int number)
    {
        if (word == "picprop")
        {
            var before = _shape;
            _shape = _picture?.Shape;
            _group.Place = _shape is null ? Place.Skip : Place.Shape;
            _group.End = _ => _shape = before;
            return true;
        }

        _picture?.Word(word, number);
        return word == "bliptag";
    }

    private void StartShape(bool isGroup)
    {
        var outer = _shape;
        var shape = new RtfShape();
        shape.Art.IsGroup = isGroup;
        _shape = shape;
        var place = _group.Place;
        _group.Place = Place.Shape;
        var letters = _group.Letters;
        _group.End = _ =>
        {
            _shape = outer;
            if (outer is not null && place == Place.Shape)
            {
                outer.Parts.Add(shape);
            }
            else if (!letters.Hidden && !letters.Deleted && !IsSilent && shape.Build() is { } piece)
            {
                _story.Text.Add(piece);
            }
        };
    }

    private void StartBackground()
    {
        var outer = _shape;
        var shape = new RtfShape { IsPaper = true };
        _shape = shape;
        _group.Place = Place.Shape;
        _group.End = _ =>
        {
            _shape = outer;
            _behind = OfficeArt.Color(shape.Art.Settings.GetValueOrDefault(0x181, 0xFFFFFFu));
        };
    }

    private bool WordsWord(string word)
    {
        if (word == "pict" && _group.IsValue)
        {
            var shape = _shape;
            StartPicture(picture => shape?.Picture(picture.Bytes()));
            return true;
        }

        return word == "field" && StartField();
    }

    private bool ShapeWord(string word, int number)
    {
        switch (word)
        {
            case "shpinst":
                return true;
            case "shp" or "shpgrp":
                if (_shape is not { IsPaper: true })
                {
                    StartShape(word == "shpgrp");
                }

                return true;
            case "shprslt" or "hl":
                _group.Place = Place.Skip;
                return true;
            case "shptxt":
                if (_shape is { } shape)
                {
                    Enter(null, blocks => shape.Blocks = blocks);
                }

                return true;
            case "sp":
                (_settingName, _settingValue) = ("", "");
                _group.Place = Place.ShapeSetting;
                _group.End = _ => _shape?.Set(_settingName.Trim(), _settingValue);
                return true;
            case "sn" or "sv":
                var words = new StringBuilder();
                (_group.Place, _group.Words, _group.IsValue) = (Place.Words, words, word == "sv");
                _group.End = _ => (_settingName, _settingValue) = word == "sn" ? (words.ToString(), _settingValue) : (_settingName, words.ToString());
                return true;
        }

        _shape?.Word(word, number);
        return false;
    }

    private void StartOldShape()
    {
        var outer = _oldShape;
        var shape = new RtfOldShape();
        _oldShape = shape;
        _group.Place = Place.OldShape;
        _group.End = _ =>
        {
            _oldShape = outer;
            if (shape.Build() is { } piece)
            {
                Add(piece);
            }
        };
    }

    private bool OldShapeWord(string word, int number)
    {
        if (word == "dptxbxtext" && _oldShape is { } shape)
        {
            Enter(null, blocks => shape.Blocks = [.. shape.Blocks, .. blocks]);
            return true;
        }

        _oldShape?.Word(word, number);
        return false;
    }

    private bool ObjectWord(string word)
    {
        if (word == "result")
        {
            _group.Place = Place.Text;
            return true;
        }

        return false;
    }

    private bool InfoWord(string word)
    {
        if (word is not ("title" or "author"))
        {
            if (_outer.Count > 0 && _outer.Peek().Place == Place.Info)
            {
                _group.Place = Place.Skip;
            }

            return false;
        }

        var text = new StringBuilder();
        (_group.Place, _group.Words) = (Place.Words, text);
        _group.End = _ =>
        {
            if (text.ToString().Trim() is { Length: > 0 } found)
            {
                (_title, _author) = word == "title" ? (found, _author) : (_title, found);
            }
        };
        return true;
    }

    private bool FontWord(string word, int number)
    {
        switch (word)
        {
            case "f":
                if (_font.Name.Length > 0)
                {
                    EndFont();
                }

                _font.Number = number;
                break;
            case "froman":
                _font.Kind = 1;
                break;
            case "fswiss":
                _font.Kind = 2;
                break;
            case "fmodern":
                _font.Kind = 3;
                break;
            case "fcharset":
                _font.Charset(number);
                break;
            case "cpg" when number > 0:
                _font.CodePage = number;
                break;
            case "falt":
                var (font, other) = (_font, new StringBuilder());
                (_group.Place, _group.Words) = (Place.OtherFont, other);
                _group.End = _ => font.Other = other.ToString();
                return true;
            case "fname" or "panose" or "fontemb" or "fontfile":
                _group.Place = Place.Skip;
                return true;
        }

        return false;
    }

    private bool ColorWord(string word, int number)
    {
        switch (word)
        {
            case "red":
                (_red, _hasColor) = (number, true);
                break;
            case "green":
                (_green, _hasColor) = (number, true);
                break;
            case "blue":
                (_blue, _hasColor) = (number, true);
                break;
        }

        return false;
    }

    private bool StyleWord(string word, int number, bool hasNumber)
    {
        if (_group.Place == Place.Styles)
        {
            // Each style is a group in the group of them all.
            var name = new StringBuilder();
            (_group.Place, _group.Words) = (Place.Style, name);
            (_styleNumber, _styleOutline, _style) = (0, 9, new RtfStyle());
            _group.End = _ => _tables.AddStyle(_styleNumber, name.ToString(), _styleOutline, _style);
        }

        switch (word)
        {
            case "s" or "cs" or "ts" or "ds":
                _styleNumber = number;
                return true;
            case "sbasedon":
                _style.Base = number;
                return true;
            case "keycode":
                _group.Place = Place.Skip;
                return true;
            case "outlinelevel":
                _styleOutline = number;
                break;
        }

        if (_style.Words.Count < 200)
        {
            _style.Words.Add((word, number, hasNumber));
        }

        return false;
    }

    private bool ListWord(string word, int number, bool hasNumber)
    {
        switch (word)
        {
            case "list":
                _group.Place = Place.List;
                (_levels, _listId) = ([], 0);
                _group.End = _ => _tables.AddList(_listId, _levels);
                return true;
            case "listid":
                _listId = number;
                return true;
            case "listlevel":
                StartLevel();
                return true;
            case "listname" or "liststylename" or "listpicture":
                _group.Place = Place.Skip;
                return true;
        }

        if (_group.Place == Place.Level)
        {
            LevelWord(word, number, hasNumber);
        }

        return false;
    }

    private void StartLevel()
    {
        var level = new RtfLevel { IsWhole = true };
        _level = level;
        _group.Place = Place.Level;
        if (_levels.Count < 9)
        {
            _levels.Add(level);
        }
    }

    private void LevelWord(string word, int number, bool hasNumber)
    {
        switch (word)
        {
            case "levelnfc" or "levelnfcn":
                _level.Format = number;
                break;
            case "leveljc" or "leveljcn":
                _level.Side = number;
                break;
            case "levelfollow":
                _level.Follow = number;
                break;
            case "levelstartat":
                _level.Start = number;
                break;
            case "levellegal":
                _level.Plain = !hasNumber || number != 0;
                break;
            case "levelnorestart":
                _level.GoesOn = !hasNumber || number != 0;
                break;
            case "leveltext":
                var (level, text) = (_level, new StringBuilder());
                (_group.Place, _group.Words) = (Place.LevelText, text);
                _group.End = _ => level.Text = text.ToString();
                break;
            case "levelnumbers":
                _group.Place = Place.Skip;
                break;
            default:
                _level.Word(word, number, hasNumber);
                break;
        }
    }

    private bool UseWord(string word, int number, bool hasNumber)
    {
        switch (word)
        {
            case "listoverride":
                (_listId, _useNumber, _ownLevels, _ownLevel) = (0, 0, [], 0);
                _group.Place = Place.Use;
                _group.End = _ => _tables.AddUse(_useNumber, _listId, _ownLevels);
                return true;
            case "listid":
                _listId = number;
                return true;
            case "ls" when _group.Place == Place.Use:
                _useNumber = number;
                return true;
            case "lfolevel":
                _group.Place = Place.OwnLevel;
                _level = new RtfLevel();
                _group.End = _ =>
                {
                    if (_ownLevel < 9 && (_level.Start is not null || _level.IsWhole))
                    {
                        _ownLevels[_ownLevel] = _level;
                    }

                    _ownLevel++;
                };
                return true;
            case "listlevel" when _group.Place == Place.OwnLevel:
                _level.IsWhole = true;
                _group.Place = Place.Level;
                return true;
            case "levelstartat":
                _level.Start = number;
                return true;
        }

        return false;
    }

    private bool MarkWord(string word, int number, bool on)
    {
        switch (word)
        {
            case "tab":
                Tab();
                return true;
            case "pard" or "par":
                return true;
        }

        return LetterWord(word, number, on);
    }

    private bool OldListWord(string word, int number, bool hasNumber)
    {
        if (_story.OldList is not { } list)
        {
            return false;
        }

        switch (word)
        {
            case "pnlvlblt":
                list.Format = 23;
                break;
            case "pnlvlcont":
                list.Format = 255;
                break;
            case "pndec":
                list.Format = 0;
                break;
            case "pnucrm":
                list.Format = 1;
                break;
            case "pnlcrm":
                list.Format = 2;
                break;
            case "pnucltr":
                list.Format = 3;
                break;
            case "pnlcltr":
                list.Format = 4;
                break;
            case "pnord" or "pnordt":
                list.Format = 5;
                break;
            case "pncard":
                list.Format = 6;
                break;
            case "pnstart":
                list.Start = number;
                break;
            case "pnf":
                list.Word("f", number, hasNumber);
                break;
            case "pnfs":
                list.Word("fs", number, hasNumber);
                break;
            case "pnb":
                list.Word("b", number, hasNumber);
                break;
            case "pni":
                list.Word("i", number, hasNumber);
                break;
            case "pncf":
                list.Word("cf", number, hasNumber);
                break;
            case "pntxtb" or "pntxta":
                var (story, text) = (_story, new StringBuilder());
                (_group.Place, _group.Words) = (Place.Words, text);
                _group.End = _ => (story.OldBefore, story.OldAfter) = word == "pntxtb" ? (text.ToString(), story.OldAfter) : (story.OldBefore, text.ToString());
                return true;
        }

        return true;
    }

    private LetterState OwnLetters()
    {
        if (!_group.OwnsLetters)
        {
            _group.Letters = _group.Letters.Copy();
            _group.OwnsLetters = true;
        }

        return _group.Letters;
    }

    private ParagraphState OwnParagraph()
    {
        if (!_group.OwnsParagraph)
        {
            _group.Paragraph = _group.Paragraph.Copy();
            _group.OwnsParagraph = true;
        }

        return _group.Paragraph;
    }

    private RowState OwnRow()
    {
        if (_story.RowIsUsed)
        {
            _story.Row = _story.Row.Copy();
            _story.RowIsUsed = false;
        }

        return _story.Row;
    }

    private bool LetterWord(string word, int number, bool on)
    {
        switch (word)
        {
            case "plain":
                StartLetters(_group);
                return true;
            case "ltrch":
                (_group.Way, _group.Script) = (1, 0);
                OwnLetters().RightToLeft = false;
                return true;
            case "rtlch":
                (_group.Way, _group.Script) = (2, 0);
                OwnLetters().RightToLeft = true;
                return true;
            case "loch":
                _group.Script = 1;
                return true;
            case "hich":
                _group.Script = 2;
                return true;
            case "dbch":
                _group.Script = 3;
                return true;
            case "f":
                _group.Font = number;
                if (_group.Script == 3)
                {
                    OwnLetters().FarFont = _tables.FontName(number) ?? _group.Letters.FarFont;
                    return true;
                }

                break;
            case "af":
                if (_group.Script == 3)
                {
                    OwnLetters().FarFont = _tables.FontName(number) ?? _group.Letters.FarFont;
                }
                else if (_group.Script == 1)
                {
                    OwnLetters().Font = _tables.FontName(number) ?? _group.Letters.Font;
                }
                else if (_group.Script == 0 && _group.Way != 1)
                {
                    OwnLetters().BiFont = _tables.FontName(number) ?? _group.Letters.BiFont;
                }

                return true;
            case "afs" or "ab" or "ai":
                // What goes for the other direction than the letters that follow.
                if (_group.Way != 1)
                {
                    RtfLooks.Letter(OwnLetters(), _tables, word[1..], number, on, usual: false, bi: true);
                }

                return true;
            case "cb" or "chcbpat":
                _group.LetterShade = _group.LetterShade with { Back = _tables.Color(number) };
                OwnLetters().Shade = _group.LetterShade.Color;
                return true;
            case "chcfpat":
                _group.LetterShade = _group.LetterShade with { Front = _tables.Color(number) };
                OwnLetters().Shade = _group.LetterShade.Color;
                return true;
            case "chshdng":
                _group.LetterShade = _group.LetterShade with { Part = number };
                OwnLetters().Shade = _group.LetterShade.Color;
                return true;
            case "lang":
                _language = _language == 0 && number != 1024 ? number : _language;
                return true;
        }

        return RtfLooks.Letter(OwnLetters(), _tables, word, number, on, usual: _group.Way != 2, bi: _group.Way != 1);
    }

    private bool TextWord(string word, int number, bool on)
    {
        switch (word)
        {
            case "rtf":
                return true;
            case "par":
                EndParagraph();
                return true;
            case "pard":
                StartParagraph(_group);
                _story.OldList = null;
                return true;
            case "sect":
                if (_story.Outer is null)
                {
                    EndSection(isLast: false);
                }

                return true;
            case "sectd":
                if (_story.Outer is null)
                {
                    _section = _paper.Copy();
                }

                return true;
            case "cell":
                EndCell(1);
                return true;
            case "nestcell":
                EndCell(2);
                return true;
            case "row":
                EndRow(1);
                return true;
            case "nestrow":
                EndRow(2);
                return true;
            case "trowd":
                (_story.Row, _story.RowIsUsed, _story.Cell, _story.CellShade) = (new RowState { Gap = 0 }, false, new CellState(), default);
                return true;
            case "cellx":
                var row = OwnRow();
                if (row.Cells.Count < MostCells)
                {
                    _story.Cell.End = Math.Clamp(number, -31680, 100_000);
                    row.Cells.Add(_story.Cell);
                }

                (_story.Cell, _story.CellShade) = (new CellState(), default);
                return true;
            case "tab":
                Tab();
                return true;
            case "line" or "lbr":
                if (!IsSilent)
                {
                    _story.Text.Line(_group.Letters);
                    _group.OwnsLetters = false;
                }

                return true;
            case "page":
                Add(new NewPagePiece());
                return true;
            case "column":
                Add(new NewColumnPiece());
                return true;
            case "chpgn":
                Add(new PagePiece(_story.Text.Look(_group.Letters, _story.Link)));
                _group.OwnsLetters = false;
                return true;
            case "chftn":
                if (_story.IsNote)
                {
                    _story.Count(_story.IsEndNote);
                    Shown(_story.NoteMark ?? "");
                }
                else
                {
                    _story.NoteLook = _story.Text.Look(_group.Letters);
                    _group.OwnsLetters = false;
                }

                return true;
            case "ftnalt":
                if (_story.IsNote)
                {
                    _story.IsEndNote = true;
                    _story.Count(true);
                }

                return true;
            case "ansicpg":
                _tables.CodePage = number > 0 ? number : 1252;
                return true;
            case "mac":
                _tables.CodePage = 10000;
                return true;
            case "pc":
                _tables.CodePage = 437;
                return true;
            case "pca":
                _tables.CodePage = 850;
                return true;
            case "deff":
                _tables.DefaultFont = number;
                return true;
            case "deflang":
                _language = _language == 0 && number != 1024 ? number : _language;
                return true;
            case "deftab":
                _tab = number > 0 ? number : 720;
                return true;
            case "facingp":
                _leftAndRight = on;
                return true;
            case "htmautsp":
                _larger = on;
                return true;
            case "widowctrl":
                _noLonely = on;
                OwnParagraph().NoLonelyLines = on;
                return true;
            case "viewbksp":
                _showsBehind = on;
                return true;
            case "ftnstart":
                _note = Math.Clamp(number, 1, 1_000_000) - 1;
                return true;
            case "aftnstart":
                _endNote = Math.Clamp(number, 1, 1_000_000) - 1;
                return true;
        }

        if (_hasStyles && word is "s" or "cs")
        {
            // Word writes everything a style says again in the text, and goes by that alone. LibreOffice leaves it out.
            foreach (var (own, value, has) in _tables.Words(number))
            {
                var isOn = !has || value != 0;
                _ = LetterWord(own, value, isOn) || (word == "s" && (ParagraphWord(own, value, isOn) || _edge.Word(own, value, _tables)));
            }

            (_group.Way, _group.Script) = (0, 0);
        }

        return word is "cs" or "ts" or "ds" || LetterWord(word, number, on) || ParagraphWord(word, number, on) || TableWord(word, number, on) || _edge.Word(word, number, _tables) || PageWord(word, number, on);
    }

    private bool ParagraphWord(string word, int number, bool on)
    {
        switch (word)
        {
            case "tx":
                var paragraph = OwnParagraph();
                if (paragraph.Tabs.Count < 100)
                {
                    paragraph.Tabs[number] = new TabStop(Math.Clamp(number, -31680, 31680) / 20f, _group.TabKind, _group.TabLeader);
                }

                (_group.TabKind, _group.TabLeader) = (TabKind.Left, null);
                return true;
            case "tb":
                (_group.TabKind, _group.TabLeader) = (TabKind.Left, null);
                return true;
            case "tqr":
                _group.TabKind = TabKind.Right;
                return true;
            case "tqc":
                _group.TabKind = TabKind.Center;
                return true;
            case "tqdec":
                _group.TabKind = TabKind.Decimal;
                return true;
            case "tldot":
                _group.TabLeader = '.';
                return true;
            case "tlmdot":
                _group.TabLeader = '\u00B7';
                return true;
            case "tlhyph":
                _group.TabLeader = '-';
                return true;
            case "tlul" or "tlth":
                _group.TabLeader = '_';
                return true;
            case "tleq":
                _group.TabLeader = '=';
                return true;
            case "cbpat":
                _group.ParagraphShade = _group.ParagraphShade with { Back = _tables.Color(number) };
                OwnParagraph().Shade = _group.ParagraphShade.Color;
                return true;
            case "cfpat":
                _group.ParagraphShade = _group.ParagraphShade with { Front = _tables.Color(number) };
                OwnParagraph().Shade = _group.ParagraphShade.Color;
                return true;
            case "shading":
                _group.ParagraphShade = _group.ParagraphShade with { Part = number };
                OwnParagraph().Shade = _group.ParagraphShade.Color;
                return true;
            case "brdrt":
                _edge.Begin(e => OwnParagraph().Top = e);
                return true;
            case "brdrl":
                _edge.Begin(e => OwnParagraph().Left = e);
                return true;
            case "brdrb":
                _edge.Begin(e => OwnParagraph().Bottom = e);
                return true;
            case "brdrr":
                _edge.Begin(e => OwnParagraph().Right = e);
                return true;
            case "box":
                _edge.Begin(e =>
                {
                    var all = OwnParagraph();
                    (all.Top, all.Left, all.Bottom, all.Right) = (e, e, e, e);
                });
                return true;
            case "brdrbtw" or "brdrbar" or "chbrdr":
                _edge.Begin(null);
                return true;
            case "li" or "lin" or "fi":
                _group.HasIndent = true;
                break;
        }

        return RtfLooks.Paragraph(OwnParagraph(), word, number, on);
    }

    private bool TableWord(string word, int number, bool on)
    {
        var story = _story;
        switch (word)
        {
            case "clcbpat" or "clcbpatraw":
                story.CellShade = story.CellShade with { Back = _tables.Color(number) };
                story.Cell.Shade = story.CellShade.Color;
                return true;
            case "clcfpat" or "clcfpatraw":
                story.CellShade = story.CellShade with { Front = _tables.Color(number) };
                story.Cell.Shade = story.CellShade.Color;
                return true;
            case "clshdng" or "clshdngraw":
                story.CellShade = story.CellShade with { Part = number };
                story.Cell.Shade = story.CellShade.Color;
                return true;
            case "clbrdrt":
                _edge.Begin(e => story.Cell.Top = e);
                return true;
            case "clbrdrl":
                _edge.Begin(e => story.Cell.Left = e);
                return true;
            case "clbrdrb":
                _edge.Begin(e => story.Cell.Bottom = e);
                return true;
            case "clbrdrr":
                _edge.Begin(e => story.Cell.Right = e);
                return true;
            case "cldglu" or "cldgll":
                _edge.Begin(null);
                return true;
            case "trbrdrt":
                _edge.Begin(e => OwnRow().Top = e);
                return true;
            case "trbrdrl":
                _edge.Begin(e => OwnRow().Start = e);
                return true;
            case "trbrdrb":
                _edge.Begin(e => OwnRow().Bottom = e);
                return true;
            case "trbrdrr":
                _edge.Begin(e => OwnRow().Right = e);
                return true;
            case "trbrdrh":
                _edge.Begin(e => OwnRow().Across = e);
                return true;
            case "trbrdrv":
                _edge.Begin(e => OwnRow().Down = e);
                return true;
        }

        return word.StartsWith("cl", StringComparison.Ordinal) ? RtfLooks.Cell(story.Cell, word, number) : (word.StartsWith('t') || word is "rtlrow" or "ltrrow") && RtfLooks.Row(OwnRow(), word, number, on);
    }

    private bool PageWord(string word, int number, bool on)
    {
        if (_story.Outer is not null)
        {
            return false;
        }

        switch (word)
        {
            case "colno":
                _columnNumber = Math.Clamp(number, 1, 45) - 1;
                return true;
            case "colw":
                _section.Even = false;
                _section.Each[_columnNumber] = (Math.Clamp(number, 0, 31680), _section.Each.GetValueOrDefault(_columnNumber).Gap);
                return true;
            case "colsr":
                _section.Each[_columnNumber] = (_section.Each.GetValueOrDefault(_columnNumber).Width, Math.Clamp(number, 0, 31680));
                return true;
        }

        var side = word switch
        {
            "pgbrdrt" => 0,
            "pgbrdrr" => 1,
            "pgbrdrb" => 2,
            "pgbrdrl" => 3,
            _ => -1,
        };
        if (side >= 0)
        {
            var section = _section;
            _edge.Begin(e => section.Border[side] = e);
            return true;
        }

        // Words for the whole file come first and hold for every section.
        if (word is "paperw" or "paperh" or "margl" or "margr" or "margt" or "margb" or "gutter" or "pgnstart" or "ftnrstcont" or "ftnrestart" || word.StartsWith("ftnn", StringComparison.Ordinal) || word.StartsWith("aftnn", StringComparison.Ordinal))
        {
            RtfLooks.Section(_paper, word, number, on);
        }

        return RtfLooks.Section(_section, word, number, on);
    }

    /// <param name="isLast">There may be nothing left to end.</param>
    /// <param name="depth">At least so many tables around it.</param>
    private void EndParagraph(bool isLast = false, int depth = 0)
    {
        var story = _story;
        var pieces = story.Text.Take();
        if (isLast && pieces.Count == 0 && story.MarkText.IsEmpty)
        {
            return;
        }

        var state = OwnParagraph();
        var kept = (state.Depth, state.Frame);
        state.Depth = Math.Max(depth, Math.Max(state.Depth, state.InTable ? 1 : 0));
        if (state.Depth > 0)
        {
            // Frames around tables belong to the table.
            state.Frame = null;
        }

        var letters = _group.Letters;
        _group.OwnsLetters = false;
        if (pieces.Count == 0 && depth == 0 && (letters.Hidden || letters.Deleted))
        {
            (state.Depth, state.Frame) = kept;
            return;
        }

        var (side, start, first) = (state.Side, state.Start, state.First);
        ListMark? list = null;
        if (state.List > 0 && _tables.List(state.List) is { } used)
        {
            if (!_group.HasIndent)
            {
                used.Levels[Math.Min(state.Level, used.Levels.Length - 1)].Indents(state);
            }

            list = OldParagraphs.Mark(_counter, used.Counts, used.Levels, state.Level, letters, state.Shade);
            story.MarkText.Take();
        }
        else
        {
            list = WrittenMark(letters, state.Shade);
        }

        if ((state.Side == Side.Left && !state.RightToLeft) || (state.Side == Side.Right && state.RightToLeft))
        {
            state.Side = Side.Start;
        }

        story.Text.Behind = state.Shade;
        var anchored = story.Blocks.TakeAnchored(state.Frame is { Placed: true } or { DropLines: > 0 } && state.Depth == 0 ? state.Frame : null);
        var named = _tables.Styles.GetValueOrDefault(state.Style);
        var paragraph = OldParagraphs.Make([.. anchored, .. pieces], state, story.Text.Look(letters), Math.Clamp(_tab, 20, 31680) / 20f) with
        {
            Style = named?.Name ?? "Normal",
            Heading = named is { Heading: > 0 } ? named.Heading : state.Outline is >= 0 and < 9 ? state.Outline + 1 : 0,
            List = list,
            Names = [.. story.Names],
        };
        story.Names.Clear();
        story.Blocks.Paragraph(paragraph, state);
        _group.OwnsParagraph = false;
        if (kept != (state.Depth, state.Frame) || (side, start, first) != (state.Side, state.Start, state.First))
        {
            var next = OwnParagraph();
            (next.Depth, next.Frame) = (kept.Depth, kept.Frame is null ? null : kept.Frame with { });
            (next.Side, next.Start, next.First) = (side, start, first);
        }
    }

    /// <summary>The number as the program that made the file wrote it, for lists that are not described anywhere.</summary>
    private ListMark? WrittenMark(LetterState letters, SKColor? behind)
    {
        var story = _story;
        var pieces = story.MarkText.Take();
        if (pieces.Count > 0)
        {
            var text = string.Concat(pieces.OfType<TextPiece>().Select(p => p.Text));
            var bare = text.Trim();
            if (bare.Length > 0)
            {
                var digits = string.Concat(bare.SkipWhile(c => !char.IsAsciiDigit(c)).TakeWhile(char.IsAsciiDigit));
                var ordered = story.OldList is { } old ? old.Format is not (23 or 255) : bare.Any(char.IsLetterOrDigit);
                var look = pieces.OfType<TextPiece>().First().Look;
                if (bare == "•" && look.Font == "Times New Roman")
                {
                    // It comes from a sign font, where it is as large as Calibri's.
                    look = look with { Font = "Calibri" };
                }

                return new ListMark(bare, look, 1, Math.Clamp(_group.Paragraph.Level, 0, 8), ordered, int.TryParse(digits, out var number) ? number : 0, Follow: story.MarkHasTab ? ListFollow.Tab : ListFollow.Space);
            }

            return null;
        }

        if (story.OldList is not { } list || list.Format == 255)
        {
            return null;
        }

        var length = story.OldBefore.Length + story.OldAfter.Length + (list.Format == 23 ? 0 : 1);
        list.Text = (char)Math.Min(length, 0xFFFF) + story.OldBefore + (list.Format == 23 ? "" : "\0") + story.OldAfter;
        return OldParagraphs.Mark(_counter, int.MaxValue, [list.Build(_tables)], 0, letters, behind);
    }

    private void EndCell(int least)
    {
        var depth = Math.Max(least, _group.Paragraph.Depth);
        depth = least == 1 ? 1 : depth;
        if (least == 1 && _group.Paragraph.Depth > 1)
        {
            // The end of an outer cell after a table inside it.
            OwnParagraph().Depth = 1;
        }

        EndParagraph(depth: depth);
        _story.Blocks.EndCell(depth);
    }

    private void EndRow(int least)
    {
        var depth = least == 1 ? 1 : Math.Max(least, _group.Paragraph.Depth);
        EndParagraph(isLast: true, depth);
        _story.RowIsUsed = true;
        _story.Blocks.EndRow(depth, _story.Row);
    }

    private void EndSection(bool isLast)
    {
        EndParagraph(isLast: true);
        var blocks = _story.Blocks.Finish();
        if (isLast && blocks.Count == 0 && _sections.Count > 0)
        {
            return;
        }

        var section = _section;
        IReadOnlyList<FlowBlock> none = [];
        _sections.Add(section.Build(blocks) with
        {
            Start = _sections.Count == 0 ? SectionStart.NewPage : section.Start,
            EvenHeader = _headers[0] ?? none,
            Header = _headers[1] ?? none,
            EvenFooter = _headers[2] ?? none,
            Footer = _headers[3] ?? none,
            FirstHeader = _headers[4] ?? none,
            FirstFooter = _headers[5] ?? none,
        });
        if (section.NotesRestart)
        {
            _note = 0;
        }

        _section = section.Copy();
    }

    /// <summary>What holds inside a pair of braces. What changes in there is forgotten at the end.</summary>
    private sealed class Group
    {
        public Place Place { get; set; }

        /// <summary>See <see cref="Place.Twice"/>.</summary>
        public Place Real { get; set; }

        public LetterState Letters { get; set; } = new();

        /// <summary>Otherwise someone else uses it too, so it has to be copied before it changes.</summary>
        public bool OwnsLetters { get; set; }

        public ParagraphState Paragraph { get; set; } = new();

        public bool OwnsParagraph { get; set; }

        public RtfShade LetterShade { get; set; }

        public RtfShade ParagraphShade { get; set; }

        public bool HasIndent { get; set; }

        public TabKind TabKind { get; set; }

        public char? TabLeader { get; set; }

        /// <summary>The font that says how bytes become letters.</summary>
        public int? Font { get; set; }

        /// <summary>0 when nothing was said, 1 for letters from left to right, 2 for right to left.</summary>
        public int Way { get; set; }

        /// <summary>1 for Latin letters, 2 for other European ones, 3 for East Asian ones.</summary>
        public int Script { get; set; }

        /// <summary>How many letters stand after each Unicode one for programs that don't know it.</summary>
        public int After { get; set; } = 1;

        /// <summary>The group began with \*: whoever doesn't know the next word leaves it out.</summary>
        public bool IsStar { get; set; }

        public StringBuilder? Words { get; set; }

        /// <summary>The value of a setting, which can be a picture.</summary>
        public bool IsValue { get; set; }

        /// <summary>Gets the group itself; the one around it is already back.</summary>
        public Action<Group>? End { get; set; }

        public Group Inner()
        {
            var inner = (Group)MemberwiseClone();
            (inner.OwnsLetters, inner.OwnsParagraph, inner.End, inner.IsStar) = (false, false, null, false);
            return inner;
        }
    }

    private sealed class Field
    {
        public StringBuilder Code { get; } = new();

        public StringBuilder? OuterCode { get; init; }

        public string? Link { get; set; }

        /// <summary>What it shows is worked out anew.</summary>
        public Func<Look, Piece>? Number { get; set; }

        public bool Shown { get; set; }

        public bool Done { get; set; }

        public bool IsTicked { get; set; }

        public bool HasTick { get; set; }
    }

    private sealed class Story(Story? outer, string? noteMark)
    {
        public Story? Outer { get; } = outer;

        public string? NoteMark { get; set; } = noteMark;

        public bool IsNote { get; set; }

        public bool IsEndNote { get; set; }

        /// <summary>Gives the note its number, once it is known where the note stands.</summary>
        public Action<bool>? CountNote { get; set; }

        /// <summary>The look of the number of a note that comes next.</summary>
        public Look? NoteLook { get; set; }

        public BlockBuilder Blocks { get; } = new();

        public TextMaker Text { get; } = new();

        public TextMaker MarkText { get; } = new();

        public bool MarkHasTab { get; set; }

        public RtfLevel? OldList { get; set; }

        public string OldBefore { get; set; } = "";

        public string OldAfter { get; set; } = "";

        public List<Field> Fields { get; } = [];

        public string? Link => Fields.FindLast(f => f.Link is not null)?.Link;

        public List<string> Names { get; } = [];

        public RowState Row { get; set; } = new() { Gap = 0 };

        public bool RowIsUsed { get; set; }

        public CellState Cell { get; set; } = new();

        public RtfShade CellShade { get; set; }

        public void Count(bool isEnd)
        {
            var count = CountNote;
            CountNote = null;
            count?.Invoke(isEnd);
        }
    }
}
