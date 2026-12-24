using System.Text;

namespace ConvertUltimator.Core.Converters.Documents.Old;

/// <summary>The hidden orders behind page numbers, links and dates, such as HYPERLINK "https://example.com" \l "Part".</summary>
internal sealed record FieldCode(string Name, IReadOnlyList<string> Words, IReadOnlyDictionary<char, string> Switches)
{
    public static FieldCode Parse(string text)
    {
        var words = new List<string>();
        var switches = new Dictionary<char, string>();
        char? open = null;
        for (var i = 0; i < text.Length && words.Count < 1000;)
        {
            if (char.IsWhiteSpace(text[i]) || text[i] < ' ')
            {
                i++;
            }
            else if (text[i] == '\\' && i + 1 < text.Length && !char.IsWhiteSpace(text[i + 1]) && text[i + 1] != '\\')
            {
                open = char.ToLowerInvariant(text[i + 1]);
                switches.TryAdd(open.Value, "");
                i += 2;
            }
            else
            {
                var word = Word(text, ref i);
                if (open is { } name)
                {
                    switches[name] = word;
                    open = null;

                    // These stand alone, so what follows is a word of its own.
                    if (words.Count == 1 && words[0].Equals("HYPERLINK", StringComparison.OrdinalIgnoreCase) && name is not ('l' or 'o' or 't' or 's'))
                    {
                        words.Add(word);
                    }
                }
                else
                {
                    words.Add(word);
                }
            }
        }

        var first = words.Count > 0 ? words[0].ToUpperInvariant() : "";
        return new FieldCode(first, [.. words.Skip(1)], switches);
    }

    /// <summary>The English name for the numbers that Word files give their fields, because the name itself is in the language of the user.</summary>
    public static string? NameOf(int kind) => kind switch
    {
        0x03 => "REF",
        0x05 or 0x48 => "NOTEREF",
        0x1A => "NUMPAGES",
        0x21 => "PAGE",
        0x25 => "PAGEREF",
        0x32 => "GOTOBUTTON",
        0x33 => "MACROBUTTON",
        0x39 => "SYMBOL",
        0x47 => "FORMCHECKBOX",
        0x58 => "HYPERLINK",
        _ => null,
    };

    /// <summary>Where a link leads: an address, or # and the name of a place in the document.</summary>
    public string? Link()
    {
        if (Name is "PAGEREF" or "REF" or "NOTEREF")
        {
            return Switches.ContainsKey('h') && Words.Count > 0 ? "#" + Words[0] : null;
        }

        if (Name is not "HYPERLINK")
        {
            return null;
        }

        var address = Words.Count > 0 ? Words[0].Trim() : "";
        var place = Switches.GetValueOrDefault('l', "");
        return address.Length > 0 ? (place.Length > 0 && !address.Contains('#') ? address + "#" + place : address) : place.Length > 0 ? "#" + place : null;
    }

    private static string Word(string text, ref int at)
    {
        var word = new StringBuilder();
        if (text[at] is '"' or '\u201C' or '\u201D')
        {
            for (at++; at < text.Length && text[at] is not ('"' or '\u201C' or '\u201D'); at++)
            {
                if (text[at] == '\\' && at + 1 < text.Length && text[at + 1] is '\\' or '"')
                {
                    at++;
                }

                word.Append(text[at]);
            }

            at++;
        }
        else
        {
            for (; at < text.Length && !char.IsWhiteSpace(text[at]) && text[at] != '"'; at++)
            {
                word.Append(text[at]);
            }
        }

        return word.ToString();
    }
}
