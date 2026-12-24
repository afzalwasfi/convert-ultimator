using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace ConvertUltimator.Core.Converters.Documents.Tables;

/// <summary>Reads what the cells of a workbook show: formulas give their last result, dates look like dates.</summary>
internal static class XlsxReader
{
    private const int MostRows = 1_048_576;
    private const int MostColumns = 16_384;
    private const long MostCells = 30_000_000;

    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

    private enum Kind
    {
        General,
        Date,
        Time,
        DateTime,
        Percent,
        Fixed,
        Padded,
    }

    /// <param name="Digits">Decimals, or for <see cref="Kind.Padded"/> the length.</param>
    private readonly record struct Format(Kind Kind, int Digits = 0);

    public static List<Sheet> Read(string path, CancellationToken ct)
    {
        using var zip = new ZipGuard(path);
        var main = zip.Xml("_rels/.rels")?.Root?.Elements().FirstOrDefault(e => ((string?)e.Attribute("Type"))?.EndsWith("/officeDocument", StringComparison.Ordinal) == true)?.Attribute("Target")?.Value;
        var book = main is null ? "xl/workbook.xml" : ZipGuard.Resolve(string.Empty, main);
        if (zip.Xml(book)?.Root is not { } root)
        {
            throw new ConversionException("This Excel workbook is damaged: its list of sheets is missing.");
        }

        var links = (zip.Xml(ZipGuard.Resolve(book, "_rels/" + book[(book.LastIndexOf('/') + 1)..] + ".rels"))?.Root?.Elements() ?? [])
            .Where(e => e.Attribute("Id") is not null && e.Attribute("Target") is not null).GroupBy(e => e.Attribute("Id")!.Value).ToDictionary(g => g.Key, g => ZipGuard.Resolve(book, g.First().Attribute("Target")!.Value));
        var from1904 = root.Elements().FirstOrDefault(e => e.Name.LocalName == "workbookPr")?.Attribute("date1904")?.Value is "1" or "true";
        var formats = Formats(zip.Xml(ZipGuard.Resolve(book, "styles.xml"))?.Root);
        var shared = Shared(zip, ZipGuard.Resolve(book, "sharedStrings.xml"), ct);

        var sheets = new List<Sheet>();
        var budget = MostCells;
        foreach (var sheet in root.Descendants().Where(e => e.Name.LocalName == "sheet"))
        {
            var id = sheet.Attributes().FirstOrDefault(a => a.Name.LocalName == "id" && a.Name.Namespace != XNamespace.None)?.Value ?? (string?)sheet.Attribute(R + "id");
            if (id is not null && links.TryGetValue(id, out var part) && part.Contains("sheet", StringComparison.OrdinalIgnoreCase) && !part.Contains("chartsheet", StringComparison.OrdinalIgnoreCase) && zip.Has(part))
            {
                using var reader = zip.XmlReader(part);
                sheets.Add(ReadSheet(reader, (string?)sheet.Attribute("name") ?? "Sheet", shared, formats, from1904, ref budget, ct));
            }
        }

        // Empty sheets come with every new workbook.
        var used = sheets.Where(s => s.Rows.Count > 0).ToList();
        return used.Count > 0 ? used : [.. sheets.Take(1)];
    }

