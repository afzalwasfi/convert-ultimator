using System.Buffers.Binary;
using System.IO.Compression;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Layout.Shapes;
using ConvertUltimator.Core.Converters.Documents.Old.Art;
using SkiaSharp;
using Xunit;
using static ConvertUltimator.Tests.OldSlidesTests;

namespace ConvertUltimator.Tests;

/// <summary>The drawings that old Word, Excel and PowerPoint files share, and the ones Macs left in them.</summary>
public class OldArtTests
{
    private static readonly ArtPictures NoPictures = new([], null, null);

    [Fact]
    public void Later_settings_add_to_the_first_and_the_rest_comes_from_the_master()
    {
        // Filled is off in the first list; the second one only speaks of another bit.
        var own = Own(Settings([(0x1BF, 0x00100000), (0x181, 0x0000FF)]), Record(3, 1, 0xF122, Two(0x1BF), Four(0x00400040)));
        Assert.False(own.Is(0x1BF, 4, true));
        Assert.True(own.Is(0x1BF, 6, false));

        own.Master = Own(Settings([(0x1CB, 25400), (0x181, 0xFF0000)]));
        Assert.Equal(2, own.Points(0x1CB, 0));
        Assert.Equal(0x0000FFu, own.Get(0x181));
        Assert.Null(new ArtLook(NoPictures, _ => null).Fill(own));
    }

    [Fact]
    public void Colours_come_from_the_scheme_or_from_another_colour()
    {
        var look = new ArtLook(NoPictures, i => i == 4 ? new SKColor(10, 20, 30) : null);
        Assert.Equal(new SKColor(10, 20, 30), look.Color(0x08000004));
        Assert.Equal(new SKColor(0x12, 0x34, 0x56), look.Color(0x563412));

        // Half as light as the fill, as in the shadows that Office makes.
        var own = Own(Settings([(0x181, 0xC8C8C8)]));
        Assert.Equal(100, look.Color(0x108001F0, own)!.Value.Red, 3f);
    }

    [Theory]
    [InlineData(0, 2, 0)]
    [InlineData(50, 4, 90)]
    public void Gradients_go_there_or_there_and_back(int focus, int stops, int angle)
    {
        var own = Own(Settings([(0x180, 7), (0x181, 0x0000FF), (0x183, 0xFF0000), (0x18B, angle == 0 ? unchecked((uint)(-90 << 16)) : 0), (0x18C, (uint)focus), (0x1BF, 0x00100010)]));
        var paint = Assert.IsType<GradientPaint>(new ArtLook(NoPictures, _ => null).Fill(own));

        Assert.Equal((stops, angle), (paint.Stops.Count, (int)paint.Angle));
        Assert.Equal(focus == 0 ? SKColors.Blue : SKColors.Red, paint.Stops[0].Color);
        Assert.Equal(SKColors.Red, paint.Stops[^1].Color);
    }

    [Fact]
    public void Old_forms_get_the_handles_of_new_ones()
    {
        var round = Assert.IsType<PresetOutline>(ArtForms.Of(new ArtShape { Type = 2 }, 100, 50));
        Assert.Equal("roundRect", round.Name);
        Assert.Equal(16667, round.Adjust!["adj"], 1.0);

        // A freeform: a triangle in a box of 10 by 10.
        byte[] points = [.. Two(3), .. Two(3), .. Two(8), .. Four(0), .. Four(0), .. Four(10), .. Four(0), .. Four(10), .. Four(10)];
        byte[] steps = [.. Two(4), .. Two(4), .. Two(2), .. Two(0x4000), .. Two(0x0002), .. Two(0x6001), .. Two(unchecked((short)0x8000))];
        var free = new ArtShape { Type = 0 };
        var record = Record(3, 4, 0xF00B, Two(0x142), Four(10), Two(0x143), Four(10), Two(unchecked((short)0x8145)), Four(points.Length), Two(unchecked((short)0x8146)), Four(steps.Length), points, steps);
        free.Settings.Read(record, ArtRecords.At(record, 0, record.Length));
        var drawn = Assert.Single(Assert.IsType<PathOutline>(ArtForms.Of(free, 100, 100)).Paths);
        Assert.Equal((10f, 10f), (drawn.Width, drawn.Height));
        Assert.True(drawn.Steps.Count >= 4);
    }

