using System.Globalization;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Old;
using ConvertUltimator.Core.Converters.Documents.Old.Art;
using SkiaSharp;
using ArtShape = ConvertUltimator.Core.Converters.Documents.Old.Art.ArtShape;

namespace ConvertUltimator.Core.Converters.Documents.Slides.Ppt;

/// <summary>Reads presentations of PowerPoint 97 to 2003 (ppt, pps and pot). Macros in them are never run.</summary>
internal static class PptReader
{
    public static Deck Read(string path, CancellationToken ct)
    {
        try
        {
            return new PptDeck(PptFile.Open(CompoundFile.Open(path))).Read(ct);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException or IndexOutOfRangeException or OverflowException or InvalidOperationException)
        {
            throw new ConversionException(PptFile.Damaged, ex);
        }
    }

    public static void ToPdf(string path, string output, IProgress<double>? progress, CancellationToken ct)
    {
        var deck = Read(path, ct);
        progress?.Report(0.3);
        DeckPages.WritePdf(deck, output, progress is null ? null : new Rest(progress), ct);
    }

    private sealed class Rest(IProgress<double> whole) : IProgress<double>
    {
        public void Report(double value) => whole.Report(0.3 + (value * 0.7));
    }
}

/// <param name="Date">Text of the user's own, or today in one of the ways of writing it.</param>
internal sealed record Footers(bool HasDate, bool HasNumber, bool HasHeader, bool HasFooter, string? Date, string? Header, string? Footer)
{
    public static readonly Footers None = new(false, false, false, false, null, null, null);
}

/// <summary>A main or title master.</summary>
internal sealed class PptMaster
{
    public required ArtRecord Record { get; init; }

    public required ArtDrawing Drawing { get; init; }

    public required Dictionary<int, ArtShape> Shapes { get; init; }

    public required Dictionary<int, LevelStyles> Styles { get; init; }

    public required SKColor[] Colors { get; init; }

    /// <summary>For title masters: the main one.</summary>
    public PptMaster? Main { get; init; }

    public int Flags { get; init; }

    public Footers? Footers { get; init; }
}

/// <summary>What all slides of a file share.</summary>
internal sealed class PptDeck
{
    private const int MostSlides = 20_000;

    private readonly PptFile _file;
    private readonly List<string> _fonts = [];
    private readonly Dictionary<int, LevelStyles> _styles = [];
    private readonly Dictionary<int, int> _masterNumbers = [];
    private readonly Dictionary<int, PptMaster?> _masters = [];
    private readonly Dictionary<int, int> _slideNumbers = [];
    private readonly Dictionary<uint, string> _links = [];
    private readonly Dictionary<(int Slide, int Kind), ArtRecord> _more = [];
    private readonly Dictionary<int, string> _notes = [];
    private readonly ArtRecord _about;
    private Footers? _footers;
    private int _firstNumber = 1;
    private int _count;

    public PptDeck(PptFile file)
    {
        _file = file;
        _about = file.Find(file.Document, 0x3E9) ?? throw new ConversionException(PptFile.Damaged);
        ArtRecord? drawings = null;
        foreach (var record in file.Inside(file.Document))
        {
            switch (record.Kind)
            {
                case 0x3F2:
                    ReadSurroundings(record);
                    break;
                case 0x40B:
                    drawings = file.Find(record, 0xF000);
                    break;
                case 0x409:
                    ReadLinks(record);
                    break;
                case 0xFD9 when record.Number == 3:
                    _footers = ReadFooters(record);
                    break;
                case 0x7D0:
                    ReadMore(record);
                    break;
            }
        }

        Pictures = new ArtPictures(file.Bytes, drawings, file.Pictures);
    }

    public PptFile File => _file;

    public ArtPictures Pictures { get; }

    public Footers? AllFooters => _footers;

    /// <summary>Title slides are spared the date, footer and number.</summary>
    public bool TitlesAreBare { get; private set; }

    public string Language { get; private set; } = "en-US";

    public float Width { get; private set; }

    public float Height { get; private set; }

