using System.Globalization;
using System.Text;
using System.Text.Json;
using ConvertUltimator.Core.Formats;

namespace ConvertUltimator.Core.Converters.Media;

/// <summary>Video, sound and animated GIFs, with FFmpeg as a separate program.</summary>
public sealed class FfmpegConverter(IProcessRunner runner, IAppLog log, FfmpegFinder finder) : IConverter
{
    private static readonly TimeSpan ProbeLimit = TimeSpan.FromMinutes(5);

    /// <summary>
    /// One H.264 or VP9 encode already uses most of the processor. Two at once finished a batch 10 to 20 percent sooner
    /// on 8 threads and a third added next to nothing. Sound, GIF and the older formats use one thread, so they don't wait here.
    /// </summary>
    private readonly SemaphoreSlim _videoEncodes = new(Math.Clamp(Environment.ProcessorCount / 4, 1, 4));

    public string Id => "ffmpeg";

    /// <summary>For work that uses one thread per file, such as sound. Two are left for the rest of the PC.</summary>
    public int MaxParallel { get; } = Math.Clamp(Environment.ProcessorCount - 2, 1, 16);

    /// <summary>FFmpeg is part of the app, so there is nothing to set up.</summary>
    public EngineSetup? NeedsSetup => null;

    public int Score(FileFormat from, FileFormat to, ConvertOptions options)
    {
        var can = to.CanWrite && (from.Group, to.Group) switch
        {
            _ when from == to => from.Group is FormatGroup.Video or FormatGroup.Audio && (options.Compress || options.TargetBytes is not null || options.RemoveMetadata || (options.Resize != ResizeMode.None && from.Group == FormatGroup.Video)),
            (FormatGroup.Video, FormatGroup.Video or FormatGroup.Audio) or (FormatGroup.Audio, FormatGroup.Audio) => true,
            (FormatGroup.Video, FormatGroup.Image) => to.Id == "gif",
            (FormatGroup.Image, FormatGroup.Video) => from.Id == "gif" && to.Id is "mp4" or "webm",
            _ => false,
        };
        return can && (to.Id == "gif" || MediaTargets.Video.ContainsKey(to.Id) || MediaTargets.Sound.ContainsKey(to.Id)) ? 100 : 0;
    }

