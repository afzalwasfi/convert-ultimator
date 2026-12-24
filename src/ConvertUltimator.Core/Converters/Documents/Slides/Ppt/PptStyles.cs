using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Old.Art;

namespace ConvertUltimator.Core.Converters.Documents.Slides.Ppt;

/// <summary>What a file says about a paragraph. Null for what comes from its master.</summary>
internal sealed record ParagraphStyle
{
    public bool? Bullet { get; init; }

    public bool? OwnFont { get; init; }

    public bool? OwnColor { get; init; }

    public bool? OwnSize { get; init; }

    public int? Sign { get; init; }

    public int? SignFont { get; init; }

    public int? SignSize { get; init; }

    public uint? SignColor { get; init; }

    public int? Align { get; init; }

    public int? Line { get; init; }

    public int? Before { get; init; }

    public int? After { get; init; }

    public int? Left { get; init; }

    public int? First { get; init; }

    public int? Tab { get; init; }

    public IReadOnlyList<TabStop>? Tabs { get; init; }

    public bool? RightToLeft { get; init; }

    public bool? Numbered { get; init; }

    public int? NumberKind { get; init; }

    public int? NumberFrom { get; init; }

    public ParagraphStyle Over(ParagraphStyle? under) => under is null ? this : new()
    {
        Bullet = Bullet ?? under.Bullet,
        OwnFont = OwnFont ?? under.OwnFont,
        OwnColor = OwnColor ?? under.OwnColor,
        OwnSize = OwnSize ?? under.OwnSize,
        Sign = Sign ?? under.Sign,
        SignFont = SignFont ?? under.SignFont,
        SignSize = SignSize ?? under.SignSize,
        SignColor = SignColor ?? under.SignColor,
        Align = Align ?? under.Align,
        Line = Line ?? under.Line,
        Before = Before ?? under.Before,
        After = After ?? under.After,
        Left = Left ?? under.Left,
        First = First ?? under.First,
        Tab = Tab ?? under.Tab,
        Tabs = Tabs ?? under.Tabs,
        RightToLeft = RightToLeft ?? under.RightToLeft,
        Numbered = Numbered ?? under.Numbered,
        NumberKind = NumberKind ?? under.NumberKind,
        NumberFrom = NumberFrom ?? under.NumberFrom,
    };

    public static ParagraphStyle Read(ByteView view, ref int at)
    {
        var mask = view.U32(at);
        at += 4;
        int U(ref int place, ByteView from)
        {
            place += 2;
            return from.U16(place - 2);
        }

        int I(ref int place, ByteView from)
        {
            place += 2;
            return from.I16(place - 2);
        }

        bool Has(int bit) => (mask >> bit & 1) != 0;
        var flags = (mask & 15) != 0 ? U(ref at, view) : 0;
        bool? Flag(int bit) => Has(bit) ? (flags >> bit & 1) != 0 : null;
        var style = new ParagraphStyle { Bullet = Flag(0), OwnFont = Flag(1), OwnColor = Flag(2), OwnSize = Flag(3) };
        style = Has(7) ? style with { Sign = U(ref at, view) } : style;
        style = Has(4) ? style with { SignFont = U(ref at, view) } : style;
        style = Has(6) ? style with { SignSize = I(ref at, view) } : style;
        if (Has(5))
        {
            style = style with { SignColor = view.U32(at) };
            at += 4;
        }

        style = Has(11) ? style with { Align = U(ref at, view) } : style;
        style = Has(12) ? style with { Line = I(ref at, view) } : style;
        style = Has(13) ? style with { Before = I(ref at, view) } : style;
        style = Has(14) ? style with { After = I(ref at, view) } : style;
        style = Has(8) ? style with { Left = I(ref at, view) } : style;
        style = Has(10) ? style with { First = I(ref at, view) } : style;
        style = Has(15) ? style with { Tab = I(ref at, view) } : style;
        style = Has(20) ? style with { Tabs = ReadTabs(view, ref at) } : style;
        at += Has(16) ? 2 : 0;
        at += (mask & 0xE0000) != 0 ? 2 : 0;
        return Has(21) ? style with { RightToLeft = U(ref at, view) == 1 } : style;
    }

