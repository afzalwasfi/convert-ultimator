using System.Globalization;
using System.Text;
using System.Xml;

namespace ConvertUltimator.Core.Converters.Documents.Layout;

/// <summary>Writes format codes the way OpenDocument files have them: as elements, with one style for each part.</summary>
internal sealed partial class NumberCode
{
    private const string N = "urn:oasis:names:tc:opendocument:xmlns:datastyle:1.0";
    private const string S = "urn:oasis:names:tc:opendocument:xmlns:style:1.0";
    private const string F = "urn:oasis:names:tc:opendocument:xmlns:xsl-fo-compatible:1.0";

    /// <param name="name">What cells call it. The other parts get this name with P0, P1 and P2 behind it.</param>
    public void Write(XmlWriter xml, string name)
    {
        var count = _sections.Count;
        var conditions = new List<string>();
        for (var i = 0; i < count - 1; i++)
        {
            conditions.Add(_sections[i].When ?? (i == 0 ? count == 2 && !_sections[1].Any(Part.Text) ? ">=0" : ">0" : i == 1 ? "<0" : "=0"));
            Write(xml, _sections[i], $"{name}P{i}", []);
        }

        // One code with only words after it is used for all numbers.
        if (count == 2 && conditions[0] == ">0")
        {
            conditions[0] = "<>0";
        }

        Write(xml, _sections[^1], name, conditions);
    }

    private void Write(XmlWriter xml, Section section, string name, List<string> conditions)
    {
        var parts = section.Parts;
        var isTime = section.IsDate && !section.Any(Part.Year, Part.Month, Part.Day);
        var kind = section.Any(Part.Text) || (conditions.Count == 3 && !section.IsDate && !parts.Exists(p => p.Part is Part.Zero or Part.Hash or Part.General)) ? "text-style" : section.IsDate ? isTime ? "time-style" : "date-style" : section.Percents > 0 ? "percentage-style" : "number-style";
        xml.WriteStartElement("number", kind, N);
        xml.WriteAttributeString("style", "name", S, name);
        if (section.Culture is { IsNeutralCulture: false, Name.Length: > 0 } culture && culture.Name.Split('-') is { Length: >= 2 } names)
        {
            xml.WriteAttributeString("number", "language", N, names[0]);
            xml.WriteAttributeString("number", "country", N, names[^1]);
        }


        if (section.Any(Part.AllHours, Part.AllMinutes, Part.AllSeconds))
        {
            xml.WriteAttributeString("number", "truncate-on-overflow", N, "false");
        }

        if (section.Color is { } color)
        {
            xml.WriteStartElement("style", "text-properties", S);
            xml.WriteAttributeString("fo", "color", F, $"#{color.Red:x2}{color.Green:x2}{color.Blue:x2}");
            xml.WriteEndElement();
        }

        var words = new StringBuilder();
        for (var i = 0; i < parts.Count; i++)
        {
            var (part, text) = parts[i];
            switch (part)
            {
                case Part.Words: words.Append(text); break;
                case Part.Percent: words.Append('%'); break;
                case Part.Slash: words.Append('/'); break;
                case Part.Dot when section.IsDate: words.Append('.'); break;
                case Part.Fill: Element("fill-character", text); break;
                case Part.Text: Element("text-content", null); break;
                case Part.General: Element("number", null, ("min-integer-digits", "1")); break;
                case Part.Year: Element("year", null, Long(text.Length > 2)); break;
                case Part.Day when text.Length > 2: Element("day-of-week", null, Long(text.Length > 3)); break;
                case Part.Day: Element("day", null, Long(text.Length == 2)); break;
                case Part.Month: Element("month", null, Long(text.Length is 2 or 4), text.Length > 2 ? ("textual", "true") : default); break;
                case Part.Hour or Part.AllHours: Element("hours", null, Long(text.Length > 1)); break;
                case Part.Minute or Part.AllMinutes: Element("minutes", null, Long(text.Length > 1)); break;
                case Part.Second or Part.AllSeconds:
                    var places = i + 1 < parts.Count && parts[i + 1].Part == Part.Fraction ? parts[i + 1].Words.Length : 0;
                    Element("seconds", null, Long(text.Length > 1), places > 0 ? ("decimal-places", Text(places)) : default);
                    break;
                case Part.HalfDay: Element("am-pm", null); break;
                case Part.Zero or Part.Hash or Part.Question or Part.Dot when !section.IsDate:
                    Flush();
                    i = Number(xml, section, i);
                    break;
            }
        }

        Flush();
        for (var i = 0; i < conditions.Count; i++)
        {
            xml.WriteStartElement("style", "map", S);
            xml.WriteAttributeString("style", "condition", S, "value()" + conditions[i].Replace("<>", "!=", StringComparison.Ordinal));
            xml.WriteAttributeString("style", "apply-style-name", S, $"{name}P{i}");
            xml.WriteEndElement();
        }

        xml.WriteEndElement();

        void Flush()
        {
            if (words.Length > 0)
            {
                xml.WriteElementString("number", "text", N, TextFiles.DocumentText.Clean(words.ToString()));
                words.Clear();
            }
        }

        void Element(string element, string? text, params ReadOnlySpan<(string Name, string Value)> settings)
        {
            Flush();
            xml.WriteStartElement("number", element, N);
            foreach (var (setting, value) in settings)
            {
                if (value is not null)
                {
                    xml.WriteAttributeString("number", setting, N, value);
                }
            }

            xml.WriteString(text ?? string.Empty);
            xml.WriteEndElement();
        }

        static (string Name, string Value) Long(bool on) => on ? ("style", "long") : default;
    }

