using System.Text;
using ConvertUltimator.Core.Converters.Documents.Layout;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Old;

/// <summary>What stands at the start of an RTF file for the text to refer to by number: fonts, colours, styles and lists.</summary>
internal sealed class RtfTables
{
    private const int Most = 40_000;
    private readonly Dictionary<int, Encoding> _encodings = [];
    private readonly Dictionary<int, ListLevel[]> _lists = [];
    private readonly Dictionary<int, (int List, Dictionary<int, RtfLevel> Own)> _uses = [];

    public Dictionary<int, RtfFont> Fonts { get; } = [];

    public List<SKColor?> Colors { get; } = [];

    public Dictionary<int, RtfStyle> Styles { get; } = [];

    /// <summary>For letters without a font that says better.</summary>
    public int CodePage { get; set; } = 1252;

    public int DefaultFont { get; set; }

    /// <summary>Null for the automatic colour.</summary>
    public SKColor? Color(int number) => number >= 0 && number < Colors.Count ? Colors[number] : null;

    public string? FontName(int number) => Fonts.TryGetValue(number, out var font) && font.Name.Length > 0 ? font.Name : null;

    public Encoding Encoding(int font)
    {
        var page = Fonts.TryGetValue(font, out var found) ? found.CodePage ?? CodePage : CodePage;
        if (!_encodings.TryGetValue(page, out var encoding))
        {
            encoding = page switch
            {
                42 => System.Text.Encoding.Latin1,
                65001 => System.Text.Encoding.UTF8,
                _ => null,
            };
            try
            {
                encoding ??= CodePagesEncodingProvider.Instance.GetEncoding(page) ?? CodePagesEncodingProvider.Instance.GetEncoding(1252)!;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
            {
                encoding = CodePagesEncodingProvider.Instance.GetEncoding(1252)!;
            }

            _encodings[page] = encoding;
        }

        return encoding;
    }

    public void AddFont(RtfFont font)
    {
        if (font.Number is { } number && Fonts.Count < Most)
        {
            font.Name = DocFonts.Known(font.Name.Trim().TrimEnd(';').Trim(), font.Other, font.Kind);
            Fonts[number] = font;
        }
    }

    public void AddStyle(int number, string name, int outline, RtfStyle style)
    {
        name = name.Trim().TrimEnd(';').Trim();
        if (name.Length == 0 || Styles.Count > Most)
        {
            return;
        }

        var heading = 0;
        if (name.StartsWith("heading ", StringComparison.OrdinalIgnoreCase) && name.Length == 9 && name[8] is >= '1' and <= '9')
        {
            heading = name[8] - '0';
            name = "Heading " + heading;
        }
        else if (outline is >= 0 and < 9)
        {
            heading = outline + 1;
        }

        (style.Name, style.Heading) = (name, heading);
        Styles[number] = style;
    }

    /// <summary>What a style and those it is based on say, the oldest first.</summary>
    public IEnumerable<(string Word, int Number, bool HasNumber)> Words(int style)
    {
        var chain = new List<RtfStyle>();
        while (chain.Count < 20 && Styles.TryGetValue(style, out var next) && !chain.Contains(next))
        {
            chain.Add(next);
            style = next.Base;
        }

        return chain.AsEnumerable().Reverse().SelectMany(s => s.Words);
    }

    public void AddList(int id, List<RtfLevel> levels)
    {
        if (levels.Count > 0 && _lists.Count < Most)
        {
            _lists[id] = [.. levels.Take(9).Select(l => l.Build(this))];
        }
    }

    public void AddUse(int number, int list, Dictionary<int, RtfLevel> own)
    {
        if (_uses.Count < Most)
        {
            _uses[number] = (list, own);
        }
    }

    /// <summary>The levels behind the number that a paragraph gives, and what it counts together with.</summary>
    public (int Counts, ListLevel[] Levels)? List(int use)
    {
        if (!_uses.TryGetValue(use, out var found) || !_lists.TryGetValue(found.List, out var levels))
        {
            return null;
        }

        if (found.Own.Count == 0)
        {
            return (found.List, levels);
        }

        levels = [.. levels];
        foreach (var (level, own) in found.Own)
        {
            if (level < levels.Length)
            {
                levels[level] = own.IsWhole ? own.Build(this) : levels[level] with { Start = own.Start ?? levels[level].Start };
            }
        }

        // A list that starts anew counts by itself; the numbers of lists are far from these.
        return (int.MinValue + use, levels);
    }
}

internal sealed class RtfStyle
{
    public string Name { get; set; } = "Normal";

    /// <summary>1 to 9 for headings, 0 for text.</summary>
    public int Heading { get; set; }

    /// <summary>The number of the style it is based on.</summary>
    public int Base { get; set; } = -1;

    public List<(string Word, int Number, bool HasNumber)> Words { get; } = [];
}

internal sealed class RtfFont
{
    public int? Number { get; set; }

    public string Name { get; set; } = "";

    public string? Other { get; set; }

    /// <summary>1 for fonts like Times, 2 like Arial, 3 like Courier.</summary>
    public int Kind { get; set; }

    /// <summary>Null for the one of the whole file.</summary>
    public int? CodePage { get; set; }

    public void Charset(int number) => CodePage = number switch
    {
        1 => null,
        2 => 42,
        _ => DocFonts.CodePage(number),
    };
}

/// <summary>A level of a list while it is read.</summary>
internal sealed class RtfLevel
{
    private readonly List<(string Word, int Number, bool HasNumber)> _words = [];

    public int? Start { get; set; }

    public int Format { get; set; }

    public int Side { get; set; }

    public int Follow { get; set; }

    public bool Plain { get; set; }

    public bool GoesOn { get; set; }

    /// <summary>With its length in front and a semicolon behind.</summary>
    public string Text { get; set; } = "";

    /// <summary>It says everything itself, and not only where it starts.</summary>
    public bool IsWhole { get; set; }

    public void Word(string word, int number, bool hasNumber)
    {
        if (_words.Count < 100)
        {
            _words.Add((word, number, hasNumber));
        }
    }

    public ListLevel Build(RtfTables tables)
    {
        var text = Text.TrimEnd(';');
        text = text.Length > 1 ? text[1..Math.Min(text.Length, Math.Max(1, text[0] + 1))] : "";
        (string Word, int Number, bool HasNumber)[] words = [.. _words];
        return new ListLevel
        {
            Start = Math.Clamp(Start ?? 1, 0, 1_000_000),
            Format = Format,
            Text = text,
            Follow = Follow switch
            {
                1 => ListFollow.Space,
                2 => ListFollow.Nothing,
                _ => ListFollow.Tab,
            },
            Side = Side switch
            {
                1 => Layout.Side.Center,
                2 => Layout.Side.Right,
                _ => Layout.Side.Left,
            },
            Plain = Plain,
            GoesOn = GoesOn,
            Letters = state =>
            {
                foreach (var (word, number, has) in words)
                {
                    RtfLooks.Letter(state, tables, word, number, !has || number != 0, usual: true, bi: true);
                }
            },
            Indents = state =>
            {
                foreach (var (word, number, _) in words)
                {
                    if (word is "li" or "lin")
                    {
                        state.Start = number;
                    }
                    else if (word == "fi")
                    {
                        state.First = number;
                    }
                }
            },
        };
    }
}
