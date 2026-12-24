using ConvertUltimator.Core.Formats;
using ImageMagick;

namespace ConvertUltimator.Core.Converters.Images;

/// <summary>Pictures to pictures, and pictures to PDF, with Magick.NET.</summary>
public sealed class ImageConverter(IAppLog log) : IConverter
{
    internal static readonly TimeSpan LongestPicture = TimeSpan.FromMinutes(10);

    private static readonly Lazy<IReadOnlySet<string>> Readable = new(() => Supported(f => f.SupportsReading));
    private static readonly Lazy<IReadOnlySet<string>> Writable = new(() => Supported(f => f.SupportsWriting));

    // Shared by all converters, because memory is.
    private static readonly MemoryGate Memory = new(MagickSetup.Budget);

    public string Id => "images";

    // Nearly all steps use one thread, so one picture for each core. AVIF uses more, but was still fastest this way when measured.
    public int MaxParallel { get; } = Math.Max(2, Environment.ProcessorCount);

    public EngineSetup? NeedsSetup => null;

    public int Score(FileFormat from, FileFormat to, ConvertOptions options)
    {
        if (from.Group != FormatGroup.Image || !Readable.Value.Contains(from.Id))
        {
            return 0;
        }

        if (to.Id == "pdf")
        {
            // Becomes pixels here; a converter that keeps the lines of a drawing is better.
            return from.Id == "svg" ? 50 : 100;
        }

        if (to.Group != FormatGroup.Image || !to.CanWrite || !Writable.Value.Contains(to.Id))
        {
            return 0;
        }

        return from != to || options.Compress || options.TargetBytes is not null || options.Resize != ResizeMode.None ? 100 : 0;
    }

    public async Task<ConversionOutput> ConvertAsync(ConversionRequest request, IProgress<double> progress, CancellationToken ct)
    {
        if (!MagickSetup.Ensure())
        {
            log.Warn("The picture library was used before its safety rules were set.");
        }

        if (request.To.Id == "pdf")
        {
            return await ToPdfAsync(request, progress, ct).ConfigureAwait(false);
        }

        if (request.Inputs.Count > 1)
        {
            throw new ConversionException("Pictures can only be joined into a PDF.");
        }

        var source = await OpenAsync(request.Input, ct).ConfigureAwait(false);
        var size = PictureSize.For(source.Width, source.Height, request.Options);
        source.Reserve(size, everything: false);
        CheckSize(request.To, size);
        progress.Report(0.05);

        // Icons and TIFFs keep everything inside; the rest gets a file for each page.
        var separate = source.HasPages && request.To.Id != "tiff";
        if (!separate)
        {
            var (data, note) = await GuardAsync(source, size, KeepsMotion(source, request.To.Id) || source.HasPages, () => Convert(source, size, request, ct), ct).ConfigureAwait(false);
            await File.WriteAllBytesAsync(request.Output, data, ct).ConfigureAwait(false);
            if (source.IsAnimation && !KeepsMotion(source, request.To.Id))
            {
                note = Join("Only the first picture of the animation is kept.", note);
            }

            return new ConversionOutput([request.Output], Join(source.Warning, note));
        }

        var outputs = new List<string>();
        string? firstNote = null;
        for (var page = 0; page < source.Frames; page++)
        {
            var number = page;
            var (data, note) = await GuardAsync(source, size, false, () =>
            {
                using var image = source.Read(number, default);
                return Encode(image, source, SizeOfPixels(image, request.Options), request, ct);
            }, ct).ConfigureAwait(false);
            firstNote ??= note;
            var path = Path.Combine(request.WorkFolder, $"{page + 1}{request.To.Extension}");
            await File.WriteAllBytesAsync(path, data, ct).ConfigureAwait(false);
            outputs.Add(path);
            progress.Report((double)(page + 1) / source.Frames);
        }

        return new ConversionOutput(outputs, firstNote);
    }

    private static bool KeepsMotion(PictureSource source, string to) => source.IsAnimation && to is ("gif" or "webp");

