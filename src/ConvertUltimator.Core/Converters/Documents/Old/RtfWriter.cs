using System.Globalization;
using System.Text;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.TextFiles;
using ConvertUltimator.Core.Converters.Documents.Words;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Old;

/// <summary>Writes rich text that Word, LibreOffice and WordPad open and that can be edited: with styles, lists that count, tables, headers and notes.</summary>
internal sealed partial class RtfWriter
{
    private const int MostDepth = 40;

    private readonly Flow _flow;
    private readonly CancellationToken _ct;
    private readonly RtfWriterLooks _looks;
    private readonly ListBook _lists;
    private readonly List<(int Plan, int Level, int? Start)> _numbers = [];
    private readonly Dictionary<ListPlan, int> _numberOf = new(ReferenceEqualityComparer.Instance as IEqualityComparer<ListPlan>);
    private readonly HashSet<string> _marks = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _known;
    private readonly NumberKind _footKind;
    private readonly NumberKind _endKind;

    /// <summary>Pictures are large and only turned into letters while the file is written: where in <see cref="_out"/> each belongs.</summary>
    private readonly List<(int At, byte[] Bytes, int Skip)> _pictures = [];
    private readonly StringBuilder _out = new();
    private int _shapes;
    private int _footCount;
    private int _endCount;
    private bool _inBox;

    /// <summary>In a header or a note, where no other note can stand.</summary>
    private bool _aside;

    private RtfWriter(Flow flow, CancellationToken ct)
    {
        _flow = flow;
        _ct = ct;
        _looks = new RtfWriterLooks(flow);
        _lists = new ListBook(flow);
        var all = FlowParts.Paragraphs(flow).ToList();
        _known = [.. all.SelectMany(p => p.Names)];
        var notes = all.SelectMany(p => p.Pieces).OfType<NotePiece>().ToList();
        _footKind = DocxFlowWriter.KindOf([.. notes.Where(n => !n.AtEnd).Select(n => n.Mark)], NumberKind.Decimal);
        _endKind = DocxFlowWriter.KindOf([.. notes.Where(n => n.AtEnd).Select(n => n.Mark)], NumberKind.LowerRoman);
    }

    public static void Write(Flow flow, string path, string title, CancellationToken ct)
    {
        using var file = File.Create(path);
        Write(flow, file, title, ct);
    }

    internal static void Write(Flow flow, Stream to, string title, CancellationToken ct)
    {
        var writer = new RtfWriter(flow, ct);
        writer.Body();
        using var file = new StreamWriter(to, Encoding.ASCII, 1 << 16, leaveOpen: true);
        file.Write(writer.Head(title));
        writer.Pour(file);
    }

    private void Pour(StreamWriter file)
    {
        var from = 0;
        Span<char> line = stackalloc char[128];
        foreach (var (at, bytes, skip) in _pictures)
        {
            file.Write(_out.ToString(from, at - from));
            from = at;
            for (var i = skip; i < bytes.Length; i += 64)
            {
                _ct.ThrowIfCancellationRequested();
                Convert.TryToHexStringLower(bytes.AsSpan(i, Math.Min(64, bytes.Length - i)), line, out var count);
                file.Write(line[..count]);
                file.Write('\n');
            }
        }

        foreach (var part in _out.ToString(from, _out.Length - from).Chunk(1 << 20))
        {
            _ct.ThrowIfCancellationRequested();
            file.Write(part);
        }
    }

    // Before the text.

