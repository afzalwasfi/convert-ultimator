using System.Globalization;
using System.Xml.Linq;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Words;

/// <summary>Reads values in WordprocessingML. Everything goes by local name, so that "strict" files, which have other namespaces, work too.</summary>
internal static class WordXml
{
    public static XElement? Child(this XElement? parent, string name)
    {
        for (var node = parent?.FirstNode; node is not null; node = node.NextNode)
        {
            if (node is XElement e && e.Name.LocalName == name)
            {
                return e;
            }
        }

        return null;
    }

    public static IEnumerable<XElement> Children(this XElement? parent, string name) => parent?.Elements().Where(e => e.Name.LocalName == name) ?? [];

    public static XElement? Path(this XElement? parent, params ReadOnlySpan<string> names)
    {
        foreach (var name in names)
        {
            parent = parent.Child(name);
        }

        return parent;
    }

    public static XElement? Inside(this XElement? parent, string name) => parent?.Descendants().FirstOrDefault(e => e.Name.LocalName == name);

    public static string? Attr(this XElement? element, string name)
    {
        for (var a = element?.FirstAttribute; a is not null; a = a.NextAttribute)
        {
            if (a.Name.LocalName == name && !a.IsNamespaceDeclaration)
            {
                return a.Value;
            }
        }

        return null;
    }

    public static string? Val(this XElement? parent, string name) => parent.Child(name).Attr("val");

    /// <summary>Null when the file doesn't say.</summary>
    public static bool? Switch(this XElement? parent, string name) => parent.Child(name) is { } e ? IsOn(e.Attr("val")) : null;

    public static bool IsOn(string? value) => value is not ("0" or "false" or "off" or "none");

    public static int Whole(string? text, int other = 0) =>
        int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? n
        : float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var f) && Math.Abs(f) < 1e9f ? (int)f : other;

    /// <summary>A length in twentieths of a point, or with a unit as strict files write it.</summary>
    public static float? Twips(string? text) => Measure(text, 20);

    /// <summary>Half points.</summary>
    public static float? Halves(string? text) => Measure(text, 2);

    /// <param name="parts">How many of the unit without a name make a point.</param>
    public static float? Measure(string? text, float parts)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var span = text.AsSpan().Trim();
        var unit = 1 / parts;
        if (span.Length > 2 && char.IsAsciiLetter(span[^1]))
        {
            unit = span[^2..] switch
            {
                "pt" => 1,
                "in" => 72,
                "cm" => 72 / 2.54f,
                "mm" => 72 / 25.4f,
                "pc" or "pi" => 12,
                "px" => 0.75f,
                _ => float.NaN,
            };
            span = span[..^2];
        }

        return float.TryParse(span, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && float.IsFinite(n * unit) ? Math.Clamp(n * unit, -32000, 32000) : null;
    }

    /// <summary>English Metric Units, 12700 to the point.</summary>
    public static float Emu(string? text) => Measure(text, 12700) ?? 0;

    /// <returns>Null for "auto" and for anything that is no colour.</returns>
    public static SKColor? Hex(string? text)
    {
        var span = text.AsSpan().Trim().TrimStart('#');
        return span.Length == 6 && uint.TryParse(span, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb) ? new SKColor(0xFF000000 | rgb) : null;
    }

    /// <summary>The elements that count: tracked changes are accepted, and wrappers such as content controls are opened.</summary>
    public static IEnumerable<XElement> Flat(this XElement? parent, int depth = 0)
    {
        if (parent is null || depth > 40)
        {
            yield break;
        }

        foreach (var element in parent.Elements())
        {
            switch (element.Name.LocalName)
            {
                case "sdt":
                    foreach (var inner in Flat(element.Child("sdtContent"), depth + 1))
                    {
                        yield return inner;
                    }

                    break;
                case "ins" or "moveTo" or "smartTag" or "customXml" or "dir" or "bdo":
                    foreach (var inner in Flat(element, depth + 1))
                    {
                        yield return inner;
                    }

                    break;
                case "AlternateContent":
                    foreach (var inner in Flat(Choice(element), depth + 1))
                    {
                        yield return inner;
                    }

                    break;
                case "del" or "moveFrom":
                    break;
                default:
                    yield return element;
                    break;
            }
        }
    }

    /// <summary>The newest form this app knows, or the one for older programs.</summary>
    public static XElement? Choice(XElement alternate) =>
        alternate.Children("Choice").FirstOrDefault(c => (c.Attr("Requires") ?? string.Empty).Split(' ').All(r => r is "wps" or "wpg" or "wp14" or "w14" or "w15" or "a14"))
        ?? alternate.Child("Fallback") ?? alternate.Child("Choice");

    public static SKColor Blend(SKColor over, SKColor under, float part) => new(
        (byte)Math.Clamp((over.Red * part) + (under.Red * (1 - part)), 0, 255),
        (byte)Math.Clamp((over.Green * part) + (under.Green * (1 - part)), 0, 255),
        (byte)Math.Clamp((over.Blue * part) + (under.Blue * (1 - part)), 0, 255));
}