    [Fact]
    public void Pictures_of_all_kinds_are_found_and_damaged_ones_are_left_out()
    {
        using var red = new SKBitmap(4, 4);
        red.Erase(SKColors.Red);
        var png = red.Encode(SKEncodedImageFormat.Png, 100).ToArray();
        byte[] dib = [.. Four(40), .. Four(1), .. Four(1), .. Two(1), .. Two(24), .. new byte[24], 0, 0, 255, 0];
        var mac = Pict(Order(0x1A, 0xFFFF, 0, 0), Order(0x31, 0, 0, 100, 100));
        using var small = new MemoryStream();
        using (var pack = new ZLibStream(small, CompressionLevel.Fastest, true))
        {
            pack.Write(mac);
        }

        static byte[] Entry(byte[] inside) => Record(2, 6, 0xF007, new byte[36], inside);
        var mark = new byte[16];
        byte[] pages = [.. Record(0, 0x6E0, 0xF01E, mark, [0xFF], png), 1, 2, 3];
        var list = Record(15, 0, 0xF000, Record(
            15, 5, 0xF001,
            Entry(Record(0, 0x6E1, 0xF01E, mark, mark, [0xFF], png)),
            Entry(Record(0, 0x7A8, 0xF01F, mark, [0xFF], dib)),
            Entry(Record(0, 0x542, 0xF01C, mark, Four(mac.Length), new byte[24], Four(small.Length), [0, 0xFE], small.ToArray())),
            Record(2, 6, 0xF007, new byte[36]),
            Entry(Record(0, 0x542, 0xF01C, mark, [1, 2, 3]))));
        var pictures = new ArtPictures(list, ArtRecords.At(list, 0, list.Length), pages);

        Assert.Equal(5, pictures.Count);
        Assert.Equal(png, pictures.Get(1));
        using var bitmap = SKBitmap.Decode(pictures.Get(2));
        Assert.Equal(SKColors.Red, bitmap.GetPixel(0, 0));
        Assert.Equal(mac, pictures.Get(3));
        Assert.Equal(png, pictures.Get(4));
        Assert.Null(pictures.Get(5));
        Assert.Null(pictures.Get(0));
        Assert.Null(pictures.Get(6));
    }

    [Fact]
    public void Boxes_inside_boxes_without_end_are_no_trouble()
    {
        var nested = Record(15, 0, 0xF004, Record(2, 1, 0xF00A, Four(1), Four(0)));
        for (var i = 0; i < 2000; i++)
        {
            nested = Record(15, 0, 0xF003, nested);
        }

        Assert.NotNull(ArtDrawing.Read(nested, new ArtRecord(0xF002, 15, 0, 0, nested.Length)));
        for (var cut = 0; cut < 200; cut++)
        {
            ArtDrawing.Read(nested, ArtRecords.At(nested, 0, cut));
        }
    }

    [Fact]
    public void Drawings_of_macs_show_shapes_lines_and_pictures()
    {
        // Two dots, green and blue, in a list of colours, stretched over the right half.
        byte[] dots = [
            .. Big(0x98, 0x8000 | 8, 0, 0, 1, 2, 0, 0, 0, 0, 72, 0, 72, 0, 0, 8, 1, 8, 0, 0, 0, 0, 0, 0),
            .. Big(0, 0, 0, 1, 0, 0, 0xFFFF, 0, 1, 0, 0, 0xFFFF), .. Big(0, 0, 1, 2, 0, 100, 50, 200, 0), 9, 7, 0, 1, 0, 0, 0, 0, 0, 0, 0];
        using var seen = Show(Pict(Order(0x1A, 0xFFFF, 0, 0), Order(0x31, 0, 0, 50, 50), Order(0x07, 10, 10), Order(0x20, 80, 0, 80, 190), dots));

        Assert.Equal(SKColors.Red, seen.GetPixel(25, 25));
        Assert.Equal(SKColors.White, seen.GetPixel(75, 25));
        Assert.Equal(SKColors.Red, seen.GetPixel(100, 85));
        Assert.Equal(new SKColor(0, 255, 0), seen.GetPixel(110, 25));
        Assert.Equal(SKColors.Blue, seen.GetPixel(190, 25));
    }

    [Fact]
    public void Damaged_drawings_of_macs_never_throw()
    {
        var good = Pict(Order(0x1A, 0xFFFF, 0, 0), Order(0x31, 0, 0, 50, 50), Order(0x0D, 20), [.. Big(0x28, 50, 50), 2, 65, 66, 0], [.. Big(0x70, 18, 0, 0, 9, 9, 0, 0, 9, 9)], [.. Big(0x80, 10, 0, 0, 9, 9)]);
        var random = new Random(3);
        for (var round = 0; round < 500; round++)
        {
            var bad = (byte[])good.Clone();
            for (var i = 0; i < 4; i++)
            {
                bad[random.Next(14, bad.Length)] = (byte)random.Next(256);
            }

            using var seen = Show(round % 4 == 0 ? bad[..random.Next(18, bad.Length)] : bad);
        }
    }

    private static ArtSettings Own(params byte[][] records)
    {
        var own = new ArtSettings();
        foreach (var record in records)
        {
            own.Read(record, ArtRecords.At(record, 0, record.Length));
        }

        return own;
    }

    private static byte[] Big(params int[] numbers)
    {
        var bytes = new byte[numbers.Length * 2];
        for (var i = 0; i < numbers.Length; i++)
        {
            BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(i * 2), (ushort)numbers[i]);
        }

        return bytes;
    }

    private static byte[] Order(int order, params int[] numbers) => [.. Big(order), .. Big(numbers)];

    /// <summary>200 wide and 100 high.</summary>
    private static byte[] Pict(params byte[][] orders) => [.. Big(0, 0, 0, 100, 200, 0x0011, 0x02FF, 0x0C00), .. new byte[24], .. orders.SelectMany(o => o), .. Big(0xFF)];

    private static SKBitmap Show(byte[] file)
    {
        var page = new DrawnPage(200, 100);
        Metafile.Load(file)!.Draw(page, new SKRect(0, 0, 200, 100));
        var seen = new SKBitmap(200, 100);
        using var canvas = new SKCanvas(seen);
        canvas.Clear(SKColors.White);
        page.Draw(canvas, new Dictionary<SKTypeface, SKTypeface>());
        return seen;
    }
}
