using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace ConvertUltimator.App.Branding;

/// <summary>
/// Writes the icon set (hidden flag --render-icon &lt;dir&gt;): icon.svg, icon.png (512 px), icon-N.png and a
/// multi-size icon.ico with PNG-compressed entries, plus a contact sheet for review.
/// </summary>
public static class IconExporter
{
    public static readonly int[] PngSizes = [16, 24, 32, 48, 64, 128, 256];
    public static readonly int[] IcoSizes = [16, 20, 24, 32, 40, 48, 64, 96, 128, 256];

    public static void Export(string directory)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "icon.svg"), IconArt.ToSvg().ReplaceLineEndings("\n"));

        foreach (var size in PngSizes)
        {
            File.WriteAllBytes(Path.Combine(directory, $"icon-{size}.png"), RenderPng(size));
        }

        File.WriteAllBytes(Path.Combine(directory, "icon.png"), RenderPng(512));
        File.WriteAllBytes(Path.Combine(directory, "icon.ico"), BuildIco(IcoSizes.Select(s => (s, RenderPng(s))).ToList()));
    }

    public static byte[] RenderPng(int size)
    {
        using var bitmap = new RenderTargetBitmap(new PixelSize(size, size), new Vector(96, 96));
        using (var context = bitmap.CreateDrawingContext())
        {
            IconArt.Draw(context, size);
        }

        using var stream = new MemoryStream();
        bitmap.Save(stream, PngBitmapEncoderOptions.Default);
        return stream.ToArray();
    }

    /// <summary>ICO container: ICONDIR, one ICONDIRENTRY per image, then the PNG bytes.</summary>
    public static byte[] BuildIco(IReadOnlyList<(int Size, byte[] Png)> images)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write((ushort)0);
        writer.Write((ushort)1);
        writer.Write((ushort)images.Count);
        var offset = 6 + (16 * images.Count);
        foreach (var (size, png) in images)
        {
            writer.Write((byte)(size >= 256 ? 0 : size));
            writer.Write((byte)(size >= 256 ? 0 : size));
            writer.Write((byte)0);
            writer.Write((byte)0);
            writer.Write((ushort)1);
            writer.Write((ushort)32);
            writer.Write(png.Length);
            writer.Write(offset);
            offset += png.Length;
        }

        foreach (var (_, png) in images)
        {
            writer.Write(png);
        }

        writer.Flush();
        return stream.ToArray();
    }

    /// <summary>Reads an ICO back and lists its entry sizes (for verification).</summary>
    public static IReadOnlyList<int> ReadIcoSizes(string path)
    {
        using var reader = new BinaryReader(File.OpenRead(path));
        reader.ReadUInt16();
        reader.ReadUInt16();
        var count = reader.ReadUInt16();
        var sizes = new List<int>(count);
        for (var i = 0; i < count; i++)
        {
            var w = reader.ReadByte();
            reader.ReadBytes(15);
            sizes.Add(w == 0 ? 256 : w);
        }

        return sizes;
    }

    /// <summary>Every ICO size at 1x, then enlarged 4x (nearest neighbour), on light and dark strips.</summary>
    public static void WriteContactSheet(string path)
    {
        var sizes = IcoSizes;
        const int pad = 24;
        var rowWidth = sizes.Sum(s => s + pad) + pad;
        var smallSizes = new[] { 16, 20, 24, 32 };
        var zoomWidth = smallSizes.Sum(s => (s * 4) + pad) + pad;
        var width = Math.Max(rowWidth, zoomWidth) + 160 + pad;
        var bandHeight = 256 + (pad * 2);
        var zoomHeight = (32 * 4) + (pad * 2);
        var height = (bandHeight + zoomHeight) * 2;

        using var bitmap = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96));
        using (var context = bitmap.CreateDrawingContext())
        {
            var y = 0;
            foreach (var background in new[] { Color.Parse("#F1F3F4"), Color.Parse("#131517") })
            {
                context.FillRectangle(new SolidColorBrush(background), new Rect(0, y, width, bandHeight + zoomHeight));
                var x = pad;
                foreach (var size in sizes)
                {
                    using var img = new Bitmap(new MemoryStream(RenderPng(size)));
                    context.DrawImage(img, new Rect(x, y + pad + 256 - size, size, size));
                    x += size + pad;
                }

                x = pad;
                var zy = y + bandHeight;
                foreach (var size in smallSizes)
                {
                    using var img = new Bitmap(new MemoryStream(RenderPng(size)));
                    using (context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.None }))
                    {
                        context.DrawImage(img, new Rect(x, zy + pad, size * 4, size * 4));
                    }

                    x += (size * 4) + pad;
                }

                y += bandHeight + zoomHeight;
            }
        }

        bitmap.Save(path, PngBitmapEncoderOptions.Default);
    }
}
