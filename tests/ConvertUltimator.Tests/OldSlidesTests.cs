using System.Text;
using ConvertUltimator.Core;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Layout.Shapes;
using ConvertUltimator.Core.Converters.Documents.Slides;
using ConvertUltimator.Core.Converters.Documents.Slides.Ppt;
using SkiaSharp;
using UglyToad.PdfPig;
using Xunit;

namespace ConvertUltimator.Tests;

/// <summary>PowerPoint 97 files, made here record by record.</summary>
public class OldSlidesTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("cu-oldslides").FullName;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        Directory.Delete(_folder, true);
        GC.SuppressFinalize(this);
    }

    [Fact]
    public void Words_get_the_look_of_the_master_and_their_own()
    {
        var deck = Read(new Ppt().Slide(Holder(13, Box(0, 1, Text(0, "Big title"))), Holder(14, Box(0, 2, Text(1, "Plain and red\rSecond level", Styles(
            [(14, 0, 0u, []), (13, 1, 0u, [])],
            [(10, 0u, []), (4, 0x00040002u, [.. Two(2), 0xFF, 0, 0, 0xFE]), (13, 0u, [])]))))));

        Assert.Equal((720f, 540f), (deck.Width, deck.Height));
        var shapes = deck.Slides[0].Items.OfType<SlideShape>().ToList();
        Assert.Equal((SlideRole.Title, "Big title"), (shapes[0].Role, Words(shapes[0])));
        Assert.Equal(44, Pieces(shapes[0])[0].Look.Size);

        var body = shapes[1].Text!.Paragraphs;
        Assert.Equal(["Plain and red", "Second level"], body.Select(p => string.Concat(p.Pieces.OfType<TextPiece>().Select(t => t.Text))));
        var red = body[0].Pieces.OfType<TextPiece>().Last().Look;
        Assert.Equal((new SKColor(0xFF, 0, 0), true, 32f), (red.Color, red.Italic, red.Size));
        Assert.Equal("•", body[0].List!.Text);
        Assert.Equal((28f, 36f), (body[1].Pieces.OfType<TextPiece>().First().Look.Size, body[1].Setting.Left));
    }

    [Fact]
    public void Hidden_slides_notes_and_links_come_along()
    {
        var file = new Ppt { Link = "https://example.org/a" }
            .Slide(Box(0, 1, Text(4, "Click here"), Clicks(4), Record(0, 0, 0xFDF, [.. Four(6), .. Four(10)])))
            .Slide(hidden: true, Box(0, 1, Text(4, "Not shown")));
        file.Notes = "Say hello";
        var deck = Read(file);

        Assert.Equal([false, true], deck.Slides.Select(s => s.Hidden));
        Assert.Equal("Say hello", deck.Slides[0].Notes);
        Assert.Equal([("Click ", null), ("here", "https://example.org/a")], Pieces(deck.Slides[0].Items[0]).Select(p => (p.Text, p.Look.Link)));

        var output = Path.Combine(_folder, "out.pdf");
        PptReader.ToPdf(Save(file), output, null, Token);
        using var pdf = PdfDocument.Open(output);
        Assert.Equal(1, pdf.NumberOfPages);
        Assert.Equal("Clickhere", string.Concat(pdf.GetPage(1).Letters.Select(l => l.Value)).Replace(" ", string.Empty, StringComparison.Ordinal));
    }

    [Fact]
    public void Numbers_and_footers_of_the_master_show_only_when_the_slide_wants_them()
    {
        var file = new Ppt { MasterShapes = [Holder(8, Box(0, 1, Text(4, "*"), Record(0, 0, 0xFD8, Four(0)))), Holder(9, Box(0, 1, Text(4, "*"), Record(0, 0, 0xFFA, Four(0)))), Box(1, 1)] };
        file.Slide().Slide(footer: "Page foot");
        var deck = Read(file);

        Assert.Single(deck.Slides[0].Behind);
        Assert.Equal(["2", "Page foot", ""], deck.Slides[1].Behind.Select(Words));
    }

    [Fact]
    public void Shapes_keep_their_form_place_colours_and_groups()
    {
        var file = new Ppt().Slide(
            Shape(3, 0, 1, [(0x181, 0x08000004), (0x1BF, 0x00100010), (0x1C0, 0x0000FF), (0x1CB, 38100), (0x1FF, 0x00080008)]),
            Group(2, Child(1, 0, 0, 100, 100), Child(1, 100, 0, 200, 100)));
        var items = Read(file).Slides[0].Items;

        var oval = Assert.IsType<SlideShape>(items[0]);
        Assert.Equal(new SKRect(36, 72, 180, 144), oval.Place);
        Assert.Equal(new SKColor(0xBB, 0xE0, 0xE3), Assert.IsType<SolidPaint>(oval.Fill).Color);
        Assert.Equal((3f, SKColors.Red), (oval.Line!.Width, oval.Line.Color));

        // The parts share the box of the group, half each.
        Assert.Equal([new SKRect(36, 72, 108, 144), new SKRect(108, 72, 180, 144)], Assert.IsType<SlideGroup>(items[1]).Items.Select(i => i.Place));
    }

    [Fact]
    public void Tables_are_groups_that_become_tables_again()
    {
        (int, uint)[] mark = [(0x39F, 0x00010001)];
        var table = Group(2, mark, Child(1, 0, 0, 100, 50, Text(4, "A")), Child(1, 100, 0, 200, 50, Text(4, "B")), Child(1, 0, 50, 200, 100, Text(4, "Wide")), Child(20, 0, 50, 200, 50));
        var found = Assert.IsType<SlideTable>(Read(new Ppt().Slide(table)).Slides[0].Items[0]);

        Assert.Equal([72f, 72f], found.Columns);
        Assert.Equal(2, found.Rows.Count);
        Assert.Equal((2, true), (found.Rows[1].Cells[0].Columns, found.Rows[1].Cells[1].Covered));
        Assert.Equal(["A", "B", "Wide"], found.Rows.SelectMany(r => r.Cells).Where(c => c.Text is not null).Select(c => string.Concat(c.Text!.Paragraphs[0].Pieces.OfType<TextPiece>().Select(p => p.Text))));
    }

    [Fact]
    public void Only_the_last_save_counts()
    {
        var file = new Ppt().Slide(Box(0, 1, Text(4, "Old words")));
        file.Newer = Box(0, 1, Text(4, "New words"));

        Assert.Equal("New words", Words(Assert.Single(Read(file).Slides).Items[0]));
    }

    [Fact]
    public void Files_that_cannot_be_read_say_why()
    {
        var good = new Ppt().Slide(Box(0, 1, Text(4, "Words"))).Stream();
        Assert.Contains("password", Fails(new Ppt { Locked = true }.Slide().Stream()), StringComparison.Ordinal);
        Assert.Contains("PowerPoint 95", Fails([.. Record(15, 0, 3, new byte[5000])]), StringComparison.Ordinal);
        Assert.Equal(PptFile.Damaged, Fails([.. good.AsSpan(0, 700), .. new byte[5000]]));

        File.WriteAllBytes(Path.Combine(_folder, "word.ppt"), OfficeSamples.Compound("WordDocument", new byte[5000]));
        Assert.Contains("not a presentation", Assert.Throws<ConversionException>(() => PptReader.Read(Path.Combine(_folder, "word.ppt"), Token)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Damaged_files_end_in_slides_or_a_clear_message()
    {
        var good = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Office", "sample.ppt"));
        var random = new Random(5);
        var path = Path.Combine(_folder, "bad.ppt");
        for (var round = 0; round < 60; round++)
        {
            var bad = (byte[])good.Clone();
            for (var i = 0; i < 40; i++)
            {
                bad[random.Next(512, bad.Length)] = (byte)(i % 3 == 0 ? 0xFF : random.Next(256));
            }

            File.WriteAllBytes(path, round % 5 == 4 ? bad[..random.Next(bad.Length)] : bad);
            try
            {
                DeckPages.WritePdf(PptReader.Read(path, Token), Path.Combine(_folder, "bad.pdf"), null, Token);
            }
            catch (ConversionException)
            {
                // The only one that is allowed.
            }
        }
    }

    private string Fails(byte[] stream)
    {
        var path = Path.Combine(_folder, "fails.ppt");
        File.WriteAllBytes(path, OfficeSamples.Compound("PowerPoint Document", stream));
        return Assert.Throws<ConversionException>(() => PptReader.Read(path, Token)).Message;
    }

    private string Save(Ppt file)
    {
        var path = Path.Combine(_folder, "deck.ppt");
        File.WriteAllBytes(path, OfficeSamples.Compound("PowerPoint Document", file.Stream()));
        return path;
    }

    private Deck Read(Ppt file) => PptReader.Read(Save(file), Token);

    private static List<TextPiece> Pieces(SlideItem item) => [.. ((SlideShape)item).Text!.Paragraphs.SelectMany(p => p.Pieces).OfType<TextPiece>()];

    private static string Words(SlideItem item) => ((SlideShape)item).Text is null ? string.Empty : string.Concat(Pieces(item).Select(p => p.Text));

    internal static byte[] Two(int value) => BitConverter.GetBytes((short)value);

    internal static byte[] Four(long value) => BitConverter.GetBytes((uint)value);

    internal static byte[] Record(int version, int number, int kind, params byte[][] parts)
    {
        var body = parts.SelectMany(p => p).ToArray();
        return [.. Two(version | (number << 4)), .. Two(unchecked((short)kind)), .. Four(body.Length), .. body];
    }

    internal static byte[] Settings((int Name, uint Value)[] all) => Record(3, all.Length, 0xF00B, [.. all.Select(s => (byte[])[.. Two(s.Name), .. Four(s.Value)])]);

    private static byte[] Text(int kind, string text, byte[]? styles = null) => [.. Record(0, 0, 0xF9F, Four(kind)), .. Record(0, 0, 0xFA0, Encoding.Unicode.GetBytes(text)), .. styles ?? []];

    private static byte[] Styles((int Count, int Level, uint Mask, byte[] Values)[] paragraphs, (int Count, uint Mask, byte[] Values)[] runs) => Record(
        0, 0, 0xFA1, [.. paragraphs.Select(p => (byte[])[.. Four(p.Count), .. Two(p.Level), .. Four(p.Mask), .. p.Values]), .. runs.Select(r => (byte[])[.. Four(r.Count), .. Four(r.Mask), .. r.Values])]);

    private static byte[] Clicks(int action) => Record(15, 0, 0xFF2, Record(0, 0, 0xFF3, Four(0), Four(7), [(byte)action, 0, 0, 0, 0, 0, 0, 0]));

    /// <summary>A shape at 36, 72 with a size of 144 by 72 points. Its data comes before its text.</summary>
    private static byte[] Shape(int type, int id, int row, (int, uint)[] settings, byte[]? text = null) => Record(
        15, 0, 0xF004, Record(2, type, 0xF00A, Four(1024 + id), Four(0xA00)), Settings(settings), Record(0, 0, 0xF010, Two(576 * row), Two(288), Two(1440), Two((576 * row) + 576)), text is null ? [] : Record(15, 0, 0xF00D, text));

    private static byte[] Box(int type, int row, params byte[][] text) => Shape(type == 0 ? 202 : type, 0, row, [(0x1BF, 0x00100000), (0x1FF, 0x00080000)], text.Length == 0 ? null : [.. text.SelectMany(t => t)]);

    /// <summary>The same shape as a place for a title, a date and so on.</summary>
    private static byte[] Holder(int kind, byte[] shape) => Record(15, 0, 0xF004, shape[8..], Record(15, 0, 0xF011, Record(0, 0, 0xBC3, Four(0), [(byte)kind, 0, 0, 0])));

    private static byte[] Child(int type, int left, int top, int right, int bottom, byte[]? text = null) => Record(
        15, 0, 0xF004, Record(2, type, 0xF00A, Four(1050), Four(0xA02)), Settings([(0x1BF, 0x00100000)]), Record(0, 0, 0xF00F, Four(left), Four(top), Four(right), Four(bottom)), text is null ? [] : Record(15, 0, 0xF00D, text));

    private static byte[] Group(int width, params byte[][] parts) => Group(width, [], parts);

    private static byte[] Group(int width, (int, uint)[] settings, params byte[][] parts) => Record(
        15, 0, 0xF003,
        [Record(15, 0, 0xF004, Record(1, 0, 0xF009, Four(0), Four(0), Four(100 * width), Four(100)), Record(2, 0, 0xF00A, Four(1040), Four(0x201)), Settings([(0x7F, 0), .. settings]), Record(0, 0, 0xF010, Two(576), Two(288), Two(1440), Two(1152))), .. parts]);

    /// <summary>Puts the parts of a presentation together: a document, a master, slides, and the list that says where they are.</summary>
    private sealed class Ppt
    {
        private readonly List<(byte[] Shapes, bool Hidden, string? Footer)> _slides = [];

        public string? Link { get; init; }

        public string? Notes { get; set; }

        public bool Locked { get; init; }

        public byte[][] MasterShapes { get; init; } = [];

        /// <summary>What the first slide shows after a second save.</summary>
        public byte[]? Newer { get; set; }

        public Ppt Slide(params byte[][] shapes) => Slide(false, null, shapes);

        public Ppt Slide(bool hidden, params byte[][] shapes) => Slide(hidden, null, shapes);

        public Ppt Slide(string footer) => Slide(false, footer);

        public byte[] Stream()
        {
            var bytes = new List<byte>();
            var places = new SortedDictionary<int, int>();
            void Add(int number, byte[] record)
            {
                places[number] = bytes.Count;
                bytes.AddRange(record);
            }

            void Save(int before)
            {
                var list = bytes.Count;
                bytes.AddRange(Record(0, 0, 0x1772, [.. places.Select(p => (byte[])[.. Four(p.Key | (1 << 20)), .. Four(p.Value)])]));
                bytes.AddRange(Record(0, 0, 0xFF5, Four(256), Four(0x03000000), Four(before), Four(list), Four(1), Four(50), Four(0), Locked ? Four(9) : []));
                places.Clear();
            }

            Add(1, Document());
            Add(2, Master());
            for (var i = 0; i < _slides.Count; i++)
            {
                Add(10 + i, Page(_slides[i].Shapes, _slides[i].Hidden, _slides[i].Footer));
            }

            if (Notes is not null)
            {
                Add(100, Record(15, 0, 0x3F0, Record(1, 0, 0x3F1, Four(256), Four(0)), Drawing(Box(0, 1, Text(2, Notes)))));
            }

            Save(0);
            if (Newer is not null)
            {
                var before = bytes.Count - 36;
                Add(10, Page(Newer, false, null));
                Save(before);
            }

            // Shorter streams would be stored in another way.
            return [.. bytes, .. new byte[Math.Max(0, 5000 - bytes.Count)]];
        }

        private Ppt Slide(bool hidden, string? footer, params byte[][] shapes)
        {
            _slides.Add(([.. shapes.SelectMany(s => s)], hidden, footer));
            return this;
        }

        private static byte[] Persist(int number, long id) => Record(0, 0, 0x3F3, Four(number), Four(0), Four(0), Four(id), Four(0));

        private byte[] Document() => Record(
            15, 0, 0x3E8,
            Record(1, 0, 0x3E9, Four(5760), Four(4320), Four(4320), Four(5760), Four(1), Four(2), Four(0), Four(0), Two(1), Two(0), [0, 0, 0, 0]),
            Record(15, 0, 0x3F2, Record(15, 0, 0x7D5, Record(0, 0, 0xFB7, [.. Encoding.Unicode.GetBytes("Arial".PadRight(32, '\0'))], Four(0)))),
            Link is null ? [] : Record(15, 0, 0x409, Record(15, 0, 0xFD7, Record(0, 0, 0xFD3, Four(7)), Record(0, 1, 0xFBA, Encoding.Unicode.GetBytes(Link)))),
            Record(15, 1, 0xFF0, Persist(2, 0x80000000)),
            Record(15, 0, 0xFF0, [.. _slides.Select((_, i) => Persist(10 + i, 256 + i))]),
            Notes is null ? [] : Record(15, 2, 0xFF0, Persist(100, 900)));

        private byte[] Master()
        {
            // Mask and values of each level: a bullet or none, and the indents; then the size of the letters.
            static byte[] Level(int left, int size, bool bullet) => [.. Four(0x181), .. Two(bullet ? 1 : 0), .. Two(0x2022), .. Two(left), .. Four(0x20000), .. Two(size)];
            return Record(
                15, 0, 0x3F8, Record(2, 0, 0x3EF, Four(1), Four(0), Four(0), Four(0), Two(7), Two(0)),
                Record(0, 0, 0xFA3, Two(1), Level(0, 44, false)), Record(0, 1, 0xFA3, Two(2), Level(216, 32, true), Level(288, 28, true)), Record(0, 4, 0xFA3, Two(1), Level(0, 18, false)),
                Drawing([.. MasterShapes.SelectMany(s => s)]),
                Record(0, 1, 0x7F0, Four(0xFFFFFF), Four(0), Four(0x808080), Four(0), Four(0xE3E0BB), Four(0x993333), Four(0x999900), Four(0x00CC99)));
        }

        private static byte[] Drawing(byte[] shapes) => Record(15, 0, 0x40C, Record(15, 0, 0xF002, Record(15, 0, 0xF003, Record(15, 0, 0xF004, Record(1, 0, 0xF009, new byte[16]), Record(2, 0, 0xF00A, Four(1024), Four(5))), shapes)));

        private static byte[] Page(byte[] shapes, bool hidden, string? footer) => Record(
            15, 0, 0x3EE, Record(2, 0, 0x3EF, Four(16), Four(0), Four(0), Four(0x80000000), Four(0), Two(7), Two(0)),
            hidden ? Record(0, 0, 0x3F9, Four(0), Four(0), Two(0), Two(4), Four(0)) : [],
            footer is null ? [] : Record(15, 0, 0xFD9, Record(0, 0, 0xFDA, Two(0), Two(8 | 32)), Record(0, 2, 0xFBA, Encoding.Unicode.GetBytes(footer))),
            Drawing(shapes));
    }
}
