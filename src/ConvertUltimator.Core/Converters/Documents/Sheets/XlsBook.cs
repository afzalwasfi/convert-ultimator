using System.Text;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Layout.Charts;
using ConvertUltimator.Core.Converters.Documents.Office;
using ConvertUltimator.Core.Converters.Documents.Old;
using SkiaSharp;
using CompoundFile = ConvertUltimator.Core.Converters.Documents.Old.CompoundFile;

namespace ConvertUltimator.Core.Converters.Documents.Sheets;

/// <summary>Reads the workbooks of Excel 5 to 2003. Formulas keep the result Excel stored.</summary>
internal sealed class XlsBook : IBiffNames
{
    private const string Damaged = "This Excel workbook is damaged and can't be read.";
    private const int MostCells = 20_000_000;
    private const int MostStrings = 5_000_000;

    /// <summary>The style that cells have when nothing is said; the ones before it are for named styles.</summary>
    private const int UsualStyle = 15;

    private readonly BiffStream _file;
    private readonly CancellationToken _ct;
    private readonly Workbook _book = new();
    private readonly List<Look> _fonts = [];
    private readonly List<BiffRecord> _fontRecords = [];
    private readonly Dictionary<int, string> _codes = [];
    private readonly List<byte[]> _styles = [];
    private readonly List<int> _made = [];
    private readonly List<SKColor> _palette = [];
    private readonly List<object> _shared = [];
    private readonly List<(int Book, int First, int Last)> _links = [];
    private readonly List<(bool Own, List<string> Names)> _books = [];
    private readonly List<(string Name, byte[] Formula, int Length, int? Sheet, bool Hidden, bool BuiltIn)> _names = [];
    private readonly List<(int At, int Type)> _sheets = [];
    private byte[]? _art;
    private int _budget = MostCells;

    private XlsBook(byte[] bytes, CancellationToken ct)
    {
        _file = new BiffStream(bytes);
        _ct = ct;
        ReadStart();
        var look = _fonts.Count > 0 ? _fonts[0] : new Look { Font = "Arial", Size = 10 };
        _book.Digit = CellUnits.Digit(look);
        _book.Usual(_styles.Count > UsualStyle ? Style(_styles[UsualStyle]) : CellStyle.Default with { Font = look });
        _made.AddRange(_styles.Select(s => _book.Style(Style(s))));
        var readers = _sheets.Select((s, i) => ReadSheet(_book.Sheets[i], s.At)).ToList();

        foreach (var name in _names)
        {
            if (BiffFormula.Read(name.Formula, name.Length, 0, 0, this) is { } formula)
            {
                _book.Names.Add(new DefinedName(name.Name, formula, name.Sheet, name.Hidden));
            }
        }

        PrintNames.Apply(_book);

        // Charts show cells of any sheet, so all of them have to be there.
        for (var i = 0; i < readers.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            Draw(_book.Sheets[i], readers[i], _sheets[i].At);
        }
    }

    public bool IsOld { get; private set; }

    public Encoding Letters { get; private set; } = CodePagesEncodingProvider.Instance.GetEncoding(1252)!;

    public static Workbook Read(string path, CancellationToken ct)
    {
        try
        {
            return new XlsBook(Open(path), ct)._book;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException or IndexOutOfRangeException or OverflowException)
        {
            throw new ConversionException(Damaged, ex);
        }
    }

    private static byte[] Open(string path)
    {
        Span<byte> start = stackalloc byte[8];
        using (var file = SourceStream.Open(path))
        {
            start = start[..file.ReadAtLeast(start, 8, throwOnEndOfStream: false)];
            if (!CompoundFile.IsOne(start))
            {
                // Excel 4 and older had no container around the sheets, and some programs still leave it out.
                if (start is not [0x09, 0x00 or 0x02 or 0x04 or 0x08, ..])
                {
                    throw new ConversionException("This file is not an Excel workbook, or it is damaged.");
                }

                if (start[1] != 0x08)
                {
                    throw TooOld();
                }

                if (file.Length > 1 << 30)
                {
                    throw new ConversionException("This file is too big to be opened.");
                }

                var all = new byte[file.Length];
                file.Position = 0;
                file.ReadAtLeast(all, all.Length, throwOnEndOfStream: false);
                return all;
            }
        }

        var box = CompoundFile.Open(path);
        if (box.Has("EncryptedPackage"))
        {
            throw new ConversionException(PasswordCheck.Message);
        }

        // Files made for two versions have both, and the newer one is called Workbook.
        return box.Stream("Workbook") ?? box.Stream("Book") ?? throw new ConversionException("This file is not an Excel workbook, or it is damaged.");
    }

