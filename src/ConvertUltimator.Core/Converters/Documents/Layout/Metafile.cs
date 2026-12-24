using System.IO.Compression;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Layout;

/// <summary>Windows and Mac drawings (WMF, EMF and PICT): a list of drawing orders instead of dots. Common in older Office files. They become real lines and letters on the page.</summary>
internal static class Metafile
{
    private const int MostBytes = 256 << 20;
    private const int MostDepth = 4;

    /// <summary>Also opens the packed forms (WMZ and EMZ).</summary>
    /// <returns>Null when it isn't such a drawing.</returns>
    public static Drawing? Load(byte[] bytes) => Load(bytes, 0);

    /// <param name="depth">Drawings can hold other drawings.</param>
    internal static Drawing? Load(byte[] bytes, int depth)
    {
        if (bytes.Length < 18 || depth > MostDepth)
        {
            return null;
        }

        if (bytes[0] == 0x1F && bytes[1] == 0x8B)
        {
            return Unpack(bytes) is { } plain ? Load(plain, depth + 1) : null;
        }

        if (EmfPlayer.Read(bytes) is { } emf)
        {
            var size = new SKSize(emf.Frame.Width / emf.Fine.X / 25.4f * 72, emf.Frame.Height / emf.Fine.Y / 25.4f * 72);
            return new Played(size, (ink, area, edge) => EmfPlayer.Play(bytes, emf, ink, area, edge));
        }

        if (WmfPlayer.Read(bytes) is { } wmf)
        {
            // Without a size of its own: small ones are counted in dots of a screen, large ones in twentieths of a point.
            var inch = wmf.Inch > 0 ? wmf.Inch : Math.Max(Math.Abs(wmf.Box.Width), Math.Abs(wmf.Box.Height)) > 2000 ? 1440 : 96;
            return new Played(new SKSize(Math.Abs(wmf.Box.Width) / inch * 72, Math.Abs(wmf.Box.Height) / inch * 72), (ink, area, edge) => WmfPlayer.Play(bytes, wmf, ink, area, edge));
        }

        if (PictPlayer.Read(bytes) is { } pict)
        {
            return new Played(new SKSize(pict.Box.Width, pict.Box.Height), (ink, area, edge) => PictPlayer.Play(bytes, pict, ink, area, edge));
        }

        return null;
    }

    /// <summary>Unpacks what Office files keep in deflated form: a zlib stream as in the binary formats, or a gzip file.</summary>
    /// <param name="most">Stops there, because a few packed bytes can stand for millions.</param>
    /// <returns>Null when nothing could be unpacked. A damaged end doesn't hide the start.</returns>
    public static byte[]? Unpack(ReadOnlySpan<byte> packed, int most = MostBytes)
    {
        if (packed.Length < 2)
        {
            return null;
        }

        using var input = new MemoryStream(packed.ToArray());
        using Stream reader = packed[0] == 0x1F && packed[1] == 0x8B ? new GZipStream(input, CompressionMode.Decompress) : new ZLibStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        var block = new byte[1 << 16];
        try
        {
            int read;
            while (output.Length < most && (read = reader.Read(block, 0, (int)Math.Min(block.Length, most - output.Length))) > 0)
            {
                output.Write(block, 0, read);
            }
        }
        catch (InvalidDataException)
        {
        }

        return output.Length == 0 ? null : output.ToArray();
    }

    private sealed class Played(SKSize size, Action<Ink, SKRect, SKPath?> play) : Drawing
    {
        private readonly Lock _lock = new();
        private (float Width, float Height, DrawnPage Page)? _last;

        public override float Width { get; } = Math.Clamp(size.Width, 0.75f, 14_400);

        public override float Height { get; } = Math.Clamp(size.Height, 0.75f, 14_400);

        public override void Draw(DrawnPage page, SKRect area)
        {
            if (!(area.Width > 0 && area.Height > 0))
            {
                return;
            }

            DrawnPage part;
            lock (_lock)
            {
                // A logo on every page is only played once.
                if (_last is not { } last || last.Width != area.Width || last.Height != area.Height)
                {
                    last = (area.Width, area.Height, Play(area.Width, area.Height));
                    _last = last;
                }

                part = last.Page;
            }

            page.Add(part, area.Left, area.Top);
        }

        private DrawnPage Play(float width, float height)
        {
            var made = new DrawnPage(width, height);
            var ink = new Ink(made);

            // Lines along the edge have half of their width outside.
            play(ink, new SKRect(0, 0, width, height), Paths.Box(new SKRect(-1, -1, width + 1, height + 1)));
            ink.End();
            return made;
        }
    }
}
