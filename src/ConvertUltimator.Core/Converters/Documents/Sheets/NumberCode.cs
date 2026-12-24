using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Sheets;

/// <param name="Fill">Where a letter is repeated until the cell is full, or -1. In amounts this puts the currency on the left and the number on the right.</param>
/// <param name="TooLong">A date before 1900: there is nothing sensible to show.</param>
internal readonly record struct ShownText(string Text, SKColor? Color = null, int Fill = -1, char With = ' ', bool TooLong = false);

/// <summary>Shows numbers the way a format code such as #,##0.00;[Red]-#,##0.00 or d mmm yyyy asks for.</summary>
internal sealed class NumberCode
{
    public const string General = "General";

    /// <summary>The short date of this computer: Excel's format 14, and 22 with the time.</summary>
    public const string ShortDate = "[$-short]m/d/yyyy";
    public const string ShortDateTime = "[$-short]m/d/yyyy h:mm";

    private const int MostKnown = 5000;
    private static readonly ConcurrentDictionary<string, NumberCode> Known = new(StringComparer.Ordinal);

    /// <summary>What each number stands for in files that don't write the code out.</summary>
    private static readonly Dictionary<int, string> BuiltIn = new()
    {
        [0] = General, [1] = "0", [2] = "0.00", [3] = "#,##0", [4] = "#,##0.00",
        [5] = "\"$\"#,##0_);\\(\"$\"#,##0\\)", [6] = "\"$\"#,##0_);[Red]\\(\"$\"#,##0\\)", [7] = "\"$\"#,##0.00_);\\(\"$\"#,##0.00\\)", [8] = "\"$\"#,##0.00_);[Red]\\(\"$\"#,##0.00\\)",
        [9] = "0%", [10] = "0.00%", [11] = "0.00E+00", [12] = "# ?/?", [13] = "# ??/??",
        [14] = ShortDate, [15] = "d-mmm-yy", [16] = "d-mmm", [17] = "mmm-yy", [18] = "h:mm AM/PM", [19] = "h:mm:ss AM/PM", [20] = "h:mm", [21] = "h:mm:ss", [22] = ShortDateTime,
        [37] = "#,##0_);\\(#,##0\\)", [38] = "#,##0_);[Red]\\(#,##0\\)", [39] = "#,##0.00_);\\(#,##0.00\\)", [40] = "#,##0.00_);[Red]\\(#,##0.00\\)",
        [41] = "_(* #,##0_);_(* \\(#,##0\\);_(* \"-\"_);_(@_)", [42] = "_(\"$\"* #,##0_);_(\"$\"* \\(#,##0\\);_(\"$\"* \"-\"_);_(@_)",
        [43] = "_(* #,##0.00_);_(* \\(#,##0.00\\);_(* \"-\"??_);_(@_)", [44] = "_(\"$\"* #,##0.00_);_(\"$\"* \\(#,##0.00\\);_(\"$\"* \"-\"??_);_(@_)",
        [45] = "mm:ss", [46] = "[h]:mm:ss", [47] = "mm:ss.0", [48] = "##0.0E+0", [49] = "@",
    };

    private readonly List<Section> _sections = [];
    private readonly bool _short;

    private NumberCode(string code)
    {
        _short = code is ShortDate or ShortDateTime;
        foreach (var part in Split(code).Take(4))
        {
            _sections.Add(new Section(part));
        }
    }

    private enum Part
    {
        Words,
        Zero,
        Hash,
        Question,
        Dot,
        Comma,
        Percent,
        Exponent,
        Slash,
        Text,
        General,
        Fill,
        Year,
        Month,
        Minute,
        Day,
        Hour,
        Second,
        Fraction,
        HalfDay,
        AllHours,
        AllMinutes,
        AllSeconds,
    }

    public static string FromId(int id) => BuiltIn.TryGetValue(id, out var code) ? code : id is >= 27 and <= 36 or >= 50 and <= 58 ? ShortDate : General;

    /// <returns>The number of a code that every program knows, or -1.</returns>
    public static int ToId(string code)
    {
        foreach (var (id, known) in BuiltIn)
        {
            if (known == code)
            {
                return id;
            }
        }

        return -1;
    }