    private static ConversionException TooOld() => new("This workbook was made by a version of Excel from before 1993, so open it in Excel or LibreOffice, save it as xlsx and convert that.");

    /// <summary>What counts for all sheets comes first.</summary>
    private void ReadStart()
    {
        if (_file.Read(0) is not { } first || (first.Id & 0xFF) != 9)
        {
            throw new ConversionException(Damaged);
        }

        var version = _file.Body(first).U16(0);
        if (first.Id != 0x809 || version < 0x500)
        {
            throw TooOld();
        }

        IsOld = version < 0x600;
        if (_file.Body(first).U16(2) != 5)
        {
            // One sheet without a workbook around it.
            _sheets.Add((0, 0));
            _book.Sheets.Add(new WorkSheet("Sheet1"));
        }

        for (var next = _file.Read(first.Next); next is { } record && record.Id != 0x0A; next = _file.Read(record.Next))
        {
            var body = _file.Body(record);
            switch (record.Id)
            {
                case 0x2F:
                    throw new ConversionException(PasswordCheck.Message);
                case 0x42 when IsOld:
                    Letters = CodePage(body.U16(0));
                    break;
                case 0x22:
                    _book.From1904 = body.U16(0) == 1;
                    break;
                case 0x31:
                    _fontRecords.Add(record);
                    _fonts.Add(Font(record));
                    break;
                case 0x41E when IsOld:
                    _codes[body.U16(0)] = Letters.GetString(body.Part(3, body.U8(2)));
                    break;
                case 0x41E:
                    _codes[body.U16(0)] = _file.Text(record, 2).Words(true);
                    break;
                case 0xE0:
                    _styles.Add(body.ToArray());
                    break;
                case 0x92 when _palette.Count == 0:
                    for (var i = 0; i < Math.Min((int)body.U16(0), (body.Length - 2) / 4); i++)
                    {
                        _palette.Add(new SKColor(body[2 + (i * 4)], body[3 + (i * 4)], body[4 + (i * 4)]));
                    }

                    // The colours stand after the fonts that use them. Once is enough, however many lists a damaged file has.
                    if (_palette.Count > 0)
                    {
                        _fonts.Clear();
                        _fonts.AddRange(_fontRecords.Select(Font));
                    }

                    break;
                case 0x85:
                    var sheet = new WorkSheet(IsOld ? Letters.GetString(body.Part(7, body.U8(6))) : _file.Text(record, 6).Words(false)) { Hidden = (body.U8(4) & 3) != 0 || body.U8(5) is 1 or 6 };
                    _sheets.Add((body.I32(0), body.U8(5)));
                    _book.Sheets.Add(sheet);
                    break;
                case 0xFC:
                    Shared(_file.Text(record, 8), body.U32(4));
                    break;
                case 0x17 when !IsOld:
                    for (var i = 0; i < Math.Min((int)body.U16(0), (body.Length - 2) / 6); i++)
                    {
                        _links.Add((body.U16(2 + (i * 6)), body.I16(4 + (i * 6)), body.I16(6 + (i * 6))));
                    }

                    break;
                case 0x1AE:
                    _books.Add((body.U16(2) == 0x401, []));
                    break;
                case 0x23 when !IsOld && _books.Count > 0:
                    _books[^1].Names.Add(_file.Text(record, 6).Words(false));
                    break;
                case 0x18:
                    Name(record);
                    break;
                case 0xEB:
                    _art = [.. _art ?? [], .. Whole(record)];
                    break;
            }
        }

        if (_sheets.Count == 0)
        {
            throw new ConversionException("This Excel workbook is damaged: its list of sheets is missing.");
        }
    }

