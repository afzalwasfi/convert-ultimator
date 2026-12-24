using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;

namespace ConvertUltimator.Core.Converters.Documents.Tables;

/// <summary>Writes rows of text as an Excel workbook. Clear numbers and dates become real ones; anything that would lose something, such as 00123, stays text.</summary>
internal static class XlsxWriter
{
    private const int MostRows = 1_048_576;
    private const int MostColumns = 16_384;
    private const int MostLetters = 32_767;
    private const string X = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

    // Places in the list of styles below.
    private const int TextStyle = 1;
    private const int DateStyle = 2;
    private const int DateTimeStyle = 3;
    private const int GroupedStyle = 4;
    private const int WrapStyle = 5;
    private const int DecimalStyle = 6;
    private const int MostDecimals = 9;

    /// <returns>Something the user should know, or null.</returns>
    public static string? Write(IEnumerable<string[]> rows, string path, CancellationToken ct)
    {
        using var file = File.Create(path);
        using var zip = new ZipArchive(file, ZipArchiveMode.Create);
        var sheets = 0;
        var cut = false;
        using (var source = rows.GetEnumerator())
        {
            var more = source.MoveNext();
            do
            {
                using var part = zip.CreateEntry($"xl/worksheets/sheet{++sheets}.xml", CompressionLevel.Fastest).Open();
                more = WriteSheet(part, source, more, ref cut, ct);
            }
            while (more);
        }

        var all = Enumerable.Range(1, sheets).ToList();
        Add("xl/workbook.xml", $"""<workbook xmlns="{X}" xmlns:r="{R}"><sheets>{string.Concat(all.Select(n => $"<sheet name=\"Sheet{n}\" sheetId=\"{n}\" r:id=\"s{n}\"/>"))}</sheets></workbook>""");
        Add("xl/_rels/workbook.xml.rels", $"""<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">{string.Concat(all.Select(n => $"<Relationship Id=\"s{n}\" Type=\"{R}/worksheet\" Target=\"worksheets/sheet{n}.xml\"/>"))}<Relationship Id="styles" Type="{R}/styles" Target="styles.xml"/></Relationships>""");
        Add("xl/styles.xml", Styles());
        Add("_rels/.rels", $"""<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="r1" Type="{R}/officeDocument" Target="xl/workbook.xml"/></Relationships>""");
        const string kind = "application/vnd.openxmlformats-officedocument.spreadsheetml";
        Add("[Content_Types].xml", $"""<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/xl/workbook.xml" ContentType="{kind}.sheet.main+xml"/><Override PartName="/xl/styles.xml" ContentType="{kind}.styles+xml"/>{string.Concat(all.Select(n => $"<Override PartName=\"/xl/worksheets/sheet{n}.xml\" ContentType=\"{kind}.worksheet+xml\"/>"))}</Types>""");
        return cut ? "Some cells or rows were longer than Excel allows and were cut."
            : sheets > 1 ? $"It has more rows than fit on one Excel sheet, so it was split over {sheets} sheets." : null;

        void Add(string name, string text)
        {
            using var part = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
            part.Write("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n");
            part.Write(text);
        }
    }

