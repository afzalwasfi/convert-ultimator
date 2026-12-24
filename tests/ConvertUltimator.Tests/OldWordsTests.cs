using System.Buffers.Binary;
using System.Text;
using ConvertUltimator.Core;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Old;
using SkiaSharp;
using Xunit;

namespace ConvertUltimator.Tests;

/// <summary>Word files from before 2007 and rich text, read into the shared model and written again.</summary>
public sealed class OldWordsTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("cu-oldwords-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    // The container.

    [Fact]
    public void The_old_container_gives_out_small_and_large_streams()
    {
        var large = Enumerable.Range(0, 9000).Select(i => (byte)(i * 7)).ToArray();
        var file = CompoundFile.Open(Container(("Small", [1, 2, 3]), ("Large", large)));
        Assert.Equal([1, 2, 3], file.Stream("Small"));
        Assert.Equal(large, file.Stream("Large"));
        Assert.Null(file.Stream("Nothing"));
    }

    [Fact]
    public void A_damaged_container_never_goes_round_in_circles()
    {
        var bytes = Container(("Small", [1, 2, 3]), ("Large", new byte[9000]));

        // The chain of the large stream leads back to itself.
        var chains = (int)(512 * (BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(76)) + 1));
        for (var i = 0; i < 16; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(chains + (i * 4)), (uint)i);
        }

        try
        {
            Assert.True((CompoundFile.Open(bytes).Stream("Large")?.Length ?? 0) <= 9000);
        }
        catch (ConversionException)
        {
        }

        Assert.Throws<ConversionException>(() => CompoundFile.Open(bytes[..300]));
        Assert.Throws<ConversionException>(() => CompoundFile.Open(new byte[4096]));
    }

    // Word 97 to 2003 and before.

    [Fact]
    public void Old_word_files_keep_their_letters_and_their_bold_words()
    {
        var flow = DocReader.Read(Save("a.doc", Container(Word97("Plain “bold” caf\u00e9\r", "Привет 你好\r", bold: (6, 12)))), Ct);
        var paragraphs = Paragraphs(flow);
        Assert.Equal(["Plain “bold” café", "Привет 你好"], paragraphs.Select(Text));
        var bold = Assert.Single(paragraphs[0].Pieces.OfType<TextPiece>(), t => t.Look.Bold);
        Assert.Equal("“bold”", bold.Text);
    }

    [Fact]
    public void Word_95_files_give_their_text()
    {
        var flow = DocReader.Read(Save("b.doc", Container(("WordDocument", Word95("First line\rSecond \x93line\x94\r")))), Ct);
        Assert.Equal(["First line", "Second “line”"], Paragraphs(flow).Select(Text));
    }

    [Fact]
    public void Files_that_cannot_be_read_say_why()
    {
        string Why(string name, byte[] bytes) => Assert.Throws<ConversionException>(() => DocReader.Read(Save(name, bytes), Ct)).Message;
        var (_, locked) = Word97("Secret\r", "", (0, 0))[0];
        locked[11] |= 1;
        Assert.Contains("password", Why("locked.doc", Container(("WordDocument", locked), ("1Table", new byte[100]))), StringComparison.Ordinal);
        Assert.Contains("damaged", Why("half.doc", Container(Word97("Text\r", "", (0, 0)))[..700]), StringComparison.Ordinal);
        Assert.Contains("not a Word document", Why("book.doc", OfficeSamples.Compound("Workbook", new byte[5000])), StringComparison.Ordinal);
        Assert.Throws<ConversionException>(() => RtfReader.Read(Save("no.rtf", "Just text"u8.ToArray()), Ct));
    }

    [Fact]
    public void Rich_text_with_the_name_of_a_word_file_is_read_too() =>
        Assert.Equal("Hello", Text(Paragraphs(DocReader.Read(Save("c.doc", "{\\rtf1 Hello}"u8.ToArray()), Ct))[0]));

    [Fact]
    public void Damaged_word_files_end_in_a_result_or_a_clear_message()
    {
        var good = Container(Word97("Some text\rand more of it\r", "Привет\r", (2, 6)));
        var random = new Random(7);
        for (var round = 0; round < 300; round++)
        {
            Ct.ThrowIfCancellationRequested();
            var bytes = (byte[])good.Clone();
            for (var i = random.Next(1, 40); i > 0; i--)
            {
                bytes[random.Next(bytes.Length)] = (byte)random.Next(256);
            }

            try
            {
                DocReader.Read(Save("d.doc", round % 5 == 0 ? bytes[..random.Next(bytes.Length)] : bytes), Ct);
            }
            catch (ConversionException)
            {
            }
        }
    }

    // Reading rich text.

    [Fact]
    public void Letters_come_from_code_pages_and_from_unicode()
    {
        var flow = Rtf(@"{\rtf1\ansi\ansicpg1252{\fonttbl{\f0\fcharset0 Arial;}{\f1\fcharset204 Arial;}{\f2\fcharset128 MS Mincho;}}\f0 caf\'e9 \f1 \'cf\'f0\'e8 \f2 \'93\'fa \f0\uc1\u8364? \uc2\u1055 ab.\uc0\u-10179\u-8704!\~\_\-}");
        Assert.Equal("café При 日 € П.😀!\u00A0\u2011\u00AD", Text(Paragraphs(flow)[0]));
    }

    [Fact]
    public void Formatting_and_styles_are_kept()
    {
        var flow = Rtf(@"{\rtf1{\fonttbl{\f0 Arial;}{\f1 Georgia;}}{\colortbl;\red255\green0\blue0;}{\stylesheet{Normal;}{\s1\outlinelevel0 heading 1;}}"
            + @"\pard\s1\outlinelevel0\qc\sb240\sa120\f1\fs48\cf1 Title\par\pard\plain\li720\fi-360\sl360\slmult1\tqr\tldot\tx5000 a\tab {\b b}{\i\ul c}{\super 2}\par}");
        var (title, text) = (Paragraphs(flow)[0], Paragraphs(flow)[1]);
        Assert.Equal(("Heading 1", 1, Side.Center, 12f, 6f), (title.Style, title.Heading, title.Setting.Side, title.Before, title.After));
        var look = Assert.IsType<TextPiece>(title.Pieces[0]).Look;
        Assert.Equal(("Georgia", 24f, new SKColor(255, 0, 0)), (look.Font, look.Size, look.Color));
        Assert.Equal((36f, -18f, LineRule.Multiple, 1.5f), (text.Setting.Left, text.Setting.First, text.Setting.Rule, text.Setting.Line));
        Assert.Equal(new TabStop(250, TabKind.Right, '.'), Assert.Single(text.Setting.Tabs));
        Assert.IsType<TabPiece>(text.Pieces[1]);
        Assert.True(Look(text, "b").Bold);
        Assert.True(Look(text, "c") is { Italic: true, Underline: true, Bold: false });
        Assert.Equal(Script.Super, Look(text, "2").Script);
    }

    [Fact]
    public void Lists_count_in_the_new_and_the_old_way()
    {
        var flow = Rtf(@"{\rtf1{\*\listtable{\list{\listlevel\levelnfc0\levelstartat3{\leveltext\'02\'00.;}{\levelnumbers\'01;}\fi-360\li720}{\listlevel\levelnfc4\levelstartat1{\leveltext\'04\'00.\'01);}{\levelnumbers\'01\'03;}}\listid5}}"
            + @"{\*\listoverridetable{\listoverride\listid5\listoverridecount0\ls1}}\pard\ls1 a\par b\par\pard\ls1\ilvl1 c\par\pard\ls1 d\par"
            + @"\pard{\*\pn\pnlvlbody\pndec\pnstart7{\pntxta )}}e\par{\pntext 8)\tab}f\par}");
        Assert.Equal(["3.", "4.", "4.a)", "5.", "7)"], Paragraphs(flow).Take(5).Select(p => p.List?.Text));
        Assert.Equal((36f, -18f), (Paragraphs(flow)[0].Setting.Left, Paragraphs(flow)[0].Setting.First));
    }

    [Fact]
    public void Tables_keep_merged_cells_borders_and_tables_inside()
    {
        var flow = Rtf(@"{\rtf1{\colortbl;\red0\green0\blue255;}\trowd\trleft0\clvmgf\clbrdrt\brdrs\brdrw20\brdrcf1\cellx2000\clcbpat1\cellx4000\cellx6000\intbl a\cell b\cell c\cell\row"
            + @"\trowd\clvmrg\cellx2000\cellx6000\intbl\cell\itap2 inner\nestcell{\*\nesttableprops\trowd\cellx1000\nestrow}\pard\intbl after\cell\row\pard end\par}");
        var table = Assert.IsType<FlowTable>(flow.Sections[0].Blocks[0]);
        Assert.Equal([100f, 100f, 100f], table.Columns);
        Assert.Equal(2, table.Rows[0].Cells[0].Rows);
        Assert.Equal((1f, new SKColor(0, 0, 255)), (table.Rows[0].Cells[0].Border.Top.Width, table.Rows[0].Cells[0].Border.Top.Color));
        Assert.Equal(new SKColor(0, 0, 255), table.Rows[0].Cells[1].Shade);
        Assert.True(table.Rows[1].Cells[0].Covered);
        Assert.Equal(2, table.Rows[1].Cells[1].Columns);
        Assert.IsType<FlowTable>(table.Rows[1].Cells[1].Blocks[0]);
        Assert.Equal("end", Text(Assert.IsType<FlowParagraph>(flow.Sections[0].Blocks[1])));
    }

    [Fact]
    public void Tables_of_newer_word_files_are_placed_by_their_text()
    {
        float Indent(string words) => Assert.IsType<FlowTable>(Rtf(@"{\rtf1\trowd\trgaph108\trpaddl108" + words + @"\cellx3000\intbl a\cell\row}").Sections[0].Blocks[0]).Indent;
        Assert.Equal(0.25f, Indent(@"\trleft5"));
        Assert.Equal(-5.4f, Indent(@"\trleft5\tblind0\tblindtype3"), 2);
        Assert.Equal(0.25f, Indent(@"\trleft5\tblind0\tblindtype0"));
    }

    [Fact]
    public void Pictures_notes_fields_and_shapes_are_found()
    {
        var picture = Convert.ToHexString(Png());
        var flow = Rtf(@"{\rtf1 See {\field{\*\fldinst HYPERLINK ""https://example.com/""}{\fldrslt there}}\chftn{\footnote\chftn  A note}{\pict\picwgoal1440\pichgoal720\picscalex50\pngblip " + picture + @"}\par"
            + @"{\shp{\*\shpinst\shpleft200\shptop100\shpright2200\shpbottom1100\shpbxmargin\shpbypara\shpwr3{\sp{\sn shapeType}{\sv 3}}{\sp{\sn fillColor}{\sv 255}}{\shptxt In the box\par}}}"
            + @"{\pict{\*\picprop{\sp{\sn shapeType}{\sv 1}}{\sp{\sn fillColor}{\sv 10070188}}{\sp{\sn fHorizRule}{\sv 1}}{\sp{\sn dxHeightHR}{\sv 30}}}\wmetafile8}Page {\field{\*\fldinst PAGE \\* roman}{\fldrslt ii}}\par{\header Top\par}}");
        var (first, second) = (Paragraphs(flow)[0], Paragraphs(flow)[1]);
        Assert.Equal("https://example.com/", Look(first, "there").Link);
        var note = Assert.Single(first.Pieces.OfType<NotePiece>());
        Assert.Equal("1", note.Mark);
        Assert.Contains("A note", Text(Assert.IsType<FlowParagraph>(note.Blocks[0])), StringComparison.Ordinal);
        var image = Assert.Single(first.Pieces.OfType<PicturePiece>());
        Assert.Equal((36f, 36f), (image.Width, image.Height));

        var (shape, rule) = (second.Pieces.OfType<FloatPiece>().First(), second.Pieces.OfType<FloatPiece>().Last());
        Assert.Equal((100f, 50f, 10f, 5f, Reference.Margin, "ellipse", SKColors.Red), (shape.Width, shape.Height, shape.X, shape.Y, shape.AcrossFrom, shape.Preset, shape.Fill));
        Assert.Equal("In the box", Text(Assert.IsType<FlowParagraph>(shape.Blocks[0])));
        Assert.True(rule is { InLine: true, Height: 1.5f, Width: > 400 });
        Assert.Equal(NumberKind.LowerRoman, Assert.Single(second.Pieces.OfType<PagePiece>()).Kind);
        Assert.Equal("Top", Text(Assert.IsType<FlowParagraph>(flow.Sections[0].Header![0])));
    }

    [Fact]
    public void LibreOffice_leaves_to_the_style_what_word_writes_out()
    {
        const string text = @"{\stylesheet{\s1\qc\b\fs40 Big;}}\pard\plain\s1 Hello\par}";
        var word = Paragraphs(Rtf(@"{\rtf1" + text))[0];
        var office = Paragraphs(Rtf(@"{\rtf1{\*\generator LibreOffice/24.2 LibreOffice_project;}" + text))[0];
        Assert.False(Look(word, "Hello").Bold);
        Assert.True(Look(office, "Hello") is { Bold: true, Size: 20 });
        Assert.Equal(Side.Center, office.Setting.Side);
    }

    [Theory]
    [InlineData(@"{\rtf1 {\b open")]
    [InlineData(@"{\rtf1 }}}} after }")]
    [InlineData(@"{\rtf1 \bin999999999 x}")]
    [InlineData(@"{\rtf1 \cell\row\nestrow\nestcell\cell text\par}")]
    [InlineData(@"{\rtf1{\stylesheet{\s1\sbasedon2 a;}{\s2\sbasedon1 b;}}\s1 text\par}")]
    [InlineData(@"{\rtf1\li-99999999999\fs-5\paperw-1\cols99999\u99999? \trowd\cellx-5\cellx-9\intbl a\cell\row}")]
    public void Strange_rich_text_is_read_as_well_as_possible(string text) => Assert.NotEmpty(Rtf(text).Sections);

    [Fact]
    public void Groups_without_end_do_no_harm()
    {
        var text = @"{\rtf1 a" + string.Concat(Enumerable.Repeat("{", 200_000));
        try
        {
            Rtf(text);
        }
        catch (ConversionException)
        {
        }

        Rtf(@"{\rtf1 " + string.Concat(Enumerable.Repeat(@"{\footnote{\shp{\*\shpinst{\shptxt ", 300)) + "deep");
    }

    // Writing rich text, seen through the reader.

    [Fact]
    public void Text_of_every_kind_survives()
    {
        const string text = "Tom & {Jerry} \\ é ñ — “q” € Привет Ελληνικά 你好 日本語 한국어 😀 a\u00A0b\u2011c\u00ADd";
        Assert.Equal(text, Text(Paragraphs(Again(new Flow([new Section([P(text)])])))[0]));
        Assert.Matches("^[\\x20-\\x7E\\n]*$", Written(new Flow([new Section([P(text)])])));
    }

    [Fact]
    public void Looks_and_settings_survive()
    {
        var look = Of("Georgia", 13.5f) with { Bold = true, Italic = true, Underline = true, Strike = true, Color = new SKColor(1, 2, 3), Back = SKColors.Yellow, Case = Case.Small, Spacing = 1.5f, Stretch = 0.8f, Rise = 3 };
        var setting = new Setting { Side = Side.Justify, Left = 40, Right = 10, First = -15, Rule = LineRule.Exact, Line = 20, Tabs = [new TabStop(100, TabKind.Decimal, '-'), new TabStop(200, TabKind.Center)] };
        var written = new FlowParagraph([new TextPiece("one", look), new TabPiece(look), new TextPiece("two", Of("Arial", 10))])
        {
            Setting = setting,
            End = look,
            Before = 5,
            After = 7,
            Style = "My style",
            KeepWithNext = true,
            KeepTogether = true,
            NoLonelyLines = false,
            NewPage = true,
            Shade = SKColors.Beige,
            Border = Edges.All(new Edge(1.5f, SKColors.Green, EdgeKind.Dashed, 4)),
        };
        var read = Paragraphs(Again(new Flow([new Section([P("first"), P("second"), written])])))[2];
        Assert.Equal(look, Look(read, "one"));
        Assert.Equal(Of("Arial", 10), Look(read, "two"));
        Assert.Equal(setting.Tabs, read.Setting.Tabs);
        Assert.Equal(setting with { Tabs = [] }, read.Setting with { Tabs = [] });
        Assert.Equal((5f, 7f, "My style", true, true, false, true), (read.Before, read.After, read.Style, read.KeepWithNext, read.KeepTogether, read.NoLonelyLines, read.NewPage));
        Assert.Equal((written.Shade, written.Border), (read.Shade, read.Border));
    }

    [Fact]
    public void Text_from_right_to_left_survives()
    {
        FlowParagraph Arabic(Side side) => P("سلام دنیا") with { Setting = new Setting { RightToLeft = true, Side = side, Left = 10, Right = 30, First = 5 } };
        var read = Paragraphs(Again(new Flow([new Section([P("English"), P("English"), Arabic(Side.Start), Arabic(Side.Left), Arabic(Side.Center)])])));
        Assert.Equal([Side.Start, Side.Left, Side.Center], read.Skip(2).Select(p => p.Setting.Side));
        Assert.All(read.Skip(2), p => Assert.Equal((true, 10f, 30f, 5f), (p.Setting.RightToLeft, p.Setting.Left, p.Setting.Right, p.Setting.First)));
        Assert.Equal("سلام دنیا", Text(read[2]));
    }

    [Fact]
    public void Lists_are_real_and_show_the_same_numbers()
    {
        FlowParagraph Item(string mark, int number, int level = 0, int id = 1, NumberKind kind = NumberKind.Decimal) =>
            P("item") with { List = new ListMark(mark, Of("Calibri", 11), id, level, number > 0, number, kind), Setting = new Setting { Left = 36 * (level + 1), First = -18 } };
        var written = new Flow([new Section([Item("2.", 2), Item("3.", 3), Item("3.a)", 1, 1, 1, NumberKind.LowerLetter), Item("3.b)", 2, 1, 1, NumberKind.LowerLetter), Item("4.", 4), Item("9.", 9), Item("•", 0, 0, 2), Item("X", 10, 0, 3, NumberKind.UpperRoman)])]);
        Assert.Equal(["2.", "3.", "3.a)", "3.b)", "4.", "9.", "•", "X"], Paragraphs(Again(written)).Select(p => p.List?.Text));
        Assert.Contains("\\listtable", Written(written), StringComparison.Ordinal);
    }

    [Fact]
    public void Tables_survive_with_all_their_cells()
    {
        var line = new Edge(1, SKColors.Black);
        FlowCell Cell(string text) => new([P(text)]) { Border = Edges.All(line), Padding = new SKRect(5, 1, 6, 2) };
        var inner = new FlowTable([50, 60], [new FlowRow([Cell("x"), Cell("y")])]);
        var table = new FlowTable([100, 80, 60],
        [
            new FlowRow([Cell("a") with { Rows = 2, Shade = SKColors.Silver }, Cell("b") with { Columns = 2, TextAt = Side.Center }]) { Header = true, Height = 30 },
            new FlowRow([Cell("") with { Covered = true, Rows = 1 }, Cell("c") with { Turn = 90 }, new FlowCell([inner]) { Padding = default }]) { KeepTogether = true },
            new FlowRow([Cell("d") with { Columns = 2 }]) { Skip = 1, Height = 25, Exact = true },
        ])
        { Indent = 12 };
        var blocks = Again(new Flow([new Section([table, table with { Side = Side.Center }, P("end")])])).Sections[0].Blocks;
        var tables = blocks.OfType<FlowTable>().ToList();
        Assert.Equal(2, tables.Count);
        Assert.Equal(Side.Center, tables[1].Side);
        var read = tables[0];
        Assert.Equal((12f, 3), (read.Indent, read.Rows.Count));
        Assert.Equal([100f, 80f, 60f], read.Columns);
        var first = read.Rows[0];
        Assert.True(first is { Header: true, Height: 30, Exact: false });
        Assert.True(first.Cells[0] is { Rows: 2 } && first.Cells[0].Shade == SKColors.Silver && first.Cells[0].Border == Edges.All(line));
        Assert.Equal(new SKRect(5, 1, 6, 2), first.Cells[0].Padding);
        Assert.True(first.Cells[1] is { Columns: 2, TextAt: Side.Center });
        Assert.True(read.Rows[1] is { KeepTogether: true } && read.Rows[1].Cells[0].Covered && read.Rows[1].Cells[1].Turn == 90);
        Assert.Equal([50f, 60f], Assert.IsType<FlowTable>(read.Rows[1].Cells[2].Blocks[0]).Columns);
        Assert.True(read.Rows[2] is { Skip: 1, Height: 25, Exact: true });
    }

    [Fact]
    public void Pages_headers_and_notes_survive()
    {
        var look = Of("Calibri", 11);
        var note = new NotePiece("1", look with { Script = Script.Super }, [P("1 Below")]);
        var end = new NotePiece("i", look with { Script = Script.Super }, [P("i At the end")], AtEnd: true);
        var first = new Section([new FlowParagraph([new TextPiece("a", look), note, end]) { End = look }])
        {
            PageWidth = 842,
            PageHeight = 595,
            Left = 50,
            Top = 60,
            FirstIsDifferent = true,
            Header = [P("Usual")],
            FirstHeader = [P("First")],
            Footer = [new FlowParagraph([new PagePiece(look, Kind: NumberKind.LowerRoman), new TextPiece("/", look), new PagePiece(look, Total: true)]) { End = look }],
            FirstNumber = 5,
            Numbers = NumberKind.LowerRoman,
        };
        var second = new Section([P("b"), new FlowParagraph([new TextPiece("c", look), new NewPagePiece(), new TextPiece("d", look)]) { End = look }]) { Start = SectionStart.OddPage, Columns = [(200, 30), (150, 0)], ColumnLine = true };
        var read = Again(new Flow([first, second]) { Title = "Übung {1}", Author = "Zoë", Language = "de-DE" });
        Assert.Equal(("Übung {1}", "Zoë", "de-DE", 2), (read.Title, read.Author, read.Language, read.Sections.Count));
        var (one, two) = (read.Sections[0], read.Sections[1]);
        Assert.Equal((842f, 595f, 50f, 60f, true, 5, NumberKind.LowerRoman), (one.PageWidth, one.PageHeight, one.Left, one.Top, one.FirstIsDifferent, one.FirstNumber, one.Numbers));
        Assert.Equal(("Usual", "First"), (Text((FlowParagraph)one.Header![0]), Text((FlowParagraph)one.FirstHeader![0])));
        Assert.Equal([false, true], ((FlowParagraph)one.Footer![0]).Pieces.OfType<PagePiece>().Select(p => p.Total));
        var notes = Paragraphs(read)[0].Pieces.OfType<NotePiece>().ToList();
        Assert.Equal([("1", false, "1 Below"), ("i", true, "i At the end")], notes.Select(n => (n.Mark, n.AtEnd, Text((FlowParagraph)n.Blocks[0]))));
        Assert.Equal((SectionStart.OddPage, true, 2), (two.Start, two.ColumnLine, two.Blocks.Count));
        Assert.Equal([(200f, 30f), (150f, 0f)], two.Columns);
        Assert.Contains(((FlowParagraph)two.Blocks[1]).Pieces, p => p is NewPagePiece);
    }

    [Fact]
    public void Links_pictures_and_shapes_survive()
    {
        var look = Of("Calibri", 11);
        var form = new FloatPiece(120, 60) { X = 30, Y = 10, AcrossFrom = Reference.Page, DownFrom = Reference.Margin, Wrap = Wrap.Around, Preset = "ellipse", Fill = SKColors.Orange, Line = new Edge(2, SKColors.Navy), Turn = 30, Blocks = [P("Inside")], TextAt = Side.Center };
        var drawn = new FloatPiece(100, 100) { Preset = "roundRect", Adjust = new Dictionary<string, double> { ["adj"] = 30000 }, Fill = SKColors.Pink, Wrap = Wrap.None, Behind = true };
        var group = new FloatPiece(200, 100) { Wrap = Wrap.Above, Across = Side.Right, Parts = [new FloatPiece(50, 40) { X = 20, Y = 30, Fill = SKColors.Red }, new FloatPiece(60, 20) { X = 100, Preset = "line", FlipY = true, Line = new Edge(1, SKColors.Black) }] };
        var flow = Again(new Flow([new Section([
            new FlowParagraph([new TextPiece("web", look with { Link = "https://example.com/a?b=c&d=%20e" }), new TextPiece("place", look with { Link = "#here" })]) { End = look },
            new FlowParagraph([new PicturePiece(Png(), 40, 30, "A dot", new SKRect(0.1f, 0.2f, 0.3f, 0)), form, drawn, group]) { End = look, Names = ["here"] },
        ])]));
        var (text, shapes) = (Paragraphs(flow)[0], Paragraphs(flow)[1]);
        Assert.Equal(("https://example.com/a?b=c&d=%20e", "#here"), (Look(text, "web").Link, Look(text, "place").Link));
        Assert.Equal(["here"], shapes.Names);
        var picture = Assert.Single(shapes.Pieces.OfType<PicturePiece>());
        Assert.Equal((40f, 30f, "A dot"), (MathF.Round(picture.Width, 2), MathF.Round(picture.Height, 2), picture.Alt));
        Assert.Equal((0.1f, 0.2f, 0.3f), (picture.Crop.Left, picture.Crop.Top, picture.Crop.Right), (a, b) => Math.Abs(a.Item1 - b.Item1) + Math.Abs(a.Item2 - b.Item2) + Math.Abs(a.Item3 - b.Item3) < 0.01f);

        var floats = shapes.Pieces.OfType<FloatPiece>().ToList();
        var oval = floats[0];
        Assert.Equal((120f, 60f, 30f, 10f, 30f, "ellipse", Reference.Page, Reference.Margin, Wrap.Around), (oval.Width, oval.Height, oval.X, oval.Y, oval.Turn, oval.Preset, oval.AcrossFrom, oval.DownFrom, oval.Wrap));
        Assert.Equal((form.Fill, form.Line, Side.Center, "Inside"), (oval.Fill, oval.Line, oval.TextAt, Text((FlowParagraph)oval.Blocks[0])));
        Assert.True(floats[1] is { Drawn: not null, Behind: true, Wrap: Wrap.None });
        Assert.Equal((Wrap.Above, Side.Right, 2), (floats[2].Wrap, floats[2].Across, floats[2].Parts.Count));
        Assert.Equal((20f, 30f, 50f, 40f), (floats[2].Parts[0].X, floats[2].Parts[0].Y, floats[2].Parts[0].Width, floats[2].Parts[0].Height));
        Assert.True(floats[2].Parts[1] is { Preset: "line", FlipY: true });
    }

    [Fact]
    public void An_empty_document_can_be_written() => Assert.Single(Again(new Flow([])).Sections);

    [Fact]
    public void Writing_stops_when_asked()
    {
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => RtfWriter.Write(new Flow([new Section([P("a")])]), new MemoryStream(), "t", stop.Token));
        Assert.ThrowsAny<OperationCanceledException>(() => RtfReader.Read(Encoding.ASCII.GetBytes(@"{\rtf1 " + string.Concat(Enumerable.Repeat(@"a\par ", 100_000)) + "}"), stop.Token));
    }

    private static Flow Rtf(string text) => RtfReader.Read(Encoding.Latin1.GetBytes(text), Ct);

    private static string Written(Flow flow)
    {
        using var file = new MemoryStream();
        RtfWriter.Write(flow, file, "Title", Ct);
        return Encoding.Latin1.GetString(file.ToArray());
    }

    private static Flow Again(Flow flow) => Rtf(Written(flow));

    private static Look Of(string font, float size) => Core.Converters.Documents.Layout.Look.Default with { Font = font, Size = size };

    private static FlowParagraph P(string text) => new([new TextPiece(text, Of("Calibri", 11))]) { End = Of("Calibri", 11) };

    private static List<FlowParagraph> Paragraphs(Flow flow) => [.. flow.Sections.SelectMany(s => s.Blocks).OfType<FlowParagraph>()];

    private static string Text(FlowParagraph paragraph) => string.Concat(paragraph.Pieces.OfType<TextPiece>().Select(t => t.Text));

    private static Look Look(FlowParagraph paragraph, string text) => paragraph.Pieces.OfType<TextPiece>().First(t => t.Text.Contains(text, StringComparison.Ordinal)).Look;

    private string Save(string name, byte[] bytes)
    {
        var path = Path.Combine(_folder, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static byte[] Png()
    {
        using var surface = SKSurface.Create(new SKImageInfo(8, 8));
        surface.Canvas.Clear(SKColors.Teal);
        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    /// <summary>The smallest Word file with a piece in one-byte letters, a piece in Unicode, and some bold ones in the first.</summary>
    private static (string Name, byte[] Bytes)[] Word97(string narrow, string wide, (int From, int To) bold)
    {
        const int text = 1024, second = 1536, page = 4;
        var main = new byte[(page + 1) * 512];
        U16(main, 0, 0xA5EC);
        U16(main, 2, 0xC1);
        U16(main, 10, 0x200);
        U16(main, 32, 14);
        U16(main, 62, 22);
        U32(main, 76, narrow.Length + wide.Length);
        U16(main, 152, 93);
        OneByte.GetBytes(narrow).CopyTo(main, text);
        Encoding.Unicode.GetBytes(wide).CopyTo(main, second);

        // Where the letters are: one bit of the place says that they take one byte.
        var pieces = wide.Length > 0 ? 2 : 1;
        var table = new byte[200];
        table[0] = 2;
        U32(table, 1, ((pieces + 1) * 4) + (pieces * 8));
        U32(table, 9, narrow.Length);
        var items = 5 + ((pieces + 1) * 4);
        U32(table, items + 2, (text * 2) | 0x40000000);
        if (pieces == 2)
        {
            U32(table, 13, narrow.Length + wide.Length);
            U32(table, items + 10, second);
        }

        U32(main, 154 + (33 * 8), 0);
        U32(main, 154 + (33 * 8) + 4, items + (pieces * 8));

        // The page of formatting: three runs, of which the middle one is bold.
        var fkp = page * 512;
        foreach (var (at, place) in new[] { text, text + bold.From, text + bold.To, text + narrow.Length }.Index())
        {
            U32(main, fkp + (at * 4), place);
        }

        main[fkp + 17] = 240;
        ((ReadOnlySpan<byte>)[3, 0x35, 0x08, 1]).CopyTo(main.AsSpan(fkp + 480));
        main[fkp + 511] = 3;
        U32(table, 100, text);
        U32(table, 104, text + narrow.Length);
        U32(table, 108, page);
        U32(main, 154 + (12 * 8), 100);
        U32(main, 154 + (12 * 8) + 4, bold.To > bold.From ? 12 : 0);
        return [("WordDocument", main), ("1Table", table)];
    }

    private static byte[] Word95(string text)
    {
        var main = new byte[2048];
        U16(main, 0, 0xA5DC);
        U16(main, 2, 104);
        U32(main, 0x18, 1024);
        U32(main, 0x1C, 1024 + text.Length);
        U32(main, 0x34, text.Length);
        Encoding.Latin1.GetBytes(text).CopyTo(main, 1024);
        return main;
    }

    private static Encoding OneByte => CodePagesEncodingProvider.Instance.GetEncoding(1252)!;

    private static void U16(byte[] bytes, int at, int value) => BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(at), (ushort)value);

    private static void U32(byte[] bytes, int at, int value) => BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(at), value);

    /// <summary>The old Office container. Streams under 4096 bytes share a stream of their own, in parts of 64 bytes.</summary>
    private static byte[] Container(params (string Name, byte[] Bytes)[] streams)
    {
        const int end = -2;
        var small = new MemoryStream();
        var smallChain = new List<int>();
        var large = new List<byte[]>();
        var entries = new List<(string Name, int Kind, int Start, int Size)> { ("Root Entry", 5, 0, 0) };

        // Sector 0 is the table of chains, 1 the folder, 2 the chains of the small parts, and then the parts themselves.
        var smallSectors = (streams.Where(s => s.Bytes.Length < 4096).Sum(s => (s.Bytes.Length + 63) / 64 * 64) + 511) / 512;
        var next = 3 + smallSectors;
        foreach (var (name, bytes) in streams)
        {
            var isSmall = bytes.Length < 4096;
            entries.Add((name, 2, isSmall ? smallChain.Count : next, bytes.Length));
            if (isSmall)
            {
                var parts = (bytes.Length + 63) / 64;
                smallChain.AddRange(Enumerable.Range(1, parts).Select(i => i == parts ? end : smallChain.Count + i).ToArray());
                small.Write(bytes);
                small.Write(new byte[(parts * 64) - bytes.Length]);
            }
            else
            {
                large.Add(bytes);
                next += (bytes.Length + 511) / 512;
            }
        }

        var file = new byte[(next + 1) * 512];
        CompoundFile.Signature.CopyTo(file);
        U16(file, 30, 9);
        U16(file, 32, 6);
        U32(file, 44, 1);
        U32(file, 48, 1);
        U32(file, 56, 4096);
        U32(file, 60, 2);
        U32(file, 64, 1);
        U32(file, 68, end);
        file.AsSpan(76, 1460).Fill(0xFF);
        U32(file, 76, 0);
        U32(file, 512, -3);
        U32(file, 516, end);
        U32(file, 520, end);
        void Chain(int from, int count)
        {
            for (var i = 0; i < count; i++)
            {
                U32(file, 512 + ((from + i) * 4), i == count - 1 ? end : from + i + 1);
            }
        }

        Chain(3, smallSectors);
        small.ToArray().CopyTo(file, 4 * 512);
        var at = 3 + smallSectors;
        foreach (var bytes in large)
        {
            Chain(at, (bytes.Length + 511) / 512);
            bytes.CopyTo(file, (at + 1) * 512);
            at += (bytes.Length + 511) / 512;
        }

        file.AsSpan(3 * 512, 512).Fill(0xFF);
        foreach (var (i, part) in smallChain.Index())
        {
            U32(file, (3 * 512) + (i * 4), part);
        }

        entries[0] = ("Root Entry", 5, smallSectors > 0 ? 3 : end, (int)small.Length);
        file.AsSpan(1024, 512).Clear();
        foreach (var (i, (name, kind, start, size)) in entries.Index())
        {
            var entry = 1024 + (i * 128);
            Encoding.Unicode.GetBytes(name).CopyTo(file, entry);
            U16(file, entry + 64, (name.Length + 1) * 2);
            file[entry + 66] = (byte)kind;
            file[entry + 67] = 1;
            U32(file, entry + 68, -1);
            U32(file, entry + 72, i > 0 && i < entries.Count - 1 ? i + 1 : -1);
            U32(file, entry + 76, i == 0 ? 1 : -1);
            U32(file, entry + 116, start);
            U32(file, entry + 120, size);
        }

        return file;
    }
}
