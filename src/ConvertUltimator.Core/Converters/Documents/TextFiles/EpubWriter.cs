using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace ConvertUltimator.Core.Converters.Documents.TextFiles;

/// <summary>Writes an EPUB 3 e-book: a chapter for each main heading, a contents page, and the older contents file for older readers.</summary>
internal static class EpubWriter
{
    /// <summary>Without headings a long text is cut here, because readers get slow with one huge chapter.</summary>
    private const int MostBlocks = 400;

    private const string Css = """
        body { line-height: 1.5; margin: 0 5%; }
        h1, h2, h3, h4, h5, h6 { line-height: 1.25; page-break-after: avoid; break-after: avoid; }
        img { max-width: 100%; height: auto; }
        table { border-collapse: collapse; margin: 1em 0; }
        th, td { border: 1px solid #999; padding: 0.3em 0.5em; text-align: start; vertical-align: top; }
        pre { white-space: pre-wrap; }
        blockquote { margin: 1em 2em; }
        .plain { white-space: pre-wrap; }
        """;

    private sealed record Chapter(string File, IReadOnlyList<Block> Blocks, string Title);

    public static void Write(Document document, string path, string name, CancellationToken ct)
    {
        var title = DocumentText.TitleOf(document, name);
        var language = DocumentText.Language(document);
        document = document with { Blocks = Named(document.Blocks) };
        var chapters = Split(document.Blocks, title);
        var places = chapters.SelectMany(c => Ids(c.Blocks).Select(id => (Id: id, c.File))).DistinctBy(x => x.Id).ToDictionary(x => x.Id, x => x.File);
        var pictures = new Dictionary<string, Picture>();
        var rtl = language is "ar" or "ur" or "he" or "fa";

        using var file = File.Create(path);
        using var zip = new ZipArchive(file, ZipArchiveMode.Create);

        // The first part, not compressed, so that programs can tell what this is from the first bytes.
        Add("mimetype", "application/epub+zip", CompressionLevel.NoCompression);
        Add("META-INF/container.xml", """<?xml version="1.0" encoding="UTF-8"?><container version="1.0" xmlns="urn:oasis:names:tc:opendocument:xmlns:container"><rootfiles><rootfile full-path="EPUB/content.opf" media-type="application/oebps-package+xml"/></rootfiles></container>""");
        Add("EPUB/style.css", Css);
        foreach (var chapter in chapters)
        {
            ct.ThrowIfCancellationRequested();
            var body = new StringBuilder();
            new HtmlWriter(body, Picture, link => Link(link, places), linked: false).Write(chapter.Blocks);
            Add("EPUB/" + chapter.File, Page(chapter.Title, body.ToString(), language, rtl));
        }

        foreach (var (image, picture) in pictures)
        {
            using var part = zip.CreateEntry("EPUB/" + image, CompressionLevel.NoCompression).Open();
            part.Write(picture.Bytes);
        }

        var contents = Contents(chapters, title);
        Add("EPUB/nav.xhtml", Page(title, $"<nav epub:type=\"toc\" id=\"toc\">\n<h1>{HtmlWriter.Escape(title)}</h1>\n{Nav(contents)}</nav>\n", language, rtl));
        var id = "urn:uuid:" + Guid.NewGuid();
        Add("EPUB/toc.ncx", Ncx(contents, title, id));
        var items = string.Concat(chapters.Select((c, i) => $"<item id=\"c{i + 1}\" href=\"{c.File}\" media-type=\"application/xhtml+xml\"/>\n"))
            + string.Concat(pictures.Select((p, i) => $"<item id=\"p{i + 1}\" href=\"{p.Key}\" media-type=\"{Pictures.MediaType(p.Value)}\"/>\n"));
        Add("EPUB/content.opf", $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <package xmlns="http://www.idpf.org/2007/opf" version="3.0" unique-identifier="id" xml:lang="{HtmlWriter.Escape(language)}">
            <metadata xmlns:dc="http://purl.org/dc/elements/1.1/">
            <dc:identifier id="id">{id}</dc:identifier>
            <dc:title>{HtmlWriter.Escape(title)}</dc:title>
            <dc:language>{HtmlWriter.Escape(language)}</dc:language>
            {(string.IsNullOrWhiteSpace(document.Author) ? string.Empty : $"<dc:creator>{HtmlWriter.Escape(document.Author)}</dc:creator>")}
            <meta property="dcterms:modified">{DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)}</meta>
            </metadata>
            <manifest>
            <item id="nav" href="nav.xhtml" media-type="application/xhtml+xml" properties="nav"/>
            <item id="ncx" href="toc.ncx" media-type="application/x-dtbncx+xml"/>
            <item id="css" href="style.css" media-type="text/css"/>
            {items}</manifest>
            <spine toc="ncx"{(rtl ? " page-progression-direction=\"rtl\"" : string.Empty)}>
            <itemref idref="nav"/>
            {string.Concat(chapters.Select((_, i) => $"<itemref idref=\"c{i + 1}\"/>\n"))}</spine>
            </package>
            """);

        void Add(string part, string text, CompressionLevel level = CompressionLevel.Optimal)
        {
            using var stream = zip.CreateEntry(part, level).Open();
            stream.Write(Encoding.UTF8.GetBytes(text.ReplaceLineEndings("\n")));
        }

        string Picture(Picture picture)
        {
            var common = Pictures.Common(picture);
            var image = "images/" + Convert.ToHexString(SHA256.HashData(common.Bytes))[..16].ToLowerInvariant() + Pictures.Extension(common);
            pictures.TryAdd(image, common);
            return image;
        }
    }

    private static string Page(string title, string body, string language, bool rtl) => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE html>
        <html xmlns="http://www.w3.org/1999/xhtml" xmlns:epub="http://www.idpf.org/2007/ops" lang="{HtmlWriter.Escape(language)}" xml:lang="{HtmlWriter.Escape(language)}"{(rtl ? " dir=\"rtl\"" : string.Empty)}>
        <head>
        <title>{HtmlWriter.Escape(title)}</title>
        <link rel="stylesheet" type="text/css" href="style.css"/>
        </head>
        <body>
        {body}</body>
        </html>
        """;

    /// <summary>Links to places that don't exist make a book invalid.</summary>
    private static string? Link(string link, Dictionary<string, string> places) =>
        link.StartsWith('#') ? places.TryGetValue(Safe(link[1..]), out var file) ? $"{file}#{Safe(link[1..])}" : null
        : Uri.TryCreate(link, UriKind.Absolute, out var address) && address.Scheme is "http" or "https" or "mailto" or "tel" ? address.AbsoluteUri : null;

    /// <summary>A name XML allows.</summary>
    private static string Safe(string id) => "x-" + string.Concat(id.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c.ToString() : ((int)c).ToString("x", CultureInfo.InvariantCulture)));

