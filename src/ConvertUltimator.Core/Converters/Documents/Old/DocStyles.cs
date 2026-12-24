using System.Text;
using ConvertUltimator.Core.Converters.Documents.Layout;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Old;

/// <summary>Styles, fonts and lists of a Word file, and what each change to formatting means.</summary>
internal sealed class DocStyles
{
    private const int MostBased = 32;
    private const int NoStyle = 0xFFF;

    private readonly DocFile _file;
    private readonly List<Style> _styles = [];
    private readonly List<(string Name, int Charset)> _fonts;
    private readonly List<(int Id, bool Simple, ListLevel[] Levels)> _lists = [];
    private readonly List<(int Id, Dictionary<int, (int? Start, ListLevel? Level)> Own)> _uses = [];
    private readonly Dictionary<int, (LetterState Letters, ParagraphState Paragraph)> _ready = [];
    private readonly string? _font;
    private readonly string? _farFont;
    private readonly string? _otherFont;

    public DocStyles(DocFile file)
    {
        _file = file;
        _fonts = DocFonts.Read(file.Part(DocPart.Fonts), file.IsOld);
        var sheet = file.Part(DocPart.Styles);
        var head = sheet.Part(2, sheet.U16(0));
        if (head.Length >= 18)
        {
            (_font, _farFont, _otherFont) = (Font(head.U16(12)), Font(head.U16(14)), Font(head.U16(16)));
        }
        else if (head.Length >= 14)
        {
            _font = Font(head.U16(12));
        }

        ReadStyles(sheet, 2 + head.Length, head.U16(0), Math.Clamp((int)head.U16(2), 8, 64));
        if (!file.IsOld)
        {
            ReadLists(file.Part(DocPart.Lists));
            ReadUses(file.Part(DocPart.ListUses));
        }
    }

    private enum Kind
    {
        None,
        Paragraph,
        Letters,
        Table,
        List,
    }

    public ListCounter Counter { get; } = new();

    public string? Font(int number) => number >= 0 && number < _fonts.Count && _fonts[number].Name.Length > 0 ? _fonts[number].Name : null;

    public string? Name(int style) => style >= 0 && style < _styles.Count && _styles[style].Name.Length > 0 ? _styles[style].Name : null;

    /// <summary>1 to 9 for the styles that Word calls Heading 1 to 9 in every language.</summary>
    public int Heading(int style)
    {
        for (var i = 0; i < MostBased && style >= 0 && style < _styles.Count; i++)
        {
            if (_styles[style].BuiltIn is >= 1 and <= 9)
            {
                return _styles[style].BuiltIn;
            }

            style = _styles[style].Base;
        }

        return 0;
    }

    /// <summary>What a paragraph of this style looks like before it changes anything itself.</summary>
    public (LetterState Letters, ParagraphState Paragraph) Start(int style)
    {
        if (!_ready.TryGetValue(style, out var found))
        {
            var letters = new LetterState { Font = _font, FarFont = _farFont, BiFont = _otherFont };
            var paragraph = new ParagraphState { Style = style };
            foreach (var part in Chain(style, Kind.Paragraph))
            {
                Apply(paragraph, part.Paragraph);
                Apply(letters, part.Letters, letters.Copy(), letters.Copy());
            }

            paragraph.Style = style;
            _ready[style] = found = (letters, paragraph);
        }

        return (found.Letters.Copy(), found.Paragraph.Copy());
    }

    /// <summary>The style of the letters goes first, because the other changes are measured against it.</summary>
    public LetterState Letters(LetterState start, ReadOnlySpan<byte> own, ReadOnlySpan<byte> piece)
    {
        var state = start.Copy();
        var under = start;
        foreach (var bytes in new Parts(own, piece))
        {
            var changes = new DocChanges(bytes);
            while (changes.Next())
            {
                if (changes.Code == 0x4A30)
                {
                    foreach (var part in Chain(changes.Number & 0xFFFF, Kind.Letters))
                    {
                        Apply(state, part.Letters, state.Copy(), state.Copy());
                    }

                    state.Style = changes.Number & 0xFFFF;
                    under = state.Copy();
                }
            }
        }

        Apply(state, own, under, start);
        Apply(state, piece, under, start);
        return state;
    }