    /// <returns>Whether there are rows left for another sheet.</returns>
    private static bool WriteSheet(Stream part, IEnumerator<string[]> source, bool more, ref bool cut, CancellationToken ct)
    {
        // The widths come before the rows, so they are judged by the first ones.
        var first = new List<string[]>();
        for (; more && first.Count < 500; more = source.MoveNext())
        {
            first.Add(source.Current);
        }

        using var xml = XmlWriter.Create(part, new XmlWriterSettings { Encoding = new UTF8Encoding(false), CheckCharacters = false });
        xml.WriteStartDocument(true);
        xml.WriteStartElement("worksheet", X);

        // Printed or turned into a PDF, all columns fit the width of the page.
        xml.WriteRaw("<sheetPr><pageSetUpPr fitToPage=\"1\"/></sheetPr>");
        var widths = Widths(first);
        if (widths.Count > 0)
        {
            xml.WriteStartElement("cols", X);
            for (var i = 0; i < widths.Count; i++)
            {
                xml.WriteRaw(string.Create(CultureInfo.InvariantCulture, $"<col min=\"{i + 1}\" max=\"{i + 1}\" width=\"{widths[i]}\" customWidth=\"1\"/>"));
            }

            xml.WriteEndElement();
        }

        xml.WriteStartElement("sheetData", X);
        var number = 0;
        foreach (var row in first)
        {
            WriteRow(xml, row, ++number, ref cut);
        }

        for (; more && number < MostRows; more = source.MoveNext())
        {
            if (number % 1000 == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            WriteRow(xml, source.Current, ++number, ref cut);
        }

        xml.WriteEndElement();
        xml.WriteRaw($"<pageMargins left=\"0.4\" right=\"0.4\" top=\"0.5\" bottom=\"0.5\" header=\"0.3\" footer=\"0.3\"/><pageSetup paperSize=\"9\" orientation=\"{(widths.Sum() > 95 ? "landscape" : "portrait")}\" fitToHeight=\"0\"/>");
        xml.WriteEndElement();
        xml.WriteEndDocument();
        return more;
    }

    private static List<int> Widths(List<string[]> rows)
    {
        var widths = new List<int>();
        foreach (var row in rows)
        {
            for (var c = 0; c < Math.Min(row.Length, MostColumns); c++)
            {
                if (c == widths.Count)
                {
                    widths.Add(8);
                }

                widths[c] = Math.Max(widths[c], Math.Min(50, Room(row[c])));
            }
        }

        return widths;
    }

    /// <summary>In widths of a digit; Chinese and emoji take two, and only the longest line counts.</summary>
    private static int Room(string text)
    {
        var (most, line) = (0, 0);
        foreach (var c in text.Length > 200 ? text.AsSpan(0, 200) : text)
        {
            line = c == '\n' ? 0 : line + (c is >= '\u1100' and <= '\uD7FF' or >= '\uF900' and <= '\uFAFF' or >= '\uFF00' and <= '\uFF60' ? 2 : 1);
            most = Math.Max(most, line);
        }

        return most + 2;
    }

    private static void WriteRow(XmlWriter xml, string[] row, int number, ref bool cut)
    {
        if (row.Length > MostColumns)
        {
            cut = true;
        }

        xml.WriteStartElement("row", X);
        xml.WriteAttributeString("r", number.ToString(CultureInfo.InvariantCulture));
        for (var c = 0; c < Math.Min(row.Length, MostColumns); c++)
        {
            var text = row[c];
            if (text.Length == 0)
            {
                continue;
            }

            xml.WriteStartElement("c", X);
            xml.WriteAttributeString("r", Reference(c, number));
            var (value, style, type) = Understand(text);
            if (style > 0)
            {
                xml.WriteAttributeString("s", style.ToString(CultureInfo.InvariantCulture));
            }

            if (type is not null)
            {
                xml.WriteAttributeString("t", type);
            }

            if (type == "inlineStr")
            {
                // Text is stored as text, so "=1+1" from an untrusted file never becomes a formula.
                if (value.Length > MostLetters)
                {
                    value = value[..(MostLetters - (char.IsHighSurrogate(value[MostLetters - 1]) ? 1 : 0))];
                    cut = true;
                }

                xml.WriteStartElement("is", X);
                xml.WriteStartElement("t", X);
                xml.WriteAttributeString("xml", "space", null, "preserve");
                xml.WriteString(value);
                xml.WriteEndElement();
                xml.WriteEndElement();
            }
            else
            {
                xml.WriteElementString("v", X, value);
            }

            xml.WriteEndElement();
        }

        xml.WriteEndElement();
    }

    private static string Reference(int column, int row)
    {
        Span<char> letters = stackalloc char[3];
        var at = letters.Length;
        for (var n = column + 1; n > 0; n = (n - 1) / 26)
        {
            letters[--at] = (char)('A' + ((n - 1) % 26));
        }

        return string.Create(CultureInfo.InvariantCulture, $"{letters[at..]}{row}");
    }

    /// <summary>Only what comes out exactly as it went in is turned into a number or date.</summary>
    internal static (string Value, int Style, string? Type) Understand(string text)
    {
        if (text.Length <= 25 && (char.IsAsciiDigit(text[0]) || text[0] == '-'))
        {
            if (Number(text) is { } number)
            {
                return (number.Value, number.Style, null);
            }

            if (Date(text) is { } date)
            {
                return (date.Value, date.Style, null);
            }
        }

        if (text is "TRUE" or "FALSE")
        {
            return (text == "TRUE" ? "1" : "0", 0, "b");
        }

        var clean = TextFiles.DocumentText.Clean(text).ReplaceLineEndings("\n");
        return (clean, clean.Contains('\n') ? WrapStyle : DelimitedText.IsRisky(text) || char.IsAsciiDigit(text[0]) || text[0] is '-' or '+' ? TextStyle : 0, "inlineStr");
    }

    private static (string Value, int Style)? Number(string text)
    {
        var digits = text.AsSpan(text[0] == '-' ? 1 : 0);
        var dot = digits.IndexOf('.');
        var whole = dot < 0 ? digits : digits[..dot];
        var rest = dot < 0 ? [] : digits[(dot + 1)..];
        var grouped = false;
        if (whole.Contains(','))
        {
            // "1,234.50" is clear. "1,234" could be a price in half the world and a thousand in the other half.
            grouped = rest.Length > 0 && IsGrouped(whole);
            if (!grouped)
            {
                return null;
            }
        }

        var plain = grouped ? text.Replace(",", string.Empty, StringComparison.Ordinal) : text;
        var bare = plain.AsSpan(plain[0] == '-' ? 1 : 0);
        if (whole.Length == 0 || (dot >= 0 && rest.Length == 0) || bare.Length - (dot < 0 ? 0 : 1) > 15 || rest.Length > MostDecimals
            || (whole.Length > 1 && whole[0] == '0') || bare.IndexOfAnyExcept("0123456789.") >= 0 || rest.Contains('.') || plain == "-0")
        {
            return null;
        }

        return (plain, grouped && rest.Length == 2 ? GroupedStyle : rest.Length > 0 ? DecimalStyle + rest.Length - 1 : 0);

        static bool IsGrouped(ReadOnlySpan<char> whole)
        {
            var groups = whole.ToString().Split(',');
            return groups[0].Length is >= 1 and <= 3 && groups.Skip(1).All(g => g.Length == 3);
        }
    }

    /// <summary>2026-12-24 and 2026-12-24 18:30, which mean the same everywhere. 03/04/2026 doesn't, so it stays text.</summary>
    private static (string Value, int Style)? Date(string text)
    {
        string[] times = ["yyyy-MM-dd HH:mm", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-ddTHH:mm", "yyyy-MM-ddTHH:mm:ss"];
        var day = DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date);
        if ((!day && !DateTime.TryParseExact(text, times, CultureInfo.InvariantCulture, DateTimeStyles.None, out date)) || date < new DateTime(1900, 3, 1))
        {
            return null;
        }

        return ((date - new DateTime(1899, 12, 30)).TotalDays.ToString("R", CultureInfo.InvariantCulture), day ? DateStyle : DateTimeStyle);
    }

    private static string Styles()
    {
        var decimals = Enumerable.Range(1, MostDecimals).ToList();
        return $"""
            <styleSheet xmlns="{X}"><numFmts count="{decimals.Count + 2}"><numFmt numFmtId="164" formatCode="yyyy\-mm\-dd"/><numFmt numFmtId="165" formatCode="yyyy\-mm\-dd\ hh:mm:ss"/>{string.Concat(decimals.Select(d => $"<numFmt numFmtId=\"{165 + d}\" formatCode=\"0.{new string('0', d)}\"/>"))}</numFmts><fonts count="1"><font><sz val="11"/><name val="Calibri"/><family val="2"/></font></fonts><fills count="2"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill></fills><borders count="1"><border><left/><right/><top/><bottom/><diagonal/></border></borders><cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs><cellXfs count="{decimals.Count + 6}"><xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/><xf numFmtId="49" fontId="0" fillId="0" borderId="0" xfId="0" quotePrefix="1" applyNumberFormat="1"/>{Xf(164)}{Xf(165)}{Xf(4)}<xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0" applyAlignment="1"><alignment vertical="top" wrapText="1"/></xf>{string.Concat(decimals.Select(d => Xf(165 + d)))}</cellXfs><cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles></styleSheet>
            """;

        static string Xf(int format) => $"<xf numFmtId=\"{format}\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyNumberFormat=\"1\"/>";
    }
}