    public static NumberCode Get(string code)
    {
        if (Known.TryGetValue(code, out var known))
        {
            return known;
        }

        if (Known.Count > MostKnown)
        {
            Known.Clear();
        }

        return Known[code] = new NumberCode(code.Length > 1000 ? General : code);
    }

    public bool IsDate => _sections[0].IsDate;

    /// <summary>Hours that go past 24, or a date without them.</summary>
    public (bool Day, bool Time, bool Elapsed) DateParts => (_sections[0].Any(Part.Year, Part.Month, Part.Day), _sections[0].Any(Part.Hour, Part.Minute, Part.Second, Part.AllHours, Part.AllMinutes, Part.AllSeconds), _sections[0].Any(Part.AllHours, Part.AllMinutes, Part.AllSeconds));

    public bool IsPercent => _sections[0].Percents > 0;

    public bool IsGeneral => _sections[0].Any(Part.General);

    public static ShownText Show(in SheetCell cell, string code, Workbook book) => cell.Kind switch
    {
        CellKind.Number => Get(code).Show(cell.Number, book.From1904, book.Culture),
        CellKind.Text => Get(code).Show(cell.Text),
        CellKind.Flag => new ShownText(cell.Number != 0 ? "TRUE" : "FALSE"),
        CellKind.Error => new ShownText(cell.Text),
        _ => new ShownText(string.Empty),
    };

    public ShownText Show(string text)
    {
        // Words only get a format of their own when there are four parts, or one that says @.
        var section = _sections.Count == 4 ? _sections[3] : _sections.FirstOrDefault(s => s.Any(Part.Text));
        if (section is null || !section.Any(Part.Text))
        {
            return section is not null && _sections.Count == 4 ? new ShownText(section.Plain(), section.Color) : new ShownText(text);
        }

        var shown = new StringBuilder();
        var (fill, with) = (-1, ' ');
        foreach (var (part, words) in section.Parts)
        {
            switch (part)
            {
                case Part.Text: shown.Append(text); break;
                case Part.Words: shown.Append(words); break;
                case Part.Fill: (fill, with) = (shown.Length, words[0]); break;
            }
        }

        return new ShownText(shown.ToString(), section.Color, fill, with);
    }

    public ShownText Show(double number, bool from1904, CultureInfo culture)
    {
        if (double.IsNaN(number) || double.IsInfinity(number))
        {
            return new ShownText("#NUM!");
        }

        var (section, sign) = Choose(number);
        if (section.IsEmpty)
        {
            return new ShownText(sign ? "-" : string.Empty, section.Color);
        }

        if (section.IsDate)
        {
            return section.Date(number, from1904, section.Culture ?? culture, _short);
        }

        return section.Number(Math.Abs(number), sign, culture);
    }

    /// <summary>A number without a format, in at most this many characters besides the minus.</summary>
    public static string Usual(double number, CultureInfo culture, int most = 11)
    {
        if (number == 0)
        {
            return "0";
        }

        var size = Math.Abs(number);
        var minus = number < 0 ? "-" : string.Empty;
        if (size < 1e15)
        {
            var exact = (decimal)size;
            var whole = Math.Truncate(exact).ToString(CultureInfo.InvariantCulture).Length;
            if (whole <= most && size < 1e11)
            {
                var places = Math.Clamp(most - whole - 1, 0, 9);
                var near = Math.Round(exact, places, MidpointRounding.AwayFromZero);
                if (size >= 1e-4 || near == exact)
                {
                    var text = near.ToString("0.##########", CultureInfo.InvariantCulture);
                    if (text.Length <= most && (near != 0 || most < 5))
                    {
                        return near == 0 ? "0" : minus + text.Replace(".", Point(culture), StringComparison.Ordinal);
                    }
                }
            }
        }

        // 1.23457E+11: what isn't needed for the exponent goes to the digits.
        var exponent = size.ToString("0E+00", CultureInfo.InvariantCulture);
        var tail = exponent.Length - 1;
        var digits = Math.Clamp(most - tail - 2, 0, 5);
        return minus + size.ToString("0." + new string('#', digits) + "E+00", CultureInfo.InvariantCulture).Replace(".", Point(culture), StringComparison.Ordinal);
    }

    private static string Point(CultureInfo culture) => culture.NumberFormat.NumberDecimalSeparator is "," ? "," : ".";

