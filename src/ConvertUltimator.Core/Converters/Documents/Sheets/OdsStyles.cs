using System.Globalization;
using System.Text;
using System.Xml.Linq;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Layout.Charts;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Sheets;

/// <summary>The settings of one OpenDocument style with those of its parents. Names look like "text/font-size".</summary>
internal sealed class OdsLook(Dictionary<string, string> all, string? data)
{
    public string? Data => data;

    public string? this[string name] => all.GetValueOrDefault(name);

    public IReadOnlyDictionary<string, string> All => all;

    public float? Points(string name) => OdsStyles.Length(this[name]);
}

/// <summary>Reads the styles of an OpenDocument spreadsheet or chart.</summary>
internal sealed class OdsStyles
{
    private const int MostParents = 20;

    private readonly Dictionary<(string Family, string Name), XElement> _styles = [];
    private readonly Dictionary<string, XElement> _usual = [];
    private readonly Dictionary<string, XElement> _numbers = [];
    private readonly Dictionary<string, string> _fonts = [];
    private readonly Dictionary<(string Family, string Name), OdsLook> _known = [];
    private readonly Dictionary<string, string> _codes = [];

    /// <summary>Named fills and arrows, and the pages.</summary>
    public Dictionary<string, XElement> Pages { get; } = [];

    public Dictionary<string, XElement> Masters { get; } = [];

    public Dictionary<string, XElement> Gradients { get; } = [];

    /// <summary>Later ones win, as the styles of the content come after those of the document.</summary>
    public void Add(XElement? root)
    {
        foreach (var part in root?.Elements() ?? [])
        {
            foreach (var e in part.Name.LocalName is "font-face-decls" or "styles" or "automatic-styles" or "master-styles" ? part.Elements() : [])
            {
                var name = Get(e, "name");
                switch (e.Name.LocalName)
                {
                    case "font-face" when name is not null:
                        _fonts[name] = Get(e, "font-family") ?? name;
                        break;
                    case "default-style":
                        _usual[Get(e, "family") ?? string.Empty] = e;
                        break;
                    case "style" when name is not null:
                        _styles[(Get(e, "family") ?? string.Empty, name)] = e;
                        if (Get(e, "display-name") is { } shown)
                        {
                            // Conditional formatting names styles the way people see them.
                            _styles.TryAdd((Get(e, "family") ?? string.Empty, shown), e);
                        }

                        break;
                    case "page-layout" when name is not null:
                        Pages[name] = e;
                        break;
                    case "master-page" when name is not null:
                        Masters[name] = e;
                        break;
                    case "gradient" when name is not null:
                        Gradients[name] = e;
                        break;
                    case "number-style" or "currency-style" or "percentage-style" or "date-style" or "time-style" or "boolean-style" or "text-style" when name is not null:
                        _numbers[name] = e;
                        break;
                }
            }
        }
    }

    /// <summary>An attribute by its name without the namespace.</summary>
    public static string? Get(XElement? e, string name)
    {
        for (var a = e?.FirstAttribute; a is not null; a = a.NextAttribute)
        {
            if (a.Name.LocalName == name && !a.IsNamespaceDeclaration)
            {
                return a.Value;
            }
        }

        return null;
    }

    public static XElement? Child(XElement? e, string name) => e?.Elements().FirstOrDefault(c => c.Name.LocalName == name);

