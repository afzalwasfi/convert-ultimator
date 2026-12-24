using System.Globalization;
using System.Xml.Linq;
using ConvertUltimator.Core.Converters.Documents.Layout;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Words;

/// <summary>Properties of one kind out of OpenDocument styles, by local name. A new one is made for every style on top.</summary>
internal sealed class OdtLook
{
    public static readonly OdtLook Empty = new([], []);

    private static readonly string[] Sides = ["top", "right", "bottom", "left"];

    private readonly Dictionary<string, string> _values;
    private readonly Dictionary<string, XElement> _parts;

    private OdtLook(Dictionary<string, string> values, Dictionary<string, XElement> parts) => (_values, _parts) = (values, parts);

    public string? this[string name] => _values.GetValueOrDefault(name);

    /// <summary>Such as "tab-stops" or "columns".</summary>
    public XElement? Part(string name) => _parts.GetValueOrDefault(name);

    /// <summary>A length in points. Null for parts in percent and for words such as "normal".</summary>
    public float? Length(string name) => Points(this[name]);

    public bool Is(string name) => this[name] is "true" or "always";

    public static float? Points(string? text) => text is null || text.EndsWith('%') ? null : WordXml.Measure(text, 1);

    /// <summary>1 for "100%".</summary>
    public static float? Percent(string? text) => text is not null && text.TrimEnd().EndsWith('%') && float.TryParse(text.AsSpan().TrimEnd()[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && float.IsFinite(n) ? Math.Clamp(n, -10_000, 10_000) / 100 : null;

    public static SKColor? Color(string? text) => text is null or "transparent" or "none" ? null : WordXml.Hex(text) ?? WordTheme.Preset(text);

    /// <param name="fonts">Finds the family of a font that is named here.</param>
    public OdtLook With(XElement? properties, OdtFonts? fonts = null)
    {
        if (properties is null || (!properties.HasAttributes && !properties.HasElements))
        {
            return this;
        }

        var (values, parts) = (new Dictionary<string, string>(_values), _parts);
        foreach (var name in (ReadOnlySpan<string>)["margin", "padding", "border", "border-line-width"])
        {
            // One value for all sides, which single sides can still change.
            if (properties.Attr(name) is { } all)
            {
                foreach (var side in Sides)
                {
                    Put(name == "border-line-width" ? $"border-line-width-{side}" : $"{name}-{side}", all);
                }

                if (name == "border")
                {
                    foreach (var side in Sides)
                    {
                        values.Remove("border-line-width-" + side);
                    }
                }
            }
        }

        if (properties.Attr("line-height") is not null || properties.Attr("line-height-at-least") is not null || properties.Attr("line-spacing") is not null)
        {
            values.Remove("line-height");
            values.Remove("line-height-at-least");
            values.Remove("line-spacing");
        }

        foreach (var attribute in properties.Attributes())
        {
            var name = attribute.Name.LocalName;
            if (!attribute.IsNamespaceDeclaration && name is not ("margin" or "padding" or "border" or "border-line-width"))
            {
                Put(name, attribute.Value);
            }
        }

        foreach (var kind in (ReadOnlySpan<string>)["", "-asian", "-complex"])
        {
            if (fonts?.Family(properties, kind) is { } family)
            {
                values["font" + kind] = family;
            }
        }

        // "The colour of the window's text" and a colour take each other's place.
        if (properties.Attr("use-window-font-color") == "true")
        {
            values.Remove("color");
        }
        else if (properties.Attr("color") is not null)
        {
            values.Remove("use-window-font-color");
        }

        foreach (var part in properties.Elements())
        {
            parts = ReferenceEquals(parts, _parts) ? new(_parts) : parts;
            parts[part.Name.LocalName] = part;
        }

        return new OdtLook(values, parts);

        void Put(string name, string value)
        {
            // Parts in percent count from the style below.
            if (Percent(value) is { } part && (name.StartsWith("font-size", StringComparison.Ordinal) || name.StartsWith("margin-", StringComparison.Ordinal) || name == "text-indent"))
            {
                value = ((Length(name) ?? (name.StartsWith("font", StringComparison.Ordinal) ? 12 : 0)) * part).ToString(CultureInfo.InvariantCulture) + "pt";
            }

            values[name] = value;
        }
    }

    /// <summary>Such as "0.5pt solid #000000".</summary>
    public Edge Edge(string side)
    {
        var text = this["border-" + side];
        if (text is null or "none" or "hidden")
        {
            return Layout.Edge.None;
        }

        var (width, color, kind) = (0.75f, SKColors.Black, EdgeKind.Solid);
        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            switch (word)
            {
                case "none" or "hidden":
                    return Layout.Edge.None;
                case "dotted":
                    kind = EdgeKind.Dotted;
                    break;
                case "dashed" or "dash-dot" or "dash-dot-dot" or "fine-dashed":
                    kind = EdgeKind.Dashed;
                    break;
                case "double" or "double-thin":
                    kind = EdgeKind.Double;
                    break;
                case "thin":
                    width = 0.75f;
                    break;
                case "medium":
                    width = 1.5f;
                    break;
                case "thick":
                    width = 3;
                    break;
                default:
                    if (Color(word) is { } own)
                    {
                        color = own;
                    }
                    else if (char.IsAsciiDigit(word[0]) || word[0] == '.')
                    {
                        width = Points(word) ?? width;
                    }

                    break;
            }
        }

        return width <= 0 ? Layout.Edge.None : new Edge(Math.Clamp(width, 0.25f, 60), color, kind, Math.Max(0, Length("padding-" + side) ?? 0));
    }

    public Edges? Edges()
    {
        var edges = new Edges(Edge("top"), Edge("right"), Edge("bottom"), Edge("left"));
        return edges is { Top.Width: 0, Right.Width: 0, Bottom.Width: 0, Left.Width: 0 } ? null : edges;
    }

    public SKRect Padding() => new(Math.Max(0, Length("padding-left") ?? 0), Math.Max(0, Length("padding-top") ?? 0), Math.Max(0, Length("padding-right") ?? 0), Math.Max(0, Length("padding-bottom") ?? 0));
}

/// <summary>The fonts that OpenDocument files give names of their own.</summary>
internal sealed class OdtFonts
{
    private readonly Dictionary<string, XElement> _faces = [];

