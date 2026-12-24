using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using ImageMagick;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;
using UglyToad.PdfPig.Content;

namespace ConvertUltimator.Core.Converters.Documents.Pdf;

/// <summary>PDF to PDF: smaller, joined, or without details about the author. Text stays text.</summary>
internal static class PdfShrinker
{
    private const string Protected = "This PDF is protected against changes. Save a copy without the protection and try again.";
    private const long MaxStream = 256L * 1024 * 1024;
    private const long MaxImagePixels = 100_000_000;

    /// <summary>From good to small, tried in turn when a size was asked for.</summary>
    private static readonly (int Quality, int Dpi)[] Steps = [(82, 200), (75, 150), (62, 120), (48, 96), (32, 72)];

    public static async Task<ConversionOutput> ConvertAsync(ConversionRequest request, IProgress<double> progress, CancellationToken ct) =>
        await Task.Run(() => Convert(request, progress, ct), ct).WaitAsync(ct).ConfigureAwait(false);

    private static ConversionOutput Convert(ConversionRequest request, IProgress<double> progress, CancellationToken ct)
    {
        var options = request.Options;
        var source = request.Input;
        if (request.Inputs.Count > 1)
        {
            source = Path.Combine(request.WorkFolder, "joined.pdf");
            Join(request.Inputs, source, progress, ct);
        }

        var shrink = options.Compress || options.TargetBytes is not null;
        if (!shrink)
        {
            Save(source, request.Output, options.RemoveMetadata, null, null, _ => { }, ct);
            return new ConversionOutput([request.Output]);
        }

        var sizes = PrintedSizes(source, ct);
        if (options.TargetBytes is not { } target)
        {
            var quality = Math.Clamp(options.Quality ?? 75, 1, 100);
            Save(source, request.Output, options.RemoveMetadata, (quality, quality >= 80 ? 220 : quality >= 50 ? 150 : 100), sizes, p => progress.Report(0.5 + (p / 2)), ct);
            return new ConversionOutput([request.Output]);
        }

        for (var i = 0; i < Steps.Length; i++)
        {
            var step = i;
            Save(source, request.Output, options.RemoveMetadata, Steps[i], sizes, p => progress.Report((step + p) / Steps.Length), ct);
            if (new FileInfo(request.Output).Length <= target)
            {
                return new ConversionOutput([request.Output]);
            }
        }

        return new ConversionOutput([request.Output], "This is as small as it gets without losing pages or text.");
    }

    private static PdfDocument Open(string path, PdfDocumentOpenMode mode)
    {
        PdfDocument document;
        try
        {
            document = PdfReader.Open(path, mode);
        }
        catch (Exception ex) when (ex is not (IOException or UnauthorizedAccessException or OutOfMemoryException))
        {
            var password = ex is PdfReaderException && ex.Message.Contains("password", StringComparison.OrdinalIgnoreCase);
            throw new ConversionException(password ? PdfSource.PasswordNeeded : PdfSource.Damaged, ex);
        }

        // Its owner locked it, and the lock would be gone from the new file.
        if (document.SecuritySettings.IsEncrypted)
        {
            document.Dispose();
            throw new ConversionException(Protected);
        }

        PdfSource.CheckPages(document.PageCount);
        return document;
    }

    private static void Join(IReadOnlyList<string> inputs, string output, IProgress<double> progress, CancellationToken ct)
    {
        using var result = new PdfDocument();
        for (var i = 0; i < inputs.Count; i++)
        {
            using var part = Open(inputs[i], PdfDocumentOpenMode.Import);
            PdfSource.CheckPages(result.PageCount + part.PageCount);
            for (var p = 0; p < part.PageCount; p++)
            {
                ct.ThrowIfCancellationRequested();
                result.AddPage(part.Pages[p]);
            }

            if (i == 0 && part.Info.Title is { Length: > 0 } title)
            {
                result.Info.Title = title;
            }

            progress.Report(0.5 * (i + 1) / inputs.Count);
        }

        result.Save(output);
    }

    private static void Save(string source, string output, bool clean, (int Quality, int Dpi)? shrink, IReadOnlyDictionary<(int, int), (double Width, double Height)>? sizes, Action<double> report, CancellationToken ct)
    {
        using var document = Open(source, PdfDocumentOpenMode.Modify);
        document.Options.CompressContentStreams = true;
        document.Options.FlateEncodeMode = PdfFlateEncodeMode.BestCompression;
        if (clean)
        {
            Clean(document);
        }

        if (shrink is { } how)
        {
            Shrink(document, how.Quality, how.Dpi, sizes!, report, ct);
            Share(document);
        }

        ct.ThrowIfCancellationRequested();
        document.Save(output);
    }

