using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using ConvertUltimator.Core.Converters.Documents.Layout.Shapes;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Slides.Odp;

/// <summary>Writes an OpenDocument presentation whose text, shapes, pictures and tables can all be edited.</summary>
internal static partial class OdpWriter
{
    private const string Kind = "application/vnd.oasis.opendocument.presentation";

    public static void Write(Deck deck, string path, CancellationToken ct)
    {
        if (deck.Slides.Count == 0)
        {
            throw new ConversionException("This presentation has no slides.");
        }

        var (common, looks, masterLooks) = (new StyleShelf(string.Empty), new StyleShelf(string.Empty), new StyleShelf("M"));
        var media = new SlideMedia();
        var names = Names(deck);
        var language = deck.Language is { } l && Language().IsMatch(l) ? l : null;

        // The number of the first slide can't be changed in these files, so other numbers stay plain text.
        var counts = SlideParts.FirstNumber(deck) == 1;
        var masters = new List<XElement>();
        var known = new Dictionary<string, string>(StringComparer.Ordinal);
        var pages = new List<XElement>();
        for (var i = 0; i < deck.Slides.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var slide = deck.Slides[i];
            var number = counts ? i + 1 : (int?)null;
            var page = looks.Style("drawing-page", "dp", Out.E("style:drawing-page-properties", Out.At("presentation:background-visible", "true"), Out.At("presentation:background-objects-visible", "true"), slide.Hidden ? Out.At("presentation:visibility", "hidden") : null));
            pages.Add(Out.E("draw:page", Out.At("draw:name", names[i]), Out.At("draw:style-name", page), Out.At("draw:master-page-name", Master(slide, number)),
                new OdpShapes(looks, common, media, names, language, number, false).Items(slide.Items, ct),
                string.IsNullOrWhiteSpace(slide.Notes) ? null : Notes(slide.Notes, i + 1)));
        }

        using var file = File.Create(path);
        using var zip = new ZipArchive(file, ZipArchiveMode.Create);

        // The first part, not compressed, so that programs can tell what this is from the first bytes.
        using (var part = zip.CreateEntry("mimetype", CompressionLevel.NoCompression).Open())
        {
            part.Write(Encoding.ASCII.GetBytes(Kind));
        }

        Entry("content.xml", Root("office:document-content", Out.E("office:automatic-styles", looks.Styles), Out.E("office:body", Out.E("office:presentation", pages))));
        Entry("styles.xml", Root("office:document-styles",
            Out.E("office:styles", common.Styles, Usual(language)),
            Out.E("office:automatic-styles",
                Out.E("style:page-layout", Out.At("style:name", "Page"), Out.E("style:page-layout-properties", Out.At("fo:margin", "0pt"), Out.At("fo:page-width", Out.Points(deck.Width)), Out.At("fo:page-height", Out.Points(deck.Height)), Out.At("style:print-orientation", deck.Width >= deck.Height ? "landscape" : "portrait"))),
                masterLooks.Styles),
            Out.E("office:master-styles", Out.E("draw:layer-set", new[] { "layout", "background", "backgroundobjects", "controls", "measurelines" }.Select(n => Out.E("draw:layer", Out.At("draw:name", n)))), masters)));
        Entry("meta.xml", Root("office:document-meta", Out.E("office:meta",
            string.IsNullOrWhiteSpace(deck.Title) ? null : Out.E("dc:title", SlideParts.Line(deck.Title)), string.IsNullOrWhiteSpace(deck.Author) ? null : Out.E("meta:initial-creator", SlideParts.Line(deck.Author)),
            Out.E("meta:creation-date", DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture)))));
        foreach (var picture in media.Files)
        {
            ct.ThrowIfCancellationRequested();
            using var part = zip.CreateEntry("Pictures/" + picture.FileName, picture.Extension is "png" or "jpg" or "gif" ? CompressionLevel.NoCompression : CompressionLevel.Optimal).Open();
            part.Write(picture.Bytes);
        }

        XElement Listed(string name, string type) => Out.E("manifest:file-entry", Out.At("manifest:full-path", name), Out.At("manifest:media-type", type));
        Entry("META-INF/manifest.xml", Out.E("manifest:manifest", new XAttribute(XNamespace.Xmlns + "manifest", Odf.Spaces["manifest"]), Out.At("manifest:version", "1.3"),
            Listed("/", Kind), Listed("content.xml", "text/xml"), Listed("styles.xml", "text/xml"), Listed("meta.xml", "text/xml"), media.Files.Select(f => Listed("Pictures/" + f.FileName, f.Type))));

