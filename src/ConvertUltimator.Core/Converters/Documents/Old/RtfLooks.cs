using ConvertUltimator.Core.Converters.Documents.Layout;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Old;

/// <summary>What the words of RTF change in the look of letters, paragraphs, rows and sections.</summary>
internal static class RtfLooks
{
    /// <param name="on">False for \b0 and the like.</param>
    /// <param name="usual">It counts for letters that run from left to right.</param>
    /// <param name="bi">It counts for Arabic, Urdu, Hebrew and the like.</param>
    /// <returns>Whether the word was one for letters.</returns>
    public static bool Letter(LetterState state, RtfTables tables, string word, int number, bool on, bool usual, bool bi)
    {
        switch (word)
        {
            case "f":
                if (tables.FontName(number) is { } font)
                {
                    state.Font = usual ? font : state.Font;
                    state.BiFont = bi ? font : state.BiFont;
                }

                return true;
            case "fs":
                if (number > 0)
                {
                    state.Size = usual ? number : state.Size;
                    state.BiSize = bi ? number : state.BiSize;
                }

                return true;
            case "b":
                state.Bold = usual ? on : state.Bold;
                state.BiBold = bi ? on : state.BiBold;
                return true;
            case "i":
                state.Italic = usual ? on : state.Italic;
                state.BiItalic = bi ? on : state.BiItalic;
                return true;
            case "cf":
                state.Color = tables.Color(number);
                return true;
            case "ul" or "ulw" or "uld" or "uldb" or "uldash" or "uldashd" or "uldashdd" or "ulhwave" or "ulldash" or "ulth" or "ulthd" or "ulthdash" or "ulthdashd" or "ulthdashdd" or "ulthldash" or "ululdbwave" or "ulwave":
                state.Underline = on;
                return true;
            case "ulnone":
                state.Underline = false;
                return true;
            case "strike" or "striked":
                state.Strike = on;
                return true;
            case "caps":
                state.Caps = on;
                return true;
            case "scaps":
                state.SmallCaps = on;
                return true;
            case "v":
                state.Hidden = on;
                return true;
            case "deleted":
                state.Deleted = on;
                return true;
            case "super":
                state.Script = on ? Script.Super : Script.None;
                return true;
            case "sub":
                state.Script = on ? Script.Sub : Script.None;
                return true;
            case "nosupersub":
                state.Script = Script.None;
                return true;
            case "up":
                state.Rise = Math.Clamp(on && number == 0 ? 6 : number, -3000, 3000);
                return true;
            case "dn":
                state.Rise = -Math.Clamp(on && number == 0 ? 6 : number, -3000, 3000);
                return true;
            case "expnd":
                state.Spacing = Math.Clamp(number, -1000, 1000) * 5;
                return true;
            case "expndtw":
                state.Spacing = Math.Clamp(number, -31680, 31680);
                return true;
            case "charscalex":
                state.Stretch = number is > 0 and <= 600 ? number : 100;
                return true;
            case "highlight":
                state.Highlight = tables.Color(number);
                return true;
            default:
                return false;
        }
    }

