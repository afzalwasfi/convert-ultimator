using System.Globalization;
using System.Text;
using System.Xml.Linq;
using ConvertUltimator.Core.Converters.Documents.Layout;

namespace ConvertUltimator.Core.Converters.Documents.Words;

/// <summary>One level of a list.</summary>
/// <param name="Text">Such as "%1.%2)".</param>
internal sealed record NumberLevel(int Start, string Format, string Text, ListFollow Follow, Side Side, bool Plain, int? Restart, string? Style, XElement? Run, XElement? Paragraph);

/// <summary>Counts lists the way Word does.</summary>
internal sealed class WordNumbers
{
    private const int Levels = 9;

    private readonly WordTheme _theme;
    private readonly Dictionary<string, XElement> _kinds = [];
    private readonly Dictionary<string, (XElement Number, string Kind)> _lists = [];
    private readonly Dictionary<string, string> _byStyle = [];
    private readonly Dictionary<string, NumberLevel?[]> _levels = [];
    private readonly Dictionary<string, int?[]> _counts = [];
    private readonly Dictionary<(string List, int Level), ParagraphLook> _indents = [];
    private readonly HashSet<string> _begun = [];
    private readonly Dictionary<string, int> _ids = [];

    public WordNumbers(XElement? numbering, XElement? styles, WordTheme theme)
    {
        _theme = theme;
        foreach (var kind in numbering.Children("abstractNum"))
        {
            if (kind.Attr("abstractNumId") is { } id)
            {
                _kinds.TryAdd(id, kind);
                if (kind.Val("styleLink") is { } style)
                {
                    _byStyle.TryAdd(style, id);
                }
            }
        }

        foreach (var number in numbering.Children("num"))
        {
            if (number.Attr("numId") is { } id && number.Val("abstractNumId") is { } kind && _kinds.TryGetValue(kind, out var element))
            {
                // Some lists only name a style, and the style's own list has the levels.
                if (element.Val("numStyleLink") is { } link)
                {
                    kind = _byStyle.GetValueOrDefault(link) ?? Linked(link) ?? kind;
                }

                _lists.TryAdd(id, (number, kind));
            }
        }

        // The kind of list that the list of a style has.
        string? Linked(string style)
        {
            var list = styles.Children("style").FirstOrDefault(s => s.Attr("styleId") == style).Path("pPr", "numPr", "numId").Attr("val");
            return numbering.Children("num").FirstOrDefault(n => n.Attr("numId") == list).Val("abstractNumId") is { } real && _kinds.ContainsKey(real) ? real : null;
        }
    }

    public bool Has(string? list) => list is not null && _lists.ContainsKey(list);

    public NumberLevel? Level(string list, int level)
    {
        if (!_lists.TryGetValue(list, out var known) || level is < 0 or >= Levels)
        {
            return null;
        }

        if (!_levels.TryGetValue(list, out var levels))
        {
            _levels[list] = levels = new NumberLevel?[Levels];
            foreach (var element in _kinds[known.Kind].Children("lvl").Concat(known.Number.Children("lvlOverride").Select(o => o.Child("lvl")).OfType<XElement>()))
            {
                var at = WordXml.Whole(element.Attr("ilvl"), -1);
                if (at is >= 0 and < Levels)
                {
                    levels[at] = Read(element);
                }
            }
        }

        return levels[level];
    }

    private static NumberLevel Read(XElement level)
    {
        var alternate = level.Child("AlternateContent") is { } choice ? choice.Child("Choice").Child("numFmt") : null;
        var format = level.Val("numFmt") ?? alternate.Attr("val") ?? "decimal";
        return new NumberLevel(
            WordXml.Whole(level.Val("start"), 1),
            format == "custom" ? "custom:" + (level.Child("numFmt") ?? alternate).Attr("format") : format,
            WordXml.IsOn(level.Child("lvlText").Attr("null") ?? "0") ? string.Empty : level.Val("lvlText") ?? string.Empty,
            level.Val("suff") switch { "space" => ListFollow.Space, "nothing" => ListFollow.Nothing, _ => ListFollow.Tab },
            level.Val("lvlJc") switch { "center" => Side.Center, "right" or "end" => Side.Right, _ => Side.Left },
            level.Switch("isLgl") == true,
            level.Val("lvlRestart") is { } restart ? WordXml.Whole(restart) : null,
            level.Val("pStyle"),
            level.Child("rPr"),
            level.Child("pPr"));
    }

    /// <summary>The level that belongs to a style.</summary>
    public int? LevelOf(string? list, string style)
    {
        for (var i = 0; list is not null && i < Levels; i++)
        {
            if (Level(list, i)?.Style == style)
            {
                return i;
            }
        }

        return null;
    }

