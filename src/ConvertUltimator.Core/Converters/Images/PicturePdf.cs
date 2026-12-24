using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using ImageMagick;

namespace ConvertUltimator.Core.Converters.Images;

/// <summary>One page: a picture stored the way a PDF can hold it directly.</summary>
/// <param name="Width">Upright size in pixels.</param>
/// <param name="ColourSpace">In PDF notation.</param>
/// <param name="Filter">In PDF notation, with its settings.</param>
internal sealed record PdfPicture(byte[] Data, int StoredWidth, int StoredHeight, int Width, int Height, int Bits, string ColourSpace, string Filter, Orientation Orientation)
{
    public static PdfPicture FromJpeg(byte[] data, int width, int height, bool grey, Orientation orientation)
    {
        var sideways = orientation is Orientation.LeftTop or Orientation.RightTop or Orientation.RightBottom or Orientation.LeftBottom;
        return new PdfPicture(data, sideways ? height : width, sideways ? width : height, width, height, 8, grey ? "/DeviceGray" : "/DeviceRGB", "/Filter /DCTDecode", orientation);
    }

    /// <summary>PNG and PDF pack pixels the same way, so the packed data is moved over as it is.</summary>
    public static PdfPicture FromPng(byte[] png)
    {
        var (width, height, bits, type) = (0, 0, 0, 0);
        var palette = string.Empty;
        using var data = new MemoryStream();
        for (var at = 8; at + 12 <= png.Length;)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(at));
            var body = png.AsSpan(at + 8, length);
            switch (Encoding.ASCII.GetString(png, at + 4, 4))
            {
                case "IHDR":
                    (width, height, bits, type) = (BinaryPrimitives.ReadInt32BigEndian(body), BinaryPrimitives.ReadInt32BigEndian(body[4..]), body[8], body[9]);
                    break;
                case "PLTE":
                    palette = Convert.ToHexString(body);
                    break;
                case "IDAT":
                    data.Write(body);
                    break;
                default:
                    break;
            }

            at += 12 + length;
        }

        var colours = type switch
        {
            0 => "/DeviceGray",
            2 => "/DeviceRGB",
            3 => $"[/Indexed /DeviceRGB {(palette.Length / 6) - 1} <{palette}>]",
            _ => throw new InvalidOperationException($"PNG type {type} still has transparency."),
        };
        var filter = $"/Filter /FlateDecode /DecodeParms << /Predictor 15 /Colors {(type == 2 ? 3 : 1)} /BitsPerComponent {bits} /Columns {width} >>";
        return new PdfPicture(data.ToArray(), width, height, width, height, bits, colours, filter, Orientation.TopLeft);
    }
}

/// <summary>Writes a PDF of pictures straight to disk, page by page, so hundreds of photos need no more memory than one.</summary>
internal sealed class PicturePdf : IDisposable
{
    /// <summary>The long side of A4. Without a limit a phone photo would become a page over a metre wide.</summary>
    private const double LongestSide = 841.89;

    private readonly Stream _file;
    private readonly List<long> _places = [0, 0];
    private readonly List<int> _pages = [];
    private long _written;

    public PicturePdf(Stream file)
    {
        _file = file;

        // The odd bytes tell mail programs that this is not text.
        Write([.. "%PDF-1.7\n%"u8, 0xE2, 0xE3, 0xCF, 0xD3, (byte)'\n']);
    }

    public void Add(PdfPicture picture)
    {
        var scale = Math.Min(0.75, LongestSide / Math.Max(picture.Width, picture.Height));
        var (width, height) = (picture.Width * scale, picture.Height * scale);
        var turn = picture.Orientation switch
        {
            Orientation.TopRight => (-width, 0.0, 0.0, height, width, 0.0),
            Orientation.BottomRight => (-width, 0.0, 0.0, -height, width, height),
            Orientation.BottomLeft => (width, 0.0, 0.0, -height, 0.0, height),
            Orientation.LeftTop => (0.0, -height, -width, 0.0, width, height),
            Orientation.RightTop => (0.0, -height, width, 0.0, 0.0, height),
            Orientation.RightBottom => (0.0, height, width, 0.0, 0.0, 0.0),
            Orientation.LeftBottom => (0.0, height, -width, 0.0, width, 0.0),
            _ => (width, 0.0, 0.0, height, 0.0, 0.0),
        };

        var content = Encoding.ASCII.GetBytes(Text($"q {turn.Item1:0.###} {turn.Item2:0.###} {turn.Item3:0.###} {turn.Item4:0.###} {turn.Item5:0.###} {turn.Item6:0.###} cm /P Do Q"));
        var image = Start();
        Write(Text($"<< /Type /XObject /Subtype /Image /Width {picture.StoredWidth} /Height {picture.StoredHeight} /BitsPerComponent {picture.Bits} /ColorSpace {picture.ColourSpace} {picture.Filter} /Length {picture.Data.Length} >>\nstream\n"));
        Write(picture.Data);
        Write("\nendstream\nendobj\n");
        var drawing = Start();
        Write(Text($"<< /Length {content.Length} >>\nstream\n"));
        Write(content);
        Write("\nendstream\nendobj\n");
        _pages.Add(Start());
        Write(Text($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {width:0.###} {height:0.###}] /Resources << /XObject << /P {image} 0 R >> >> /Contents {drawing} 0 R >>\nendobj\n"));
    }

    public void Finish()
    {
        Start(1);
        Write("<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");
        Start(2);
        Write(Text($"<< /Type /Pages /Count {_pages.Count} /Kids [{string.Join(' ', _pages.Select(p => Text($"{p} 0 R")))}] >>\nendobj\n"));
        var table = _written;
        Write(Text($"xref\n0 {_places.Count + 1}\n0000000000 65535 f \n"));
        foreach (var place in _places)
        {
            Write(Text($"{place:0000000000} 00000 n \n"));
        }

        Write(Text($"trailer\n<< /Size {_places.Count + 1} /Root 1 0 R >>\nstartxref\n{table}\n%%EOF\n"));
        _file.Flush();
    }

    public void Dispose() => _file.Dispose();

    private int Start(int number = 0)
    {
        if (number == 0)
        {
            _places.Add(0);
            number = _places.Count;
        }

        _places[number - 1] = _written;
        Write(Text($"{number} 0 obj\n"));
        return number;
    }

    private static string Text(FormattableString text) => FormattableString.Invariant(text);

    private void Write(string text) => Write(Encoding.ASCII.GetBytes(text));

    private void Write(byte[] data)
    {
        _file.Write(data);
        _written += data.Length;
    }
}