    private static string Thousands(CultureInfo culture) => culture.NumberFormat.NumberGroupSeparator is { Length: 1 } sign && sign != Point(culture) ? sign : ",";

    private (Section Section, bool Sign) Choose(double number)
    {
        if (_sections.Any(s => s.Test is not null))
        {
            for (var i = 0; i < Math.Min(3, _sections.Count); i++)
            {
                if (_sections[i].Test is not { } test || test(number))
                {
                    // [<100]0;0 has no part that is only for negative numbers.
                    return (_sections[i], number < 0 && (i == 0 || _sections[i].Test is not null || _sections.Count < 3));
                }
            }

            return (_sections[^1], number < 0);
        }

        return _sections.Count switch
        {
            1 => (_sections[0], number < 0),
            2 => number < 0 ? (_sections[1], false) : (_sections[0], false),
            _ => number < 0 ? (_sections[1], false) : number > 0 ? (_sections[0], false) : (_sections[2], false),
        };
    }

    private static List<string> Split(string code)
    {
        var parts = new List<string>();
        var from = 0;
        for (var i = 0; i < code.Length; i++)
        {
            switch (code[i])
            {
                case '"': i = code.IndexOf('"', i + 1) is var q and > 0 ? q : code.Length; break;
                case '[': i = code.IndexOf(']', i + 1) is var b and > 0 ? b : i; break;
                case '\\' or '_' or '*': i++; break;
                case ';':
                    parts.Add(code[from..i]);
                    from = i + 1;
                    break;
            }
        }

        parts.Add(from <= code.Length ? code[from..] : string.Empty);
        return parts;
    }

    private sealed class Section
    {
        private bool _group;
        private int _thousands;

        public Section(string code)
        {
            Read(code);
            Settle();
        }

        public List<(Part Part, string Words)> Parts { get; } = [];

        public SKColor? Color { get; private set; }

        public Func<double, bool>? Test { get; private set; }

        public CultureInfo? Culture { get; private set; }

        public bool IsDate { get; private set; }

        public int Percents { get; private set; }

        public bool IsEmpty => Parts.Count == 0;

        public bool Any(params ReadOnlySpan<Part> wanted)
        {
            foreach (var (part, _) in Parts)
            {
                if (wanted.Contains(part))
                {
                    return true;
                }
            }

            return false;
        }

        public string Plain() => string.Concat(Parts.Where(p => p.Part == Part.Words).Select(p => p.Words));