    private static string Text(int number) => number.ToString(CultureInfo.InvariantCulture);

    /// <returns>The place of the last part that belongs to the number.</returns>
    private static int Number(XmlWriter xml, Section section, int from)
    {
        var parts = section.Parts;
        var last = parts.FindLastIndex(p => p.Part is Part.Zero or Part.Hash or Part.Question or Part.Dot);
        var slash = parts.FindIndex(from, p => p.Part == Part.Slash);
        if (slash > 0)
        {
            var above = slash;
            while (above > from && IsDigit(parts[above - 1].Part))
            {
                above--;
            }

            var under = string.Concat(parts.Skip(slash + 1).TakeWhile(p => p.Part == Part.Words ? p.Words.All(char.IsAsciiDigit) : IsDigit(p.Part)).Select(p => p.Part == Part.Words ? p.Words : "0"));
            xml.WriteStartElement("number", "fraction", N);
            if (parts.Take(above).Any(p => IsDigit(p.Part)))
            {
                xml.WriteAttributeString("number", "min-integer-digits", N, parts.Take(above).Any(p => p.Part == Part.Zero) ? "1" : "0");
            }

            xml.WriteAttributeString("number", "min-numerator-digits", N, Text(Math.Max(1, slash - above)));
            if (under.Any(c => c != '0'))
            {
                xml.WriteAttributeString("number", "denominator-value", N, under);
            }
            else
            {
                xml.WriteAttributeString("number", "min-denominator-digits", N, Text(Math.Max(1, under.Length)));
            }

            xml.WriteEndElement();
            return Math.Min(parts.Count - 1, slash + Math.Max(1, parts.Skip(slash + 1).TakeWhile(p => p.Part == Part.Words ? p.Words.All(char.IsAsciiDigit) : IsDigit(p.Part)).Count()));
        }

        var power = parts.FindIndex(from, p => p.Part == Part.Exponent);
        var end = power < 0 ? last : power - 1;
        var dot = parts.FindIndex(from, p => p.Part == Part.Dot);
        dot = dot < 0 || dot > end ? end + 1 : dot;
        xml.WriteStartElement("number", power < 0 ? "number" : "scientific-number", N);
        var (places, least) = (0, 0);
        for (var i = dot + 1; i <= end; i++)
        {
            places += IsDigit(parts[i].Part) ? 1 : 0;
            least = parts[i].Part is Part.Zero or Part.Question ? places : least;
        }

        xml.WriteAttributeString("number", "decimal-places", N, Text(places));
        xml.WriteAttributeString("number", "min-decimal-places", N, Text(least));
        xml.WriteAttributeString("number", "min-integer-digits", N, Text(Math.Max(0, dot - from == 0 ? 0 : parts.Take(dot).Skip(from).Count(p => p.Part == Part.Zero))));
        if (section.IsGrouped)
        {
            xml.WriteAttributeString("number", "grouping", N, "true");
        }

        if (section.Thousands > 0)
        {
            xml.WriteAttributeString("number", "display-factor", N, "1" + new string('0', section.Thousands * 3));
        }

        if (power >= 0)
        {
            xml.WriteAttributeString("number", "min-exponent-digits", N, Text(Math.Max(1, parts.Skip(power + 1).TakeWhile(p => IsDigit(p.Part)).Count())));
        }
        else
        {
            // Words between the digits, counted from the right.
            for (var i = from; i < dot; i++)
            {
                if (!IsDigit(parts[i].Part) && parts[i].Words.Length > 0)
                {
                    xml.WriteStartElement("number", "embedded-text", N);
                    xml.WriteAttributeString("number", "position", N, Text(parts.Take(dot).Skip(i).Count(p => IsDigit(p.Part))));
                    xml.WriteString(TextFiles.DocumentText.Clean(parts[i].Words));
                    xml.WriteEndElement();
                }
            }
        }

        xml.WriteEndElement();
        return power < 0 ? end : power + parts.Skip(power + 1).TakeWhile(p => IsDigit(p.Part)).Count();

        static bool IsDigit(Part part) => part is Part.Zero or Part.Hash or Part.Question;
    }
}