    /// <summary>Gives every heading a name to link to, once each.</summary>
    private static List<Block> Named(IReadOnlyList<Block> blocks)
    {
        var used = new HashSet<string>();
        var number = 0;
        return Fix(blocks);

        List<Block> Fix(IEnumerable<Block> some) => [.. some.Select(b => b switch
        {
            Heading h => h with { Id = Take(h.Id) ?? $"h-{++number}" },
            Paragraph { Id: not null } p => p with { Id = Take(p.Id) },
            Quote q => new Quote(Fix(q.Content)),
            ListBlock l => l with { Items = [.. l.Items.Select(Fix)] },
            Table t => new Table([.. t.Rows.Select(r => (IReadOnlyList<Cell>)[.. r.Select(c => c with { Content = Fix(c.Content) })])]),
            _ => b,
        })];

        string? Take(string? id) => id is not null && used.Add(Safe(id)) ? Safe(id) : null;
    }

    private static IEnumerable<string> Ids(IEnumerable<Block> blocks) => blocks.SelectMany(b => b switch
    {
        Heading { Id: { } id } => [id],
        Paragraph { Id: { } id } => [id],
        Quote q => Ids(q.Content),
        ListBlock l => l.Items.SelectMany(Ids),
        Table t => t.Rows.SelectMany(r => r).SelectMany(c => Ids(c.Content)),
        _ => Enumerable.Empty<string>(),
    });

