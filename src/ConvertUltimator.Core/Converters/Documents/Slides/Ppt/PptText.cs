using System.Globalization;
using System.Text;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Old.Art;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Slides.Ppt;

/// <summary>What the slide and its file know that text needs.</summary>
internal sealed record TextFacts(int Number, Func<int, LevelStyles> Styles, Func<uint, SKColor?> Color, Func<int, string?> Font, string Language)
{
    public string? Date { get; init; }

    public string? Footer { get; init; }

    public string? Header { get; init; }
}

/// <summary>The text of one shape: its letters, and in other records after them which look they have.</summary>
internal sealed class PptText
{
    private const int MostParagraphs = 20_000;

    /// <summary>PowerPoint gives a line this much room for each point of its letters, whatever the font.</summary>
    private const float LetterHeight = 1.2f;

    /// <summary>Marks a place in the text where a number or date is put in.</summary>
    private readonly Dictionary<int, (int Kind, int Format)> _fields = [];
    private readonly List<(int From, int To, string Link)> _links = [];
    private readonly List<(int Count, int Level, ParagraphStyle Style)> _paragraphs = [];
    private readonly List<(int Count, LetterStyle Style)> _runs = [];
    private readonly List<ParagraphStyle> _more = [];
    private readonly List<(int Count, string? Language)> _languages = [];
    private Ruler? _ruler;

    /// <summary>0 for a title, 1 for a body, 2 for notes, 4 for other text, 5 to 8 for titles and bodies of other sizes.</summary>
    public int Kind { get; private set; } = 4;

    public string Text { get; private set; } = string.Empty;

    /// <param name="more">The extra settings of PowerPoint 2000, which are kept elsewhere.</param>
    public static PptText Read(PptFile file, IEnumerable<ArtRecord> records, ArtRecord? more, Func<ArtRecord, string?> link)
    {
        var text = new PptText();
        string? target = null;
        foreach (var record in records)
        {
            var view = file.View(record);
            switch (record.Kind)
            {
                case 0xF9F when view.Length >= 4:
                    text.Kind = view.I32(0);
                    break;
                case 0xFA0:
                    text.Text = Encoding.Unicode.GetString(view.Bytes[..(view.Length & ~1)]);
                    break;
                case 0xFA8:
                    text.Text = Encoding.Latin1.GetString(view.Bytes);
                    break;
                case 0xFA1:
                    text.ReadStyles(view);
                    break;
                case 0xFAA:
                    text.ReadLanguages(view);
                    break;
                case 0xFA6:
                    text._ruler = Ruler.Read(view);
                    break;
                case 0xFD8 or 0xFF7 or 0xFF8 or 0xFF9 or 0xFFA or 0x1015 when view.Length >= 4:
                    text._fields[view.I32(0)] = (record.Kind, record.Kind == 0xFF7 && view.Length > 4 ? view.U8(4) : 0);
                    break;
                case 0xFF2:
                    target = record.Number == 0 ? link(record) : null;
                    break;
                case 0xFDF when view.Length >= 8 && target is not null && text._links.Count < 10_000:
                    text._links.Add((view.I32(0), view.I32(4), target));
                    target = null;
                    break;
            }
        }

        if (more is { } extra)
        {
            text.ReadMore(file.View(extra));
        }

        return text;
    }

    private void ReadStyles(ByteView view)
    {
        try
        {
            var at = 0;
            for (var done = 0L; done <= Text.Length;)
            {
                var count = Math.Max(1, view.I32(at));
                var level = view.U16(at + 4);
                at += 6;
                _paragraphs.Add((count, Math.Min(level, (ushort)4), ParagraphStyle.Read(view, ref at)));
                done += count;
            }

            for (var done = 0L; done <= Text.Length && at < view.Length;)
            {
                var count = Math.Max(1, view.I32(at));
                at += 4;
                _runs.Add((count, LetterStyle.Read(view, ref at)));
                done += count;
            }
        }
        catch (ArgumentOutOfRangeException)
        {
            // Text without a look is better than none.
        }
    }

    private void ReadLanguages(ByteView view)
    {
        try
        {
            for (var at = 0; at + 8 <= view.Length && _languages.Count < MostParagraphs;)
            {
                var count = Math.Max(1, view.I32(at));
                _languages.Add((count, PptDeck.Spoken(view, at + 4)));
                at = Skip(view, at + 4);
            }
        }
        catch (ArgumentOutOfRangeException)
        {
            // Dates are then written as in the rest of the file.
        }
    }

    private string? Language(int at)
    {
        long end = 0;
        foreach (var (count, language) in _languages)
        {
            end += count;
            if (at < end)
            {
                return language;
            }
        }

        return null;
    }

