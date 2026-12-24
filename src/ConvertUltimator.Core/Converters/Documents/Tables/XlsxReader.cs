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

    private static Sheet ReadSheet(XmlReader xml, string name, List<string> shared, List<ShownNumber> formats, bool from1904, ref long budget, CancellationToken ct)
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
                    _ => style.Show(value, from1904),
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

    private static List<ShownNumber> Formats(XElement? styles)
    {
        var codes = (styles?.Descendants().Where(e => e.Name.LocalName == "numFmt") ?? []).Where(e => e.Attribute("numFmtId") is not null)
            .GroupBy(e => e.Attribute("numFmtId")!.Value).ToDictionary(g => g.Key, g => g.First().Attribute("formatCode")?.Value ?? string.Empty);
        return [.. (styles?.Elements().FirstOrDefault(e => e.Name.LocalName == "cellXfs")?.Elements() ?? []).Select(x =>
        {
            var id = x.Attribute("numFmtId")?.Value ?? "0";
            return codes.TryGetValue(id, out var code) ? ShownNumber.Of(code) : id switch
            {
                "1" or "3" => default,
                "2" or "4" or "39" or "40" => new ShownNumber(ShownKind.Fixed, 2),
                "9" => new ShownNumber(ShownKind.Percent),
                "10" => new ShownNumber(ShownKind.Percent, 2),
                "14" or "15" or "16" or "17" => new ShownNumber(ShownKind.Date),
                "18" or "19" or "20" or "21" or "45" or "46" or "47" => new ShownNumber(ShownKind.Time),
                "22" => new ShownNumber(ShownKind.DateTime),
                _ => default,
            };
        })];
    }
}