    public async Task<ConversionOutput> ConvertAsync(ConversionRequest request, IProgress<double> progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var tools = finder.Find() ?? throw new ConversionException("FFmpeg, the part that converts video and audio, is missing. Install Convert Ultimator again.");

        // A missing or locked file gives its own clear error here, instead of ffprobe's.
        long sourceBytes;
        using (var file = new FileStream(request.Input, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            sourceBytes = file.Length;
        }

        if (sourceBytes == 0)
        {
            throw new ConversionException("The file is empty.");
        }

        var job = new Job(tools, request, await ProbeAsync(tools, request, ct).ConfigureAwait(false), sourceBytes, new Forward(progress));
        try
        {
            var note = request.To.Id == "gif" ? await GifAsync(job, ct).ConfigureAwait(false)
                : request.Options.TargetBytes is { } target ? await TargetAsync(job, target, ct).ConfigureAwait(false)
                : await PlainAsync(job, ct).ConfigureAwait(false);
            progress.Report(1);
            return new ConversionOutput([request.Output], note);
        }
        catch (OperationCanceledException)
        {
            await ReleaseAsync(request.Output).ConfigureAwait(false);
            throw;
        }
    }

    private sealed record Job(FfmpegTools Tools, ConversionRequest Request, MediaInfo Info, long SourceBytes, IProgress<double> Progress)
    {
        public bool ToSound => Request.To.Group == FormatGroup.Audio;

        public bool SameFormat => Request.From == Request.To;

        public long OutputBytes => File.Exists(Request.Output) ? new FileInfo(Request.Output).Length : 0;

        public MediaPlan Plan(ConvertOptions options, bool allowCopy)
        {
            var request = Request with { Options = options };
            return ToSound ? MediaPlanner.ToSound(Info, request, allowCopy) : MediaPlanner.ToVideo(Info, request, allowCopy);
        }
    }

    /// <param name="Reached">How far into the file it got, in seconds, or null when that was not fully reported.</param>
    private sealed record RunResult(bool Success, string Errors, double? Reached);

    private async Task<MediaInfo> ProbeAsync(FfmpegTools tools, ConversionRequest request, CancellationToken ct)
    {
        List<string> args = ["-v", "error", "-max_alloc", "1073741824", "-show_format", "-show_streams", "-of", "json"];
        if (request.From.Id == "gif")
        {
            args.Add("-count_packets");
        }

        args.AddRange(MediaPlanner.SafeInput(request.Input));
        MediaInfo? info = null;
        for (var attempt = 1; ; attempt++)
        {
            var result = await runner.RunAsync(tools.Ffprobe, args, ProbeLimit, ct, outputEncoding: Encoding.UTF8).ConfigureAwait(false);
            if (result.ExitCode == 0)
            {
                try
                {
                    info = MediaInfo.Parse(result.StandardOutput);
                }
                catch (JsonException)
                {
                    // Handled below: ffprobe succeeded, so only its answer got lost.
                }
            }

            if (info is { IsMedia: true, Streams.Count: > 0 })
            {
                break;
            }

            log.Warn($"{request.Input}: ffprobe ended with {result.ExitCode}, {result.StandardOutput.Length} characters, {info?.Container} {Tail(result.StandardError)}");

            // On an overloaded PC a program can fail to start, or its output can come too late to be read.
            // Neither says anything about the file. A bad file always gets a reason on the error output.
            var noAnswer = info is null && (result.ExitCode == 0 || result.StandardError.Length == 0);
            if (noAnswer && attempt < 3)
            {
                await Task.Delay(250 * attempt, ct).ConfigureAwait(false);
                continue;
            }

            throw new ConversionException(noAnswer
                ? "FFmpeg did not answer. Close some programs and try again."
                : $"This file is damaged or isn't a real {request.From.Label} file.");
        }

        if (info.Streams.Any(s => s.Tag is "encv" or "enca" or "drms" or "drmi" or "drmt"))
        {
            throw new ConversionException("This file is copy protected, so it can't be converted.");
        }

        if (request.From.Id == "gif" && info.Video is { Packets: <= 1 })
        {
            throw new ConversionException("This GIF is a single picture without movement, so it can't become a video.");
        }

        return info;
    }

    private async Task<string?> PlainAsync(Job job, CancellationToken ct)
    {
        var options = job.Request.Options;
        var note = await RunPlanAsync(job, options, ct).ConfigureAwait(false);
        if (!options.Compress)
        {
            return note;
        }

        if (job.SameFormat && options.Resize == ResizeMode.None && job.OutputBytes > job.SourceBytes * 0.95)
        {
            if (options.RemoveMetadata)
            {
                // The details still have to go, just without encoding again.
                return await RunPlanAsync(job, options with { Compress = false }, ct).ConfigureAwait(false);
            }

            // Not worth losing quality for. The engine sees the same size and tells the user it is already small.
            File.Copy(job.Request.Input, job.Request.Output, overwrite: true);
        }
        else if (!job.SameFormat && job.OutputBytes > job.SourceBytes)
        {
            var plain = options with { Compress = false };
            if (job.Plan(plain, allowCopy: true) is { } copy && (copy.CopiesPicture || (job.ToSound && copy.CopiesSound)))
            {
                return await RunPlanAsync(job, plain, ct).ConfigureAwait(false);
            }
        }

        return note;
    }

    /// <summary>Tries the best plan, then a simpler one that decodes everything if the file does not allow it.</summary>
    private async Task<string?> RunPlanAsync(Job job, ConvertOptions options, CancellationToken ct)
    {
        var plan = job.Plan(options, allowCopy: true);
        var result = await RunAsync(job, plan, job.Progress, ct).ConfigureAwait(false);
        var bad = !result.Success || job.OutputBytes == 0 || (plan.CopiesPicture && result.Reached is 0 && job.Info.Duration > 1);
        if (bad && plan.Fragile && !IsHopeless(result.Errors))
        {
            log.Info($"{job.Request.Input}: trying again without copying. {Tail(result.Errors)}");
            plan = job.Plan(options, allowCopy: false);
            result = await RunAsync(job, plan, job.Progress, ct).ConfigureAwait(false);
            bad = !result.Success || job.OutputBytes == 0;
        }

        if (bad)
        {
            throw Failure(job, result);
        }

        // Only these say how long they are at the start, even when the rest of the file is missing.
        if (!job.ToSound && result.Reached is > 0 and var reached && job.Info.Duration - reached > Math.Max(3, job.Info.Duration * 0.1) && job.Info.Container.Split(',')[0] is "mov" or "matroska" or "avi")
        {
            var damaged = $"The file seems to be damaged. Only the first {Clock(reached)} of {Clock(job.Info.Duration)} could be converted.";
            return plan.Note is null ? damaged : $"{damaged} {plan.Note}";
        }

        return plan.Note;
    }

    // ---- A wanted size ----

    private async Task<string?> TargetAsync(Job job, long target, CancellationToken ct)
    {
        if (target <= 0)
        {
            throw new ConversionException("Choose a size larger than zero.");
        }

        // Already small enough: move it over without losing anything, if that is possible.
        var plain = job.Request.Options with { Compress = false, Quality = null, TargetBytes = null };
        var lossless = job.ToSound && MediaTargets.Sound[job.Request.To.Id].Codec is null;
        var first = job.Plan(plain, allowCopy: true);
        if (lossless || (job.SourceBytes <= target && (job.ToSound ? first.CopiesSound : first.CopiesPicture)))
        {
            var note = await RunPlanAsync(job, plain, ct).ConfigureAwait(false);
            if (lossless && job.OutputBytes > target)
            {
                note = await RunPlanAsync(job, plain with { Compress = true }, ct).ConfigureAwait(false);
            }

            if (job.OutputBytes <= target)
            {
                return note;
            }

            if (lossless)
            {
                throw new ConversionException($"{job.Request.To.Label} keeps every detail, so it can't be made that small. Choose MP3, M4A or Opus instead.");
            }
        }

        var seconds = job.Info.Duration > 0 ? job.Info.Duration : await MeasureAsync(job, ct).ConfigureAwait(false);
        if (seconds <= 0)
        {
            throw new ConversionException("The length of this file can't be read, so a size can't be planned. Choose a quality instead.");
        }

        return job.ToSound
            ? await SoundTargetAsync(job, target, seconds, ct).ConfigureAwait(false)
            : await VideoTargetAsync(job, target, seconds, ct).ConfigureAwait(false);
    }

    private async Task<string?> SoundTargetAsync(Job job, long target, double seconds, CancellationToken ct)
    {
        var sound = job.Info.Audio ?? throw new ConversionException("There is no sound in this file.");
        var codec = MediaTargets.Sound[job.Request.To.Id].Codec!;
        var least = MediaPlanner.LeastKbps(codec, sound);
        var most = MediaPlanner.Kbps(codec, sound, 100, job.Request.Options);
        var room = (target - 1500) * 8 * 0.98 / seconds / 1000;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var kbps = Math.Min(most, codec.Steps?.Where(s => s <= room).DefaultIfEmpty(0).Max() ?? (int)room);
            if (kbps < least)
            {
                break;
            }

            var plan = MediaPlanner.ToSound(job.Info, job.Request, allowCopy: attempt == 0, kbps);
            var result = await RunAsync(job, plan, job.Progress, ct).ConfigureAwait(false);
            if (result.Success && job.OutputBytes > 0 && job.OutputBytes <= target)
            {
                return plan.Note;
            }

            if (!result.Success && !plan.Fragile)
            {
                throw Failure(job, result);
            }

            room = result.Success ? Math.Min(room, kbps) * target / job.OutputBytes * 0.97 : room;
        }

        throw TooSmall(least, seconds);
    }

