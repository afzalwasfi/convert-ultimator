using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using ConvertUltimator.Core.Converters.Documents.Layout.Shapes;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Slides.Pptx;

/// <summary>Writes a PowerPoint file whose text, shapes, pictures and tables can all be edited.</summary>
internal static partial class PptxWriter
{
    private const string Main = "application/vnd.openxmlformats-officedocument.presentationml.";

    private static readonly XNamespace A = Dml.A;
    private static readonly XNamespace P = Dml.P;

    public static void Write(Deck deck, string path, CancellationToken ct)
    {
        if (deck.Slides.Count == 0)
        {
            throw new ConversionException("This presentation has no slides.");
        }

        using var file = File.Create(path);
        using var zip = new ZipArchive(file, ZipArchiveMode.Create);
        var types = new List<(string Part, string Type)>();
        var media = new SlideMedia();
        var layouts = new Dictionary<string, int>(StringComparer.Ordinal);
        var language = deck.Language is { } l && Language().IsMatch(l) ? l : null;
        var first = SlideParts.FirstNumber(deck);
        var noted = deck.Slides.Any(s => !string.IsNullOrWhiteSpace(s.Notes));

        for (var i = 0; i < deck.Slides.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var slide = deck.Slides[i];
            var links = new PartLinks();
            links.Add("slideLayout", $"../slideLayouts/slideLayout{Text(Layout(slide, first + i))}.xml");
            if (!string.IsNullOrWhiteSpace(slide.Notes))
            {
                links.Add("notesSlide", $"../notesSlides/notesSlide{Text(i + 1)}.xml");
                Notes(slide.Notes, i + 1);
            }

            var shapes = new PptxShapes(media, links, language, first + i, deck.Slides.Count, false);
            Part($"ppt/slides/slide{Text(i + 1)}.xml", "slide+xml", new XElement(P + "sld", slide.Hidden ? Dml.At("show", 0) : null, new XElement(P + "cSld", shapes.Tree(slide.Items, ct)), SameColors()), links);
        }

        foreach (var picture in media.Files)
        {
            ct.ThrowIfCancellationRequested();
            using var part = zip.CreateEntry("ppt/media/" + picture.FileName, picture.Extension is "png" or "jpg" or "gif" ? CompressionLevel.NoCompression : CompressionLevel.Optimal).Open();
            part.Write(picture.Bytes);
        }

        Master(deck, layouts.Count);
        Theme(1);
        if (noted)
        {
            Theme(2);
            NotesMaster();
        }

        Presentation(deck, first, noted);
        About(deck);
        Types(media);

        // Slides that show the same things of their master get the same layout.
        int Layout(Slide slide, int number)
        {
            var links = new PartLinks();
            links.Add("slideMaster", "../slideMasters/slideMaster1.xml");
            var shapes = new PptxShapes(media, links, language, number, deck.Slides.Count, true);
            var content = new XElement(P + "cSld", shapes.Background(slide.Background), shapes.Tree(slide.Behind, ct));
            var key = content.ToString(SaveOptions.DisableFormatting) + links.Write().ToString(SaveOptions.DisableFormatting);
            if (!layouts.TryGetValue(key, out var found))
            {
                layouts[key] = found = layouts.Count + 1;
                content.Add(new XAttribute("name", "Layout " + Text(found)));
                Part($"ppt/slideLayouts/slideLayout{Text(found)}.xml", "slideLayout+xml", new XElement(P + "sldLayout", Dml.At("preserve", 1), content, SameColors()), links);
            }

            return found;
        }

        void Notes(string notes, int number)
        {
            var links = new PartLinks();
            links.Add("notesMaster", "../notesMasters/notesMaster1.xml");
            links.Add("slide", $"../slides/slide{Text(number)}.xml");
            var lines = notes.ReplaceLineEndings("\n").Split('\n').Select(n => new XElement(A + "p", n.Length == 0 ? null : new XElement(A + "r", new XElement(A + "rPr"), new XElement(A + "t", SlideParts.Line(n)))));
            Part($"ppt/notesSlides/notesSlide{Text(number)}.xml", "notesSlide+xml", new XElement(P + "notes", new XElement(P + "cSld", Tree(
                new XElement(P + "sp",
                    new XElement(P + "nvSpPr", Named(2, "Slide"), new XElement(P + "cNvSpPr", new XElement(A + "spLocks", Dml.At("noGrp", 1), Dml.At("noRot", 1), Dml.At("noChangeAspect", 1))), new XElement(P + "nvPr", new XElement(P + "ph", Dml.At("type", "sldImg")))),
                    new XElement(P + "spPr")),
                Holder(3, "Notes", "body", null, new XElement(A + "bodyPr"), lines))), SameColors()), links);
        }

        void Master(Deck deck, int count)
        {
            var links = new PartLinks();
            links.Add("theme", "../theme/theme1.xml");
            var ids = Enumerable.Range(1, count).Select(n => new XElement(P + "sldLayoutId", Dml.At("id", 2147483648 + n), Dml.At(Dml.R + "id", links.Add("slideLayout", $"../slideLayouts/slideLayout{Text(n)}.xml")))).ToList();
            var (w, h) = (deck.Width, deck.Height);
            Part("ppt/slideMasters/slideMaster1.xml", "slideMaster+xml", new XElement(P + "sldMaster",
                new XElement(P + "cSld", new XElement(P + "bg", new XElement(P + "bgPr", Dml.Solid(SKColors.White), new XElement(A + "effectLst"))), Tree(
                    Holder(2, "Title", "title", new SKRect(w * 0.05f, h * 0.05f, w * 0.95f, h * 0.22f), new XElement(A + "bodyPr", Dml.At("anchor", "ctr"), new XElement(A + "normAutofit")), [new XElement(A + "p", new XElement(A + "r", new XElement(A + "rPr"), new XElement(A + "t", "Title")))]),
                    Holder(3, "Text", "body", new SKRect(w * 0.05f, h * 0.25f, w * 0.95f, h * 0.92f), new XElement(A + "bodyPr", new XElement(A + "normAutofit")), [new XElement(A + "p", new XElement(A + "r", new XElement(A + "rPr"), new XElement(A + "t", "Text")))], 1))),
                Map(),
                new XElement(P + "sldLayoutIdLst", ids),
                new XElement(P + "txStyles", new XElement(P + "titleStyle", Level(3200)), new XElement(P + "bodyStyle", Level(2000)), new XElement(P + "otherStyle", Level(1800)))), links);
        }

        void NotesMaster()
        {
            var links = new PartLinks();
            links.Add("theme", "../theme/theme2.xml");
            Part("ppt/notesMasters/notesMaster1.xml", "notesMaster+xml", new XElement(P + "notesMaster",
                new XElement(P + "cSld", new XElement(P + "bg", new XElement(P + "bgPr", Dml.Solid(SKColors.White), new XElement(A + "effectLst"))), Tree(
                    new XElement(P + "sp",
                        new XElement(P + "nvSpPr", Named(2, "Slide"), new XElement(P + "cNvSpPr", new XElement(A + "spLocks", Dml.At("noGrp", 1), Dml.At("noRot", 1), Dml.At("noChangeAspect", 1))), new XElement(P + "nvPr", new XElement(P + "ph", Dml.At("type", "sldImg"), Dml.At("idx", 2)))),
                        new XElement(P + "spPr", Box(new SKRect(54, 54, 486, 297)), PptxPaints.Form(Outline.Box), new XElement(A + "noFill"))),
                    Holder(3, "Notes", "body", new SKRect(54, 324, 486, 648), new XElement(A + "bodyPr"), [new XElement(A + "p", new XElement(A + "r", new XElement(A + "rPr"), new XElement(A + "t", "Notes")))], 3))),
                Map(),
                new XElement(P + "notesStyle", Level(1200))), links);
        }

        void Presentation(Deck deck, int from, bool notes)
        {
            var links = new PartLinks();
            var master = links.Add("slideMaster", "slideMasters/slideMaster1.xml");
            var notesMaster = notes ? links.Add("notesMaster", "notesMasters/notesMaster1.xml") : null;
            links.Add("theme", "theme/theme1.xml");
            var ids = Enumerable.Range(1, deck.Slides.Count).Select(n => new XElement(P + "sldId", Dml.At("id", 255 + n), Dml.At(Dml.R + "id", links.Add("slide", $"slides/slide{Text(n)}.xml")))).ToList();

            // PowerPoint knows no slides smaller than an inch or larger than 56.
            static long Side(float points) => Dml.Within(points * 12700.0, 914_400, 51_206_400);
            Part("ppt/presentation.xml", "presentation.main+xml", new XElement(P + "presentation",
                from == 1 ? null : Dml.At("firstSlideNum", from), Dml.At("saveSubsetFonts", 1),
                new XElement(P + "sldMasterIdLst", new XElement(P + "sldMasterId", Dml.At("id", 2147483648), Dml.At(Dml.R + "id", master))),
                notesMaster is null ? null : new XElement(P + "notesMasterIdLst", new XElement(P + "notesMasterId", Dml.At(Dml.R + "id", notesMaster))),
                new XElement(P + "sldIdLst", ids),
                new XElement(P + "sldSz", Dml.At("cx", Side(deck.Width)), Dml.At("cy", Side(deck.Height))),
                new XElement(P + "notesSz", Dml.At("cx", 6858000), Dml.At("cy", 9144000)),
                new XElement(P + "defaultTextStyle", Level(1800))), links);
        }

        void Theme(int number)
        {
            string[] colors = ["accent1", "4472C4", "accent2", "ED7D31", "accent3", "A5A5A5", "accent4", "FFC000", "accent5", "5B9BD5", "accent6", "70AD47", "hlink", "0563C1", "folHlink", "954F72"];
            XElement Own(string name, string color) => new(A + name, new XElement(A + "srgbClr", Dml.At("val", color)));
            XElement Font(string name) => new(A + name, new XElement(A + "latin", Dml.At("typeface", "Calibri")), new XElement(A + "ea", Dml.At("typeface", string.Empty)), new XElement(A + "cs", Dml.At("typeface", string.Empty)));
            XElement Holder() => new(A + "solidFill", new XElement(A + "schemeClr", Dml.At("val", "phClr")));
            IEnumerable<XElement> Three(Func<int, XElement> make) => Enumerable.Range(1, 3).Select(make);
            Part($"ppt/theme/theme{Text(number)}.xml", "application/vnd.openxmlformats-officedocument.theme+xml", new XElement(A + "theme", Dml.At("name", "Office"),
                new XElement(A + "themeElements",
                    new XElement(A + "clrScheme", Dml.At("name", "Office"), Own("dk1", "000000"), Own("lt1", "FFFFFF"), Own("dk2", "44546A"), Own("lt2", "E7E6E6"), colors.Chunk(2).Select(c => Own(c[0], c[1]))),
                    new XElement(A + "fontScheme", Dml.At("name", "Office"), Font("majorFont"), Font("minorFont")),
                    new XElement(A + "fmtScheme", Dml.At("name", "Office"),
                        new XElement(A + "fillStyleLst", Three(_ => Holder())),
                        new XElement(A + "lnStyleLst", Three(n => new XElement(A + "ln", Dml.At("w", 6350 * n), Holder()))),
                        new XElement(A + "effectStyleLst", Three(_ => new XElement(A + "effectStyle", new XElement(A + "effectLst")))),
                        new XElement(A + "bgFillStyleLst", Three(_ => Holder()))))), null);
        }

        void About(Deck deck)
        {
            XNamespace core = "http://schemas.openxmlformats.org/package/2006/metadata/core-properties", dc = "http://purl.org/dc/elements/1.1/", terms = "http://purl.org/dc/terms/", xsi = "http://www.w3.org/2001/XMLSchema-instance";
            Part("docProps/core.xml", "application/vnd.openxmlformats-package.core-properties+xml", new XElement(core + "coreProperties",
                new XAttribute(XNamespace.Xmlns + "dc", dc), new XAttribute(XNamespace.Xmlns + "dcterms", terms), new XAttribute(XNamespace.Xmlns + "xsi", xsi),
                new XElement(dc + "title", SlideParts.Line(deck.Title)), new XElement(dc + "creator", SlideParts.Line(deck.Author)),
                new XElement(terms + "created", new XAttribute(xsi + "type", "dcterms:W3CDTF"), DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture))), null);
            var links = new PartLinks();
            links.Add("officeDocument", "ppt/presentation.xml");
            links.Add("metadata/core-properties", "docProps/core.xml");
            Entry("_rels/.rels", links.Write());
        }

