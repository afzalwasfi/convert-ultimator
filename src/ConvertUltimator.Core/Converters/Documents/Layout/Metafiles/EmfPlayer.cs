using System.Text;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Layout;

/// <summary>Plays the 32-bit drawings of Windows, as Microsoft describes them in MS-EMF. Orders of the newer GDI+ inside them go to <see cref="EmfPlusPlayer"/>.</summary>
internal sealed class EmfPlayer
{
    private const int StockObject = unchecked((int)0x80000000);

    private readonly Gdi _gdi;
    private readonly Ink _ink;
    private readonly Dictionary<int, object> _things = [];
    private readonly EmfPlusPlayer? _plus;

    /// <param name="Frame">What is shown of it, in dots of the device it was made on.</param>
    /// <param name="Fine">Dots of that device for a millimetre.</param>
    /// <param name="Plus">All of it is there as GDI+ orders only.</param>
    public sealed record Head(int Start, SKRect Frame, SKPoint Fine, bool Plus);

    private EmfPlayer(Head head, Ink ink, SKRect area, SKPath? edge)
    {
        var paper = SKMatrix.CreateTranslation(area.Left, area.Top)
            .PreConcat(SKMatrix.CreateScale(area.Width / head.Frame.Width, area.Height / head.Frame.Height))
            .PreConcat(SKMatrix.CreateTranslation(-head.Frame.Left, -head.Frame.Top));
        _ink = ink;
        _gdi = new Gdi(ink, paper, edge) { Fine = head.Fine };
        _plus = head.Plus ? new EmfPlusPlayer(ink, paper, edge) : null;
    }

