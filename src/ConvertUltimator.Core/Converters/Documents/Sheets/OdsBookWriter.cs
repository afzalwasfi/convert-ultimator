using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.TextFiles;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Sheets;

/// <summary>Writes a workbook as an OpenDocument spreadsheet. Shapes and charts become pictures.</summary>
internal sealed partial class OdsBookWriter
{
    private const string Kind = "application/vnd.oasis.opendocument.spreadsheet";
    private const string Oasis = "urn:oasis:names:tc:opendocument:xmlns:";

    // Numbers for the headers that can't be in one by accident; they are looked for again and become fields.
    private const int PageMark = 500_000_000;
    private const int CountMark = 700_000_000;
    private const string SheetMark = "\uE001";
    private const string FileMark = "\uE002";

    private static readonly DateTime DateMark = new(1807, 3, 5, 3, 7, 0);
    private static readonly HashSet<string> Known = ["png", "jpeg", "gif", "bmp", "tiff", "emf", "wmf"];

    private static readonly Dictionary<string, string> Spaces = new()
    {
        ["office"] = Oasis + "office:1.0", ["style"] = Oasis + "style:1.0", ["text"] = Oasis + "text:1.0", ["table"] = Oasis + "table:1.0", ["draw"] = Oasis + "drawing:1.0",
        ["fo"] = Oasis + "xsl-fo-compatible:1.0", ["svg"] = Oasis + "svg-compatible:1.0", ["number"] = Oasis + "datastyle:1.0", ["config"] = Oasis + "config:1.0", ["meta"] = Oasis + "meta:1.0", ["of"] = Oasis + "of:1.2",
        ["xlink"] = "http://www.w3.org/1999/xlink", ["dc"] = "http://purl.org/dc/elements/1.1/", ["ooo"] = "http://openoffice.org/2004/office",
        ["calcext"] = "urn:org:documentfoundation:names:experimental:calc:xmlns:calcext:1.0",
    };

    private readonly Workbook _book;
    private readonly ZipArchive _zip;
    private readonly CancellationToken _ct;
    private readonly List<string> _names;
    private readonly List<(CellStyle Style, NumberCode Code)> _styles;
    private readonly Dictionary<string, int> _codes = [];
    private readonly Dictionary<Look, int> _looks = [];
    private readonly Dictionary<(float? Height, bool Break), int> _rows = [];
    private readonly Dictionary<(float Width, bool Break), int> _columns = [];
    private readonly Dictionary<byte[], string> _media = [];
    private readonly List<StylePatch> _patches = [];
    private readonly Dictionary<WorkSheet, SheetSizes> _sizes = [];
    private readonly Dictionary<(WorkSheet Sheet, int Row, int Column), int> _edges = [];

    private OdsBookWriter(Workbook book, ZipArchive zip, CancellationToken ct)
    {
        _book = book;
        _zip = zip;
        _ct = ct;
        _names = SheetSaving.Names(book, 200);
        _styles = book.Styles.ConvertAll(s => (s, NumberCode.Get(s.Format)));
    }

    public static void Write(Workbook book, string path, CancellationToken ct)
    {
        if (book.Sheets.Count == 0)
        {
            throw new ConversionException("This workbook has no sheets.");
        }

        using var file = File.Create(path);
        using var zip = new ZipArchive(file, ZipArchiveMode.Create);
        new OdsBookWriter(book, zip, ct).All();
    }

    private void All()
    {
        // This comes first and unpacked, so programs can tell the kind of file by its first bytes.
        using (var kind = _zip.CreateEntry("mimetype", CompressionLevel.NoCompression).Open())
        {
            kind.Write(Encoding.ASCII.GetBytes(Kind));
        }

        var pictures = new List<List<(SavedPicture Picture, string Name)>>();
        foreach (var sheet in _book.Sheets)
        {
            pictures.Add(sheet.Items.Count == 0 ? [] : [.. Pictures(sheet)]);
            Look(sheet);
            Edges(sheet);
        }

        Add("content.xml", "document-content", xml => Content(xml, pictures));
        Add("styles.xml", "document-styles", Styles);
        Add("settings.xml", "document-settings", Settings);
        Add("meta.xml", "document-meta", xml =>
        {
            Start(xml, "office:meta");
            if (_book.Title is { Length: > 0 } title)
            {
                Element(xml, "dc:title", DocumentText.Clean(title));
            }

            if (_book.Author is { Length: > 0 } author)
            {
                Element(xml, "meta:initial-creator", DocumentText.Clean(author));
            }

            xml.WriteEndElement();
        });
        using var part = _zip.CreateEntry("META-INF/manifest.xml", CompressionLevel.Fastest).Open();
        using var list = XmlWriter.Create(part, new XmlWriterSettings { Encoding = new UTF8Encoding(false) });
        const string Manifest = Oasis + "manifest:1.0";
        list.WriteStartElement("manifest", "manifest", Manifest);
        list.WriteAttributeString("manifest", "version", Manifest, "1.3");
        foreach (var (name, type) in (IEnumerable<(string, string)>)[("/", Kind), ("content.xml", "text/xml"), ("styles.xml", "text/xml"), ("settings.xml", "text/xml"), ("meta.xml", "text/xml"), .. _media.Values.Select(m => (m, "image/" + Path.GetExtension(m)[1..]))])
        {
            list.WriteStartElement("manifest", "file-entry", Manifest);
            list.WriteAttributeString("manifest", "full-path", Manifest, name);
            list.WriteAttributeString("manifest", "media-type", Manifest, type);
            list.WriteEndElement();
        }

        list.WriteEndElement();
    }

    private IEnumerable<(SavedPicture, string)> Pictures(WorkSheet sheet)
    {
        foreach (var picture in SheetSaving.Pictures(sheet, _sizes[sheet] = new SheetSizes(_book, sheet, _ct), Known, _ => false, _ct, false))
        {
            if (!_media.TryGetValue(picture.Bytes, out var name))
            {
                _media[picture.Bytes] = name = $"Pictures/image{_media.Count + 1}.{picture.Type}";
                using var part = _zip.CreateEntry(name, CompressionLevel.Fastest).Open();
                part.Write(picture.Bytes);
            }

            yield return (picture with { Bytes = [] }, name);
        }
    }

    /// <summary>All looks stand before the cells, so they are collected first.</summary>
    private void Look(WorkSheet sheet)
    {
        At(_rows, (sheet.DefaultHeight, false));
        foreach (var at in sheet.Print.RowBreaks)
        {
            At(_rows, (sheet.Find(at) is { } row ? Height(sheet, row) : sheet.DefaultHeight, true));
        }

        foreach (var row in sheet.Rows)
        {
            At(_rows, (Height(sheet, row), false));
            foreach (var cell in row.Cells)
            {
                foreach (var part in cell.Rich?.Parts ?? [])
                {
                    if (part.Look is { } look)
                    {
                        At(_looks, look);
                    }
                }
            }
        }

        foreach (var (_, _, width, _, broken) in Columns(sheet))
        {
            At(_columns, (width, broken));
        }
    }

