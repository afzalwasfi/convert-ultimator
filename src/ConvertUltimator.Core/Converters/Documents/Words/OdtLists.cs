using System.Globalization;
using System.Text;
using System.Xml.Linq;
using ConvertUltimator.Core.Converters.Documents.Layout;

namespace ConvertUltimator.Core.Converters.Documents.Words;

/// <summary>The numbers of one list, for each level.</summary>
internal sealed class OdtCounter(int id)
{
    public int Id { get; } = id;

    public int?[] Counts { get; } = new int?[OdtLevel.Most];
}

/// <summary>One level of a list in an OpenDocument file.</summary>
internal sealed class OdtLevel
{
    public const int Most = 10;

    private readonly string? _pattern;
    private readonly string _format;
    private readonly int _show;
    private readonly (string Before, string After) _around;

    public OdtLevel(XElement element)
    {
        IsBullet = element.Name.LocalName is "list-level-style-bullet" or "list-level-style-image";
        IsPicture = element.Name.LocalName == "list-level-style-image";
        Bullet = element.Attr("bullet-char") ?? "•";
        TextStyle = element.Attr("style-name");
        Text = element.Child("text-properties");
        Start = Math.Clamp(WordXml.Whole(element.Attr("start-value"), 1), 0, 1_000_000);
        _format = element.Attr("num-format") ?? string.Empty;
        _show = Math.Clamp(WordXml.Whole(element.Attr("display-levels"), 1), 1, Most);
        _around = (element.Attr("num-prefix") ?? string.Empty, element.Attr("num-suffix") ?? string.Empty);
        _pattern = element.Attr("num-list-format");

        var place = element.Child("list-level-properties");
        Side = place.Attr("text-align") switch { "center" => Side.Center, "end" or "right" => Side.Right, _ => Side.Left };
        if (place.Attr("list-level-position-and-space-mode") == "label-alignment")
        {
            var label = place.Child("list-level-label-alignment");
            Follow = label.Attr("label-followed-by") switch { "space" => ListFollow.Space, "nothing" => ListFollow.Nothing, _ => ListFollow.Tab };
            Left = OdtLook.Points(label.Attr("margin-left")) ?? 0;
            First = OdtLook.Points(label.Attr("text-indent")) ?? 0;
            Tab = OdtLook.Points(label.Attr("list-tab-stop-position"));
        }
        else
        {
            // Older files: the label has a width, and this comes on top of the paragraph's own indent.
            IsOlder = true;
            var width = OdtLook.Points(place.Attr("min-label-width")) ?? 0;
            Left = (OdtLook.Points(place.Attr("space-before")) ?? 0) + width;
            First = -width;
            Follow = width > 0 || OdtLook.Points(place.Attr("min-label-distance")) > 0 ? ListFollow.Tab : ListFollow.Nothing;
        }
    }

    public bool IsBullet { get; }

    public bool IsPicture { get; }

    public string Bullet { get; }

    public string? TextStyle { get; }

    public XElement? Text { get; }

    public int Start { get; }

    public Side Side { get; }

    public ListFollow Follow { get; }

    /// <summary>Where the text starts.</summary>
    public float Left { get; }

    public float First { get; }

    public float? Tab { get; }

    public bool IsOlder { get; }

    /// <summary>Nothing stands in front of the text.</summary>
    public bool IsSilent => !IsBullet && _format.Length == 0 && _around.Before.Trim().Length == 0 && _around.After.Trim().Length == 0 && _pattern is null or "";

    public bool IsOrdered => !IsBullet && _format.Length > 0;

    public NumberKind Kind => KindOf(_format);

    public static NumberKind KindOf(string? format) => format switch
    {
        "i" => NumberKind.LowerRoman,
        "I" => NumberKind.UpperRoman,
        "a" => NumberKind.LowerLetter,
        "A" => NumberKind.UpperLetter,
        _ => NumberKind.Decimal,
    };

    private static string Number(int number, string format) => format switch
    {
        "" => string.Empty,
        "①, ②, ③, ..." => WordNumbers.Format(number, "decimalEnclosedCircle"),
        "أ, ب, ت, ..." => WordNumbers.Format(number, "arabicAlpha"),
        "01, 02, 03, ..." => WordNumbers.Format(number, "decimalZero"),
        "1st" => WordNumbers.Format(number, "ordinal"),
        _ => Numbering.Text(number, KindOf(format)),
    };

    /// <param name="levels">All levels of the style.</param>
    public string Label(IReadOnlyList<OdtLevel?> levels, OdtCounter counter, int level)
    {
        string One(int at) => Number(counter.Counts[at] ?? 1, (at == level ? this : levels[at])?._format ?? string.Empty);
        var text = new StringBuilder();
        if (_pattern is { Length: > 0 })
        {
            // "%1%.%2%."
            for (var i = 0; i < _pattern.Length; i++)
            {
                var end = _pattern[i] == '%' ? _pattern.IndexOf('%', i + 1) : -1;
                if (end > i + 1 && int.TryParse(_pattern.AsSpan(i + 1, end - i - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var which) && which is >= 1 and <= Most)
                {
                    text.Append(One(which - 1));
                    i = end;
                }
                else
                {
                    text.Append(_pattern[i]);
                }
            }

            return text.ToString();
        }

        var parts = Enumerable.Range(0, level + 1).Skip(Math.Max(0, level + 1 - _show)).Select(One).Where(p => p.Length > 0);
        return _around.Before + string.Join('.', parts) + _around.After;
    }

    public static OdtLevel?[] Read(XElement? style)
    {
        var levels = new OdtLevel?[Most];
        foreach (var element in style?.Elements() ?? [])
        {
            var at = WordXml.Whole(element.Attr("level"), 0) - 1;
            if (at is >= 0 and < Most && element.Name.LocalName is "list-level-style-number" or "list-level-style-bullet" or "list-level-style-image" or "outline-level-style")
            {
                levels[at] = new OdtLevel(element);
            }
        }

        return levels;
    }

    /// <summary>Counts one more item.</summary>
    public int Next(IReadOnlyList<OdtLevel?> levels, OdtCounter counter, int level, int? start)
    {
        for (var i = 0; i < level; i++)
        {
            counter.Counts[i] ??= levels[i]?.Start ?? 1;
        }

        var number = start ?? (counter.Counts[level] is { } before ? before + 1 : Start);
        counter.Counts[level] = number;
        Array.Fill(counter.Counts, null, level + 1, Most - level - 1);
        return number;
    }
}