    /// <summary>The indents and tabs a level gives its paragraphs.</summary>
    public ParagraphLook Indent(string list, int level)
    {
        if (_indents.TryGetValue((list, level), out var known))
        {
            return known;
        }

        if (Level(list, level)?.Paragraph is not { } properties)
        {
            return ParagraphLook.Empty;
        }

        var look = ParagraphLook.Empty.Read(new XElement(properties.Name, properties.Elements().Where(e => e.Name.LocalName is "ind" or "tabs")), _theme, this);
        return _indents[(list, level)] = look with { IndentOfNumber = true, Start = look.Start ?? 0, First = look.First ?? 0 };
    }

    /// <summary>Counts one more item and says what stands in front of it.</summary>
    public (string Text, int Number, NumberLevel Level, int Id)? Next(string list, int level)
    {
        if (Level(list, level) is not { } own)
        {
            return null;
        }

        var (element, kind) = _lists[list];

        // Lists of one kind count on together, until one says where it starts.
        if (!_counts.TryGetValue(kind, out var counts))
        {
            _counts[kind] = counts = new int?[Levels];
        }

        if (_begun.Add(list))
        {
            foreach (var change in element.Children("lvlOverride"))
            {
                if (change.Val("startOverride") is { } start && WordXml.Whole(change.Attr("ilvl"), -1) is >= 0 and < Levels and var at)
                {
                    counts[at] = WordXml.Whole(start, 1) - 1;
                    for (var i = at + 1; i < Levels; i++)
                    {
                        counts[i] = null;
                    }
                }
            }
        }

        counts[level] = (counts[level] ?? own.Start - 1) + 1;
        for (var i = level + 1; i < Levels; i++)
        {
            // "Restart 0" never starts again, "restart 1" only after an item of the first level.
            if (Level(list, i)?.Restart is not { } restart || (restart > 0 && level < restart))
            {
                counts[i] = null;
            }
        }

        if (!_ids.TryGetValue(kind, out var id))
        {
            _ids[kind] = id = _ids.Count + 1;
        }

        return (Shown(list, own, counts), counts[level]!.Value, own, id);
    }

    private string Shown(string list, NumberLevel own, int?[] counts)
    {
        if (own.Format is "bullet" || !own.Text.Contains('%', StringComparison.Ordinal))
        {
            return own.Format == "none" && own.Text.Length == 0 ? string.Empty : own.Text;
        }

        var text = new StringBuilder();
        for (var i = 0; i < own.Text.Length; i++)
        {
            if (own.Text[i] == '%' && i + 1 < own.Text.Length && own.Text[i + 1] is >= '1' and <= '9')
            {
                var at = own.Text[++i] - '1';
                var level = Level(list, at);
                var number = counts[at] ?? level?.Start ?? 1;
                text.Append(Format(number, own.Plain ? "decimal" : level?.Format ?? "decimal"));
            }
            else
            {
                text.Append(own.Text[i]);
            }
        }

        return text.ToString();
    }

