using System.Text;
using ConvertUltimator.Core.Converters.Documents.Layout;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Old;

/// <summary>Collects the letters and other things of one paragraph.</summary>
internal sealed class TextMaker
{
    private readonly List<Piece> _pieces = [];
    private readonly StringBuilder _text = new();
    private readonly Dictionary<(LetterState State, Kind Kind, string? Link), Look> _looks = [];
    private Look? _look;

    private enum Kind
    {
        Usual,
        Far,
        Bi,
    }

    public bool IsEmpty => _pieces.Count == 0 && _text.Length == 0;

    /// <summary>Behind the paragraph, for letters whose colour depends on it.</summary>
    public SKColor? Behind { get; set; }

    public void Add(Piece piece)
    {
        Flush();
        _pieces.Add(piece);
    }

    public void Insert(IReadOnlyList<Piece> pieces)
    {
        Flush();
        _pieces.InsertRange(0, pieces);
    }

    public void Text(ReadOnlySpan<char> text, LetterState state, string? link = null)
    {
        if (state.Hidden || state.Deleted)
        {
            return;
        }

        if (state.Symbol is { } symbol)
        {
            foreach (var _ in text)
            {
                Sign(symbol.Font, symbol.Letter, state, link);
            }

            return;
        }

        if (SymbolLetters.IsSigns(state.Font))
        {
            foreach (var letter in text)
            {
                if (letter is ' ' or '\u00A0')
                {
                    Put([letter], Look(state, Kind.Usual, link));
                }
                else
                {
                    // Real letters that ended up in such a font are shown in another one, as every program does.
                    Sign(state.Font!, letter, state, link);
                }
            }

            return;
        }

        var from = 0;
        var kind = Of(text, 0, state, Kind.Usual);
        for (var i = 1; i < text.Length; i++)
        {
            var next = Of(text, i, state, kind);
            if (next != kind)
            {
                Put(text[from..i], Look(state, kind, link));
                (from, kind) = (i, next);
            }
        }

        if (from < text.Length)
        {
            Put(text[from..], Look(state, kind, link));
        }
    }

    public void Tab(LetterState state)
    {
        if (!state.Hidden && !state.Deleted)
        {
            Add(new TabPiece(Look(state)));
        }
    }

    public void Line(LetterState state)
    {
        if (!state.Hidden && !state.Deleted)
        {
            Add(new LinePiece(Look(state)));
        }
    }

    public List<Piece> Take()
    {
        Flush();
        List<Piece> pieces = [.. _pieces];
        _pieces.Clear();
        _looks.Clear();
        return pieces;
    }

    public Look Look(LetterState state, string? link = null) => Look(state, state.RightToLeft ? Kind.Bi : Kind.Usual, link);

    private Look Look(LetterState state, Kind kind, string? link)
    {
        if (_looks.TryGetValue((state, kind, link), out var known))
        {
            return known;
        }

        var bi = kind == Kind.Bi;
        var size = Math.Clamp(bi ? state.BiSize : state.Size, 2, 3276) / 2f;
        var back = state.Highlight ?? state.Shade;
        var font = (kind switch
        {
            Kind.Far => state.FarFont ?? state.Font,
            Kind.Bi => state.BiFont ?? state.Font,
            _ => state.Font,
        }) ?? "Times New Roman";
        return _looks[(state, kind, link)] = new Look
        {
            Font = font,
            Size = size,
            Color = state.Color ?? OnTop(back ?? Behind),
            Bold = bi ? state.BiBold : state.Bold,
            Italic = bi ? state.BiItalic : state.Italic,
            Underline = state.Underline,
            Strike = state.Strike,
            Back = back,
            Script = state.Script,
            Case = state.Caps ? Case.Upper : state.SmallCaps ? Case.Small : Case.AsIs,
            Rise = state.Rise / 2f,
            Spacing = state.Spacing / 20f,
            Stretch = Math.Clamp(state.Stretch, 1, 600) / 100f,
            Link = link,
        };
    }

    /// <summary>Automatic colour is white on what is dark.</summary>
    public static SKColor OnTop(SKColor? behind) =>
        behind is { Alpha: > 128 } color && ((color.Red * 299) + (color.Green * 587) + (color.Blue * 114)) / 1000 < 60 ? SKColors.White : SKColors.Black;

    private void Sign(string font, char letter, LetterState state, string? link)
    {
        if (letter is >= '\u0100' and < '\uE000' && !SymbolLetters.IsSigns(font))
        {
            Put([letter], Look(state, Kind.Usual, link) with { Font = font });
        }
        else if (SymbolLetters.Find(font, letter) is { } real)
        {
            var look = Look(state, Kind.Usual, link);
            Put([real], SymbolLetters.IsSigns(look.Font) ? look with { Font = "Times New Roman" } : look);
        }
        else if (SymbolLetters.IsSigns(font) && letter is >= ' ' and <= '\u00FF')
        {
            Put([(char)(0xF000 | letter)], Look(state, Kind.Usual, link) with { Font = font });
        }
        else
        {
            Put([letter], Look(state, Kind.Usual, link) with { Font = SymbolLetters.IsSigns(font) && letter is < '\uE000' or > '\uF8FF' ? "Times New Roman" : font });
        }
    }

    private void Put(ReadOnlySpan<char> text, Look look)
    {
        if (_look is not null && !ReferenceEquals(_look, look) && _look != look)
        {
            Flush();
        }

        _look = look;
        _text.Append(text);
    }

    private void Flush()
    {
        if (_text.Length > 0)
        {
            _pieces.Add(new TextPiece(_text.ToString(), _look!));
            _text.Clear();
        }

        _look = null;
    }

    private static Kind Of(ReadOnlySpan<char> text, int at, LetterState state, Kind before)
    {
        var letter = text[at];
        if (state.RightToLeft || letter is >= '\u0590' and <= '\u08FF' or >= '\uFB1D' and <= '\uFDFF' or >= '\uFE70' and <= '\uFEFE' or >= '\u0E00' and <= '\u0E7F')
        {
            return Kind.Bi;
        }

        if (letter is >= '\u2E80' and <= '\uD7AF' or >= '\uF900' and <= '\uFAFF' or >= '\uFF00' and <= '\uFFEF')
        {
            return Kind.Far;
        }

        // The spaces inside such text keep to it; a new run for each would only slow things down.
        return letter == ' ' ? before : Kind.Usual;
    }
}
