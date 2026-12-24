using System.Runtime.CompilerServices;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Layout.Shapes;

/// <summary>Draws shapes on a page: fills, lines, arrow heads and shadows.</summary>
internal static class ShapePainter
{
    private const int MostTiles = 5000;
    /// <summary>Thin lines get arrow heads that can still be seen: as large as those of a line of this width.</summary>
    public const float ArrowUnit = 2;

    private const float ThinnestLine = 0.25f;

    private static readonly ConditionalWeakTable<byte[], Opened> Pictures = [];

    /// <param name="turn">In degrees, clockwise, around the middle.</param>
    public static void Draw(DrawnPage page, SKRect area, Outline outline, Paint? fill, Pen? line, Shadow? shadow = null, float turn = 0, bool flipX = false, bool flipY = false)
    {
        if (fill is null && line is null)
        {
            return;
        }

        var form = Form.Of(outline, area.Width, area.Height);
        if (shadow is not null)
        {
            Cast(page, form, area, fill is not null && form.Paths.Any(p => p.Filled) ? 0 : line?.Width ?? 0, shadow, Place(area, turn, flipX, flipY));
        }

        page.Save(Place(area, turn, flipX, flipY));
        var size = new SKSize(area.Width, area.Height);
        foreach (var path in form.Paths)
        {
            if (path.Filled && fill is not null)
            {
                Fill(page, path, size, fill, path.Tone);
            }

            if (path.Stroked && line is not null)
            {
                Stroke(page, path, size, line);
            }
        }

        page.Restore();
    }

    /// <summary>Fills a plain area, such as a page or a cell.</summary>
    public static void Fill(DrawnPage page, SKRect area, Paint paint)
    {
        if (paint is SolidPaint solid)
        {
            page.Fill(area, solid.Color);
            return;
        }

        Draw(page, area, Outline.Box, paint, null);
    }

    /// <summary>Where text goes in a shape that isn't turned, before its padding.</summary>
    public static SKRect TextArea(Outline outline, SKRect area)
    {
        var text = Form.Of(outline, area.Width, area.Height).Text;
        text.Offset(area.Left, area.Top);
        return text;
    }

    /// <summary>The picture, opened once however often it is used. Null when this app can't show it.</summary>
    public static Drawing? Picture(byte[] bytes) => Pictures.GetValue(bytes, b => new Opened(Drawing.Load(b))).Drawing;

    /// <summary>The colour of a paint for places that can only have one.</summary>
    public static SKColor? Plain(Paint? paint) => paint switch
    {
        SolidPaint solid => solid.Color,
        GradientPaint { Stops.Count: > 0 } gradient => Mix(gradient.Stops[0].Color, gradient.Stops[^1].Color, 0.5f),
        PatternPaint pattern => Mix(pattern.Fore, pattern.Back, 0.5f),
        _ => null,
    };

    public static SKColor Mix(SKColor a, SKColor b, float part)
    {
        byte M(byte x, byte y) => (byte)Math.Clamp(Math.Round(x + ((y - x) * part)), 0, 255);
        return new SKColor(M(a.Red, b.Red), M(a.Green, b.Green), M(a.Blue, b.Blue), M(a.Alpha, b.Alpha));
    }

    private static SKMatrix Place(SKRect area, float turn, bool flipX, bool flipY)
    {
        var matrix = SKMatrix.CreateTranslation(-area.Width / 2, -area.Height / 2);
        matrix = matrix.PostConcat(SKMatrix.CreateScale(flipX ? -1 : 1, flipY ? -1 : 1));
        return matrix.PostConcat(SKMatrix.CreateRotationDegrees(turn)).PostConcat(SKMatrix.CreateTranslation(area.MidX, area.MidY));
    }

    private static SKColor Toned(SKColor color, float tone) => tone == 0 ? color
        : tone > 0 ? Mix(color, SKColors.White.WithAlpha(color.Alpha), tone)
        : Mix(color, SKColors.Black.WithAlpha(color.Alpha), -tone);

