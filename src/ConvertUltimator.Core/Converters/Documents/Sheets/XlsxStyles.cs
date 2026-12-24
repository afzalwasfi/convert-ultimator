using System.Globalization;
using System.Xml.Linq;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Layout.Charts;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Sheets;

/// <summary>Reads xl/styles.xml: fonts, fills, lines and number formats, and the changes rules and tables make.</summary>
internal sealed class XlsxStyles
{
    private readonly ThemeColors _theme;
    private readonly List<SKColor>? _palette;
    private readonly Dictionary<int, string> _codes = [];

    public XlsxStyles(XElement? root, ThemeColors theme)
    {
        _theme = theme;
        _palette = Child(Child(root, "colors"), "indexedColors")?.Elements() is { } own ? [.. own.Select(c => ThemeColors.Hex((string?)c.Attribute("rgb")) ?? SKColors.Black).Skip(8)] : null;
        foreach (var code in Part(root, "numFmts"))
        {
            if (Int(code, "numFmtId") is { } id)
            {
                _codes[id] = (string?)code.Attribute("formatCode") ?? NumberCode.General;
            }
        }

        var fonts = Part(root, "fonts").Select(f => Font(f, Look.Default)).ToList();
        var fills = Part(root, "fills").Select(Fill).ToList();
        var borders = Part(root, "borders").ToList();
        var named = Part(root, "cellStyleXfs").ToList();
        Usual = fonts.Count > 0 ? fonts[0] : Look.Default;

        foreach (var xf in Part(root, "cellXfs"))
        {
            var align = Child(xf, "alignment") ?? (xf.Attribute("applyAlignment") is null && Int(xf, "xfId") is { } parent && parent < named.Count ? Child(named[parent], "alignment") : null);
            var style = new CellStyle
            {
                Font = Int(xf, "fontId") is { } font && font < fonts.Count ? fonts[font] : Usual,
                Fill = Int(xf, "fillId") is { } fill && fill < fills.Count ? fills[fill] : null,
                Format = Code(Int(xf, "numFmtId") ?? 0),
            };
            if (Int(xf, "borderId") is { } border && border < borders.Count)
            {
                style = Lines(borders[border], style);
            }

            Cells.Add(align is null ? style : Align(align, style));
        }

        foreach (var patch in Part(root, "dxfs"))
        {
            Patches.Add(Patch(patch));
        }

        foreach (var table in Part(root, "tableStyles"))
        {
            if ((string?)table.Attribute("name") is { } name)
            {
                TableStyles[name] = table.Elements().Where(e => Int(e, "dxfId") is { } id && id < Patches.Count)
                    .GroupBy(e => (string?)e.Attribute("type") ?? string.Empty).ToDictionary(g => g.Key, g => (Patches[Int(g.First(), "dxfId")!.Value], Int(g.First(), "size") ?? 1));
            }
        }
    }

    /// <summary>The font of a cell that says nothing; column widths count in its digits.</summary>
    public Look Usual { get; }

    public List<CellStyle> Cells { get; } = [];

    public List<StylePatch> Patches { get; } = [];

    /// <summary>Styles made by the user: for each part of a table the changes, and how many rows a stripe has.</summary>
    public Dictionary<string, Dictionary<string, (StylePatch Patch, int Size)>> TableStyles { get; } = new(StringComparer.OrdinalIgnoreCase);

    public static int? Int(XElement? element, string name) => int.TryParse((string?)element?.Attribute(name), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value) && value >= 0 ? value : null;

    public static double? Real(XElement? element, string name) => double.TryParse((string?)element?.Attribute(name), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) ? value : null;

    public static bool? Flag(XElement? element, string name) => (string?)element?.Attribute(name) is { } value ? value is "1" or "true" or "on" : null;

    public static XElement? Child(XElement? element, string name) => element?.Elements().FirstOrDefault(e => e.Name.LocalName == name);

