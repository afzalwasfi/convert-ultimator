using System.Xml.Linq;

namespace ConvertUltimator.Core.Converters.Documents.TextFiles;

/// <summary>Reads an e-book as one long document, in reading order, with the links between its chapters kept.</summary>
internal static class EpubReader
{
    private static readonly XNamespace Opf = "http://www.idpf.org/2007/opf";
    private static readonly XNamespace Dc = "http://purl.org/dc/elements/1.1/";

    public static Document Read(string path, CancellationToken ct)
    {
        using var zip = new ZipGuard(path);
        var book = zip.Xml("META-INF/container.xml")?.Descendants().FirstOrDefault(e => e.Name.LocalName == "rootfile")?.Attribute("full-path")?.Value;
        book ??= zip.Names.FirstOrDefault(n => n.EndsWith(".opf", StringComparison.OrdinalIgnoreCase));
        if (book is null || zip.Xml(book)?.Root is not { } root)
        {
            throw new ConversionException("This e-book is damaged: its list of contents is missing.");
        }

        var files = root.Descendants(Opf + "item").Where(i => i.Attribute("id") is not null && i.Attribute("href") is not null)
            .GroupBy(i => i.Attribute("id")!.Value).ToDictionary(g => g.Key, g => ZipGuard.Resolve(book, Uri.UnescapeDataString(g.First().Attribute("href")!.Value)));
        // The contents page is a list of links that only work inside a book.
        var contents = root.Descendants(Opf + "item").Where(i => i.Attribute("properties")?.Value.Split(' ').Contains("nav") == true).Select(i => files.GetValueOrDefault(i.Attribute("id")?.Value ?? string.Empty)).ToHashSet();
        var chapters = root.Descendants(Opf + "itemref").Select(i => files.GetValueOrDefault(i.Attribute("idref")?.Value ?? string.Empty)).OfType<string>().Where(f => zip.Has(f) && !contents.Contains(f)).Distinct().ToList();
        CheckProtection(zip, chapters);
        if (chapters.Count == 0)
        {
            throw new ConversionException("This e-book has no chapters that can be read.");
        }

        var blocks = new List<Block>();
        var sheets = new Dictionary<string, string?>();
        for (var i = 0; i < chapters.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var chapter = chapters[i];
            var number = i;
            var sources = new HtmlSources(
                sheet => Sheet(ZipGuard.Resolve(chapter, Uri.UnescapeDataString(sheet))),
                source => ZipGuard.Resolve(chapter, Uri.UnescapeDataString(source.Split('#')[0])) is var name && zip.Has(name) ? zip.Bytes(name) : null,
                link => Inside(link, chapter),
                id => $"c{number}-{id}");
            var part = HtmlReader.Read(TextFile.Decode(zip.Bytes(chapter), html: true), ct, xhtml: true, sources).Blocks;

            // Links to the chapter as a whole need a place to go.
            var start = part is [Heading { Id: null } h, ..] ? h with { Id = $"c{number}" } : part.FirstOrDefault() is Paragraph { Id: null } p ? p with { Id = $"c{number}" } : part.FirstOrDefault();
            blocks.AddRange(start is null ? part : [start, .. part.Skip(1)]);
        }

        string? Sheet(string file)
        {
            if (!sheets.TryGetValue(file, out var css))
            {
                sheets[file] = css = zip.Has(file) ? TextFile.Decode(zip.Bytes(file)) : null;
            }

            return css;
        }

        string? About(string name) => root.Descendants(Dc + name).Select(e => e.Value.Trim()).FirstOrDefault(v => v.Length > 0);
        return new Document(blocks, About("title"), About("creator"), About("language"));

        string? Inside(string link, string chapter)
        {
            var parts = link.Split('#', 2);
            if (parts[0].Contains(':'))
            {
                return null;
            }

            var target = parts[0].Length == 0 ? chapter : ZipGuard.Resolve(chapter, Uri.UnescapeDataString(parts[0]));
            var n = chapters.FindIndex(c => c.Equals(target, StringComparison.OrdinalIgnoreCase));
            return n < 0 ? null : parts.Length > 1 && parts[1].Length > 0 ? $"#c{n}-{parts[1]}" : $"#c{n}";
        }
    }

    /// <summary>Fonts are often scrambled, which doesn't matter here. Scrambled chapters mean a shop's copy protection.</summary>
    private static void CheckProtection(ZipGuard zip, List<string> chapters)
    {
        var hidden = zip.Xml("META-INF/encryption.xml")?.Descendants().Where(e => e.Name.LocalName == "CipherReference").Select(e => Uri.UnescapeDataString(e.Attribute("URI")?.Value ?? string.Empty)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (hidden is not null && chapters.Any(hidden.Contains))
        {
            throw new ConversionException("This e-book is copy protected by the shop it came from, so it can't be converted.");
        }
    }
}