    private static void Fill(DrawnPage page, FormPath form, SKSize size, Paint fill, float tone)
    {
        switch (fill)
        {
            case SolidPaint solid:
                if (solid.Color.Alpha > 0)
                {
                    page.Add(canvas =>
                    {
                        using var path = form.Path();
                        using var paint = new SKPaint { Color = Toned(solid.Color, tone), IsAntialias = true };
                        canvas.DrawPath(path, paint);
                    });
                }

                break;
            case GradientPaint gradient when gradient.Stops.Count > 0:
                Fill(page, form, size, gradient with { Stops = [.. gradient.Stops.OrderBy(s => s.At).Select(s => s with { Color = Toned(s.Color, tone) })] });
                break;
            case PatternPaint pattern:
                page.Add(canvas =>
                {
                    using var path = form.Path();
                    using var tile = Patterns.Tile(pattern);
                    using var shader = tile.ToShader(SKShaderTileMode.Repeat, SKShaderTileMode.Repeat, new SKSamplingOptions(SKFilterMode.Nearest), SKMatrix.CreateScale(0.75f, 0.75f));
                    using var paint = new SKPaint { Shader = shader, IsAntialias = true };
                    canvas.DrawPath(path, paint);
                });
                break;
            case PicturePaint picture when Picture(picture.Bytes) is { } drawing:
                Clipped(page, form, () => Fill(page, size, picture, drawing));
                break;
        }
    }

    private static void Clipped(DrawnPage page, FormPath form, Action draw)
    {
        page.Add(canvas =>
        {
            canvas.Save();
            using var path = form.Path();
            canvas.ClipPath(path, SKClipOperation.Intersect, antialias: true);
        });
        draw();
        page.Restore();
    }

    private static void Fill(DrawnPage page, FormPath form, SKSize size, GradientPaint gradient)
    {
        if (gradient.Kind == GradientKind.Rectangle && gradient.Stops.Count > 1)
        {
            Clipped(page, form, () => page.Add(canvas => Pyramid(canvas, size, gradient)));
            return;
        }

        page.Add(canvas =>
        {
            using var path = form.Path();
            using var shader = Shade(gradient, size);
            using var paint = new SKPaint { Shader = shader, IsAntialias = true };
            canvas.DrawPath(path, paint);
        });
    }

    private static SKShader Shade(GradientPaint gradient, SKSize size)
    {
        var colors = gradient.Stops.Select(s => s.Color).ToArray();
        var places = gradient.Stops.Select(s => Math.Clamp(s.At, 0, 1)).ToArray();
        if (colors.Length == 1)
        {
            return SKShader.CreateColor(colors[0]);
        }

        var (w, h) = (Math.Max(0.01f, size.Width), Math.Max(0.01f, size.Height));
        if (gradient.Kind != GradientKind.Linear)
        {
            // As far as the corner that is furthest away, in a square that is stretched with the shape.
            var (mx, my) = (gradient.Middle.X, gradient.Middle.Y);
            var reach = MathF.Sqrt(MathF.Pow(Math.Max(mx, 1 - mx), 2) + MathF.Pow(Math.Max(my, 1 - my), 2));
            return SKShader.CreateRadialGradient(new SKPoint(mx, my), Math.Max(0.01f, reach), colors, places, SKShaderTileMode.Clamp, SKMatrix.CreateScale(w, h));
        }

        var angle = gradient.Angle * MathF.PI / 180;
        var (cos, sin) = (MathF.Cos(angle), MathF.Sin(angle));
        var (bw, bh) = gradient.Scaled ? (1f, 1f) : (w, h);
        var half = ((Math.Abs(cos) * bw) + (Math.Abs(sin) * bh)) / 2;
        var from = new SKPoint((bw / 2) - (cos * half), (bh / 2) - (sin * half));
        var to = new SKPoint((bw / 2) + (cos * half), (bh / 2) + (sin * half));
        return SKShader.CreateLinearGradient(from, to, colors, places, SKShaderTileMode.Clamp, gradient.Scaled ? SKMatrix.CreateScale(w, h) : SKMatrix.Identity);
    }