    private StringBuilder Head(string title)
    {
        var lists = Lists();
        var language = Language(_flow.Language);
        var text = new StringBuilder(string.Create(CultureInfo.InvariantCulture, $"{{\\rtf1\\ansi\\ansicpg1252\\uc1\\deff0\\deflang{language}\\deflangfe{language}\n"));
        _looks.Tables(text);
        text.Append(lists);
        text.Append(CultureInfo.InvariantCulture, $"{{\\*\\generator Convert Ultimator;}}{{\\info{{\\title {RtfWriterLooks.Escape(_flow.Title ?? title)}}}{{\\author {RtfWriterLooks.Escape(_flow.Author ?? string.Empty)}}}");
        var now = DateTime.Now;
        text.Append(CultureInfo.InvariantCulture, $"{{\\creatim\\yr{now.Year}\\mo{now.Month}\\dy{now.Day}\\hr{now.Hour}\\min{now.Minute}}}}}\n");

        var first = _flow.Sections.Count > 0 ? _flow.Sections[0] : new Section([]);
        text.Append(CultureInfo.InvariantCulture, $"\\paperw{Twips(first.PageWidth)}\\paperh{Twips(first.PageHeight)}\\margl{Math.Max(0, Twips(first.Left))}\\margr{Math.Max(0, Twips(first.Right))}\\margt{Twips(first.Top)}\\margb{Twips(first.Bottom)}{(first.PageWidth > first.PageHeight ? "\\landscape" : string.Empty)}");
        text.Append(CultureInfo.InvariantCulture, $"\\deftab{Math.Clamp(Twips(_flow.DefaultTab), 20, 31680)}\\widowctrl\\ftnbj\\aenddoc\\ftn{KindName(_footKind)}\\aftn{KindName(_endKind)}\\viewkind1");
        text.Append(_flow.EvenAndOdd ? "\\facingp" : string.Empty).Append(_flow.LargerGap ? "\\htmautsp" : string.Empty);

        // Without these Word sets lines and tables as its versions of the last century did.
        text.Append("\\noxlattoyen\\expshrtn\\noultrlspc\\dntblnsbdb\\nospaceforul\\splytwnine\\ftnlytwnine\\nolnhtadjtbl\\useltbaln\\alntblind\\lytcalctblwd\\lyttblrtgr\\lnbrkrule\\nobrkwrptbl\n");
        if (_flow.Paper is { } paper)
        {
            text.Append(CultureInfo.InvariantCulture, $"\\viewbksp1{{\\*\\background{{\\shp{{\\*\\shpinst\\shpleft0\\shptop0\\shpright0\\shpbottom0\\shpfhdr0\\shpbxmargin\\shpbymargin\\shpwr0\\shpwrk0\\shpfblwtxt1\\shpz0{Set("shapeType", 1)}{Set("fillColor", Color(paper))}{Set("fFilled", 1)}{Set("fLine", 0)}{Set("fBackground", 1)}}}}}}}\n");
        }

        return text;
    }

    /// <summary>The number Windows has for a language.</summary>
    private static int Language(string? name)
    {
        try
        {
            // 0x1000 stands for all languages without one.
            var number = name is { Length: > 1 } ? CultureInfo.GetCultureInfo(name).LCID : 0;
            return number is > 0x7F and < 0x8000 and not 0x1000 ? number : 1033;
        }
        catch (CultureNotFoundException)
        {
            return 1033;
        }
    }

    private static string KindName(NumberKind kind) => kind switch
    {
        NumberKind.LowerRoman => "nrlc",
        NumberKind.UpperRoman => "nruc",
        NumberKind.LowerLetter => "nalc",
        NumberKind.UpperLetter => "nauc",
        _ => "nar",
    };

    private static int KindNumber(NumberKind kind) => kind switch
    {
        NumberKind.UpperRoman => 1,
        NumberKind.LowerRoman => 2,
        NumberKind.UpperLetter => 3,
        NumberKind.LowerLetter => 4,
        _ => 0,
    };