    private async Task<string?> VideoTargetAsync(Job job, long target, double seconds, CancellationToken ct)
    {
        var to = MediaTargets.Video[job.Request.To.Id];
        var video = job.Info.Video ?? throw new ConversionException("This file has only sound and no picture. Choose an audio format instead.");
        var modern = to.Codec is VideoCodec.H264 or VideoCodec.Vp9;
        var leastVideo = modern ? 40 : 120;
        var leastSound = job.Info.Audio is { } sound ? MediaPlanner.LeastKbps(to.Sound, sound) : 0;

        // Every frame and packet has a header; a transport stream has the most.
        var fps = video.Fps is > 0 and < 1000 ? video.Fps : 30;
        var headers = (to.Muxer == "mpegts" ? fps * 0.8 : fps * 0.12) + (leastSound > 0 ? 4 : 0);
        var total = ((target - 3000) * 8 * 0.97 / seconds / 1000) - headers;
        var soundKbps = 0;
        if (leastSound > 0)
        {
            var normal = MediaPlanner.Kbps(to.Sound, job.Info.Audio!, MediaPlanner.CompressQuality, job.Request.Options);
            soundKbps = (int)Math.Clamp(total * 0.15, leastSound, Math.Max(leastSound, normal));
            soundKbps = to.Sound.Steps?.Where(s => s <= soundKbps).Max() ?? soundKbps;
        }

        var picture = total - soundKbps;
        if (picture < leastVideo)
        {
            throw TooSmall(leastVideo + leastSound + headers, seconds);
        }

        // Fewer, clean pixels look better than many blurred ones.
        var (width, height) = MediaPlanner.Size(video, job.Request.Options, job.Request.To) is { } size ? (size.Width, size.Height) : video.Shown;
        var perPixel = picture * 1000 / (width * (double)height * Math.Min(fps, 60));
        var enough = modern ? 0.045 : 0.1;
        var scale = perPixel < enough && job.Request.Options.Resize == ResizeMode.None
            ? Math.Max(Math.Sqrt(perPixel / enough), Math.Min(1, 160.0 / Math.Min(width, height)))
            : 1;

        // More than a very good encode needs would only fill the disk.
        picture = Math.Min(picture, Math.Max(1000, width * (double)height * Math.Min(fps, 60) * 0.25 / 1000));
        var budget = new VideoBudget((int)picture, soundKbps, scale);
        var allowCopy = true;
        RunResult result = await RunAsync(job, MediaPlanner.ToVideo(job.Info, job.Request, allowCopy, budget, pass: 1), new Part(job.Progress, 0, 0.45), ct).ConfigureAwait(false);
        if (!result.Success)
        {
            allowCopy = false;
            result = await RunAsync(job, MediaPlanner.ToVideo(job.Info, job.Request, allowCopy, budget, pass: 1), new Part(job.Progress, 0, 0.45), ct).ConfigureAwait(false);
            if (!result.Success)
            {
                throw Failure(job, result);
            }
        }

        for (var attempt = 0; attempt < 4 && budget.VideoKbps >= leastVideo / 2; attempt++)
        {
            var plan = MediaPlanner.ToVideo(job.Info, job.Request, allowCopy, budget, pass: 2);
            result = await RunAsync(job, plan, new Part(job.Progress, 0.45, 1), ct).ConfigureAwait(false);
            if (!result.Success)
            {
                if (!allowCopy)
                {
                    throw Failure(job, result);
                }

                allowCopy = false;
                continue;
            }

            if (job.OutputBytes <= target)
            {
                return scale < 0.95 ? Join($"The picture was made smaller to reach the size you chose.", plan.Note) : plan.Note;
            }

            // Short clips can miss the plan; take what was too much from the picture alone.
            var over = (job.OutputBytes - target) * 8 / seconds / 1000;
            budget = budget with { VideoKbps = (int)Math.Min(budget.VideoKbps - (over * 1.15), budget.VideoKbps * 0.95) };
        }

        throw TooSmall(leastVideo + leastSound + headers, seconds);
    }

