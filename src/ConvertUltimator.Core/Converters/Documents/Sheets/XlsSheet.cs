using System.Buffers.Binary;
using System.Text;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Old;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Sheets;

/// <summary>Something that floats over the cells: what kind it is and the text in it. Its place is in the drawing.</summary>
internal sealed class XlsObject(int kind)
{
    public int Kind => kind;

    public string Text { get; set; } = string.Empty;

    public List<(int At, int Font)> Looks { get; } = [];

    /// <summary>1 left, 2 in the middle, 3 right, 4 on both sides.</summary>
    public int Across { get; set; } = 1;

    public int Upright { get; set; } = 1;

    /// <summary>For charts: the record they start with.</summary>
    public BiffRecord? Chart { get; set; }
}

/// <summary>Reads one sheet of an old Excel file.</summary>
internal sealed class XlsSheet(BiffStream file, Workbook book, WorkSheet sheet, XlsBook all, CancellationToken ct)
{
    private const int MostNested = 8;

    private readonly Dictionary<(int Row, int Column), (byte[] Formula, int Length, bool List)> _together = [];
    private readonly List<(int Row, int Column, int Place, int FromRow, int FromColumn)> _waiting = [];
    private (int Row, int Column)? _last;
    private bool _wantsText;
    private double? _width;

    /// <summary>All drawing records after each other.</summary>
    public MemoryStream Art { get; } = new();

    public List<XlsObject> Objects { get; } = [];

    /// <summary>The sheet is one chart, without cells.</summary>
    public bool IsChart { get; private set; }