    /// <summary>Languages and spelling marks.</summary>
    private static int Skip(ByteView view, int at)
    {
        var mask = view.U32(at);
        at += 4 + ((mask & 1) != 0 ? 2 : 0) + ((mask & 2) != 0 ? 2 : 0) + ((mask & 4) != 0 ? 2 : 0) + ((mask & 0x20) != 0 ? 4 : 0) + ((mask & 0x40) != 0 ? 2 : 0);
        return at + ((mask & 0x200) != 0 ? 4 + (Math.Clamp(view.I32(at), 0, 10_000) * 4) : 0);
    }

    private void ReadMore(ByteView view)
    {
        try
        {
            for (var at = 0; at + 4 <= view.Length && _more.Count < MostParagraphs;)
            {
                _more.Add(ParagraphStyle.ReadMore(view, ref at));
                LetterStyle.SkipMore(view, ref at);
                at = Skip(view, at);
            }
        }
        catch (ArgumentOutOfRangeException)
        {
            // Bullets instead of numbers is the worst that can come of it.
        }
    }

    public List<SlideParagraph> Paragraphs(TextFacts facts, IReadOnlyList<ParagraphStyle>? master = null)
    {
        var result = new List<SlideParagraph>();
        var styles = facts.Styles(Kind);
        var counters = new int[5];
        var kinds = new int[5];
        var (style, styleEnd, run, runEnd) = (0, _paragraphs.Count > 0 ? (long)_paragraphs[0].Count : long.MaxValue, 0, _runs.Count > 0 ? (long)_runs[0].Count : long.MaxValue);
        var (extra, lastExtra) = (-1, -1);
        for (var start = 0; start <= Text.Length && result.Count < MostParagraphs;)
        {
            var end = Text.IndexOf('\r', start);
            end = end < 0 ? Text.Length : end;
            while (start >= styleEnd && style + 1 < _paragraphs.Count)
            {
                styleEnd += _paragraphs[++style].Count;
            }

            var (_, level, own) = _paragraphs.Count > 0 ? _paragraphs[style] : (0, 0, new ParagraphStyle());
            var letters = styles.Letters(level);
            var pieces = new List<Piece>();
            LetterStyle? first = null;
            var last = letters;
            for (var at = start; at <= end;)
            {
                while (at >= runEnd && run + 1 < _runs.Count)
                {
                    runEnd += _runs[++run].Count;
                }

                var ownLook = _runs.Count > 0 && at < runEnd ? _runs[run].Style : new LetterStyle();

                // The letters say to which group of extra settings they belong, by a number that starts again after 15.
                if (_more.Count > 0 && ownLook.Extra is var group && group != lastExtra)
                {
                    var next = extra + 1;
                    extra = next + ((group - next % 16 + 16) % 16);
                    lastExtra = group;
                }

                var look = ownLook.Over(letters);
                first ??= look;
                last = look;
                var to = (int)Math.Min(end, Math.Max(at + 1, runEnd));
                if (at < end)
                {
                    Add(pieces, at, to, look, facts);
                }

                at = at == end ? end + 1 : to;
                if (at == end && pieces.Count > 0)
                {
                    break;
                }
            }

            var shown = pieces.Count > 0;
            var more = extra >= 0 && extra < _more.Count ? _more[extra] : null;
            var all = own.Over(more).Over(_ruler?[level]).Over(master is not null && level < master.Count ? master[level] : null).Over(styles.Paragraph(level));
            var endLook = Look(last, facts, null);
            result.Add(Paragraph(pieces, all, level, first is null ? endLook : Look(first, facts, null), endLook, facts, shown, counters, kinds));
            start = end + 1;
        }

        // The last paragraph mark is not a paragraph.
        return result;
    }

    private static SlideParagraph Paragraph(List<Piece> pieces, ParagraphStyle all, int level, Look first, Look end, TextFacts facts, bool shown, int[] counters, int[] kinds)
    {
        var rtl = all.RightToLeft == true;
        var size = pieces.OfType<TextPiece>().Select(t => t.Look.Size).DefaultIfEmpty(end.Size).Max();
        float Gap(int? value) => Math.Clamp(value switch { null => 0, < 0 => -value.Value / 8f, _ => value.Value / 100f * size * LetterHeight }, 0, 2000);
        var (left, start) = (Math.Clamp((all.Left ?? 0) / 8f, 0, 4000), Math.Clamp((all.First ?? 0) / 8f, 0, 4000));
        var line = all.Line ?? 100;
        return new SlideParagraph(pieces)
        {
            Setting = new Setting
            {
                Side = all.Align switch { 1 => Side.Center, 2 => Side.Right, 3 or 4 or 5 or 6 => Side.Justify, 0 => rtl ? Side.Right : Side.Left, _ => Side.Start },
                RightToLeft = rtl,
                Left = rtl ? 0 : left,
                Right = rtl ? left : 0,
                First = start - left,
                Rule = line < 0 ? LineRule.Exact : LineRule.Multiple,
                Line = line < 0 ? Math.Clamp(-line / 8f, 1, 2000) : line == 0 ? 1 : Math.Clamp(line / 100f, 0.1f, 20),
                LetterHeight = LetterHeight,
                DefaultTab = Math.Max(1, (all.Tab ?? 576) / 8f),
                Tabs = all.Tabs ?? [],
            },
            End = end,
            Before = Gap(all.Before),
            After = Gap(all.After),
            Level = level,
            List = Mark(all, level, first, facts, shown, counters, kinds),
        };
    }