    private static List<Chapter> Split(IReadOnlyList<Block> blocks, string title)
    {
        // One top heading is the book's title, so its chapters are one level down.
        var levels = blocks.OfType<Heading>().GroupBy(h => h.Level).ToDictionary(g => g.Key, g => g.Count());
        var level = levels.Where(l => l.Value > 1).Select(l => l.Key).Order().FirstOrDefault(levels.Keys.Order().FirstOrDefault());
        var chapters = new List<Chapter>();
        var now = new List<Block>();
        foreach (var block in blocks)
        {
            if (now.Count > 0 && ((block is Heading h && h.Level <= level && now.Any(b => b is not Heading)) || now.Count >= MostBlocks))
            {
                End();
            }

            now.Add(block);
        }

        End();
        return chapters;

        void End()
        {
            var words = now.OfType<Heading>().Select(h => DocumentText.Plain(h.Content).ReplaceLineEndings(" ").Trim()).FirstOrDefault(t => t.Length > 0);
            chapters.Add(new Chapter($"chapter-{chapters.Count + 1}.xhtml", now, words ?? title));
            now = [];
        }
    }

    private static List<(string Text, string Link, int Level)> Contents(List<Chapter> chapters, string title)
    {
        var all = chapters.SelectMany(c => c.Blocks.OfType<Heading>().Select(h => (Text: DocumentText.Plain(h.Content).ReplaceLineEndings(" ").Trim(), Link: $"{c.File}#{h.Id}", h.Level))).Where(x => x.Text.Length > 0).ToList();
        if (all.Count == 0)
        {
            return [.. chapters.Select((c, i) => (chapters.Count == 1 ? title : $"{title} ({i + 1})", c.File, 1))];
        }

        // Three levels are plenty, and each may only go one deeper than the last.
        var first = all.Min(x => x.Level);
        var last = 0;
        return [.. all.Where(x => x.Level < first + 3).Select(x => (x.Text, x.Link, last = Math.Min(x.Level - first + 1, last + 1)))];
    }

    private static string Nav(List<(string Text, string Link, int Level)> contents)
    {
        var text = new StringBuilder();
        var level = 0;
        foreach (var (words, link, deep) in contents)
        {
            if (deep > level)
            {
                text.Append("<ol>\n");
            }
            else
            {
                text.Append("</li>\n");
                for (; level > deep; level--)
                {
                    text.Append("</ol>\n</li>\n");
                }
            }

            level = deep;
            text.Append(CultureInfo.InvariantCulture, $"<li><a href=\"{link}\">{HtmlWriter.Escape(words)}</a>");
        }

        for (; level > 0; level--)
        {
            text.Append("</li>\n</ol>\n");
        }

        return text.ToString();
    }

    private static string Ncx(List<(string Text, string Link, int Level)> contents, string title, string id)
    {
        var text = new StringBuilder();
        for (var i = 0; i < contents.Count; i++)
        {
            text.Append(CultureInfo.InvariantCulture, $"<navPoint id=\"n{i + 1}\" playOrder=\"{i + 1}\"><navLabel><text>{HtmlWriter.Escape(contents[i].Text)}</text></navLabel><content src=\"{contents[i].Link}\"/></navPoint>\n");
        }

        return $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <ncx xmlns="http://www.daisy.org/z3986/2005/ncx/" version="2005-1">
            <head><meta name="dtb:uid" content="{id}"/></head>
            <docTitle><text>{HtmlWriter.Escape(title)}</text></docTitle>
            <navMap>
            {text}</navMap>
            </ncx>
            """;
    }
}
