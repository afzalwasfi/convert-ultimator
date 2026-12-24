using System.Globalization;
using ConvertUltimator.Core.Converters.Documents.Layout;

namespace ConvertUltimator.Core.Converters.Documents.Slides;

/// <summary>Writes the numbers of lists.</summary>
internal static class ListNumbers
{
    /// <param name="type">The DrawingML name, such as "alphaLcParenR".</param>
    public static (string Text, NumberKind Kind) Write(string type, int number)
    {
        var kind = type.StartsWith("alphaLc", StringComparison.Ordinal) ? NumberKind.LowerLetter
            : type.StartsWith("alphaUc", StringComparison.Ordinal) ? NumberKind.UpperLetter
            : type.StartsWith("romanLc", StringComparison.Ordinal) ? NumberKind.LowerRoman
            : type.StartsWith("romanUc", StringComparison.Ordinal) ? NumberKind.UpperRoman
            : NumberKind.Decimal;
        if (type.StartsWith("circleNum", StringComparison.Ordinal) && number is >= 1 and <= 20)
        {
            return (((char)(0x245F + number)).ToString(), kind);
        }

        var text = Write(kind, number);
        return (type.EndsWith("ParenBoth", StringComparison.Ordinal) ? $"({text})" : type.EndsWith("ParenR", StringComparison.Ordinal) ? text + ")" : type.EndsWith("Plain", StringComparison.Ordinal) ? text : type.EndsWith("Minus", StringComparison.Ordinal) ? $"- {text} -" : text + ".", kind);
    }

    /// <summary>The DrawingML name for a number that is written like this one.</summary>
    public static string TypeOf(ListMark mark)
    {
        var kind = mark.Kind switch { NumberKind.LowerLetter => "alphaLc", NumberKind.UpperLetter => "alphaUc", NumberKind.LowerRoman => "romanLc", NumberKind.UpperRoman => "romanUc", _ => "arabic" };
        return kind + (mark.Text.StartsWith('(') && mark.Text.EndsWith(')') ? "ParenBoth" : mark.Text.EndsWith(')') ? "ParenR" : mark.Text.EndsWith('.') || kind != "arabic" ? "Period" : "Plain");
    }

    /// <summary>Whether a list that counts by itself would write this number, unlike "2.1.3".</summary>
    public static bool Counts(ListMark mark) => mark.Ordered && mark.Number is >= 1 and <= 32767 && Write(TypeOf(mark), mark.Number).Text == mark.Text;

    public static string Write(NumberKind kind, int number) => kind switch
    {
        NumberKind.LowerLetter => Letters(number).ToLowerInvariant(),
        NumberKind.UpperLetter => Letters(number),
        NumberKind.LowerRoman => Roman(number).ToLowerInvariant(),
        NumberKind.UpperRoman => Roman(number),
        _ => number.ToString(CultureInfo.InvariantCulture),
    };

    /// <summary>After z comes aa, then bb.</summary>
    private static string Letters(int number) => number < 1 ? "0" : new string((char)('A' + ((number - 1) % 26)), Math.Min(20, ((number - 1) / 26) + 1));

    private static string Roman(int number)
    {
        if (number is < 1 or > 3999)
        {
            return number.ToString(CultureInfo.InvariantCulture);
        }

        var text = string.Empty;
        foreach (var (value, sign) in new[] { (1000, "M"), (900, "CM"), (500, "D"), (400, "CD"), (100, "C"), (90, "XC"), (50, "L"), (40, "XL"), (10, "X"), (9, "IX"), (5, "V"), (4, "IV"), (1, "I") })
        {
            for (; number >= value; number -= value)
            {
                text += sign;
            }
        }

        return text;
    }
}
