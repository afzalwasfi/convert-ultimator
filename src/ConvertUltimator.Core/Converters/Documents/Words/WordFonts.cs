using System.Xml.Linq;
using ConvertUltimator.Core.Converters.Documents.Layout;

namespace ConvertUltimator.Core.Converters.Documents.Words;

/// <summary>What a document knows about its fonts, for choosing another one when a font isn't on this computer.</summary>
internal sealed class WordFonts(XElement? table)
{
    private readonly Dictionary<string, XElement> _known = table.Children("font").Where(f => f.Attr("name") is not null).GroupBy(f => f.Attr("name")!, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, string> _found = new(StringComparer.OrdinalIgnoreCase);

    public string Find(string font)
    {
        if (!_found.TryGetValue(font, out var found))
        {
            _found[font] = found = Search(font);
        }

        return found;
    }

    private string Search(string font)
    {
        if (FontBook.Has(font) || FontBook.HasStandIn(font) || !_known.TryGetValue(font, out var about))
        {
            return font;
        }

        foreach (var other in (about.Val("altName") ?? string.Empty).Split([',', ';'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (FontBook.Has(other) || FontBook.HasStandIn(other))
            {
                return other;
            }
        }

        // Ten digits that describe a font: 02 for text, then the kind of serif, where 11 and up mean none.
        var panose = about.Val("panose1");
        if (panose?.Length == 20 && panose.StartsWith("02", StringComparison.Ordinal) && int.TryParse(panose.AsSpan(2, 2), System.Globalization.NumberStyles.HexNumber, null, out var serif) && serif > 1)
        {
            return about.Val("pitch") == "fixed" || panose[7] == '9' ? "Courier New" : serif < 11 ? "Times New Roman" : font;
        }

        return about.Val("family") switch
        {
            "roman" => "Times New Roman",
            "modern" when about.Val("pitch") == "fixed" => "Courier New",
            _ => font,
        };
    }
}
