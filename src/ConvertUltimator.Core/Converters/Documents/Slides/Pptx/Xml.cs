using System.Globalization;
using System.Xml.Linq;

namespace ConvertUltimator.Core.Converters.Documents.Slides.Pptx;

/// <summary>Finds elements and values by their plain names, because strict and ordinary files use different namespaces for the same things.</summary>
internal static class Xml
{
    public static XElement? Kid(this XElement? element, string name) => element?.Elements().FirstOrDefault(e => e.Name.LocalName == name);

    public static XElement? Kid(this XElement? element, string first, string second) => element.Kid(first).Kid(second);

    public static XElement? Kid(this XElement? element, string first, string second, string third) => element.Kid(first).Kid(second).Kid(third);

    public static IEnumerable<XElement> Kids(this XElement? element, string name) => element?.Elements().Where(e => e.Name.LocalName == name) ?? [];

    public static XElement? Deep(this XElement? element, string name) => element?.Descendants().FirstOrDefault(e => e.Name.LocalName == name);

    /// <summary>An attribute without a namespace of its own.</summary>
    public static string? Text(this XElement? element, string name) => element?.Attribute(name)?.Value;

    /// <summary>An attribute such as r:id, whatever the namespace.</summary>
    public static string? Relation(this XElement? element, string name) => element?.Attributes().FirstOrDefault(a => a.Name.LocalName == name && a.Name.NamespaceName.Length > 0)?.Value;

    public static bool? Flag(this XElement? element, string name) => element.Text(name) is { } text ? text is "1" or "true" or "on" : null;

    public static double? Number(this XElement? element, string name) => Number(element.Text(name));

    public static double? Number(string? text) => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) ? value : null;

    public static int? Whole(this XElement? element, string name) => element.Number(name) is { } value ? (int)Math.Clamp(value, int.MinValue, int.MaxValue) : null;

    /// <summary>A length in points. Files write 12700ths of a point, strict ones also "2.5cm".</summary>
    public static float? Points(this XElement? element, string name)
    {
        var text = element.Text(name);
        if (Number(text) is { } units)
        {
            return Fine(units / 12700);
        }

        return text is { Length: > 2 } && Number(text[..^2]) is { } value ? Fine(value * (text[^2..] switch { "mm" => 72 / 25.4, "cm" => 72 / 2.54, "in" => 72, "pc" or "pi" => 12, _ => 1 })) : null;
    }

    /// <summary>1 for the whole: "100000" or "100%".</summary>
    public static float? Part(this XElement? element, string name)
    {
        var text = element.Text(name);
        return text is ['-' or (>= '0' and <= '9') or '.', .., '%'] && Number(text[..^1]) is { } percent ? Fine(percent / 100) : Number(text) is { } value ? Fine(value / 100_000) : null;
    }

    /// <summary>In degrees.</summary>
    public static float Angle(this XElement? element, string name) => Fine((element.Number(name) ?? 0) / 60000 % 360);

    private static float Fine(double value) => (float)Math.Clamp(value, -1e6, 1e6);
}
