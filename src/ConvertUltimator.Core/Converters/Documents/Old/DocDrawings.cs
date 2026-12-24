using System.Text;
using ConvertUltimator.Core.Converters.Documents.Layout;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Old;

/// <summary>Pictures and shapes of a Word file: those that stand in the text and those with a place of their own.</summary>
internal sealed class DocDrawings
{
    private readonly DocFile _file;
    private readonly List<(int At, int Length)> _pictures = [];
    private readonly Dictionary<int, byte[]?> _open = [];
    private readonly Dictionary<int, ArtShape> _shapes = [];
    private readonly byte[] _art;
    private readonly Dictionary<int, byte[]> _places = [];
    private readonly Dictionary<int, byte[]> _headerPlaces = [];

    public DocDrawings(DocFile file)
    {
        _file = file;
        _art = file.IsOld ? [] : file.Part(DocPart.Drawings).ToArray();
        ReadOnlySpan<byte> art = _art;
        if (art.U16(2) == 0xF000)
        {
            var length = (int)Math.Min(art.U32(4), (uint)(art.Length - 8));
            OfficeArt.Records(art.Slice(8, length), (type, _, part) =>
            {
                if (type == 0xF001)
                {
                    OfficeArt.Records(_art.AsSpan(8 + part.At, part.Length), (_, _, one) => _pictures.Add((8 + part.At + one.At, one.Length)));
                }
            });

            // The shapes of the text and those of the headers, each after a byte that tells which it is.
            for (long at = 8L + length; at + 9 <= art.Length;)
            {
                var size = 8L + art.U32((int)at + 5);
                var shapes = new List<ArtShape>();
                OfficeArt.Shapes(_art, (int)at + 1, (int)Math.Min(size, art.Length - at - 1), shapes);
                foreach (var shape in shapes)
                {
                    _shapes.TryAdd(shape.Id, shape);
                }

                at += 1 + size;
            }
        }

        foreach (var (part, into) in new[] { (DocPart.Shapes, _places), (DocPart.HeaderShapes, _headerPlaces) })
        {
            var (places, items) = file.Places(part, 26);
            for (var i = 0; i < items.Length; i++)
            {
                into.TryAdd(places[i], items[i]);
            }
        }
    }

    /// <summary>The shape that hangs on a letter.</summary>
    /// <param name="at">Counted from the start of the text it is in.</param>
    public FloatPiece? At(int at, bool isHeader, Func<ArtShape, IReadOnlyList<FlowBlock>> text)
    {
        if (!(isHeader ? _headerPlaces : _places).TryGetValue(at, out var bytes))
        {
            return null;
        }

        ReadOnlySpan<byte> place = bytes;
        if (!_shapes.TryGetValue(place.I32(0), out var shape))
        {
            return null;
        }

        var (left, top, right, bottom) = (place.I32(4), place.I32(8), place.I32(12), place.I32(16));
        var width = Math.Clamp((right - (long)left) / 20f, 0, 4000);
        var height = Math.Clamp((bottom - (long)top) / 20f, 0, 4000);
        var how = place.U16(20);
        var piece = OfficeArt.Float(shape, width, height, Picture, text);
        var own = shape.Settings;
        var (across, from) = ((how >> 1) & 3, (how >> 3) & 3);
        var wrap = (how >> 5) & 15;

        // Newer settings say it better: "in the middle of the page", for instance.
        Side? Aligned(int name) => own.GetValueOrDefault(name) switch
        {
            1 or 4 => Side.Left,
            2 => Side.Center,
            3 or 5 => Side.Right,
            _ => null,
        };
        var acrossFrom = own.TryGetValue(0x390, out var a) && a < 3 ? (int)a : -1;
        var downFrom = own.TryGetValue(0x392, out var d) && d < 3 ? (int)d : -1;
        return piece with
        {
            AcrossFrom = (acrossFrom >= 0 ? acrossFrom : across) switch
            {
                0 => Reference.Margin,
                1 => Reference.Page,
                _ => Reference.Column,
            },
            DownFrom = (downFrom >= 0 ? downFrom : from) switch
            {
                0 => Reference.Margin,
                1 => Reference.Page,
                _ => Reference.Paragraph,
            },
            X = left / 20f,
            Y = top / 20f,
            Across = Aligned(0x38F),
            Down = Aligned(0x391),
            Wrap = wrap switch
            {
                1 => Wrap.Above,
                3 => Wrap.None,
                _ => Wrap.Around,
            },
            Behind = wrap == 3 && ((how & 0x4000) != 0 || OfficeArt.Flag(own, 0x3BF, 5, false)),
            Away = new SKRect(Distance(own, 0x384, 114300), Distance(own, 0x385, 0), Distance(own, 0x386, 114300), Distance(own, 0x387, 0)),
        };
    }