    private static Sheet ReadSheet(XmlReader xml, string name, List<string> shared, List<Format> formats, bool from1904, ref long budget, CancellationToken ct)
    {
        var rows = new List<string[]>();
        var guarded = new HashSet<(int, int)>();
        var row = new List<string>();
        var number = -1;
        while (xml.Read())
        {
            if (xml.NodeType == XmlNodeType.Element && xml.LocalName == "row")
            {
                ct.ThrowIfCancellationRequested();
                EndRow();
                number = int.TryParse(xml.GetAttribute("r"), NumberStyles.None, CultureInfo.InvariantCulture, out var r) && r is > 0 and <= MostRows && r - 1 > number ? r - 1 : number + 1;
                if (number >= MostRows)
                {
                    throw new ConversionException("This workbook has more rows than Excel allows, so it may be damaged.");
                }
            }
            else if (xml.NodeType == XmlNodeType.Element && xml.LocalName == "c")
            {
                var column = Column(xml.GetAttribute("r")) is var c and >= 0 ? c : row.Count;
                var type = xml.GetAttribute("t");
                var style = int.TryParse(xml.GetAttribute("s"), NumberStyles.None, CultureInfo.InvariantCulture, out var s) && s < formats.Count ? formats[s] : default;
                var value = CellText(xml);
                if (value.Length == 0 || column >= MostColumns)
                {
                    continue;
                }

                budget -= Math.Max(1, column + 1 - row.Count);
                if (budget < 0)
                {
                    throw new ConversionException("This workbook has too many cells to convert at once.");
                }

                while (row.Count <= column)
                {
                    row.Add(string.Empty);
                }

                var words = type is "s" or "str" or "inlineStr";
                row[column] = type switch
                {
                    "s" => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var i) && i < shared.Count ? shared[i] : string.Empty,
                    "str" or "inlineStr" or "e" => Unescape(value),
                    "b" => value == "1" ? "TRUE" : "FALSE",
                    "d" => value,
                    _ => Shown(value, style, from1904),
                };
                if (words && DelimitedText.IsRisky(row[column]))
                {
                    guarded.Add((number, column));
                }
            }
        }

        EndRow();
        return new Sheet(name, rows, guarded);

