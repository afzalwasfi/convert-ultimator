using System.Globalization;
using ImageMagick;

namespace ConvertUltimator.Core.Converters.Images;

/// <summary>Turns finished pixels into a file: picks the settings, and searches for the best quality below a wanted size.</summary>
internal sealed class PictureEncoder(string to, ConvertOptions options, CancellationToken ct)
{
    private const int LowestQuality = 30;

    private static readonly uint[] IconSizes = [16, 24, 32, 48, 64, 128, 256];

    /// <summary>Compressing, or converting with a size limit.</summary>
    private bool Shrink => options.Compress || options.TargetBytes is not null;

    private bool IsLossy => to is "jpg" or "webp" or "avif" or "jxl" or "jp2";

    /// <param name="sourceQuality">The quality of the JPEG it came from, or 0. Going above it only adds bytes.</param>
    /// <param name="mayBeDrawing">False when it comes from a photo format, which saves looking.</param>
    public (byte[] Data, string? Note) Encode(MagickImageCollection frames, int sourceQuality, bool mayBeDrawing)
    {
        var drawing = mayBeDrawing && Colours(frames[0], 1024) <= 1024;
        if (options.TargetBytes is not { } target)
        {
            // Flat colours and sharp edges are both smaller and cleaner without loss.
            var lossless = options.Quality is null && drawing && to is ("webp" or "jxl") && !(options.Compress && frames.Count > 1);
            return (Save(frames, options.Quality ?? Default(sourceQuality), lossless, options.Compress && options.Quality is null or < 100, drawing), null);
        }

        return ToTarget(frames, Math.Max(1, target), Default(sourceQuality), drawing);
    }

    private int Default(int sourceQuality)
    {
        var quality = to switch
        {
            "jpg" => options.Compress ? 78 : 90,
            "webp" => options.Compress ? 75 : 82,
            "avif" => options.Compress ? 50 : 62,
            "jxl" => options.Compress ? 75 : 88,
            "jp2" => options.Compress ? 60 : 80,
            _ => 100,
        };
        return to == "jpg" && options.Compress && sourceQuality is > 0 and < 100 ? Math.Min(quality, sourceQuality) : quality;
    }

    private (byte[] Data, string? Note) ToTarget(MagickImageCollection original, long target, int start, bool drawing)
    {
        string? note = null;
        if (DropDetails(original, target))
        {
            note = "Photo details were removed to fit the size.";
        }

        var frames = original;
        try
        {
            byte[] smallest;
            for (var scale = 1.0; ;)
            {
                var (fits, best) = IsLossy ? SearchQuality(frames, target, start) : SearchColours(frames, target, drawing);
                smallest = best;
                if (fits)
                {
                    break;
                }

                // File size follows the number of pixels, so aim straight for it with a little room.
                var (width, height) = (original[0].Width, original[0].Height);
                var next = scale * Math.Clamp(Math.Sqrt((double)target / best.Length) * 0.95, 0.1, 0.9);
                if (Math.Max(width, height) * next < 16)
                {
                    note = "It could not be made as small as you asked.";
                    break;
                }

                scale = next;
                var smaller = new MagickImageCollection(original.Select(f => f.Clone()));
                foreach (var frame in smaller)
                {
                    ct.ThrowIfCancellationRequested();
                    PictureResizer.Resize(frame, (int)Math.Max(1, Math.Round(frame.Width * scale)), (int)Math.Max(1, Math.Round(frame.Height * scale)), ct);
                }

                if (!ReferenceEquals(frames, original))
                {
                    frames.Dispose();
                }

                frames = smaller;
                note = string.Create(CultureInfo.InvariantCulture, $"It was scaled down to {frames[0].Width} x {frames[0].Height} to fit the size.");
            }

            return (smallest, note);
        }
        finally
        {
            if (!ReferenceEquals(frames, original))
            {
                frames.Dispose();
            }
        }
    }

    /// <summary>The highest quality that fits. File size grows roughly exponentially with quality, so a few tries are enough.</summary>
    private (bool Fits, byte[] Data) SearchQuality(MagickImageCollection frames, long target, int start)
    {
        var data = Save(frames, start, lossless: false, fewerColours: false, drawing: false);
        if (data.Length <= target)
        {
            return (true, data);
        }

        byte[]? best = null;
        var (high, highSize) = (start, (double)data.Length);
        var (low, lowSize) = (Math.Min(LowestQuality, start - 1), 0.0);
        if (low < 1)
        {
            return (false, data);
        }

        var enough = target * (to is "avif" or "jxl" or "jp2" ? 0.85 : 0.93);
        for (var tries = 0; tries < 5 && high - low > (lowSize > 0 ? 1 : 0); tries++)
        {
            ct.ThrowIfCancellationRequested();

            // Before the low end is known, guess that 25 steps of quality halve the size.
            var guess = lowSize > 0
                ? low + ((high - low) * Math.Log(target * 0.97 / lowSize) / Math.Log(highSize / lowSize))
                : high - (25 * Math.Log2(highSize / target)) - 1;
            var quality = (int)Math.Clamp(double.IsFinite(guess) ? guess : (low + high) / 2.0, lowSize > 0 ? low + 1 : low, high - 1);
            data = Save(frames, quality, lossless: false, fewerColours: false, drawing: false);
            if (data.Length <= target)
            {
                best = data;
                if (data.Length >= enough)
                {
                    break;
                }

                (low, lowSize) = (quality, data.Length);
            }
            else if (quality == low)
            {
                return (false, data);
            }
            else
            {
                (high, highSize) = (quality, data.Length);
            }
        }

        return best is null ? (false, data) : (true, best);
    }

