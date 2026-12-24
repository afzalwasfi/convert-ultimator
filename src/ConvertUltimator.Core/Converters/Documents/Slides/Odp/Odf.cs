using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Globalization;
using System.Xml.Linq;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Slides.Odp;

/// <summary>Finds elements and values of OpenDocument files by their usual names, such as "draw:style-name", whatever prefix a file uses.</summary>
internal static class Odf
{
    private const string Oasis = "urn:oasis:names:tc:opendocument:xmlns:";

    public static readonly FrozenDictionary<string, string> Spaces = new Dictionary<string, string>
    {
        ["office"] = Oasis + "office:1.0",
        ["style"] = Oasis + "style:1.0",
        ["text"] = Oasis + "text:1.0",
        ["table"] = Oasis + "table:1.0",
        ["draw"] = Oasis + "drawing:1.0",
        ["fo"] = Oasis + "xsl-fo-compatible:1.0",
        ["svg"] = Oasis + "svg-compatible:1.0",
        ["presentation"] = Oasis + "presentation:1.0",
        ["number"] = Oasis + "datastyle:1.0",
        ["meta"] = Oasis + "meta:1.0",
        ["chart"] = Oasis + "chart:1.0",
        ["manifest"] = Oasis + "manifest:1.0",
        ["xlink"] = "http://www.w3.org/1999/xlink",
        ["dc"] = "http://purl.org/dc/elements/1.1/",
        ["loext"] = "urn:org:documentfoundation:names:experimental:office:xmlns:loext:1.0",
        ["drawooo"] = "http://openoffice.org/2010/draw",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly ConcurrentDictionary<string, XName> Names = new(StringComparer.Ordinal);

    public static XName Name(string name) => Names.GetOrAdd(name, n => n.Split(':') is [var space, var local] ? XName.Get(local, Spaces[space]) : n);

    public static string? Get(this XElement? element, string name) => element?.Attribute(Name(name))?.Value;

    public static XElement? One(this XElement? element, string name) => element?.Element(Name(name));

    public static IEnumerable<XElement> All(this XElement? element, string name) => element?.Elements(Name(name)) ?? [];

    public static bool Is(this XElement element, string name) => element.Name == Name(name);

    public static double? Number(string? text) => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) ? value : null;

    /// <summary>A length such as "1.25cm", in points.</summary>
    public static float? Length(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        text = text.Trim();
        var end = text.Length;
        while (end > 0 && (char.IsAsciiLetter(text[end - 1]) || text[end - 1] == '%'))
        {
            end--;
        }

        double? times = text[end..].ToLowerInvariant() switch
        {
            "cm" => 72 / 2.54,
            "mm" => 72 / 25.4,
            "in" or "inch" => 72,
            "pt" => 1,
            "pc" or "pi" => 12,
            "px" => 0.75,
            "" when Number(text) == 0 => 0,
            _ => null,
        };
        return times is { } t && Number(text[..end]) is { } value ? (float)Math.Clamp(value * t, -1e6, 1e6) : null;
    }

    /// <summary>1 for "100%".</summary>
    public static float? Percent(string? text) => text is not null && text.TrimEnd().EndsWith('%') && Number(text.TrimEnd()[..^1]) is { } value ? (float)Math.Clamp(value / 100, -1e6, 1e6) : null;

    /// <summary>In degrees. Old files count tenths of degrees without saying so.</summary>
    public static float? Angle(string? text) => text switch
    {
        null => null,
        _ when text.EndsWith("deg", StringComparison.Ordinal) => (float?)Number(text[..^3]),
        _ when text.EndsWith("grad", StringComparison.Ordinal) => (float?)(Number(text[..^4]) * 0.9),
        _ when text.EndsWith("rad", StringComparison.Ordinal) => (float?)(Number(text[..^3]) * 180 / Math.PI),
        _ => (float?)(Number(text) / 10),
    };

    public static SKColor? Color(string? text) => text is ['#', .. { Length: 6 } hex] && uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value) ? new SKColor(0xFF000000 | value) : null;

    /// <summary>The numbers of a list such as "0 0 21600 21600".</summary>
    public static List<double> Numbers(string? text) => [.. (text ?? string.Empty).Split([' ', ','], StringSplitOptions.RemoveEmptyEntries).Take(1_000_000).Select(n => Number(n) ?? 0)];
}
