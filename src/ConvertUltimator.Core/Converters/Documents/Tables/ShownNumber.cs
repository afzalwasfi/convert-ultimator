using System.Globalization;
using System.Text;

namespace ConvertUltimator.Core.Converters.Documents.Tables;

internal enum ShownKind
{
    General,
    Date,
    Time,
    DateTime,
    Percent,
    Fixed,
    Padded,
}

/// <summary>How a number of a workbook looks where only text can be kept: exact, and the same on every computer.</summary>
/// <param name="Digits">Decimals, or for <see cref="ShownKind.Padded"/> the length.</param>
internal readonly record struct ShownNumber(ShownKind Kind, int Digits = 0)
{
    /// <param name="value">As it stands in the file.</param>
    public string Show(string value, bool from1904) => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? Show(number, from1904) : value;

    public string Show(double number, bool from1904)
    {
        switch (Kind)
        {
            case ShownKind.Date or ShownKind.Time or ShownKind.DateTime when number is >= 0 and < 2_958_466:
                // Excel believes 1900 was a leap year, so days before March are one off.
                var day = new DateTime(1899, 12, 30).AddSeconds(Math.Round((number + (from1904 ? 1462 : number < 60 ? 1 : 0)) * 86400));
                return Kind == ShownKind.Time && number < 1 ? day.ToString("HH:mm:ss", CultureInfo.InvariantCulture)
                    : day.ToString(Kind == ShownKind.Date && day.TimeOfDay == TimeSpan.Zero ? "yyyy-MM-dd" : "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            case ShownKind.Percent:
                return Decimals(number * 100, Digits) + "%";
            case ShownKind.Fixed:
                return Decimals(number, Digits);
            case ShownKind.Padded when number == Math.Floor(number) && Math.Abs(number) < 1e15:
                return ((long)number).ToString("D" + Digits.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
            default:
                return Plain(number);
        }
    }

    /// <summary>With at least the shown decimals, but never dropping any that are there.</summary>
    private static string Decimals(double number, int digits)
    {
        var plain = Plain(number);
        if (plain.Contains('E'))
        {
            return plain;
        }

        var dot = plain.IndexOf('.');
        var have = dot < 0 ? 0 : plain.Length - dot - 1;
        return have >= digits ? plain : plain + (dot < 0 ? "." : string.Empty) + new string('0', digits - have);
    }

    /// <summary>15 digits, like Excel: 0.1 + 0.2 is 0.3, not 0.30000000000000004.</summary>
    private static string Plain(double number)
    {
        var text = number.ToString("G15", CultureInfo.InvariantCulture);
        return text.Contains('E') && Math.Abs(number) is < 1e15 and > 1e-10 ? ((decimal)number).ToString("0.###############", CultureInfo.InvariantCulture) : text;
    }

    /// <param name="code">As in Excel: 0.00, yyyy-mm-dd.</param>
    public static ShownNumber Of(string code)
    {
        // Only the part for positive numbers, without colours, currencies and words in quotes.
        var bare = new StringBuilder();
        for (var i = 0; i < code.Length && code[i] != ';'; i++)
        {
            switch (code[i])
            {
                case '"': i = code.IndexOf('"', i + 1) is var q and > 0 ? q : code.Length; break;
                case '[':
                    var end = code.IndexOf(']', i) is var b and > 0 ? b : code.Length;
                    bare.Append(code.AsSpan(i, Math.Min(end + 1, code.Length) - i) is "[h]" or "[hh]" or "[H]" or "[HH]" ? "h" : string.Empty);
                    i = end;
                    break;
                case '\\' or '_' or '*': i++; break;
                default: bare.Append(char.ToLowerInvariant(code[i])); break;
            }
        }

        var text = bare.ToString();
        if (text.Contains("general", StringComparison.Ordinal))
        {
            return default;
        }

        var date = text.AsSpan().IndexOfAny('y', 'd') >= 0;
        var time = text.AsSpan().IndexOfAny('h', 's') >= 0;
        if (date || time || (text.Contains('m') && !text.Contains('0') && !text.Contains('#')))
        {
            return new ShownNumber(date && time ? ShownKind.DateTime : time ? ShownKind.Time : ShownKind.Date);
        }

        var digits = text.IndexOf('.') is var dot and >= 0 ? text.Skip(dot + 1).TakeWhile(c => c == '0').Count() : 0;
        return text.Contains('%') ? new ShownNumber(ShownKind.Percent, digits)
            : digits > 0 ? new ShownNumber(ShownKind.Fixed, digits)
            : text.Length > 1 && text.All(c => c == '0') ? new ShownNumber(ShownKind.Padded, Math.Min(text.Length, 40))
            : default;
    }
}