        public ShownText Number(double number, bool minus, CultureInfo culture)
        {
            number *= Math.Pow(100, Percents) / Math.Pow(1000, _thousands);
            if (Any(Part.Slash) && Parts.FindIndex(p => p.Part == Part.Slash) is var slash and > 0 && Parts.Take(slash).Any(IsDigit))
            {
                return Broken(number, minus, slash);
            }

            var text = new StringBuilder(minus ? "-" : string.Empty);
            var (fill, with) = (-1, ' ');
            var dot = Parts.FindIndex(p => p.Part == Part.Dot);
            var power = Parts.FindIndex(p => p.Part == Part.Exponent);
            var end = power < 0 ? Parts.Count : power;
            var whole = Parts.Take(dot < 0 || dot > end ? end : dot).Count(IsDigit);
            var places = dot < 0 || dot > end ? 0 : Parts.Take(end).Skip(dot).Count(IsDigit);

            var exponent = 0;
            if (power >= 0 && number != 0)
            {
                exponent = (int)Math.Floor(Math.Log10(number));
                exponent = whole > 1 ? (int)Math.Floor((double)exponent / whole) * whole : whole == 0 ? exponent + 1 : exponent;
                number = Scale(number, exponent);
                if (Math.Round(number, Math.Min(places, 15), MidpointRounding.AwayFromZero) >= Math.Pow(10, Math.Max(1, whole)))
                {
                    exponent += Math.Max(1, whole);
                    number = Scale(number, Math.Max(1, whole));
                }
            }

            var (digits, rest) = Digits(number, places);
            var left = whole;
            var seen = 0;
            var behind = false;
            for (var i = 0; i < Parts.Count; i++)
            {
                var (part, words) = Parts[i];
                switch (part)
                {
                    case Part.Words: text.Append(words); break;
                    case Part.Percent: text.Append('%'); break;
                    case Part.General: text.Append(Usual(number, culture)); break;
                    case Part.Fill: (fill, with) = (text.Length, words[0]); break;
                    case Part.Slash: text.Append('/'); break;
                    case Part.Text: text.Append(Usual(minus ? -number : number, culture)); break;
                    case Part.Dot when !behind && i < end:
                        behind = true;
                        if (whole == 0 && digits.Length > 0)
                        {
                            text.Append(digits);
                        }

                        text.Append(Point(culture));
                        break;
                    case Part.Dot: text.Append('.'); break;
                    case Part.Exponent:
                        text.Append('E').Append(exponent < 0 ? "-" : words == "+" ? "+" : string.Empty);
                        var wide = Parts.Skip(i + 1).TakeWhile(IsDigit).Count();
                        text.Append(Math.Abs(exponent).ToString(CultureInfo.InvariantCulture).PadLeft(wide, '0'));
                        i += wide;
                        break;
                    case Part.Zero or Part.Hash or Part.Question when !behind:
                        // The first place takes all digits there is no other place for.
                        for (var take = left == whole ? Math.Max(digits.Length, whole) : left; take >= left; take--)
                        {
                            Put(text, take <= digits.Length ? digits[^take] : Empty(part), take, culture);
                        }

                        left--;
                        break;
                    case Part.Zero or Part.Hash or Part.Question:
                        var digit = seen < rest.Length ? rest[seen] : '0';
                        var idle = digit == '0' && rest.AsSpan(Math.Min(seen, rest.Length)).IndexOfAnyExcept('0') < 0;
                        text.Append(idle && part != Part.Zero ? Empty(part) : digit);
                        text.Replace("\0", string.Empty);
                        seen++;
                        break;
                }
            }

            if (fill > text.Length)
            {
                fill = text.Length;
            }

            return new ShownText(text.ToString(), Color, fill, with);
        }

        public ShownText Date(double number, bool from1904, CultureInfo culture, bool shortest)
        {
            if (from1904)
            {
                number += 1462;
            }

            if (number is < 0 or >= 2_958_466)
            {
                return new ShownText("#####", Color, TooLong: true);
            }

            var fractions = Parts.Where(p => p.Part == Part.Fraction).Select(p => p.Words.Length).DefaultIfEmpty(0).Max();
            var unit = Any(Part.Second, Part.AllSeconds) ? Math.Pow(10, Math.Min(3, fractions)) : 1000;
            var milliseconds = (long)Math.Round(Math.Round(number * 86400 * unit) * (1000 / unit));
            var day = (int)(milliseconds / 86_400_000);
            var rest = milliseconds % 86_400_000;
            int hour = (int)(rest / 3_600_000), minute = (int)(rest / 60_000 % 60), second = (int)(rest / 1000 % 60), thousandth = (int)(rest % 1000);
            var (year, month, date, week) = Calendar(day);
            if (shortest && day > 60)
            {
                var full = new DateTime(year, month, date, hour, minute, second, DateTimeKind.Unspecified);
                return new ShownText(full.ToString(culture.DateTimeFormat.ShortDatePattern, culture) + (Any(Part.Hour) ? " " + hour.ToString(CultureInfo.InvariantCulture) + ":" + minute.ToString("00", CultureInfo.InvariantCulture) : string.Empty), Color);
            }

            var half = Any(Part.HalfDay);
            var names = culture.DateTimeFormat;
            var text = new StringBuilder();
            var (fill, with) = (-1, ' ');
            foreach (var (part, words) in Parts)
            {
                var length = words.Length;
                _ = part switch
                {
                    Part.Year => text.Append(length <= 2 ? (year % 100).ToString("00", CultureInfo.InvariantCulture) : year.ToString("0000", CultureInfo.InvariantCulture)),
                    Part.Month => length switch
                    {
                        1 => text.Append(month),
                        2 => text.Append(month.ToString("00", CultureInfo.InvariantCulture)),
                        3 => text.Append(names.GetAbbreviatedMonthName(month)),
                        5 => text.Append(names.GetMonthName(month).AsSpan(0, 1)),
                        _ => text.Append(names.GetMonthName(month)),
                    },
                    Part.Day => length switch
                    {
                        1 => text.Append(date),
                        2 => text.Append(date.ToString("00", CultureInfo.InvariantCulture)),
                        3 => text.Append(names.GetAbbreviatedDayName(week)),
                        _ => text.Append(names.GetDayName(week)),
                    },
                    Part.Hour => Two(half ? (hour + 11) % 12 + 1 : hour, length),
                    Part.Minute => Two(minute, length),
                    Part.Second => Two(second, length),
                    Part.AllHours => text.Append((milliseconds / 3_600_000).ToString(new string('0', length), CultureInfo.InvariantCulture)),
                    Part.AllMinutes => text.Append((milliseconds / 60_000).ToString(new string('0', length), CultureInfo.InvariantCulture)),
                    Part.AllSeconds => text.Append((milliseconds / 1000).ToString(new string('0', length), CultureInfo.InvariantCulture)),
                    Part.Fraction => text.Append('.').Append(thousandth.ToString("000", CultureInfo.InvariantCulture).PadRight(length, '0').AsSpan(0, length)),
                    Part.HalfDay => text.Append(words.Length < 4 ? words[hour < 12 ? 0 : ^1] : hour < 12 ? 'A' : 'P').Append(words.Length < 4 ? string.Empty : "M"),
                    Part.Words => text.Append(words),
                    Part.Slash => text.Append('/'),
                    Part.Dot => text.Append('.'),
                    Part.Comma => text.Append(','),
                    _ => text,
                };
                if (part == Part.Fill)
                {
                    (fill, with) = (text.Length, words[0]);
                }
            }

            return new ShownText(text.ToString(), Color, fill, with);

            StringBuilder Two(int value, int length) => text.Append(length > 1 ? value.ToString("00", CultureInfo.InvariantCulture) : value.ToString(CultureInfo.InvariantCulture));
        }