    private static (byte[] Data, string? Note) Convert(PictureSource source, PictureSize size, ConversionRequest request, CancellationToken ct)
    {
        var to = request.To.Id;
        var wholeIcon = source is { Coder: MagickFormat.Ico, Frames: > 1 } && to == "ico" && !size.Changes;
        if (!KeepsMotion(source, to) && !wholeIcon && !(source.HasPages && to == "tiff"))
        {
            using var image = source.Read(source.Main, size);
            return Encode(image, source, size, request, ct);
        }

        using var frames = source.ReadAll();
        foreach (var frame in frames)
        {
            ct.ThrowIfCancellationRequested();
            if (source.HasPages)
            {
                frame.AutoOrient();
                frame.ResetPage();
            }

            Finish(frame, source.HasPages || wholeIcon ? SizeOfPixels(frame, request.Options) : size, source, request, ct);
        }

        return new PictureEncoder(to, request.Options, ct).Encode(frames, 0, mayBeDrawing: true);
    }

    private static (byte[] Data, string? Note) Encode(IMagickImage<byte> image, PictureSource source, PictureSize size, ConversionRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Finish(image, size, source, request, ct);
        ct.ThrowIfCancellationRequested();
        using var frames = new MagickImageCollection([image.Clone()]);
        return new PictureEncoder(request.To.Id, request.Options, ct).Encode(frames, source.Coder == MagickFormat.Jpeg ? source.Quality : 0, !IsPhoto(source.Coder));
    }

    /// <summary>Colours, size, background and details, in the order that keeps it looking right.</summary>
    private static void Finish(IMagickImage<byte> image, PictureSize size, PictureSource source, ConversionRequest request, CancellationToken ct)
    {
        var to = request.To.Id;
        FixColours(image, to, source, request.Options.RemoveMetadata);
        if (size.Changes)
        {
            PictureResizer.Resize(image, size.CoverWidth, size.CoverHeight, ct);
        }

        if (size.Changes && (size.CoverWidth != size.Width || size.CoverHeight != size.Height))
        {
            image.Crop((uint)size.Width, (uint)size.Height, Gravity.Center);
            image.ResetPage();
        }

        if (image.HasAlpha && to is ("jpg" or "bmp" or "pdf"))
        {
            image.BackgroundColor = MagickColors.White;
            image.Alpha(AlphaAction.Remove);
            image.Alpha(AlphaAction.Off);
        }

        if (request.Options.RemoveMetadata)
        {
            image.Strip();
            return;
        }

        if (source.Coder == MagickFormat.Psd)
        {
            // Photoshop's own block holds a preview that is often larger than the picture.
            image.RemoveProfile("8bim");
        }

        if (image.GetExifProfile() is { } exif)
        {
            // It is upright now, and the small preview inside no longer matches.
            exif.RemoveThumbnail();
            if (exif.GetValue(ExifTag.Orientation) is not null)
            {
                exif.SetValue(ExifTag.Orientation, (ushort)1);
            }

            if (exif.GetValue(ExifTag.PixelXDimension) is not null)
            {
                exif.SetValue(ExifTag.PixelXDimension, (Number)image.Width);
                exif.SetValue(ExifTag.PixelYDimension, (Number)image.Height);
            }

            image.SetProfile(exif);
        }

        image.Orientation = Orientation.TopLeft;
    }

    private static void FixColours(IMagickImage<byte> image, string to, PictureSource source, bool removeProfile)
    {
        var profile = image.GetColorProfile();
        if (image.ColorSpace == ColorSpace.CMYK)
        {
            if (to == "tiff" && source.Coder == MagickFormat.Tiff && !removeProfile)
            {
                return;
            }

            Transform(image, profile ?? ColorProfiles.USWebCoatedSWOP);
        }
        else if (profile is not null)
        {
            if (removeProfile || to is not ("jpg" or "png" or "webp" or "avif" or "jxl" or "tiff"))
            {
                if (IsStandard(profile))
                {
                    image.RemoveProfile("icc");
                }
                else
                {
                    Transform(image, profile);
                }
            }
        }
        else if (image.ColorSpace is not (ColorSpace.sRGB or ColorSpace.Gray))
        {
            image.ColorSpace = ColorSpace.sRGB;
        }
    }

    private static void Transform(IMagickImage<byte> image, IColorProfile from)
    {
        try
        {
            image.TransformColorSpace(from, ColorProfiles.SRGB);
        }
        catch (MagickException)
        {
            // A broken profile: showing the plain colours beats failing.
        }

        image.RemoveProfile("icc");
        if (image.ColorSpace is not (ColorSpace.sRGB or ColorSpace.Gray))
        {
            image.ColorSpace = ColorSpace.sRGB;
        }
    }

