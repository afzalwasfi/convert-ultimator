using System.Text;
using ConvertUltimator.Core.Converters.Documents.Layout;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Old.Art;

/// <summary>The settings of a shape by number, as listed in MS-ODRAW. What a shape doesn't say comes from its master.</summary>
internal sealed class ArtSettings
{
    private readonly Dictionary<int, (uint Value, ReadOnlyMemory<byte> More)> _own = [];

    /// <summary>Asked for everything that is not set here.</summary>
    public ArtSettings? Master { get; set; }

    public bool Has(int name) => _own.ContainsKey(name) || Master?.Has(name) == true;

    public uint? Get(int name) => _own.TryGetValue(name, out var one) ? one.Value : Master?.Get(name);

    public int Get(int name, int usual) => Get(name) is { } value ? (int)value : usual;

    /// <summary>Numbers with 16 bits after the point.</summary>
    public float Fixed(int name, float usual) => Get(name) is { } value ? (int)value / 65536f : usual;

    /// <summary>Sizes, which are stored as 12700ths of a point.</summary>
    public float Points(int name, float usual) => Get(name) is { } value ? (int)value / 12700f : usual;

    /// <summary>Yes and no share a number: the lower bits hold the answers and the upper ones say which of them count.</summary>
    public bool Is(int name, int bit, bool usual) => _own.TryGetValue(name, out var one) && (one.Value >> (16 + bit) & 1) != 0 ? (one.Value >> bit & 1) != 0 : Master?.Is(name, bit, usual) ?? usual;

    /// <summary>What doesn't fit in a number: text, lists and pictures.</summary>
    public ReadOnlyMemory<byte> More(int name) => _own.TryGetValue(name, out var one) ? one.More : Master?.More(name) ?? default;

    public string? Text(int name)
    {
        var bytes = More(name).Span;
        if (bytes.Length < 2)
        {
            return null;
        }

        var text = Encoding.Unicode.GetString(bytes[..(bytes.Length & ~1)]);
        var end = text.IndexOf('\0');
        return end == 0 ? null : end > 0 ? text[..end] : text;
    }

    /// <summary>Lists start with three small numbers: how many, how many there is room for, and how large each is.</summary>
    public (int Count, int Size, ReadOnlyMemory<byte> Items) List(int name)
    {
        var bytes = More(name);
        if (bytes.Length < 6)
        {
            return default;
        }

        var view = new ByteView(bytes.Span);
        int count = view.U16(0), size = view.U16(4);

        // This stands for points of two small numbers.
        size = size == 0xFFF0 ? 4 : size;
        return size == 0 ? default : (Math.Min(count, (bytes.Length - 6) / size), size, bytes[6..]);
    }

    /// <summary>For files that name their settings instead of listing them.</summary>
    public void Set(int name, uint value, ReadOnlyMemory<byte> more = default) => _own[name] = (value, more);

    public void Read(byte[] bytes, ArtRecord record)
    {
        var view = ArtRecords.View(bytes, record);
        var more = record.Number * 6;
        for (var i = 0; i < record.Number && (i * 6) + 6 <= view.Length; i++)
        {
            var name = view.U16(i * 6);
            var value = view.U32((i * 6) + 2);
            var part = ReadOnlyMemory<byte>.Empty;
            if ((name & 0x8000) != 0 && more < view.Length)
            {
                var length = (int)Math.Min(value, view.Length - more);
                part = bytes.AsMemory(record.Body + more, length);

                // Some lists don't count their first six bytes.
                if (length >= 6 && Lists.Contains(name & 0x3FFF) && view.U16(more + 4) is var size && (long)view.U16(more) * (size == 0xFFF0 ? 4 : size) == length && more + length + 6 <= view.Length)
                {
                    part = bytes.AsMemory(record.Body + more, length + 6);
                }

                more += part.Length;
            }

            if ((name & 0x3F) == 0x3F && _own.TryGetValue(name & 0x3FFF, out var before))
            {
                // Yes and no settings, with the ones that count named in the upper half. A later list adds to the first.
                var kept = (before.Value >> 16) & ~(value >> 16);
                value |= (kept << 16) | (before.Value & kept);
            }

            _own[name & 0x3FFF] = (value, part);
        }
    }

    public static readonly IReadOnlySet<int> Lists = new HashSet<int> { 0x145, 0x146, 0x151, 0x152, 0x155, 0x156, 0x157, 0x197, 0x1CF, 0x383, 0x3A0 };
}

/// <summary>A shape as the file has it. <see cref="ArtLook"/> tells what that looks like.</summary>
internal sealed class ArtShape
{
    public int Id { get; set; }

    /// <summary>The number of its form in MS-ODRAW, such as 1 for a box and 75 for a picture.</summary>
    public int Type { get; set; }

    public bool IsGroup { get; set; }

    public bool Deleted { get; set; }

    public bool FlipX { get; set; }

    public bool FlipY { get; set; }

    public bool IsBackground { get; set; }

    public ArtSettings Settings { get; } = new();

    /// <summary>Where it is in its group, in the units of the group.</summary>
    public SKRect? Place { get; set; }

    /// <summary>For groups: the area that their parts count in.</summary>
    public SKRect Inside { get; set; }

    /// <summary>Where it is on the page, in the words of the program that made it.</summary>
    public ArtRecord? Anchor { get; set; }