        /// <summary>Excel believes 1900 had a 29th of February, and that there was a day 0 before it began.</summary>
        private static (int Year, int Month, int Day, DayOfWeek Week) Calendar(int day)
        {
            if (day is 0 or 60)
            {
                return day == 0 ? (1900, 1, 0, DayOfWeek.Saturday) : (1900, 2, 29, DayOfWeek.Wednesday);
            }

            var date = new DateTime(1899, 12, 30).AddDays(day < 60 ? day + 1 : day);
            return (date.Year, date.Month, date.Day, (DayOfWeek)((day + 6) % 7));
        }

        private static double Scale(double number, int exponent) => exponent is > 300 or < -300 ? number / Math.Pow(10, exponent / 2) / Math.Pow(10, exponent - (exponent / 2)) : number / Math.Pow(10, exponent);

        private static bool IsDigit((Part Part, string Words) p) => p.Part is Part.Zero or Part.Hash or Part.Question;

        /// <summary>A place without a digit: 0, a gap as wide as a digit, or nothing.</summary>
        private static char Empty(Part part) => part switch
        {
            Part.Zero => '0',
            Part.Question => '\u2007',
            _ => '\0',
        };

        private void Put(StringBuilder text, char digit, int place, CultureInfo culture)
        {
            if (digit == '\0')
            {
                return;
            }

            text.Append(digit);
            if (_group && place > 1 && (place - 1) % 3 == 0)
            {
                text.Append(char.IsAsciiDigit(digit) ? Thousands(culture) : " ");
            }
        }