    private static bool IsStandard(IColorProfile profile) => profile.Description?.Contains("sRGB", StringComparison.OrdinalIgnoreCase) == true;

    private static bool IsPhoto(MagickFormat coder) => coder is MagickFormat.Jpeg or MagickFormat.Heic or MagickFormat.Dng;

    // Pages can differ in size, so each is measured after reading.
    private static PictureSize SizeOfPixels(IMagickImage<byte> image, ConvertOptions options) => PictureSize.For((int)image.Width, (int)image.Height, options);

    private async Task<ConversionOutput> ToPdfAsync(ConversionRequest request, IProgress<double> progress, CancellationToken ct)
    {
        var options = request.Options;

        // A limit for the whole file is shared out over its pages.
        if (options.TargetBytes is { } target)
        {
            options = options with { TargetBytes = Math.Max(1, (target - 1000) / request.Inputs.Count) - 700 };
        }

        string? note = null;
        using var pdf = new PicturePdf(new FileStream(request.Output, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16));
        var waiting = new Queue<Task<IReadOnlyList<(PdfPicture Picture, string? Note)>>>();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            // Prepared side by side, written in order.
            var ahead = Math.Clamp(Environment.ProcessorCount / 2, 1, 8);
            var next = 0;
            for (var done = 0; done < request.Inputs.Count; done++)
            {
                while (next < request.Inputs.Count && waiting.Count < ahead)
                {
                    var input = request.Inputs[next++];
                    waiting.Enqueue(PagesAsync(input, request with { Options = options }, stop.Token));
                }

                foreach (var (picture, pageNote) in await waiting.Dequeue().ConfigureAwait(false))
                {
                    pdf.Add(picture);
                    note ??= pageNote;
                }

                progress.Report((double)(done + 1) / request.Inputs.Count);
            }

            pdf.Finish();
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(waiting).ContinueWith(static _ => { }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default).ConfigureAwait(false);
        }