    public ParagraphState Paragraph(ReadOnlySpan<byte> own, ReadOnlySpan<byte> piece, out LetterState letters)
    {
        var style = own.Length >= 2 ? own.U16(0) : 0;
        var changes = own.Length >= 2 ? own[2..] : default;

        // A piece may change the style too.
        var others = new DocChanges(piece);
        while (others.Next())
        {
            if (others.Code == 0x4600)
            {
                style = (ushort)others.Number;
            }
        }

        (letters, var state) = Start(style);
        Apply(state, changes);
        Apply(state, piece);
        state.Style = style;
        return state;
    }

    public RowState Row(ReadOnlySpan<byte> own, ReadOnlySpan<byte> piece)
    {
        var row = new RowState();
        foreach (var bytes in new Parts(own.Length >= 2 ? own[2..] : default, piece))
        {
            DocRows.Apply(row, bytes, this);
        }

        return row;
    }

    public IEnumerable<byte[]> TableStyle(int style) => Chain(style, Kind.Table).Select(s => s.Table);

    /// <summary>The level of a list that a paragraph is in, and a number for everything that is counted together.</summary>
    public (int Counts, ListLevel[] Levels)? List(int use)
    {
        if (use < 1 || use > _uses.Count)
        {
            return null;
        }

        var (id, own) = _uses[use - 1];
        var found = _lists.FindIndex(l => l.Id == id);
        if (found < 0)
        {
            return null;
        }

        var levels = _lists[found].Levels;
        if (own.Count == 0)
        {
            return (found, levels);
        }

        levels = [.. levels];
        foreach (var (level, (start, other)) in own)
        {
            if (level < levels.Length)
            {
                levels[level] = other ?? levels[level] with { Start = start ?? levels[level].Start };
            }
        }

        // A list that starts anew counts by itself.
        return (own.Values.Any(o => o.Start is not null || o.Level is not null) ? _lists.Count + use : found, levels);
    }

    public ReadOnlySpan<byte> Far(int at)
    {
        ReadOnlySpan<byte> data = _file.Data;
        return data.Part(at + 2L, data.U16(at));
    }

    public void Apply(ParagraphState state, ReadOnlySpan<byte> bytes) => Apply(state, bytes, 0);

    private void Apply(ParagraphState state, ReadOnlySpan<byte> bytes, int depth)
    {
        // The indents of the list come first; what the paragraph says itself goes over them.
        var (list, level, found) = (state.List, state.Level, false);
        var look = new DocChanges(bytes);
        while (look.Next())
        {
            if (look.Code == 0x460B)
            {
                (list, found) = (look.Number, true);
            }
            else if (look.Code == 0x260A)
            {
                (level, found) = (look.Number, true);
            }
        }

        if (found && List(list) is { } used && level < used.Levels.Length && level >= 0)
        {
            used.Levels[level].Indents(state);
        }

        var changes = new DocChanges(bytes);
        var far = 0;
        while (changes.Next())
        {
            // Changes that are kept elsewhere come once, and never lead to others. A damaged file could go round and round.
            if (changes.Code is not (0x6645 or 0x6646 or 0x646B) || (depth == 0 && far++ < 4))
            {
                One(state, changes, depth);
            }
        }
    }