    private (bool Fits, byte[] Data) SearchColours(MagickImageCollection frames, long target, bool drawing)
    {
        var data = Save(frames, 100, lossless: true, fewerColours: false, drawing);
        if (data.Length > target && to != "ico")
        {
            // Asked for a size, so fewer colours are fine even when it shows a little; that beats losing detail.
            var reduced = Save(frames, 100, lossless: true, fewerColours: true, drawing, always: true);
            data = reduced.Length < data.Length ? reduced : data;
        }

        return (data.Length <= target, data);
    }

    private byte[] Save(MagickImageCollection frames, int quality, bool lossless, bool fewerColours, bool drawing, bool always = false)
    {
        ct.ThrowIfCancellationRequested();
        if (to == "ico")
        {
            return SaveIcon(frames);
        }

        if (to == "gif" && frames.Count > 1)
        {
            using var packed = PackGif(frames, always ? 64 : fewerColours ? 128 : 256);
            return Write(packed, quality, lossless);
        }

        if (fewerColours && to is ("png" or "bmp" or "tga" or "gif") && FewerColours(frames, drawing, always) is { } reduced)
        {
            using (reduced)
            {
                return Write(reduced, quality, lossless);
            }
        }

        return Write(frames, quality, lossless);
    }

    private byte[] Write(MagickImageCollection frames, int quality, bool lossless)
    {
        foreach (var frame in frames)
        {
            Prepare(frame, quality, lossless);
        }

        // Always made in memory, so a name can't choose another format.
        var format = to switch
        {
            "jpg" => MagickFormat.Jpeg,
            "webp" => MagickFormat.WebP,
            "avif" => MagickFormat.Avif,
            "gif" => MagickFormat.Gif,
            "bmp" => frames[0].HasAlpha ? MagickFormat.Bmp : MagickFormat.Bmp3,
            "tiff" => MagickFormat.Tiff,
            "jxl" => MagickFormat.Jxl,
            "jp2" => MagickFormat.Jp2,
            "tga" => MagickFormat.Tga,
            _ => MagickFormat.Png,
        };
        return frames.Count == 1 ? frames[0].ToByteArray(format) : frames.ToByteArray(format);
    }

    private void Prepare(IMagickImage<byte> image, int quality, bool lossless)
    {
        image.Quality = (uint)Math.Clamp(quality, 1, 100);
        var settings = image.Settings;
        switch (to)
        {
            case "jpg":
                settings.SetDefine(MagickFormat.Jpeg, "optimize-coding", "true");
                settings.SetDefine(MagickFormat.Jpeg, "sampling-factor", quality >= 95 ? "1x1" : "2x2");

                // Progressive is a few percent smaller but slower to make.
                settings.Interlace = Shrink ? Interlace.Jpeg : Interlace.NoInterlace;
                break;

            case "webp":
                // Step 2 is three times as fast as 4 and gives files about 5 percent larger.
                settings.SetDefine(MagickFormat.WebP, "method", Shrink ? "4" : "2");
                settings.SetDefine(MagickFormat.WebP, "lossless", lossless || quality >= 100 ? "true" : "false");
                break;

            case "avif":
                // Slower steps cost many times the work for hardly any difference in size.
                settings.SetDefine(MagickFormat.Heic, "speed", "8");
                break;

            case "jxl":
                image.Quality = lossless ? 100 : image.Quality;
                settings.SetDefine(MagickFormat.Jxl, "effort", "4");
                break;

            case "jp2":
                // This one wants a signal-to-noise ratio: 0 is lossless, 30 poor and 45 excellent.
                settings.SetDefine(MagickFormat.Jp2, "quality", quality >= 100 ? "0" : (28 + (quality * 0.15)).ToString("0.0", CultureInfo.InvariantCulture));
                break;

            case "png":
                // Tens: compression level. Units: row filter, chosen by the library.
                // On photos the highest levels take many times longer for a few percent; drawings are quick and gain more.
                image.Quality = !Shrink ? 25u : Colours(image, 1024) <= 1024 ? 95u : 65u;
                settings.SetDefine(MagickFormat.Png, "exclude-chunks", "date,time");
                break;

            case "tiff":
                // Helps photos a lot, but is not possible for the few-bit pixels that drawings are stored as.
                settings.SetDefine(MagickFormat.Tiff, "predictor", Colours(image, 256) > 256 ? "2" : "1");
                settings.Compression = image.ColorType == ColorType.Bilevel ? CompressionMethod.Group4 : Shrink ? CompressionMethod.Zip : CompressionMethod.LZW;
                break;

            case "tga":
                settings.Compression = CompressionMethod.RLE;
                break;

            default:
                break;
        }
    }