    private static ConversionException TooSmall(double kbps, double seconds)
    {
        var bytes = (kbps * 1000 / 8 * seconds * 1.15) + 10_000;
        var size = bytes < 1_000_000
            ? $"{Math.Ceiling(bytes / 10_000) * 10:0} KB"
            : string.Create(CultureInfo.InvariantCulture, $"{Math.Ceiling(bytes / 100_000) / 10:0.#} MB");
        return new ConversionException($"The size you chose is too small for something {Clock(seconds)} long. Try {size} or more.");
    }

    /// <summary>For files without a length, such as recordings from a browser: reads through once without decoding.</summary>
    private async Task<double> MeasureAsync(Job job, CancellationToken ct)
    {
        List<string> args = ["-hide_banner", "-nostdin", "-v", "error", "-progress", "pipe:1", .. MediaPlanner.SafeInput(job.Request.Input), "-map", "0:v?", "-map", "0:a?", "-c", "copy", "-f", "null", "-"];
        return (await RunAsync(job, new MediaPlan(args, true, true, false), new Part(job.Progress, 0, 0), ct).ConfigureAwait(false)).Reached ?? 0;
    }

    // ---- GIF ----

    private async Task<string?> GifAsync(Job job, CancellationToken ct)
    {
        var target = job.Request.Options.TargetBytes;
        double shrink = 1, fps = 12.5;
        for (var attempt = 0; ; attempt++)
        {
            var (palette, gif) = MediaPlanner.ToGif(job.Info, job.Request, shrink, fps);
            var result = await RunAsync(job, palette, new Part(job.Progress, 0, 0.4), ct).ConfigureAwait(false);
            if (result.Success)
            {
                result = await RunAsync(job, gif, new Part(job.Progress, 0.4, 1), ct).ConfigureAwait(false);
            }

            if (!result.Success || job.OutputBytes == 0)
            {
                throw Failure(job, result);
            }

            if (target is null || job.OutputBytes <= target)
            {
                return attempt == 0 ? gif.Note : "The picture was made smaller to reach the size you chose.";
            }

            // The size follows the number of pixels roughly, a little less than one to one.
            shrink *= Math.Clamp(Math.Sqrt((double)target / job.OutputBytes) * 0.9, 0.2, 0.9);
            fps = 10;
            if (attempt == 5 || shrink < 0.05)
            {
                throw new ConversionException("A GIF of this video can't be made that small. Choose MP4 or WebM instead, or a larger size.");
            }
        }
    }