        void Types(SlideMedia media)
        {
            XNamespace space = "http://schemas.openxmlformats.org/package/2006/content-types";
            XElement Usual(string extension, string type) => new(space + "Default", new XAttribute("Extension", extension), new XAttribute("ContentType", type));
            Entry("[Content_Types].xml", new XElement(space + "Types",
                Usual("rels", "application/vnd.openxmlformats-package.relationships+xml"), Usual("xml", "application/xml"),
                media.Files.DistinctBy(f => f.Extension).Select(f => Usual(f.Extension, f.Type)),
                types.Select(t => new XElement(space + "Override", new XAttribute("PartName", "/" + t.Part), new XAttribute("ContentType", t.Type)))));
        }

        void Part(string name, string type, XElement root, PartLinks? links)
        {
            types.Add((name, type.Contains('/') ? type : Main + type));
            if (name.StartsWith("ppt/", StringComparison.Ordinal))
            {
                root.Add(new XAttribute(XNamespace.Xmlns + "a", A));
                if (root.Name.Namespace == P)
                {
                    root.Add(new XAttribute(XNamespace.Xmlns + "p", P), new XAttribute(XNamespace.Xmlns + "r", Dml.R));
                }
            }

            Entry(name, root);
            if (links is not null)
            {
                var slash = name.LastIndexOf('/');
                Entry($"{name[..slash]}/_rels{name[slash..]}.rels", links.Write());
            }
        }