    /// <summary>A gradient that goes from the edges of a box to its middle is made of four sides that meet like those of a pyramid.</summary>
    private static void Pyramid(SKCanvas canvas, SKSize size, GradientPaint gradient)
    {
        var middle = new SKPoint(gradient.Middle.X * size.Width, gradient.Middle.Y * size.Height);
        var corners = new[] { new SKPoint(0, 0), new SKPoint(size.Width, 0), new SKPoint(size.Width, size.Height), new SKPoint(0, size.Height) };
        var ends = new[] { new SKPoint(middle.X, 0), new SKPoint(size.Width, middle.Y), new SKPoint(middle.X, size.Height), new SKPoint(0, middle.Y) };
        var colors = gradient.Stops.Select(s => s.Color).ToArray();
        var places = gradient.Stops.Select(s => Math.Clamp(s.At, 0, 1)).ToArray();
        using (var under = new SKPaint { Color = colors[^1] })
        {
            canvas.DrawRect(0, 0, size.Width, size.Height, under);
        }

        for (var i = 0; i < 4; i++)
        {
            if (SKPoint.Distance(middle, ends[i]) < 0.01f)
            {
                continue;
            }

            using var builder = new SKPathBuilder();
            builder.AddPoly([middle, corners[i], corners[(i + 1) % 4]], true);
            using var side = builder.Detach();
            using var shader = SKShader.CreateLinearGradient(middle, ends[i], colors, places, SKShaderTileMode.Clamp);

            // Without smooth edges there are no light lines where the sides meet.
            using var paint = new SKPaint { Shader = shader, IsAntialias = false };
            canvas.DrawPath(side, paint);
        }
    }

    private static void Fill(DrawnPage page, SKSize size, PicturePaint picture, Drawing drawing)
    {
        if (picture.Opacity <= 0)
        {
            return;
        }

        var faint = picture.Opacity < 1;
        if (faint)
        {
            page.Add(canvas =>
            {
                using var paint = new SKPaint { Color = SKColors.White.WithAlpha((byte)Math.Round(picture.Opacity * 255)) };
                canvas.SaveLayer(paint);
            });
        }

        if (picture.Tile)
        {
            Tile(page, size, picture, drawing);
        }
        else
        {
            var inset = picture.Inset;
            var area = new SKRect(inset.Left * size.Width, inset.Top * size.Height, size.Width * (1 - inset.Right), size.Height * (1 - inset.Bottom));
            Cropped(page, drawing, area, picture.Crop);
        }

        if (faint)
        {
            page.Restore();
        }
    }

    private static void Cropped(DrawnPage page, Drawing drawing, SKRect area, SKRect crop)
    {
        var (wide, high) = (1 - crop.Left - crop.Right, 1 - crop.Top - crop.Bottom);
        if (area.Width <= 0 || area.Height <= 0 || wide <= 0.0001f || high <= 0.0001f)
        {
            return;
        }

        var (w, h) = (area.Width / wide, area.Height / high);
        var whole = SKRect.Create(area.Left - (crop.Left * w), area.Top - (crop.Top * h), w, h);
        var cut = crop.Left > 0 || crop.Top > 0 || crop.Right > 0 || crop.Bottom > 0;
        if (cut)
        {
            page.Clip(area);
        }

        drawing.Draw(page, whole);
        if (cut)
        {
            page.Restore();
        }
    }