        void EndRow()
        {
            if (row.Count > 0)
            {
                while (rows.Count < number)
                {
                    rows.Add([]);
                }

                rows.Add([.. row]);
                row.Clear();
            }
        }
    }

    /// <summary>The value of the cell the reader is at; it ends on the cell's end tag.</summary>
    private static string CellText(XmlReader xml)
    {
        if (xml.IsEmptyElement)
        {
            return string.Empty;
        }

        var depth = xml.Depth;
        var text = new StringBuilder();
        var skipped = 0;
        var wanted = false;
        while (xml.Read() && xml.Depth > depth)
        {
            if (xml.NodeType == XmlNodeType.Element)
            {
                // Not "f", the formula, nor reading aids for Japanese.
                skipped = xml.LocalName is "rPh" && !xml.IsEmptyElement ? xml.Depth : skipped;
                wanted = xml.LocalName is "v" or "t" && !xml.IsEmptyElement;
            }
            else if (xml.NodeType == XmlNodeType.EndElement)
            {
                skipped = xml.Depth == skipped ? 0 : skipped;
                wanted = false;
            }
            else if (wanted && skipped == 0 && xml.NodeType is XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.SignificantWhitespace or XmlNodeType.Whitespace)
            {
                text.Append(wanted && skipped == 0 ? xml.Value : string.Empty);
            }
        }

        return text.ToString();
    }

    private static List<string> Shared(ZipGuard zip, string part, CancellationToken ct)
    {
        var all = new List<string>();
        if (!zip.Has(part))
        {
            return all;
        }

        using var xml = zip.XmlReader(part);
        while (xml.Read())
        {
            if (xml.NodeType == XmlNodeType.Element && xml.LocalName == "si")
            {
                ct.ThrowIfCancellationRequested();
                all.Add(Unescape(CellText(xml)));
            }
        }

        return all;
    }

    /// <summary>Excel writes characters XML can't hold as _x000D_.</summary>
    private static string Unescape(string text) => text.Contains("_x", StringComparison.Ordinal) ? XmlConvert.DecodeName(text) : text;

    /// <summary>"BC12" is column 54.</summary>
    private static int Column(string? reference)
    {
        var column = 0;
        foreach (var c in reference ?? string.Empty)
        {
            if (c is < 'A' or > 'Z' || column > MostColumns)
            {
                break;
            }

            column = (column * 26) + (c - 'A' + 1);
        }

        return column - 1;
    }

    private static string Shown(string value, Format format, bool from1904)
    {
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
        {
            return value;
        }

        switch (format.Kind)
        {
            case Kind.Date or Kind.Time or Kind.DateTime when number is >= 0 and < 2_958_466:
                // Excel believes 1900 was a leap year, so days before March are one off.
                var day = new DateTime(1899, 12, 30).AddSeconds(Math.Round((number + (from1904 ? 1462 : number < 60 ? 1 : 0)) * 86400));
                return format.Kind == Kind.Time && number < 1 ? day.ToString("HH:mm:ss", CultureInfo.InvariantCulture)
                    : day.ToString(format.Kind == Kind.Date && day.TimeOfDay == TimeSpan.Zero ? "yyyy-MM-dd" : "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            case Kind.Percent:
                return Decimals(number * 100, format.Digits) + "%";
            case Kind.Fixed:
                return Decimals(number, format.Digits);
            case Kind.Padded when number == Math.Floor(number) && Math.Abs(number) < 1e15:
                return ((long)number).ToString("D" + format.Digits.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
            default:
                return Plain(number);
        }
    }

    /// <summary>With at least the shown decimals, but never dropping any that are there.</summary>
    private static string Decimals(double number, int digits)
    {
        var plain = Plain(number);
        if (plain.Contains('E'))
        {
            return plain;
        }

        var dot = plain.IndexOf('.');
        var have = dot < 0 ? 0 : plain.Length - dot - 1;
        return have >= digits ? plain : plain + (dot < 0 ? "." : string.Empty) + new string('0', digits - have);
    }

    /// <summary>15 digits, like Excel: 0.1 + 0.2 is 0.3, not 0.30000000000000004.</summary>
    private static string Plain(double number)
    {
        var text = number.ToString("G15", CultureInfo.InvariantCulture);
        return text.Contains('E') && Math.Abs(number) is < 1e15 and > 1e-10 ? ((decimal)number).ToString("0.###############", CultureInfo.InvariantCulture) : text;
    }

    private static List<Format> Formats(XElement? styles)
    {
        var codes = (styles?.Descendants().Where(e => e.Name.LocalName == "numFmt") ?? []).Where(e => e.Attribute("numFmtId") is not null)
            .GroupBy(e => e.Attribute("numFmtId")!.Value).ToDictionary(g => g.Key, g => g.First().Attribute("formatCode")?.Value ?? string.Empty);
        return [.. (styles?.Elements().FirstOrDefault(e => e.Name.LocalName == "cellXfs")?.Elements() ?? []).Select(x =>
        {
            var id = x.Attribute("numFmtId")?.Value ?? "0";
            return codes.TryGetValue(id, out var code) ? Understand(code) : id switch
            {
                "1" or "3" => default,
                "2" or "4" or "39" or "40" => new Format(Kind.Fixed, 2),
                "9" => new Format(Kind.Percent),
                "10" => new Format(Kind.Percent, 2),
                "14" or "15" or "16" or "17" => new Format(Kind.Date),
                "18" or "19" or "20" or "21" or "45" or "46" or "47" => new Format(Kind.Time),
                "22" => new Format(Kind.DateTime),
                _ => default,
            };
        })];
    }

    private static Format Understand(string code)
    {
        // Only the part for positive numbers, without colours, currencies and words in quotes.
        var bare = new StringBuilder();
        for (var i = 0; i < code.Length && code[i] != ';'; i++)
        {
            switch (code[i])
            {
                case '"': i = code.IndexOf('"', i + 1) is var q and > 0 ? q : code.Length; break;
                case '[':
                    var end = code.IndexOf(']', i) is var b and > 0 ? b : code.Length;
                    bare.Append(code.AsSpan(i, Math.Min(end + 1, code.Length) - i) is "[h]" or "[hh]" or "[H]" or "[HH]" ? "h" : string.Empty);
                    i = end;
                    break;
                case '\\' or '_' or '*': i++; break;
                default: bare.Append(char.ToLowerInvariant(code[i])); break;
            }
        }

        var text = bare.ToString();
        if (text.Contains("general", StringComparison.Ordinal))
        {
            return default;
        }

        var date = text.AsSpan().IndexOfAny('y', 'd') >= 0;
        var time = text.AsSpan().IndexOfAny('h', 's') >= 0;
        if (date || time || (text.Contains('m') && !text.Contains('0') && !text.Contains('#')))
        {
            return new Format(date && time ? Kind.DateTime : time ? Kind.Time : Kind.Date);
        }

        var digits = text.IndexOf('.') is var dot and >= 0 ? text.Skip(dot + 1).TakeWhile(c => c == '0').Count() : 0;
        return text.Contains('%') ? new Format(Kind.Percent, digits)
            : digits > 0 ? new Format(Kind.Fixed, digits)
            : text.Length > 1 && text.All(c => c == '0') ? new Format(Kind.Padded, Math.Min(text.Length, 40))
            : default;
    }
}