    private void One(ParagraphState state, DocChanges change, int depth)
    {
        var value = change.Value;
        switch (change.Code)
        {
            case 0x2403:
                // On the paper, so it turns round in right to left text.
                state.Side = change.Number switch
                {
                    1 => Side.Center,
                    2 => Side.Right,
                    3 or 4 or 5 or 7 or 8 or 9 => Side.Justify,
                    _ => Side.Left,
                };
                break;
            case 0x2461:
                state.Side = change.Number switch
                {
                    1 => Side.Center,
                    2 => state.RightToLeft ? Side.Left : Side.Right,
                    3 or 4 or 5 or 7 or 8 or 9 => Side.Justify,
                    _ => Side.Start,
                };
                break;
            case 0x2405:
                state.KeepTogether = change.On;
                break;
            case 0x2406:
                state.KeepWithNext = change.On;
                break;
            case 0x2407:
                state.NewPage = change.On;
                break;
            case 0x260A:
                state.Level = Math.Clamp(change.Number, 0, 8);
                break;
            case 0x460B:
                state.List = change.Number;
                break;
            case 0xC60D or 0xC615:
                Tabs(state, value, change.Code == 0xC615);
                break;
            case 0x840E or 0x845D:
                (state.Start, state.End) = change.Code == 0x840E && state.RightToLeft ? (change.Number, state.End) : (state.Start, change.Number);
                break;
            case 0x840F or 0x845E:
                (state.Start, state.End) = change.Code == 0x840F && state.RightToLeft ? (state.Start, change.Number) : (change.Number, state.End);
                break;
            case 0x4610 or 0x465F:
                state.Start = Math.Max(0, state.Start + change.Number);
                break;
            case 0x8411 or 0x8460:
                state.First = change.Number;
                break;
            case 0x6412:
                (state.Line, state.Multiple) = (value.I16(0), value.I16(2) != 0);
                break;
            case 0xA413:
                state.Before = value.U16(0);
                break;
            case 0xA414:
                state.After = value.U16(0);
                break;
            case 0x245B:
                state.AutoBefore = change.On;
                break;
            case 0x245C:
                state.AutoAfter = change.On;
                break;
            case 0x2416:
                state.InTable = change.On;
                state.Depth = change.On ? Math.Max(1, state.Depth) : 0;
                break;
            case 0x2417:
                state.RowEnd = change.On;
                break;
            case 0x6649:
                state.Depth = Math.Clamp(change.Number, 0, 63);
                break;
            case 0x664A:
                state.Depth = Math.Clamp(state.Depth + Math.Clamp(change.Number, -63, 63), 0, 63);
                break;
            case 0x244B:
                state.InnerCell = change.On;
                break;
            case 0x244C:
                state.InnerRowEnd = change.On;
                break;
            case 0x6424:
                state.Top = DocValues.ShortBorder(value) ?? state.Top;
                break;
            case 0x6425:
                state.Left = DocValues.ShortBorder(value) ?? state.Left;
                break;
            case 0x6426:
                state.Bottom = DocValues.ShortBorder(value) ?? state.Bottom;
                break;
            case 0x6427:
                state.Right = DocValues.ShortBorder(value) ?? state.Right;
                break;
            case 0xC64E:
                state.Top = DocValues.LongBorder(value) ?? state.Top;
                break;
            case 0xC64F:
                state.Left = DocValues.LongBorder(value) ?? state.Left;
                break;
            case 0xC650:
                state.Bottom = DocValues.LongBorder(value) ?? state.Bottom;
                break;
            case 0xC651:
                state.Right = DocValues.LongBorder(value) ?? state.Right;
                break;
            case 0x442D:
                state.Shade = DocValues.ShortShade(value.U16(0));
                break;
            case 0xC64D:
                state.Shade = DocValues.LongShade(value);
                break;
            case 0x2431:
                state.NoLonelyLines = change.On;
                break;
            case 0x2640:
                state.Outline = change.Number;
                break;
            case 0x2441:
                state.RightToLeft = change.On;
                break;
            case 0x246D:
                state.Snug = change.On;
                break;
            case 0x261B:
                Place(state.InFrame(), value.U8(0));
                break;
            case 0x8418:
                state.InFrame().X = Special(change.Number);
                break;
            case 0x8419:
                state.InFrame().Y = Special(change.Number);
                break;
            case 0x841A:
                state.InFrame().Width = value.U16(0);
                break;
            case 0x442B:
                // The top bit says "at least".
                state.InFrame().Height = (value.U16(0) & 0x8000) != 0 ? value.U16(0) & 0x7FFF : -value.U16(0);
                break;
            case 0x842E:
                state.InFrame().AwayY = Math.Max(0, change.Number);
                break;
            case 0x842F:
                state.InFrame().AwayX = Math.Max(0, change.Number);
                break;
            case 0x2423:
                state.InFrame().NoWrap = change.Number is 1 or 3;
                break;
            case 0x442C:
                state.InFrame().DropLines = (value.U8(0) & 7) is 1 or 2 ? value.U8(0) >> 3 : 0;
                break;
            case 0x6645 or 0x6646 or 0x646B when depth < 4 && value.U32(0) != 0:
                Apply(state, Far(value.I32(0)), depth + 1);
                break;
        }
    }

    public static void Place(FrameState frame, byte place)
    {
        frame.Placed = true;
        frame.DownFrom = ((place >> 4) & 3) switch
        {
            0 => Reference.Margin,
            1 => Reference.Page,
            _ => Reference.Paragraph,
        };
        frame.AcrossFrom = (place >> 6) switch
        {
            1 => Reference.Margin,
            2 => Reference.Page,
            _ => Reference.Column,
        };
    }