    private static ListMark? Mark(ParagraphStyle all, int level, Look text, TextFacts facts, bool shown, int[] counters, int[] kinds)
    {
        if (!shown)
        {
            return null;
        }

        var numbered = all is { Bullet: true, Numbered: true };
        Array.Clear(counters, level + 1, 4 - level);
        if (!numbered)
        {
            counters[level] = 0;
        }

        if (all.Bullet != true)
        {
            return null;
        }

        var look = text with { Underline = false, Strike = false, Script = Script.None, Link = null, Rise = 0 };
        if (all.OwnColor == true && all.SignColor is { } color && facts.Color(color) is { } known)
        {
            look = look with { Color = known };
        }

        if (all.OwnSize != false && all.SignSize is { } size && size != 0)
        {
            look = look with { Size = size < 0 ? Math.Clamp(-size, 1, 400) : look.Size * Math.Clamp(size, 25, 400) / 100 };
        }

        var font = all.OwnFont == true && all.SignFont is { } index ? facts.Font(index) : null;
        if (numbered)
        {
            var type = Kinds.ElementAtOrDefault(all.NumberKind ?? 3) ?? "arabicPeriod";
            var from = Math.Clamp(all.NumberFrom ?? 1, 1, 32767);
            var key = ((all.NumberKind ?? 3) << 16) | from;
            counters[level] = counters[level] > 0 && kinds[level] == key ? counters[level] + 1 : from;
            kinds[level] = key;
            var (number, kind) = ListNumbers.Write(type, counters[level]);
            return new ListMark(number, font is null || SymbolFonts.IsOne(font) ? look : look with { Font = font }, 0, level, true, counters[level], kind);
        }

        var sign = all.Sign is { } c and > 0 ? ((char)c).ToString() : "•";
        font ??= text.Font;
        if (SymbolFonts.IsOne(font))
        {
            var (plain, fitting) = SymbolFonts.Bullet(sign, font, look with { Font = FontBook.Default });
            return new ListMark(plain, fitting, 0, level);
        }

        if (font.Contains("Sorts", StringComparison.OrdinalIgnoreCase) && sign[0] is 'l' or 'n' or 'u' or 'v')
        {
            // The disc, square and diamonds of this font are the same as the ones in Wingdings.
            var (plain, fitting) = SymbolFonts.Bullet(sign, "Wingdings", look with { Font = FontBook.Default });
            return new ListMark(plain, fitting, 0, level);
        }

        return Layout.SymbolFonts.Is(font)
            ? new ListMark(Layout.SymbolFonts.Signs(font, sign), look with { Font = FontBook.Default }, 0, level)
            : new ListMark(sign, look with { Font = font }, 0, level);
    }

    /// <summary>How numbers are written, in the order of the file format.</summary>
    private static readonly string[] Kinds =
    [
        "alphaLcPeriod", "alphaUcPeriod", "arabicParenR", "arabicPeriod", "romanLcParenBoth", "romanLcParenR", "romanLcPeriod", "romanUcPeriod", "alphaLcParenBoth", "alphaLcParenR", "alphaUcParenBoth", "alphaUcParenR",
        "arabicParenBoth", "arabicPlain", "romanUcParenBoth", "romanUcParenR", "ea1ChsPlain", "ea1ChsPeriod", "circleNumDbPlain", "circleNumWdWhitePlain", "circleNumWdBlackPlain", "ea1ChtPlain", "ea1ChtPeriod",
        "arabic1Minus", "arabic2Minus", "hebrew2Minus", "ea1JpnKorPlain", "ea1JpnKorPeriod", "arabicDbPlain", "arabicDbPeriod",
    ];

    private static Look Look(LetterStyle style, TextFacts facts, string? link)
    {
        var rise = style.Rise ?? 0;
        return new Look
        {
            Font = (style.Font is { } font ? facts.Font(font) : null) ?? "Arial",
            Size = Math.Clamp(style.Size ?? 18, 1, 4000),
            Color = (link is not null ? facts.Color(0x06000000) : null) ?? (style.Color is { } color ? facts.Color(color) : null) ?? facts.Color(0x01000000) ?? SKColors.Black,
            Bold = style.Is(0),
            Italic = style.Is(1),
            Underline = link is not null || style.Is(2),
            Script = rise > 0 ? Script.Super : rise < 0 ? Script.Sub : Script.None,
            Link = link,
        };
    }

