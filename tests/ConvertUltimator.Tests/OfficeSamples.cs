using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using ConvertUltimator.Core;
using ConvertUltimator.Core.Converters.Documents;
using ConvertUltimator.Core.Formats;
using ImageMagick;
using SkiaSharp;

namespace ConvertUltimator.Tests;

/// <summary>Documents made in code, all with the same words in them.</summary>
internal static class OfficeSamples
{
    public const string English = "Plain words, bold words";
    public const string Arabic = "مرحبا بالعالم";
    public const string Urdu = "یہ اردو کا ایک جملہ ہے";
    public const string Chinese = "你好，世界";
    public const string Emoji = "😀👩‍👩‍👧";

    public static readonly string[] Words = ["Quarterly report", "Second chapter", "First point", "Nested point", "Step one", "Fruit", "Apples", "1.50", Arabic, Urdu, Chinese, Emoji];

    public static readonly string Picture = System.Convert.ToBase64String(Photo(60, 40, MagickFormat.Png));

    public static readonly string Markdown = $"""
        # Quarterly report

        Plain words, **bold words**, *slanted words*, `code words`, ~~old words~~ and [a link](https://example.com/a?b=1&c=2).

        - First point
          - Nested point
        - Last point

        1. Step one
        2. Step two

        ## Second chapter

        {Arabic}

        {Urdu}

        {Chinese} {Emoji}

        > Wise words

        | Fruit | Price |
        | --- | ---: |
        | Apples | 1.50 |
        | Pears \| plums | 2 |

        ```csharp
        var x = 1 < 2;
            indented();
        ```

        ![A red box](data:image/png;base64,{Picture})
        """;

    /// <summary>A file as bytes. Native code must not open it by path: FFmpeg started by another test would keep it locked.</summary>
    public static byte[] Bytes(string path) => File.ReadAllBytes(path);

    public static byte[] Photo(int width, int height, MagickFormat format, int quality = 95)
    {
        ConvertUltimator.Core.Converters.Images.MagickSetup.Ensure();
        using var image = new MagickImage(new MagickColor("#d03020"), (uint)width, (uint)height) { Quality = (uint)quality };
        return image.ToByteArray(format);
    }

    /// <summary>Colours that flow into each other with a little grain, like a photo.</summary>
    public static byte[] Noise(int width, int height, SKEncodedImageFormat format, int quality = 97)
    {
        var random = new Random(1);
        var pixels = new SKColor[width * height];
        for (var i = 0; i < pixels.Length; i++)
        {
            var (x, y, grain) = ((double)(i % width) / width, (double)(i / width) / height, random.Next(12));
            pixels[i] = new SKColor((byte)((x * 200) + grain), (byte)((y * 200) + grain), (byte)((Math.Abs(Math.Sin(x * y * 9)) * 200) + grain));
        }

        using var image = new SKBitmap(width, height) { Pixels = pixels };
        using var data = image.Encode(format, quality);
        return data.ToArray();
    }

    public static async Task<ConversionOutput> Convert(IConverter converter, string input, string to, string folder, ConvertOptions? options = null, CancellationToken? ct = null)
    {
        var from = FileFormats.OfFile(input)!;
        var work = Directory.CreateDirectory(Path.Combine(folder, Guid.NewGuid().ToString("N"), "work")).FullName;
        var request = new ConversionRequest([input], from, FileFormats.Get(to), Path.Combine(Path.GetDirectoryName(work)!, "result." + to), work, options ?? new ConvertOptions());
        Assert.True(converter.Score(from, request.To, request.Options) > 0, $"{from.Id} to {to} is not offered.");
        return await converter.ConvertAsync(request, new Progress<double>(), ct ?? TestContext.Current.CancellationToken);
    }

    public static string Write(string folder, string name, string text)
    {
        var path = Path.Combine(folder, name);
        File.WriteAllText(path, text, new UTF8Encoding(false));
        return path;
    }

