using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Layout.Shapes;
using ConvertUltimator.Core.Converters.Documents.Old.Art;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Slides.Ppt;

/// <summary>Reads one slide with what it takes over from its master.</summary>
/// <param name="number">As it is written on the slide.</param>
/// <param name="texts">The texts of its title and body, which may be kept in a list outside the slide.</param>
internal sealed class PptSlide(PptDeck deck, ArtRecord record, int id, int number, List<List<ArtRecord>> texts)
{
    private const int DeepestGroup = 40;

    private readonly PptFile _file = deck.File;
    private PptMaster? _master;
    private SKColor[] _colors = [];
    private ArtLook _look = null!;
    private Footers _footers = Footers.None;
    private int _index;

    public Slide Read(string? notes, CancellationToken ct)
    {
        var about = _file.Find(record, 0x3EF) is { Length: >= 22 } atom ? atom : (ArtRecord?)null;
        var (layout, flags) = (0, 7);
        if (about is { } known)
        {
            var view = _file.View(known);
            (layout, flags) = (view.I32(0), view.U16(20));
            _master = deck.Master(view.I32(12));
        }

        _index = deck.Number(id);
        _colors = ((flags & 2) == 0 ? deck.Colors(record) : null) ?? _master?.Colors ?? deck.Colors(record) ?? PptDeck.Usual;
        _look = new ArtLook(deck.Pictures, i => i >= 0 && i < _colors.Length ? _colors[i] : null);
        var drawing = _file.Find(record, 0x40C) is { } box && _file.Find(box, 0xF002) is { } inside ? ArtDrawing.Read(_file.Bytes, inside) : ArtDrawing.Empty;
        foreach (var shape in drawing.Shapes.SelectMany(s => s.All()))
        {
            deck.Connect(shape, _master);
        }

        var background = Background(drawing.Background, (flags & 4) != 0);
        _look.Behind = background;
        var own = _file.Inside(record).Where(r => r.Kind == 0xFD9).Select(r => (ArtRecord?)r).FirstOrDefault();
        _footers = deck.ReadFooters(own) ?? (layout == 0 && deck.TitlesAreBare ? null : _master?.Footers ?? deck.AllFooters) ?? Footers.None;

        var items = Items(drawing.Shapes, null, ct);
        var behind = new List<SlideItem>();
        if ((flags & 1) != 0 && _master is { } master)
        {
            var there = drawing.Shapes.SelectMany(s => s.All()).Select(Holder).ToHashSet();
            if (master.Main is { } main && (master.Flags & 1) != 0)
            {
                behind.AddRange(Items(main.Drawing.Shapes, there, ct));
            }

            behind.AddRange(Items(master.Drawing.Shapes, there, ct));
        }

        var show = _file.Find(record, 0x3F9) is { Length: >= 12 } showing ? _file.View(showing).U16(10) : 0;
        return new Slide(items) { Background = background, Behind = behind, Notes = notes, Hidden = (show & 4) != 0 };
    }

    private Paint? Background(ArtShape? own, bool fromMaster)
    {
        for (var (shape, master) = (fromMaster ? null : own, _master); ; (shape, master) = (master?.Drawing.Background, (master?.Flags & 4) != 0 ? master?.Main : null))
        {
            if (shape is not null)
            {
                shape.Settings.Master ??= deck.Pictures.Usual;
                return _look.Fill(shape.Settings) ?? new SolidPaint(_colors[0]);
            }

            if (master is null)
            {
                return new SolidPaint(_colors[0]);
            }
        }
    }

    /// <summary>What a shape holds a place for: 1 for a title, 7 for a date and so on, or 0.</summary>
    private int Holder(ArtShape shape)
    {
        if (shape.Data is not { } data)
        {
            return 0;
        }

        foreach (var one in _file.Inside(data))
        {
            if (one is { Kind: 0xBC3, Length: >= 5 })
            {
                return _file.View(one).U8(4);
            }

            // Newer versions write it this way for dates and footers on slides.
            if (one is { Kind: 0x420, Length: >= 1 })
            {
                return _file.View(one).U8(0) switch { (7 or 8 or 9 or 10) and var kind => kind, _ => 0 };
            }
        }

        return 0;
    }