    public static bool Paragraph(ParagraphState state, string word, int number, bool on)
    {
        switch (word)
        {
            case "ql":
                state.Side = Side.Left;
                return true;
            case "qr":
                state.Side = Side.Right;
                return true;
            case "qc":
                state.Side = Side.Center;
                return true;
            case "qj" or "qd" or "qk" or "qt":
                state.Side = Side.Justify;
                return true;
            case "li" or "lin":
                state.Start = number;
                return true;
            case "ri" or "rin":
                state.End = number;
                return true;
            case "fi":
                state.First = number;
                return true;
            case "sb":
                state.Before = number;
                return true;
            case "sa":
                state.After = number;
                return true;
            case "sbauto":
                state.AutoBefore = on;
                return true;
            case "saauto":
                state.AutoAfter = on;
                return true;
            case "sl":
                (state.Line, state.Multiple) = number == 0 ? (240, true) : (number, false);
                return true;
            case "slmult":
                if (on && !state.Multiple)
                {
                    (state.Line, state.Multiple) = (Math.Abs(state.Line), true);
                }

                return true;
            case "keep":
                state.KeepTogether = on;
                return true;
            case "keepn":
                state.KeepWithNext = on;
                return true;
            case "pagebb":
                state.NewPage = on;
                return true;
            case "widctlpar":
                state.NoLonelyLines = on;
                return true;
            case "nowidctlpar":
                state.NoLonelyLines = false;
                return true;
            case "contextualspace":
                state.Snug = on;
                return true;
            case "outlinelevel":
                state.Outline = number;
                return true;
            case "rtlpar":
                state.RightToLeft = true;
                return true;
            case "ltrpar":
                state.RightToLeft = false;
                return true;
            case "intbl":
                state.InTable = on;
                return true;
            case "itap":
                state.Depth = Math.Clamp(number, 0, 100);
                return true;
            case "ls":
                state.List = Math.Max(0, number);
                return true;
            case "ilvl":
                state.Level = Math.Clamp(number, 0, 8);
                return true;
            case "s":
                state.Style = number;
                return true;
            case "phmrg":
                Placed(state).AcrossFrom = Reference.Margin;
                return true;
            case "phpg":
                Placed(state).AcrossFrom = Reference.Page;
                return true;
            case "phcol":
                Placed(state).AcrossFrom = Reference.Column;
                return true;
            case "pvmrg":
                Placed(state).DownFrom = Reference.Margin;
                return true;
            case "pvpg":
                Placed(state).DownFrom = Reference.Page;
                return true;
            case "pvpara":
                Placed(state).DownFrom = Reference.Paragraph;
                return true;
            case "absw":
                Placed(state).Width = Math.Clamp(number, 0, 31680);
                return true;
            case "absh":
                Placed(state).Height = Math.Clamp(number, -31680, 31680);
                return true;
            case "dfrmtxtx" or "dxfrtext":
                Placed(state).AwayX = Math.Clamp(number, 0, 31680);
                return true;
            case "dfrmtxty":
                Placed(state).AwayY = Math.Clamp(number, 0, 31680);
                return true;
            case "nowrap":
                Placed(state).NoWrap = on;
                return true;
            case "dropcapli":
                state.InFrame().DropLines = Math.Clamp(number, 0, 10);
                return true;
        }

        if (word.StartsWith("pos", StringComparison.Ordinal) && Place(word[3..], number) is var (isDown, at))
        {
            _ = isDown ? Placed(state).Y = at : Placed(state).X = at;
            return true;
        }

        return false;
    }

    private static FrameState Placed(ParagraphState state)
    {
        var frame = state.InFrame();
        frame.Placed = true;
        return frame;
    }

    /// <summary>The place that words such as posxc, tposy or posnegx end with.</summary>
    private static (bool IsDown, int At)? Place(string end, int number) => end switch
    {
        "x" or "negx" => (false, number == 0 ? 1 : Math.Clamp(number, -31680, 31680)),
        "xl" => (false, 0),
        "xc" => (false, -4),
        "xr" => (false, -8),
        "xi" => (false, -12),
        "xo" => (false, -16),
        "y" or "negy" => (true, number == 0 ? 1 : Math.Clamp(number, -31680, 31680)),
        "yt" => (true, -4),
        "yc" => (true, -8),
        "yb" => (true, -12),
        "yin" => (true, -16),
        "yout" => (true, -20),
        "yil" => (true, 0),
        _ => null,
    };