    private static Encoding CodePage(int page) => (page == 1200 ? Encoding.Unicode : CodePagesEncodingProvider.Instance.GetEncoding(page switch
    {
        32768 => 10000,
        32769 or 367 => 1252,
        _ => page,
    })) ?? CodePagesEncodingProvider.Instance.GetEncoding(1252)!;

    /// <summary>All bytes of a record and what continues it. Drawings may also go on in a second record of their own.</summary>
    private byte[] Whole(BiffRecord record)
    {
        var all = new MemoryStream();
        all.Write(_file.Body(record));
        for (var next = _file.Read(record.Next); next is { Id: BiffStream.Continue } more; next = _file.Read(more.Next))
        {
            all.Write(_file.Body(more));
        }

        return all.ToArray();
    }

    private void Shared(BiffText text, uint count)
    {
        var looks = new List<(int At, int Font)>();
        for (var i = 0; i < Math.Min(count, MostStrings) && !text.Ended; i++)
        {
            if (i % 1000 == 0)
            {
                _ct.ThrowIfCancellationRequested();
            }

            looks.Clear();
            _shared.Add(Words(text.Words(true, looks), looks));
        }
    }

    /// <returns>A string, or rich text when parts of it look different.</returns>
    private object Words(string text, List<(int At, int Font)> looks)
    {
        text = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        if (looks.Count == 0 || text.Length == 0)
        {
            return text;
        }

        var parts = new List<RichPart>();
        var at = Math.Clamp(looks[0].At, 0, text.Length);
        if (at > 0)
        {
            parts.Add(new RichPart(text[..at], null));
        }

        for (var i = 0; i < looks.Count && at < text.Length; i++)
        {
            var end = i + 1 < looks.Count ? Math.Clamp(looks[i + 1].At, at, text.Length) : text.Length;
            if (end > at)
            {
                parts.Add(new RichPart(text[at..end], FontAt(looks[i].Font)));
                at = end;
            }
        }

        return parts.Count == 0 || (parts.Count == 1 && parts[0].Look is null) ? text : new RichText(parts);
    }

    /// <summary>Number 4 doesn't exist, so later ones are one off.</summary>
    private Look FontAt(int number) => _fonts.ElementAtOrDefault(number > 4 ? number - 1 : number) ?? (_fonts.Count > 0 ? _fonts[0] : Look.Default);

    private Look Font(BiffRecord record)
    {
        var body = _file.Body(record);
        return new Look
        {
            Font = (IsOld ? Letters.GetString(body.Part(15, body.U8(14))) : _file.Text(record, 14).Words(false)) is { Length: > 0 } name ? name : "Arial",
            Size = Math.Clamp(body.U16(0) / 20f, 1, 409),
            Italic = (body.U16(2) & 2) != 0,
            Strike = (body.U16(2) & 8) != 0,
            Color = Color(body.U16(4)) ?? SKColors.Black,
            Bold = body.U16(6) >= 600,
            Script = body.U16(8) switch { 1 => Script.Super, 2 => Script.Sub, _ => Script.None },
            Underline = body.U8(10) != 0,
        };
    }

    /// <summary>Numbers from 64 on are the colours of the system: black on white.</summary>
    private SKColor? Color(int number) => number is >= 8 and < 64 && _palette.Count > number - 8 ? _palette[number - 8] : IndexedColors.At(number);

