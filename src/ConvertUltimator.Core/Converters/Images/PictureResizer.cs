using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using ImageMagick;

namespace ConvertUltimator.Core.Converters.Images;

/// <summary>
/// Resizes with the same filters as the library (Lanczos to make smaller, Mitchell to enlarge) but several times faster,
/// because it works on four or more values at once. This step used to take most of the time of a conversion.
/// </summary>
internal static class PictureResizer
{
    public static void Resize(IMagickImage<byte> image, int width, int height, CancellationToken ct = default)
    {
        var (oldWidth, oldHeight, channels) = ((int)image.Width, (int)image.Height, (int)image.ChannelCount);
        if (oldWidth == width && oldHeight == height)
        {
            return;
        }

        var plain = (image.ColorSpace == ColorSpace.sRGB && channels == (image.HasAlpha ? 4 : 3))
            || (image.ColorSpace == ColorSpace.Gray && channels == (image.HasAlpha ? 2 : 1));
        if (!plain || (long)width * height * channels > Array.MaxLength || (long)oldWidth * oldHeight * channels > Array.MaxLength)
        {
            image.Resize(new MagickGeometry((uint)width, (uint)height) { IgnoreAspectRatio = true });
            return;
        }

        byte[] source;
        using (var pixels = image.GetPixelsUnsafe())
        {
            source = pixels.ToArray() ?? throw new InvalidOperationException("The picture has no pixels.");
        }

        var result = Resample(source, oldWidth, oldHeight, channels, image.HasAlpha, width, height, ct);

        Replace(image, result, width, height, channels);
    }

    /// <summary>Puts new pixels into the same picture. The library's own ways to change its size take longer than all of the above.</summary>
    private static void Replace(IMagickImage<byte> image, byte[] pixels, int width, int height, int channels)
    {
        var profiles = image.ProfileNames.Select(image.GetProfile).OfType<IImageProfile>().ToList();
        var comment = image.Comment;
        var (space, density, orientation, quality) = (image.ColorSpace, image.Density, image.Orientation, image.Quality);
        var (delay, ticks, rounds, dispose) = (image.AnimationDelay, image.AnimationTicksPerSecond, image.AnimationIterations, image.GifDisposeMethod);
        var mapping = channels switch { 1 => "I", 2 => "IA", 3 => "RGB", _ => "RGBA" };
        image.ReadPixels(pixels, new PixelReadSettings((uint)width, (uint)height, StorageType.Char, mapping));
        if (image.ColorSpace != space)
        {
            image.ColorSpace = space;
        }

        profiles.ForEach(image.SetProfile);
        (image.Comment, image.Density, image.Orientation, image.Quality) = (comment, density, orientation, quality);
        (image.AnimationDelay, image.AnimationTicksPerSecond, image.AnimationIterations, image.GifDisposeMethod) = (delay, ticks, rounds, dispose);
    }

    internal static byte[] Resample(byte[] source, int oldWidth, int oldHeight, int channels, bool alpha, int width, int height, CancellationToken ct)
    {
        var across = new Weights(oldWidth, width);
        var down = new Weights(oldHeight, height);
        var result = new byte[width * height * channels];

        // Only the rows that the filter needs right now are kept.
        var kept = new Vector4[down.Count][];
        for (var i = 0; i < kept.Length; i++)
        {
            kept[i] = new Vector4[width];
        }

        var line = new Vector4[oldWidth];
        var sum = new Vector4[width];
        var ready = 0;
        for (var y = 0; y < height; y++)
        {
            ct.ThrowIfCancellationRequested();
            var first = down.First[y];
            for (ready = Math.Max(ready, first); ready < first + down.Count; ready++)
            {
                Load(source.AsSpan(ready * oldWidth * channels, oldWidth * channels), line, channels, alpha);
                Across(line, kept[ready % kept.Length], across);
            }

            Array.Clear(sum);
            var total = MemoryMarshal.Cast<Vector4, float>(sum.AsSpan());
            for (var i = 0; i < down.Count; i++)
            {
                AddScaled(total, MemoryMarshal.Cast<Vector4, float>(kept[(first + i) % kept.Length].AsSpan()), down.Values[(y * down.Count) + i]);
            }

            Store(sum, result.AsSpan(y * width * channels, width * channels), channels, alpha);
        }

        return result;
    }

    private static void Load(ReadOnlySpan<byte> bytes, Span<Vector4> line, int channels, bool alpha)
    {
        for (int x = 0, at = 0; x < line.Length; x++, at += channels)
        {
            Vector4 pixel;
            if (channels == 3)
            {
                line[x] = new Vector4(bytes[at], bytes[at + 1], bytes[at + 2], 0);
                continue;
            }

            if (channels == 4)
            {
                pixel = new Vector4(bytes[at], bytes[at + 1], bytes[at + 2], bytes[at + 3]);
            }
            else
            {
                pixel = new Vector4(bytes[at], 0, 0, alpha ? bytes[at + 1] : 0);
            }

            if (alpha)
            {
                // Clear pixels must not lend their hidden colour to their neighbours.
                var strength = pixel.W;
                pixel *= strength / 255;
                pixel.W = strength;
            }

            line[x] = pixel;
        }
    }