    private StringBuilder Lists()
    {
        var text = new StringBuilder();
        if (_numbers.Count == 0)
        {
            return text;
        }

        text.Append("{\\*\\listtable");
        foreach (var plan in _lists.Plans)
        {
            text.Append(CultureInfo.InvariantCulture, $"\n{{\\list\\listtemplateid{plan.Id}\\listhybrid");
            for (var i = 0; i < ListPlan.Most; i++)
            {
                var level = plan.Levels[i] ?? new Words.ListLevel([(string.Empty, -i - 1), (".", 0)], true, NumberKind.Decimal, 1, Look.Default, Look.Default, ListFollow.Tab, Side.Left, 36 * (i + 1), -18);
                var (kind, side) = (level.Ordered ? KindNumber(level.Kind) : 23, level.Side switch { Side.Center => 1, Side.Right => 2, _ => 0 });
                text.Append(CultureInfo.InvariantCulture, $"{{\\listlevel\\levelnfc{kind}\\levelnfcn{kind}\\leveljc{side}\\leveljcn{side}\\levelfollow{level.Follow switch { ListFollow.Space => 1, ListFollow.Nothing => 2, _ => 0 }}\\levelstartat{Math.Max(0, (plan.Levels[i] is null ? plan.Before[i] : null) ?? level.Start)}\\levelspace0\\levelindent0");

                // The text starts with its length, and numbers stand in it as the level they are of.
                var (shown, places, length) = (new StringBuilder(), new StringBuilder(), 0);
                foreach (var (part, number) in level.Pattern)
                {
                    if (number < 0)
                    {
                        shown.Append(CultureInfo.InvariantCulture, $"\\'{-number - 1:x2}");
                        places.Append(CultureInfo.InvariantCulture, $"\\'{++length:x2}");
                        continue;
                    }

                    var clean = DocumentText.Clean(part);
                    clean = clean[..Math.Min(clean.Length, 200 - Math.Min(200, length))];
                    RtfWriterLooks.Escape(shown, clean);
                    length += clean.Length;
                }

                text.Append(CultureInfo.InvariantCulture, $"{{\\leveltext\\'{length:x2}{shown};}}{{\\levelnumbers{places};}}{_looks.Difference(FlowParts.Plain(level.Look), FlowParts.Plain(level.Beside))}");
                text.Append(CultureInfo.InvariantCulture, $"\\fi{Twips(level.First)}\\li{Twips(level.Left)}\\lin{Twips(level.Left)}}}");
            }

            text.Append(CultureInfo.InvariantCulture, $"{{\\listname ;}}\\listid{1000 + plan.Id}}}");
        }

        text.Append("}\n{\\*\\listoverridetable");
        for (var i = 0; i < _numbers.Count; i++)
        {
            var (plan, level, start) = _numbers[i];
            text.Append(CultureInfo.InvariantCulture, $"{{\\listoverride\\listid{1000 + plan}\\listoverridecount{(start is null ? 0 : level + 1)}");
            for (var at = 0; at <= level && start is not null; at++)
            {
                text.Append(at < level ? "{\\lfolevel}" : string.Create(CultureInfo.InvariantCulture, $"{{\\lfolevel\\listoverridestartat\\levelstartat{Math.Max(0, start.Value)}}}"));
            }

            text.Append(CultureInfo.InvariantCulture, $"\\ls{i + 1}}}");
        }

        return text.Append("}\n");
    }

    private static int Twips(float points) => RtfWriterLooks.Twips(points);

    // Sections.

    private void Body()
    {
        var sections = _flow.Sections.Count == 0 ? [new Section([])] : _flow.Sections;
        for (var i = 0; i < sections.Count; i++)
        {
            var section = FlowParts.WithRoom(sections[i], _flow.LargerGap, _ct);
            Section(section, i > 0 ? sections[i - 1] : null);
            var blocks = section.Blocks is [.., FlowParagraph] ? section.Blocks : [.. section.Blocks, Small()];
            Blocks(blocks, i == sections.Count - 1 ? "\\par" : "\\sect", 0, 0);
        }

        _out.Append('}');
    }

    /// <summary>A paragraph that has to be there and nobody should see.</summary>
    private static FlowParagraph Small() => new([]) { Setting = Setting.Default with { Rule = LineRule.Exact, Line = 1 }, End = Look.Default with { Size = 1 } };