    /// <summary>What that program adds, such as which placeholder it is.</summary>
    public ArtRecord? Data { get; set; }

    /// <summary>Its text, or where that is.</summary>
    public ArtRecord? Text { get; set; }

    public List<ArtShape> Parts { get; } = [];

    /// <summary>In degrees, clockwise.</summary>
    public float Turn => ((Settings.Fixed(4, 0) % 360) + 360) % 360;

    /// <summary>
    /// Shapes that lie on their side are stored with the box they would have if they stood, turned by a quarter around its middle.
    /// This gives the box before turning, as all newer formats have it.
    /// </summary>
    public SKRect Upright(SKRect place)
    {
        var turn = Turn;
        return turn is (>= 45 and < 135) or (>= 225 and < 315) ? SKRect.Create(place.MidX - (place.Height / 2), place.MidY - (place.Width / 2), place.Height, place.Width) : place;
    }

    /// <summary>The place of a part of this group, when the group itself is at <paramref name="place"/>.</summary>
    public SKRect PlaceOf(ArtShape part, SKRect place)
    {
        if (part.Place is not { } own)
        {
            return place;
        }

        var x = Inside.Width != 0 ? place.Width / Inside.Width : 1;
        var y = Inside.Height != 0 ? place.Height / Inside.Height : 1;
        return new SKRect(place.Left + ((own.Left - Inside.Left) * x), place.Top + ((own.Top - Inside.Top) * y), place.Left + ((own.Right - Inside.Left) * x), place.Top + ((own.Bottom - Inside.Top) * y)).Standardized;
    }

    public IEnumerable<ArtShape> All() => Parts.SelectMany(p => p.All()).Prepend(this);
}

/// <summary>All shapes of a page or slide.</summary>
/// <param name="Shapes">From the back to the front.</param>
internal sealed record ArtDrawing(IReadOnlyList<ArtShape> Shapes, ArtShape? Background)
{
    private const int MostNested = 40;
    private const int MostShapes = 100_000;

    public static readonly ArtDrawing Empty = new([], null);

    /// <param name="drawing">A record of the type 0xF002, which holds one drawing.</param>
    public static ArtDrawing Read(byte[] bytes, ArtRecord drawing)
    {
        var shapes = new List<ArtShape>();
        ArtShape? background = null;
        var left = MostShapes;
        foreach (var record in ArtRecords.Read(bytes, drawing))
        {
            if (record.Kind == 0xF003)
            {
                // The outermost group is the page itself.
                foreach (var part in Group(bytes, record, 0, ref left)?.Parts ?? [])
                {
                    shapes.Add(part);
                }
            }
            else if (record.Kind == 0xF004 && Shape(bytes, record) is var shape)
            {
                if (shape.IsBackground)
                {
                    background = shape;
                }
                else if (!shape.IsGroup)
                {
                    shapes.Add(shape);
                }
            }
        }

        return new ArtDrawing(shapes, background);
    }

    /// <summary>For Word and Excel files, where each shape or group lies on its own.</summary>
    public static ArtShape? ReadOne(byte[] bytes, ArtRecord record)
    {
        var left = MostShapes;
        return record.Kind switch { 0xF003 => Group(bytes, record, 0, ref left), 0xF004 => Shape(bytes, record), _ => null };
    }

    private static ArtShape? Group(byte[] bytes, ArtRecord box, int depth, ref int left)
    {
        ArtShape? group = null;
        foreach (var record in ArtRecords.Read(bytes, box))
        {
            if (--left < 0 || depth > MostNested)
            {
                break;
            }

            var part = record.Kind switch
            {
                0xF003 => Group(bytes, record, depth + 1, ref left),
                0xF004 => Shape(bytes, record),
                _ => null,
            };
            if (part is null)
            {
                continue;
            }

            // The first one is the group itself.
            if (group is null)
            {
                group = part;
                group.IsGroup = true;
            }
            else if (!part.Deleted)
            {
                group.Parts.Add(part);
            }
        }

        return group;
    }

    private static ArtShape Shape(byte[] bytes, ArtRecord box)
    {
        var shape = new ArtShape();
        foreach (var record in ArtRecords.Read(bytes, box))
        {
            var view = ArtRecords.View(bytes, record);
            switch (record.Kind)
            {
                case 0xF009 when view.Length >= 16:
                    shape.Inside = new SKRect(view.I32(0), view.I32(4), view.I32(8), view.I32(12));
                    break;
                case 0xF00A when view.Length >= 8:
                    shape.Type = record.Number;
                    shape.Id = view.I32(0);
                    var flags = view.U32(4);
                    shape.IsGroup = (flags & 1) != 0;
                    shape.Deleted = (flags & 8) != 0;
                    shape.FlipX = (flags & 0x40) != 0;
                    shape.FlipY = (flags & 0x80) != 0;
                    shape.IsBackground = (flags & 0x400) != 0;
                    break;
                case 0xF00B or 0xF121 or 0xF122:
                    shape.Settings.Read(bytes, record);
                    break;
                case 0xF00F when view.Length >= 16:
                    shape.Place = new SKRect(view.I32(0), view.I32(4), view.I32(8), view.I32(12));
                    break;
                case 0xF00D:
                    shape.Text = record;
                    break;
                case 0xF010:
                    shape.Anchor = record;
                    break;
                case 0xF011:
                    shape.Data = record;
                    break;
            }
        }

        return shape;
    }
}
