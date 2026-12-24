namespace ConvertUltimator.Core.Converters.Documents.Words;

/// <summary>Office files name a font for each of these kinds.</summary>
internal enum Letters
{
    Latin,
    EastAsian,

    /// <summary>In a run that says so: with the size and weight for such letters.</summary>
    Complex,

    /// <summary>Such letters in a run that doesn't say it.</summary>
    Arabic,
}

internal static class LetterKind
{
    /// <param name="complex">The run says that it is of the complex kind.</param>
    /// <param name="before">The kind of the letter before, which spaces take over.</param>
    public static Letters Of(string text, int at, bool complex, Letters before) => complex ? Letters.Complex : text[at] switch
    {
        ' ' => before,
        < '\u0590' => Letters.Latin,
        < '\u0900' or (>= '\uFB1D' and <= '\uFDFF') or (>= '\uFE70' and <= '\uFEFC') => Letters.Arabic,
        (>= '\u2E80' and <= '\uA4CF') or (>= '\uAC00' and <= '\uD7AF') or (>= '\uF900' and <= '\uFAFF') or (>= '\uFF00' and <= '\uFFEF') or (>= '\u1100' and <= '\u11FF') => Letters.EastAsian,
        (>= '\uD840' and <= '\uD87F') => Letters.EastAsian,
        (>= '\uDC00' and <= '\uDFFF') => before,
        _ => Letters.Latin,
    };
}