    public static string Format(int number, string format)
    {
        var plain = number.ToString(CultureInfo.InvariantCulture);
        switch (format)
        {
            case "none":
                return string.Empty;
            case "lowerRoman":
                return Numbering.Text(number, NumberKind.LowerRoman);
            case "upperRoman":
                return Numbering.Text(number, NumberKind.UpperRoman);
            case "lowerLetter":
                return Numbering.Text(number, NumberKind.LowerLetter);
            case "upperLetter":
                return Numbering.Text(number, NumberKind.UpperLetter);
            case "decimalZero":
                return number is >= 0 and < 10 ? "0" + plain : plain;
            case "numberInDash":
                return $"- {plain} -";
            case "ordinal":
                return plain + ((number % 100) is >= 11 and <= 13 ? "th" : (number % 10) switch { 1 => "st", 2 => "nd", 3 => "rd", _ => "th" });
            case "hex":
                return number.ToString("X", CultureInfo.InvariantCulture);
            case "decimalEnclosedCircle" or "decimalEnclosedCircleChinese" when number is >= 1 and <= 20:
                return ((char)(0x2460 + number - 1)).ToString();
            case "decimalEnclosedParen" when number is >= 1 and <= 20:
                return ((char)(0x2474 + number - 1)).ToString();
            case "decimalEnclosedFullstop" when number is >= 1 and <= 20:
                return ((char)(0x2488 + number - 1)).ToString();
            case "decimalFullWidth" or "decimalFullWidth2":
                return string.Concat(plain.Select(c => char.IsAsciiDigit(c) ? (char)(c - '0' + 0xFF10) : c));
            case "chicago":
                return new string("*†‡§"[Math.Max(0, number - 1) % 4], Math.Clamp(((number - 1) / 4) + 1, 1, 20));
            case "russianLower" or "russianUpper":
                const string russian = "абвгдежзиклмнопрстуфхцчшщэюя";
                var letter = new string(russian[Math.Max(0, number - 1) % russian.Length], Math.Clamp(((number - 1) / russian.Length) + 1, 1, 20));
                return format == "russianUpper" ? letter.ToUpperInvariant() : letter;
            case "arabicAlpha":
                return "أبتثجحخدذرزسشصضطظعغفقكلمنهوي"[Math.Max(0, number - 1) % 28].ToString();
            case "arabicAbjad":
                return "أبجدهوزحطيكلمنسعفصقرشتثخذضظغ"[Math.Max(0, number - 1) % 28].ToString();
            case "hindiNumbers":
                return string.Concat(plain.Select(c => char.IsAsciiDigit(c) ? (char)(c - '0' + 0x966) : c));
            case "hebrew1" or "hebrew2":
                return "אבגדהוזחטיכלמנסעפצקרשת"[Math.Max(0, number - 1) % 22].ToString();
            case "cardinalText":
                return Words(number, ordinal: false);
            case "ordinalText":
                return Words(number, ordinal: true);
            case "japaneseCounting" or "chineseCounting" or "chineseCountingThousand" or "ideographDigital" or "taiwaneseCounting" or "taiwaneseCountingThousand" or "japaneseDigitalTenThousand":
                return Asian(number);
            case "aiueo" or "aiueoFullWidth":
                return "アイウエオカキクケコサシスセソタチツテトナニヌネノハヒフヘホマミムメモヤユヨラリルレロワヲン"[Math.Max(0, number - 1) % 46].ToString();
            case "iroha" or "irohaFullWidth":
                return "イロハニホヘトチリヌルヲワカヨタレソツネナラムウヰノオクヤマケフコエテアサキユメミシヱヒモセスン"[Math.Max(0, number - 1) % 48].ToString();
            case "ganada":
                return "가나다라마바사아자차카타파하"[Math.Max(0, number - 1) % 14].ToString();
            case "chosung":
                return "ㄱㄴㄷㄹㅁㅂㅅㅇㅈㅊㅋㅌㅍㅎ"[Math.Max(0, number - 1) % 14].ToString();
        }

        // "custom:001, 002, 003, ..." means at least three digits.
        return format.StartsWith("custom:0", StringComparison.Ordinal) && number >= 0 ? plain.PadLeft(Math.Min(10, format.IndexOf(',') is > 0 and var comma ? comma - 7 : 1), '0') : plain;
    }

    private static string Asian(int number)
    {
        const string digits = "〇一二三四五六七八九";
        if (number is <= 0 or >= 10_000)
        {
            return number.ToString(CultureInfo.InvariantCulture);
        }

        var text = new StringBuilder();
        foreach (var (value, sign) in new[] { (1000, "千"), (100, "百"), (10, "十"), (1, string.Empty) })
        {
            var digit = number / value % 10;
            if (digit > 0)
            {
                text.Append(digit == 1 && value == 10 && text.Length == 0 ? string.Empty : digits[digit].ToString()).Append(sign);
            }
        }

        return text.ToString();
    }

    private static string Words(int number, bool ordinal)
    {
        string[] small = ["zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten", "eleven", "twelve", "thirteen", "fourteen", "fifteen", "sixteen", "seventeen", "eighteen", "nineteen"];
        string[] tens = ["", "", "twenty", "thirty", "forty", "fifty", "sixty", "seventy", "eighty", "ninety"];
        if (number is < 0 or > 999)
        {
            return number.ToString(CultureInfo.InvariantCulture);
        }

        var text = number >= 100 ? small[number / 100] + " hundred" + (number % 100 == 0 ? string.Empty : " ") : string.Empty;
        var rest = number % 100;
        text += rest == 0 && number > 0 ? string.Empty : rest < 20 ? small[rest] : tens[rest / 10] + (rest % 10 == 0 ? string.Empty : "-" + small[rest % 10]);
        if (ordinal)
        {
            var cut = text.LastIndexOfAny([' ', '-']) + 1;
            var last = text[cut..];
            text = text[..cut] + (last switch
            {
                "one" => "first",
                "two" => "second",
                "three" => "third",
                "five" => "fifth",
                "eight" => "eighth",
                "nine" => "ninth",
                "twelve" => "twelfth",
                _ => last.EndsWith('y') ? last[..^1] + "ieth" : last + "th",
            });
        }

        return char.ToUpperInvariant(text[0]) + text[1..];
    }
}