    /// <summary>Places are stored one too high, except for the values with a meaning of their own.</summary>
    public static int Special(int place) => place is 0 or -4 or -8 or -12 or -16 or -20 ? place : place - 1;

    private static void Tabs(ParagraphState state, ReadOnlySpan<byte> value, bool isClose)
    {
        int gone = value.U8(0);
        for (var i = 0; i < gone; i++)
        {
            var at = value.I16(1 + (i * 2));
            var near = isClose ? Math.Max(0, (int)value.I16(1 + (gone * 2) + (i * 2))) : 0;
            foreach (var place in state.Tabs.Keys.Where(k => Math.Abs(k - at) <= near).ToArray())
            {
                state.Tabs.Remove(place);
            }
        }

        var from = 1 + (gone * (isClose ? 4 : 2));
        int count = value.U8(from);
        for (var i = 0; i < count && from + 1 + (count * 2) + i < value.Length; i++)
        {
            var at = value.I16(from + 1 + (i * 2));
            var how = value[from + 1 + (count * 2) + i];
            if ((how & 7) == 4)
            {
                // A line across the text instead of a stop.
                continue;
            }

            state.Tabs[at] = new TabStop(
                at / 20f,
                (how & 7) switch
                {
                    1 => TabKind.Center,
                    2 => TabKind.Right,
                    3 => TabKind.Decimal,
                    _ => TabKind.Left,
                },
                ((how >> 3) & 7) switch
                {
                    1 => '.',
                    2 => '-',
                    3 or 4 => '_',
                    5 => '\u00B7',
                    _ => null,
                });
        }
    }

    /// <param name="style">What "as in the style" means for on and off.</param>
    /// <param name="paragraph">What is left when a change says that all formatting goes.</param>
    public void Apply(LetterState state, ReadOnlySpan<byte> bytes, LetterState style, LetterState paragraph)
    {
        var changes = new DocChanges(bytes);
        while (changes.Next())
        {
            var value = changes.Value;
            var number = changes.Number;
            bool Is(bool inStyle) => number switch
            {
                0x80 => inStyle,
                0x81 => !inStyle,
                _ => number != 0,
            };
            switch (changes.Code)
            {
                case 0x0800:
                    state.Deleted = Is(style.Deleted);
                    break;
                case 0x0835:
                    state.Bold = Is(style.Bold);
                    break;
                case 0x0836:
                    state.Italic = Is(style.Italic);
                    break;
                case 0x085C:
                    state.BiBold = Is(style.BiBold);
                    break;
                case 0x085D:
                    state.BiItalic = Is(style.BiItalic);
                    break;
                case 0x0837:
                    state.Strike = Is(style.Strike);
                    break;
                case 0x2A53:
                    state.Strike = changes.On || (state.Strike && !changes.On && style.Strike);
                    break;
                case 0x083A:
                    state.SmallCaps = Is(style.SmallCaps);
                    break;
                case 0x083B:
                    state.Caps = Is(style.Caps);
                    break;
                case 0x083C:
                    state.Hidden = Is(style.Hidden);
                    break;
                case 0x085A or 0x0882:
                    state.RightToLeft = changes.On || (changes.Code == 0x0882 && state.RightToLeft);
                    break;
                case 0x0855:
                    state.Special = changes.On;
                    break;
                case 0x0806:
                    state.IsData = changes.On;
                    break;
                case 0x0856 or 0x080A:
                    state.IsObject = changes.On;
                    break;
                case 0x6A03 or 0x680E:
                    state.PictureAt = number;
                    state.Special = true;
                    break;
                case 0x6A09 when Font(value.U16(0)) is { } font:
                    state.Symbol = (font, (char)value.U16(2));
                    state.Special = true;
                    break;
                case 0x2A0C:
                    state.Highlight = DocValues.Color(number);
                    break;
                case 0x2A33:
                    var (special, picture, data, symbol, deleted) = (state.Special, state.PictureAt, state.IsData, state.Symbol, state.Deleted);
                    Copy(paragraph, state);
                    (state.Special, state.PictureAt, state.IsData, state.Symbol, state.Deleted) = (special, picture, data, symbol, deleted);
                    break;
                case 0x2A3E:
                    state.Underline = number is not (0 or 5);
                    break;
                case 0x8840:
                    state.Spacing = number;
                    break;
                case 0x2A42:
                    state.Color = DocValues.Color(number);
                    break;
                case 0x6870:
                    state.Color = DocValues.Color(value);
                    break;
                case 0x4A43:
                    state.Size = number;
                    break;
                case 0x4A61:
                    state.BiSize = number;
                    break;
                case 0x4845:
                    state.Rise = number;
                    break;
                case 0x2A48:
                    state.Script = number switch
                    {
                        1 => Script.Super,
                        2 => Script.Sub,
                        _ => Script.None,
                    };
                    break;
                case 0x4A4F:
                    state.Font = Font(number) ?? state.Font;
                    if (_file.IsOld)
                    {
                        (state.FarFont, state.BiFont) = (state.Font, state.Font);
                    }

                    break;
                case 0x4A50:
                    state.FarFont = Font(number) ?? state.FarFont;
                    break;
                case 0x4A51:
                    // The third font is for other letters of the usual kind, such as accents, and hardly ever differs.
                    state.Font ??= Font(number);
                    break;
                case 0x4A5E:
                    state.BiFont = Font(number) ?? state.BiFont;
                    break;
                case 0x4852:
                    state.Stretch = value.U16(0);
                    break;
                case 0x4866:
                    state.Shade = DocValues.ShortShade(value.U16(0));
                    break;
                case 0xCA71:
                    state.Shade = DocValues.LongShade(value);
                    break;
            }
        }
    }