        // Slides that show the same things behind them share a master page.
        string Master(Slide slide, int? number)
        {
            var back = masterLooks.Style("drawing-page", "dp", Out.E("style:drawing-page-properties", Out.At("draw:background-size", "border"), new OdpPaints(common, media).Fill(slide.Background ?? new SolidPaint(SKColors.White))));
            var page = Out.E("style:master-page", Out.At("style:page-layout-name", "Page"), Out.At("draw:style-name", back), new OdpShapes(masterLooks, common, media, names, language, number, true).Items(slide.Behind, ct));
            var key = page.ToString(SaveOptions.DisableFormatting);
            if (!known.TryGetValue(key, out var name))
            {
                known[key] = name = "Master" + (known.Count + 1).ToString(CultureInfo.InvariantCulture);
                page.SetAttributeValue(Odf.Name("style:name"), name);
                masters.Add(page);
            }

            return name;
        }

        XElement Notes(string notes, int number) => Out.E("presentation:notes",
            Out.E("draw:page-thumbnail", Out.At("draw:layer", "layout"), Out.At("svg:width", "396pt"), Out.At("svg:height", "297pt"), Out.At("svg:x", "100pt"), Out.At("svg:y", "60pt"), Out.At("draw:page-number", Out.Number(number)), Out.At("presentation:class", "page")),
            Out.E("draw:frame", Out.At("presentation:style-name", looks.Style("presentation", "pr", Out.E("style:graphic-properties", Out.At("draw:fill", "none"), Out.At("draw:stroke", "none")))), Out.At("draw:layer", "layout"),
                Out.At("svg:width", "476pt"), Out.At("svg:height", "356pt"), Out.At("svg:x", "60pt"), Out.At("svg:y", "376pt"), Out.At("presentation:class", "notes"),
                Out.E("draw:text-box", notes.ReplaceLineEndings("\n").Split('\n').Select(n => Out.E("text:p", SlideParts.Line(n))))));

        void Entry(string name, XElement root)
        {
            using var part = zip.CreateEntry(name, CompressionLevel.Optimal).Open();
            using var xml = XmlWriter.Create(part, new XmlWriterSettings { Encoding = new UTF8Encoding(false) });
            new XDocument(root).Save(xml);
        }
    }

    private static XElement Root(string name, params object?[] content) => Out.E(name, Odf.Spaces.Where(s => s.Key != "manifest").Select(s => new XAttribute(XNamespace.Xmlns + s.Key, s.Value)), Out.At("office:version", "1.3"), content);

    /// <summary>What shapes look like that say nothing about it.</summary>
    private static XElement[] Usual(string? language) =>
    [
        Out.E("style:default-style", Out.At("style:family", "graphic"),
            Out.E("style:graphic-properties", Out.At("draw:stroke", "none"), Out.At("draw:fill", "none"), Out.At("fo:wrap-option", "wrap")),
            Out.E("style:text-properties", Out.At("fo:font-family", "Calibri"), Out.At("fo:font-size", "18pt"), language is null ? null : Out.At("fo:language", language.Split('-')[0].ToLowerInvariant()), language?.Split('-') is [_, .., { Length: 2 } country] ? Out.At("fo:country", country.ToUpperInvariant()) : null)),
        Out.E("style:style", Out.At("style:name", "standard"), Out.At("style:family", "graphic")),
    ];

    /// <summary>Links need each slide to have a name of its own.</summary>
    private static List<string> Names(Deck deck)
    {
        var taken = new HashSet<string>(StringComparer.Ordinal);
        return [.. deck.Slides.Select((slide, i) =>
        {
            var usual = "page" + (i + 1).ToString(CultureInfo.InvariantCulture);
            var name = SlideParts.Line(slide.Name).Trim();
            return name.Length > 0 && !name.StartsWith("page", StringComparison.OrdinalIgnoreCase) && taken.Add(name) ? name : usual;
        })];
    }

    [GeneratedRegex("^[A-Za-z]{2,3}(-[A-Za-z0-9]{2,8}){0,3}$")]
    private static partial Regex Language();
}
