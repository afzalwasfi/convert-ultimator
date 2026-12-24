using System.Globalization;
using System.Text;
using System.Xml.Linq;
using static ConvertUltimator.Core.Converters.Documents.Sheets.OdsStyles;

namespace ConvertUltimator.Core.Converters.Documents.Sheets;

/// <summary>Reads how the sheets of an OpenDocument file are printed.</summary>
internal static class OdsPages
{
    public static PrintSettings Read(OdsStyles styles, string? master, PrintSettings print)
    {
        if (!styles.Masters.TryGetValue(master ?? "Default", out var page))
        {
            return print;
        }

        if (!styles.Pages.TryGetValue(Get(page, "page-layout-name") ?? string.Empty, out var layout))
        {
            return print;
        }

        var own = Child(layout, "page-layout-properties");
        print = Paper(own, print);
        var (top, bottom) = (Child(Child(layout, "header-style"), "header-footer-properties"), Child(Child(layout, "footer-style"), "header-footer-properties"));
        var (header, footer) = (Child(page, "header"), Child(page, "footer"));
        if (Shown(header))
        {
            // The margin reaches down to the header here, not to the cells.
            print = print with { Header = Code(header!, styles), HeaderAt = print.Top, Top = print.Top + (Length(Get(top, "min-height") ?? Get(top, "height")) ?? 0) };
        }

        if (Shown(footer))
        {
            print = print with { Footer = Code(footer!, styles), FooterAt = print.Bottom, Bottom = print.Bottom + (Length(Get(bottom, "min-height") ?? Get(bottom, "height")) ?? 0) };
        }

        if (Child(page, "header-left") is { } evenTop && Shown(evenTop))
        {
            print = print with { EvenDiffers = true, EvenHeader = Code(evenTop, styles), EvenFooter = Child(page, "footer-left") is { } evenBottom && Shown(evenBottom) ? Code(evenBottom, styles) : print.Footer };
        }

        if (Child(page, "header-first") is { } firstTop && Shown(firstTop))
        {
            print = print with { FirstDiffers = true, FirstHeader = Code(firstTop, styles), FirstFooter = Child(page, "footer-first") is { } firstBottom && Shown(firstBottom) ? Code(firstBottom, styles) : print.Footer };
        }

        return print;
    }

    private static PrintSettings Paper(XElement? own, PrintSettings print)
    {
        float width = Math.Clamp(Length(Get(own, "page-width")) ?? print.Width, 36, 14400), height = Math.Clamp(Length(Get(own, "page-height")) ?? print.Height, 36, 14400);
        var wide = Get(own, "print-orientation") is { } way ? way == "landscape" : width > height;
        var all = Length(Get(own, "margin"));
        var (across, down) = (Whole(Get(own, "scale-to-X"), 0), Whole(Get(own, "scale-to-Y"), 0));
        var pages = Whole(Get(own, "scale-to-pages"), 0);
        var fit = across > 0 || down > 0 || pages > 0;
        var what = Get(own, "print") ?? string.Empty;
        return print with
        {
            // The file has the paper as it is used; the app keeps it upright and turns it.
            Width = wide == width > height ? Math.Min(width, height) : width,
            Height = wide == width > height ? Math.Max(width, height) : height,
            Landscape = wide,
            DirectionKnown = Get(own, "print-orientation") is not null || Get(own, "page-width") is not null,
            Left = Margin("left"),
            Right = Margin("right"),
            Top = Margin("top"),
            Bottom = Margin("bottom"),
            Scale = Real(Get(own, "scale-to")?.TrimEnd('%')) is { } scale ? (float)Math.Clamp(scale / 100, 0.1, 4) : 1,
            Fit = fit,
            FitWide = pages > 0 ? 1 : across,
            FitTall = pages > 0 ? pages : down,
            CenterAcross = Get(own, "table-centering") is "horizontal" or "both",
            CenterDown = Get(own, "table-centering") is "vertical" or "both",
            Gridlines = what.Split(' ').Contains("grid"),
            Headings = what.Split(' ').Contains("headers"),
            OverFirst = Get(own, "print-page-order") == "ltr",
            FirstPage = int.TryParse(Get(own, "first-page-number"), out var first) ? first : null,
        };

        float Margin(string side) => Math.Clamp(Length(Get(own, "margin-" + side)) ?? all ?? 56.7f, 0, 2000);
    }

    private static bool Shown(XElement? part) => part is not null && Get(part, "display") != "false" && part.HasElements;

    /// <summary>The text with the marks Excel uses: &amp;L, &amp;C and &amp;R for the sides, &amp;P for the page.</summary>
    private static string Code(XElement part, OdsStyles styles)
    {
        var code = new StringBuilder();
        var regions = part.Elements().Where(e => e.Name.LocalName.StartsWith("region-", StringComparison.Ordinal)).ToList();
        if (regions.Count == 0)
        {
            code.Append("&C");
            Lines(part, code, styles);
        }

        foreach (var region in regions)
        {
            code.Append(region.Name.LocalName switch { "region-left" => "&L", "region-right" => "&R", _ => "&C" });
            Lines(region, code, styles);
        }

        return code.ToString();
    }

    private static void Lines(XElement holder, StringBuilder code, OdsStyles styles)
    {
        var first = true;
        foreach (var line in holder.Elements().Where(e => e.Name.LocalName is "p" or "h"))
        {
            code.Append(first ? string.Empty : "\n");
            first = false;
            Words(line, code, styles, 0);
        }
    }

    private static void Words(XElement holder, StringBuilder code, OdsStyles styles, int depth)
    {
        foreach (var node in holder.Nodes())
        {
            if (node is XText text)
            {
                code.Append(text.Value.Replace("&", "&&", StringComparison.Ordinal));
            }
            else if (node is XElement e && depth < 20)
            {
                switch (e.Name.LocalName)
                {
                    case "page-number": code.Append("&P"); break;
                    case "page-count": code.Append("&N"); break;
                    case "sheet-name": code.Append("&A"); break;
                    case "date": code.Append("&D"); break;
                    case "time": code.Append("&T"); break;
                    case "file-name" or "title": code.Append("&F"); break;
                    case "s": code.Append(' ', Math.Clamp(Whole(Get(e, "c"), 1), 1, 100)); break;
                    case "tab": code.Append(' '); break;
                    case "line-break": code.Append('\n'); break;
                    case "span":
                        // Bold and italic are switched on and off again by the same mark.
                        var look = styles.Look("text", Get(e, "style-name"));
                        var marks = (look["text/font-weight"] == "bold" ? "&B" : string.Empty) + (look["text/font-style"] == "italic" ? "&I" : string.Empty);
                        var size = look.Points("text/font-size") is { } points ? (int)Math.Round(points) : 0;

                        // A number right after the size would be read as part of it.
                        code.Append(size > 0 ? "&" + size.ToString(CultureInfo.InvariantCulture) + (e.Value.Length > 0 && char.IsAsciiDigit(e.Value[0]) ? " " : string.Empty) : string.Empty).Append(marks);
                        Words(e, code, styles, depth + 1);
                        code.Append(marks);
                        break;
                    default: Words(e, code, styles, depth + 1); break;
                }
            }
        }
    }
}