    public static List<TabStop> ReadTabs(ByteView view, ref int at)
    {
        var count = view.U16(at);
        at += 2;
        var tabs = new List<TabStop>();
        for (var i = 0; i < count; i++, at += 4)
        {
            var kind = view.U16(at + 2) switch { 1 => TabKind.Center, 2 => TabKind.Right, 3 => TabKind.Decimal, _ => TabKind.Left };
            if (tabs.Count < 64)
            {
                tabs.Add(new TabStop(view.I16(at) / 8f, kind));
            }
        }

        return tabs;
    }

    /// <summary>What PowerPoint 2000 added: numbers in front of paragraphs, and pictures as bullets.</summary>
    public static ParagraphStyle ReadMore(ByteView view, ref int at)
    {
        var mask = view.U32(at);
        at += 4;
        var style = new ParagraphStyle();
        at += (mask & 0x800000) != 0 ? 2 : 0;
        if ((mask & 0x2000000) != 0)
        {
            style = style with { Numbered = view.I16(at) != 0 };
            at += 2;
        }

        if ((mask & 0x1000000) != 0)
        {
            style = style with { NumberKind = view.U16(at), NumberFrom = view.I16(at + 2) };
            at += 4;
        }

        return style;
    }
}

/// <summary>What a file says about some letters. Null for what comes from the master.</summary>
internal sealed record LetterStyle
{
    /// <summary>Which bits of <see cref="Marks"/> count.</summary>
    public uint Known { get; init; }

    /// <summary>Bold, italic, underlined, shadow and so on, one bit each.</summary>
    public uint Marks { get; init; }

    public int? Font { get; init; }

    public int? EastFont { get; init; }

    public int? SignFont { get; init; }

    public int? Size { get; init; }

    public uint? Color { get; init; }

    public int? Rise { get; init; }

    public bool Is(int bit) => (Marks & Known & (1u << bit)) != 0;

    /// <summary>Which of the extra settings of the text these letters belong to.</summary>
    public int Extra => (Known & 0x3C00) != 0 ? (int)(Marks >> 10 & 15) : 0;

    public LetterStyle Over(LetterStyle? under) => under is null ? this : new()
    {
        Known = Known | under.Known,
        Marks = (Marks & Known) | (under.Marks & under.Known & ~Known),
        Font = Font ?? under.Font,
        EastFont = EastFont ?? under.EastFont,
        SignFont = SignFont ?? under.SignFont,
        Size = Size ?? under.Size,
        Color = Color ?? under.Color,
        Rise = Rise ?? under.Rise,
    };

    public static LetterStyle Read(ByteView view, ref int at)
    {
        var mask = view.U32(at);
        at += 4;
        bool Has(int bit) => (mask >> bit & 1) != 0;
        int U(ref int place, ByteView from)
        {
            place += 2;
            return from.U16(place - 2);
        }

        var style = new LetterStyle { Known = mask & 0xFFFF };
        if (style.Known != 0)
        {
            // Marks that are set count even when the file doesn't say that they do.
            var marks = (uint)U(ref at, view);
            style = style with { Marks = marks, Known = style.Known | (marks & 0x3FF) };
        }

        style = Has(16) ? style with { Font = U(ref at, view) } : style;
        style = Has(21) ? style with { EastFont = U(ref at, view) } : style;
        at += Has(22) ? 2 : 0;
        style = Has(23) ? style with { SignFont = U(ref at, view) } : style;
        style = Has(17) ? style with { Size = U(ref at, view) } : style;
        if (Has(18))
        {
            style = style with { Color = view.U32(at) };
            at += 4;
        }

        if (Has(19))
        {
            style = style with { Rise = view.I16(at) };
            at += 2;
        }

        return style;
    }

    public static void SkipMore(ByteView view, ref int at) => at += 4 + ((view.U32(at) & 0x100000) != 0 ? 4 : 0);
}

/// <summary>The look of each of the five levels of one kind of text.</summary>
internal sealed class LevelStyles
{
    private readonly ParagraphStyle?[] _paragraphs = new ParagraphStyle?[5];
    private readonly LetterStyle?[] _letters = new LetterStyle?[5];