    private CellStyle Style(byte[] record)
    {
        ReadOnlySpan<byte> xf = record;
        int align = xf.U8(6), font = xf.U16(0), format = xf.U16(2);
        var style = new CellStyle
        {
            Font = FontAt(font),
            Format = _codes.GetValueOrDefault(format) is { } own && format is not (14 or 22) ? own : NumberCode.FromId(format),
            Across = (align & 7) switch { 1 => Across.Left, 2 => Across.Center, 3 => Across.Right, 4 => Across.Fill, 5 => Across.Justify, 6 => Across.CenterAcross, 7 => Across.Distributed, _ => Across.General },
            Upright = (align >> 4 & 7) switch { 0 => Upright.Top, 1 => Upright.Center, 2 => Upright.Bottom, _ => Upright.Justify },
            Wrap = (align & 8) != 0,
        };
        if (IsOld)
        {
            var (fill, lines) = (xf.U32(8), xf.U32(12));
            var turn = xf.U8(7) & 3;
            return style with
            {
                Stacked = turn == 1,
                Turn = turn == 2 ? 90 : turn == 3 ? -90 : 0,
                Fill = Fill((int)(fill >> 16 & 0x3F), (int)(fill & 0x7F), (int)(fill >> 7 & 0x7F)),
                Bottom = Line(fill >> 22 & 7, fill >> 25),
                Top = Line(lines & 7, lines >> 9 & 0x7F),
                Left = Line(lines >> 3 & 7, lines >> 16 & 0x7F),
                Right = Line(lines >> 6 & 7, lines >> 23 & 0x7F),
            };
        }

        int angle = xf.U8(7), more = xf.U8(8), colors = xf.U16(18);
        var (first, second) = (xf.U32(10), xf.U32(14));
        var slanted = Line(second >> 21 & 15, second >> 14 & 0x7F);
        return style with
        {
            Stacked = angle == 255,
            Turn = angle is > 0 and <= 90 ? angle : angle is > 90 and <= 180 ? 90 - angle : 0,
            Indent = more & 15,
            Shrink = (more & 0x10) != 0,
            RightToLeft = (more >> 6) switch { 1 => false, 2 => true, _ => null },
            Left = Line(first & 15, first >> 16 & 0x7F),
            Right = Line(first >> 4 & 15, first >> 23 & 0x7F),
            Top = Line(first >> 8 & 15, second & 0x7F),
            Bottom = Line(first >> 12 & 15, second >> 7 & 0x7F),
            Falling = (first & 0x40000000) != 0 ? slanted : default,
            Rising = (first & 0x80000000) != 0 ? slanted : default,
            Fill = Fill((int)(second >> 26), colors & 0x7F, colors >> 7 & 0x7F),
        };
    }

    private SKColor? Fill(int pattern, int front, int back)
    {
        // Darkest first, as Excel numbers them.
        float[] shades = [0, 1, 0.5f, 0.75f, 0.25f, 0.5f, 0.5f, 0.5f, 0.5f, 0.5f, 0.75f, 0.25f, 0.25f, 0.25f, 0.25f, 0.4f, 0.4f, 0.125f, 0.0625f];
        return pattern <= 0 || pattern >= shades.Length ? null : XlsxStyles.Mix(Color(back) ?? SKColors.White, Color(front) ?? SKColors.Black, shades[pattern]);
    }

    private CellLine Line(uint kind, uint color) => kind switch
    {
        0 => default,
        1 => Make(LineKind.Thin),
        2 => Make(LineKind.Medium),
        3 => Make(LineKind.Dashed),
        4 => Make(LineKind.Dotted),
        5 => Make(LineKind.Thick),
        6 => Make(LineKind.Double),
        7 => Make(LineKind.Hair),
        8 => Make(LineKind.MediumDashed),
        9 => Make(LineKind.DashDot),
        10 => Make(LineKind.MediumDashDot),
        11 => Make(LineKind.DashDotDot),
        12 => Make(LineKind.MediumDashDotDot),
        13 => Make(LineKind.SlantDashDot),
        _ => Make(LineKind.Thin),
    } is { Kind: not LineKind.None } line ? line with { Color = Color((int)color) ?? SKColors.Black } : default;

    private static CellLine Make(LineKind kind) => new(kind, SKColors.Black);

    private void Name(BiffRecord record)
    {
        var body = _file.Body(record);
        int flags = body.U16(0), letters = body.U8(3), length = body.U16(4), sheet = body.U16(8);
        string name;
        int at;
        if (IsOld)
        {
            name = Letters.GetString(body.Part(14, letters));
            at = 14 + letters;
        }
        else
        {
            var wide = (body.U8(14) & 1) != 0;
            name = (wide ? Encoding.Unicode : Encoding.Latin1).GetString(body.Part(15, wide ? letters * 2 : letters));
            at = 15 + (wide ? letters * 2 : letters);
        }

        var builtIn = (flags & 0x20) != 0 && name.Length > 0;
        if (builtIn)
        {
            name = "_xlnm." + ((int)name[0] switch
            {
                0 => "Consolidate_Area",
                1 => "Auto_Open",
                2 => "Auto_Close",
                3 => "Extract",
                4 => "Database",
                5 => "Criteria",
                6 => "Print_Area",
                7 => "Print_Titles",
                13 => "_FilterDatabase",
                var other => "Name" + other,
            });
        }

        _names.Add((name, body.Part(at, body.Length).ToArray(), length, sheet > 0 && sheet <= 4096 ? sheet - 1 : null, (flags & 1) != 0, builtIn));
    }

