using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Layout;

/// <summary>A drawing holds more than any real one would; what is on the page so far stays.</summary>
internal sealed class TooMuchInkException : Exception;

/// <param name="Shade">A gradient or a pattern in place of the colour.</param>
internal sealed record Filling(SKColor Color, SKShader? Shade = null, SKBlendMode Mode = SKBlendMode.SrcOver);

internal sealed record Stroke(float Width, SKColor Color, float[]? Dashes = null, SKStrokeCap Cap = SKStrokeCap.Butt, SKStrokeJoin Join = SKStrokeJoin.Miter, float Miter = 10, float Phase = 0, SKShader? Shade = null, SKBlendMode Mode = SKBlendMode.SrcOver);

/// <summary>Puts the shapes and pictures of a Windows drawing on a page. Everything here is in points of that page.</summary>
internal sealed class Ink(DrawnPage page)
{
    private const long MostWork = 30_000_000;

    private long _work;
    private SKPath? _open;
    private readonly List<Blit> _held = [];

    private Action? _waiting;

    public DrawnPage Page => page;

    /// <summary>What may be drawn on, or null for everything. Never change a path that was put here; put a new one.</summary>
    public SKPath? Clip { get; set; }

    /// <summary>When set, grows around everything that is drawn.</summary>
    public SKRect? Bounds { get; set; }

    /// <summary>Counts how much is drawn, because a small file can ask for an endless amount.</summary>
    public void Spend(long work)
    {
        _work += work;
        if (_work > MostWork)
        {
            throw new TooMuchInkException();
        }
    }

    public void Fill(SKPath path, Filling look)
    {
        Ready(path.PointCount + 20);
        Reach(path.Bounds);
        page.Add(canvas =>
        {
            using var paint = new SKPaint { Color = look.Color, Shader = look.Shade, BlendMode = look.Mode, IsAntialias = true };
            canvas.DrawPath(path, paint);
        });
    }

    public void Line(SKPath path, Stroke look)
    {
        Ready(path.PointCount + 20);
        Reach(path.Bounds);

        // Dashes shorter than what can be seen would only make the file large.
        var dashes = look.Dashes is { Length: > 0 } d && d.Length % 2 == 0 && d.All(x => x >= 0) && d.Sum() > 0.3f ? d : null;
        if (dashes is not null)
        {
            var box = path.Bounds;
            Spend((long)Math.Min(1e9, (box.Width + box.Height) * (path.PointCount / 4 + 1) / dashes.Sum()));
        }

        page.Add(canvas =>
        {
            using var effect = dashes is null ? null : SKPathEffect.CreateDash(dashes, look.Phase);
            using var paint = new SKPaint { Color = look.Color, Shader = look.Shade, BlendMode = look.Mode, IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = look.Width, StrokeCap = look.Cap, StrokeJoin = look.Join, StrokeMiter = Math.Max(1, look.Miter), PathEffect = effect };
            canvas.DrawPath(path, paint);
        });
    }

    /// <summary>Fills a shape with lines.</summary>
    /// <param name="kind">0 across, 1 down, 2 falling, 3 rising, 4 across and down, 5 falling and rising.</param>
    /// <param name="gap">From line to line.</param>
    public void Hatch(SKPath path, int kind, Filling look, float gap)
    {
        var box = path.Bounds;
        if (Clip is { } clip)
        {
            box = SKRect.Intersect(box, clip.Bounds);
        }

        if (box.IsEmpty)
        {
            return;
        }

        gap = Math.Clamp(gap, 2, 10);
        gap = Math.Max(gap, (box.Width + box.Height) / 1500);
        using var builder = new SKPathBuilder();
        if (kind is 0 or 4)
        {
            for (var y = (MathF.Floor(box.Top / gap) + 0.5f) * gap; y < box.Bottom; y += gap)
            {
                builder.MoveTo(box.Left, y);
                builder.LineTo(box.Right, y);
            }
        }

        if (kind is 1 or 4)
        {
            for (var x = (MathF.Floor(box.Left / gap) + 0.5f) * gap; x < box.Right; x += gap)
            {
                builder.MoveTo(x, box.Top);
                builder.LineTo(x, box.Bottom);
            }
        }

        if (kind is 2 or 5)
        {
            for (var x = MathF.Floor((box.Left - box.Bottom) / gap) * gap; x < box.Right - box.Top; x += gap)
            {
                builder.MoveTo(x + box.Top, box.Top);
                builder.LineTo(x + box.Bottom, box.Bottom);
            }
        }

        if (kind is 3 or 5)
        {
            for (var x = MathF.Floor((box.Left + box.Top) / gap) * gap; x < box.Right + box.Bottom; x += gap)
            {
                builder.MoveTo(x - box.Top, box.Top);
                builder.LineTo(x - box.Bottom, box.Bottom);
            }
        }

        var lines = builder.Detach();
        Within(path, () => Line(lines, new Stroke(gap / 9, look.Color, Mode: look.Mode)));
    }

    private void Within(SKPath area, Action draw)
    {
        var old = Clip;
        Spend(area.PointCount * 4L);
        if ((old is null ? area : area.Op(old, SKPathOp.Intersect)) is { } both)
        {
            Clip = both;
            draw();
            Clip = old;
        }
    }

    /// <param name="place">Turns dots into points.</param>
    public void Picture(Raster picture, SKMatrix place, SKBlendMode mode = SKBlendMode.SrcOver, float strength = 1)
    {
        Ready(200 + (picture.Dots.Length / 50));
        Put(picture, place, mode, strength);
    }