    /// <param name="taken">For shapes of the master: the places that the slide fills itself.</param>
    private List<SlideItem> Items(IReadOnlyList<ArtShape> shapes, HashSet<int>? taken, CancellationToken ct)
    {
        var items = new List<SlideItem>();
        foreach (var shape in shapes)
        {
            ct.ThrowIfCancellationRequested();
            var holder = Holder(shape);
            if (taken is not null && holder != 0 && !IsShown(holder, taken))
            {
                continue;
            }

            if (Anchor(shape) is { } place && Item(shape, shape.Upright(place), holder, 0) is { } item)
            {
                items.Add(item);
            }
        }

        return items;
    }

    private bool IsShown(int holder, HashSet<int> taken) => !taken.Contains(holder) && holder switch
    {
        7 => _footers.HasDate,
        8 => _footers.HasNumber,
        9 => _footers.HasFooter,
        _ => false,
    };

    /// <summary>Counted in 576ths of an inch: top, left, right, bottom.</summary>
    private SKRect? Anchor(ArtShape shape)
    {
        if (shape.Anchor is not { } anchor)
        {
            return null;
        }

        var view = _file.View(anchor);
        return view.Length switch
        {
            >= 16 => new SKRect(view.I32(4) / 8f, view.I32(0) / 8f, view.I32(8) / 8f, view.I32(12) / 8f).Standardized,
            >= 8 => new SKRect(view.I16(2) / 8f, view.I16(0) / 8f, view.I16(4) / 8f, view.I16(6) / 8f).Standardized,
            _ => null,
        };
    }

    private SlideItem? Item(ArtShape shape, SKRect place, int holder, int depth)
    {
        // Hidden shapes are not on the slide.
        if (shape.Deleted || depth > DeepestGroup || !deck.Room() || shape.Settings.Is(0x3BF, 1, false))
        {
            return null;
        }

        var item = shape.IsGroup ? Group(shape, place, depth) : Single(shape, place);
        return item is null ? null : item with
        {
            Turn = shape.Turn,
            FlipX = shape.FlipX,
            FlipY = shape.FlipY,
            Name = shape.Settings.Text(0x380),
            Alt = item.Alt ?? shape.Settings.Text(0x381),
            Link = Link(shape),
            Role = holder switch
            {
                1 or 3 or 13 or 15 or 17 => SlideRole.Title,
                4 or 16 => SlideRole.Subtitle,
                2 or 14 or 18 => SlideRole.Body,
                7 => SlideRole.Date,
                8 => SlideRole.Number,
                9 => SlideRole.Footer,
                _ => SlideRole.None,
            },
        };
    }

    private string? Link(ArtShape shape)
    {
        if (shape.Data is not { } data)
        {
            return null;
        }

        foreach (var one in _file.Inside(data))
        {
            if (one is { Kind: 0xFF2, Number: 0 })
            {
                return deck.Link(one, _index);
            }
        }

        return null;
    }

    private SlideItem Group(ArtShape shape, SKRect place, int depth)
    {
        if (shape.Settings.Is(0x39F, 0, false) && PptTable.Read(shape, place, _look, part => Text(part)) is { } table)
        {
            return table;
        }

        var items = new List<SlideItem>();
        foreach (var part in shape.Parts)
        {
            if (Item(part, part.Upright(shape.PlaceOf(part, place)), 0, depth + 1) is { } item)
            {
                items.Add(item);
            }
        }

        return new SlideGroup(place, items);
    }

