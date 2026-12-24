using Avalonia.Media.Imaging;
using ConvertUltimator.Core;
using ConvertUltimator.Core.Engine;
using ConvertUltimator.Core.Converters.Images;
using ConvertUltimator.Core.Formats;
using ImageMagick;
using SkiaSharp;

namespace ConvertUltimator.App.Services;

/// <summary>
/// Small previews for the rows on screen. The newest request goes first, so what the user is looking at beats
/// what already scrolled away, and only a few hundred pictures are kept.
/// </summary>
public sealed class Thumbnails : IDisposable
{
    /// <summary>Twice the size of a row's picture, for sharp previews on high-density screens.</summary>
    private const int Pixels = 72;
    private const int Kept = 400;
    private const int Workers = 2;
    private const long LargestFile = 80L * 1024 * 1024;

    /// <summary>A few kilobytes can claim to be a picture that fills the memory, so the size is read first.</summary>
    private const long MostPixels = 50_000_000;

    /// <summary>A JPG is made small while it is read, so it may be larger.</summary>
    private const long MostJpegPixels = 200_000_000;

    private readonly Lock _gate = new();
    private readonly Stack<(SourceFile File, CancellationToken Ct, Action<Bitmap?> Ready)> _waiting = new();
    private readonly Dictionary<SourceFile, LinkedListNode<(SourceFile File, Bitmap? Image)>> _byFile = new(ReferenceEqualityComparer.Instance);
    private readonly LinkedList<(SourceFile File, Bitmap? Image)> _recent = new();
    private readonly IAppLog _log;
    private int _working;
    private static int s_busy;

    /// <summary>Workers that are loading right now, for the screenshots.</summary>
    internal static int Busy => Volatile.Read(ref s_busy);
    private bool _closed;

    public Thumbnails(IAppLog log) => _log = log;

    /// <summary>True when there is a picture to show; anything else keeps the sign of its kind.</summary>
    public static bool Handles(SourceFile file) =>
        file.Format.Group == FormatGroup.Image && file.Format.Id is not ("svg" or "psd" or "raw" or "jp2") && file.Bytes is > 0 and < LargestFile;

    /// <summary>Returns true when the answer is already known. Otherwise <paramref name="ready"/> is called later, from another thread.</summary>
    public bool TryGet(SourceFile file, out Bitmap? image, Action<Bitmap?> ready, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_byFile.TryGetValue(file, out var node))
            {
                _recent.Remove(node);
                _recent.AddFirst(node);
                image = node.Value.Image;
                return true;
            }

            image = null;
            if (!_closed)
            {
                _waiting.Push((file, ct, ready));
                if (_working < Workers)
                {
                    _working++;
                    Interlocked.Increment(ref s_busy);
                    _ = Task.Run(Work, CancellationToken.None);
                }
            }

            return false;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _closed = true;
            _waiting.Clear();
        }
    }

    private void Work()
    {
        while (true)
        {
            (SourceFile File, CancellationToken Ct, Action<Bitmap?> Ready) next;
            lock (_gate)
            {
                do
                {
                    if (!_waiting.TryPop(out next))
                    {
                        _working--;
                        Interlocked.Decrement(ref s_busy);
                        return;
                    }
                }
                while (next.Ct.IsCancellationRequested);
            }

            var image = Load(next.File);
            lock (_gate)
            {
                if (!_byFile.ContainsKey(next.File))
                {
                    _byFile[next.File] = _recent.AddFirst((next.File, image));
                    if (_recent.Count > Kept)
                    {
                        // Not disposed here: a row may still be showing it. The collector frees it.
                        _byFile.Remove(_recent.Last!.Value.File);
                        _recent.RemoveLast();
                    }
                }
            }

            next.Ready(image);
        }
    }

    internal static bool IsSafe(Stream stream, FileFormat format)
    {
        long pixels = 0;
        var most = MostPixels;

        // By content first: a photo named .heic is quite often a JPG.
        using (var data = new SKManagedStream(stream))
        using (var codec = SKCodec.Create(data))
        {
            pixels = codec is null ? 0 : (long)codec.Info.Width * codec.Info.Height;
            most = codec?.EncodedFormat == SKEncodedImageFormat.Jpeg ? MostJpegPixels : MostPixels;
        }

        if (pixels == 0 && format.Id is ("heic" or "avif" or "tiff" or "jxl" or "tga"))
        {
            MagickSetup.Ensure();
            stream.Position = 0;
            var info = new MagickImageInfo(stream, new MagickReadSettings { Format = Kind(format) });
            pixels = (long)info.Width * info.Height;
        }

        stream.Position = 0;
        return pixels > 0 && pixels <= most;
    }

    private Bitmap? Load(SourceFile file)
    {
        try
        {
            using var stream = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan);
            if (!IsSafe(stream, file.Format))
            {
                return null;
            }

            try
            {
                return Bitmap.DecodeToWidth(stream, Pixels, BitmapInterpolationMode.MediumQuality);
            }
            catch (Exception ex) when (ex is not (OutOfMemoryException or IOException) && file.Format.Id is "heic" or "avif" or "tiff" or "jxl" or "tga")
            {
                // The drawing library of the window doesn't know these.
                MagickSetup.Ensure();
                stream.Position = 0;
                using var picture = new MagickImage(stream, Kind(file.Format));
                picture.AutoOrient();
                picture.Thumbnail(Pixels, 0);
                using var small = new MemoryStream();
                picture.Write(small, MagickFormat.Png);
                small.Position = 0;
                return new Bitmap(small);
            }
        }
        catch (Exception ex)
        {
            // No preview is fine: the row shows the sign of its kind.
            _log.Info($"No preview for {file.Path}: {ex.Message}");
            return null;
        }
    }

    private static MagickFormat Kind(FileFormat format) => format.Id switch
    {
        "heic" => MagickFormat.Heic,
        "avif" => MagickFormat.Avif,
        "jxl" => MagickFormat.Jxl,
        "tga" => MagickFormat.Tga,
        _ => MagickFormat.Tiff,
    };
}