    public Deck Read(CancellationToken ct)
    {
        var view = _file.View(_about);
        (Width, Height) = (view.I32(0) / 8f, view.I32(4) / 8f);
        if (!(Width is >= 10 and <= 14400) || !(Height is >= 10 and <= 14400))
        {
            throw new ConversionException("The slides of this presentation have a size that can't be used.");
        }

        _firstNumber = view.Length >= 34 ? view.U16(32) : 1;
        TitlesAreBare = view.Length >= 38 && view.U8(37) != 0;

        var slides = new List<(int Object, int Id, List<List<ArtRecord>> Texts)>();
        var notes = new List<int>();
        foreach (var list in _file.Inside(_file.Document).Where(r => r.Kind == 0xFF0).ToList())
        {
            List<List<ArtRecord>>? texts = null;
            foreach (var record in _file.Inside(list))
            {
                if (record.Kind == 0x3F3 && record.Length >= 16)
                {
                    var one = _file.View(record);
                    var (number, id) = (one.I32(0), one.I32(12));
                    texts = [];
                    if (list.Number == 1)
                    {
                        _masterNumbers.TryAdd(id, number);
                    }
                    else if (list.Number == 2)
                    {
                        notes.Add(number);
                    }
                    else if (list.Number == 0 && slides.Count < MostSlides)
                    {
                        slides.Add((number, id, texts));
                        _slideNumbers.TryAdd(id, slides.Count);
                    }
                }
                else if (record.Kind == 0xF9F)
                {
                    texts?.Add([record]);
                }
                else if (texts is { Count: > 0 })
                {
                    texts[^1].Add(record);
                }
            }
        }

        foreach (var number in notes.Take(MostSlides))
        {
            ct.ThrowIfCancellationRequested();
            ReadNotes(number);
        }

        var result = new List<Slide>();
        foreach (var (number, id, texts) in slides)
        {
            ct.ThrowIfCancellationRequested();
            if (_file.Object(number) is { Kind: 0x3EE } record)
            {
                result.Add(new PptSlide(this, record, id, _firstNumber + result.Count, texts).Read(_notes.GetValueOrDefault(id), ct));
            }
            else
            {
                // Links count the slides, so a lost one keeps its place.
                result.Add(new Slide([]));
            }
        }

        if (result.Count == 0)
        {
            throw new ConversionException("This presentation has no slides.");
        }

        return new Deck(Width, Height, result) { Title = _file.Title, Author = _file.Author, Language = Language };
    }

    public int Number(int slide) => _slideNumbers.GetValueOrDefault(slide, 1);

    /// <summary>Files can claim more shapes than anyone could draw.</summary>
    public bool Room() => ++_count < 200_000;

    public string? Font(int index) => index >= 0 && index < _fonts.Count ? _fonts[index] : null;

    /// <summary>What the masters don't say about a kind of text.</summary>
    public LevelStyles? Style(int kind) => _styles.GetValueOrDefault(kind);

    public ArtRecord? More(int slide, int kind) => _more.TryGetValue((slide, kind), out var record) ? record : null;

    private void ReadSurroundings(ArtRecord box)
    {
        var letters = new LetterStyle { Size = 18 };
        var paragraph = new ParagraphStyle();
        ArtRecord? other = null;
        foreach (var record in _file.Inside(box))
        {
            var at = 0;
            switch (record.Kind)
            {
                case 0x7D5:
                    foreach (var font in _file.Inside(record).Where(r => r.Kind == 0xFB7).Take(10_000))
                    {
                        // Its number is its place in the list.
                        while (_fonts.Count <= font.Number)
                        {
                            _fonts.Add("Arial");
                        }

                        var name = _file.Text(font with { Length = Math.Min(64, font.Length) }).Trim();
                        _fonts[font.Number] = name.Length > 0 ? name : "Arial";
                    }

                    break;
                case 0xFA4:
                    letters = Try(() => LetterStyle.Read(_file.View(record), ref at)) is { } l ? l.Over(letters) : letters;
                    break;
                case 0xFA5:
                    paragraph = Try(() => ParagraphStyle.Read(_file.View(record), ref at)) ?? paragraph;
                    break;
                case 0xFA9 when record.Length >= 6:
                    var info = _file.View(record);
                    Language = Spoken(info, 0) ?? Language;
                    break;
                case 0xFA3:
                    other = record;
                    break;
            }
        }

        var all = LevelStyles.Of(paragraph, letters);
        _styles[-1] = all;
        if (other is { } style)
        {
            _styles[style.Number] = LevelStyles.Read(_file.View(style), style.Number, all);
        }
    }

    /// <summary>The language in a record that also has spelling marks.</summary>
    public static string? Spoken(ByteView view, int at)
    {
        var mask = view.U32(at);
        var number = (mask & 2) == 0 ? 0 : (int)view.U16(at + 4 + ((mask & 1) != 0 ? 2 : 0));
        try
        {
            return number is 0 or 0x400 ? null : CultureInfo.GetCultureInfo(number).Name;
        }
        catch (CultureNotFoundException)
        {
            return null;
        }
    }