    private void Section(Section s, Section? before)
    {
        _out.Append("\\sectd").Append(s.Start switch
        {
            SectionStart.SamePage => "\\sbknone",
            SectionStart.NewColumn => "\\sbkcol",
            SectionStart.EvenPage => "\\sbkeven",
            SectionStart.OddPage => "\\sbkodd",
            _ => "\\sbkpage",
        });
        _out.Append(s.RightToLeft ? "\\rtlsect" : "\\ltrsect").Append(s.PageWidth > s.PageHeight ? "\\lndscpsxn" : string.Empty);
        _out.Append(CultureInfo.InvariantCulture, $"\\pgwsxn{Twips(s.PageWidth)}\\pghsxn{Twips(s.PageHeight)}\\marglsxn{Math.Max(0, Twips(s.Left))}\\margrsxn{Math.Max(0, Twips(s.Right))}\\margtsxn{Twips(s.Top)}\\margbsxn{Twips(s.Bottom)}\\headery{Math.Max(0, Twips(s.HeaderAt))}\\footery{Math.Max(0, Twips(s.FooterAt))}");
        if (s.Columns.Count > 1)
        {
            _out.Append(CultureInfo.InvariantCulture, $"\\cols{s.Columns.Count}\\colsx{Math.Max(0, Twips(s.Columns[0].Gap))}{(s.ColumnLine ? "\\linebetcol" : string.Empty)}");
            if (!s.Columns.All(c => Math.Abs(c.Width - s.Columns[0].Width) < 0.5f && (c == s.Columns[^1] || Math.Abs(c.Gap - s.Columns[0].Gap) < 0.5f)))
            {
                for (var i = 0; i < s.Columns.Count; i++)
                {
                    _out.Append(CultureInfo.InvariantCulture, $"\\colno{i + 1}\\colw{Math.Max(1, Twips(s.Columns[i].Width))}{(i < s.Columns.Count - 1 ? "\\colsr" + Math.Max(0, Twips(s.Columns[i].Gap)).ToString(CultureInfo.InvariantCulture) : string.Empty)}");
                }
            }
        }

        _out.Append(s.Numbers switch { NumberKind.LowerRoman => "\\pgnlcrm", NumberKind.UpperRoman => "\\pgnucrm", NumberKind.LowerLetter => "\\pgnlcltr", NumberKind.UpperLetter => "\\pgnucltr", _ => "\\pgndec" });
        _out.Append(s.FirstNumber is { } first ? string.Create(CultureInfo.InvariantCulture, $"\\pgnstarts{Math.Max(0, first)}\\pgnrestart") : "\\pgncont");
        _out.Append(s.FirstIsDifferent ? "\\titlepg" : string.Empty);
        if (s.Border is { } border)
        {
            // From the text, since a distance can't be more than 31 points.
            string Line(string name, Edge edge, float margin) => _looks.Line(name, edge with { Space = Math.Max(0, Math.Abs(margin) - edge.Space - edge.Width) });
            _out.Append("\\pgbrdropt0").Append(Line("pgbrdrt", border.Top, s.Top)).Append(Line("pgbrdrl", border.Left, s.Left)).Append(Line("pgbrdrb", border.Bottom, s.Bottom)).Append(Line("pgbrdrr", border.Right, s.Right));
        }

        _out.Append('\n');
        var sides = _flow.EvenAndOdd;
        Story(sides ? "headerr" : "header", s.Header, before?.Header);
        Story(sides ? "footerr" : "footer", s.Footer, before?.Footer);
        if (sides)
        {
            Story("headerl", s.EvenHeader, before?.EvenHeader);
            Story("footerl", s.EvenFooter, before?.EvenFooter);
        }

        if (s.FirstIsDifferent)
        {
            Story("headerf", s.FirstHeader, before is { FirstIsDifferent: true } ? before.FirstHeader : null);
            Story("footerf", s.FirstFooter, before is { FirstIsDifferent: true } ? before.FirstFooter : null);
        }
    }

    private void Story(string name, IReadOnlyList<FlowBlock>? blocks, IReadOnlyList<FlowBlock>? known)
    {
        // Without one of its own a section goes on with the one before.
        if (ReferenceEquals(blocks, known))
        {
            return;
        }

        _out.Append("{\\").Append(name).Append(' ');
        _aside = true;
        Blocks(blocks is null or [] ? [new FlowParagraph([])] : blocks[^1] is FlowTable ? [.. blocks, Small()] : blocks, "\\par", 0, 0);
        _aside = false;
        _out.Append("}\n");
    }

    // Paragraphs.

