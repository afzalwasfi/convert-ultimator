using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Layout;

/// <summary>Plays the 16-bit drawings of Windows 3, as Microsoft describes them in MS-WMF.</summary>
internal static class WmfPlayer
{
    /// <param name="Box">The area it was made for, in its own units.</param>
    /// <param name="Inch">How many of its units are an inch; 0 when the file doesn't say.</param>
    public sealed record Head(int Start, SKRect Box, float Inch);

    public static Head? Read(byte[] bytes)
    {
        try
        {
            var view = new ByteView(bytes);
            var start = 0;
            var box = SKRect.Empty;
            float inch = 0;
            if (bytes.Length > 40 && view.U32(0) == 0x9AC6CDD7)
            {
                box = new SKRect(view.I16(6), view.I16(8), view.I16(10), view.I16(12)).Standardized;
                inch = view.U16(14);
                start = 22;
            }

            // Type 1 or 2, a header of nine words, version 1 or 3.
            return bytes.Length < start + 18 || view.U16(start) is not (1 or 2) || view.U16(start + 2) != 9 || view.U16(start + 4) is not (0x100 or 0x300)
                ? null
                : new Head(start, box.Width > 0 && box.Height > 0 ? box : Window(bytes, start) ?? Measure(bytes, start), inch);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    /// <param name="area">Where the box of the drawing goes.</param>
    public static void Play(byte[] bytes, Head head, Ink ink, SKRect area, SKPath? edge) => Play(bytes, head.Start, head.Box, ink, area, edge);

    private static void Play(byte[] bytes, int start, SKRect box, Ink ink, SKRect area, SKPath? edge)
    {
        var gdi = new Gdi(ink, SKMatrix.CreateTranslation(area.Left, area.Top), edge);
        gdi.Now.Mode = 8;
        gdi.Now.Window = box.Location;
        gdi.Now.WindowSize = new SKPoint(box.Width, box.Height);
        gdi.Now.ViewSize = new SKPoint(area.Width, area.Height);
        var things = new List<object?>();
        foreach (var (at, length, kind) in Records(bytes, start))
        {
            try
            {
                Do(gdi, things, kind, new ByteView(bytes).Part(at, length));
            }
            catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or OverflowException)
            {
                // One damaged order doesn't spoil the others.
            }
            catch (TooMuchInkException)
            {
                return;
            }

            try
            {
                ink.Spend(5);
            }
            catch (TooMuchInkException)
            {
                return;
            }
        }
    }

    private static IEnumerable<(int At, int Length, int Kind)> Records(byte[] bytes, int start)
    {
        for (var at = start + 18; at + 6 <= bytes.Length;)
        {
            var words = BitConverter.ToUInt32(bytes, at);
            var kind = BitConverter.ToUInt16(bytes, at + 4);
            if (kind == 0 || words < 3)
            {
                yield break;
            }

            var end = Math.Min(bytes.Length, at + (words * 2L));
            yield return (at + 6, (int)(end - at - 6), kind);
            at = (int)end;
        }
    }

    private static SKRect? Window(byte[] bytes, int start)
    {
        SKPoint? size = null;
        var from = default(SKPoint);
        foreach (var (at, length, kind) in Records(bytes, start))
        {
            if (kind == 0x020C && length >= 4 && size is null)
            {
                size = new SKPoint(BitConverter.ToInt16(bytes, at + 2), BitConverter.ToInt16(bytes, at));
            }
            else if (kind == 0x020B && length >= 4 && size is null)
            {
                from = new SKPoint(BitConverter.ToInt16(bytes, at + 2), BitConverter.ToInt16(bytes, at));
            }
        }

        return size is { X: not 0, Y: not 0 } s ? new SKRect(from.X, from.Y, from.X + s.X, from.Y + s.Y) : null;
    }

    /// <summary>A file that doesn't say how large it is, is as large as what it draws.</summary>
    private static SKRect Measure(byte[] bytes, int start)
    {
        const float Side = 4096;
        var page = new DrawnPage(Side, Side);
        var ink = new Ink(page) { Bounds = SKRect.Empty };
        Play(bytes, start, new SKRect(0, 0, Side, Side), ink, new SKRect(0, 0, Side, Side), null);
        return ink.Bounds is { Width: > 0, Height: > 0 } bounds ? bounds : new SKRect(0, 0, 1, 1);
    }

    /// <summary>Numbers come in reverse: the last one of the function first.</summary>
    private static SKPoint Point(ByteView v, int at) => new(v.I16(at + 2), v.I16(at));

    private static SKRect Box(ByteView v, int at) => new(v.I16(at + 6), v.I16(at + 4), v.I16(at + 2), v.I16(at));

    private static SKPoint[] Points(ByteView v, int at, int count)
    {
        var points = new SKPoint[Math.Min(count, Math.Max(0, (v.Length - at) / 4))];
        for (var i = 0; i < points.Length; i++)
        {
            points[i] = new SKPoint(v.I16(at + (i * 4)), v.I16(at + 2 + (i * 4)));
        }

        return points;
    }

    private static void Do(Gdi gdi, List<object?> things, int kind, ByteView v)
    {
        var now = gdi.Now;
        switch (kind)
        {
            case 0x001E:
                gdi.Save();
                break;
            case 0x0127:
                gdi.Restore(v.I16(0));
                break;
            case 0x0102:
                now.Opaque = v.U16(0) == 2;
                break;
            case 0x0104:
                now.Mix = v.U16(0);
                break;
            case 0x0106:
                now.Winding = v.U16(0) == 2;
                break;
            case 0x0108:
                now.LetterGap = v.I16(0);
                break;
            case 0x020A:
                now.SpaceGap = v.I16(0) == 0 ? 0 : (float)v.I16(2) / v.I16(0);
                break;
            case 0x012E:
                now.Align = v.U16(0);
                break;
            case 0x0201:
                now.Back = gdi.Color(v.U32(0));
                break;
            case 0x0209:
                now.TextColor = gdi.Color(v.U32(0));
                break;
            case 0x020B:
                now.Window = Point(v, 0);
                break;
            case 0x020C:
                now.WindowSize = Point(v, 0);
                break;
            case 0x020F:
                now.Window += new SKSize(v.I16(2), v.I16(0));
                break;
            case 0x0410:
                now.WindowSize = new SKPoint(now.WindowSize.X * v.I16(6) / Not0(v.I16(4)), now.WindowSize.Y * v.I16(2) / Not0(v.I16(0)));
                break;
            case 0x0412:
                now.ViewSize = new SKPoint(now.ViewSize.X * v.I16(6) / Not0(v.I16(4)), now.ViewSize.Y * v.I16(2) / Not0(v.I16(0)));
                break;
            case 0x0214:
                gdi.MoveTo(Point(v, 0));
                break;
            case 0x0213:
                gdi.Line([now.At, Point(v, 0)]);
                now.At = Point(v, 0);
                break;
            case 0x041B:
                gdi.Rectangle(Box(v, 0));
                break;
            case 0x061C:
                gdi.RoundRectangle(Box(v, 4), v.I16(2), v.I16(0));
                break;
            case 0x0418:
                gdi.Ellipse(Box(v, 0));
                break;
            case 0x0817 or 0x081A or 0x0830:
                gdi.Arc(Box(v, 8), Point(v, 4), Point(v, 0), kind == 0x0817 ? 0 : kind == 0x081A ? 1 : 2);
                break;
            case 0x0324:
                gdi.Polygon(Points(v, 2, v.U16(0)));
                break;
            case 0x0325:
                gdi.Line(Points(v, 2, v.U16(0)));
                break;
            case 0x0538:
                var counts = new int[v.U16(0)];
                for (var i = 0; i < counts.Length; i++)
                {
                    counts[i] = v.U16(2 + (i * 2));
                }

                gdi.Polygons(Points(v, 2 + (counts.Length * 2), counts.Sum()), counts, true);
                break;
            case 0x041F:
                gdi.Dot(Point(v, 4), gdi.Color(v.U32(0)));
                break;
            case 0x0416 or 0x0415:
                gdi.ClipRectangle(Box(v, 0), kind == 0x0415);
                break;
            case 0x0220:
                gdi.MoveClip(v.I16(2), v.I16(0));
                break;
            case 0x012C:
                // Selecting no region takes the clip away.
                if (Thing(things, v.U16(0)) is SKRect[] area)
                {
                    gdi.Clip(gdi.Region(area, false), 5);
                }
                else
                {
                    gdi.NoClip();
                }

                break;
            case 0x0228 or 0x012B:
                if (Thing(things, v.U16(0)) is SKRect[] region)
                {
                    gdi.Inside(gdi.Region(region, false), kind == 0x0228 ? Thing(things, v.U16(2)) as GdiBrush : null);
                }

                break;
            case 0x012D:
                Select(gdi, Thing(things, v.U16(0)));
                break;
            case 0x01F0:
                if (v.U16(0) < things.Count)
                {
                    things[v.U16(0)] = null;
                }

                break;
            case 0x0234:
                if (Thing(things, v.U16(0)) is uint[] palette)
                {
                    now.Palette = palette;
                }

                break;
            case 0x02FA:
                var style = v.U16(0);
                Keep(things, new GdiPen(style & 15, Math.Abs((int)v.I16(2)), gdi.Color(v.U32(6)), Thin: v.I16(2) == 0));
                break;
            case 0x02FC:
                Keep(things, v.U16(0) switch
                {
                    0 => new GdiBrush(0, gdi.Color(v.U32(2))),
                    2 => new GdiBrush(2, gdi.Color(v.U32(2)), v.U16(6)),
                    1 => GdiBrush.None,
                    _ => new GdiBrush(0, gdi.Color(v.U32(2))),
                });
                break;
            case 0x02FB:
                Keep(things, Font(v));
                break;
            case 0x00F7:
                Keep(things, Palette(v));
                break;
            case 0x06FF:
                Keep(things, Region(v));
                break;
            case 0x0142:
                Keep(things, Pattern(v, now));
                break;
            case 0x01F9:
                Keep(things, new GdiBrush(3, SKColors.Black, 0, Old(v, v.From(32), now)));
                break;
            case 0x0521:
                var length = v.U16(0);
                var after = 2 + ((length + 1) & ~1);
                gdi.Text(Point(v, after), Gdi.Decode(v.Bytes.Slice(2, length), now.Font), default, 0, null);
                break;
            case 0x0A32:
                Write(gdi, v);
                break;
            case 0x061D:
                gdi.Blit(null, Point(v, 8), Point(v, 4), default, v.U32(0));
                break;
            case 0x0F43:
                var whole = Raster.FromDib(v.Bytes[22..], default, v.U16(4) == 1 ? now.Palette : null);
                gdi.Blit(whole, Point(v, 18), Point(v, 14), Up(whole, new SKPoint(v.I16(12), v.I16(10)), Point(v, 6)), v.U32(0));
                break;
            case 0x0D33:
                var strip = Raster.FromDib(v.Bytes[18..], default, v.U16(0) == 1 ? now.Palette : null);
                gdi.Blit(strip, Point(v, 14), Point(v, 10), Up(strip, new SKPoint(v.I16(8), v.I16(6)), Point(v, 10)), 0x00CC0020);
                break;
            case 0x0940 when v.Length > 24:
                gdi.Blit(Raster.FromDib(v.Bytes[16..], default, null, null, now.Palette), Point(v, 12), Point(v, 8), SKRect.Create(v.I16(6), v.I16(4), v.I16(10), v.I16(8)), v.U32(0));
                break;
            case 0x0940:
                gdi.Blit(null, Point(v, 14), Point(v, 10), default, v.U32(0));
                break;
            case 0x0B41 when v.Length > 28:
                gdi.Blit(Raster.FromDib(v.Bytes[20..], default, null, null, now.Palette), Point(v, 16), Point(v, 12), SKRect.Create(v.I16(10), v.I16(8), v.I16(6), v.I16(4)), v.U32(0));
                break;
            case 0x0B41:
                gdi.Blit(null, Point(v, 18), Point(v, 14), default, v.U32(0));
                break;
            case 0x0922 when v.Length > 24:
                gdi.Blit(Old(v.From(16), v.From(26), now), Point(v, 12), Point(v, 8), SKRect.Create(v.I16(6), v.I16(4), v.I16(10), v.I16(8)), v.U32(0));
                break;
            case 0x0B23 when v.Length > 28:
                gdi.Blit(Old(v.From(20), v.From(30), now), Point(v, 16), Point(v, 12), SKRect.Create(v.I16(10), v.I16(8), v.I16(6), v.I16(4)), v.U32(0));
                break;
        }
    }

    private static readonly object Empty = new();

    private static float Not0(float value) => value == 0 ? 1 : value;

    /// <summary>Where a strip starts is counted from the bottom of the picture here.</summary>
    private static SKRect Up(Raster picture, SKPoint at, SKPoint size) => SKRect.Create(at.X, picture.Height - at.Y - size.Y, size.X, size.Y);

    private static object? Thing(List<object?> things, int index) => index < things.Count ? things[index] : null;

    /// <summary>A new object gets the first free number. One that can't be read keeps its number too, or all after it would be wrong.</summary>
    private static void Keep(List<object?> things, object? thing)
    {
        thing ??= Empty;
        var free = things.IndexOf(null);
        if (free >= 0)
        {
            things[free] = thing;
        }
        else if (things.Count < 65_536)
        {
            things.Add(thing);
        }
    }

    private static void Select(Gdi gdi, object? thing)
    {
        switch (thing)
        {
            case GdiPen pen:
                gdi.Now.Pen = pen;
                break;
            case GdiBrush brush:
                gdi.Now.Brush = brush;
                break;
            case GdiFont font:
                gdi.Now.Font = font;
                break;
            case SKRect[] region:
                gdi.Clip(gdi.Region(region, false), 5);
                break;
        }
    }

    private static GdiBrush? Pattern(ByteView v, Gdi.State now)
    {
        try
        {
            var plain = v.U16(0) == 3 && v.U16(4 + 14) == 1;
            return new GdiBrush(3, SKColors.Black, 0, Raster.FromDib(v.Bytes[4..], default, v.U16(2) == 1 ? now.Palette : null, plain ? ((uint)now.TextColor, (uint)now.Back) : null));
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static GdiFont Font(ByteView v)
    {
        var name = v.Bytes[18..];
        var end = name.IndexOf((byte)0);
        name = end >= 0 ? name[..end] : name[..Math.Min(32, name.Length)];
        int charset = v.U8(13);
        return new GdiFont(CodePages.For(charset).GetString(name), v.I16(0), v.I16(2), v.I16(4), v.I16(8) >= 600, v.U8(10) != 0, v.U8(11) != 0, v.U8(12) != 0, charset);
    }

    private static uint[] Palette(ByteView v)
    {
        var palette = new uint[Math.Min(v.U16(2), (v.Length - 4) / 4)];
        for (var i = 0; i < palette.Length; i++)
        {
            palette[i] = 0xFF000000 | ((uint)v.U8(4 + (i * 4)) << 16) | ((uint)v.U8(5 + (i * 4)) << 8) | v.U8(6 + (i * 4));
        }

        return palette;
    }

    /// <summary>A region is stored as bands of rows, each with the stretches that belong to it.</summary>
    private static SKRect[] Region(ByteView v)
    {
        var parts = new List<SKRect>();
        int bands = v.I16(10), at = 22;
        for (var i = 0; i < bands && at + 8 <= v.Length; i++)
        {
            int count = v.U16(at), top = v.I16(at + 2), bottom = v.I16(at + 4);
            for (var x = 0; x + 1 < count; x += 2)
            {
                parts.Add(new SKRect(v.I16(at + 6 + (x * 2)), top, v.I16(at + 8 + (x * 2)), bottom));
            }

            at += 8 + (count * 2);
        }

        return [.. parts];
    }

    /// <summary>A bitmap as it lay in the memory of an old screen. Only those with two colours mean the same everywhere.</summary>
    private static Raster Old(ByteView head, ByteView bits, Gdi.State now)
    {
        int width = head.I16(2), height = head.I16(4), stride = head.U16(6), depth = head.U8(9);
        var dots = new uint[Raster.Size(width, height)];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var from = y * stride;
                dots[(y * width) + x] = depth switch
                {
                    1 => (uint)(((bits.U8(from + (x / 8)) >> (7 - (x % 8))) & 1) == 0 ? now.TextColor : now.Back),
                    24 => 0xFF000000 | ((uint)bits.U8(from + (x * 3) + 2) << 16) | ((uint)bits.U8(from + (x * 3) + 1) << 8) | bits.U8(from + (x * 3)),
                    32 => 0xFF000000 | bits.U32(from + (x * 4)),
                    _ => throw new ArgumentOutOfRangeException(nameof(head)),
                };
            }
        }

        return new Raster(width, height, dots);
    }

    private static void Write(Gdi gdi, ByteView v)
    {
        int length = v.U16(4), options = v.U16(6), at = 8;
        var area = SKRect.Empty;
        if ((options & 6) != 0)
        {
            area = new SKRect(v.I16(8), v.I16(10), v.I16(12), v.I16(14));
            at += 8;
        }

        var bytes = v.Bytes.Slice(at, length);
        at += (length + 1) & ~1;
        var text = Gdi.Decode(bytes, gdi.Now.Font);
        float[]? steps = null;
        if (v.Length - at >= length * 2 && length > 0)
        {
            // There is a width for each byte; a letter of two bytes has the sum.
            steps = new float[text.Length];
            var pages = gdi.Now.Font.Charset == 2 ? null : CodePages.For(gdi.Now.Font.Charset, gdi.Now.Font.Name);
            var from = 0;
            for (var i = 0; i < text.Length; i++)
            {
                var size = text.Length == length || pages is null ? 1 : Math.Max(1, pages.GetByteCount(text.AsSpan(i, 1)));
                for (var b = 0; b < size && from < length; b++, from++)
                {
                    steps[i] += v.I16(at + (from * 2));
                }
            }
        }

        gdi.Text(Point(v, 0), text, area, options, steps);
    }
}