    string? IBiffNames.Name(int number) => number > 0 && number <= _names.Count ? _names[number - 1].Name : null;

    string? IBiffNames.Sheets(int link) => link < _links.Count && _links[link] is var (book, first, last) && book < _books.Count && _books[book].Own ? OwnSheets(first, last) : null;

    public string? OwnSheets(int first, int last)
    {
        if (first < 0 || last < first || last >= _book.Sheets.Count)
        {
            return null;
        }

        var name = _book.Sheets[first].Name + (last > first ? ":" + _book.Sheets[last].Name : string.Empty);
        return name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.') && !char.IsAsciiDigit(name[0]) && CellUnits.Area(name) is null ? name : "'" + name.Replace("'", "''", StringComparison.Ordinal) + "'";
    }

    string? IBiffNames.OutsideName(int link, int number)
    {
        if (IsOld || link >= _links.Count || _links[link].Book >= _books.Count)
        {
            return null;
        }

        var (own, names) = _books[_links[link].Book];
        return own ? ((IBiffNames)this).Name(number) : number > 0 && number <= names.Count && names[number - 1] is { Length: > 0 } name && name.All(c => char.IsLetterOrDigit(c) || c is '_' or '.') ? name : null;
    }

    private XlsSheet ReadSheet(WorkSheet sheet, int start)
    {
        sheet.DefaultWidth = CellUnits.DefaultPoints(8, _book.Digit);
        sheet.DefaultHeight = CellUnits.LineHeight(_fonts.Count > 0 ? _fonts[0] : Look.Default);
        if (_file.Read(start) is not { Id: 0x809 } first)
        {
            throw new ConversionException(Damaged);
        }

        var reader = new XlsSheet(_file, _book, sheet, this, _ct);
        if (_file.Body(first).U16(2) == 0x20)
        {
            // A sheet that is one chart.
            reader.ChartSheet(first);
        }
        else
        {
            reader.Read(first);
        }

        return reader;
    }

    private void Draw(WorkSheet sheet, XlsSheet reader, int start)
    {
        if (reader.IsChart)
        {
            if (Chart(_file.Read(start)!.Value) is { } whole)
            {
                var print = sheet.Print;
                var (width, height) = print.Landscape == print.Width < print.Height ? (print.Height, print.Width) : (print.Width, print.Height);
                sheet.Items.Add(new ChartItem(new Anchor(-1, 0, 0, 0, Math.Max(50, width - print.Left - print.Right - 1), Math.Max(50, height - print.Top - print.Bottom - 1)), whole));
            }

            return;
        }

        XlsDrawings.Read(sheet, reader.Art.ToArray(), _art, reader.Objects, this, Chart);
        sheet.Tidy();

        Chart? Chart(BiffRecord record) => XlsChart.Read(_file, record, this, _book);
    }

    public object SharedText(uint number) => number < _shared.Count ? _shared[(int)number] : string.Empty;

    public int StyleAt(int number) => number < _made.Count ? _made[number] : 0;

    public SKColor? ColorAt(int number) => Color(number);

    public object Rich(string text, List<(int At, int Font)> looks) => Words(text, looks);

    public Look LookAt(int number) => FontAt(number);

    public string FormatAt(int number) => _codes.GetValueOrDefault(number) ?? NumberCode.FromId(number);

    public void Count()
    {
        if (--_budget < 0)
        {
            throw new ConversionException("This workbook has too many cells to convert at once.");
        }
    }

    public CellLine LineAt(uint kind, uint color) => Line(kind, color);

    public SKColor? FillAt(int pattern, int front, int back) => Fill(pattern, front, back);
}