    private static void Tile(DrawnPage page, SKSize size, PicturePaint picture, Drawing drawing)
    {
        var (w, h) = (drawing.Width * Math.Abs(picture.ScaleX) * (1 - picture.Crop.Left - picture.Crop.Right), drawing.Height * Math.Abs(picture.ScaleY) * (1 - picture.Crop.Top - picture.Crop.Bottom));
        if (!(w > 0.01f) || !(h > 0.01f))
        {
            return;
        }

        // A tiny tile over a large area looks the same when it is made bigger, and would take forever otherwise.
        var many = size.Width / w * (size.Height / h);
        if (many > MostTiles)
        {
            var grow = MathF.Ceiling(MathF.Sqrt(many / MostTiles));
            (w, h) = (w * grow, h * grow);
        }

        var x0 = ((size.Width - w) * picture.AlignX) + picture.OffsetX;
        var y0 = ((size.Height - h) * picture.AlignY) + picture.OffsetY;
        var (firstX, firstY) = ((int)MathF.Floor(-x0 / w), (int)MathF.Floor(-y0 / h));
        for (var row = firstY; y0 + (row * h) < size.Height; row++)
        {
            for (var column = firstX; x0 + (column * w) < size.Width; column++)
            {
                var place = SKRect.Create(x0 + (column * w), y0 + (row * h), w, h);
                var (mx, my) = (picture.MirrorX && column % 2 != 0, picture.MirrorY && row % 2 != 0);
                if (mx || my)
                {
                    page.Save(SKMatrix.CreateScale(mx ? -1 : 1, my ? -1 : 1, place.MidX, place.MidY));
                }

                Cropped(page, drawing, place, picture.Crop);
                if (mx || my)
                {
                    page.Restore();
                }
            }
        }
    }

    /// <summary>The library puts round and square ends outside of a dash, so they are taken off its length here.</summary>
    private static float[] Dashes(Pen pen, float width) => [.. pen.Dashes.Chunk(2).Where(d => d.Length == 2).SelectMany(d =>
    {
        var line = Math.Max(0.01f, d[0] - (pen.Cap == SKStrokeCap.Butt ? 0 : 1));
        return new[] { Math.Max(0.01f, line * width), Math.Max(0.01f, (d[0] + d[1] - line) * width) };
    })];

    private static void Stroke(DrawnPage page, FormPath form, SKSize size, Pen pen)
    {
        if (pen.Color.Alpha == 0 && pen.Gradient is null)
        {
            return;
        }

        page.Add(canvas =>
        {
            var width = Math.Max(ThinnestLine, pen.Width);
            using var path = form.Path();
            using var shader = pen.Gradient is { Stops.Count: > 0 } gradient ? Shade(gradient, size) : null;
            using var effect = pen.Dashes.Count > 1 ? SKPathEffect.CreateDash(Dashes(pen, width), 0) : null;
            using var paint = new SKPaint { Color = pen.Color, Shader = shader, IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = width, StrokeCap = pen.Cap, StrokeJoin = pen.Join, StrokeMiter = 8, PathEffect = effect };
            if (pen.Start is null or { Kind: ArrowKind.None } && pen.End is null or { Kind: ArrowKind.None })
            {
                canvas.DrawPath(path, paint);
                return;
            }

            using var head = new SKPaint { Color = pen.Color, Shader = shader, IsAntialias = true };
            using var measure = new SKPathMeasure(path, false);
            do
            {
                if (measure.IsClosed || measure.Length <= 0)
                {
                    using var whole = measure.GetSegment(0, measure.Length, true);
                    canvas.DrawPath(whole, paint);
                    continue;
                }

                var from = Head(canvas, measure, pen.Start, true, width, paint, head);
                var to = measure.Length - Head(canvas, measure, pen.End, false, width, paint, head);
                if (to > from)
                {
                    using var rest = measure.GetSegment(from, to, true);
                    canvas.DrawPath(rest, paint);
                }
            }
            while (measure.NextContour());
        });
    }

