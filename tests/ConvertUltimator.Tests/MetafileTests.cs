using System.IO.Compression;
using System.Text;
using ConvertUltimator.Core.Converters.Documents.Layout;
using SkiaSharp;
using UglyToad.PdfPig;
using Xunit;

namespace ConvertUltimator.Tests;

/// <summary>Windows drawings, made here record by record and looked at dot by dot.</summary>
public class MetafileTests
{
    private const uint Red = 0x0000FF;
    private const uint Blue = 0xFF0000;

    [Fact]
    public void A_wmf_draws_shapes_where_its_window_says()
    {
        using var seen = Show(Wmf(
            Order(0x020B, 0, 0), Order(0x020C, 1000, 2000), // 2000 wide, 1000 high
            Brush(Red), Order(0x012D, 0), Pen(5, 0, 0), Order(0x012D, 1),
            Order(0x041B, 500, 1000, 0, 0), // the top left quarter
            Brush(Blue), Order(0x012D, 2),
            Order(0x0418, 1000, 2000, 500, 1000))); // an ellipse in the bottom right one

        Assert.Equal(SKColors.Red, seen.GetPixel(50, 25));
        Assert.Equal(SKColors.White, seen.GetPixel(150, 25));
        Assert.Equal(SKColors.Blue, seen.GetPixel(150, 75));
        Assert.Equal(SKColors.White, seen.GetPixel(103, 53));
    }

    [Fact]
    public void Saved_settings_come_back_and_clips_end_with_them()
    {
        using var seen = Show(Wmf(
            Order(0x020C, 100, 200), Brush(Red), Order(0x012D, 0), Pen(5, 0, 0), Order(0x012D, 1), Brush(Blue),
            Order(0x001E), Order(0x012D, 2), Order(0x0416, 100, 50, 0, 0), Order(0x041B, 100, 200, 0, 0), Order(0x0127, -1),
            Order(0x041B, 100, 200, 0, 100)));

        Assert.Equal(SKColors.Blue, seen.GetPixel(25, 50));
        Assert.Equal(SKColors.White, seen.GetPixel(75, 50));
        Assert.Equal(SKColors.Red, seen.GetPixel(150, 50));
    }

    [Theory]
    [InlineData(204, 1251, "Привет")]
    [InlineData(161, 1253, "Αθήνα")]
    [InlineData(128, 932, "日本語")]
    [InlineData(0, 1252, "Café")]
    public void Text_of_old_code_pages_can_be_found_in_the_pdf(int charset, int page, string text)
    {
        var bytes = CodePagesEncodingProvider.Instance.GetEncoding(page)!.GetBytes(text);
        var write = Bytes(w =>
        {
            w.Write((short)bytes.Length);
            w.Write(bytes);
            w.Write(new byte[bytes.Length & 1]);
            w.Write((short)100);
            w.Write((short)100);
        });
        var font = Bytes(w =>
        {
            foreach (var number in new short[] { -200, 0, 0, 0, 400 })
            {
                w.Write(number);
            }

            w.Write([0, 0, 0, (byte)charset, 0, 0, 0, 0]);
            w.Write("Arial\0"u8);
        });

        // Some fonts have one letter for two characters that look the same.
        Assert.Contains(text.Normalize(NormalizationForm.FormKD), Read(Wmf(Order(0x020C, 1000, 2000), Record(0x02FB, font), Order(0x012D, 0), Record(0x0521, write))).Normalize(NormalizationForm.FormKD));
    }

    [Theory]
    [InlineData("Symbol", 'a', 'α')]
    [InlineData("Symbol", 0xF0A3, '≤')]
    [InlineData("Wingdings", 0xFC, '✓')]
    [InlineData("Wingdings", 0xF06C, '●')]
    [InlineData("Arial", 'a', 'a')]
    public void Letters_of_symbol_fonts_are_known_by_what_they_show(string font, int code, int sign) => Assert.Equal(sign, SymbolFonts.Sign(font, code));

    [Fact]
    public void A_mask_and_a_picture_become_a_picture_one_can_see_through()
    {
        // The mask is black where the picture goes: here on the left half.
        using var seen = Show(Wmf(Order(0x020C, 100, 200), Brush(0x00FF00), Order(0x012D, 0), Order(0x041B, 100, 200, 0, 0), Stretch(0x008800C6, 0x000000, 0xFFFFFF), Stretch(0x00EE0086, 0x0000FF, 0x000000)));

        Assert.Equal(SKColors.Red, seen.GetPixel(40, 50));
        Assert.Equal(new SKColor(0, 255, 0), seen.GetPixel(160, 50));
    }