    public static int Whole(string? text, int usual) => int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value) ? value : usual;

    public static double? Real(string? text) => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) ? value : null;

    /// <summary>"2.5cm" in points.</summary>
    public static float? Length(string? text)
    {
        if (text is null)
        {
            return null;
        }

        var end = text.Length;
        while (end > 0 && (char.IsAsciiLetter(text[end - 1]) || text[end - 1] == ' '))
        {
            end--;
        }

        return Real(text[..end]) is not { } number ? null : (float)Math.Clamp(number * (text[end..].Trim() switch
        {
            "cm" => 72 / 2.54,
            "mm" => 72 / 25.4,
            "in" => 72,
            "pc" => 12,
            "px" => 0.75,
            _ => 1,
        }), -1e6, 1e6);
    }

    public static SKColor? Color(string? text) => text is { Length: 7 } && text[0] == '#' ? ThemeColors.Hex(text[1..]) : null;

    public OdsLook Look(string family, string? name)
    {
        var key = (family, name ?? string.Empty);
        if (_known.TryGetValue(key, out var known))
        {
            return known;
        }

        var all = new Dictionary<string, string>();
        string? data = null;
        if (_usual.TryGetValue(family, out var usual))
        {
            Collect(usual, all);

            // LibreOffice writes this but doesn't follow it itself.
            all.Remove("own/wrap-option");
        }

        foreach (var style in Chain(family, name).Reverse())
        {
            Collect(style, all);
            data = Get(style, "data-style-name") ?? data;
        }

        return _known[key] = new OdsLook(all, data);
    }

    /// <summary>Only what the style itself says, for conditional formatting.</summary>
    public OdsLook Own(string name)
    {
        var all = new Dictionary<string, string>();
        string? data = null;
        foreach (var style in Chain("table-cell", name).Reverse().Where(s => Get(s, "name") != "Default"))
        {
            Collect(style, all);
            data = Get(style, "data-style-name") ?? data;
        }

        return new OdsLook(all, data);
    }

    /// <summary>The name of the page of a table style, which only the style itself has.</summary>
    public string? Master(string? table) => table is not null && _styles.TryGetValue(("table", table), out var style) ? Get(style, "master-page-name") : null;

    public IEnumerable<(string Condition, string Style)> Conditions(string cell) => _styles.TryGetValue(("table-cell", cell), out var style)
        ? style.Elements().Where(m => m.Name.LocalName == "map").Select(m => (Get(m, "condition") ?? string.Empty, Get(m, "apply-style-name") ?? string.Empty)) : [];

    private IEnumerable<XElement> Chain(string family, string? name)
    {
        for (var i = 0; i < MostParents && name is not null && _styles.TryGetValue((family, name), out var style); i++)
        {
            yield return style;
            name = Get(style, "parent-style-name");
        }
    }

    private static void Collect(XElement style, Dictionary<string, string> all)
    {
        foreach (var part in style.Elements().Where(p => p.Name.LocalName.EndsWith("-properties", StringComparison.Ordinal)))
        {
            var group = part.Name.LocalName switch
            {
                "text-properties" => "text/",
                "paragraph-properties" => "paragraph/",
                "graphic-properties" => "graphic/",
                "chart-properties" => "chart/",
                _ => "own/",
            };
            foreach (var a in part.Attributes().Where(a => !a.IsNamespaceDeclaration))
            {
                all[group + a.Name.LocalName] = a.Value;
                if (a.Name.LocalName is "border" or "padding")
                {
                    foreach (var side in (string[])["left", "right", "top", "bottom"])
                    {
                        all[group + a.Name.LocalName + "-" + side] = a.Value;
                    }
                }
            }
        }
    }

    public CellStyle Cell(OdsLook look)
    {
        var turn = Real(look["own/rotation-angle"]?.Replace("deg", string.Empty, StringComparison.Ordinal)) ?? 0;
        turn = ((turn % 360) + 360) % 360;
        var side = look["own/text-align-source"] == "value-type" ? null : look["paragraph/text-align"];
        return new CellStyle
        {
            Font = Font(look, Layout.Look.Default with { Font = "Arial", Size = 10 }),
            Format = Code(look.Data),
            Fill = Color(look["own/background-color"]),
            Left = Line(look["own/border-left"]) ?? default,
            Right = Line(look["own/border-right"]) ?? default,
            Top = Line(look["own/border-top"]) ?? default,
            Bottom = Line(look["own/border-bottom"]) ?? default,
            Falling = Line(look["own/diagonal-tl-br"]) ?? default,
            Rising = Line(look["own/diagonal-bl-tr"]) ?? default,
            Across = look["own/repeat-content"] == "true" ? Across.Fill : side switch
            {
                "start" or "left" => Across.Left,
                "center" => Across.Center,
                "end" or "right" => Across.Right,
                "justify" => Across.Justify,
                _ => Across.General,
            },
            Upright = look["own/vertical-align"] switch { "top" => Upright.Top, "middle" => Upright.Center, "justify" => Upright.Justify, _ => Upright.Bottom },
            Wrap = look["own/wrap-option"] == "wrap",
            Shrink = look["own/shrink-to-fit"] == "true",
            Stacked = look["own/direction"] == "ttb",
            Turn = (int)Math.Round(turn > 270 || turn == 270 ? turn - 360 : turn > 90 ? 0 : turn),
            Indent = Math.Clamp((int)Math.Round((look.Points("paragraph/margin-left") ?? 0) / 10), 0, 250),
            RightToLeft = look["paragraph/writing-mode"] switch { "rl-tb" => true, "lr-tb" => false, _ => null },
        };
    }

    public Look Font(OdsLook look, Look start)
    {
        var size = look["text/font-size"];
        var place = look["text/text-position"];
        return start with
        {
            Font = (look["text/font-name"] is { } name && _fonts.TryGetValue(name, out var family) ? family : look["text/font-family"])?.Split(',')[0].Trim().Trim('\'') is { Length: > 0 } font ? font : start.Font,
            Size = size?.EndsWith('%') == true ? start.Size * (float)(Real(size[..^1]) ?? 100) / 100 : Math.Clamp(Length(size) ?? start.Size, 1, 409),
            Bold = look["text/font-weight"] is { } weight ? weight == "bold" || Whole(weight, 400) >= 600 : start.Bold,
            Italic = look["text/font-style"] is { } slant ? slant is "italic" or "oblique" : start.Italic,
            Underline = look["text/text-underline-style"] is { } under ? under != "none" : start.Underline,
            Strike = (look["text/text-line-through-style"] ?? look["text/text-line-through-type"]) is { } strike ? strike != "none" : start.Strike,
            Color = look["text/use-window-font-color"] == "true" ? SKColors.Black : Color(look["text/color"]) ?? start.Color,
            Script = place is null ? start.Script : place.StartsWith("super", StringComparison.Ordinal) || Real(place.Split('%')[0]) > 0 ? Script.Super : place.StartsWith("sub", StringComparison.Ordinal) || Real(place.Split('%')[0]) < 0 ? Script.Sub : Script.None,
        };
    }

    /// <summary>"0.75pt solid #ff0000"</summary>
    public static CellLine? Line(string? text)
    {
        if (text is null)
        {
            return null;
        }

        var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || parts.Contains("none") || parts.Contains("hidden"))
        {
            return default(CellLine);
        }

        var thick = parts.Select(p => char.IsAsciiDigit(p[0]) ? Length(p) : null).FirstOrDefault(l => l is not null) ?? (parts.Contains("thick") ? 2.5f : parts.Contains("medium") ? 1.5f : 0.75f);
        var color = parts.Select(Color).FirstOrDefault(c => c is not null) ?? SKColors.Black;
        var kind = parts.FirstOrDefault(p => p is "dotted" or "dashed" or "fine-dashed" or "dash-dot" or "dash-dot-dot" or "double" or "double-thin" or "solid" or "groove" or "ridge" or "inset" or "outset") ?? "solid";
        if (thick <= 0)
        {
            return default(CellLine);
        }

        var wide = thick > 1.2f;
        return new CellLine(kind switch
        {
            "dotted" => LineKind.Dotted,
            "dashed" => wide ? LineKind.MediumDashed : LineKind.Dashed,
            "fine-dashed" => LineKind.Dashed,
            "dash-dot" => wide ? LineKind.MediumDashDot : LineKind.DashDot,
            "dash-dot-dot" => wide ? LineKind.MediumDashDotDot : LineKind.DashDotDot,
            "double" or "double-thin" => LineKind.Double,
            _ => thick < 0.4f ? LineKind.Hair : !wide ? LineKind.Thin : thick < 2.2f ? LineKind.Medium : LineKind.Thick,
        }, color);
    }

    public StylePatch Patch(string name)
    {
        var look = Own(name);
        return new StylePatch
        {
            Bold = look["text/font-weight"] is { } weight ? weight == "bold" || Whole(weight, 400) >= 600 : null,
            Italic = look["text/font-style"] is { } slant ? slant != "normal" : null,
            Underline = look["text/text-underline-style"] is { } under ? under != "none" : null,
            Strike = look["text/text-line-through-style"] is { } strike ? strike != "none" : null,
            Color = Color(look["text/color"]),
            Fill = Color(look["own/background-color"]),
            Left = Line(look["own/border-left"]),
            Right = Line(look["own/border-right"]),
            Top = Line(look["own/border-top"]),
            Bottom = Line(look["own/border-bottom"]),
            Format = look.Data is { } data ? Code(data) : null,
        };
    }

    /// <summary>The format code as Excel writes it.</summary>
    public string Code(string? name)
    {
        if (name is null)
        {
            return NumberCode.General;
        }

        return _codes.TryGetValue(name, out var known) ? known : _codes[name] = Sections(name);
    }

    private string Sections(string name)
    {
        if (!_numbers.TryGetValue(name, out var style))
        {
            return NumberCode.General;
        }

        var maps = style.Elements().Where(e => e.Name.LocalName == "map")
            .Select(m => (When: (Get(m, "condition") ?? string.Empty).Replace("value()", string.Empty, StringComparison.Ordinal).Replace(" ", string.Empty, StringComparison.Ordinal).Replace("!=", "<>", StringComparison.Ordinal), Style: Get(m, "apply-style-name")))
            .Where(m => m.Style is not null && m.Style != name && _numbers.ContainsKey(m.Style)).Take(3).ToList();
        var own = One(style);
        if (maps.Count == 0)
        {
            return own;
        }

        var parts = maps.Select(m => One(_numbers[m.Style!])).ToList();
        var signs = string.Join(' ', maps.Select(m => m.When));

        // The usual order needs no conditions: above zero, below zero, zero, words.
        return signs switch
        {
            ">=0" => parts[0] + ";" + own,
            ">0 <0" or ">0 <0 =0" => string.Join(';', parts) + ";" + own,
            _ => string.Concat(maps.Select((m, i) => "[" + m.When + "]" + parts[i] + ";").Take(2)) + own,
        };
    }

    private static string One(XElement style)
    {
        var kind = style.Name.LocalName;
        if (kind == "boolean-style")
        {
            return NumberCode.General;
        }

        var parts = style.Elements().ToList();
        if (kind == "date-style" && Get(style, "automatic-order") == "true" && !parts.Exists(p => Get(p, "textual") == "true" || p.Name.LocalName is "day-of-week"))
        {
            return parts.Exists(p => p.Name.LocalName == "hours") ? NumberCode.ShortDateTime : NumberCode.ShortDate;
        }

        var code = new StringBuilder();
        var color = Color(Get(Child(style, "text-properties"), "color"));
        code.Append(color is null ? string.Empty : ((uint)color.Value & 0xFFFFFF) switch
        {
            0xFF0000 => "[Red]",
            0x0000FF => "[Blue]",
            0x00FF00 => "[Green]",
            0xFFFF00 => "[Yellow]",
            0xFF00FF => "[Magenta]",
            0x00FFFF => "[Cyan]",
            0xFFFFFF => "[White]",
            0x000000 => "[Black]",
            _ => string.Empty,
        });
        var open = Get(style, "truncate-on-overflow") == "false";
        foreach (var part in parts)
        {
            var wide = Get(part, "style") == "long";
            switch (part.Name.LocalName)
            {
                case "number":
                    code.Append(Number(part));
                    break;
                case "scientific-number":
                    code.Append(Number(part)).Append("E+").Append('0', Math.Clamp(Whole(Get(part, "min-exponent-digits"), 2), 1, 9));
                    break;
                case "fraction":
                    var under = Get(part, "denominator-value") ?? new string('?', Math.Clamp(Whole(Get(part, "min-denominator-digits"), 1), 1, 9));
                    code.Append(Get(part, "min-integer-digits") is null ? string.Empty : Whole(Get(part, "min-integer-digits"), 0) > 0 ? "0 " : "# ").Append('?', Math.Clamp(Whole(Get(part, "min-numerator-digits"), 1), 1, 9)).Append('/').Append(under);
                    break;
                case "currency-symbol":
                    code.Append(part.Value.Length == 0 ? "$" : Quoted(part.Value));
                    break;
                case "text":
                    code.Append(Get(part, "blank-width-char") is { Length: > 0 } blank ? "_" + blank[0] : kind == "percentage-style" && part.Value.Contains('%') ? string.Join("%", part.Value.Split('%').Select(Quoted)) : Quoted(part.Value));
                    break;
                case "text-content":
                    code.Append('@');
                    break;
                case "fill-character" when part.Value.Length > 0:
                    code.Append('*').Append(part.Value[0]);
                    break;
                case "day":
                    code.Append(wide ? "dd" : "d");
                    break;
                case "month":
                    code.Append(Get(part, "textual") == "true" ? wide ? "mmmm" : "mmm" : wide ? "mm" : "m");
                    break;
                case "year":
                    code.Append(wide ? "yyyy" : "yy");
                    break;
                case "day-of-week":
                    code.Append(wide ? "dddd" : "ddd");
                    break;
                case "hours":
                    code.Append(open ? "[h]" : wide ? "hh" : "h");
                    open = false;
                    break;
                case "minutes":
                    code.Append(open ? "[m]" : wide ? "mm" : "m");
                    open = false;
                    break;
                case "seconds":
                    code.Append(open ? "[s]" : wide ? "ss" : "s");
                    if (Whole(Get(part, "decimal-places"), 0) is > 0 and < 10 and var places)
                    {
                        code.Append('.').Append('0', places);
                    }

                    open = false;
                    break;
                case "am-pm":
                    code.Append("AM/PM");
                    break;
            }
        }

        return code.Length == 0 ? NumberCode.General : code.ToString();
    }

    private static string Number(XElement part)
    {
        var whole = Math.Clamp(Whole(Get(part, "min-integer-digits"), 1), 0, 30);
        if (Get(part, "decimal-places") is null && Get(part, "grouping") != "true" && part.Name.LocalName == "number" && whole <= 1)
        {
            return NumberCode.General;
        }

        var places = Math.Clamp(Whole(Get(part, "decimal-places"), 0), 0, 30);
        var least = Math.Clamp(Whole(Get(part, "min-decimal-places"), places), 0, places);
        var code = Get(part, "grouping") == "true" ? "#," + new string('0', whole).PadLeft(Math.Max(3, whole), '#') : whole == 0 ? "#" : new string('0', whole);
        for (var i = 1; i < part.Elements().Count() + 1 && i <= 10; i++)
        {
            // Words between the digits, such as the bars in phone numbers: counted from the right.
            var inner = part.Elements().ElementAt(i - 1);
            if (inner.Name.LocalName == "embedded-text" && Whole(Get(inner, "position"), -1) is >= 0 and var at && at <= code.Length)
            {
                var right = 0;
                var cut = code.Length;
                while (cut > 0 && right < at)
                {
                    cut--;
                    right += code[cut] is '0' or '#' ? 1 : 0;
                }

                code = code.Insert(cut, Quoted(inner.Value));
            }
        }

        code += places == 0 ? string.Empty : "." + new string('0', least) + new string('#', places - least);
        for (var factor = Real(Get(part, "display-factor")) ?? 1; factor >= 1000 && code.Length < 100; factor /= 1000)
        {
            code += ",";
        }

        return code;
    }

    private static string Quoted(string text) => text.Length == 0 ? string.Empty
        : text.All(c => c is ' ' or '-' or '/' or ':' or '(' or ')' or '+' or '$' or ',') ? text.Replace(",", "\\,", StringComparison.Ordinal)
        : text.Length == 1 && text != "\"" ? text == "%" ? "\\%" : "\\" + text
        : "\"" + text.Replace("\"", "\"\\\"\"", StringComparison.Ordinal) + "\"";
}