    private void Add(List<Piece> pieces, int from, int to, LetterStyle style, TextFacts facts)
    {
        var start = from;
        while (start < to)
        {
            string? link = null;
            var end = to;
            foreach (var one in _links)
            {
                if (one.From <= start && start < one.To)
                {
                    (link, end) = (one.Link, Math.Min(end, one.To));
                }
                else if (one.From > start)
                {
                    end = Math.Min(end, one.From);
                }
            }

            var look = Look(style, facts, link);
            var words = new StringBuilder();
            void Flush()
            {
                if (words.Length > 0)
                {
                    AddWords(pieces, words.ToString(), look, style, facts);
                    words.Clear();
                }
            }

            for (var i = start; i < end; i++)
            {
                if (_fields.TryGetValue(i, out var field))
                {
                    words.Append(Field(field.Kind, field.Format, facts, Language(i) ?? facts.Language));
                    continue;
                }

                switch (Text[i])
                {
                    case '\v' or '\n':
                        Flush();
                        pieces.Add(new LinePiece(look));
                        break;
                    case '\t':
                        Flush();
                        pieces.Add(new TabPiece(look));
                        break;
                    case >= ' ':
                        words.Append(Text[i]);
                        break;
                }
            }

            Flush();
            start = end;
        }
    }

    private static string? Field(int kind, int format, TextFacts facts, string language) => kind switch
    {
        0xFD8 => facts.Number.ToString(CultureInfo.InvariantCulture),
        0xFF7 => Date(format, language),
        0xFF8 => facts.Date,
        0xFF9 => facts.Header,
        0xFFA => facts.Footer,
        _ => Date(0, language),
    };

    /// <summary>Dates that follow the clock are not in the file, so they show today, as in PowerPoint.</summary>
    public static string Date(int format, string language)
    {
        var culture = CultureInfo.GetCultureInfo(language);
        var isEnglish = culture.TwoLetterISOLanguageName == "en";
        var pattern = format switch
        {
            1 => "D",
            2 => isEnglish ? "d MMMM yyyy" : WithoutDay(culture),
            3 => isEnglish ? "MMMM d, yyyy" : WithoutDay(culture),
            4 => isEnglish ? "d-MMM-yy" : "d. MMM yyyy",
            5 => isEnglish ? "MMMM yy" : "Y",
            6 => isEnglish ? "MMM-yy" : "MMM yy",
            7 => "g",
            8 => "G",
            9 => "HH:mm",
            10 => "HH:mm:ss",
            11 => "h:mm tt",
            12 => "h:mm:ss tt",
            _ => "d",
        };
        return DateTime.Now.ToString(pattern, culture);
    }

    /// <summary>The long date of a language without the day of the week.</summary>
    private static string WithoutDay(CultureInfo culture) => culture.DateTimeFormat.LongDatePattern.Replace("dddd", string.Empty, StringComparison.Ordinal).Trim(' ', ',', '.');

    /// <summary>Letters of picture fonts become signs, and Chinese, Japanese and Korean ones get the font that is meant for them.</summary>
    private static void AddWords(List<Piece> pieces, string text, Look look, LetterStyle style, TextFacts facts)
    {
        if (SymbolFonts.IsOne(look.Font))
        {
            pieces.Add(new TextPiece(SymbolFonts.Plain(text, look.Font), look with { Font = "Arial" }));
            return;
        }

        if (Layout.SymbolFonts.Is(look.Font))
        {
            pieces.Add(new TextPiece(Layout.SymbolFonts.Signs(look.Font, text), look with { Font = "Arial" }));
            return;
        }

        var signs = style.SignFont is { } sign ? facts.Font(sign) : null;
        var east = style.EastFont is { } font ? facts.Font(font) : null;
        var start = 0;
        for (var i = 1; i <= text.Length; i++)
        {
            if (i < text.Length && Kind(text[i]) == Kind(text[start]))
            {
                continue;
            }

            var part = text[start..i];
            pieces.Add(Kind(part[0]) switch
            {
                1 => new TextPiece(SymbolFonts.Plain(part, SymbolFonts.IsOne(signs) ? signs : "Symbol"), look),
                2 when east is not null => new TextPiece(part, look with { Font = east }),
                _ => new TextPiece(part, look),
            });
            start = i;
        }

        static int Kind(char c) => c switch
        {
            >= '\uF000' and <= '\uF0FF' => 1,
            (>= '\u1100' and <= '\u11FF') or (>= '\u2E80' and <= '\uD7FF') or (>= '\uF900' and <= '\uFAFF') or (>= '\uFF00' and <= '\uFFEF') => 2,
            _ => 0,
        };
    }
}