    /// <summary>Rows beside pictures keep the height the pictures were placed for. Others are left to grow with their words.</summary>
    private float? Height(WorkSheet sheet, SheetRow row) => row.Height
        ?? (sheet.FixedHeight ? sheet.DefaultHeight : _sizes.GetValueOrDefault(sheet)?.Height(row.Index) is { } own and > 0 ? own : null);

    private static int At<T>(Dictionary<T, int> known, T value)
        where T : notnull => known.TryGetValue(value, out var at) ? at : known[value] = known.Count;

    private void Add(string name, string root, Action<XmlWriter> write)
    {
        using var part = _zip.CreateEntry(name, CompressionLevel.Fastest).Open();
        using var xml = XmlWriter.Create(part, new XmlWriterSettings { Encoding = new UTF8Encoding(false), CheckCharacters = false });
        xml.WriteStartDocument();
        xml.WriteStartElement("office", root, Spaces["office"]);
        foreach (var (prefix, space) in Spaces)
        {
            xml.WriteAttributeString("xmlns", prefix, null, space);
        }

        Set(xml, "office:version", "1.3");
        write(xml);
        xml.WriteEndDocument();
    }

    private static void Start(XmlWriter xml, string name)
    {
        var cut = name.IndexOf(':');
        xml.WriteStartElement(name[..cut], name[(cut + 1)..], Spaces[name[..cut]]);
    }

    private static void Set(XmlWriter xml, string name, string? value)
    {
        if (value is not null)
        {
            var cut = name.IndexOf(':');
            xml.WriteAttributeString(name[..cut], name[(cut + 1)..], Spaces[name[..cut]], value);
        }
    }

    private static void Element(XmlWriter xml, string name, string text)
    {
        Start(xml, name);
        xml.WriteString(text);
        xml.WriteEndElement();
    }

    private static string Points(float points) => Math.Round(points, 3).ToString(CultureInfo.InvariantCulture) + "pt";