    /// <summary>A copy with at most 256 colours, or null when that would show.</summary>
    private MagickImageCollection? FewerColours(MagickImageCollection frames, bool drawing, bool always)
    {
        if (!always && drawing && Colours(frames[0], 256) <= 256)
        {
            // Already few enough; the encoder stores them as they are.
            return null;
        }

        const double pixels = 1_000_000;
        var image = frames[0];
        var settings = new QuantizeSettings { Colors = 256, DitherMethod = DitherMethod.Riemersma };

        // Choosing colours is slow, so do it on a sample; that also tells whether the result would look good.
        using var sample = image.Clone();
        var scale = Math.Sqrt(pixels / ((double)image.Width * image.Height));
        if (scale < 1)
        {
            sample.Sample(new Percentage(scale * 100));
        }

        using var palette = sample.Clone();
        palette.Quantize(settings);
        if (!always && palette.Compare(sample, ErrorMetric.RootMeanSquared) > 0.02)
        {
            return null;
        }

        ct.ThrowIfCancellationRequested();
        if (scale >= 1)
        {
            return [palette.Clone()];
        }

        var result = image.Clone();
        result.Remap(palette, settings);
        return [result];
    }

    /// <summary>
    /// Frames were made whole for resizing. This stores only what changes from one to the next again, without which a GIF grows many times.
    /// </summary>
    private MagickImageCollection PackGif(MagickImageCollection frames, int colours)
    {
        var result = new MagickImageCollection(frames.Select(f => f.Clone()));
        try
        {
            // The same colours for all frames and no dithering, so that still parts are exactly the same in each.
            ct.ThrowIfCancellationRequested();
            result.Quantize(new QuantizeSettings { Colors = (uint)colours, DitherMethod = DitherMethod.No });
            ct.ThrowIfCancellationRequested();
            result.OptimizePlus();
            result.OptimizeTransparency();
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    /// <summary>All the usual sizes up to the picture's own, on a clear square so nothing is stretched.</summary>
    private static byte[] SaveIcon(MagickImageCollection frames)
    {
        // An icon that keeps its size keeps its own, often hand-drawn, small versions.
        if (frames.Count > 1)
        {
            return frames.ToByteArray(MagickFormat.Ico);
        }

        var image = frames[0];
        var longest = Math.Max(image.Width, image.Height);
        var top = IconSizes.FirstOrDefault(s => s >= longest, 256u);
        using var icon = new MagickImageCollection();
        foreach (var size in IconSizes.Where(s => s <= top))
        {
            var scale = Math.Min(1.0, (double)size / longest);
            var part = image.Clone();
            icon.Add(part);
            PictureResizer.Resize(part, (int)Math.Max(1, Math.Round(image.Width * scale)), (int)Math.Max(1, Math.Round(image.Height * scale)));
            part.BackgroundColor = MagickColors.Transparent;
            part.Alpha(AlphaAction.Set);
            part.Extent(size, size, Gravity.Center, MagickColors.Transparent);
        }

        return icon.ToByteArray(MagickFormat.Ico);
    }

    /// <summary>Camera details can be larger than a small target on their own.</summary>
    private static bool DropDetails(MagickImageCollection frames, long target)
    {
        var dropped = false;
        foreach (var frame in frames)
        {
            var details = frame.ProfileNames.Where(n => n is not "icc" and not "icm").ToList();
            if (details.Sum(n => (long)(frame.GetProfile(n)?.ToByteArray()?.Length ?? 0)) > target / 10)
            {
                details.ForEach(frame.RemoveProfile);
                dropped = true;
            }
        }

        return dropped;
    }

    /// <summary>Counts colours on rows spread over the picture, stopping above <paramref name="limit"/>. Counting them all takes seconds.</summary>
    internal static int Colours(IMagickImage<byte> image, int limit)
    {
        var seen = new HashSet<uint>();
        using var pixels = image.GetPixelsUnsafe();
        var rows = Math.Min(image.Height, 64);
        var channels = (int)image.ChannelCount;
        for (uint i = 0; i < rows; i++)
        {
            var row = pixels.GetArea(0, (int)((((2L * i) + 1) * image.Height) / (2L * rows)), image.Width, 1);
            for (var x = 0; row is not null && x + channels <= row.Length; x += channels)
            {
                var colour = 0u;
                for (var c = 0; c < Math.Min(4, channels); c++)
                {
                    colour = (colour << 8) | row[x + c];
                }

                if (seen.Add(colour) && seen.Count > limit)
                {
                    return seen.Count;
                }
            }
        }

        return seen.Count;
    }
}