    /// <param name="last">What ends the last paragraph.</param>
    /// <param name="table">How many tables this is in.</param>
    private void Blocks(IReadOnlyList<FlowBlock> blocks, string last, int table, int depth)
    {
        for (var i = 0; i < blocks.Count; i++)
        {
            _ct.ThrowIfCancellationRequested();
            switch (blocks[i])
            {
                case FlowParagraph paragraph:
                    Paragraph(paragraph, i == blocks.Count - 1 ? last : "\\par", table, depth);
                    break;
                case FlowTable { Rows.Count: > 0 } rows when depth < MostDepth:
                    Table(rows, table + 1, depth);
                    if (i + 1 < blocks.Count && blocks[i + 1] is FlowTable)
                    {
                        // Or Word would make one table of the two.
                        Paragraph(Small(), "\\par", table, depth);
                    }

                    break;
            }
        }
    }

    private void Paragraph(FlowParagraph paragraph, string end, int table, int depth)
    {
        var use = _lists.Find(paragraph);
        var style = _looks.Find(paragraph);
        var after = new List<FlowBlock>();
        if (use is not null && paragraph.List is { } shown)
        {
            // For programs that can't count themselves.
            _out.Append("{\\listtext\\pard\\plain").Append(_looks.Difference(FlowParts.Plain(shown.Look), Look.Default with { Size = 12, Font = string.Empty })).Append(' ');
            RtfWriterLooks.Escape(_out, DocumentText.Clean(shown.Text));
            _out.Append(shown.Follow switch { ListFollow.Tab => "\\tab", ListFollow.Space => " ", _ => string.Empty }).Append('}');
        }

        _out.Append("\\pard\\plain");
        if (table > 0)
        {
            _out.Append(CultureInfo.InvariantCulture, $"\\intbl\\itap{table}");
        }

        if (use is not null)
        {
            _out.Append(CultureInfo.InvariantCulture, $"\\ls{NumberOf(use)}\\ilvl{use.Level}");
        }

        _looks.Begin(_out, paragraph, style);
        _out.Append('\n');
        foreach (var name in paragraph.Names)
        {
            var place = DocxFlowWriter.Mark(name);
            if (_marks.Add(place))
            {
                _out.Append("{\\*\\bkmkstart ").Append(RtfWriterLooks.Escape(place)).Append("}{\\*\\bkmkend ").Append(RtfWriterLooks.Escape(place)).Append('}');
            }
        }

        if (use is null && paragraph.List is { Text.Length: > 0 } mark)
        {
            // Not a number that a list can count; it stays as it is written.
            Run(mark.Look, style, mark.Text + mark.Follow switch { ListFollow.Tab => "\t", ListFollow.Space => " ", _ => string.Empty });
        }

        string? open = null;
        foreach (var piece in paragraph.Pieces)
        {
            var link = piece switch { TextPiece t => t.Look.Link, TabPiece t => t.Look.Link, PagePiece p => p.Look.Link, PicturePiece p => p.Link, _ => null };
            if (link != open)
            {
                _out.Append(open is null ? string.Empty : "}}");
                open = link is not null && Link(link) ? link : null;
            }

            Write(piece, style, after, depth);
        }

        _out.Append(open is null ? string.Empty : "}}");
        if (after.Count > 0)
        {
            // A box can't stand in a box, so what is in it follows.
            End("\\par");
            Blocks(after[^1] is FlowTable ? [.. after, Small()] : after, end, table, depth + 1);
            return;
        }

        End(end);

        void End(string word)
        {
            _out.Append('{').Append(_looks.Difference(FlowParts.Plain(paragraph.End), style)).Append(word);
            _out.Append(word == "\\nestcell" ? "{\\nonesttables\\par}}\n" : "}\n");
        }
    }

    private int NumberOf(ListUse use)
    {
        if (use.Restart is null && _numberOf.TryGetValue(use.Plan, out var known))
        {
            return known;
        }

        _numbers.Add((use.Plan.Id, use.Level, use.Restart));
        return _numberOf[use.Plan] = _numbers.Count;
    }