        /// <summary>The digits before the point, none for 0, and after it.</summary>
        private static (string Whole, string After) Digits(double number, int places)
        {
            string text;
            if (number < 7e27)
            {
                text = Math.Round((decimal)number, Math.Min(places, 28), MidpointRounding.AwayFromZero).ToString("F" + Math.Min(places, 28).ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
            }
            else
            {
                text = number.ToString("F0", CultureInfo.InvariantCulture);
                text = text[..15].PadRight(text.Length, '0');
            }

            var dot = text.IndexOf('.');
            return ((dot < 0 ? text : text[..dot]).TrimStart('0'), dot < 0 ? string.Empty : text[(dot + 1)..]);
        }

        /// <summary>1.5 as 1 1/2.</summary>
        private ShownText Broken(double number, bool minus, int slash)
        {
            // The digits right before the slash are the numerator; earlier ones are the whole number.
            var above = slash;
            while (above > 0 && IsDigit(Parts[above - 1]))
            {
                above--;
            }

            var below = slash + 1;
            while (below < Parts.Count && (IsDigit(Parts[below]) || (Parts[below].Part == Part.Words && Parts[below].Words.All(char.IsAsciiDigit))))
            {
                below++;
            }

            var mixed = Parts.Take(above).Any(IsDigit);
            var whole = mixed ? Math.Floor(number) : 0;
            var rest = number - whole;
            var under = string.Concat(Parts.Skip(slash + 1).Take(below - slash - 1).Select(p => p.Part == Part.Words ? p.Words : "0"));
            double top, bottom;
            if (long.TryParse(under, NumberStyles.None, CultureInfo.InvariantCulture, out var given) && given > 0)
            {
                (top, bottom) = (Math.Round(rest * given), given);
            }
            else
            {
                (top, bottom) = Nearest(rest, Math.Pow(10, Math.Clamp(below - slash - 1, 1, 5)) - 1);
            }

            if (mixed && top >= bottom)
            {
                (whole, top) = (whole + 1, 0);
            }

            var text = new StringBuilder(minus ? "-" : string.Empty);
            if (mixed && (whole > 0 || top == 0))
            {
                text.Append(whole.ToString("0", CultureInfo.InvariantCulture));
            }

            for (var i = 0; i < above; i++)
            {
                text.Append(Parts[i].Part == Part.Words && (whole > 0 || top == 0) ? Parts[i].Words : string.Empty);
            }

            var wide = below - slash - 1;
            var fraction = top.ToString("0", CultureInfo.InvariantCulture).PadLeft(slash - above, '\u2007') + "/" + bottom.ToString("0", CultureInfo.InvariantCulture).PadRight(wide, '\u2007');
            text.Append(mixed && top == 0 ? new string('\u2007', fraction.Length) : fraction);
            foreach (var (part, words) in Parts.Skip(below))
            {
                text.Append(part == Part.Words ? words : string.Empty);
            }

            return new ShownText(text.ToString(), Color);
        }

        private static (double Top, double Bottom) Nearest(double value, double most)
        {
            // Continued fractions find the best one with a small denominator.
            double beforeTop = 0, beforeBottom = 1, top = 1, bottom = 0, x = value;
            for (var i = 0; i < 30; i++)
            {
                var whole = Math.Floor(x);
                var (nextTop, nextBottom) = ((whole * top) + beforeTop, (whole * bottom) + beforeBottom);
                if (nextBottom > most)
                {
                    var k = Math.Floor((most - beforeBottom) / Math.Max(1, bottom));
                    var (halfTop, halfBottom) = ((k * top) + beforeTop, (k * bottom) + beforeBottom);
                    return bottom == 0 || (halfBottom > 0 && Math.Abs((halfTop / halfBottom) - value) < Math.Abs((top / bottom) - value)) ? (halfTop, Math.Max(1, halfBottom)) : (top, bottom);
                }

                (beforeTop, beforeBottom, top, bottom) = (top, bottom, nextTop, nextBottom);
                if (x - whole < 1e-9)
                {
                    break;
                }

                x = 1 / (x - whole);
            }

            return (top, Math.Max(1, bottom));
        }

        private void Read(string code)
        {
            for (var i = 0; i < code.Length; i++)
            {
                var c = code[i];
                switch (c)
                {
                    case '"':
                        var close = code.IndexOf('"', i + 1) is var q and > 0 ? q : code.Length;
                        Add(Part.Words, code[(i + 1)..close]);
                        i = close;
                        break;
                    case '\\' when i + 1 < code.Length:
                        Add(Part.Words, code[++i].ToString());
                        break;
                    case '_' when i + 1 < code.Length:
                        // Room as wide as a letter. A space is near enough.
                        i++;
                        Add(Part.Words, " ");
                        break;
                    case '*' when i + 1 < code.Length:
                        Add(Part.Fill, code[++i].ToString());
                        break;
                    case '[':
                        var end = code.IndexOf(']', i);
                        if (end < 0)
                        {
                            return;
                        }

                        Bracket(code[(i + 1)..end]);
                        i = end;
                        break;
                    case '0': Add(Part.Zero); break;
                    case '#': Add(Part.Hash); break;
                    case '?': Add(Part.Question); break;
                    case '.': Add(Part.Dot); break;
                    case ',': Add(Part.Comma); break;
                    case '%': Add(Part.Percent); break;
                    case '/': Add(Part.Slash); break;
                    case '@': Add(Part.Text); break;
                    case 'E' or 'e' when i + 1 < code.Length && code[i + 1] is '+' or '-':
                        Add(Part.Exponent, code[++i].ToString());
                        break;
                    case 'G' or 'g' when string.Compare(code, i, General, 0, 7, StringComparison.OrdinalIgnoreCase) == 0:
                        Add(Part.General);
                        i += 6;
                        break;
                    case 'A' or 'a' when string.Compare(code, i, "AM/PM", 0, 5, StringComparison.OrdinalIgnoreCase) == 0:
                        Add(Part.HalfDay, "AM/PM");
                        i += 4;
                        break;
                    case 'A' or 'a' when string.Compare(code, i, "A/P", 0, 3, StringComparison.OrdinalIgnoreCase) == 0:
                        Add(Part.HalfDay, code.Substring(i, 3));
                        i += 2;
                        break;
                    case 'y' or 'Y' or 'e' or 'm' or 'M' or 'd' or 'D' or 'h' or 'H' or 's' or 'S':
                        var from = i;
                        while (i + 1 < code.Length && char.ToLowerInvariant(code[i + 1]) == char.ToLowerInvariant(c))
                        {
                            i++;
                        }

                        Add(char.ToLowerInvariant(c) switch { 'y' or 'e' => Part.Year, 'm' => Part.Month, 'd' => Part.Day, 'h' => Part.Hour, _ => Part.Second }, c == 'e' ? "yyyy" : code[from..(i + 1)]);
                        IsDate = true;
                        break;
                    default:
                        Add(Part.Words, c.ToString());
                        break;
                }
            }

            void Add(Part part, string words = "") => Parts.Add((part, words));
        }

        private void Bracket(string inside)
        {
            if (inside.Length == 0)
            {
                return;
            }

            if (inside[0] == '$')
            {
                // [$€-407] is a currency and a language.
                var dash = inside.LastIndexOf('-');
                var sign = dash < 0 ? inside[1..] : inside[1..dash];
                if (sign.Length > 0)
                {
                    Parts.Add((Part.Words, sign));
                }

                if (dash > 0 && uint.TryParse(inside.AsSpan(dash + 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var language) && (language & 0xFFFF) is var id and > 0 and < 0xF000 && id != 0x1000)
                {
                    try
                    {
                        Culture = CultureInfo.GetCultureInfo((int)id);
                    }
                    catch (CultureNotFoundException)
                    {
                    }
                }

                return;
            }

            if (inside[0] is '<' or '>' or '=')
            {
                var sign = inside.Length > 1 && inside[1] is '=' or '>' ? inside[..2] : inside[..1];
                if (double.TryParse(inside.AsSpan(sign.Length), NumberStyles.Float, CultureInfo.InvariantCulture, out var limit))
                {
                    Test = sign switch
                    {
                        "<" => n => n < limit,
                        "<=" => n => n <= limit,
                        ">" => n => n > limit,
                        ">=" => n => n >= limit,
                        "<>" => n => n != limit,
                        _ => n => n == limit,
                    };
                }

                return;
            }

            var all = inside.ToLowerInvariant();
            if (all.Trim('h').Length == 0 || all.Trim('m').Length == 0 || all.Trim('s').Length == 0)
            {
                Parts.Add((all[0] switch { 'h' => Part.AllHours, 'm' => Part.AllMinutes, _ => Part.AllSeconds }, all));
                IsDate = true;
                return;
            }

            Color = all switch
            {
                "black" => SKColors.Black,
                "blue" => SKColors.Blue,
                "cyan" => SKColors.Cyan,
                "green" => SKColors.Lime,
                "magenta" => SKColors.Magenta,
                "red" => SKColors.Red,
                "white" => SKColors.White,
                "yellow" => SKColors.Yellow,
                _ when all.StartsWith("color", StringComparison.Ordinal) && int.TryParse(all.AsSpan(5), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n is >= 1 and <= 56 => IndexedColors.At(n + 7),
                _ => Color,
            };
        }

        /// <summary>The meaning of some letters depends on what is around them.</summary>
        private void Settle()
        {
            if (IsDate)
            {
                for (var i = 0; i < Parts.Count; i++)
                {
                    if (Parts[i].Part == Part.Month && Parts[i].Words.Length <= 2 && (Before(i) is Part.Hour or Part.AllHours || After(i) is Part.Second or Part.AllSeconds))
                    {
                        Parts[i] = (Part.Minute, Parts[i].Words);
                    }
                    else if (Parts[i].Part == Part.Dot && i + 1 < Parts.Count && Parts[i + 1].Part == Part.Zero)
                    {
                        var zeros = Parts.Skip(i + 1).TakeWhile(p => p.Part == Part.Zero).Count();
                        Parts.RemoveRange(i + 1, zeros);
                        Parts[i] = (Part.Fraction, new string('0', Math.Min(zeros, 3)));
                    }
                }

                return;
            }

            Percents = Math.Min(3, Parts.Count(p => p.Part == Part.Percent));
            var point = Parts.FindIndex(p => p.Part == Part.Dot);
            var last = Parts.FindLastIndex(IsDigit);
            for (var i = Parts.Count - 1; i >= 0; i--)
            {
                if (Parts[i].Part != Part.Comma)
                {
                    continue;
                }

                // Between digits it splits thousands, right after them it leaves three digits out, elsewhere it is just a comma.
                var first = Parts.FindIndex(IsDigit);
                if (first >= 0 && first < i && i < last && (point < 0 || i < point))
                {
                    _group = true;
                    Parts.RemoveAt(i);
                }
                else if (first >= 0 && i > first && (IsDigit(Parts[i - 1]) || Parts[i - 1].Part == Part.Comma))
                {
                    _thousands++;
                    Parts.RemoveAt(i);
                }
                else
                {
                    Parts[i] = (Part.Words, ",");
                }

                last = Parts.FindLastIndex(IsDigit);
                point = Parts.FindIndex(p => p.Part == Part.Dot);
            }

            _thousands = Math.Min(_thousands, 5);

            Part? Before(int at) => Parts.Take(at).LastOrDefault(p => p.Part is not (Part.Words or Part.Dot or Part.Slash or Part.Fill or Part.Comma), (Part: Part.Words, Words: string.Empty)).Part;

            Part? After(int at) => Parts.Skip(at + 1).FirstOrDefault(p => p.Part is not (Part.Words or Part.Dot or Part.Slash or Part.Fill or Part.Comma), (Part: Part.Words, Words: string.Empty)).Part;
        }
    }
}

/// <summary>The 56 colours of old workbooks. Numbers 0 to 7 repeat 8 to 15.</summary>
internal static class IndexedColors
{
    private static readonly uint[] Standard =
    [
        0x000000, 0xFFFFFF, 0xFF0000, 0x00FF00, 0x0000FF, 0xFFFF00, 0xFF00FF, 0x00FFFF,
        0x800000, 0x008000, 0x000080, 0x808000, 0x800080, 0x008080, 0xC0C0C0, 0x808080,
        0x9999FF, 0x993366, 0xFFFFCC, 0xCCFFFF, 0x660066, 0xFF8080, 0x0066CC, 0xCCCCFF,
        0x000080, 0xFF00FF, 0xFFFF00, 0x00FFFF, 0x800080, 0x800000, 0x008080, 0x0000FF,
        0x00CCFF, 0xCCFFFF, 0xCCFFCC, 0xFFFF99, 0x99CCFF, 0xFF99CC, 0xCC99FF, 0xFFCC99,
        0x3366FF, 0x33CCCC, 0x99CC00, 0xFFCC00, 0xFF9900, 0xFF6600, 0x666699, 0x969696,
        0x003366, 0x339966, 0x003300, 0x333300, 0x993300, 0x993366, 0x333399, 0x333333,
    ];

    /// <param name="index">64 is the usual text colour and 65 the paper.</param>
    /// <param name="palette">The colours of this workbook, from number 8 on.</param>
    public static SKColor? At(int index, IReadOnlyList<SKColor>? palette = null)
    {
        var place = index < 8 ? index : index - 8;
        return place < 0 || index > 63 ? null : palette is not null && place < palette.Count ? palette[place] : place < Standard.Length ? new SKColor(0xFF000000 | Standard[place]) : null;
    }
}