    public static Head? Read(byte[] bytes)
    {
        try
        {
            var v = new ByteView(bytes);
            if (bytes.Length < 88 || v.U32(0) != 1 || v.U32(40) != 0x464D4520 || v.I32(4) < 88)
            {
                return null;
            }

            float wide = v.I32(72), high = v.I32(76), across = v.I32(80), down = v.I32(84);
            if (v.I32(4) >= 108 && Math.Abs((v.I32(100) / 1000f) - across) < 2 && Math.Abs((v.I32(104) / 1000f) - down) < 2)
            {
                // The same, only finer. In older files something else is stored there.
                (across, down) = (v.I32(100) / 1000f, v.I32(104) / 1000f);
            }

            var fine = wide > 0 && high > 0 && across > 0 && down > 0 ? new SKPoint(wide / across, high / down) : new SKPoint(96 / 25.4f, 96 / 25.4f);
            var frame = new SKRect(v.I32(24) / 100f * fine.X, v.I32(28) / 100f * fine.Y, v.I32(32) / 100f * fine.X, v.I32(36) / 100f * fine.Y);
            if (!(frame.Width > 0 && frame.Height > 0))
            {
                frame = new SKRect(v.I32(8), v.I32(12), v.I32(16) + 1f, v.I32(20) + 1f);
            }

            if (!(frame.Width > 0 && frame.Height > 0))
            {
                frame = new SKRect(0, 0, 1, 1);
            }

            return new Head(v.I32(4), frame, fine, IsPlus(bytes, v.I32(4)));
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    public static void Play(byte[] bytes, Head head, Ink ink, SKRect area, SKPath? edge)
    {
        var player = new EmfPlayer(head, ink, area, edge);
        foreach (var (at, length, kind) in Records(bytes, head.Start))
        {
            try
            {
                ink.Spend(5);
                player.Do(kind, new ByteView(bytes).Part(at, length));
            }
            catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or OverflowException)
            {
                // One damaged order doesn't spoil the others.
            }
            catch (TooMuchInkException)
            {
                return;
            }
        }
    }

    /// <summary>Records with their eight bytes of type and size, so the offsets in them fit.</summary>
    private static IEnumerable<(int At, int Length, int Kind)> Records(byte[] bytes, int start)
    {
        for (var at = start; at >= 0 && at + 8 <= bytes.Length;)
        {
            var kind = BitConverter.ToInt32(bytes, at);
            var size = BitConverter.ToUInt32(bytes, at + 4);
            if (kind == 14 || size < 8)
            {
                yield break;
            }

            var length = (int)Math.Min(size, bytes.Length - at);
            yield return (at, length, kind);
            at += length;
        }
    }

    /// <summary>Files with both kinds of orders say so in the header of the newer ones, and then the older ones are complete.</summary>
    private static bool IsPlus(byte[] bytes, int start)
    {
        foreach (var (at, length, kind) in Records(bytes, start))
        {
            if (kind == 70 && length >= 28 && BitConverter.ToUInt32(bytes, at + 12) == EmfPlusPlayer.Mark && BitConverter.ToUInt16(bytes, at + 16) == 0x4001)
            {
                return (BitConverter.ToUInt16(bytes, at + 18) & 1) == 0;
            }
        }

        return false;
    }

    private static SKPoint Point(ByteView v, int at) => new(v.I32(at), v.I32(at + 4));

    private static SKRect Box(ByteView v, int at) => new(v.I32(at), v.I32(at + 4), v.I32(at + 8), v.I32(at + 12));

    private static SKMatrix Matrix(ByteView v, int at) => new(v.F32(at), v.F32(at + 8), v.F32(at + 16), v.F32(at + 4), v.F32(at + 12), v.F32(at + 20), 0, 0, 1);

    private static SKPoint[] Points(ByteView v, int at, int count, bool small)
    {
        var size = small ? 4 : 8;
        if (count < 0 || at + ((long)count * size) > v.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }

        var points = new SKPoint[count];
        for (var i = 0; i < count; i++)
        {
            points[i] = small ? new SKPoint(v.I16(at + (i * 4)), v.I16(at + 2 + (i * 4))) : Point(v, at + (i * 8));
        }

        return points;
    }

    private void Do(int kind, ByteView v)
    {
        if (kind == 70)
        {
            if (_plus is not null && v.Length >= 16 && v.U32(12) == EmfPlusPlayer.Mark)
            {
                _plus.Play(v.Part(16, Math.Clamp(v.I32(8) - 4, 0, v.Length - 16)));
                if (_plus.Older)
                {
                    _ink.Clip = _gdi.Now.Clip;
                }
            }

            return;
        }

        // With GDI+ orders the older ones only count where the newer ones ask for it.
        if (_plus is { Older: false })
        {
            return;
        }

        var now = _gdi.Now;
        switch (kind)
        {
            case 2 or 85:
                _gdi.Line(Points(v, 28, v.I32(24), kind == 85), true);
                break;
            case 3 or 86:
                _gdi.Polygon(Points(v, 28, v.I32(24), kind == 86));
                break;
            case 4 or 87:
                _gdi.Line(Points(v, 28, v.I32(24), kind == 87));
                break;
            case 5 or 88:
                _gdi.Line(Points(v, 28, v.I32(24), kind == 88), true, true);
                break;
            case 6 or 89:
                _gdi.Line(Points(v, 28, v.I32(24), kind == 89), false, true);
                break;
            case 7 or 8 or 90 or 91:
                var counts = new int[v.Count(24, 32, 4)];
                for (var i = 0; i < counts.Length; i++)
                {
                    counts[i] = v.I32(32 + (i * 4));
                }

                _gdi.Polygons(Points(v, 32 + (counts.Length * 4), v.I32(28), kind >= 90), counts, kind is 8 or 91);
                break;
            case 9:
                now.WindowSize = Point(v, 8);
                break;
            case 10:
                now.Window = Point(v, 8);
                break;
            case 11:
                now.ViewSize = Point(v, 8);
                break;
            case 12:
                now.View = Point(v, 8);
                break;
            case 15:
                _gdi.Dot(Point(v, 8), _gdi.Color(v.U32(16)));
                break;
            case 17:
                now.Mode = v.I32(8);
                break;
            case 18:
                now.Opaque = v.I32(8) == 2;
                break;
            case 19:
                now.Winding = v.I32(8) == 2;
                break;
            case 20:
                now.Mix = v.I32(8);
                break;
            case 22:
                now.Align = v.I32(8);
                break;
            case 24:
                now.TextColor = _gdi.Color(v.U32(8));
                break;
            case 25:
                now.Back = _gdi.Color(v.U32(8));
                break;
            case 26:
                _gdi.MoveClip(v.I32(8), v.I32(12));
                break;
            case 27:
                _gdi.MoveTo(Point(v, 8));
                break;
            case 29 or 30:
                _gdi.ClipRectangle(Box(v, 8), kind == 29);
                break;
            case 31:
                now.ViewSize = new SKPoint(now.ViewSize.X * v.I32(8) / Not0(v.I32(12)), now.ViewSize.Y * v.I32(16) / Not0(v.I32(20)));
                break;
            case 32:
                now.WindowSize = new SKPoint(now.WindowSize.X * v.I32(8) / Not0(v.I32(12)), now.WindowSize.Y * v.I32(16) / Not0(v.I32(20)));
                break;
            case 33:
                _gdi.Save();
                break;
            case 34:
                _gdi.Restore(v.I32(8));
                break;
            case 35:
                _gdi.World = Matrix(v, 8);
                break;
            case 36:
                _gdi.World = v.I32(32) switch
                {
                    1 => SKMatrix.Identity,
                    2 => _gdi.World.PreConcat(Matrix(v, 8)),
                    3 => _gdi.World.PostConcat(Matrix(v, 8)),
                    4 => Matrix(v, 8),
                    _ => _gdi.World,
                };
                break;
            case 37:
                Select(v.I32(8));
                break;
            case 38:
                var style = v.I32(12);
                _things[v.I32(8)] = new GdiPen(style & 15, Math.Abs(v.I32(16)), _gdi.Color(v.U32(24)), Thin: v.I32(16) == 0);
                break;
            case 39:
                _things[v.I32(8)] = v.I32(12) switch
                {
                    1 => GdiBrush.None,
                    2 => new GdiBrush(2, _gdi.Color(v.U32(16)), v.I32(20)),
                    _ => new GdiBrush(0, _gdi.Color(v.U32(16))),
                };
                break;
            case 40:
                _things.Remove(v.I32(8));
                break;
            case 41:
                _gdi.Bow(SKRect.Create(v.I32(8) - (float)v.I32(16), v.I32(12) - (float)v.I32(16), v.I32(16) * 2f, v.I32(16) * 2f), -v.F32(20), -v.F32(24), 3);
                break;
            case 42:
                _gdi.Ellipse(Box(v, 8));
                break;
            case 43:
                _gdi.Rectangle(Box(v, 8));
                break;
            case 44:
                _gdi.RoundRectangle(Box(v, 8), v.I32(24), v.I32(28));
                break;
            case 45 or 46 or 47 or 55:
                _gdi.Arc(Box(v, 8), Point(v, 24), Point(v, 32), kind switch { 45 => 0, 46 => 2, 47 => 1, _ => 3 });
                break;
            case 48:
                if (_things.GetValueOrDefault(v.I32(8)) is uint[] colors)
                {
                    now.Palette = colors;
                }

                break;
            case 49:
                var palette = new uint[v.U16(14)];
                for (var i = 0; i < palette.Length; i++)
                {
                    palette[i] = 0xFF000000 | ((uint)v.U8(16 + (i * 4)) << 16) | ((uint)v.U8(17 + (i * 4)) << 8) | v.U8(18 + (i * 4));
                }

                _things[v.I32(8)] = palette;
                break;
            case 54:
                _gdi.Line([Point(v, 8)], false, true);
                break;
            case 56 or 92:
                Mixed(v, kind == 92);
                break;
            case 57:
                now.Clockwise = v.I32(8) == 2;
                break;
            case 58:
                now.Miter = v.I32(8) is var limit and > 0 and < 10_000 ? limit : v.F32(8);
                break;
            case 59:
                _gdi.BeginPath();
                break;
            case 60:
                _gdi.EndPath();
                break;
            case 61:
                _gdi.CloseFigure();
                break;
            case 62 or 63 or 64:
                _gdi.UsePath(kind != 64, kind != 62);
                break;
            case 67:
                _gdi.ClipToPath(v.I32(8));
                break;
            case 68:
                _gdi.DropPath();
                break;
            case 71 or 74 or 72:
                var data = kind == 74 ? 28 : kind == 71 ? 32 : 40;
                var region = _gdi.Region(Region(v, data, v.I32(24)), false);
                if (kind == 72)
                {
                    var pen = now.Pen;
                    now.Pen = new GdiPen(0, Math.Max(1, v.I32(32)), (_things.GetValueOrDefault(v.I32(28)) as GdiBrush ?? now.Brush).Color);
                    _gdi.Outline(region);
                    now.Pen = pen;
                }
                else
                {
                    _gdi.Inside(region, kind == 71 ? _things.GetValueOrDefault(v.I32(28)) as GdiBrush : null);
                }

                break;
            case 75:
                if (v.I32(8) == 0)
                {
                    _gdi.NoClip();
                }
                else
                {
                    _gdi.Clip(_gdi.Region(Region(v, 16, v.I32(8)), true), v.I32(12));
                }

                break;
            case 76 or 77 or 78 or 114 or 116:
                Copy(kind, v);
                break;
            case 79:
                Slanted(v);
                break;
            case 80:
                var strip = Dib(v, 48, v.U32(64));
                var span = Point(v, 40);
                _gdi.Blit(strip, Point(v, 24), span, SKRect.Create(v.I32(32), strip.Height - v.I32(36) - span.Y, span.X, span.Y), 0x00CC0020);
                break;
            case 81:
                var whole = v.I32(52) == 0 ? null : Dib(v, 48, v.U32(64));
                var from = Point(v, 40);
                _gdi.Blit(whole, Point(v, 24), Point(v, 72), whole is null ? default : SKRect.Create(v.I32(32), whole.Height - v.I32(36) - from.Y, from.X, from.Y), v.U32(68));
                break;
            case 82:
                _things[v.I32(8)] = Font(v);
                break;
            case 83 or 84:
                Text(v, 36, kind == 84);
                break;
            case 96 or 97:
                for (var i = 0; i < v.Count(36, 40, 40); i++)
                {
                    Text(v, 40 + (i * 40), kind == 97);
                }

                break;
            case 108:
                Short(v);
                break;
            case 93 or 94:
                _things[v.I32(8)] = Pattern(v, kind == 93);
                break;
            case 95:
                _things[v.I32(8)] = Pen(v);
                break;
            case 118:
                Gradient(v);
                break;
            case 120:
                now.SpaceGap = v.I32(12) == 0 ? 0 : (float)v.I32(8) / v.I32(12);
                break;
        }
    }

    private static float Not0(float value) => value == 0 ? 1 : value;

    private void Select(int index)
    {
        var now = _gdi.Now;
        if ((index & StockObject) != 0)
        {
            switch (index & 0xFF)
            {
                case <= 4:
                    now.Brush = new GdiBrush(0, new SKColor(0xFF000000 | ((index & 7) switch { 0 => 0xFFFFFFu, 1 => 0xC0C0C0u, 2 => 0x808080u, 3 => 0x404040u, _ => 0u })));
                    break;
                case 5:
                    now.Brush = GdiBrush.None;
                    break;
                case 6 or 7:
                    now.Pen = new GdiPen(0, 0, (index & 1) == 0 ? SKColors.White : SKColors.Black, Thin: true);
                    break;
                case 8:
                    now.Pen = GdiPen.None;
                    break;
                case 10 or 11 or 16:
                    now.Font = GdiFont.System with { Name = "Courier New" };
                    break;
                case >= 12 and <= 17:
                    now.Font = GdiFont.System;
                    break;
            }

            return;
        }

        switch (_things.GetValueOrDefault(index))
        {
            case GdiPen pen:
                now.Pen = pen;
                break;
            case GdiBrush brush:
                now.Brush = brush;
                break;
            case GdiFont font:
                now.Font = font;
                break;
        }
    }

    private static GdiFont Font(ByteView v)
    {
        var name = Wide(v.Bytes.Slice(40, Math.Min(64, v.Length - 40)));
        return new GdiFont(name, v.I32(12), v.I32(16), v.I32(20), v.I32(28) >= 600, v.U8(32) != 0, v.U8(33) != 0, v.U8(34) != 0, v.U8(35));
    }

    private static string Wide(ReadOnlySpan<byte> bytes)
    {
        var text = Encoding.Unicode.GetString(bytes[..(bytes.Length & ~1)]);
        var end = text.IndexOf('\0');
        return end >= 0 ? text[..end] : text;
    }

    private GdiPen Pen(ByteView v)
    {
        var style = v.I32(28);
        var geometric = (style & 0xF0000) != 0;
        var width = geometric ? v.I32(32) : 0;
        var color = _gdi.Color(v.U32(40));
        float[]? own = null;
        if ((style & 15) == 7)
        {
            own = new float[v.Count(48, 52, 4)];
            for (var i = 0; i < own.Length; i++)
            {
                own[i] = v.I32(52 + (i * 4));
            }

            own = own.Length is 0 or > 64 ? null : own.Length % 2 == 1 ? [.. own, .. own] : own;
        }

        return new GdiPen(v.I32(36) == 1 ? 5 : style & 15, width, color, (style & 0xF00) switch { 0x100 => SKStrokeCap.Square, 0x200 => SKStrokeCap.Butt, _ => SKStrokeCap.Round }, (style & 0xF000) switch { 0x1000 => SKStrokeJoin.Bevel, 0x2000 => SKStrokeJoin.Miter, _ => SKStrokeJoin.Round }, !geometric || width == 0, own);
    }

    /// <summary>A bitmap whose header and dots lie at places that the record names.</summary>
    /// <param name="at">Where the four numbers are: place and size of the header, place and size of the dots.</param>
    private Raster Dib(ByteView v, int at, uint usage, (uint, uint)? two = null)
    {
        _ink.Spend(v.I32(at + 12) / 100);
        return Raster.FromDib(v.Bytes.Slice(v.I32(at), v.I32(at + 4)), v.Bytes.Slice(v.I32(at + 8), Math.Min(v.I32(at + 12), v.Length - v.I32(at + 8))), usage == 1 ? _gdi.Now.Palette : null, two);
    }

    private GdiBrush Pattern(ByteView v, bool plain)
    {
        (uint, uint)? two = plain ? ((uint)_gdi.Now.TextColor, (uint)_gdi.Now.Back) : null;
        return new GdiBrush(3, SKColors.Black, 0, Dib(v, 16, v.U32(12), two));
    }

    private static SKRect[] Region(ByteView v, int at, int size)
    {
        if (size < 32)
        {
            return [];
        }

        var parts = new SKRect[v.From(at).Count(8, 32, 16)];
        for (var i = 0; i < parts.Length; i++)
        {
            parts[i] = Box(v, at + 32 + (i * 16));
        }

        return parts;
    }

    private void Copy(int kind, ByteView v)
    {
        var operation = v.U32(40);
        var to = Point(v, 24);
        var size = Point(v, 32);
        if (kind is 76 or 77 or 78 && v.I32(88) == 0)
        {
            _gdi.Blit(null, to, size, default, kind == 78 ? 0x00F00021 : operation);
            return;
        }

        // The source has its own turning; in practice only moving and scaling.
        var picture = Dib(v, 84, v.U32(80));
        var matrix = Matrix(v, 52);
        var at = matrix.MapPoint(Point(v, 44));
        var span = kind is 76 or 78 ? size : Point(v, 100);
        var from = SKRect.Create(at.X, at.Y, span.X * Not0(matrix.ScaleX), span.Y * Not0(matrix.ScaleY));
        switch (kind)
        {
            case 114:
                var strength = ((operation >> 16) & 255) / 255f;
                var own = (operation >> 24 & 1) != 0 && picture.Clear;
                _gdi.Blend(own ? picture.Map(Raster.Whole, true) : picture.Opaque(), to, size, from, strength);
                break;
            case 116:
                _gdi.Blend(picture.Opaque(), to, size, from, 1, operation);
                break;
            case 78 when v.I32(116) > 0:
                var mask = Dib(v, 112, v.U32(108));
                var offset = Point(v, 100);
                var dots = picture.Opaque();
                var x = (int)(offset.X - at.X);
                var y = (int)(offset.Y - at.Y);
                var i = 0;
                var cut = new Raster(dots.Width, dots.Height, [.. dots.Dots.Select(d =>
                {
                    int column = (i % dots.Width) + x, row = (i++ / dots.Width) + y;
                    return column >= 0 && row >= 0 && column < mask.Width && row < mask.Height && Raster.Light(mask.Dots[(row * mask.Width) + column]) < 128 ? 0 : d;
                })], true);
                _gdi.Blend(cut, to, size, from, 1);
                break;
            default:
                _gdi.Blit(picture, to, size, from, kind == 78 ? 0x00CC0020 : operation);
                break;
        }
    }

    /// <summary>A picture that is set into a slanted frame, given by three of its corners.</summary>
    private void Slanted(ByteView v)
    {
        var picture = Dib(v, 96, v.U32(92)).Opaque();
        SKPoint a = Point(v, 24), b = Point(v, 32), c = Point(v, 40);
        float wide = Not0(v.I32(56)), high = Not0(v.I32(60));
        var old = _gdi.World;
        _gdi.World = old.PreConcat(new SKMatrix((b.X - a.X) / wide, (c.X - a.X) / high, a.X, (b.Y - a.Y) / wide, (c.Y - a.Y) / high, a.Y, 0, 0, 1));
        _gdi.Blit(picture, default, new SKPoint(wide, high), SKRect.Create(v.I32(48), v.I32(52), wide, high), 0x00CC0020);
        _gdi.World = old;
    }

    private void Text(ByteView v, int at, bool wide)
    {
        int count = v.I32(at + 8), options = v.I32(at + 16), start = v.I32(at + 12), room = v.I32(at + 36);
        if (count is < 0 or > 1_000_000)
        {
            return;
        }

        var area = (options & 0x100) != 0 ? default : Box(v, at + 20);
        ushort[]? glyphs = null;
        var text = string.Empty;
        if ((options & 0x10) != 0)
        {
            glyphs = new ushort[count];
            for (var i = 0; i < count; i++)
            {
                glyphs[i] = v.U16(start + (i * 2));
            }
        }
        else if (count > 0)
        {
            var bytes = v.Bytes.Slice(start, wide ? count * 2 : count);
            text = wide ? Encoding.Unicode.GetString(bytes) : Gdi.Decode(bytes, _gdi.Now.Font);
        }

        float[]? steps = null;
        var pair = (options & 0x2000) != 0 ? 8 : 4;
        if (room > 0 && count > 0 && room + ((long)count * pair) <= v.Length)
        {
            steps = new float[count];
            for (var i = 0; i < count; i++)
            {
                steps[i] = v.I32(room + (i * pair));
            }

            if (steps.All(s => s == 0))
            {
                steps = null;
            }
        }

        _gdi.Text(Point(v, at), text, area, options, steps, glyphs);
    }

    private void Short(ByteView v)
    {
        int count = v.Count(16, 36, 1), options = v.I32(20), at = 36;
        var area = SKRect.Empty;
        if ((options & 0x100) == 0)
        {
            area = Box(v, at);
            at += 16;
        }

        var text = (options & 0x200) != 0 ? Gdi.Decode(v.Bytes.Slice(at, count), _gdi.Now.Font) : Encoding.Unicode.GetString(v.Bytes.Slice(at, count * 2));
        _gdi.Text(Point(v, 8), text, area, options & 0xFF, null);
    }

    /// <summary>Lines and curves in turn, with a mark for each point.</summary>
    private void Mixed(ByteView v, bool small)
    {
        var points = Points(v, 28, v.I32(24), small);
        var marks = 28 + (points.Length * (small ? 4 : 8));
        for (var i = 0; i < points.Length; i++)
        {
            int mark = v.U8(marks + i);
            switch (mark & 6)
            {
                case 6:
                    _gdi.MoveTo(points[i]);
                    break;
                case 4 when i + 2 < points.Length:
                    _gdi.Line(points.AsSpan(i, 3), true, true);
                    i += 2;
                    mark = v.U8(marks + i);
                    break;
                case 2:
                    _gdi.Line([points[i]], false, true);
                    break;
            }

            if ((mark & 1) != 0)
            {
                _gdi.CloseFigure();
            }
        }
    }

    private void Gradient(ByteView v)
    {
        int count = v.Count(24, 36, 16), parts = v.I32(28), kind = v.I32(32), at = 36 + (count * 16);
        (SKPoint Place, SKColor Color) Corner(ByteView view, int index)
        {
            if (index < 0 || index >= count)
            {
                throw new ArgumentOutOfRangeException(nameof(index));
            }

            var from = 36 + (index * 16);
            return (Point(view, from), new SKColor(view.U8(from + 9), view.U8(from + 11), view.U8(from + 13)));
        }

        for (var i = 0; i < parts; i++)
        {
            if (kind == 2)
            {
                var a = Corner(v, v.I32(at + (i * 12)));
                var b = Corner(v, v.I32(at + 4 + (i * 12)));
                var c = Corner(v, v.I32(at + 8 + (i * 12)));
                _gdi.Triangle(a, b, c);
            }
            else
            {
                var a = Corner(v, v.I32(at + (i * 8)));
                var b = Corner(v, v.I32(at + 4 + (i * 8)));
                _gdi.Fade(new SKRect(a.Place.X, a.Place.Y, b.Place.X, b.Place.Y), a.Color, b.Color, kind == 1);
            }
        }
    }
}