    /// <summary>Copies a picture the way Windows does, where the operation tells how it is mixed with what is there.</summary>
    /// <param name="operation">A ternary raster operation, such as 0x00CC0020 for a plain copy.</param>
    public void Copy(Raster picture, SKMatrix place, uint operation)
    {
        // Pictures with clear parts are drawn in two or three steps: a mask that keeps the surroundings, then the picture.
        // The page is paper, not a screen, so the steps are joined into one picture that has clear parts itself.
        if (operation is 0x00660046 or 0x008800C6 or 0x00EE0086)
        {
            if (_waiting is not null)
            {
                Ready(0);
            }

            if (_held.Count > 0 && !Near(_held[^1].Place, _held[^1].Picture, place, picture))
            {
                Ready(0);
            }

            Spend(200 + (picture.Dots.Length / 50));
            _held.Add(new Blit(picture, place, operation));
            if (_held is [{ Operation: 0x008800C6 }, { Operation: 0x00EE0086 or 0x00660046 }])
            {
                Join(_held[0].Picture, _held[1]);
            }
            else if (_held is [{ Operation: 0x00EE0086 }, { Operation: 0x008800C6 }])
            {
                // The same the other way round: first a white hole, then the picture in it.
                Join(_held[0].Picture.Map(d => d ^ 0xFFFFFF, false), _held[1]);
            }
            else if (_held is [{ Operation: 0x00660046 }, { Operation: 0x008800C6 }, { Operation: 0x00660046 }])
            {
                Join(_held[1].Picture, _held[2]);
            }
            else if (_held.Count > 1 && _held is not [{ Operation: 0x00660046 }, { Operation: 0x008800C6 }])
            {
                Ready(0);
            }

            return;
        }

        Ready(200 + (picture.Dots.Length / 50));
        Put(operation == 0x00330008 ? picture.Map(d => d ^ 0xFFFFFF, picture.Clear) : picture, place, SKBlendMode.SrcOver, 1);
    }

    /// <summary>Puts off drawing until something else is drawn, because the next order may change what this one means.</summary>
    /// <param name="draw">Null when it isn't needed any more.</param>
    public void Wait(Action? draw) => _waiting = draw;

    /// <summary>Call before letters are put on the page, and at the end.</summary>
    public void Ready(long work)
    {
        Spend(work);
        if (_waiting is { } wait)
        {
            _waiting = null;
            wait();
        }

        if (_held.Count > 0)
        {
            var held = _held.ToArray();
            _held.Clear();
            foreach (var one in held)
            {
                Put(one.Picture, one.Place, one.Operation switch { 0x008800C6 => SKBlendMode.Multiply, 0x00EE0086 => SKBlendMode.Screen, _ => SKBlendMode.Difference }, 1);
            }
        }

        Enter();
    }

    public void End()
    {
        try
        {
            Ready(0);
        }
        catch (TooMuchInkException)
        {
            _held.Clear();
        }

        Clip = null;
        Enter();
    }

    public void Reach(SKRect area)
    {
        if (Bounds is { } old)
        {
            Bounds = old.IsEmpty ? area : SKRect.Union(old, area);
        }
    }

    private void Enter()
    {
        if (ReferenceEquals(Clip, _open))
        {
            return;
        }

        if (_open is not null)
        {
            page.Restore();
        }

        _open = Clip;
        if (Clip is { } clip)
        {
            page.Add(canvas =>
            {
                canvas.Save();
                canvas.ClipPath(clip, SKClipOperation.Intersect, true);
            });
        }
    }

    private void Join(Raster mask, Blit last)
    {
        _held.Clear();
        var picture = last.Picture;
        var dots = new uint[picture.Dots.Length];
        for (var y = 0; y < picture.Height; y++)
        {
            var from = (int)((long)y * mask.Height / picture.Height) * mask.Width;
            for (var x = 0; x < picture.Width; x++)
            {
                var keep = Raster.Light(mask.Dots[from + (int)((long)x * mask.Width / picture.Width)]);
                dots[(y * picture.Width) + x] = ((255 - keep) << 24) | (picture.Dots[(y * picture.Width) + x] & 0xFFFFFF);
            }
        }

        Enter();
        Put(new Raster(picture.Width, picture.Height, dots, true), last.Place, SKBlendMode.SrcOver, 1);
    }

    private void Put(Raster picture, SKMatrix place, SKBlendMode mode, float strength)
    {
        var image = picture.Image;
        Reach(place.MapRect(new SKRect(0, 0, picture.Width, picture.Height)));

        // Few dots on a large area are meant to be seen as squares.
        var size = MathF.Max(Scale(place.ScaleX, place.SkewY), Scale(place.SkewX, place.ScaleY));
        var sampling = size > 3 || picture.Width < 3 || picture.Height < 3 ? new SKSamplingOptions(SKFilterMode.Nearest) : new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear);
        page.Add(canvas =>
        {
            canvas.Save();
            canvas.Concat(place);
            using var paint = new SKPaint { BlendMode = mode, Color = SKColors.Black.WithAlpha((byte)Math.Clamp(strength * 255, 0, 255)) };
            canvas.DrawImage(image, 0, 0, sampling, paint);
            canvas.Restore();
        });
    }

    private static float Scale(float x, float y) => MathF.Sqrt((x * x) + (y * y));

    private static bool Near(SKMatrix a, Raster one, SKMatrix b, Raster two)
    {
        var first = a.MapRect(new SKRect(0, 0, one.Width, one.Height));
        var second = b.MapRect(new SKRect(0, 0, two.Width, two.Height));
        var slack = 1.5f + (first.Width / 50);
        return Math.Abs(first.Left - second.Left) < slack && Math.Abs(first.Top - second.Top) < slack && Math.Abs(first.Right - second.Right) < slack && Math.Abs(first.Bottom - second.Bottom) < slack;
    }

    private sealed record Blit(Raster Picture, SKMatrix Place, uint Operation);
}