    private static T? Try<T>(Func<T> read)
        where T : class
    {
        try
        {
            return read();
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private void ReadLinks(ArtRecord box)
    {
        foreach (var record in _file.Inside(box))
        {
            if (record.Kind != 0xFD7 || _file.Find(record, 0xFD3) is not { Length: >= 4 } id)
            {
                continue;
            }

            string target = string.Empty, place = string.Empty, words = string.Empty;
            foreach (var text in _file.Inside(record).Where(r => r.Kind == 0xFBA))
            {
                if (text.Number == 0)
                {
                    words = _file.Text(text);
                }
                else if (text.Number == 1)
                {
                    target = _file.Text(text);
                }
                else if (text.Number == 3)
                {
                    place = _file.Text(text);
                }
            }

            // When the address is what the slide says, it is only stored once.
            target = target.Length > 0 || place.Length > 0 ? target : words;
            _links[_file.View(id).U32(0)] = place.Length > 0 ? target + "#" + place : target;
        }
    }

    /// <summary>Where a click on a shape or on some words leads, or null.</summary>
    public string? Link(ArtRecord interactive, int slide)
    {
        if (_file.Find(interactive, 0xFF3) is not { Length: >= 13 } atom)
        {
            return null;
        }

        var view = _file.View(atom);
        var (action, jump) = (view.U8(8), view.U8(10));
        string? To(int number) => number >= 1 && number <= _slideNumbers.Count ? "#slide" + number.ToString(CultureInfo.InvariantCulture) : null;
        if (action == 3)
        {
            return To(jump switch { 1 => slide + 1, 2 => slide - 1, 3 => 1, 4 => _slideNumbers.Count, _ => 0 });
        }

        if (action != 4 || !_links.TryGetValue(view.U32(4), out var link))
        {
            return null;
        }

        // Links inside the file name a slide as "256,1,Title".
        var parts = link.TrimStart('#').Split(',');
        if (parts.Length >= 2 && int.TryParse(parts[0], out var id) && _slideNumbers.TryGetValue(id, out var number))
        {
            return To(number);
        }

        link = link.Contains(':', StringComparison.Ordinal) ? link : link.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? "http://" + link : link.Contains('@', StringComparison.Ordinal) ? "mailto:" + link : link;
        return Uri.TryCreate(link, UriKind.Absolute, out var address) && address.Scheme is "http" or "https" or "mailto" or "ftp" ? link : null;
    }

    public Footers? ReadFooters(ArtRecord? box)
    {
        if (box is not { } record || _file.Find(record, 0xFDA) is not { Length: >= 4 } atom)
        {
            return null;
        }

        var view = _file.View(atom);
        var flags = view.U16(2);
        string? date = null, header = null, footer = null;
        foreach (var text in _file.Inside(record).Where(r => r.Kind == 0xFBA))
        {
            switch (text.Number)
            {
                case 0:
                    date = _file.Text(text);
                    break;
                case 1:
                    header = _file.Text(text);
                    break;
                case 2:
                    footer = _file.Text(text);
                    break;
            }
        }

        var today = (flags & 2) != 0;
        return new Footers((flags & 1) != 0, (flags & 8) != 0, (flags & 16) != 0, (flags & 32) != 0, today ? PptText.Date(view.I16(0), Language) : date, header, footer);
    }

    /// <summary>The settings that PowerPoint 2000 added are hidden in "tags" with its name.</summary>
    public ArtRecord? Tag(ArtRecord box, string name)
    {
        foreach (var tags in _file.Inside(box).Where(r => r.Kind == 0x1388))
        {
            foreach (var tag in _file.Inside(tags).Where(r => r.Kind == 0x138A))
            {
                if (_file.Find(tag, 0xFBA) is { } title && _file.Text(title) == name && _file.Find(tag, 0x138B) is { } data)
                {
                    return data;
                }
            }
        }

        return null;
    }

    private void ReadMore(ArtRecord box)
    {
        if (Tag(box, "___PPT9") is not { } data)
        {
            return;
        }

        foreach (var outline in _file.Inside(data).Where(r => r.Kind == 0xFAE))
        {
            (int, int)? key = null;
            foreach (var record in _file.Inside(outline))
            {
                if (record.Kind == 0xFAF && record.Length >= 8)
                {
                    key = (_file.View(record).I32(0), _file.View(record).I32(4));
                }
                else if (record.Kind == 0xFAC && key is { } known)
                {
                    _more.TryAdd(known, record);
                }
            }
        }
    }

    private void ReadNotes(int number)
    {
        if (_file.Object(number) is not { Kind: 0x3F0 } record || _file.Find(record, 0x3F1) is not { Length: >= 4 } atom || _file.Find(record, 0x40C) is not { } box || _file.Find(box, 0xF002) is not { } drawing)
        {
            return;
        }

        var words = new List<string>();
        foreach (var shape in ArtDrawing.Read(_file.Bytes, drawing).Shapes.SelectMany(s => s.All()))
        {
            if (shape.Text is { } text && PptText.Read(_file, _file.Inside(text), null, _ => null) is { Kind: 2, Text.Length: > 0 } found)
            {
                words.Add(found.Text.Replace('\r', '\n').Replace('\v', '\n').Trim());
            }
        }

        if (words.Count > 0)
        {
            _notes.TryAdd(_file.View(atom).I32(0), string.Join('\n', words));
        }
    }

    public PptMaster? Master(int id) => Master(id, 0);

    private PptMaster? Master(int id, int depth)
    {
        if (_masters.TryGetValue(id, out var known) || depth > 3)
        {
            return known;
        }

        if (!_masterNumbers.TryGetValue(id, out var number) || _file.Object(number) is not { Kind: 0x3F8 or 0x3EE } record)
        {
            return _masters[id] = null;
        }

        var about = _file.Find(record, 0x3EF) is { Length: >= 22 } atom ? (int[])[_file.View(atom).I32(12), _file.View(atom).U16(20)] : [0, 7];
        var main = record.Kind == 0x3EE ? Master(about[0], depth + 1) : null;
        var drawing = _file.Find(record, 0x40C) is { } box && _file.Find(box, 0xF002) is { } inside ? ArtDrawing.Read(_file.Bytes, inside) : ArtDrawing.Empty;
        var styles = main?.Styles ?? [];
        if (main is null)
        {
            var records = _file.Inside(record).Where(r => r.Kind == 0xFA3).DistinctBy(r => r.Number).OrderBy(r => r.Number).ToList();
            foreach (var style in records)
            {
                // Bodies of other sizes are bodies, and centred titles are titles, apart from what they say themselves.
                var under = style.Number switch { 5 or 7 or 8 => styles.GetValueOrDefault(1), 6 => styles.GetValueOrDefault(0), _ => null };
                styles[style.Number] = LevelStyles.Read(_file.View(style), style.Number, under ?? Style(-1));
            }

            if (Tag(record, "___PPT9") is { } more)
            {
                foreach (var style in _file.Inside(more).Where(r => r.Kind == 0xFAD))
                {
                    styles.GetValueOrDefault(style.Number)?.ReadMore(_file.View(style), style.Number);
                }
            }
        }

        var shapes = new Dictionary<int, ArtShape>();
        foreach (var shape in drawing.Shapes.SelectMany(s => s.All()))
        {
            shapes.TryAdd(shape.Id, shape);
        }

        foreach (var shape in shapes.Values)
        {
            Connect(shape, main);
        }

        return _masters[id] = new PptMaster
        {
            Record = record,
            Drawing = drawing,
            Shapes = shapes,
            Styles = styles,
            Colors = Colors(record) ?? main?.Colors ?? Usual,
            Main = main,
            Flags = about[1],
            Footers = ReadFooters(_file.Inside(record).Where(r => r.Kind == 0xFD9).Select(r => (ArtRecord?)r).FirstOrDefault()),
        };
    }

    /// <summary>Shapes take what they don't say from a shape of the master, if they name one.</summary>
    /// <remarks>The settings that the file has for all drawings are only what the user's next shape would look like.</remarks>
    public void Connect(ArtShape shape, PptMaster? master)
    {
        shape.Settings.Master = shape.Settings.Get(0x301) is { } id && master is not null && master.Shapes.TryGetValue((int)id, out var above) && above != shape ? above.Settings : null;
    }

    public static readonly SKColor[] Usual = [SKColors.White, SKColors.Black, new(0x80, 0x80, 0x80), SKColors.Black, new(0xBB, 0xE0, 0xE3), new(0x33, 0x33, 0x99), new(0, 0x99, 0x99), new(0x99, 0xCC, 0)];

    /// <summary>Background, text, shadow, title, fill, accent, link and visited link.</summary>
    public SKColor[]? Colors(ArtRecord box)
    {
        foreach (var record in _file.Inside(box))
        {
            if (record is { Kind: 0x7F0, Number: 1, Length: >= 32 })
            {
                var bytes = _file.View(record).Bytes.ToArray();
                return [.. Enumerable.Range(0, 8).Select(i => new SKColor(bytes[i * 4], bytes[(i * 4) + 1], bytes[(i * 4) + 2]))];
            }
        }

        return null;
    }
}