        return new ConversionOutput([request.Output], note);
    }

    private static async Task<IReadOnlyList<(PdfPicture Picture, string? Note)>> PagesAsync(string input, ConversionRequest request, CancellationToken ct)
    {
        try
        {
            var source = await OpenAsync(input, ct).ConfigureAwait(false);
            var pages = new List<(PdfPicture, string?)>();
            var count = source.HasPages ? source.Frames : 1;
            if (request.Options.TargetBytes is { } target)
            {
                request = request with { Options = request.Options with { TargetBytes = Math.Max(1, target / count) } };
            }

            for (var page = 0; page < count; page++)
            {
                var number = source.HasPages ? page : source.Main;
                var size = PictureSize.For(source.Width, source.Height, request.Options);
                pages.Add(await GuardAsync(source, size, false, () => Page(source, number, size, request, ct), ct).ConfigureAwait(false));
            }

            return pages;
        }
        catch (ConversionException ex) when (request.Inputs.Count > 1)
        {
            throw new ConversionException($"{Path.GetFileName(input)}: {ex.Message}", ex);
        }
        catch (MagickException ex) when (request.Inputs.Count > 1)
        {
            throw new ConversionException($"{Path.GetFileName(input)} could not be read. It may be damaged.", ex);
        }
    }

    private static (PdfPicture Picture, string? Note) Page(PictureSource source, int number, PictureSize size, ConversionRequest request, CancellationToken ct)
    {
        var options = request.Options;
        if (source.Coder == MagickFormat.Jpeg && options is { Compress: false, TargetBytes: null, Quality: null, Resize: ResizeMode.None } && AsItIs(source, options) is { } ready)
        {
            return (ready, null);
        }

        using var image = source.Read(number, source.HasPages ? default : size);
        Finish(image, source.HasPages ? SizeOfPixels(image, options) : size, source, request with { Options = options with { RemoveMetadata = true } }, ct);
        ct.ThrowIfCancellationRequested();
        using var frames = new MagickImageCollection([image.Clone()]);

        // Text and drawings stay sharp; photos would be ten times larger that way.
        if (options.TargetBytes is null && options.Quality is null && !IsPhoto(source.Coder) && PictureEncoder.Colours(image, 1024) <= 1024)
        {
            var (png, _) = new PictureEncoder("png", new ConvertOptions(), ct).Encode(frames, 0, mayBeDrawing: true);
            return (PdfPicture.FromPng(png), null);
        }

        var (jpeg, note) = new PictureEncoder("jpg", options, ct).Encode(frames, source.Coder == MagickFormat.Jpeg ? source.Quality : 0, mayBeDrawing: false);
        using var made = new MagickImage();
        made.Ping(jpeg, new MagickReadSettings { Format = MagickFormat.Jpeg });
        return (PdfPicture.FromJpeg(jpeg, (int)made.Width, (int)made.Height, made.ColorSpace == ColorSpace.Gray, Orientation.TopLeft), Join(source.Warning, note));
    }

    /// <summary>The JPEG itself, when a PDF shows it the same way.</summary>
    private static PdfPicture? AsItIs(PictureSource source, ConvertOptions options)
    {
        using var info = new MagickImage();
        info.Ping(source.Data, new MagickReadSettings { Format = MagickFormat.Jpeg });
        if (info.ColorSpace is not (ColorSpace.sRGB or ColorSpace.Gray) || (info.GetColorProfile() is { } profile && !IsStandard(profile)))
        {
            return null;
        }

        // Also finds files that are cut off; those take the normal way, which adds a note.
        var plain = JpegFile.WithoutDetails(source.Data);
        return plain is null ? null : PdfPicture.FromJpeg(options.RemoveMetadata ? plain : source.Data, source.Width, source.Height, info.ColorSpace == ColorSpace.Gray, source.Orientation);
    }

    private static Task<PictureSource> OpenAsync(string path, CancellationToken ct) => WatchAsync(() => PictureSource.Open(path), ct);

    private static async Task<T> GuardAsync<T>(PictureSource source, PictureSize size, bool everything, Func<T> work, CancellationToken ct)
    {
        var pass = await Memory.EnterAsync(source.Reserve(size, everything), ct).ConfigureAwait(false);
        return await WatchAsync(() =>
        {
            using (pass)
            {
                return work();
            }
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The library can't be interrupted, so when stopping or after too long its thread is left to finish on its own.
    /// It works in memory only and keeps its share of it until then.
    /// </summary>
    private static async Task<T> WatchAsync<T>(Func<T> work, CancellationToken ct)
    {
        var task = Task.Run(work, CancellationToken.None);
        try
        {
            return await task.WaitAsync(LongestPicture, ct).ConfigureAwait(false);
        }
        catch (MagickResourceLimitErrorException ex)
        {
            throw new ConversionException("This picture is too large to open on this computer.", ex);
        }
        catch (MagickMissingDelegateErrorException ex)
        {
            throw new ConversionException("This kind of picture can't be opened.", ex);
        }
        finally
        {
            // Nobody is left to hear about a late failure.
            _ = task.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }
    }

    private static void CheckSize(FileFormat to, PictureSize size)
    {
        var limit = to.Id switch { "webp" => 16_383, "jpg" or "gif" or "tga" => 65_500, "avif" => 16_384, _ => int.MaxValue };
        if (Math.Max(size.Width, size.Height) > limit)
        {
            throw new ConversionException(FormattableString.Invariant($"{to.Label} pictures can be at most {limit:N0} pixels wide or high. Make it smaller or choose another format."));
        }
    }

    private static string? Join(string? first, string? second) => first is null ? second : second is null ? first : $"{first} {second}";

    private static IReadOnlySet<string> Supported(Func<IMagickFormatInfo, bool> able)
    {
        MagickSetup.Ensure();
        var known = MagickNET.SupportedFormats.Where(able).Select(f => f.Format).ToHashSet();
        return new (string Id, MagickFormat Format)[]
        {
            ("jpg", MagickFormat.Jpeg), ("png", MagickFormat.Png), ("webp", MagickFormat.WebP), ("avif", MagickFormat.Avif),
            ("heic", MagickFormat.Heic), ("gif", MagickFormat.Gif), ("bmp", MagickFormat.Bmp), ("tiff", MagickFormat.Tiff),
            ("ico", MagickFormat.Ico), ("svg", MagickFormat.Svg), ("psd", MagickFormat.Psd), ("jxl", MagickFormat.Jxl),
            ("jp2", MagickFormat.Jp2), ("tga", MagickFormat.Tga), ("raw", MagickFormat.Dng),
        }.Where(x => known.Contains(x.Format)).Select(x => x.Id).ToHashSet();
    }
}