    /// <summary>A level that isn't there looks like the one before it, and what no level says comes from <paramref name="under"/>.</summary>
    public static LevelStyles Read(ByteView view, int kind, LevelStyles? under)
    {
        var styles = new LevelStyles();
        var count = Math.Min(view.U16(0), (ushort)5);
        var at = 2;
        ParagraphStyle? paragraph = null;
        LetterStyle? letters = null;
        try
        {
            for (var i = 0; i < count; i++)
            {
                var level = i;
                if (kind >= 5)
                {
                    level = Math.Clamp((int)view.U16(at), 0, 4);
                    at += 2;
                }

                styles._paragraphs[level] = paragraph = ParagraphStyle.Read(view, ref at).Over(paragraph);
                styles._letters[level] = letters = LetterStyle.Read(view, ref at).Over(letters);
            }
        }
        catch (ArgumentOutOfRangeException)
        {
            // Cut off. The levels so far still count.
        }

        for (var i = 0; i < 5; i++)
        {
            styles._paragraphs[i] = (styles._paragraphs[i] ?? (i > 0 ? styles._paragraphs[i - 1] : null) ?? new ParagraphStyle()).Over(under?.Paragraph(i));
            styles._letters[i] = (styles._letters[i] ?? (i > 0 ? styles._letters[i - 1] : null) ?? new LetterStyle()).Over(under?.Letters(i));
        }

        return styles;
    }

    /// <summary>The numbers of lists that a master adds.</summary>
    public void ReadMore(ByteView view, int kind)
    {
        try
        {
            var count = Math.Min(view.U16(0), (ushort)5);
            var at = 2;
            for (var i = 0; i < count; i++)
            {
                var level = i;
                if (kind >= 5)
                {
                    level = Math.Clamp((int)view.U16(at), 0, 4);
                    at += 2;
                }

                _paragraphs[level] = ParagraphStyle.ReadMore(view, ref at).Over(_paragraphs[level]);
                LetterStyle.SkipMore(view, ref at);
            }
        }
        catch (ArgumentOutOfRangeException)
        {
            // Bullets instead of numbers is the worst that can come of it.
        }
    }

    public ParagraphStyle Paragraph(int level) => _paragraphs[Math.Clamp(level, 0, 4)] ?? new ParagraphStyle();

    public LetterStyle Letters(int level) => _letters[Math.Clamp(level, 0, 4)] ?? new LetterStyle();

    public static LevelStyles Of(ParagraphStyle paragraph, LetterStyle letters)
    {
        var styles = new LevelStyles();
        Array.Fill(styles._paragraphs, paragraph);
        Array.Fill(styles._letters, letters);
        return styles;
    }
}

/// <summary>Indents that count for a whole text box.</summary>
internal sealed class Ruler
{
    private readonly ParagraphStyle[] _levels = new ParagraphStyle[5];

    public ParagraphStyle this[int level] => _levels[Math.Clamp(level, 0, 4)];

    public static Ruler Read(ByteView view)
    {
        var ruler = new Ruler();
        var all = new ParagraphStyle();
        Array.Fill(ruler._levels, all);
        try
        {
            var mask = view.U32(0);
            var at = (mask & 2) != 0 ? 6 : 4;
            if ((mask & 1) != 0)
            {
                all = all with { Tab = view.I16(at) };
                at += 2;
            }

            if ((mask & 4) != 0)
            {
                all = all with { Tabs = ParagraphStyle.ReadTabs(view, ref at) };
            }

            for (var i = 0; i < 5; i++)
            {
                var level = all;
                if ((mask >> (3 + i) & 1) != 0)
                {
                    level = level with { Left = view.I16(at) };
                    at += 2;
                }

                if ((mask >> (8 + i) & 1) != 0)
                {
                    level = level with { First = view.I16(at) };
                    at += 2;
                }

                ruler._levels[i] = level;
            }
        }
        catch (ArgumentOutOfRangeException)
        {
            // Cut off. The levels so far still count.
        }

        return ruler;
    }
}