    private bool Link(string link)
    {
        if (link.StartsWith('#'))
        {
            if (!_known.Contains(link[1..]))
            {
                return false;
            }

            _out.Append("{\\field{\\*\\fldinst HYPERLINK \\\\l \"").Append(RtfWriterLooks.Escape(DocxFlowWriter.Mark(link[1..]))).Append("\"}{\\fldrslt ");
            return true;
        }

        if (!Uri.TryCreate(link, UriKind.Absolute, out var address) || !Uri.IsWellFormedUriString(address.AbsoluteUri, UriKind.Absolute))
        {
            return false;
        }

        _out.Append("{\\field{\\*\\fldinst HYPERLINK \"").Append(RtfWriterLooks.Escape(address.AbsoluteUri.Replace("\"", "%22", StringComparison.Ordinal))).Append("\"}{\\fldrslt ");
        return true;
    }

    private void Write(Piece piece, RtfWriterLooks.Style style, List<FlowBlock> after, int depth)
    {
        switch (piece)
        {
            case TextPiece text:
                Run(text.Look, style, text.Text);
                break;
            case TabPiece tab:
                Run(tab.Look, style, "\t");
                break;
            case LinePiece line:
                Run(line.Look, style, "\n");
                break;
            case PagePiece page:
                var format = page.Kind switch { null => string.Empty, NumberKind.LowerRoman => " \\\\* roman", NumberKind.UpperRoman => " \\\\* ROMAN", NumberKind.LowerLetter => " \\\\* alphabetic", NumberKind.UpperLetter => " \\\\* ALPHABETIC", _ => " \\\\* Arabic" };
                _out.Append("{\\field{\\*\\fldinst ").Append(page.Total ? "NUMPAGES" : "PAGE").Append(format).Append(" }{\\fldrslt ");
                Run(page.Look, style, "1");
                _out.Append("}}");
                break;
            case MarkPiece { Tag: Look look }:
                // The number of the note this is in.
                _out.Append('{').Append(_looks.Difference(FlowParts.Plain(look), style)).Append("\\chftn}");
                break;
            case NewPagePiece:
                _out.Append("\\page ");
                break;
            case NewColumnPiece:
                _out.Append("\\column ");
                break;
            case NotePiece note:
                Note(note, style, depth);
                break;
            case PicturePiece picture:
                if (!Picture(picture))
                {
                    Lost(picture, style);
                }

                break;
            case FloatPiece box when _inBox:
                if (box.Picture is { } inside)
                {
                    Picture(inside with { Width = box.Width, Height = box.Height, Turn = box.Turn });
                }

                after.AddRange(box.Blocks.Concat(box.Parts.SelectMany(p => p.Blocks)));
                break;
            case FloatPiece box:
                Draw(box, style, depth);
                break;
        }
    }

    /// <summary>A picture that no program could show: its description takes its place.</summary>
    private void Lost(PicturePiece picture, RtfWriterLooks.Style style)
    {
        if (picture.Alt.Length > 0)
        {
            Run(FlowParts.Plain(Look.Default), style, "[" + picture.Alt + "]");
        }
    }

    private void Run(Look look, RtfWriterLooks.Style style, string text)
    {
        text = DocumentText.Clean(text);
        if (text.Length == 0)
        {
            return;
        }

        look = FlowParts.Plain(look);
        var words = _looks.Difference(look, style);
        if (DocumentText.IsRightToLeft(text))
        {
            words = "\\ltrch\\fcs0" + words + _looks.RightToLeft(look);
        }
        else if (text.Any(c => c is >= '\u2E80' and < '\uD7B0' or >= '\uF900' and < '\uFB00' or >= '\uFE30' and < '\uFE50' or >= '\uFF00' and < '\uFFF0'))
        {
            words += _looks.EastAsian(look);
        }

        if (words.Length > 0)
        {
            _out.Append('{').Append(words).Append(' ');
        }

        RtfWriterLooks.Escape(_out, text);
        _out.Append(words.Length > 0 ? "}" : string.Empty);
    }