    // ---- Running ----

    private async Task<RunResult> RunAsync(Job job, MediaPlan plan, IProgress<double> progress, CancellationToken ct)
    {
        var usesAllCores = !plan.CopiesPicture && MediaTargets.Video.TryGetValue(job.Request.To.Id, out var video) && video.Codec is VideoCodec.H264 or VideoCodec.Vp9;
        if (usesAllCores)
        {
            await _videoEncodes.WaitAsync(ct).ConfigureAwait(false);
        }

        try
        {
            // Only a net for something that hangs: slower than any honest encode, even 4K on an old laptop.
            var duration = job.Info.Duration;
            var limit = duration > 0 ? TimeSpan.FromSeconds(Math.Min(3600 + (duration * 200), 30 * 86400.0)) : TimeSpan.FromDays(2);
            var reader = new ProgressReader(duration, progress);
            var result = await runner.RunAsync(job.Tools.Ffmpeg, plan.Arguments, limit, ct, job.Request.WorkFolder, Encoding.UTF8, reader.Add).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return new RunResult(result.ExitCode == 0, result.StandardError, reader.Ended ? reader.Reached : null);
        }
        finally
        {
            if (usesAllCores)
            {
                _videoEncodes.Release();
            }
        }
    }

    private static bool IsHopeless(string errors) => errors.Contains("No space left on device", StringComparison.Ordinal) || IsMissingPart(errors);

    private static bool IsMissingPart(string errors) => errors.Contains("Unknown encoder", StringComparison.Ordinal);

    private ConversionException Failure(Job job, RunResult result)
    {
        log.Warn($"ffmpeg, {job.Request.Input} to {job.Request.To.Id}: {Tail(result.Errors)}");
        return new ConversionException(
            result.Errors.Contains("No space left on device", StringComparison.Ordinal) ? "There is not enough free space on the disk."
            : IsMissingPart(result.Errors) ? $"The FFmpeg on this PC can't make {job.Request.To.Label} files. Install the full version of FFmpeg."
            : "This file could not be converted. It may be damaged or use a rare format.");
    }

    /// <summary>A stopped ffmpeg can hold its file for a moment, and then the engine could not delete the folder.</summary>
    private static async Task ReleaseAsync(string output)
    {
        for (var i = 0; i < 20; i++)
        {
            try
            {
                File.Delete(output);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(25, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private static string Join(string note, string? more) => more is null ? note : $"{note} {more}";

    private static string Tail(string text) => text.Length <= 2000 ? text.Trim() : text[^2000..].Trim();

    private static string Clock(double seconds)
    {
        var time = TimeSpan.FromSeconds(Math.Round(seconds));
        return time.TotalHours >= 1 ? time.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture)
            : time.TotalMinutes >= 1 ? time.ToString(@"m\:ss", CultureInfo.InvariantCulture)
            : time.Seconds == 1 ? "1 second" : $"{time.Seconds} seconds";
    }

    /// <summary>Never goes back when a step has to be repeated.</summary>
    private sealed class Forward(IProgress<double> inner) : IProgress<double>
    {
        private double _last;

        public void Report(double value)
        {
            if (value > _last)
            {
                _last = value;
                inner.Report(value);
            }
        }
    }
}

/// <summary>Reports one step of a longer job as its share of the whole.</summary>
internal sealed class Part(IProgress<double> whole, double from, double to) : IProgress<double>
{
    public void Report(double value) => whole.Report(from + ((to - from) * Math.Clamp(value, 0, 1)));
}

/// <summary>Reads what "-progress pipe:1" writes. It arrives in pieces that can end in the middle of a line.</summary>
internal sealed class ProgressReader(double duration, IProgress<double> progress)
{
    private string _rest = string.Empty;

    /// <summary>In seconds.</summary>
    public double Reached { get; private set; }

    /// <summary>Whether the last report arrived.</summary>
    public bool Ended { get; private set; }

    public void Add(string text)
    {
        var lines = (_rest + text).Split('\n');
        _rest = lines[^1];
        foreach (var line in lines.AsSpan(0, lines.Length - 1))
        {
            Ended |= line.StartsWith("progress=end", StringComparison.Ordinal);

            // "N/A" until the first frame is out.
            if (line.StartsWith("out_time_us=", StringComparison.Ordinal) && long.TryParse(line.AsSpan(12).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var microseconds))
            {
                Reached = Math.Max(Reached, microseconds / 1e6);
                if (duration > 0)
                {
                    progress.Report(Math.Clamp(Reached / duration, 0, 1));
                }
            }
        }
    }
}