    public SKColor? Color(XElement? element)
    {
        if (element is null || Flag(element, "auto") == true)
        {
            return null;
        }

        var color = Int(element, "theme") is { } theme ? _theme[theme]
            : ThemeColors.Hex((string?)element.Attribute("rgb")) ?? (Int(element, "indexed") is { } index ? IndexedColors.At(index, _palette) : null);
        return color is { } found ? ThemeColors.Tint(found, Real(element, "tint") ?? 0) : null;
    }

    /// <summary>Also for the parts of rich text, whose element is called rPr.</summary>
    public Look Font(XElement element, Look start)
    {
        var look = start;
        foreach (var e in element.Elements())
        {
            var on = (string?)e.Attribute("val") is not ("0" or "false" or "none");
            look = e.Name.LocalName switch
            {
                "b" => look with { Bold = on },
                "i" => look with { Italic = on },
                "u" => look with { Underline = on },
                "strike" => look with { Strike = on },
                "sz" => look with { Size = (float)Math.Clamp(Real(e, "val") ?? 11, 1, 409) },
                "color" => look with { Color = Color(e) ?? SKColors.Black },
                "name" or "rFont" => look with { Font = (string?)e.Attribute("val") is { Length: > 0 } name ? name : look.Font },
                "vertAlign" => look with { Script = (string?)e.Attribute("val") switch { "superscript" => Script.Super, "subscript" => Script.Sub, _ => Script.None } },
                _ => look,
            };
        }

        return look;
    }

    private static IEnumerable<XElement> Part(XElement? root, string name) => Child(root, name)?.Elements()
        .SelectMany(e => e.Name.LocalName == "AlternateContent" ? (Child(e, "Fallback") ?? Child(e, "Choice"))?.Elements() ?? [] : [e]).Where(e => e.Name.LocalName != "extLst") ?? [];

    private string Code(int id) => _codes.GetValueOrDefault(id) is { } own && id is not (14 or 22) ? own : NumberCode.FromId(id);

    private SKColor? Fill(XElement fill)
    {
        if (Child(fill, "gradientFill") is { } gradient)
        {
            // One colour for the whole: the middle of the first and the last.
            var stops = gradient.Elements().Select(s => Color(Child(s, "color"))).OfType<SKColor>().ToList();
            return stops.Count == 0 ? null : Mix(stops[0], stops[^1], 0.5f);
        }

        var pattern = Child(fill, "patternFill");
        var kind = (string?)pattern?.Attribute("patternType");
        var front = Color(Child(pattern, "fgColor"));
        var back = Color(Child(pattern, "bgColor"));
        return kind switch
        {
            null or "none" => null,
            "solid" => front ?? SKColors.Black,
            _ => Mix(back ?? SKColors.White, front ?? SKColors.Black, Shade(kind)),
        };
    }

    /// <summary>How much ink a pattern has. Its mean colour is easier to read through than lines.</summary>
    public static float Shade(string kind) => kind switch
    {
        "darkGray" => 0.75f,
        "mediumGray" or "darkHorizontal" or "darkVertical" or "darkDown" or "darkUp" or "darkGrid" or "darkTrellis" => 0.5f,
        "gray125" => 0.125f,
        "gray0625" => 0.0625f,
        _ => 0.25f,
    };

    public static SKColor Mix(SKColor a, SKColor b, float part) => new((byte)(a.Red + ((b.Red - a.Red) * part)), (byte)(a.Green + ((b.Green - a.Green) * part)), (byte)(a.Blue + ((b.Blue - a.Blue) * part)));

    private CellStyle Lines(XElement border, CellStyle style)
    {
        var diagonal = Line(Child(border, "diagonal")) ?? default;
        return style with
        {
            Left = Line(Child(border, "left") ?? Child(border, "start")) ?? default,
            Right = Line(Child(border, "right") ?? Child(border, "end")) ?? default,
            Top = Line(Child(border, "top")) ?? default,
            Bottom = Line(Child(border, "bottom")) ?? default,
            Falling = Flag(border, "diagonalDown") == true ? diagonal : default,
            Rising = Flag(border, "diagonalUp") == true ? diagonal : default,
        };
    }