    private static void Across(ReadOnlySpan<Vector4> line, Span<Vector4> output, Weights weights)
    {
        var count = weights.Count;
        for (var x = 0; x < output.Length; x++)
        {
            var part = line.Slice(weights.First[x], count);
            var factors = weights.Values.AsSpan(x * count, count);
            var sum = Vector4.Zero;
            for (var i = 0; i < part.Length && i < factors.Length; i++)
            {
                sum += part[i] * factors[i];
            }

            output[x] = sum;
        }
    }

    private static void AddScaled(Span<float> total, ReadOnlySpan<float> row, float factor)
    {
        var wideTotal = MemoryMarshal.Cast<float, Vector<float>>(total);
        var wideRow = MemoryMarshal.Cast<float, Vector<float>>(row);
        var by = new Vector<float>(factor);
        for (var i = 0; i < wideTotal.Length && i < wideRow.Length; i++)
        {
            wideTotal[i] += wideRow[i] * by;
        }

        for (var i = wideTotal.Length * Vector<float>.Count; i < total.Length; i++)
        {
            total[i] += row[i] * factor;
        }
    }

    private static void Store(ReadOnlySpan<Vector4> line, Span<byte> bytes, int channels, bool alpha)
    {
        var most = new Vector4(255);
        var half = new Vector4(0.5f);
        for (int x = 0, at = 0; x < line.Length; x++, at += channels)
        {
            var pixel = line[x];
            if (alpha)
            {
                var strength = pixel.W;
                pixel = strength > 0.5f ? pixel * (255 / strength) : Vector4.Zero;
                pixel.W = strength;
            }

            var whole = Vector128.ConvertToInt32((Vector4.Clamp(pixel, Vector4.Zero, most) + half).AsVector128());
            var small = Vector128.Narrow(Vector128.Narrow(whole, whole).AsUInt16(), Vector128<ushort>.Zero).AsUInt32().ToScalar();
            if (channels == 4 || (channels == 3 && at + 4 <= bytes.Length))
            {
                // With three values the fourth is overwritten by the next pixel.
                BinaryPrimitives.WriteUInt32LittleEndian(bytes[at..], small);
                continue;
            }

            bytes[at] = (byte)small;
            if (channels == 2)
            {
                bytes[at + 1] = (byte)(small >> 24);
            }
            else if (channels == 3)
            {
                bytes[at + 1] = (byte)(small >> 8);
                bytes[at + 2] = (byte)(small >> 16);
            }
        }
    }

    /// <summary>For each new pixel: which old ones it is made of, and how much of each.</summary>
    private sealed class Weights
    {
        public Weights(int from, int to)
        {
            var step = (double)from / to;
            var stretch = Math.Max(1, step);
            var lanczos = step >= 1;
            var reach = (lanczos ? 3 : 2) * stretch;
            Count = Math.Min(from, (int)Math.Ceiling(reach * 2) + 1);
            First = new int[to];
            Values = new float[to * Count];
            for (var i = 0; i < to; i++)
            {
                var middle = ((i + 0.5) * step) - 0.5;
                var start = (int)Math.Ceiling(middle - reach);
                First[i] = Math.Clamp(start, 0, from - Count);
                var values = Values.AsSpan(i * Count, Count);
                var sum = 0.0;
                for (var at = Math.Max(0, start); at <= Math.Min(from - 1, middle + reach); at++)
                {
                    var weight = lanczos ? Lanczos((at - middle) / stretch) : Mitchell(at - middle);
                    values[at - First[i]] = (float)weight;
                    sum += weight;
                }

                foreach (ref var value in values)
                {
                    value /= (float)sum;
                }
            }
        }

        public int Count { get; }

        public int[] First { get; }

        public float[] Values { get; }

        private static double Lanczos(double x)
        {
            x = Math.Abs(x) * Math.PI;
            return x < 1e-9 ? 1 : x >= 3 * Math.PI ? 0 : 3 * Math.Sin(x) * Math.Sin(x / 3) / (x * x);
        }

        private static double Mitchell(double x)
        {
            x = Math.Abs(x);
            return x < 1 ? ((7 * x * x * x) - (12 * x * x) + (16.0 / 3)) / 6
                : x < 2 ? ((-7.0 / 3 * x * x * x) + (12 * x * x) - (20 * x) + (32.0 / 3)) / 6
                : 0;
        }
    }
}