    private static void Copy(LetterState from, LetterState to)
    {
        (to.Font, to.FarFont, to.BiFont, to.Size, to.BiSize) = (from.Font, from.FarFont, from.BiFont, from.Size, from.BiSize);
        (to.Bold, to.Italic, to.BiBold, to.BiItalic, to.Underline, to.Strike) = (from.Bold, from.Italic, from.BiBold, from.BiItalic, from.Underline, from.Strike);
        (to.Caps, to.SmallCaps, to.Hidden, to.RightToLeft) = (from.Caps, from.SmallCaps, from.Hidden, from.RightToLeft);
        (to.Color, to.Highlight, to.Shade, to.Script, to.Rise, to.Spacing, to.Stretch) = (from.Color, from.Highlight, from.Shade, from.Script, from.Rise, from.Spacing, from.Stretch);
    }

    private List<Style> Chain(int style, Kind kind)
    {
        var chain = new List<Style>();
        for (var i = 0; i < MostBased && style >= 0 && style < _styles.Count; i++)
        {
            var one = _styles[style];
            if (one.Kind == kind)
            {
                chain.Add(one);
            }

            style = one.Base;
        }

        chain.Reverse();
        return chain;
    }

    private void ReadStyles(ReadOnlySpan<byte> sheet, int at, int count, int fixedPart)
    {
        for (var i = 0; i < count && at + 2 <= sheet.Length; i++)
        {
            int length = sheet.U16(at);
            var bytes = sheet.Part(at + 2, length);
            at += 2 + length + (length & 1);
            if (bytes.Length < fixedPart)
            {
                _styles.Add(new Style("", Kind.None, NoStyle, 0, [], [], []));
                continue;
            }

            var kind = (Kind)(bytes.U16(2) & 15);
            var parts = bytes.U16(4) & 15;
            string name;
            int next;
            if (_file.IsOld)
            {
                int letters = bytes.U8(fixedPart);
                name = Encoding.Latin1.GetString(bytes.Part(fixedPart + 1, letters));
                next = fixedPart + 2 + letters;
            }
            else
            {
                int letters = bytes.U16(fixedPart);
                name = Encoding.Unicode.GetString(bytes.Part(fixedPart + 2, letters * 2L));
                next = fixedPart + 4 + (letters * 2);
            }

            byte[] table = [], paragraph = [], text = [];
            for (var p = 0; p < parts; p++)
            {
                next += next & 1;
                int size = bytes.U16(next);
                var part = bytes.Part(next + 2, size);
                next += 2 + size;
                var what = kind switch
                {
                    Kind.Paragraph => p,
                    Kind.Letters => 1 + p,
                    Kind.Table => p - 1,
                    Kind.List => p == 0 ? 0 : 9,
                    _ => 9,
                };
                if (what == -1)
                {
                    table = part.ToArray();
                }
                else if (what == 0 && part.Length > 2)
                {
                    paragraph = _file.IsOld ? OldChanges.Translate(part[2..]) : part[2..].ToArray();
                }
                else if (what == 1)
                {
                    text = _file.IsOld ? OldChanges.Translate(part) : part.ToArray();
                }
            }

            // Names may list other names after a comma.
            _styles.Add(new Style(name.Split(',')[0].Trim('\0', ' '), kind, bytes.U16(2) >> 4, bytes.U16(0) & 0xFFF, table, paragraph, text));
        }
    }