    public static bool Row(RowState state, string word, int number, bool on)
    {
        switch (word)
        {
            case "trleft":
                state.Left = Math.Clamp(number, -31680, 31680);
                return true;
            case "tblind":
                state.TextAt = Math.Clamp(number, -31680, 31680);
                return true;
            case "tblindtype":
                // Other programs and older tables only have trleft right.
                state.TextAt = number == 3 ? state.TextAt : null;
                return true;
            case "trgaph":
                state.Gap = Math.Clamp(number, 0, 3000);
                return true;
            case "trrh":
                state.Height = Math.Clamp(number, -31680, 31680);
                return true;
            case "trhdr":
                state.Header = on;
                return true;
            case "trkeep":
                state.KeepTogether = on;
                return true;
            case "trql":
                state.Side = Side.Left;
                return true;
            case "trqc":
                state.Side = Side.Center;
                return true;
            case "trqr":
                state.Side = Side.Right;
                return true;
            case "rtlrow":
                state.RightToLeft = true;
                return true;
            case "ltrrow":
                state.RightToLeft = false;
                return true;
            case "trautofit":
                state.Fit = on;
                return true;
            case "trpaddl":
                state.Padding[0] = Math.Clamp(number, 0, 3000);
                return true;
            case "trpaddt":
                state.Padding[1] = Math.Clamp(number, 0, 3000);
                return true;
            case "trpaddr":
                state.Padding[2] = Math.Clamp(number, 0, 3000);
                return true;
            case "trpaddb":
                state.Padding[3] = Math.Clamp(number, 0, 3000);
                return true;
            case "tphmrg":
                Placed(state).AcrossFrom = Reference.Margin;
                return true;
            case "tphpg":
                Placed(state).AcrossFrom = Reference.Page;
                return true;
            case "tphcol":
                Placed(state).AcrossFrom = Reference.Column;
                return true;
            case "tpvmrg":
                Placed(state).DownFrom = Reference.Margin;
                return true;
            case "tpvpg":
                Placed(state).DownFrom = Reference.Page;
                return true;
            case "tpvpara":
                Placed(state).DownFrom = Reference.Paragraph;
                return true;
            case "tdfrmtxtLeft" or "tdfrmtxtRight":
                Placed(state).AwayX = Math.Clamp(number, 0, 31680);
                return true;
            case "tdfrmtxtTop" or "tdfrmtxtBottom":
                Placed(state).AwayY = Math.Clamp(number, 0, 31680);
                return true;
        }

        if (word.StartsWith("tpos", StringComparison.Ordinal) && Place(word[4..], number) is var (isDown, at))
        {
            _ = isDown ? Placed(state).Y = at : Placed(state).X = at;
            return true;
        }

        return false;
    }

    private static FrameState Placed(RowState state)
    {
        var frame = state.InFrame();
        frame.Placed = true;
        return frame;
    }

    public static bool Cell(CellState state, string word, int number)
    {
        switch (word)
        {
            case "clmgf":
                state.Across = Merge.First;
                return true;
            case "clmrg":
                state.Across = Merge.More;
                return true;
            case "clvmgf":
                state.Down = Merge.First;
                return true;
            case "clvmrg":
                state.Down = Merge.More;
                return true;
            case "clvertalt":
                state.TextAt = Side.Left;
                return true;
            case "clvertalc":
                state.TextAt = Side.Center;
                return true;
            case "clvertalb":
                state.TextAt = Side.Right;
                return true;
            case "cltxbtlr":
                state.Turn = 270;
                return true;
            case "cltxtbrl" or "cltxtbrlv":
                state.Turn = 90;
                return true;

            // Word mixes up left and top here, and every other program does as Word does.
            case "clpadt":
                state.Padding[0] = Math.Clamp(number, 0, 3000);
                return true;
            case "clpadl":
                state.Padding[1] = Math.Clamp(number, 0, 3000);
                return true;
            case "clpadr":
                state.Padding[2] = Math.Clamp(number, 0, 3000);
                return true;
            case "clpadb":
                state.Padding[3] = Math.Clamp(number, 0, 3000);
                return true;
            default:
                return false;
        }
    }

    public static bool Section(SectionState state, string word, int number, bool on)
    {
        switch (word)
        {
            case "sbknone":
                state.Start = SectionStart.SamePage;
                return true;
            case "sbkcol":
                state.Start = SectionStart.NewColumn;
                return true;
            case "sbkpage":
                state.Start = SectionStart.NewPage;
                return true;
            case "sbkeven":
                state.Start = SectionStart.EvenPage;
                return true;
            case "sbkodd":
                state.Start = SectionStart.OddPage;
                return true;
            case "pgwsxn" or "paperw":
                state.PageWidth = number > 0 ? number : state.PageWidth;
                return true;
            case "pghsxn" or "paperh":
                state.PageHeight = number > 0 ? number : state.PageHeight;
                return true;
            case "marglsxn" or "margl":
                state.Left = number;
                return true;
            case "margrsxn" or "margr":
                state.Right = number;
                return true;
            case "margtsxn" or "margt":
                state.Top = number;
                return true;
            case "margbsxn" or "margb":
                state.Bottom = number;
                return true;
            case "guttersxn" or "gutter":
                state.Gutter = Math.Clamp(number, 0, 31680);
                return true;
            case "headery":
                state.HeaderAt = number;
                return true;
            case "footery":
                state.FooterAt = number;
                return true;
            case "titlepg":
                state.FirstIsDifferent = on;
                return true;
            case "cols":
                state.Columns = Math.Clamp(number, 1, 45);
                return true;
            case "colsx":
                state.ColumnGap = Math.Clamp(number, 0, 31680);
                return true;
            case "linebetcol":
                state.ColumnLine = on;
                return true;
            case "rtlsect":
                state.RightToLeft = true;
                return true;
            case "ltrsect":
                state.RightToLeft = false;
                return true;
            case "pgnstarts" or "pgnstart":
                state.FirstNumber = Math.Max(0, number);
                state.Restart |= word == "pgnstart";
                return true;
            case "pgnrestart":
                state.Restart = true;
                return true;
            case "pgncont":
                state.Restart = false;
                return true;
            case "pgndec":
                state.Numbers = NumberKind.Decimal;
                return true;
            case "pgnucrm":
                state.Numbers = NumberKind.UpperRoman;
                return true;
            case "pgnlcrm":
                state.Numbers = NumberKind.LowerRoman;
                return true;
            case "pgnucltr":
                state.Numbers = NumberKind.UpperLetter;
                return true;
            case "pgnlcltr":
                state.Numbers = NumberKind.LowerLetter;
                return true;
            case "ftnrstcont" or "sftnrstcont":
                state.NotesRestart = false;
                return true;
            case "ftnrestart" or "sftnrestart":
                state.NotesRestart = true;
                return true;
        }

        var name = word.StartsWith('s') ? word[1..] : word;
        if (name.StartsWith("ftnn", StringComparison.Ordinal) && Kind(name[4..]) is { } foot)
        {
            state.NoteKind = foot;
            return true;
        }

        if (name.StartsWith("aftnn", StringComparison.Ordinal) && Kind(name[5..]) is { } end)
        {
            state.EndNoteKind = end;
            return true;
        }

        return false;
    }

