using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using ImageMagick;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Tokens;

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
        var shrink = options.Compress || options.TargetBytes is not null;
        var parts = request.Inputs.Count;
        var files = new PdfObjects();
        var sizes = new ConcurrentDictionary<(int, int), (double Width, double Height)>();
        var catalogs = new List<DictionaryToken>();
        var pages = 0;
        for (var i = 0; i < parts; i++)
        {
            ct.ThrowIfCancellationRequested();
            var bytes = PdfSource.ReadFile(request.Inputs[i]);
            PdfSource.Guard(() =>
            {
                using var document = PdfSource.Open(bytes);

                // Its owner locked it, and the lock would be gone from the new file.
                if (document.IsEncrypted)
                {
                    throw new ConversionException(Protected);
                }

                PdfSource.CheckPages(pages += document.NumberOfPages);
                var (catalog, info) = files.Add(document, ct);
                catalogs.Add(catalog);
                if (i == 0 && info is not null && !options.RemoveMetadata)
                {
                    // A joined file only takes the title along; the rest was about the first part.
                    files.Info = parts == 1 ? info : info.Data.TryGetValue("Title", out var title) ? DictionaryToken.Empty.With("Title", title) : null;
                }

                if (shrink)
                {
                    PrintedSizes(bytes, document.NumberOfPages, sizes, ct);
                }

                return true;
            });
            progress.Report(0.4 * (i + 1) / parts);
        }

        files.Catalog = parts == 1 ? catalogs[0] : Join(files, catalogs, pages);
        if (options.RemoveMetadata)
        {
            Clean(files);
        }

        if (!shrink)
        {
            files.Save(request.Output, ct);
            return new ConversionOutput([request.Output]);
        }

        files.Catalog = files.Catalog.Without("PieceInfo");
        var whole = files.Items.ToList();
        if (options.TargetBytes is not { } target)
        {
            var quality = Math.Clamp(options.Quality ?? 75, 1, 100);
            Shrink(files, whole, quality, quality >= 80 ? 220 : quality >= 50 ? 150 : 100, sizes, p => progress.Report(0.4 + (p * 0.5)), ct);
            files.Save(request.Output, ct);
            return new ConversionOutput([request.Output]);
        }

        for (var i = 0; i < Steps.Length; i++)
        {
            var step = i;
            Shrink(files, whole, Steps[i].Quality, Steps[i].Dpi, sizes, p => progress.Report(0.4 + (0.6 * (step + p) / Steps.Length)), ct);
            files.Save(request.Output, ct);
            if (new FileInfo(request.Output).Length <= target)
            {
                return new ConversionOutput([request.Output]);
            }
        }

        return new ConversionOutput([request.Output], "This is as small as it gets without losing pages or text.");
    }

    /// <summary>One tree of pages with the trees of all files as branches, so what a page inherits stays the same.</summary>
    private static DictionaryToken Join(PdfObjects files, List<DictionaryToken> catalogs, int count)
    {
        var root = files.Append(NullToken.Instance);
        var branches = new List<IToken>();
        var fields = new List<IToken>();
        var forms = DictionaryToken.Empty;
        foreach (var catalog in catalogs)
        {
            if (catalog.Data.GetValueOrDefault("Pages") is not IndirectReferenceToken branch || files.Resolve(branch) is not DictionaryToken tree)
            {
                throw new ConversionException(PdfSource.Damaged);
            }

            files.Items[(int)branch.Data.ObjectNumber - 1] = tree.With("Parent", root);
            branches.Add(branch);
            if (files.Get(catalog, "AcroForm") is DictionaryToken form)
            {
                fields.AddRange((files.Get(form, "Fields") as ArrayToken)?.Data ?? []);
                forms = form.Data.Where(e => e.Key is not ("Fields" or "XFA")).Aggregate(forms, (all, e) => all.Data.ContainsKey(e.Key) ? all : all.With(e.Key, e.Value));
            }
        }

        files.Items[(int)root.Data.ObjectNumber - 1] = DictionaryToken.Empty.With("Type", NameToken.Create("Pages")).With("Kids", new ArrayToken(branches)).With("Count", new NumericToken(count));
        var result = DictionaryToken.Empty.With("Type", NameToken.Create("Catalog")).With("Pages", root);
        return fields.Count == 0 ? result : result.With("AcroForm", forms.With("Fields", new ArrayToken(fields)));
    }

    /// <summary>Removes who, when and with what; also from pictures.</summary>
    private static void Clean(PdfObjects files)
    {
        files.Info = null;
        files.Catalog = Cleaned(files.Catalog);
        for (var i = 0; i < files.Items.Count; i++)
        {
            files.Items[i] = files.Items[i] switch
            {
                DictionaryToken dictionary => Cleaned(dictionary),
                StreamToken stream => new StreamToken(Cleaned(stream.StreamDictionary), files.Name(stream.StreamDictionary, "Subtype") == "Image" && FilterOf(files, stream.StreamDictionary) == "DCTDecode" ? WithoutDetails(stream.Data.ToArray()) : stream.Data),
                var other => other,
            };
        }

        static DictionaryToken Cleaned(DictionaryToken dictionary) => dictionary.Without("Metadata").Without("PieceInfo").Without("LastModified");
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

    /// <summary>Null when there is more than one.</summary>
    private static string? FilterOf(PdfObjects files, DictionaryToken dictionary) => files.Get(dictionary, "Filter") switch
    {
        NameToken name => name.Data,
        ArrayToken { Data.Count: 0 } or null => string.Empty,
        ArrayToken { Data.Count: 1 } array => (files.Resolve(array.Data[0]) as NameToken)?.Data,
        _ => null,
    };

    /// <summary>How large every picture is printed, so none keeps more detail than can be seen.</summary>
    private static void PrintedSizes(byte[] bytes, int pages, ConcurrentDictionary<(int, int), (double Width, double Height)> sizes, CancellationToken ct)
    {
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

        void Note(IPdfImage image) => sizes.AddOrUpdate((image.WidthInSamples, image.HeightInSamples), _ => (image.BoundingBox.Width, image.BoundingBox.Height), (_, old) => (Math.Max(old.Width, image.BoundingBox.Width), Math.Max(old.Height, image.BoundingBox.Height)));
    }

    /// <param name="whole">The objects as they were, so that every try starts from the best quality.</param>
    private static void Shrink(PdfObjects files, List<IToken> whole, int quality, int dpi, ConcurrentDictionary<(int, int), (double Width, double Height)> sizes, Action<double> report, CancellationToken ct)
    {
        var done = 0;
        var result = new IToken[whole.Count];
        for (var i = 0; i < whole.Count; i++)
        {
            files.Items[i] = whole[i];
        }

        Parallel.For(0, whole.Count, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount - 1, 1, 6) }, i =>
        {
            result[i] = whole[i] switch
            {
                StreamToken stream => Smaller(files, stream, quality, dpi, sizes),
                DictionaryToken dictionary => dictionary.Without("PieceInfo").Without("Thumb"),
                var other => other,
            };
            report((double)Interlocked.Increment(ref done) / whole.Count);
        });

        for (var i = 0; i < result.Length; i++)
        {
            files.Items[i] = result[i];
        }

        Share(files);
    }

    private static StreamToken Smaller(PdfObjects files, StreamToken stream, int quality, int dpi, ConcurrentDictionary<(int, int), (double Width, double Height)> sizes)
    {
        var dictionary = stream.StreamDictionary;
        try
        {
            if (files.Name(dictionary, "Subtype") == "Image" && Repack(files, stream, quality, dpi, sizes) is { } picture)
            {
                return new StreamToken(
                    dictionary.Without("DecodeParms")
                        .With("Filter", NameToken.Create("DCTDecode"))
                        .With("Width", new NumericToken(picture.Width))
                        .With("Height", new NumericToken(picture.Height))
                        .With("BitsPerComponent", new NumericToken(8)),
                    picture.Data);
            }

            if (Deflate(files, stream) is { } smaller)
            {
                return new StreamToken(dictionary.With("Filter", NameToken.Create("FlateDecode")), smaller);
            }
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            // What can't be read stays as it is.
        }

        return stream;
    }

    private readonly record struct Picture(byte[] Data, int Width, int Height);

    private static Picture? Repack(PdfObjects files, StreamToken image, int quality, int dpi, ConcurrentDictionary<(int, int), (double Width, double Height)> sizes)
    {
        var about = image.StreamDictionary;
        var (width, height) = (files.Number(about, "Width"), files.Number(about, "Height"));
        if (width < 32 || height < 32 || (long)width * height > MaxImagePixels || about.Data.ContainsKey("ImageMask") || about.Data.ContainsKey("Decode") || about.Data.ContainsKey("Mask") || files.Number(about, "BitsPerComponent") != 8)
        {
            return null;
        }

        var raw = image.Data.ToArray();
        var filter = FilterOf(files, about);
        int channels;
        Images.MagickSetup.Ensure();
        using var picture = new MagickImage();
        if (filter == "DCTDecode")
        {
            if (JpegInfo.Read(raw) is not { Components: 1 or 3 } info || info.Width != width || info.Height != height)
            {
                return null;
            }

            channels = info.Components;
            picture.Read(raw, MagickFormat.Jpeg);
        }
        else if (filter is "FlateDecode" or "")
        {
            channels = Channels(files, about);
            if (channels == 0 || Pixels(files, about, raw, filter, width, height, channels) is not { } pixels)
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

    private static int Channels(PdfObjects files, DictionaryToken image) => files.Get(image, "ColorSpace") switch
    {
        ArrayToken { Data.Count: 2 } array when files.Resolve(array.Data[0]) is NameToken { Data: "ICCBased" } && files.Resolve(array.Data[1]) is StreamToken profile => files.Number(profile.StreamDictionary, "N") is var n && n is 1 or 3 ? n : 0,
        NameToken { Data: "DeviceRGB" } => 3,
        NameToken { Data: "DeviceGray" } => 1,
        _ => 0,
    };

    private static byte[]? Pixels(PdfObjects files, DictionaryToken image, byte[] raw, string filter, int width, int height, int channels)
    {
        var data = filter.Length == 0 ? raw : Inflate(raw);
        var line = width * channels;
        if (data is null || data.Length < (long)line * height)
        {
            return null;
        }

        var how = files.Get(image, "DecodeParms");
        how = how is ArrayToken { Data.Count: 1 } list ? files.Resolve(list.Data[0]) : how;
        var predictor = how is DictionaryToken parameters ? files.Number(parameters, "Predictor", 1) : 1;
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
    private static byte[]? Deflate(PdfObjects files, StreamToken stream)
    {
        var raw = stream.Data.ToArray();
        var filter = FilterOf(files, stream.StreamDictionary);
        if (raw.Length < 64 || filter is not ("" or "FlateDecode") || files.Name(stream.StreamDictionary, "Type") == "Metadata")
        {
            return null;
        }

        return (filter.Length == 0 ? raw : Inflate(raw)) is { } plain && PdfObjects.Packed(plain) is var packed && packed.Length < 0.98 * raw.Length ? packed : null;
    }

    /// <summary>Joined files often bring the same font or logo again and again; one copy is enough.</summary>
    private static void Share(PdfObjects files)
    {
        // Two fonts are the same only after what they point to has become the same.
        for (var round = 0; round < 4; round++)
        {
            var first = new Dictionary<string, int>(StringComparer.Ordinal);
            var same = new Dictionary<int, int>();
            for (var i = 0; i < files.Items.Count; i++)
            {
                byte[] key;
                switch (files.Items[i])
                {
                    case StreamToken { Data.Length: > 256 } stream:
                        key = [.. SHA256.HashData(stream.Data.Span), .. PdfObjects.Bytes(stream.StreamDictionary.Without("Length"))];
                        break;
                    case DictionaryToken dictionary when files.Name(dictionary, "Type") is "Font" or "FontDescriptor":
                        key = PdfObjects.Bytes(dictionary);
                        break;
                    default:
                        continue;
                }

                if (!first.TryAdd(System.Convert.ToHexString(SHA256.HashData(key)), i + 1))
                {
                    same[i + 1] = first[System.Convert.ToHexString(SHA256.HashData(key))];
                }
            }

            if (same.Count == 0)
            {
                return;
            }

            files.Redirect(same);
            foreach (var gone in same.Keys)
            {
                files.Items[gone - 1] = NullToken.Instance;
            }
        }
    }
}