    private CellLine? Line(XElement? line) => (string?)line?.Attribute("style") is { } kind && Kind(kind) is var known and not LineKind.None ? new CellLine(known, Color(Child(line, "color")) ?? SKColors.Black) : null;

    private static LineKind Kind(string name) => name switch
    {
        "none" => LineKind.None,
        "hair" => LineKind.Hair,
        "dotted" => LineKind.Dotted,
        "dashDotDot" => LineKind.DashDotDot,
        "dashDot" => LineKind.DashDot,
        "dashed" => LineKind.Dashed,
        "mediumDashDotDot" => LineKind.MediumDashDotDot,
        "slantDashDot" => LineKind.SlantDashDot,
        "mediumDashDot" => LineKind.MediumDashDot,
        "mediumDashed" => LineKind.MediumDashed,
        "medium" => LineKind.Medium,
        "double" => LineKind.Double,
        "thick" => LineKind.Thick,
        _ => LineKind.Thin,
    };

    private static CellStyle Align(XElement align, CellStyle style)
    {
        var turn = Int(align, "textRotation") ?? 0;
        return style with
        {
            Across = (string?)align.Attribute("horizontal") switch
            {
                "left" => Across.Left,
                "center" => Across.Center,
                "right" => Across.Right,
                "fill" => Across.Fill,
                "justify" => Across.Justify,
                "centerContinuous" => Across.CenterAcross,
                "distributed" => Across.Distributed,
                _ => Across.General,
            },
            Upright = (string?)align.Attribute("vertical") switch
            {
                "top" => Upright.Top,
                "center" => Upright.Center,
                "justify" or "distributed" => Upright.Justify,
                _ => Upright.Bottom,
            },
            Wrap = Flag(align, "wrapText") == true,
            Shrink = Flag(align, "shrinkToFit") == true,
            Stacked = turn == 255,
            Turn = turn is > 0 and <= 90 ? turn : turn is > 90 and <= 180 ? 90 - turn : 0,
            Indent = Math.Min(Int(align, "indent") ?? 0, 250),
            RightToLeft = Int(align, "readingOrder") switch { 1 => false, 2 => true, _ => null },
        };
    }

    public StylePatch Patch(XElement dxf)
    {
        var patch = new StylePatch();
        if (Child(dxf, "font") is { } font)
        {
            patch = patch with { Bold = On(font, "b"), Italic = On(font, "i"), Underline = On(font, "u"), Strike = On(font, "strike"), Color = Color(Child(font, "color")) };
        }

        if (Child(dxf, "fill") is { } fill)
        {
            // Here a solid fill has its colour in the background.
            var pattern = Child(fill, "patternFill");
            var kind = (string?)pattern?.Attribute("patternType");
            patch = patch with { Fill = kind is null or "solid" ? Color(Child(pattern, "bgColor")) ?? Color(Child(pattern, "fgColor")) ?? (Child(fill, "gradientFill") is null ? null : Fill(fill)) : Fill(fill) };
        }

        if (Child(dxf, "border") is { } border)
        {
            patch = patch with
            {
                Left = Line(Child(border, "left")),
                Right = Line(Child(border, "right")),
                Top = Line(Child(border, "top")),
                Bottom = Line(Child(border, "bottom")),
                Within = Line(Child(border, "horizontal")),
                Beside = Line(Child(border, "vertical")),
            };
        }

        return Child(dxf, "numFmt") is { } format && (string?)format.Attribute("formatCode") is { } code ? patch with { Format = code } : patch;

        static bool? On(XElement font, string name) => Child(font, name) is { } e ? (string?)e.Attribute("val") is not ("0" or "false" or "none") : null;
    }
}