    private static string Text(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    private static string Color(SKColor color) => $"#{color.Red:x2}{color.Green:x2}{color.Blue:x2}";

    private string NewName(string sheet) => _book.Sheets.FindIndex(s => s.Name.Equals(sheet, StringComparison.OrdinalIgnoreCase)) is var at and >= 0 ? _names[at] : sheet;

    private void Content(XmlWriter xml, List<List<(SavedPicture Picture, string Name)>> pictures)
    {
        Start(xml, "office:automatic-styles");
        for (var i = 0; i < _styles.Count; i++)
        {
            var code = _styles[i].Style.Format;
            if (code != NumberCode.General && _codes.TryAdd(code, _codes.Count))
            {
                Written(_styles[i].Style.Format).Write(xml, "N" + _codes[code]);
            }
        }

        for (var i = 0; i < _styles.Count; i++)
        {
            Start(xml, "style:style");
            Set(xml, "style:name", "ce" + i);
            Set(xml, "style:family", "table-cell");
            Set(xml, "style:parent-style-name", "Default");
            Cell(xml, _styles[i].Style, "N");
            xml.WriteEndElement();
        }

        foreach (var ((width, broken), at) in _columns)
        {
            Start(xml, "style:style");
            Set(xml, "style:name", "co" + at);
            Set(xml, "style:family", "table-column");
            Start(xml, "style:table-column-properties");
            Set(xml, "fo:break-before", broken ? "page" : "auto");
            Set(xml, "style:column-width", Points(width));
            xml.WriteEndElement();
            xml.WriteEndElement();
        }

        foreach (var ((height, broken), at) in _rows)
        {
            Start(xml, "style:style");
            Set(xml, "style:name", "ro" + at);
            Set(xml, "style:family", "table-row");
            Start(xml, "style:table-row-properties");
            if (height is { } points)
            {
                Set(xml, "style:row-height", Points(points));
            }

            Set(xml, "fo:break-before", broken ? "page" : "auto");
            Set(xml, "style:use-optimal-row-height", height is null ? "true" : "false");
            xml.WriteEndElement();
            xml.WriteEndElement();
        }

        for (var i = 0; i < _book.Sheets.Count; i++)
        {
            Start(xml, "style:style");
            Set(xml, "style:name", "ta" + i);
            Set(xml, "style:family", "table");
            Set(xml, "style:master-page-name", "Page" + i);
            Start(xml, "style:table-properties");
            Set(xml, "table:display", _book.Sheets[i].Hidden && _book.Sheets.Exists(s => !s.Hidden) ? "false" : "true");
            Set(xml, "style:writing-mode", _book.Sheets[i].RightToLeft ? "rl-tb" : "lr-tb");
            if (_book.Sheets[i].Tab is { } tab)
            {
                Set(xml, "table:tab-color", Color(tab));
            }

            xml.WriteEndElement();
            xml.WriteEndElement();
        }

        foreach (var (look, at) in _looks)
        {
            Start(xml, "style:style");
            Set(xml, "style:name", "T" + at);
            Set(xml, "style:family", "text");
            Font(xml, look);
            xml.WriteEndElement();
        }

        xml.WriteRaw("<style:style style:name=\"gr\" style:family=\"graphic\"><style:graphic-properties draw:stroke=\"none\" draw:fill=\"none\"/></style:style>");
        xml.WriteEndElement();
        Start(xml, "office:body");
        Start(xml, "office:spreadsheet");
        for (var i = 0; i < _book.Sheets.Count; i++)
        {
            Sheet(xml, _book.Sheets[i], i, pictures[i]);
        }

        Names(xml, null, _book.Sheets[0]);
        xml.WriteEndElement();
        xml.WriteEndElement();
    }

    /// <summary>The short date follows the computer in Excel, but other programs would show only two digits of the year then.</summary>
    private NumberCode Written(string code) => NumberCode.Get(code is NumberCode.ShortDate or NumberCode.ShortDateTime
        ? _book.Culture.DateTimeFormat.ShortDatePattern.ToLowerInvariant().Replace("'", string.Empty, StringComparison.Ordinal) + (code == NumberCode.ShortDateTime ? " h:mm" : string.Empty) : code);

    /// <param name="sparse">Leaves out what every program takes when nothing is said.</param>
    /// <param name="numbers">What the names of number styles start with in this part of the file.</param>
    private void Cell(XmlWriter xml, CellStyle style, string numbers, bool sparse = false)
    {
        if (style.Format != NumberCode.General)
        {
            Set(xml, "style:data-style-name", numbers + _codes[style.Format]);
        }

        // Rules look like the Default style where they say nothing, so that one only has what differs.
        string? Usual(string value, bool usual) => sparse && usual ? null : value;

        Start(xml, "style:table-cell-properties");
        Set(xml, "fo:background-color", style.Fill is { } fill ? Color(fill) : Usual("transparent", true));
        foreach (var (name, line) in (ReadOnlySpan<(string, CellLine)>)[("fo:border-left", style.Left), ("fo:border-right", style.Right), ("fo:border-top", style.Top), ("fo:border-bottom", style.Bottom), ("style:diagonal-tl-br", style.Falling), ("style:diagonal-bl-tr", style.Rising)])
        {
            Set(xml, name, Usual(Line(line), line.Kind == LineKind.None));
        }

        Set(xml, "style:text-align-source", Usual(style.Across is Across.General or Across.Fill ? "value-type" : "fix", style.Across == Across.General));
        Set(xml, "style:repeat-content", Usual(style.Across == Across.Fill ? "true" : "false", style.Across != Across.Fill));
        Set(xml, "style:vertical-align", style.Upright switch { Upright.Top => "top", Upright.Center => "middle", Upright.Justify => "justify", _ => "bottom" });
        Set(xml, "fo:wrap-option", Usual(style.Wrap ? "wrap" : "no-wrap", !style.Wrap));
        Set(xml, "style:shrink-to-fit", Usual(style.Shrink ? "true" : "false", !style.Shrink));
        Set(xml, "style:direction", Usual(style.Stacked ? "ttb" : "ltr", !style.Stacked));
        Set(xml, "style:rotation-angle", Usual(Text(style.Stacked ? 0 : (style.Turn + 360) % 360), style.Turn == 0));
        Set(xml, "style:rotation-align", "none");
        xml.WriteEndElement();
        Start(xml, "style:paragraph-properties");
        if (style.Across is not (Across.General or Across.Fill))
        {
            Set(xml, "fo:text-align", style.Across switch { Across.Left => "start", Across.Right => "end", Across.Justify or Across.Distributed => "justify", _ => "center" });
        }

        Set(xml, "fo:margin-left", Usual(Points(Math.Min(style.Indent, 250) * 10), style.Indent == 0));
        Set(xml, "style:writing-mode", Usual(style.RightToLeft switch { true => "rl-tb", false => "lr-tb", _ => "page" }, style.RightToLeft is null));
        xml.WriteEndElement();
        Font(xml, style.Font);
    }

    private static string Line(CellLine line) => line.Kind == LineKind.None ? "none" : string.Create(CultureInfo.InvariantCulture, $"{line.Kind switch
    {
        LineKind.Hair => 0.25,
        LineKind.Thick or LineKind.Double => 2.5,
        LineKind.Medium or LineKind.MediumDashed or LineKind.MediumDashDot or LineKind.MediumDashDotDot or LineKind.SlantDashDot => 1.75,
        _ => 0.75,
    }}pt {line.Kind switch
    {
        LineKind.Dotted => "dotted",
        LineKind.Dashed or LineKind.MediumDashed => "dashed",
        LineKind.DashDot or LineKind.MediumDashDot or LineKind.SlantDashDot => "dash-dot",
        LineKind.DashDotDot or LineKind.MediumDashDotDot => "dash-dot-dot",
        LineKind.Double => "double-thin",
        _ => "solid",
    }} {Color(line.Color)}");

    private static void Font(XmlWriter xml, Look look)
    {
        Start(xml, "style:text-properties");
        var font = DocumentText.Clean(look.Font).Replace("'", string.Empty, StringComparison.Ordinal);
        font = font.All(c => char.IsAsciiLetterOrDigit(c)) ? font : $"'{font}'";
        var size = Points(look.Size);
        Set(xml, "fo:color", Color(look.Color));
        Set(xml, "fo:font-family", font);
        Set(xml, "style:font-family-asian", font);
        Set(xml, "style:font-family-complex", font);
        foreach (var kind in (string[])["fo:font-{0}", "style:font-{0}-asian", "style:font-{0}-complex"])
        {
            Set(xml, kind.Replace("{0}", "size", StringComparison.Ordinal), size);
            Set(xml, kind.Replace("{0}", "weight", StringComparison.Ordinal), look.Bold ? "bold" : "normal");
            Set(xml, kind.Replace("{0}", "style", StringComparison.Ordinal), look.Italic ? "italic" : "normal");
        }

        Set(xml, "style:text-underline-style", look.Underline ? "solid" : "none");
        if (look.Underline)
        {
            Set(xml, "style:text-underline-width", "auto");
            Set(xml, "style:text-underline-color", "font-color");
        }

        Set(xml, "style:text-line-through-style", look.Strike ? "solid" : "none");
        if (look.Script != Script.None)
        {
            Set(xml, "style:text-position", look.Script == Script.Super ? "33% 58%" : "-33% 58%");
        }

        xml.WriteEndElement();
    }

    private void Sheet(XmlWriter xml, WorkSheet sheet, int number, List<(SavedPicture Picture, string Name)> pictures)
    {
        var name = _names[number];
        Start(xml, "table:table");
        Set(xml, "table:name", name);
        Set(xml, "table:style-name", "ta" + number);
        if (sheet.Print.Areas.Count > 0)
        {
            Set(xml, "table:print-ranges", string.Join(' ', sheet.Print.Areas.Select(a => OpenFormula.Place(name, a))));
        }

        if (pictures.Count > 0)
        {
            Start(xml, "table:shapes");
            for (var i = 0; i < pictures.Count; i++)
            {
                Picture(xml, pictures[i].Picture, pictures[i].Name, i);
            }

            xml.WriteEndElement();
        }

        var titled = false;
        foreach (var (first, last, width, run, broken) in Columns(sheet))
        {
            Titles(ref titled, first, sheet.Print.TitleColumns, "table:table-header-columns");
            Start(xml, "table:table-column");
            Set(xml, "table:style-name", "co" + _columns[(width, broken)]);
            Repeat("table:number-columns-repeated", last - first + 1);
            Set(xml, "table:visibility", run?.Hidden == true ? "collapse" : null);
            Set(xml, "table:default-cell-style-name", run?.Style > 0 ? "ce" + run.Style : "Default");
            xml.WriteEndElement();
        }

        Titles(ref titled, int.MaxValue, null, string.Empty);
        Rows(xml, sheet);
        Names(xml, number, sheet);
        Rules(xml, sheet, name);
        xml.WriteEndElement();

        void Repeat(string setting, int times) => Set(xml, setting, times > 1 ? Text(times) : null);

        void Titles(ref bool inside, int at, (int First, int Last)? titles, string element)
        {
            if (inside && !(titles is { } old && at <= old.Last))
            {
                xml.WriteEndElement();
                inside = false;
            }

            if (!inside && titles is { } now && at >= now.First && at <= now.Last)
            {
                Start(xml, element);
                inside = true;
            }
        }
    }

    private static void Picture(XmlWriter xml, SavedPicture picture, string name, int number)
    {
        var spot = picture.Spot;
        var (left, top) = (spot.Left, (float)spot.Top);
        Start(xml, "draw:frame");
        Set(xml, "draw:z-index", Text(number));
        Set(xml, "draw:style-name", "gr");
        Set(xml, "svg:width", Points(spot.Width));
        Set(xml, "svg:height", Points(spot.Height));
        if (picture.Turn % 360 == 0)
        {
            Set(xml, "svg:x", Points(left));
            Set(xml, "svg:y", Points(top));
        }
        else
        {
            // It turns around its corner here, and around its middle in the workbook.
            var angle = -picture.Turn * Math.PI / 180;
            double halfWide = spot.Width / 2, halfTall = spot.Height / 2;
            var x = left + halfWide - ((halfWide * Math.Cos(angle)) + (halfTall * Math.Sin(angle)));
            var y = top + halfTall - ((halfTall * Math.Cos(angle)) - (halfWide * Math.Sin(angle)));
            Set(xml, "draw:transform", string.Create(CultureInfo.InvariantCulture, $"rotate({angle:0.######}) translate({x:0.###}pt {y:0.###}pt)"));
        }

        Start(xml, "draw:image");
        Set(xml, "xlink:href", name);
        Set(xml, "xlink:type", "simple");
        Set(xml, "xlink:show", "embed");
        Set(xml, "xlink:actuate", "onLoad");
        xml.WriteEndElement();
        if (picture.Words.Length > 0)
        {
            Element(xml, "svg:desc", DocumentText.Clean(picture.Words));
        }

        xml.WriteEndElement();
    }

    /// <summary>All columns up to the last one that is possible, with what is said about them.</summary>
    private static List<(int First, int Last, float Width, ColumnRun? Run, bool Break)> Columns(WorkSheet sheet)
    {
        var cuts = new SortedSet<int> { 0 };
        foreach (var run in sheet.Columns)
        {
            cuts.Add(run.First);
            cuts.Add(run.Last + 1);
        }

        foreach (var at in sheet.Print.ColumnBreaks)
        {
            cuts.Add(at);
            cuts.Add(at + 1);
        }

        if (sheet.Print.TitleColumns is { } titles)
        {
            cuts.Add(titles.First);
            cuts.Add(titles.Last + 1);
        }

        var breaks = sheet.Print.ColumnBreaks.ToHashSet();
        var all = cuts.Where(c => c < WorkSheet.MostColumns).Append(WorkSheet.MostColumns).ToList();
        var list = new List<(int, int, float, ColumnRun?, bool)>();
        for (var i = 0; i + 1 < all.Count; i++)
        {
            var run = sheet.Column(all[i]);
            list.Add((all[i], all[i + 1] - 1, run?.Width ?? sheet.DefaultWidth, run, breaks.Contains(all[i])));
        }

        return list;
    }

    /// <summary>In Excel the last cell of a merged area has its right and bottom lines, and here the first one has all of them.</summary>
    private void Edges(WorkSheet sheet)
    {
        var known = new Dictionary<CellStyle, int>();
        foreach (var area in sheet.Merges)
        {
            var at = At(area.Row, area.Column);
            var (own, right, bottom) = (_styles[at].Style, _styles[At(area.Row, area.LastColumn)].Style.Right, _styles[At(area.LastRow, area.Column)].Style.Bottom);
            if (own.Right == right && own.Bottom == bottom)
            {
                continue;
            }

            var style = own with { Right = right, Bottom = bottom };
            if (!known.TryGetValue(style, out var index))
            {
                known[style] = index = _styles.Count;
                _styles.Add((style, _styles[at].Code));
            }

            _edges[(sheet, area.Row, area.Column)] = index;
        }

        int At(int row, int column)
        {
            var style = sheet.Cell(row, column)?.Style ?? Workbook.StyleOf(sheet, sheet.Find(row), column);
            return style < _styles.Count ? style : 0;
        }
    }

    private void Rows(XmlWriter xml, WorkSheet sheet)
    {
        // Rows without cells are written together, except where something starts or ends.
        var merges = XlsxBookWriter.Apart(sheet.Merges).ToList();
        var cuts = new SortedSet<int>();
        foreach (var merge in merges)
        {
            cuts.UnionWith([merge.Row, merge.Row + 1, merge.LastRow + 1]);
        }

        var breaks = sheet.Print.RowBreaks.ToHashSet();
        cuts.UnionWith(breaks);
        cuts.UnionWith(breaks.Select(b => b + 1));
        var titles = sheet.Print.TitleRows;
        if (titles is { } rows)
        {
            cuts.Add(rows.First);
            cuts.Add(rows.Last + 1);
        }

        cuts.UnionWith(sheet.Rows.Select(r => r.Index));
        cuts.UnionWith(sheet.Rows.Select(r => r.Index + 1));
        cuts.Add(0);
        var links = Links(sheet);
        var open = new List<CellArea>();
        var next = 0;
        var inside = false;
        var starts = cuts.Where(c => c < WorkSheet.MostRows).Append(WorkSheet.MostRows).ToList();
        for (int i = 0, r = 0; i + 1 < starts.Count; i++)
        {
            var at = starts[i];
            if (i % 256 == 0)
            {
                _ct.ThrowIfCancellationRequested();
            }

            while (r < sheet.Rows.Count && sheet.Rows[r].Index < at)
            {
                r++;
            }

            var row = r < sheet.Rows.Count && sheet.Rows[r].Index == at ? sheet.Rows[r] : null;
            open.RemoveAll(m => m.LastRow < at);
            for (; next < merges.Count && merges[next].Row == at; next++)
            {
                open.Add(merges[next]);
            }

            if (inside && at > titles!.Value.Last)
            {
                xml.WriteEndElement();
                inside = false;
            }

            if (!inside && titles is { } now && at >= now.First && at <= now.Last)
            {
                Start(xml, "table:table-header-rows");
                inside = true;
            }

            Start(xml, "table:table-row");
            Set(xml, "table:style-name", "ro" + _rows[(row is null ? sheet.DefaultHeight : Height(sheet, row), breaks.Contains(at))]);
            var times = starts[i + 1] - at;
            Set(xml, "table:number-rows-repeated", times > 1 ? Text(times) : null);
            Set(xml, "table:visibility", row?.Hidden ?? sheet.RowsHidden ? "collapse" : null);
            Cells(xml, sheet, at, row, open, links);
            xml.WriteEndElement();
        }

        if (inside)
        {
            xml.WriteEndElement();
        }
    }

    private Dictionary<(int Row, int Column), string> Links(WorkSheet sheet)
    {
        var links = new Dictionary<(int, int), string>();
        foreach (var (area, target) in sheet.Links)
        {
            for (var r = area.Row; r <= Math.Min(area.LastRow, area.Row + 200); r++)
            {
                for (var c = area.Column; c <= Math.Min(area.LastColumn, area.Column + 50); c++)
                {
                    links[(r, c)] = target;
                }
            }
        }

        return links;
    }

    private void Cells(XmlWriter xml, WorkSheet sheet, int row, SheetRow? own, List<CellArea> merges, Dictionary<(int Row, int Column), string> links)
    {
        var ranges = merges.OrderBy(m => m.Column).ToList();
        var cells = own?.Cells ?? [];
        var rest = own?.Style > 0 ? own.Style : -1;
        var column = 0;
        for (int c = 0, m = 0; column < WorkSheet.MostColumns;)
        {
            while (m < ranges.Count && ranges[m].LastColumn < column)
            {
                m++;
            }

            var cell = c < cells.Count ? cells[c].Column : WorkSheet.MostColumns;
            CellArea? range = m < ranges.Count ? ranges[m] : null;
            var covered = range is { } over && column >= over.Column;
            var first = covered && range!.Value.Row == row && range.Value.Column == column;
            if (column == cell)
            {
                var one = cells[c];
                var times = 1;
                if (!covered && one.Kind == CellKind.Empty && one.Formula is null)
                {
                    while (c + times < cells.Count && cells[c + times] is { Kind: CellKind.Empty, Formula: null } other && other.Style == one.Style && other.Column == column + times && !(range is { } near && other.Column >= near.Column))
                    {
                        times++;
                    }
                }

                One(xml, sheet, row, one, first ? range : null, covered && !first, times, links);
                c += times;
                column += times;
                continue;
            }

            if (first)
            {
                One(xml, sheet, row, new SheetCell(column, Workbook.StyleOf(sheet, own, column)), range, false, 1, links);
                column++;
                continue;
            }

            var end = Math.Min(cell, covered ? range!.Value.LastColumn + 1 : range?.Column ?? WorkSheet.MostColumns);
            if (end == WorkSheet.MostColumns && !covered && rest < 0 && column > 0)
            {
                // The rest of the row looks like its columns say.
                return;
            }

            Start(xml, covered ? "table:covered-table-cell" : "table:table-cell");
            Set(xml, "table:style-name", rest < 0 ? null : "ce" + rest);
            Set(xml, "table:number-columns-repeated", end - column > 1 ? Text(end - column) : null);
            xml.WriteEndElement();
            column = end;
        }
    }

    private void One(XmlWriter xml, WorkSheet sheet, int row, in SheetCell cell, CellArea? merge, bool covered, int times, Dictionary<(int Row, int Column), string> links)
    {
        Start(xml, covered ? "table:covered-table-cell" : "table:table-cell");
        Set(xml, "table:style-name", "ce" + (merge is not null && _edges.TryGetValue((sheet, row, cell.Column), out var edged) ? edged : cell.Style < _styles.Count ? cell.Style : 0));
        Set(xml, "table:number-columns-repeated", times > 1 ? Text(times) : null);
        if (merge is { } area)
        {
            Set(xml, "table:number-columns-spanned", Text(area.LastColumn - area.Column + 1));
            Set(xml, "table:number-rows-spanned", Text(area.LastRow - area.Row + 1));
        }

        var node = SheetSaving.Formula(cell.Formula, _book, sheet, row, out var list) ?? (cell.Kind == CellKind.Error ? FormulaTree.Read(cell.Text, _book, sheet, row) : null);
        if (node is not null)
        {
            Set(xml, "table:formula", "of:=" + DocumentText.Clean(OpenFormula.Write(node, NewName)));
            if (list)
            {
                Set(xml, "table:number-matrix-columns-spanned", "1");
                Set(xml, "table:number-matrix-rows-spanned", "1");
            }
        }

        if (cell.Kind == CellKind.Empty)
        {
            xml.WriteEndElement();
            return;
        }

        var (style, code) = _styles[cell.Style < _styles.Count ? cell.Style : 0];
        var shown = cell.Text;
        switch (cell.Kind)
        {
            case CellKind.Number:
                Value(xml, cell.Number, code);
                shown = _book.Show(cell, style.Format).Text;
                break;
            case CellKind.Flag:
                Set(xml, "office:value-type", "boolean");
                Set(xml, "office:boolean-value", cell.Number != 0 ? "true" : "false");
                shown = cell.Number != 0 ? "TRUE" : "FALSE";
                break;
            case CellKind.Error:
                Set(xml, "office:value-type", "string");
                Set(xml, "office:string-value", string.Empty);
                Set(xml, "calcext:value-type", "error");
                break;
            default:
                Set(xml, "office:value-type", "string");
                break;
        }

        var link = cell.Kind == CellKind.Text ? links.GetValueOrDefault((row, cell.Column)) : null;
        Paragraphs(xml, cell.Kind == CellKind.Text && cell.Rich is { } rich ? rich.Parts : [new RichPart(shown, null)], link);
        xml.WriteEndElement();
    }

    private void Value(XmlWriter xml, double number, NumberCode code)
    {
        var day = _book.From1904 ? number + 1462 : number;
        if (code.IsDate && number >= 0 && day < 2_958_466 && double.IsFinite(number))
        {
            var parts = code.DateParts;
            if (!parts.Day)
            {
                var seconds = Math.Round(number * 86400, 7);
                Set(xml, "office:value-type", "time");
                Set(xml, "office:time-value", string.Create(CultureInfo.InvariantCulture, $"PT{Math.Floor(seconds / 3600):00}H{Math.Floor(seconds / 60) % 60:00}M{(decimal)seconds % 60:00.#######}S"));
                return;
            }

            if (day >= 1)
            {
                // Excel believes there was a 29th of February in 1900.
                var date = new DateTime(new DateTime(1899, 12, 30).Ticks + (long)Math.Round((day < 60 ? day + 1 : day) * TimeSpan.TicksPerDay / 10) * 10);
                Set(xml, "office:value-type", "date");
                Set(xml, "office:date-value", date.ToString(date.TimeOfDay == TimeSpan.Zero ? "yyyy-MM-dd" : "yyyy-MM-ddTHH:mm:ss.FFFFFF", CultureInfo.InvariantCulture));
                return;
            }
        }

        Set(xml, "office:value-type", code.IsPercent ? "percentage" : "float");
        Set(xml, "office:value", Text(double.IsFinite(number) ? number : 0));
    }

    private void Paragraphs(XmlWriter xml, IReadOnlyList<RichPart> parts, string? link)
    {
        var after = true;
        Begin();
        foreach (var part in parts)
        {
            var lines = part.Text.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                if (i > 0)
                {
                    End();
                    Begin();
                    after = true;
                }

                if (lines[i].Length == 0)
                {
                    continue;
                }

                if (part.Look is { } look)
                {
                    Start(xml, "text:span");
                    Set(xml, "text:style-name", "T" + _looks[look]);
                    Words(xml, lines[i], ref after);
                    xml.WriteEndElement();
                }
                else
                {
                    Words(xml, lines[i], ref after);
                }
            }
        }

        End();

        void Begin()
        {
            Start(xml, "text:p");
            if (link is not null)
            {
                Start(xml, "text:a");
                var cut = link.LastIndexOf('!');
                Set(xml, "xlink:href", DocumentText.Clean(link.StartsWith('#') && cut > 1 ? "#" + OpenFormula.Quote(NewName(link[1..cut].Trim('\'').Replace("''", "'", StringComparison.Ordinal))) + "." + link[(cut + 1)..] : link));
                Set(xml, "xlink:type", "simple");
            }
        }

        void End()
        {
            if (link is not null)
            {
                xml.WriteEndElement();
            }

            xml.WriteEndElement();
        }
    }