    /// <returns>How much shorter the line must be, so that it doesn't stick out of its arrow.</returns>
    private static float Head(SKCanvas canvas, SKPathMeasure measure, Arrow? arrow, bool start, float width, SKPaint line, SKPaint fill)
    {
        if (arrow is null or { Kind: ArrowKind.None })
        {
            return 0;
        }

        var unit = Math.Max(width, ArrowUnit);
        var (wide, length) = (arrow.Width * unit, arrow.Length * unit);
        var end = start ? 0 : measure.Length;
        var behind = start ? Math.Min(measure.Length, length) : Math.Max(0, measure.Length - length);
        var tip = measure.GetPosition(end);
        var back = measure.GetPosition(behind);
        var angle = MathF.Atan2(tip.Y - back.Y, tip.X - back.X);
        canvas.Save();
        canvas.Translate(tip.X, tip.Y);
        canvas.RotateRadians(angle);
        using var builder = new SKPathBuilder();
        var shorter = 0f;
        switch (arrow.Kind)
        {
            case ArrowKind.Stealth:
                builder.AddPoly([new(0, 0), new(-length, -wide / 2), new(-length * 0.6f, 0), new(-length, wide / 2)], true);
                shorter = length * 0.6f;
                break;
            case ArrowKind.Diamond:
                builder.AddPoly([new(length / 2, 0), new(0, -wide / 2), new(-length / 2, 0), new(0, wide / 2)], true);
                break;
            case ArrowKind.Oval:
                builder.AddOval(new SKRect(-length / 2, -wide / 2, length / 2, wide / 2), SKPathDirection.Clockwise);
                break;
            case ArrowKind.Open:
                builder.AddPoly([new(-length, -wide / 2), new(0, 0), new(-length, wide / 2)], false);
                shorter = width / 2;
                break;
            default:
                builder.AddPoly([new(0, 0), new(-length, -wide / 2), new(-length, wide / 2)], true);
                shorter = length * 0.9f;
                break;
        }

        using var head = builder.Detach();
        if (arrow.Kind == ArrowKind.Open)
        {
            using var full = line.Clone();
            full.PathEffect = null;
            canvas.DrawPath(head, full);
        }
        else
        {
            canvas.DrawPath(head, fill);
        }

        canvas.Restore();
        return Math.Min(shorter, measure.Length / 2);
    }

    /// <summary>PDF has no soft shadows, so they are pictures; as they are soft, few dots are enough.</summary>
    private static void Cast(DrawnPage page, Form form, SKRect area, float line, Shadow shadow, SKMatrix place) => page.Add(canvas =>
    {
        using var builder = new SKPathBuilder();
        foreach (var part in form.Paths.Where(p => line > 0 ? p.Stroked : p.Filled))
        {
            using var path = part.Path();
            builder.AddPath(path, SKPathAddMode.Append);
        }

        using var flat = builder.Detach();
        using var turned = new SKPath();
        flat.Transform(place.PostConcat(SKMatrix.CreateTranslation(shadow.X, shadow.Y)), turned);
        using var paint = new SKPaint { Color = shadow.Color, IsAntialias = true, Style = line > 0 ? SKPaintStyle.Stroke : SKPaintStyle.Fill, StrokeWidth = line };
        if (shadow.Blur < 0.5f)
        {
            canvas.DrawPath(turned, paint);
            return;
        }

        var bounds = turned.Bounds;
        bounds.Inflate((shadow.Blur * 1.6f) + line, (shadow.Blur * 1.6f) + line);
        bounds.Intersect(new SKRect(area.Left - 3000, area.Top - 3000, area.Right + 3000, area.Bottom + 3000));
        var scale = Math.Min(Math.Clamp(8 / shadow.Blur, 0.5f, 3), 1200 / Math.Max(1, Math.Max(bounds.Width, bounds.Height)));
        var (w, h) = ((int)MathF.Ceiling(bounds.Width * scale), (int)MathF.Ceiling(bounds.Height * scale));
        if (w < 1 || h < 1)
        {
            return;
        }

        using var bitmap = new SKBitmap(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul));
        using (var small = new SKCanvas(bitmap))
        {
            small.Clear(SKColors.Transparent);
            small.Scale(scale);
            small.Translate(-bounds.Left, -bounds.Top);
            using var blur = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, shadow.Blur / 2);
            paint.MaskFilter = blur;
            small.DrawPath(turned, paint);
        }

        using var image = SKImage.FromBitmap(bitmap);
        canvas.DrawImage(image, SKRect.Create(bounds.Left, bounds.Top, w / scale, h / scale), new SKSamplingOptions(SKFilterMode.Linear));
    });

    private sealed record Opened(Drawing? Drawing);
}