    /// <summary>Removes who, when and with what; also from pictures.</summary>
    private static void Clean(PdfDocument document)
    {
        document.Info.Elements.Clear();
        foreach (var item in document.Internals.GetAllObjects())
        {
            if (item is not PdfDictionary dictionary)
            {
                continue;
            }

            dictionary.Elements.Remove("/Metadata");
            dictionary.Elements.Remove("/PieceInfo");
            dictionary.Elements.Remove("/LastModified");
            if (dictionary.Elements.GetName("/Subtype") == "/Image" && FilterOf(dictionary) == "/DCTDecode" && dictionary.Stream?.Value is { } jpeg)
            {
                dictionary.Stream.Value = WithoutDetails(jpeg);
            }
        }
    }

    /// <summary>Leaves out the EXIF, XMP and comment parts of a JPEG without touching the picture.</summary>
    internal static byte[] WithoutDetails(byte[] jpeg)
    {
        if (jpeg.Length < 4 || jpeg[0] != 0xFF || jpeg[1] != 0xD8)
        {
            return jpeg;
        }

        using var result = new MemoryStream(jpeg.Length);
        result.Write(jpeg, 0, 2);
        var at = 2;
        while (at + 4 <= jpeg.Length && jpeg[at] == 0xFF && jpeg[at + 1] != 0xDA)
        {
            var marker = jpeg[at + 1];
            if (marker == 0xFF)
            {
                at++;
                continue;
            }

            var length = 2 + ((jpeg[at + 2] << 8) | jpeg[at + 3]);
            if (at + length > jpeg.Length)
            {
                return jpeg;
            }

            if (marker is not (0xE1 or 0xED or 0xFE))
            {
                result.Write(jpeg, at, length);
            }

            at += length;
        }

        result.Write(jpeg, at, jpeg.Length - at);
        return result.ToArray();
    }

    private static string? FilterOf(PdfDictionary dictionary) => dictionary.Elements.GetValue("/Filter") switch
    {
        PdfName name => name.Value,
        PdfArray { Elements.Count: 1 } array => array.Elements.GetName(0),
        null => string.Empty,
        _ => null,
    };