    /// <summary>Several spaces count as one, as on web pages, unless each is written as an element.</summary>
    /// <param name="after">Whether a space would come after another one, or at the start.</param>
    private static void Words(XmlWriter xml, string text, ref bool after)
    {
        text = DocumentText.Clean(text);
        var from = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\t' || (text[i] == ' ' && (after || i == text.Length - 1)))
            {
                xml.WriteString(text[from..i]);
                Start(xml, text[i] == '\t' ? "text:tab" : "text:s");
                xml.WriteEndElement();
                from = i + 1;
            }

            after = text[i] is ' ' or '\t';
        }

        xml.WriteString(text[from..]);
    }

    private void Names(XmlWriter xml, int? sheet, WorkSheet from)
    {
        var made = new List<(DefinedName Name, FormulaNode Node)>();
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in _book.Names.Where(n => n.Sheet == sheet))
        {
            if (FormulaTree.IsName(name.Name) && !name.Name.StartsWith("_xl", StringComparison.OrdinalIgnoreCase) && FormulaTree.Read(name.Formula, _book, from, 0) is { } node && taken.Add(name.Name))
            {
                made.Add((name, node));
            }
        }

        if (made.Count == 0)
        {
            return;
        }

        Start(xml, "table:named-expressions");
        foreach (var (name, node) in made)
        {
            var place = node as PlaceNode;
            Start(xml, place is null ? "table:named-expression" : "table:named-range");
            Set(xml, "table:name", name.Name);
            Set(xml, "table:base-cell-address", "$" + OpenFormula.Quote(_names[sheet ?? 0]) + ".$A$1");
            Set(xml, place is null ? "table:expression" : "table:cell-range-address", place is null ? DocumentText.Clean(OpenFormula.Write(node, NewName)) : OpenFormula.Place(place, NewName));
            xml.WriteEndElement();
        }

        xml.WriteEndElement();
    }

    private void Rules(XmlWriter xml, WorkSheet sheet, string name)
    {
        var rules = sheet.Rules.Where(r => r.Areas.Count > 0).OrderBy(r => r.Priority).Select(r => (Rule: r, Value: Condition(r, sheet))).Where(r => r.Value is not null || r.Rule.Points.Count > 1).ToList();
        if (rules.Count == 0)
        {
            return;
        }

        // Only the first rule that fits counts in one block, so each block has the rules for the same cells.
        Start(xml, "calcext:conditional-formats");
        foreach (var group in rules.GroupBy(r => string.Join(' ', r.Rule.Areas.Take(500).Select(a => OpenFormula.Place(name, a)))))
        {
            Start(xml, "calcext:conditional-format");
            Set(xml, "calcext:target-range-address", group.Key);
            foreach (var (rule, value) in group)
            {
                if (value is not null)
                {
                    _patches.Add(rule.Patch ?? new StylePatch());
                    Start(xml, "calcext:condition");
                    Set(xml, "calcext:apply-style-name", "Rule" + (_patches.Count - 1));
                    Set(xml, "calcext:value", DocumentText.Clean(value));
                    Set(xml, "calcext:base-cell-address", OpenFormula.Quote(name) + "." + CellUnits.Name(rule.Row, rule.Column));
                    xml.WriteEndElement();
                }
                else
                {
                    Shades(xml, rule, sheet);
                }
            }

            xml.WriteEndElement();
        }

        xml.WriteEndElement();
    }

    private void Shades(XmlWriter xml, Rule rule, WorkSheet sheet)
    {
        Start(xml, rule.Kind switch { RuleKind.Scale => "calcext:color-scale", RuleKind.Bar => "calcext:data-bar", _ => "calcext:icon-set" });
        if (rule.Kind == RuleKind.Bar)
        {
            Set(xml, "calcext:positive-color", Color(rule.Points[0].Color));
            Set(xml, "calcext:gradient", rule.Gradient ? null : "false");
        }
        else if (rule.Kind == RuleKind.Icons)
        {
            Set(xml, "calcext:icon-set-type", rule.Icons);
        }

        Set(xml, "calcext:show-value", rule.ShowValue ? null : "false");
        foreach (var point in rule.Points.Take(rule.Kind == RuleKind.Bar ? 2 : 5))
        {
            Start(xml, rule.Kind == RuleKind.Scale ? "calcext:color-scale-entry" : "calcext:formatting-entry");
            Set(xml, "calcext:value", point.Kind == PointKind.Formula && Formula(point.Value ?? string.Empty, rule, sheet) is { } formula ? formula : point.Value ?? "0");
            Set(xml, "calcext:type", point.Kind switch { PointKind.Least => "minimum", PointKind.Most => "maximum", PointKind.Percent => "percent", PointKind.Percentile => "percentile", PointKind.Formula => "formula", _ => "number" });
            if (rule.Kind == RuleKind.Scale)
            {
                Set(xml, "calcext:color", Color(point.Color));
            }

            xml.WriteEndElement();
        }

        xml.WriteEndElement();
    }

    private string? Formula(string formula, Rule rule, WorkSheet sheet) => FormulaTree.Read(formula, _book, sheet, rule.Row) is { } node ? OpenFormula.Write(node, NewName) : null;

    private string? Condition(Rule rule, WorkSheet sheet)
    {
        var formulas = rule.Formulas.Select(f => Formula(f, rule, sheet)).OfType<string>().ToList();
        var words = "\"" + (rule.Text ?? string.Empty).Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
        var cell = "[." + CellUnits.Name(rule.Row, rule.Column) + "]";
        switch (rule.Kind)
        {
            case RuleKind.Compare when formulas.Count > 0:
                var sign = rule.Operator switch { "equal" => "=", "notEqual" => "!=", "greaterThan" => ">", "lessThan" => "<", "greaterThanOrEqual" => ">=", "lessThanOrEqual" => "<=", _ => null };
                return sign is not null ? sign + formulas[0] : formulas.Count > 1 ? $"{(rule.Operator == "between" ? "between" : "not-between")}({formulas[0]},{formulas[1]})" : null;
            case RuleKind.Formula when formulas.Count > 0: return $"formula-is({formulas[0]})";
            case RuleKind.Top: return $"{(rule.Low ? "bottom" : "top")}-{(rule.Percent ? "percent" : "elements")}({rule.Rank})";
            case RuleKind.Average: return $"{(rule.Low ? "below" : "above")}-{(rule.OrEqual ? "equal-" : string.Empty)}average";
            case RuleKind.Double: return "duplicate";
            case RuleKind.Unique: return "unique";
            case RuleKind.Contains when rule.Text is not null: return $"contains-text({words})";
            case RuleKind.ContainsNot when rule.Text is not null: return $"not-contains-text({words})";
            case RuleKind.Begins when rule.Text is not null: return $"begins-with({words})";
            case RuleKind.Ends when rule.Text is not null: return $"ends-with({words})";
            case RuleKind.Contains or RuleKind.ContainsNot or RuleKind.Begins or RuleKind.Ends when formulas.Count > 0: return $"formula-is({formulas[0]})";
            case RuleKind.Blank: return $"formula-is(LEN(TRIM({cell}))=0)";
            case RuleKind.NotBlank: return $"formula-is(LEN(TRIM({cell}))>0)";
            case RuleKind.Errors: return "is-error";
            case RuleKind.NoErrors: return "is-no-error";
            default: return null;
        }
    }

    private void Styles(XmlWriter xml)
    {
        Start(xml, "office:styles");
        var codes = new HashSet<string>();
        foreach (var code in _patches.Select(p => p.Format).Append(_styles[0].Style.Format).OfType<string>())
        {
            if (code != NumberCode.General && codes.Add(code))
            {
                Written(code).Write(xml, "D" + At(_codes, code));
            }
        }

        Start(xml, "style:style");
        Set(xml, "style:name", "Default");
        Set(xml, "style:family", "table-cell");
        Cell(xml, _styles[0].Style, "D", true);
        xml.WriteEndElement();
        for (var i = 0; i < _patches.Count; i++)
        {
            Patch(xml, _patches[i], "Rule" + i);
        }

        xml.WriteEndElement();
        var looks = new Dictionary<Look, int>();
        var headers = _book.Sheets.ConvertAll(s => (Up: Read(s.Print.Header), Down: Read(s.Print.Footer), EvenUp: s.Print.EvenDiffers ? Read(s.Print.EvenHeader) : null, EvenDown: s.Print.EvenDiffers ? Read(s.Print.EvenFooter) : null, FirstUp: s.Print.FirstDiffers ? Read(s.Print.FirstHeader) : null, FirstDown: s.Print.FirstDiffers ? Read(s.Print.FirstFooter) : null));
        Start(xml, "office:automatic-styles");
        for (var i = 0; i < _book.Sheets.Count; i++)
        {
            Page(xml, _book.Sheets[i].Print, "Paper" + i);
        }

        foreach (var (look, at) in looks)
        {
            Start(xml, "style:style");
            Set(xml, "style:name", "MT" + at);
            Set(xml, "style:family", "text");
            Font(xml, look);
            xml.WriteEndElement();
        }

        xml.WriteEndElement();
        Start(xml, "office:master-styles");
        for (var i = 0; i < _book.Sheets.Count; i++)
        {
            var (up, down, evenUp, evenDown, firstUp, firstDown) = headers[i];
            Start(xml, "style:master-page");
            Set(xml, "style:name", "Page" + i);
            Set(xml, "style:page-layout-name", "Paper" + i);
            Header(xml, "style:header", up, looks);
            Header(xml, "style:header-left", evenUp, looks);
            Header(xml, "style:header-first", firstUp, looks);
            Header(xml, "style:footer", down, looks);
            Header(xml, "style:footer-left", evenDown, looks);
            Header(xml, "style:footer-first", firstDown, looks);
            xml.WriteEndElement();
        }

        xml.WriteEndElement();

        List<Piece>[] Read(string? code)
        {
            var parts = HeaderText.Read(code, _styles[0].Style.Font, new HeaderText.Facts(PageMark, CountMark, SheetMark, FileMark, DateMark, CultureInfo.InvariantCulture));
            foreach (var piece in parts.SelectMany(p => p).OfType<TextPiece>())
            {
                At(looks, piece.Look);
            }

            return parts;
        }
    }

    private void Patch(XmlWriter xml, StylePatch patch, string name)
    {
        Start(xml, "style:style");
        Set(xml, "style:name", name);
        Set(xml, "style:family", "table-cell");
        Set(xml, "style:parent-style-name", "Default");
        Set(xml, "style:data-style-name", patch.Format is { } format && format != NumberCode.General ? "D" + _codes[format] : null);
        Start(xml, "style:table-cell-properties");
        Set(xml, "fo:background-color", patch.Fill is { } fill ? Color(fill) : null);
        foreach (var (side, line) in (ReadOnlySpan<(string, CellLine?)>)[("fo:border-left", patch.Left), ("fo:border-right", patch.Right), ("fo:border-top", patch.Top), ("fo:border-bottom", patch.Bottom)])
        {
            Set(xml, side, line is { } own ? Line(own) : null);
        }

        xml.WriteEndElement();
        Start(xml, "style:text-properties");
        Set(xml, "fo:color", patch.Color is { } color ? Color(color) : null);
        Set(xml, "fo:font-weight", patch.Bold switch { true => "bold", false => "normal", _ => null });
        Set(xml, "fo:font-style", patch.Italic switch { true => "italic", false => "normal", _ => null });
        Set(xml, "style:text-underline-style", patch.Underline switch { true => "solid", false => "none", _ => null });
        Set(xml, "style:text-line-through-style", patch.Strike switch { true => "solid", false => "none", _ => null });
        xml.WriteEndElement();
        xml.WriteEndElement();
    }

    private static void Page(XmlWriter xml, PrintSettings print, string name)
    {
        var wide = print.Landscape;
        float across = Math.Min(print.Width, print.Height), along = Math.Max(print.Width, print.Height);
        (across, along) = wide ? (along, across) : print.Width > print.Height ? (print.Width, print.Height) : (across, along);
        bool up = Any(print.Header, print.EvenHeader, print.FirstHeader), down = Any(print.Footer, print.EvenFooter, print.FirstFooter);
        Start(xml, "style:page-layout");
        Set(xml, "style:name", name);
        Start(xml, "style:page-layout-properties");
        Set(xml, "fo:page-width", Points(across));
        Set(xml, "fo:page-height", Points(along));

        // Left out when nobody chose it, so that printing may still turn the page.
        Set(xml, "style:print-orientation", wide ? "landscape" : print.DirectionKnown ? "portrait" : null);
        Set(xml, "fo:margin-left", Points(print.Left));
        Set(xml, "fo:margin-right", Points(print.Right));

        // Here the header stands between the margin and the cells, and in Excel it stands in the margin.
        Set(xml, "fo:margin-top", Points(up ? Math.Min(print.HeaderAt, print.Top) : print.Top));
        Set(xml, "fo:margin-bottom", Points(down ? Math.Min(print.FooterAt, print.Bottom) : print.Bottom));
        Set(xml, "style:print-page-order", print.OverFirst ? "ltr" : "ttb");
        Set(xml, "style:first-page-number", print.FirstPage is { } first and > 0 ? Text(first) : "continue");
        Set(xml, "style:table-centering", (print.CenterAcross, print.CenterDown) switch { (true, true) => "both", (true, _) => "horizontal", (_, true) => "vertical", _ => null });
        Set(xml, "style:print", "charts drawings objects zero-values" + (print.Gridlines ? " grid" : string.Empty) + (print.Headings ? " headers" : string.Empty));
        if (print.Fit)
        {
            Set(xml, "style:scale-to-X", print.FitWide > 0 ? Text(print.FitWide) : null);
            Set(xml, "style:scale-to-Y", print.FitTall > 0 ? Text(print.FitTall) : null);
        }
        else
        {
            Set(xml, "style:scale-to", Text(Math.Round(print.Scale * 100)) + "%");
        }

        xml.WriteEndElement();
        Room("style:header-style", up, print.Top - print.HeaderAt, "fo:margin-bottom");
        Room("style:footer-style", down, print.Bottom - print.FooterAt, "fo:margin-top");
        xml.WriteEndElement();

        static bool Any(params ReadOnlySpan<string?> codes)
        {
            foreach (var code in codes)
            {
                if (!string.IsNullOrEmpty(code))
                {
                    return true;
                }
            }

            return false;
        }

        void Room(string part, bool on, float room, string margin)
        {
            Start(xml, part);
            if (on)
            {
                Start(xml, "style:header-footer-properties");
                Set(xml, "svg:height", Points(Math.Max(1, room)));
                Set(xml, "fo:margin-left", "0pt");
                Set(xml, "fo:margin-right", "0pt");
                Set(xml, margin, "0pt");
                xml.WriteEndElement();
            }

            xml.WriteEndElement();
        }
    }

    [GeneratedRegex("(?<page>4999\\d{5}|5000\\d{5})|(?<count>700000000)|(?<sheet>\uE001)|(?<file>\uE002)|(?<date>03/05/1807)|(?<time>03:07)", RegexOptions.ExplicitCapture, 2000)]
    private static partial Regex Marks();

    private static void Header(XmlWriter xml, string name, List<Piece>[]? parts, Dictionary<Look, int> looks)
    {
        Start(xml, name);
        if (parts is null || parts.All(p => p.Count == 0))
        {
            Set(xml, "style:display", "false");
            xml.WriteEndElement();
            return;
        }

        for (var i = 0; i < 3; i++)
        {
            Start(xml, i switch { 0 => "style:region-left", 1 => "style:region-center", _ => "style:region-right" });
            Start(xml, "text:p");
            var after = true;
            foreach (var piece in parts[i].OfType<TextPiece>())
            {
                var lines = piece.Text.Split('\n');
                for (var l = 0; l < lines.Length; l++)
                {
                    if (l > 0)
                    {
                        xml.WriteEndElement();
                        Start(xml, "text:p");
                        after = true;
                    }

                    if (lines[l].Length > 0)
                    {
                        Start(xml, "text:span");
                        Set(xml, "text:style-name", "MT" + looks[piece.Look]);
                        Fields(lines[l], ref after);
                        xml.WriteEndElement();
                    }
                }
            }

            xml.WriteEndElement();
            xml.WriteEndElement();
        }

        xml.WriteEndElement();

        void Fields(string text, ref bool after)
        {
            var from = 0;
            foreach (Match mark in Marks().Matches(text))
            {
                Words(xml, text[from..mark.Index], ref after);
                from = mark.Index + mark.Length;
                after = false;
                var field = mark.Groups["page"].Success ? "text:page-number" : mark.Groups["count"].Success ? "text:page-count" : mark.Groups["sheet"].Success ? "text:sheet-name" : mark.Groups["file"].Success ? "text:title" : mark.Groups["date"].Success ? "text:date" : "text:time";
                Start(xml, field);
                if (field == "text:page-number" && int.Parse(mark.Value, CultureInfo.InvariantCulture) - PageMark is var more and not 0)
                {
                    Set(xml, "text:page-adjust", Text(more));
                }

                xml.WriteString("1");
                xml.WriteEndElement();
            }

            Words(xml, text[from..], ref after);
        }
    }

    private void Settings(XmlWriter xml)
    {
        Start(xml, "office:settings");
        Start(xml, "config:config-item-set");
        Set(xml, "config:name", "ooo:view-settings");
        Start(xml, "config:config-item-map-indexed");
        Set(xml, "config:name", "Views");
        Start(xml, "config:config-item-map-entry");
        Item("ViewId", "string", "view1");
        Start(xml, "config:config-item-map-named");
        Set(xml, "config:name", "Tables");
        for (var i = 0; i < _book.Sheets.Count; i++)
        {
            var sheet = _book.Sheets[i];
            Start(xml, "config:config-item-map-entry");
            Set(xml, "config:name", _names[i]);
            if (sheet.FrozenColumns > 0 || sheet.FrozenRows > 0)
            {
                Item("HorizontalSplitMode", "short", sheet.FrozenColumns > 0 ? "2" : "0");
                Item("VerticalSplitMode", "short", sheet.FrozenRows > 0 ? "2" : "0");
                Item("HorizontalSplitPosition", "int", Text(sheet.FrozenColumns));
                Item("VerticalSplitPosition", "int", Text(sheet.FrozenRows));
                Item("ActiveSplitRange", "short", sheet.FrozenRows == 0 ? "1" : sheet.FrozenColumns == 0 ? "2" : "3");
                Item("PositionLeft", "int", "0");
                Item("PositionRight", "int", Text(sheet.FrozenColumns));
                Item("PositionTop", "int", "0");
                Item("PositionBottom", "int", Text(sheet.FrozenRows));
            }

            Item("ShowZeroValues", "boolean", sheet.ShowZeros ? "true" : "false");
            Item("ShowGrid", "boolean", sheet.Gridlines ? "true" : "false");
            xml.WriteEndElement();
        }

        xml.WriteEndElement();
        Item("ActiveTable", "string", _names[Math.Max(0, _book.Sheets.FindIndex(s => !s.Hidden))]);
        xml.WriteEndElement();
        xml.WriteEndElement();
        xml.WriteEndElement();
        xml.WriteEndElement();

        void Item(string name, string type, string value)
        {
            Start(xml, "config:config-item");
            Set(xml, "config:name", name);
            Set(xml, "config:type", type);
            xml.WriteString(value);
            xml.WriteEndElement();
        }
    }
}
