using System.Globalization;
using System.Text;
using ConvertUltimator.Core.Converters.Documents.Layout;

namespace ConvertUltimator.Core.Converters.Documents.Old;

/// <summary>One of the nine levels of a list.</summary>
internal sealed record ListLevel
{
    public int Start { get; init; } = 1;

    /// <summary>Word's number for how numbers are written: 0 for 1 2 3, 1 for I II III, 23 for a bullet, 255 for none.</summary>
    public int Format { get; init; }

    /// <summary>What stands in front, where letters below 9 are places for the number of that level.</summary>
    public string Text { get; init; } = "";

    public ListFollow Follow { get; init; }

    public Side Side { get; init; } = Side.Left;

    /// <summary>All numbers are written 1 2 3, whatever the levels above say.</summary>
    public bool Plain { get; init; }

    public bool GoesOn { get; init; }

    public Action<LetterState> Letters { get; init; } = _ => { };

    public Action<ParagraphState> Indents { get; init; } = _ => { };
}

/// <summary>Counts the paragraphs of lists. Old files only say which list and level a paragraph is in.</summary>
internal sealed class ListCounter
{
    private readonly Dictionary<int, int[]> _counts = [];

    /// <param name="list">Paragraphs that count on share it.</param>
    /// <param name="levels">All levels, for numbers such as 1.2.3.</param>
    /// <returns>The text to show and the number in it.</returns>
    public (string Text, int Number) Next(int list, IReadOnlyList<ListLevel> levels, int level)
    {
        level = Math.Clamp(level, 0, levels.Count - 1);
        if (!_counts.TryGetValue(list, out var counts))
        {
            _counts[list] = counts = new int[9];
            Array.Fill(counts, int.MinValue);
        }

        var own = levels[level];
        counts[level] = counts[level] == int.MinValue ? own.Start : Math.Min(counts[level] + 1, 1_000_000);
        for (var i = level + 1; i < 9; i++)
        {
            if (i >= levels.Count || !levels[i].GoesOn)
            {
                counts[i] = int.MinValue;
            }
        }

        if (own.Format is 23)
        {
            return (own.Text, 0);
        }

        var text = new StringBuilder();
        foreach (var letter in own.Text)
        {
            if (letter >= 9)
            {
                text.Append(letter);
            }
            else if (letter < levels.Count)
            {
                var number = counts[letter] == int.MinValue ? levels[letter].Start : counts[letter];
                text.Append(Write(number, own.Plain && letter != level && levels[letter].Format != 22 ? 0 : levels[letter].Format));
            }
        }

        return (text.ToString(), counts[level]);
    }

    public static NumberKind Kind(int format) => format switch
    {
        1 => NumberKind.UpperRoman,
        2 => NumberKind.LowerRoman,
        3 => NumberKind.UpperLetter,
        4 => NumberKind.LowerLetter,
        _ => NumberKind.Decimal,
    };

    public static string Write(int number, int format) => format switch
    {
        1 or 2 or 3 or 4 => Numbering.Text(number, Kind(format)),
        5 => number.ToString(CultureInfo.InvariantCulture) + Ordinal(number),
        6 => Words(number),
        7 => OrdinalWords(number),
        22 => number.ToString("00", CultureInfo.InvariantCulture),
        23 or 255 => "",
        _ => number.ToString(CultureInfo.InvariantCulture),
    };

    private static string Ordinal(int number) => (number % 100) is >= 11 and <= 13 ? "th" : (number % 10) switch
    {
        1 => "st",
        2 => "nd",
        3 => "rd",
        _ => "th",
    };

    private static readonly string[] Small =
    [
        "zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten", "eleven", "twelve", "thirteen", "fourteen", "fifteen", "sixteen",
        "seventeen", "eighteen", "nineteen",
    ];

    private static readonly string[] Tens = ["", "", "twenty", "thirty", "forty", "fifty", "sixty", "seventy", "eighty", "ninety"];

    private static string Words(int number)
    {
        var text = number switch
        {
            < 0 or > 999_999 => number.ToString(CultureInfo.InvariantCulture),
            < 20 => Small[number],
            < 100 => Tens[number / 10] + (number % 10 == 0 ? "" : "-" + Small[number % 10]),
            < 1000 => Small[number / 100] + " hundred" + (number % 100 == 0 ? "" : " " + Words(number % 100).ToLowerInvariant()),
            _ => Words(number / 1000) + " thousand" + (number % 1000 == 0 ? "" : " " + Words(number % 1000).ToLowerInvariant()),
        };
        return char.ToUpperInvariant(text[0]) + text[1..];
    }

    private static string OrdinalWords(int number)
    {
        var text = Words(number);
        (string From, string To)[] odd = [("one", "first"), ("two", "second"), ("three", "third"), ("five", "fifth"), ("eight", "eighth"), ("nine", "ninth"), ("twelve", "twelfth"), ("y", "ieth")];
        foreach (var (from, to) in odd)
        {
            if (text.EndsWith(from, StringComparison.OrdinalIgnoreCase))
            {
                text = text[..^from.Length] + to;
                return char.ToUpperInvariant(text[0]) + text[1..];
            }
        }

        return text + "th";
    }
}