    /// <summary>How large every picture is printed, so none keeps more detail than can be seen.</summary>
    private static Dictionary<(int, int), (double Width, double Height)> PrintedSizes(string path, CancellationToken ct)
    {
        var bytes = File.ReadAllBytes(path);
        var sizes = new ConcurrentDictionary<(int, int), (double Width, double Height)>();
        int pages;
        using (var document = PdfSource.Guard(() => PdfSource.Open(bytes)))
        {
            pages = document.NumberOfPages;
        }

        var next = 0;
        Parallel.For(0, Math.Clamp(Math.Min(pages / 4, Environment.ProcessorCount - 1), 1, 6), new ParallelOptions { CancellationToken = ct }, _ =>
        {
            using var document = PdfSource.Open(bytes);
            for (var p = Interlocked.Increment(ref next); p <= pages; p = Interlocked.Increment(ref next))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    foreach (var image in document.GetPage(p).GetImages())
                    {
                        Note(image);
                    }
                }
                catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
                {
                    // Pictures of a page that can't be read keep their size.
                }
            }
        });
        return new Dictionary<(int, int), (double, double)>(sizes);

        void Note(IPdfImage image) => sizes.AddOrUpdate((image.WidthInSamples, image.HeightInSamples), _ => (image.BoundingBox.Width, image.BoundingBox.Height), (_, old) => (Math.Max(old.Width, image.BoundingBox.Width), Math.Max(old.Height, image.BoundingBox.Height)));
    }

    private static void Shrink(PdfDocument document, int quality, int dpi, IReadOnlyDictionary<(int, int), (double Width, double Height)> sizes, Action<double> report, CancellationToken ct)
    {
        var work = document.Internals.GetAllObjects().OfType<PdfDictionary>().Where(d => d.Stream is { Length: > 0 }).ToList();
        var done = 0;
        var results = new ConcurrentBag<(PdfDictionary Target, byte[] Data, Picture? Image)>();
        Parallel.ForEach(work, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount - 1, 1, 6) }, dictionary =>
        {
            try
            {
                if (dictionary.Elements.GetName("/Subtype") == "/Image" && Repack(dictionary, quality, dpi, sizes) is { } picture)
                {
                    results.Add((dictionary, picture.Data, picture));
                }
                else if (Deflate(dictionary) is { } smaller)
                {
                    results.Add((dictionary, smaller, null));
                }
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
            {
                // What can't be read stays as it is.
            }

            report((double)Interlocked.Increment(ref done) / work.Count);
        });

        foreach (var (target, data, image) in results)
        {
            target.Stream.Value = data;
            target.Elements.SetInteger("/Length", data.Length);
            target.Elements.SetName("/Filter", image is null ? "/FlateDecode" : "/DCTDecode");
            if (image is { } picture)
            {
                target.Elements.Remove("/DecodeParms");
                target.Elements.SetInteger("/Width", picture.Width);
                target.Elements.SetInteger("/Height", picture.Height);
                target.Elements.SetInteger("/BitsPerComponent", 8);
            }
        }
    }

    private readonly record struct Picture(byte[] Data, int Width, int Height);

    private static Picture? Repack(PdfDictionary image, int quality, int dpi, IReadOnlyDictionary<(int, int), (double Width, double Height)> sizes)
    {
        var elements = image.Elements;
        var (width, height) = (elements.GetInteger("/Width"), elements.GetInteger("/Height"));
        if (width < 32 || height < 32 || (long)width * height > MaxImagePixels || elements.GetBoolean("/ImageMask") || elements.ContainsKey("/Decode") || elements.ContainsKey("/Mask") || elements.GetInteger("/BitsPerComponent") != 8)
        {
            return null;
        }

        var raw = image.Stream.Value;
        var filter = FilterOf(image);
        int channels;
        using var picture = new MagickImage();
        if (filter == "/DCTDecode")
        {
            if (JpegInfo.Read(raw) is not { Components: 1 or 3 } info || info.Width != width || info.Height != height)
            {
                return null;
            }

            channels = info.Components;
            picture.Read(raw, MagickFormat.Jpeg);
        }
        else if (filter is "/FlateDecode" or "")
        {
            channels = Channels(image);
            if (channels == 0 || Pixels(image, raw, filter, width, height, channels) is not { } pixels)
            {
                return null;
            }

            picture.ReadPixels(pixels, new PixelReadSettings((uint)width, (uint)height, StorageType.Char, channels == 1 ? "R" : "RGB"));
        }
        else
        {
            return null;
        }

        var scale = 1.0;
        if (sizes.TryGetValue((width, height), out var printed) && printed is { Width: > 1, Height: > 1 })
        {
            // A little more than needed is not worth another loss of sharpness.
            var wanted = Math.Max(printed.Width / 72 * dpi / width, printed.Height / 72 * dpi / height);
            scale = wanted < 0.85 ? wanted : 1;
        }

        if (scale < 1)
        {
            picture.Resize(new MagickGeometry((uint)Math.Max(1, Math.Round(width * scale)), (uint)Math.Max(1, Math.Round(height * scale))) { IgnoreAspectRatio = true });
        }

        picture.Strip();
        picture.Quality = (uint)quality;

        // The colours stay described by the PDF, so there must be as many values for a pixel as before.
        picture.ColorType = channels == 1 ? ColorType.Grayscale : ColorType.TrueColor;
        var data = picture.ToByteArray(MagickFormat.Jpeg);
        return data.Length < 0.9 * raw.Length && JpegInfo.Read(data) is { } made && made.Components == channels ? new Picture(data, made.Width, made.Height) : null;
    }

    private static int Channels(PdfDictionary image)
    {
        var space = image.Elements.GetValue("/ColorSpace");
        if (space is PdfReference { Value: { } value })
        {
            space = value;
        }

        if (space is PdfArray { Elements.Count: 2 } array && array.Elements.GetName(0) == "/ICCBased")
        {
            var n = array.Elements.GetDictionary(1)?.Elements.GetInteger("/N");
            return n is 1 or 3 ? n.Value : 0;
        }

        return (space as PdfName)?.Value switch { "/DeviceRGB" => 3, "/DeviceGray" => 1, _ => 0 };
    }

    private static byte[]? Pixels(PdfDictionary image, byte[] raw, string filter, int width, int height, int channels)
    {
        var data = filter.Length == 0 ? raw : Inflate(raw);
        var line = width * channels;
        if (data is null || data.Length < (long)line * height)
        {
            return null;
        }

        var predictor = image.Elements.GetDictionary("/DecodeParms")?.Elements.GetInteger("/Predictor") ?? 1;
        if (predictor < 2)
        {
            return data.Length == line * height ? data : data[..(line * height)];
        }

        if (predictor < 10 || data.Length < (long)(line + 1) * height)
        {
            return null;
        }

        // Every line was stored as the difference from its neighbours, the way PNG does it.
        var result = new byte[line * height];
        for (var y = 0; y < height; y++)
        {
            var kind = data[y * (line + 1)];
            for (var x = 0; x < line; x++)
            {
                var a = x >= channels ? result[(y * line) + x - channels] : 0;
                var b = y > 0 ? result[((y - 1) * line) + x] : 0;
                var c = x >= channels && y > 0 ? result[((y - 1) * line) + x - channels] : 0;
                var guess = kind switch { 1 => a, 2 => b, 3 => (a + b) / 2, 4 => Paeth(a, b, c), _ => 0 };
                result[(y * line) + x] = (byte)(data[(y * (line + 1)) + 1 + x] + guess);
            }
        }

        return result;

        static int Paeth(int a, int b, int c)
        {
            var (pa, pb, pc) = (Math.Abs(b - c), Math.Abs(a - c), Math.Abs(a + b - (2 * c)));
            return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
        }
    }

    /// <summary>Null when it is broken or grows without end.</summary>
    private static byte[]? Inflate(byte[] data)
    {
        using var source = new ZLibStream(new MemoryStream(data, writable: false), CompressionMode.Decompress);
        using var result = new MemoryStream();
        var buffer = new byte[81_920];
        for (int read; (read = source.Read(buffer)) > 0;)
        {
            result.Write(buffer, 0, read);
            if (result.Length > MaxStream)
            {
                return null;
            }
        }

        return result.ToArray();
    }

    /// <summary>Packs text and fonts as tightly as possible; many programs don't bother.</summary>
    private static byte[]? Deflate(PdfDictionary dictionary)
    {
        var raw = dictionary.Stream.Value;
        var filter = FilterOf(dictionary);
        if (raw.Length < 64 || filter is not ("" or "/FlateDecode") || dictionary.Elements.GetName("/Type") is "/Metadata" or "/XRef" or "/ObjStm")
        {
            return null;
        }

        if ((filter.Length == 0 ? raw : Inflate(raw)) is not { } plain)
        {
            return null;
        }

        using var result = new MemoryStream();
        using (var packer = new ZLibStream(result, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            packer.Write(plain);
        }

        return result.Length < 0.98 * raw.Length ? result.ToArray() : null;
    }

    /// <summary>Joined files often bring the same font or logo again and again; one copy is enough.</summary>
    private static void Share(PdfDocument document)
    {
        var first = new Dictionary<string, PdfReference>(StringComparer.Ordinal);
        var same = new Dictionary<PdfReference, PdfReference>();
        var objects = document.Internals.GetAllObjects();
        foreach (var item in objects)
        {
            if (item is PdfDictionary { Stream: { Length: > 256 } stream, Reference: { } reference } dictionary && item is not PdfPage)
            {
                var key = System.Convert.ToHexString(SHA256.HashData(stream.Value)) + string.Join(' ', dictionary.Elements.Where(e => e.Key != "/Length").OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => e.Key + "=" + e.Value));
                if (!first.TryAdd(key, reference))
                {
                    same[reference] = first[key];
                }
            }
        }

        if (same.Count == 0)
        {
            return;
        }

        foreach (var item in objects)
        {
            Point(item, 0);
        }

        void Point(PdfItem? item, int depth)
        {
            if (depth > 50)
            {
                return;
            }

            switch (item)
            {
                case PdfDictionary dictionary:
                    foreach (var key in dictionary.Elements.Keys.ToList())
                    {
                        if (dictionary.Elements[key] is PdfReference reference)
                        {
                            if (same.TryGetValue(reference, out var other))
                            {
                                dictionary.Elements[key] = other;
                            }
                        }
                        else
                        {
                            Point(dictionary.Elements[key], depth + 1);
                        }
                    }

                    break;
                case PdfArray array:
                    for (var i = 0; i < array.Elements.Count; i++)
                    {
                        if (array.Elements[i] is PdfReference reference)
                        {
                            if (same.TryGetValue(reference, out var other))
                            {
                                array.Elements[i] = other;
                            }
                        }
                        else
                        {
                            Point(array.Elements[i], depth + 1);
                        }
                    }

                    break;
            }
        }
    }
}