    private void ReadLists(ReadOnlySpan<byte> bytes)
    {
        // The levels follow after the list of lists, outside of what its length says.
        var all = After(DocPart.Lists);
        int count = bytes.U16(0);
        var at = 2 + (count * 28);
        for (var i = 0; i < count && 2 + ((i + 1) * 28) <= all.Length; i++)
        {
            var head = all.Slice(2 + (i * 28), 28);
            var simple = (head[26] & 1) != 0;
            var levels = new ListLevel[simple ? 1 : 9];
            for (var l = 0; l < levels.Length; l++)
            {
                levels[l] = Level(all, ref at);
            }

            _lists.Add((head.I32(0), simple, levels));
        }
    }

    private void ReadUses(ReadOnlySpan<byte> bytes)
    {
        var all = After(DocPart.ListUses);
        var count = Math.Clamp(bytes.I32(0), 0, bytes.Length / 16);
        var at = 4 + (count * 16);
        for (var i = 0; i < count; i++)
        {
            var use = all.Part(4 + (i * 16), 16);
            var own = new Dictionary<int, (int? Start, ListLevel? Level)>();
            at += 4;
            for (var l = 0; l < use.U8(12) && at + 8 <= all.Length; l++)
            {
                var how = all.U32(at + 4);
                var start = (how & 0x10) != 0 ? all.I32(at) : (int?)null;
                at += 8;
                var level = (how & 0x20) != 0 ? Level(all, ref at) : null;
                own[(int)(how & 15)] = (level is null ? start : null, level);
            }

            _uses.Add((use.I32(0), own));
        }
    }

    private ReadOnlySpan<byte> After(DocPart part)
    {
        var bytes = _file.Part(part);
        return bytes.IsEmpty ? default : _file.PartAndRest(part);
    }

    private ListLevel Level(ReadOnlySpan<byte> bytes, ref int at)
    {
        var head = bytes.Part(at, 28);
        if (head.Length < 28)
        {
            at = bytes.Length;
            return new ListLevel { Format = 255 };
        }

        var paragraph = bytes.Part(at + 28, head[25]).ToArray();
        var letters = bytes.Part(at + 28 + head[25], head[24]).ToArray();
        at += 28 + head[24] + head[25];
        int length = bytes.U16(at);
        var text = Encoding.Unicode.GetString(bytes.Part(at + 2, length * 2L));
        at += 2 + (length * 2);
        return new ListLevel
        {
            Start = Math.Clamp(head.I32(0), 0, 0x7FFF),
            Format = head[4],
            Text = text,
            Side = (head[5] & 3) switch
            {
                1 => Side.Center,
                2 => Side.Right,
                _ => Side.Left,
            },
            Plain = (head[5] & 4) != 0,
            GoesOn = (head[5] & 8) != 0,
            Follow = head[15] switch
            {
                1 => ListFollow.Space,
                2 => ListFollow.Nothing,
                _ => ListFollow.Tab,
            },
            Letters = state => Apply(state, letters, state.Copy(), state.Copy()),
            Indents = state =>
            {
                var changes = new DocChanges(paragraph);
                while (changes.Next())
                {
                    One(state, changes, 4);
                }
            },
        };
    }

    private sealed record Style(string Name, Kind Kind, int Base, int BuiltIn, byte[] Table, byte[] Paragraph, byte[] Letters);

    /// <summary>Two lists of changes, one after the other.</summary>
    private ref struct Parts(ReadOnlySpan<byte> first, ReadOnlySpan<byte> second)
    {
        private readonly ReadOnlySpan<byte> _first = first;
        private readonly ReadOnlySpan<byte> _second = second;
        private int _at = -1;

        public readonly ReadOnlySpan<byte> Current => _at == 0 ? _first : _second;

        public readonly Parts GetEnumerator() => this;

        public bool MoveNext() => ++_at < 2;
    }
}