    public void Read(BiffRecord start)
    {
        var count = 0;
        for (var next = file.Read(start.Next); next is { } record && record.Id != 0x0A;)
        {
            if (++count % 1000 == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            if (record.Id == 0x809)
            {
                // A chart, or something else that is a whole of its own.
                if (file.Body(record).U16(2) == 0x20 && Objects.Count > 0)
                {
                    Objects[^1].Chart ??= record;
                }

                next = Past(record);
                continue;
            }

            try
            {
                One(record);
            }
            catch (ArgumentException)
            {
                // The rest of the sheet is still worth having.
            }

            next = file.Read(record.Next);
        }

        // Formulas that many cells share can come after the first of them.
        foreach (var (row, column, place, fromRow, fromColumn) in _waiting)
        {
            if (_together.TryGetValue((fromRow, fromColumn), out var shared) && sheet.Find(row) is { } line && place < line.Cells.Count && line.Cells[place].Column == column)
            {
                line.Cells[place] = line.Cells[place] with { Formula = BiffFormula.Read(shared.Formula, shared.Length, row, column, all) is { } formula ? shared.List ? "{" + formula + "}" : formula : null };
            }
        }

        if (_width is { } width)
        {
            sheet.DefaultWidth = CellUnits.Points(width, book.Digit);
        }
    }

    public void ChartSheet(BiffRecord start)
    {
        sheet.Print = sheet.Print with { Landscape = true };
        for (var next = file.Read(start.Next); next is { } record && record.Id != 0x0A; next = record.Id == 0x809 ? Past(record) : file.Read(record.Next))
        {
            if (record.Id is 0x14 or 0x15 or 0x26 or 0x27 or 0x28 or 0x29 or 0xA1)
            {
                One(record);
            }
        }

        IsChart = true;
    }

    private BiffRecord? Past(BiffRecord start)
    {
        var depth = 1;
        for (var next = file.Read(start.Next); next is { } record; next = file.Read(record.Next))
        {
            depth += record.Id == 0x809 ? 1 : record.Id == 0x0A ? -1 : 0;
            if (depth == 0)
            {
                return file.Read(record.Next);
            }

            if (depth > MostNested)
            {
                break;
            }
        }

        return null;
    }

    private void One(BiffRecord record)
    {
        var body = file.Body(record);
        _drawing = record.Id is 0xEC or 0x5D or 0x1B6 || (_drawing && record.Id == BiffStream.Continue);
        switch (record.Id)
        {
            // Excel hides more of the drawing behind objects and their text.
            case BiffStream.Continue when _drawing && record.At > _read:
                Art.Write(body);
                break;
            case 0x208 when body.Length >= 16:
                var line = sheet.Row(Row(body));
                var (height, flags) = (body.U16(6), body.U32(12));
                line.Height = (height & 0x8000) != 0 ? null : Math.Min(409.5f, height / 20f);
                line.Hidden = (flags & 0x20) != 0;
                line.Style = (flags & 0x80) != 0 ? all.StyleAt((int)(flags >> 16 & 0xFFF)) : -1;
                break;
            case 0x7D when body.Length >= 10:
                int first = body.U16(0), last = Math.Min(body.U16(2), (ushort)255);
                sheet.Columns.Add(new ColumnRun(first, last, CellUnits.Points(body.U16(4) / 256d, book.Digit), (body.U16(8) & 1) != 0, all.StyleAt(body.U16(6))));
                break;
            case 0x55 when _width is null:
                sheet.DefaultWidth = CellUnits.DefaultPoints(body.U16(0), book.Digit);
                break;
            case 0x99 when body.Length >= 2:
                _width = body.U16(0) / 256d;
                break;
            case 0x225 when body.Length >= 4:
                sheet.FixedHeight = (body.U16(0) & 1) != 0;
                sheet.RowsHidden = (body.U16(0) & 2) != 0;
                sheet.DefaultHeight = Math.Min(409.5f, body.U16(2) / 20f);
                break;
            case 0x203 when body.Length >= 14:
                Number(body, body.U16(2), body.U16(4), BinaryPrimitives.ReadDoubleLittleEndian(body[6..]));
                break;
            case 0x27E when body.Length >= 10:
                Number(body, body.U16(2), body.U16(4), Packed(body.U32(6)));
                break;
            case 0xBD:
                for (var i = 0; 4 + (i * 6) + 6 <= body.Length - 2; i++)
                {
                    Number(body, body.U16(2) + i, body.U16(4 + (i * 6)), Packed(body.U32(6 + (i * 6))));
                }

                break;
            case 0xFD when body.Length >= 10:
                Text(body, all.SharedText(body.U32(6)));
                break;
            case 0x204 or 0xD6 when body.Length >= 8:
                var looks = new List<(int At, int Font)>();
                string words;
                if (all.IsOld)
                {
                    words = all.Letters.GetString(body.Part(8, body.U16(6)));
                    if (record.Id == 0xD6)
                    {
                        var at = 8 + body.U16(6);
                        for (var i = 0; i < body.U8(at) && at + 3 + (i * 2) <= body.Length; i++)
                        {
                            looks.Add((body.U8(at + 1 + (i * 2)), body.U8(at + 2 + (i * 2))));
                        }
                    }
                }
                else
                {
                    words = file.Text(record, 6).Words(true, looks);
                }

                Text(body, all.Rich(words, looks));
                break;
            case 0x201 when body.Length >= 6:
                Set(Row(body), new SheetCell(body.U16(2), all.StyleAt(body.U16(4))));
                break;
            case 0xBE:
                for (var i = 0; 4 + (i * 2) + 2 <= body.Length - 2; i++)
                {
                    Set(Row(body), new SheetCell(body.U16(2) + i, all.StyleAt(body.U16(4 + (i * 2)))));
                }

                break;
            case 0x205 when body.Length >= 8:
                Set(Row(body), body.U8(7) == 0 ? new SheetCell(body.U16(2), all.StyleAt(body.U16(4)), CellKind.Flag, body.U8(6) != 0 ? 1 : 0)
                    : new SheetCell(body.U16(2), all.StyleAt(body.U16(4)), CellKind.Error, Content: BiffFormula.Error(body.U8(6))));
                break;
            case 0x06 or 0x206 or 0x406 when body.Length >= 20:
                Formula(body);
                break;
            case 0x207 when _wantsText && _last is { } target:
                Result(target, all.IsOld ? all.Letters.GetString(body.Part(2, body.U16(0))) : file.Text(record).Words(true));
                _wantsText = false;
                break;
            case 0x4BC when _last is { } owner && body.Length > 10:
                _together[owner] = (body[10..].ToArray(), body.U16(8), false);
                break;
            case 0x221 when _last is { } list && body.Length > 14:
                // One formula for many cells can't be kept in one of them.
                if (body.U16(0) == body.U16(2) && body.U8(4) == body.U8(5))
                {
                    _together[list] = (body[14..].ToArray(), body.U16(12), true);
                }

                break;
            case 0xE5:
                for (var i = 0; i < Math.Min((int)body.U16(0), (body.Length - 2) / 8); i++)
                {
                    sheet.Merges.Add(new CellArea(body.U16(2 + (i * 8)), body.U16(6 + (i * 8)), body.U16(4 + (i * 8)), body.U16(8 + (i * 8))));
                }

                break;
            case 0x23E:
                sheet.Gridlines = (body.U16(0) & 2) != 0;
                sheet.ShowZeros = (body.U16(0) & 0x10) != 0;
                sheet.RightToLeft = (body.U16(0) & 0x40) != 0;
                _frozen = (body.U16(0) & 8) != 0;
                break;
            case 0x41 when _frozen:
                (sheet.FrozenColumns, sheet.FrozenRows) = (body.U16(0), body.U16(2));
                break;
            case 0x862 when body.Length >= 20 && (body.U32(16) & 0x7F) is >= 8 and < 64 and var tab:
                sheet.Tab = all.ColorAt((int)tab);
                break;
            case 0x1B8 when body.Length >= 32:
                Link(body);
                break;
            case 0x1B0 when !all.IsOld:
                _areas = [.. Enumerable.Range(0, Math.Min((int)body.U16(12), (body.Length - 14) / 8)).Select(i => Area(file.Body(record), 14 + (i * 8)))];
                break;
            case 0x1B1 when _areas.Count > 0:
                Condition(body);
                break;
            case 0xEC:
                Art.Write(body);
                break;
            case 0x5D:
                Objects.Add(new XlsObject(body.U16(4)));
                break;
            case 0x1B6 when !all.IsOld && Objects.Count > 0:
                Words(record, body);
                break;
            default:
                Print(record, body);
                break;
        }
    }

    private bool _frozen;
    private bool _drawing;

    /// <summary>Up to where text has taken the records that continue it.</summary>
    private int _read;
    private List<CellArea> _areas = [];

    private static CellArea Area(ReadOnlySpan<byte> body, int at) => new(body.U16(at), body.U16(at + 4), body.U16(at + 2), body.U16(at + 6));

    private static int Row(ReadOnlySpan<byte> body) => body.U16(0);

    private void Set(int row, SheetCell cell)
    {
        all.Count();
        sheet.Row(row).Set(cell);
    }

    private void Number(ReadOnlySpan<byte> body, int column, int style, double value) =>
        Set(Row(body), double.IsFinite(value) ? new SheetCell(column, all.StyleAt(style), CellKind.Number, value) : new SheetCell(column, all.StyleAt(style), CellKind.Error, Content: "#NUM!"));

    private void Text(ReadOnlySpan<byte> body, object text) => Set(Row(body), new SheetCell(body.U16(2), all.StyleAt(body.U16(4)), text is "" ? CellKind.Empty : CellKind.Text, Content: text));

    /// <summary>Numbers in half the room: whole ones, or the upper half of an ordinary one, and maybe a hundred times too large.</summary>
    private static double Packed(uint value)
    {
        var number = (value & 2) != 0 ? (int)value >> 2 : BitConverter.Int64BitsToDouble((long)(value & 0xFFFFFFFC) << 32);
        return (value & 1) != 0 ? number / 100 : number;
    }

    private void Formula(ReadOnlySpan<byte> body)
    {
        int row = Row(body), column = body.U16(2), length = body.U16(20);
        var style = all.StyleAt(body.U16(4));
        _last = (row, column);
        _wantsText = false;
        SheetCell cell;
        if (body.U16(12) != 0xFFFF)
        {
            var number = BinaryPrimitives.ReadDoubleLittleEndian(body[6..]);
            cell = double.IsFinite(number) ? new SheetCell(column, style, CellKind.Number, number) : new SheetCell(column, style);
        }
        else
        {
            cell = body.U8(6) switch
            {
                1 => new SheetCell(column, style, CellKind.Flag, body.U8(8) != 0 ? 1 : 0),
                2 => new SheetCell(column, style, CellKind.Error, Content: BiffFormula.Error(body.U8(8))),
                _ => new SheetCell(column, style, CellKind.Text, Content: string.Empty),
            };
            _wantsText = body.U8(6) == 0;
        }

        var formula = body.Part(22, body.Length);
        var shared = length == 5 && formula.U8(0) == 1;
        Set(row, cell with { Formula = shared ? null : BiffFormula.Read(formula, length, row, column, all) });
        if (shared)
        {
            _waiting.Add((row, column, sheet.Row(row).Find(column), formula.U16(1), formula.U16(3)));
        }
    }

    private void Result((int Row, int Column) target, string text)
    {
        var line = sheet.Row(target.Row);
        if (line.Find(target.Column) is var at and >= 0)
        {
            line.Cells[at] = line.Cells[at] with { Content = text.Replace("\r\n", "\n", StringComparison.Ordinal) };
        }
    }

    private void Link(ReadOnlySpan<byte> body)
    {
        var area = Area(body, 0);
        var flags = body.U32(28);
        var at = 32;
        string? target = null, place = null;
        if ((flags & 0x10) != 0)
        {
            Read(body);
        }

        if ((flags & 0x80) != 0)
        {
            Read(body);
        }

        if ((flags & 0x101) == 0x101)
        {
            target = Read(body);
        }
        else if ((flags & 1) != 0)
        {
            var kind = body.U32(at);
            at += 16;
            if (kind == 0x79EAC9E0)
            {
                var size = (int)Math.Min(body.U32(at), 8192);
                target = End(Encoding.Unicode.GetString(body.Part(at + 4, size)));
                at += 4 + size;
            }
            else if (kind == 0x303)
            {
                var up = Math.Min((int)body.U16(at), 100);
                var size = (int)Math.Min(body.U32(at + 2), 8192);
                target = End(all.Letters.GetString(body.Part(at + 6, size)));
                at += 6 + size + 24;
                var more = (int)Math.Min(body.U32(at), 8192);
                target = more > 6 ? End(Encoding.Unicode.GetString(body.Part(at + 10, more - 6))) : target;
                target = string.Concat(Enumerable.Repeat("../", up)) + target.Replace('\\', '/');
                at += 4 + more;
            }
        }

        if ((flags & 8) != 0)
        {
            place = Read(body);
        }

        if (target is { Length: > 0 } || place is { Length: > 0 })
        {
            sheet.Links.Add((area, target + (place is { Length: > 0 } ? "#" + place : string.Empty)));
        }

        string Read(ReadOnlySpan<byte> bytes)
        {
            var count = (int)Math.Min(bytes.U32(at), 8192);
            var text = End(Encoding.Unicode.GetString(bytes.Part(at + 4, count * 2)));
            at += 4 + (count * 2);
            return text;
        }

        static string End(string text) => text.IndexOf('\0') is var end and >= 0 ? text[..end] : text;
    }

    /// <summary>The text of a box: its settings are in this record, its letters and looks in the next two.</summary>
    private void Words(BiffRecord record, ReadOnlySpan<byte> body)
    {
        var target = Objects[^1];
        target.Across = body.U16(0) >> 1 & 7;
        target.Upright = body.U16(0) >> 4 & 7;
        int count = body.U16(10), runs = body.U16(12);
        if (count == 0 || file.Read(record.Next) is not { Id: BiffStream.Continue } letters)
        {
            return;
        }

        var parts = new List<(int At, int End)>();
        var text = new StringBuilder();
        BiffRecord? next = letters;
        while (text.Length < count && next is { Id: BiffStream.Continue } part)
        {
            var own = file.Body(part);
            var wide = (own.U8(0) & 1) != 0;
            var now = Math.Min(count - text.Length, wide ? (part.Length - 1) / 2 : part.Length - 1);
            if (now <= 0)
            {
                break;
            }

            text.Append((wide ? Encoding.Unicode : Encoding.Latin1).GetString(own.Part(1, wide ? now * 2 : now)));
            _read = part.At;
            next = file.Read(part.Next);
        }

        target.Text = text.ToString().Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        if (next is { Id: BiffStream.Continue } looks)
        {
            var own = file.Body(looks);
            _read = looks.At;
            for (var i = 0; i + 8 <= Math.Min(runs, own.Length); i += 8)
            {
                target.Looks.Add((own.U16(i), own.U16(i + 2)));
            }
        }
    }

    /// <summary>Conditional formatting: compares the cell or calculates a formula.</summary>
    private void Condition(ReadOnlySpan<byte> body)
    {
        int first = body.U16(2), second = body.U16(4);
        var flags = body.U32(6);
        var at = 12;
        var patch = new StylePatch();
        if ((flags & 0x02000000) != 0)
        {
            // A number format, which Excel 2007 writes here.
            at += (body.U16(10) & 1) != 0 ? body.U16(at) : 2;
        }

        if ((flags & 0x04000000) != 0)
        {
            var (style, marks) = (body.U32(at + 68), body.U32(at + 88));
            var color = body.I32(at + 80);
            patch = patch with
            {
                Italic = (marks & 2) == 0 ? (style & 2) != 0 : null,
                Bold = (marks & 2) == 0 ? body.U16(at + 72) >= 600 : null,
                Strike = (marks & 0x80) == 0 ? (style & 0x80) != 0 : null,
                Underline = body.U32(at + 96) == 0 ? body.U8(at + 76) != 0 : null,
                Color = color is >= 0 and < 64 ? all.ColorAt(color) : null,
            };
            at += 118;
        }

        at += (flags & 0x08000000) != 0 ? 8 : 0;
        if ((flags & 0x10000000) != 0)
        {
            uint kinds = body.U16(at), sides = body.U16(at + 2), ends = body.U32(at + 4);
            patch = patch with
            {
                Left = (flags & 0x400) == 0 ? all.LineAt(kinds & 15, sides & 0x7F) : null,
                Right = (flags & 0x800) == 0 ? all.LineAt(kinds >> 4 & 15, sides >> 7 & 0x7F) : null,
                Top = (flags & 0x1000) == 0 ? all.LineAt(kinds >> 8 & 15, ends & 0x7F) : null,
                Bottom = (flags & 0x2000) == 0 ? all.LineAt(kinds >> 12 & 15, ends >> 7 & 0x7F) : null,
            };
            at += 8;
        }

        if ((flags & 0x20000000) != 0)
        {
            int pattern = body.U16(at) >> 10, front = body.U16(at + 2) & 0x7F, back = body.U16(at + 2) >> 7 & 0x7F;

            // A full fill has its colour in the background here.
            patch = patch with { Fill = (flags & 0x10000) != 0 || pattern <= 1 ? all.ColorAt((flags & 0x40000) == 0 ? back : front) : all.FillAt(pattern, front, back) };
            at += 4;
        }

        at += (flags & 0x40000000) != 0 ? 2 : 0;
        var (row, column) = (_areas.Min(a => a.Row), _areas.Min(a => a.Column));
        var formulas = new List<string>();
        foreach (var length in (int[])[first, second])
        {
            if (length > 0 && BiffFormula.Read(body.Part(at, length), length, row, column, all) is { } formula)
            {
                formulas.Add(formula);
            }

            at += length;
        }

        if (formulas.Count == 0)
        {
            return;
        }

        sheet.Rules.Add(new Rule(body.U8(0) == 1 ? RuleKind.Compare : RuleKind.Formula, [.. _areas], sheet.Rules.Count + 1)
        {
            Patch = patch,
            Stop = true,
            Formulas = formulas,
            Operator = body.U8(1) switch { 1 => "between", 2 => "notBetween", 3 => "equal", 4 => "notEqual", 5 => "greaterThan", 6 => "lessThan", 7 => "greaterThanOrEqual", 8 => "lessThanOrEqual", _ => string.Empty },
        });
    }

    private void Print(BiffRecord record, ReadOnlySpan<byte> body)
    {
        var print = sheet.Print;
        sheet.Print = record.Id switch
        {
            0x14 => print with { Header = Line(record, body) },
            0x15 => print with { Footer = Line(record, body) },
            0x26 => print with { Left = Inches(body, 0) },
            0x27 => print with { Right = Inches(body, 0) },
            0x28 => print with { Top = Inches(body, 0) },
            0x29 => print with { Bottom = Inches(body, 0) },
            0x83 => print with { CenterAcross = body.U16(0) == 1 },
            0x84 => print with { CenterDown = body.U16(0) == 1 },
            0x2A => print with { Headings = body.U16(0) == 1 },
            0x2B => print with { Gridlines = body.U16(0) == 1 },
            0x81 => print with { Fit = (body.U16(0) & 0x100) != 0 },
            0x1B => print with { RowBreaks = Breaks(body) },
            0x1A => print with { ColumnBreaks = Breaks(body) },
            0xA1 when body.Length >= 32 => Setup(body, print),
            _ => print,
        };

        string? Line(BiffRecord own, ReadOnlySpan<byte> bytes) => own.Length == 0 ? null : all.IsOld ? all.Letters.GetString(bytes.Part(1, bytes.U8(0))) : file.Text(own).Words(true);

        int[] Breaks(ReadOnlySpan<byte> bytes)
        {
            var size = all.IsOld ? 2 : 6;
            var places = new List<int>();
            for (var i = 0; i < Math.Min((int)bytes.U16(0), (bytes.Length - 2) / size); i++)
            {
                places.Add(bytes.U16(2 + (i * size)));
            }

            return [.. places.Where(p => p > 0).Distinct().Order()];
        }
    }

    private static float Inches(ReadOnlySpan<byte> body, int at) => at + 8 <= body.Length && BinaryPrimitives.ReadDoubleLittleEndian(body[at..]) is var inches && double.IsFinite(inches) ? (float)Math.Clamp(inches * 72, 0, 2000) : 54;

    private static PrintSettings Setup(ReadOnlySpan<byte> body, PrintSettings print)
    {
        var flags = body.U16(10);
        print = print with
        {
            FitWide = body.U16(6),
            FitTall = body.U16(8),
            OverFirst = (flags & 1) != 0,
            FirstPage = (flags & 0x80) != 0 ? body.I16(4) : null,
            HeaderAt = Inches(body, 16),
            FooterAt = Inches(body, 24),
        };
        if ((flags & 4) != 0)
        {
            // No printer was ever asked, so the rest means nothing.
            return print;
        }

        var paper = PaperSizes.Get(body.U16(0));
        return print with
        {
            Width = paper?.Width ?? print.Width,
            Height = paper?.Height ?? print.Height,
            Landscape = (flags & 0x42) == 0,
            DirectionKnown = (flags & 0x40) == 0,
            Scale = body.U16(2) is >= 10 and <= 400 and var scale ? scale / 100f : 1,
        };
    }
}