    public static string Zip(string path, params (string Name, string Text)[] parts)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, text) in parts)
        {
            using var writer = new StreamWriter(zip.CreateEntry(name, name == "mimetype" ? CompressionLevel.NoCompression : CompressionLevel.Optimal).Open(), new UTF8Encoding(false));
            writer.Write(text);
        }

        return path;
    }

    public static string Part(string path, string name)
    {
        using var zip = ZipFile.OpenRead(path);
        using var reader = new StreamReader(zip.GetEntry(name)!.Open());
        return reader.ReadToEnd();
    }

    public static string Workbook(string path, params (string Name, string Rows)[] sheets)
    {
        const string x = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        const string r = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        const string p = "http://schemas.openxmlformats.org/package/2006";
        return Zip(path, [
            ("[Content_Types].xml", $"""<Types xmlns="{p}/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/><Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/><Override PartName="/xl/sharedStrings.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sharedStrings+xml"/>{string.Concat(sheets.Select((_, i) => $"<Override PartName=\"/xl/worksheets/sheet{i + 1}.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>"))}</Types>"""),
            ("_rels/.rels", $"""<Relationships xmlns="{p}/relationships"><Relationship Id="r1" Type="{r}/officeDocument" Target="xl/workbook.xml"/></Relationships>"""),
            ("xl/workbook.xml", $"""<workbook xmlns="{x}" xmlns:r="{r}"><sheets>{string.Concat(sheets.Select((s, i) => $"<sheet name=\"{s.Name}\" sheetId=\"{i + 1}\" r:id=\"r{i + 1}\"/>"))}</sheets></workbook>"""),
            ("xl/_rels/workbook.xml.rels", $"""<Relationships xmlns="{p}/relationships">{string.Concat(sheets.Select((_, i) => $"<Relationship Id=\"r{i + 1}\" Type=\"{r}/worksheet\" Target=\"worksheets/sheet{i + 1}.xml\"/>"))}<Relationship Id="s" Type="{r}/styles" Target="styles.xml"/><Relationship Id="t" Type="{r}/sharedStrings" Target="sharedStrings.xml"/></Relationships>"""),
            ("xl/styles.xml", $"""<styleSheet xmlns="{x}"><numFmts count="3"><numFmt numFmtId="170" formatCode="dd/mm/yyyy"/><numFmt numFmtId="171" formatCode="[Red]&quot;day&quot;\ 00000"/><numFmt numFmtId="172" formatCode="#,##0.00\ &quot;Rs&quot;"/></numFmts><fonts count="1"><font><sz val="11"/><name val="Calibri"/></font></fonts><fills count="1"><fill><patternFill patternType="none"/></fill></fills><borders count="1"><border/></borders><cellStyleXfs count="1"><xf/></cellStyleXfs><cellXfs count="6"><xf/><xf numFmtId="14"/><xf numFmtId="170"/><xf numFmtId="171"/><xf numFmtId="172"/><xf numFmtId="10"/></cellXfs></styleSheet>"""),
            ("xl/sharedStrings.xml", $"""<sst xmlns="{x}"><si><t>Fruit</t></si><si><r><t>App</t></r><r><t>les</t></r></si></sst>"""),
            .. sheets.Select((s, i) => ($"xl/worksheets/sheet{i + 1}.xml", $"""<worksheet xmlns="{x}"><cols><col min="1" max="5" width="16" customWidth="1"/></cols><sheetData>{s.Rows}</sheetData></worksheet>""")),
        ]);
    }

    /// <summary>Two slides.</summary>
    public static string Slides(string path)
    {
        const string p = "http://schemas.openxmlformats.org/presentationml/2006/main";
        const string a = "http://schemas.openxmlformats.org/drawingml/2006/main";
        const string r = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        const string pack = "http://schemas.openxmlformats.org/package/2006";
        const string kind = "application/vnd.openxmlformats-officedocument.presentationml";
        const string ns = $"xmlns:p=\"{p}\" xmlns:a=\"{a}\" xmlns:r=\"{r}\"";
        const string group = "<p:nvGrpSpPr><p:cNvPr id=\"1\" name=\"\"/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr><p:grpSpPr/>";
        string Slide(string text) => $"""<p:sld {ns}><p:cSld><p:bg><p:bgPr><a:solidFill><a:srgbClr val="2050C0"/></a:solidFill><a:effectLst/></p:bgPr></p:bg><p:spTree>{group}<p:sp><p:nvSpPr><p:cNvPr id="2" name="t"/><p:cNvSpPr txBox="1"/><p:nvPr/></p:nvSpPr><p:spPr><a:xfrm><a:off x="914400" y="914400"/><a:ext cx="9144000" cy="2743200"/></a:xfrm><a:prstGeom prst="rect"><a:avLst/></a:prstGeom></p:spPr><p:txBody><a:bodyPr/><a:p><a:r><a:rPr lang="en-US" sz="4000"/><a:t>{text}</a:t></a:r></a:p></p:txBody></p:sp></p:spTree></p:cSld></p:sld>""";
        string Links(params string[] links) => $"""<Relationships xmlns="{pack}/relationships">{string.Concat(links.Select((l, i) => $"<Relationship Id=\"r{i + 1}\" Type=\"{r}/{l.Split('=')[0]}\" Target=\"{l.Split('=')[1]}\"/>"))}</Relationships>""";
        return Zip(
            path,
            ("[Content_Types].xml", $"""<Types xmlns="{pack}/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/ppt/presentation.xml" ContentType="{kind}.presentation.main+xml"/><Override PartName="/ppt/slides/slide1.xml" ContentType="{kind}.slide+xml"/><Override PartName="/ppt/slides/slide2.xml" ContentType="{kind}.slide+xml"/><Override PartName="/ppt/slideLayouts/slideLayout1.xml" ContentType="{kind}.slideLayout+xml"/><Override PartName="/ppt/slideMasters/slideMaster1.xml" ContentType="{kind}.slideMaster+xml"/><Override PartName="/ppt/theme/theme1.xml" ContentType="application/vnd.openxmlformats-officedocument.theme+xml"/></Types>"""),
            ("_rels/.rels", Links("officeDocument=ppt/presentation.xml")),
            ("ppt/presentation.xml", $"""<p:presentation {ns}><p:sldMasterIdLst><p:sldMasterId id="2147483648" r:id="r1"/></p:sldMasterIdLst><p:sldIdLst><p:sldId id="256" r:id="r2"/><p:sldId id="257" r:id="r3"/></p:sldIdLst><p:sldSz cx="12192000" cy="6858000"/><p:notesSz cx="6858000" cy="9144000"/></p:presentation>"""),
            ("ppt/_rels/presentation.xml.rels", Links("slideMaster=slideMasters/slideMaster1.xml", "slide=slides/slide1.xml", "slide=slides/slide2.xml", "theme=theme/theme1.xml")),
            ("ppt/slides/slide1.xml", Slide("Opening slide")),
            ("ppt/slides/slide2.xml", Slide("Closing " + Arabic)),
            ("ppt/slides/_rels/slide1.xml.rels", Links("slideLayout=../slideLayouts/slideLayout1.xml")),
            ("ppt/slides/_rels/slide2.xml.rels", Links("slideLayout=../slideLayouts/slideLayout1.xml")),
            ("ppt/slideLayouts/slideLayout1.xml", $"""<p:sldLayout {ns} type="blank"><p:cSld><p:spTree>{group}</p:spTree></p:cSld></p:sldLayout>"""),
            ("ppt/slideLayouts/_rels/slideLayout1.xml.rels", Links("slideMaster=../slideMasters/slideMaster1.xml")),
            ("ppt/slideMasters/slideMaster1.xml", $"""<p:sldMaster {ns}><p:cSld><p:spTree>{group}</p:spTree></p:cSld><p:clrMap bg1="lt1" tx1="dk1" bg2="lt2" tx2="dk2" accent1="accent1" accent2="accent2" accent3="accent3" accent4="accent4" accent5="accent5" accent6="accent6" hlink="hlink" folHlink="folHlink"/><p:sldLayoutIdLst><p:sldLayoutId id="2147483649" r:id="r1"/></p:sldLayoutIdLst></p:sldMaster>"""),
            ("ppt/slideMasters/_rels/slideMaster1.xml.rels", Links("slideLayout=../slideLayouts/slideLayout1.xml", "theme=../theme/theme1.xml")),
            ("ppt/theme/theme1.xml", $"""<a:theme xmlns:a="{a}" name="t"><a:themeElements><a:clrScheme name="c"><a:dk1><a:srgbClr val="000000"/></a:dk1><a:lt1><a:srgbClr val="FFFFFF"/></a:lt1><a:dk2><a:srgbClr val="000000"/></a:dk2><a:lt2><a:srgbClr val="FFFFFF"/></a:lt2>{string.Concat(Enumerable.Range(1, 6).Select(i => $"<a:accent{i}><a:srgbClr val=\"4472C4\"/></a:accent{i}>"))}<a:hlink><a:srgbClr val="0000FF"/></a:hlink><a:folHlink><a:srgbClr val="800080"/></a:folHlink></a:clrScheme><a:fontScheme name="f"><a:majorFont><a:latin typeface="Calibri"/><a:ea typeface=""/><a:cs typeface=""/></a:majorFont><a:minorFont><a:latin typeface="Calibri"/><a:ea typeface=""/><a:cs typeface=""/></a:minorFont></a:fontScheme><a:fmtScheme name="s"><a:fillStyleLst><a:solidFill><a:schemeClr val="phClr"/></a:solidFill><a:solidFill><a:schemeClr val="phClr"/></a:solidFill><a:solidFill><a:schemeClr val="phClr"/></a:solidFill></a:fillStyleLst><a:lnStyleLst><a:ln/><a:ln/><a:ln/></a:lnStyleLst><a:effectStyleLst><a:effectStyle><a:effectLst/></a:effectStyle><a:effectStyle><a:effectLst/></a:effectStyle><a:effectStyle><a:effectLst/></a:effectStyle></a:effectStyleLst><a:bgFillStyleLst><a:solidFill><a:schemeClr val="phClr"/></a:solidFill><a:solidFill><a:schemeClr val="phClr"/></a:solidFill><a:solidFill><a:schemeClr val="phClr"/></a:solidFill></a:bgFillStyleLst></a:fmtScheme></a:themeElements></a:theme>"""));
    }

    private static readonly string[] Lines = ["Quarterly report", "Plain words, bold words", "Nested point", "Second chapter", "Wise words", "Apples", "1.50", "indented();", Arabic, Urdu, Chinese + Emoji];

    public static string Rtf(string path)
    {
        var text = new StringBuilder(@"{\rtf1\ansi\deff0{\fonttbl{\f0 Calibri;}}");
        foreach (var line in Lines)
        {
            text.Append(@"\pard ").Append(string.Concat(line.Select(c => c < 128 ? c.ToString() : $@"\u{(short)c}?"))).Append(@"\par ");
        }

        File.WriteAllText(path, text.Append('}').ToString(), Encoding.ASCII);
        return path;
    }

    /// <summary>An OpenDocument file: text, sheet or slides.</summary>
    public static string Open(string path)
    {
        var kind = Path.GetExtension(path) switch { ".odt" => "text", ".ods" => "spreadsheet", _ => "presentation" };
        string Row(params string[] cells) => $"<table:table-row>{string.Concat(cells.Select(c => double.TryParse(c, System.Globalization.CultureInfo.InvariantCulture, out var n) && c[0] != '0' ? $"<table:table-cell office:value-type=\"float\" office:value=\"{c}\"><text:p>{c}</text:p></table:table-cell>" : $"<table:table-cell office:value-type=\"string\"><text:p>{c}</text:p></table:table-cell>"))}</table:table-row>";
        string Slide(string text) => $"<draw:page draw:name=\"{text[..3]}\" draw:master-page-name=\"m\" draw:style-name=\"dp\"><draw:frame svg:x=\"2cm\" svg:y=\"2cm\" svg:width=\"20cm\" svg:height=\"4cm\"><draw:text-box><text:p>{text}</text:p></draw:text-box></draw:frame></draw:page>";
        var body = kind switch
        {
            "text" => string.Concat(Lines.Select(l => $"<text:p>{l}</text:p>")),
            "spreadsheet" => $"<table:table table:name=\"First\">{Row("Fruit", "Code")}{Row("Apples", "00123", "1.5")}{Row(Arabic, Chinese, "24")}</table:table>",
            _ => Slide("Opening slide") + Slide("Closing " + Arabic),
        };
        const string names = "xmlns:office=\"urn:oasis:names:tc:opendocument:xmlns:office:1.0\" xmlns:text=\"urn:oasis:names:tc:opendocument:xmlns:text:1.0\" xmlns:table=\"urn:oasis:names:tc:opendocument:xmlns:table:1.0\" xmlns:draw=\"urn:oasis:names:tc:opendocument:xmlns:drawing:1.0\" xmlns:svg=\"urn:oasis:names:tc:opendocument:xmlns:svg-compatible:1.0\" xmlns:style=\"urn:oasis:names:tc:opendocument:xmlns:style:1.0\" xmlns:fo=\"urn:oasis:names:tc:opendocument:xmlns:xsl-fo-compatible:1.0\" office:version=\"1.3\"";
        const string blue = "<style:style style:name=\"dp\" style:family=\"drawing-page\"><style:drawing-page-properties draw:fill=\"solid\" draw:fill-color=\"#2050c0\"/></style:style>";
        var type = "application/vnd.oasis.opendocument." + kind;
        return Zip(
            path,
            ("mimetype", type),
            ("META-INF/manifest.xml", $"<manifest:manifest xmlns:manifest=\"urn:oasis:names:tc:opendocument:xmlns:manifest:1.0\" manifest:version=\"1.3\"><manifest:file-entry manifest:full-path=\"/\" manifest:media-type=\"{type}\"/><manifest:file-entry manifest:full-path=\"content.xml\" manifest:media-type=\"text/xml\"/><manifest:file-entry manifest:full-path=\"styles.xml\" manifest:media-type=\"text/xml\"/></manifest:manifest>"),
            ("styles.xml", $"<office:document-styles {names}><office:automatic-styles><style:page-layout style:name=\"pl\"><style:page-layout-properties fo:page-width=\"{(kind == "presentation" ? "33.867cm" : "21cm")}\" fo:page-height=\"{(kind == "presentation" ? "19.05cm" : "29.7cm")}\" fo:margin=\"1cm\"/></style:page-layout>{blue}</office:automatic-styles><office:master-styles><style:master-page style:name=\"m\" style:page-layout-name=\"pl\" draw:style-name=\"dp\"/></office:master-styles></office:document-styles>"),
            ("content.xml", $"<office:document-content {names}><office:automatic-styles>{blue}</office:automatic-styles><office:body><office:{kind}>{body}</office:{kind}></office:body></office:document-content>"));
    }

    /// <summary>The old Office container with one stream in it.</summary>
    internal static byte[] Compound(string name, byte[] content)
    {
        var sectors = (content.Length + 511) / 512;
        var file = new byte[512 * (3 + sectors)];
        ((ReadOnlySpan<byte>)[0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1]).CopyTo(file);
        void U32(int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(at), value);
        file[30] = 9;
        file[32] = 6;
        U32(44, 1);
        U32(48, 1);
        U32(56, 4096);
        U32(60, 0xFFFFFFFE);
        U32(68, 0xFFFFFFFE);
        file.AsSpan(76, 436).Fill(0xFF);
        U32(76, 0);

        // Sector 0 is the table of chains, 1 the folder, the rest the stream.
        file.AsSpan(512, 512).Fill(0xFF);
        U32(512, 0xFFFFFFFD);
        U32(516, 0xFFFFFFFE);
        for (var i = 0; i < sectors; i++)
        {
            U32(520 + (i * 4), i == sectors - 1 ? 0xFFFFFFFE : (uint)(i + 3));
        }

        void Entry(int at, string title, byte kind, uint child, uint start, uint size)
        {
            Encoding.Unicode.GetBytes(title).CopyTo(file, at);
            BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(at + 64), (ushort)((title.Length + 1) * 2));
            file[at + 66] = kind;
            file[at + 67] = 1;
            U32(at + 68, 0xFFFFFFFF);
            U32(at + 72, 0xFFFFFFFF);
            U32(at + 76, child);
            U32(at + 116, start);
            U32(at + 120, size);
        }

        Entry(1024, "Root Entry", 5, 1, 0xFFFFFFFE, 0);
        Entry(1152, name, 2, 0xFFFFFFFF, 2, (uint)content.Length);
        content.CopyTo(file, 1536);
        return file;
    }
}