    /// <summary>A picture that stands in the text, kept elsewhere in the file.</summary>
    public Piece? InText(int at, string? link, Func<ArtShape, IReadOnlyList<FlowBlock>> text)
    {
        ReadOnlySpan<byte> data = _file.Data;
        var all = data.Part(at, data.U32(at));
        int head = all.U16(4);
        if (at < 0 || all.Length < 0x2E || head < 0x2E)
        {
            return null;
        }

        var kind = all.I16(6);
        var (wide, high) = (all.I16(0x1C), all.I16(0x1E));
        var (scaleX, scaleY) = (all.U16(0x20), all.U16(0x22));
        var width = Math.Clamp(wide * (scaleX == 0 ? 1000L : scaleX) / 20000f, 0, 3168);
        var height = Math.Clamp(high * (scaleY == 0 ? 1000L : scaleY) / 20000f, 0, 3168);
        if (_file.IsOld || kind is not (0x64 or 0x66))
        {
            // Before Word 97 the drawing follows as it is.
            var old = all.Part(head, all.Length).ToArray();
            var crop = wide > 0 && high > 0 ? new SKRect(Cut(all.I16(0x24), wide), Cut(all.I16(0x26), high), Cut(all.I16(0x28), wide), Cut(all.I16(0x2A), high)) : default;
            return old.Length > 18 && width > 0 && height > 0 ? new PicturePiece(old, width * (1 - crop.Left - crop.Right), height * (1 - crop.Top - crop.Bottom), "", crop, link) : null;
        }

        var body = all.Part(head, all.Length);
        if (kind == 0x66)
        {
            body = body.Part(1 + body.U8(0), body.Length);
        }

        ArtShape? shape = null;
        var bytes = body.ToArray();
        OfficeArt.Records(bytes, (type, _, part) =>
        {
            if (type == 0xF004)
            {
                shape = OfficeArt.Shape(bytes, part.At, part.Length);
            }
            else if (type == 0xF007)
            {
                shape?.Pictures.Add(OfficeArt.Entry(bytes.AsSpan(part.At, part.Length), _file.Main));
            }
            else if (type is >= 0xF018 and <= 0xF117)
            {
                shape?.Pictures.Add(OfficeArt.Picture(bytes.AsSpan(part.At - 8, part.Length + 8)));
            }
        });
        if (shape is null || width <= 0 || height <= 0)
        {
            return null;
        }

        if (shape.Type is not (75 or 0) && !shape.Settings.ContainsKey(0x104))
        {
            // A line across the page, such as web pages have.
            return OfficeArt.Float(shape, width, height, Picture, text) with { InLine = true };
        }

        if (shape.Pictures.Count == 0 && shape.Settings.TryGetValue(0x104, out var index) && Picture((int)Math.Min(index, int.MaxValue)) is { } shared)
        {
            shape.Pictures.Add(shared);
        }

        if (shape.Pictures.FirstOrDefault(p => p is not null) is not { } picture)
        {
            return null;
        }

        var turn = shape.Settings.TryGetValue(4, out var angle) ? (((int)angle / 65536f) % 360 + 360) % 360 : 0;
        var cut = OfficeArt.Crop(shape.Settings);
        var words = shape.Long.TryGetValue(0x381, out var alt) ? Encoding.Unicode.GetString(alt).TrimEnd('\0') : "";
        return new PicturePiece(picture, width, height, words, cut, link, turn);
    }

    /// <summary>Whether a check box of a form is ticked; null for anything else.</summary>
    public bool? Ticked(int at)
    {
        ReadOnlySpan<byte> data = _file.Data;
        var form = data.Part(at + (long)data.U16(at + 4), 1000);
        if (at < 0 || form.U32(0) != uint.MaxValue || (form.U16(4) & 3) != 1)
        {
            return null;
        }

        var state = (form.U16(4) >> 2) & 31;
        return state == 25 ? form.U16(10 + 2 + (form.U16(10) * 2) + 2) != 0 : state != 0;
    }

    private byte[]? Picture(int number)
    {
        if (number < 1 || number > _pictures.Count)
        {
            return null;
        }

        if (!_open.TryGetValue(number, out var picture))
        {
            var (at, length) = _pictures[number - 1];
            _open[number] = picture = OfficeArt.Entry(_art.AsSpan(at, length), _file.Main);
        }

        return picture;
    }

    private static float Distance(Dictionary<int, uint> own, int name, int usual) => Math.Clamp((int)own.GetValueOrDefault(name, (uint)usual) / 12700f, 0, 400);

    private static float Cut(int part, int whole) => Math.Clamp(part / (float)whole, 0, 0.49f);
}