    private void Note(NotePiece note, RtfWriterLooks.Style style, int depth)
    {
        if (_aside || _inBox || depth >= MostDepth)
        {
            // Notes can only stand in the text itself; elsewhere the mark stays, and what it says follows it.
            Run(note.Look, style, note.Mark);
            foreach (var paragraph in FlowParts.Paragraphs(note.Blocks, 0))
            {
                Run(paragraph.End, style, " (" + string.Concat(paragraph.Pieces.OfType<TextPiece>().Select(t => t.Text)) + ")");
            }

            return;
        }

        var number = note.AtEnd ? ++_endCount : ++_footCount;
        var own = note.Mark == Numbering.Text(number, note.AtEnd ? _endKind : _footKind);
        _out.Append('{').Append(_looks.Difference(FlowParts.Plain(note.Look), style)).Append(own ? "\\chftn " : " ");
        if (!own)
        {
            RtfWriterLooks.Escape(_out, DocumentText.Clean(note.Mark));
        }

        _out.Append("{\\footnote").Append(note.AtEnd ? "\\ftnalt " : " ");
        _aside = true;
        IReadOnlyList<FlowBlock> blocks = note.Blocks is [.., FlowParagraph] ? note.Blocks : [.. note.Blocks, Small()];
        if (own && blocks[0] is FlowParagraph { Pieces: [TextPiece first, ..] } start && first.Text.StartsWith(note.Mark, StringComparison.Ordinal))
        {
            // The number at the start counts by itself.
            blocks = [start with { Pieces = [new MarkPiece(first.Look), first with { Text = first.Text[note.Mark.Length..] }, .. start.Pieces.Skip(1)] }, .. blocks.Skip(1)];
        }

        Blocks(blocks, "\\par", 0, depth + 1);
        _aside = false;
        _out.Append("}}");
    }

    // Tables.

    private void Table(FlowTable table, int level, int depth)
    {
        var above = new Dictionary<int, FlowCell>();
        for (var i = 0; i < table.Rows.Count; i++)
        {
            _ct.ThrowIfCancellationRequested();
            var row = table.Rows[i];
            var cells = row.Cells.Count > 0 ? row.Cells : [new FlowCell([]) { Columns = Math.Max(1, table.Columns.Count - row.Skip) }];
            var about = Row(table, row, cells, i, above);
            if (level == 1)
            {
                _out.Append(about).Append('\n');
            }

            foreach (var cell in cells)
            {
                var blocks = cell.Covered || cell.Blocks.Count == 0 ? [new FlowParagraph([])] : cell.Blocks[^1] is FlowTable ? [.. cell.Blocks, Small()] : cell.Blocks;
                Blocks(blocks, level == 1 ? "\\cell" : "\\nestcell", level, depth + 1);
            }

            _out.Append(level == 1 ? "\\pard\\plain\\intbl{" : string.Create(CultureInfo.InvariantCulture, $"\\pard\\plain\\intbl\\itap{level}{{\\*\\nesttableprops"));
            _out.Append(about).Append(level == 1 ? "\\row}\n" : "\\nestrow}{\\nonesttables\\par}\n");
        }
    }

    private string Row(FlowTable table, FlowRow row, IReadOnlyList<FlowCell> cells, int at, Dictionary<int, FlowCell> above)
    {
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"\\trowd\\irow{at}\\irowband{at}{(at == table.Rows.Count - 1 ? "\\lastrow" : string.Empty)}{(table.RightToLeft ? "\\rtlrow" : "\\ltrrow")}");
        text.Append(table.Side switch { Side.Center => "\\trqc", Side.Right => "\\trqr", _ => "\\trql" });
        var widths = table.Columns;
        var left = (table.Side is Side.Center or Side.Right ? 0 : Math.Clamp(table.Indent, -1000, 1000)) + widths.Take(row.Skip).Sum();
        text.Append(CultureInfo.InvariantCulture, $"\\trgaph0\\trleft{Twips(left)}");
        if (row.Height > 0)
        {
            text.Append(CultureInfo.InvariantCulture, $"\\trrh{(row.Exact ? -1 : 1) * Math.Max(1, Twips(row.Height))}");
        }