    private static NumberKind? Kind(string end) => end switch
    {
        "ar" => NumberKind.Decimal,
        "alc" => NumberKind.LowerLetter,
        "auc" => NumberKind.UpperLetter,
        "rlc" => NumberKind.LowerRoman,
        "ruc" => NumberKind.UpperRoman,
        _ => null,
    };
}

/// <summary>A shade is made of a colour behind, one in front and how much of that shows.</summary>
internal record struct RtfShade(SKColor? Back, SKColor? Front, int Part)
{
    /// <summary>Part is in hundredths of a percent.</summary>
    public readonly SKColor? Color => Part <= 0 ? Back : DocValues.Mix(Front ?? SKColors.Black, Back ?? SKColors.White, Math.Min(Part, 10_000) / 10);
}

/// <summary>A line while its words come in, one after the other.</summary>
internal sealed class RtfEdge
{
    private Action<Edge>? _target;
    private string _kind = "";
    private int _width;
    private int _space;
    private SKColor? _color;

    public void Begin(Action<Edge>? target) => (_target, _kind, _width, _space, _color) = (target, "", 10, 0, null);

    public bool Word(string word, int number, RtfTables tables)
    {
        if (!word.StartsWith("br", StringComparison.Ordinal))
        {
            return false;
        }

        switch (word)
        {
            case "brdrw":
                _width = Math.Clamp(number, 0, 640);
                break;
            case "brsp":
                _space = Math.Clamp(number, 0, 1000);
                break;
            case "brdrcf":
                _color = tables.Color(number);
                break;
            case "brdrsh" or "brdrframe":
                break;
            default:
                if (!word.StartsWith("brdr", StringComparison.Ordinal))
                {
                    return false;
                }

                _kind = word[4..];
                break;
        }

        if (_kind.Length > 0 && _target is not null)
        {
            _target(Edge());
        }

        return true;
    }

    private Edge Edge()
    {
        var space = _space / 20f;
        if (_kind is "none" or "nil" or "tbl")
        {
            return Layout.Edge.None with { Space = space };
        }

        var kind = _kind switch
        {
            "db" or "triple" or "wavydb" => EdgeKind.Double,
            "dot" => EdgeKind.Dotted,
            _ when _kind.StartsWith("tnth", StringComparison.Ordinal) || _kind.StartsWith("thtn", StringComparison.Ordinal) => EdgeKind.Double,
            _ when _kind.StartsWith("dash", StringComparison.Ordinal) => EdgeKind.Dashed,
            _ => EdgeKind.Solid,
        };
        var width = Math.Max(_kind == "hair" ? 1 : 5, _width) / 20f * (_kind == "th" ? 2 : 1);
        return new Edge(Math.Min(kind == EdgeKind.Double ? width * 3 : width, 31), _color ?? SKColors.Black, kind, space);
    }
}