    [Fact]
    public void An_emf_draws_with_its_own_units_and_paths()
    {
        using var seen = Show(Emf(
            Emr(39, 1, 0, (int)Red, 0), Emr(37, 1), Emr(37, unchecked((int)0x80000008)),
            Emr(17, 8), Emr(9, 20, 10), Emr(11, 200, 100), // ten dots a unit
            Emr(59), Emr(27, 0, 0), Emr(54, 10, 0), Emr(54, 10, 10), Emr(54, 0, 10), Emr(61), Emr(60), Emr(62, 0, 0, 0, 0)));

        Assert.Equal(SKColors.Red, seen.GetPixel(95, 95));
        Assert.Equal(SKColors.White, seen.GetPixel(105, 50));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Orders_of_gdi_plus_are_used_when_there_are_no_others(bool alone)
    {
        // A red area in the new orders and a blue one in the old ones.
        var plus = Bytes(w =>
        {
            w.Write(EmfPlusPlayer.Mark);
            Plus(w, 0x4001, alone ? 0 : 1, BitConverter.GetBytes(0xDBC01002), BitConverter.GetBytes(0), BitConverter.GetBytes(96), BitConverter.GetBytes(96));
            Plus(w, 0x400A, 0xC000, BitConverter.GetBytes(0xFFFF0000), BitConverter.GetBytes(1), BitConverter.GetBytes((short)0), BitConverter.GetBytes((short)0), BitConverter.GetBytes((short)200), BitConverter.GetBytes((short)100));
        });
        using var seen = Show(Emf(
            Record32(70, Bytes(w =>
            {
                w.Write(plus.Length);
                w.Write(plus);
            })),
            Emr(39, 1, 0, (int)Blue, 0), Emr(37, 1), Emr(43, 0, 0, 200, 100)));

        Assert.Equal(alone ? SKColors.Red : SKColors.Blue, seen.GetPixel(100, 50));
    }

    [Fact]
    public void The_size_and_the_packed_forms_are_understood()
    {
        var plain = Wmf(Order(0x020C, 100, 200));
        var placed = Bytes(w =>
        {
            w.Write(0x9AC6CDD7);
            foreach (var number in new short[] { 0, 0, 0, 1440, 720, 1440, 0, 0, 0 })
            {
                w.Write(number);
            }

            w.Write(plain);
        });
        var loaded = Metafile.Load(placed)!;
        Assert.Equal(72, loaded.Width);
        Assert.Equal(36, loaded.Height);

        using var gzip = new MemoryStream();
        using (var pack = new GZipStream(gzip, CompressionLevel.Fastest, true))
        {
            pack.Write(placed);
        }

        Assert.Equal(72, Metafile.Load(gzip.ToArray())!.Width);

        using var zlib = new MemoryStream();
        using (var pack = new ZLibStream(zlib, CompressionLevel.Fastest, true))
        {
            pack.Write(placed);
        }

        Assert.Equal(placed, Metafile.Unpack(zlib.ToArray()));
        Assert.Equal(1000, Metafile.Unpack(Packed(new byte[10_000_000]), 1000)!.Length);
    }

    [Fact]
    public void Damaged_drawings_never_throw()
    {
        var good = new[]
        {
            Wmf(Order(0x020C, 100, 200), Brush(Red), Order(0x012D, 0), Order(0x0538, 2, 3, 3, 0, 0, 10, 10, 20, 0, 5, 5, 9, 9, 7, 1), Stretch(0x00CC0020, 1, 2)),
            Emf(Emr(39, 1, 0, 255, 0), Emr(37, 1), Emr(3, 0, 0, 1, 1, 3, 0, 0, 100, 0, 50, 90), Emr(75, 48, 5, 32, 1, 1, 16, 0, 0, 9, 9, 0, 0, 99, 99), Emr(43, 0, 0, 200, 100)),
        };
        var random = new Random(1);
        foreach (var file in good)
        {
            for (var i = 0; i < 400; i++)
            {
                var bad = (byte[])file.Clone();
                for (var n = random.Next(1, 8); n > 0; n--)
                {
                    bad[random.Next(bad.Length)] = (byte)(random.Next(2) == 0 ? 255 : random.Next(256));
                }

                if (Metafile.Load(i % 4 == 0 ? bad[..random.Next(bad.Length)] : bad) is { } drawing)
                {
                    using var seen = Paint(drawing);
                }
            }
        }

        Assert.Null(Metafile.Load([]));
        Assert.Null(Metafile.Load(new byte[200]));
    }

    [Fact]
    public void A_drawing_that_never_ends_is_cut_short()
    {
        // The same large polygon again and again: a few megabytes that would take minutes.
        var points = new short[4001];
        points[0] = 2000;
        var orders = Enumerable.Repeat(Order(0x0324, points), 3000).Prepend(Order(0x020C, 100, 200)).ToArray();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var page = new DrawnPage(200, 100);
        Metafile.Load(Wmf(orders))!.Draw(page, new SKRect(0, 0, 200, 100));

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10));
    }

    private static SKBitmap Show(byte[] file) => Paint(Metafile.Load(file) ?? throw new InvalidOperationException("Not read."));

    private static SKBitmap Paint(Drawing drawing)
    {
        var page = new DrawnPage(200, 100);
        drawing.Draw(page, new SKRect(0, 0, 200, 100));
        var seen = new SKBitmap(200, 100);
        using var canvas = new SKCanvas(seen);
        canvas.Clear(SKColors.White);
        page.Draw(canvas, new Dictionary<SKTypeface, SKTypeface>());
        return seen;
    }

    private static string Read(byte[] file)
    {
        var page = new DrawnPage(200, 100);
        Metafile.Load(file)!.Draw(page, new SKRect(0, 0, 200, 100));
        var output = Path.Combine(Path.GetTempPath(), $"cu-metafile-{Guid.NewGuid():N}.pdf");
        try
        {
            PdfPress.Write([page], output, null, null, null, TestContext.Current.CancellationToken);
            using var pdf = PdfDocument.Open(File.ReadAllBytes(output));
            return string.Concat(pdf.GetPage(1).Letters.Select(l => l.Value));
        }
        finally
        {
            File.Delete(output);
        }
    }

    private static byte[] Bytes(Action<BinaryWriter> write)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        write(writer);
        return stream.ToArray();
    }

    private static byte[] Packed(byte[] bytes)
    {
        using var stream = new MemoryStream();
        using (var pack = new ZLibStream(stream, CompressionLevel.Fastest, true))
        {
            pack.Write(bytes);
        }

        return stream.ToArray();
    }

    private static byte[] Record(int kind, byte[] body) => Bytes(w =>
    {
        w.Write((6 + body.Length + 1) / 2);
        w.Write((short)kind);
        w.Write(body);
        w.Write(new byte[body.Length & 1]);
    });

    private static byte[] Order(int kind, params short[] numbers) => Record(kind, Bytes(w =>
    {
        foreach (var number in numbers)
        {
            w.Write(number);
        }
    }));

    private static byte[] Brush(uint color) => Order(0x02FC, 0, (short)color, (short)(color >> 16), 0);

    private static byte[] Pen(short style, short width, uint color) => Order(0x02FA, style, width, 0, (short)color, (short)(color >> 16));

    /// <summary>A picture of two dots over the whole area.</summary>
    private static byte[] Stretch(uint operation, uint left, uint right) => Record(0x0B41, Bytes(w =>
    {
        w.Write(operation);
        foreach (var number in new short[] { 1, 2, 0, 0, 100, 200, 0, 0 })
        {
            w.Write(number);
        }

        w.Write(40);
        w.Write(2);
        w.Write(1);
        w.Write((short)1);
        w.Write((short)32);
        w.Write(new byte[24]);
        w.Write(Turn(left));
        w.Write(Turn(right));

        static uint Turn(uint c) => ((c & 255) << 16) | (c & 0xFF00) | (c >> 16);
    }));

    private static byte[] Wmf(params byte[][] records) => Bytes(w =>
    {
        foreach (var number in new short[] { 1, 9, 0x300, 0, 0, 10, 0, 0, 0 })
        {
            w.Write(number);
        }

        foreach (var record in records)
        {
            w.Write(record);
        }

        w.Write(3);
        w.Write((short)0);
    });

    private static byte[] Record32(int kind, byte[] body) => Bytes(w =>
    {
        var padded = (body.Length + 3) & ~3;
        w.Write(kind);
        w.Write(8 + padded);
        w.Write(body);
        w.Write(new byte[padded - body.Length]);
    });

    private static byte[] Emr(int kind, params int[] numbers) => Record32(kind, [.. numbers.SelectMany(BitConverter.GetBytes)]);

    /// <summary>For a device with ten dots a millimetre; 200 by 100 of them are shown.</summary>
    private static byte[] Emf(params byte[][] records) =>
    [
        .. Emr(1, 0, 0, 199, 99, 0, 0, 2000, 1000, 0x464D4520, 0x10000, 0, 0, 0, 0, 0, 0, 1000, 1000, 100, 100),
        .. records.SelectMany(r => r),
        .. Emr(14, 0, 16, 20),
    ];

    private static void Plus(BinaryWriter w, int kind, int flags, params byte[][] parts)
    {
        var length = parts.Sum(p => p.Length);
        w.Write((short)kind);
        w.Write((short)flags);
        w.Write(12 + length);
        w.Write(length);
        foreach (var part in parts)
        {
            w.Write(part);
        }
    }
}