        text.Append(row.Header ? "\\trhdr" : string.Empty).Append(row.KeepTogether ? "\\trkeep" : string.Empty);
        text.Append(CultureInfo.InvariantCulture, $"\\trftsWidth3\\trwWidth{Math.Max(1, Twips(widths.Skip(row.Skip).Sum()))}\\trautofit{(table.Fit ? 1 : 0)}\\trpaddl0\\trpaddr0\\trpaddfl3\\trpaddfr3");
        if (table.Gap > 0)
        {
            var gap = Twips(table.Gap / 2);
            text.Append(CultureInfo.InvariantCulture, $"\\trspdl{gap}\\trspdt{gap}\\trspdb{gap}\\trspdr{gap}\\trspdfl3\\trspdft3\\trspdfb3\\trspdfr3");
        }

        if (table.Float is { } place)
        {
            text.Append(place.AcrossFrom switch { Reference.Page => "\\tphpg", Reference.Margin => "\\tphmrg", _ => "\\tphcol" });
            text.Append(place.DownFrom switch { Reference.Page => "\\tpvpg", Reference.Margin => "\\tpvmrg", _ => "\\tpvpara" });
            text.Append(place.Across switch { null => Signed("\\tposx", "\\tposnegx", Twips(place.X)), Side.Center => "\\tposxc", Side.Right => "\\tposxr", _ => "\\tposxl" });
            text.Append(place.DownFrom == Reference.Paragraph ? Signed("\\tposy", "\\tposnegy", Twips(place.Y))
                : place.Down switch { null => Signed("\\tposy", "\\tposnegy", Twips(place.Y)), Side.Center => "\\tposyc", Side.Right => "\\tposyb", _ => "\\tposyt" });
            text.Append(CultureInfo.InvariantCulture, $"\\tdfrmtxtLeft{Math.Max(0, Twips(place.Away.Left))}\\tdfrmtxtRight{Math.Max(0, Twips(place.Away.Right))}\\tdfrmtxtTop{Math.Max(0, Twips(place.Away.Top))}\\tdfrmtxtBottom{Math.Max(0, Twips(place.Away.Bottom))}");
        }

        var (column, end) = (row.Skip, left);
        var edge = Twips(left);
        foreach (var cell in cells)
        {
            var look = cell.Covered && above.TryGetValue(column, out var start) ? start : cell;
            if (!cell.Covered)
            {
                above[column] = cell;
            }

            var wide = widths.Skip(column).Take(Math.Max(1, cell.Columns)).Sum();
            column += Math.Max(1, cell.Columns);
            end += wide;
            edge = Math.Max(edge + 1, Twips(end));
            text.Append(cell.Covered ? "\\clvmrg" : cell.Rows > 1 ? "\\clvmgf" : string.Empty);
            text.Append(look.TextAt switch { Side.Center => "\\clvertalc", Side.Right => "\\clvertalb", _ => "\\clvertalt" });
            var b = look.Border;
            text.Append(_looks.Line("clbrdrt", b.Top)).Append(_looks.Line("clbrdrl", b.Left)).Append(_looks.Line("clbrdrb", b.Bottom)).Append(_looks.Line("clbrdrr", b.Right));
            text.Append(look.Turn switch { 90 => "\\cltxtbrl", 270 => "\\cltxbtlr", _ => "\\cltxlrtb" });
            if (look.Shade is { Alpha: > 0 } shade)
            {
                text.Append(CultureInfo.InvariantCulture, $"\\clshdng0\\clcbpat{_looks.Color(shade)}");
            }

            // Word has always taken "left" for the top here and the other way round.
            var p = look.Padding;
            text.Append(CultureInfo.InvariantCulture, $"\\clpadt{Math.Max(0, Twips(p.Left))}\\clpadl{Math.Max(0, Twips(p.Top))}\\clpadb{Math.Max(0, Twips(p.Bottom))}\\clpadr{Math.Max(0, Twips(p.Right))}\\clpadft3\\clpadfl3\\clpadfb3\\clpadfr3");
            text.Append(CultureInfo.InvariantCulture, $"\\clftsWidth3\\clwWidth{Math.Max(1, Twips(wide))}\\cellx{edge}");
        }

        return text.ToString();

        static string Signed(string more, string less, int twips) => twips < 0 ? less + (-twips).ToString(CultureInfo.InvariantCulture) : more + Math.Max(1, twips).ToString(CultureInfo.InvariantCulture);
    }
}