        void Entry(string name, XElement root)
        {
            using var part = zip.CreateEntry(name, CompressionLevel.Optimal).Open();
            using var xml = XmlWriter.Create(part, new XmlWriterSettings { Encoding = new UTF8Encoding(false) });
            new XDocument(new XDeclaration("1.0", "UTF-8", "yes"), root).Save(xml);
        }
    }

    private static string Text(int number) => number.ToString(CultureInfo.InvariantCulture);

    private static XElement SameColors() => new(P + "clrMapOvr", new XElement(A + "masterClrMapping"));

    private static XElement Map()
    {
        string[] names = ["bg1", "lt1", "tx1", "dk1", "bg2", "lt2", "tx2", "dk2"];
        return new XElement(P + "clrMap", names.Chunk(2).Select(n => Dml.At(n[0], n[1])), new[] { "accent1", "accent2", "accent3", "accent4", "accent5", "accent6", "hlink", "folHlink" }.Select(n => Dml.At(n, n)));
    }

    private static XElement Level(int size) => new(A + "lvl1pPr", new XElement(A + "buNone"), new XElement(A + "defRPr", Dml.At("sz", size),
        new XElement(A + "solidFill", new XElement(A + "schemeClr", Dml.At("val", "tx1"))),
        new XElement(A + "latin", Dml.At("typeface", "+mn-lt")), new XElement(A + "ea", Dml.At("typeface", "+mn-ea")), new XElement(A + "cs", Dml.At("typeface", "+mn-cs"))));

    private static XElement Named(int id, string name) => new(P + "cNvPr", Dml.At("id", id), Dml.At("name", name));

    private static XElement Tree(params XElement[] shapes) => new(P + "spTree",
        new XElement(P + "nvGrpSpPr", Named(1, string.Empty), new XElement(P + "cNvGrpSpPr"), new XElement(P + "nvPr")),
        new XElement(P + "grpSpPr"), shapes);

    private static XElement Box(SKRect place) => new(A + "xfrm",
        new XElement(A + "off", Dml.At("x", Dml.Emu(place.Left)), Dml.At("y", Dml.Emu(place.Top))), new XElement(A + "ext", Dml.At("cx", Dml.Emu(place.Width)), Dml.At("cy", Dml.Emu(place.Height))));

    private static XElement Holder(int id, string name, string type, SKRect? place, XElement box, IEnumerable<XElement> lines, int index = 1) => new(P + "sp",
        new XElement(P + "nvSpPr", Named(id, name), new XElement(P + "cNvSpPr", new XElement(A + "spLocks", Dml.At("noGrp", 1))), new XElement(P + "nvPr", new XElement(P + "ph", Dml.At("type", type), type == "title" ? null : Dml.At("idx", index)))),
        new XElement(P + "spPr", place is { } p ? new[] { Box(p), PptxPaints.Form(Outline.Box) } : []),
        new XElement(P + "txBody", box, new XElement(A + "lstStyle"), lines));

    [GeneratedRegex("^[A-Za-z]{2,3}(-[A-Za-z0-9]{2,8}){0,3}$")]
    private static partial Regex Language();
}