    private SlideItem Single(ArtShape shape, SKRect place)
    {
        var own = shape.Settings;
        var isPicture = shape.Type == 75;
        var picture = isPicture || own.Get(0x104, 0) > 0 ? deck.Pictures.Get(own.Get(0x104, 0)) : null;
        var line = _look.Line(own, !isPicture);
        if (isPicture || picture is not null)
        {
            var fill = _look.Fill(own, false);
            if (picture is null && fill is null && line is null)
            {
                return new SlideShape(place) { Text = Text(shape) };
            }

            return new SlidePicture(place, picture is null ? [] : ArtLook.Toned(picture, own)) { Crop = ArtLook.Crop(own), Fill = fill, Line = line, Shadow = _look.Shadow(own) };
        }

        var form = ArtForms.Of(shape, place.Width, place.Height);
        var words = ArtWords.Of(shape);
        if (words is not null && ArtWords.Outline(shape, words, place.Width, place.Height) is { } letters)
        {
            return new SlideShape(place) { Outline = letters, Fill = _look.Fill(own), Line = line, Shadow = _look.Shadow(own), Alt = words };
        }

        return new SlideShape(place)
        {
            Outline = form,
            Fill = ArtForms.IsLine(shape.Type) && shape.Type != 19 ? null : _look.Fill(own),
            Line = line,
            Shadow = _look.Shadow(own),
            Text = Text(shape),
        };
    }

    private SlideText? Text(ArtShape shape)
    {
        if (shape.Text is not { } box)
        {
            return null;
        }

        IEnumerable<ArtRecord> records = _file.Inside(box);
        ArtRecord? more = null;
        if (_file.Find(box, 0xF9E) is { Length: >= 4 } reference)
        {
            // The text is in the outline of the file.
            var index = _file.View(reference).I32(0);
            if (index < 0 || index >= texts.Count)
            {
                return null;
            }

            records = texts[index].Concat(records);
            more = _file.View(texts[index][0]) is { Length: >= 4 } head ? deck.More(id, head.I32(0)) : null;
        }

        if (shape.Data is { } data && deck.Tag(data, "___PPT9") is { } tag && _file.Find(tag, 0xFAC) is { } own)
        {
            more = own;
        }

        var text = PptText.Read(_file, records, more, r => deck.Link(r, _index));
        if (text.Text.Length == 0)
        {
            return null;
        }

        var facts = new TextFacts(number, Styles, Color, deck.Font)
        {
            Date = _footers.Date,
            Footer = _footers.Footer,
            Header = _footers.Header,
        };
        var settings = shape.Settings;
        var anchor = settings.Get(0x87, 0);
        var flow = settings.Get(0x88, 0) switch { 1 or 3 or 5 => 90, 2 => 270, _ => 0 };
        return new SlideText(text.Paragraphs(facts))
        {
            Padding = new SKRect(Inset(0x81, 7.2f), Inset(0x82, 3.6f), Inset(0x83, 7.2f), Inset(0x84, 3.6f)),
            At = anchor switch { 1 or 4 => Side.Center, 2 or 5 or 7 or 9 => Side.Right, _ => Side.Left },
            Middle = anchor is 3 or 4 or 5 or 8 or 9,
            Wrap = settings.Get(0x85, 0) != 2,
            Fit = settings.Is(0xBF, 1, false) ? TextFit.Grow : TextFit.None,
            Turn = (flow + (settings.Get(0x89, 0) * 90)) % 360,
        };

        float Inset(int name, float usual) => Math.Clamp(settings.Points(name, usual), 0, 2000);
    }

    private LevelStyles Styles(int kind) => _master?.Styles.GetValueOrDefault(kind) ?? deck.Style(kind) ?? deck.Style(-1) ?? LevelStyles.Of(new ParagraphStyle(), new LetterStyle());

    /// <summary>The last byte says which of the slide's colours it is, or that the others are the colour.</summary>
    private SKColor? Color(uint value) => (value >> 24) switch
    {
        < 8 and var index => _colors[index],
        0xFF => null,
        _ => new SKColor((byte)value, (byte)(value >> 8), (byte)(value >> 16)),
    };
}