    public void Add(XElement? faces)
    {
        foreach (var face in faces.Children("font-face"))
        {
            if (face.Attr("name") is { } name)
            {
                _faces.TryAdd(name, face);
            }
        }
    }

    /// <param name="kind">Empty, "-asian" or "-complex".</param>
    /// <returns>Null when these properties say nothing about the font.</returns>
    public string? Family(XElement properties, string kind)
    {
        var face = properties.Attr("font-name" + kind) is { } name ? _faces.GetValueOrDefault(name) : null;
        var family = face.Attr("font-family") ?? properties.Attr("font-family" + kind) ?? properties.Attr("font-name" + kind);
        if (string.IsNullOrWhiteSpace(family))
        {
            return null;
        }

        // Several can be named, in order. Features stand behind a colon: "Linux Libertine G:smcp".
        var names = family.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries).Select(f => f.Trim(' ', '\'', '"').Split(':')[0]).Where(f => f.Length > 0).ToList();
        if (names.FirstOrDefault(n => FontBook.Has(n) || FontBook.HasStandIn(n) || SignFonts.Is(n)) is { } known)
        {
            return known;
        }

        var generic = face.Attr("font-family-generic") ?? properties.Attr("font-family-generic" + kind);
        var pitch = face.Attr("font-pitch") ?? properties.Attr("font-pitch" + kind);
        return generic switch
        {
            "roman" => "Times New Roman",
            "modern" when pitch == "fixed" => "Courier New",
            "swiss" => "Arial",
            _ => names.FirstOrDefault(),
        };
    }
}
