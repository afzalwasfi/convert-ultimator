using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using ConvertUltimator.Core.Converters.Documents.Office;
using ConvertUltimator.Core.Formats;
using ImageMagick;

namespace ConvertUltimator.Core.Converters.Documents;

/// <summary>
/// Makes office files and e-books smaller: their pictures are saved again in the same format under the same name, so
/// nothing that points at them has to change, and everything is packed as tightly as it goes.
/// </summary>
internal static class PackageCompressor
{
    /// <summary>Sharp enough for a full screen or an A4 print.</summary>
    private const int UsualSide = 1920;

    private const int SmallPicture = 10 * 1024;
    private const long MostPixels = 100_000_000;

    private readonly record struct Effort(int Quality, int LongestSide);

    /// <summary>Tried one after the other until the file is as small as asked.</summary>
    private static readonly Effort[] Steps = [new(80, UsualSide), new(65, 1600), new(50, 1280), new(35, 1024), new(25, 640)];

    public static ConversionOutput Compress(string input, string output, FileFormat format, ConvertOptions options, IAppLog log, IProgress<double> progress, CancellationToken ct)
    {
        if (PasswordCheck.IsLocked(input))
        {
            throw new ConversionException(PasswordCheck.Message);
        }

        Images.MagickSetup.Ensure();
        using var source = new ZipGuard(input);

        // Changing one byte would break a signature.
        var signed = source.Names.Any(n => n.StartsWith("_xmlsignatures/", StringComparison.OrdinalIgnoreCase) || n.Equals("META-INF/documentsignatures.xml", StringComparison.OrdinalIgnoreCase));
        var pictures = signed ? [] : source.Names.Where(n => Path.GetExtension(n).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png").ToDictionary(n => n, source.Bytes);
        var quality = Math.Clamp(options.Quality ?? Steps[0].Quality, 1, 100);
        Effort[] steps = options.TargetBytes is not null ? Steps
            : options.Compress ? [new Effort(quality, quality > 90 ? int.MaxValue : UsualSide)]
            : [new Effort(95, int.MaxValue)];
        for (var i = 0; ;)
        {
            var step = i;
            var smaller = Shrink(pictures, steps[i], options.RemoveMetadata, log, new Part(p => progress.Report((step + (p * 0.9)) / steps.Length)), ct);
            Pack(source, output, format, smaller, options.RemoveMetadata && !signed, ct);
            var bytes = new FileInfo(output).Length;
            if (i == steps.Length - 1 || bytes <= options.TargetBytes)
            {
                return new ConversionOutput([output], signed ? "It is digitally signed, so its contents were left as they are."
                    : bytes > options.TargetBytes ? "It could not be made as small as you asked." : null);
            }

            // Far off: the next step won't be enough either.
            i = Math.Min(steps.Length - 1, bytes > options.TargetBytes * 3 ? i + 2 : i + 1);
        }
    }

    private static ConcurrentDictionary<string, byte[]> Shrink(Dictionary<string, byte[]> pictures, Effort effort, bool clean, IAppLog log, IProgress<double> progress, CancellationToken ct)
    {
        var result = new ConcurrentDictionary<string, byte[]>();
        var done = 0;
        Parallel.ForEach(pictures, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 4) }, picture =>
        {
            try
            {
                if ((clean || picture.Value.Length > SmallPicture) && Shrink(picture.Value, effort, clean) is { } smaller)
                {
                    result[picture.Key] = smaller;
                }
            }
            catch (MagickException ex)
            {
                // One odd picture stays as it is.
                log.Warn($"{picture.Key}: {ex.Message}");
            }

            progress.Report((double)Interlocked.Increment(ref done) / pictures.Count);
        });
        return result;
    }

    /// <returns>Null to keep the picture as it is.</returns>
    private static byte[]? Shrink(byte[] bytes, Effort effort, bool clean)
    {
        if (TextFiles.Pictures.Format(bytes) is not (MagickFormat.Jpeg or MagickFormat.Png) || TextFiles.Pictures.Format(bytes) is not { } format)
        {
            return null;
        }

        var settings = new MagickReadSettings { Format = format };
        var info = new MagickImageInfo(bytes, settings);
        if ((long)info.Width * info.Height > MostPixels)
        {
            return null;
        }

        using var image = new MagickImage(bytes, settings);

        // Office shows a turned photo as it is stored; without the mark other programs would see it differently.
        if (image.Orientation is not (Orientation.Undefined or Orientation.TopLeft) || image.ColorSpace == ColorSpace.CMYK)
        {
            return null;
        }

        var hadDetails = image.HasProfile("exif") || image.HasProfile("xmp") || image.HasProfile("iptc");
        var colours = image.GetColorProfile();
        image.Strip();
        if (colours is not null)
        {
            image.SetProfile(colours);
        }

        var longest = (int)Math.Max(image.Width, image.Height);
        if (longest > effort.LongestSide)
        {
            image.Resize(new MagickGeometry((uint)effort.LongestSide, (uint)effort.LongestSide));
        }

        byte[] result;
        if (format == MagickFormat.Jpeg)
        {
            // Saving at a higher quality than it has only makes it larger.
            image.Quality = Math.Min((uint)effort.Quality, image.Quality is 0 or > 100 ? 100 : image.Quality);
            image.Settings.Interlace = Interlace.Jpeg;
            result = image.ToByteArray(MagickFormat.Jpeg);
        }
        else
        {
            var colors = effort.Quality > 35 ? 256u : 64u;
            if (effort.Quality <= 90 && (effort.Quality <= 35 || LooksTheSame(image, colors, 0.0005 + ((100 - effort.Quality) / 100_000d))))
            {
                image.Quantize(new QuantizeSettings { Colors = colors, DitherMethod = DitherMethod.FloydSteinberg });
                result = image.ToByteArray(MagickFormat.Png8);
            }
            else
            {
                image.Quality = 75;
                result = image.ToByteArray(MagickFormat.Png);
            }
        }

        return result.Length < bytes.Length || (clean && hadDetails) ? result : null;
    }

    /// <summary>A few colours are enough for most screenshots and drawings. A small copy tells in a fraction of the time.</summary>
    private static bool LooksTheSame(MagickImage image, uint colors, double most)
    {
        using var small = image.Clone();
        if (small.Width > 300 || small.Height > 300)
        {
            small.Sample(300, 300);
        }

        return small.Quantize(new QuantizeSettings { Colors = colors, DitherMethod = DitherMethod.No, MeasureErrors = true })?.NormalizedMeanError < most;
    }

    private static void Pack(ZipGuard source, string output, FileFormat format, ConcurrentDictionary<string, byte[]> smaller, bool clean, CancellationToken ct)
    {
        using var file = File.Create(output);
        using var zip = new ZipArchive(file, ZipArchiveMode.Create);

        // OpenDocument files and e-books are recognised by this part, which has to be first and not compressed.
        foreach (var name in source.Names.OrderBy(n => n == "mimetype" ? 0 : 1).Where(n => !n.EndsWith('/')))
        {
            ct.ThrowIfCancellationRequested();
            var picture = smaller.GetValueOrDefault(name);
            var packed = Path.GetExtension(name).ToLowerInvariant() is ".jpg" or ".jpeg" or ".mp4" or ".m4a" or ".mp3" or ".zip";
            using var part = zip.CreateEntry(name, name == "mimetype" || packed ? CompressionLevel.NoCompression : CompressionLevel.SmallestSize).Open();
            if (picture is not null)
            {
                part.Write(picture);
            }
            else if (clean && format.Id != "epub" && Cleaned(source, name) is { } text)
            {
                part.Write(Encoding.UTF8.GetBytes(text));
            }
            else
            {
                using var original = source.Open(name);
                original.CopyTo(part);
            }
        }
    }

    /// <summary>The document's details without the names of people and companies, or null when this isn't that part.</summary>
    private static string? Cleaned(ZipGuard source, string name)
    {
        if (name.ToLowerInvariant() is not ("docprops/core.xml" or "docprops/app.xml" or "docprops/custom.xml" or "meta.xml") || source.Xml(name) is not { Root: { } root } xml)
        {
            return null;
        }

        root.Descendants().Where(e => e.Name.LocalName is "creator" or "lastModifiedBy" or "lastPrinted" or "keywords" or "description" or "subject" or "category" or "title" or "contentStatus" or "revision"
            or "Company" or "Manager" or "Template" or "TotalTime" or "HyperlinkBase" or "property"
            or "initial-creator" or "printed-by" or "print-date" or "keyword" or "user-defined" or "editing-duration" or "editing-cycles" or "template").ToList().ForEach(e => e.Remove());
        return "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n" + new XDocument(xml.Root).ToString(SaveOptions.DisableFormatting);
    }

    private sealed class Part(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
