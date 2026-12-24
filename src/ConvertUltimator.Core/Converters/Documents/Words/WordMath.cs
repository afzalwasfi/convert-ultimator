using System.Xml.Linq;
using ConvertUltimator.Core.Converters.Documents.Layout;

namespace ConvertUltimator.Core.Converters.Documents.Words;

/// <summary>Writes an equation in one line that can be read: "x = (−b ± √(b² − 4ac)) / (2a)".</summary>
internal static class WordMath
{
    private const int MostDepth = 30;

    public static List<Piece> Read(XElement math, Look look)
    {
        var pieces = new List<Piece>();
        Add(math, look with { Script = Script.None }, 0);
        return pieces;

        void Say(string text, Look how)
        {
            if (text.Length > 0)
            {
                pieces.Add(new TextPiece(text, how));
            }
        }

        void Add(XElement? parent, Look how, int depth)
        {
            if (parent is null || depth > MostDepth)
            {
                return;
            }

            foreach (var e in parent.Flat())
            {
                var about = e.Child(e.Name.LocalName + "Pr");
                switch (e.Name.LocalName)
                {
                    case "r":
                        var plain = e.Child("rPr").Val("sty") is "p" or "b" || e.Child("rPr").Child("nor") is not null;
                        foreach (var part in e.Elements())
                        {
                            if (part.Name.LocalName == "t")
                            {
                                Letters(part.Value, how, plain);
                            }
                            else if (part.Name.LocalName == "br")
                            {
                                pieces.Add(new LinePiece(how));
                            }
                        }

                        break;
                    case "f":
                        Group(e.Child("num"), how, depth);
                        Say(about.Val("type") == "noBar" ? " ¦ " : "/", how);
                        Group(e.Child("den"), how, depth);
                        break;
                    case "sSup":
                        Add(e.Child("e"), how, depth + 1);
                        Add(e.Child("sup"), how with { Script = Script.Super }, depth + 1);
                        break;
                    case "sSub":
                        Add(e.Child("e"), how, depth + 1);
                        Add(e.Child("sub"), how with { Script = Script.Sub }, depth + 1);
                        break;
                    case "sSubSup":
                        Add(e.Child("e"), how, depth + 1);
                        Add(e.Child("sub"), how with { Script = Script.Sub }, depth + 1);
                        Add(e.Child("sup"), how with { Script = Script.Super }, depth + 1);
                        break;
                    case "sPre":
                        Add(e.Child("sub"), how with { Script = Script.Sub }, depth + 1);
                        Add(e.Child("sup"), how with { Script = Script.Super }, depth + 1);
                        Add(e.Child("e"), how, depth + 1);
                        break;
                    case "rad":
                        if (about.Switch("degHide") != true)
                        {
                            Add(e.Child("deg"), how with { Script = Script.Super }, depth + 1);
                        }

                        Say("√", how);
                        Group(e.Child("e"), how, depth);
                        break;
                    case "nary":
                        Say(about.Val("chr") ?? "∫", how);
                        Add(e.Child("sub"), how with { Script = Script.Sub }, depth + 1);
                        Add(e.Child("sup"), how with { Script = Script.Super }, depth + 1);
                        Say("\u2009", how);
                        Add(e.Child("e"), how, depth + 1);
                        break;
                    case "d":
                        Say(about.Val("begChr") ?? "(", how);
                        var first = true;
                        foreach (var item in e.Children("e"))
                        {
                            Say(first ? string.Empty : about.Val("sepChr") ?? "|", how);
                            Add(item, how, depth + 1);
                            first = false;
                        }

                        Say(about.Val("endChr") ?? ")", how);
                        break;
                    case "func":
                        Add(e.Child("fName"), how, depth + 1);
                        Say("\u2009", how);
                        Add(e.Child("e"), how, depth + 1);
                        break;
                    case "limLow" or "limUpp":
                        Add(e.Child("e"), how, depth + 1);
                        Add(e.Child("lim"), how with { Script = e.Name.LocalName == "limLow" ? Script.Sub : Script.Super }, depth + 1);
                        break;
                    case "acc":
                        Add(e.Child("e"), how, depth + 1);
                        Say(about.Val("chr") ?? "\u0302", how);
                        break;
                    case "m":
                        Say("[", how);
                        Rows(e.Children("mr"), "; ", row => Rows(row.Children("e"), ", ", cell => Add(cell, how, depth + 1)));
                        Say("]", how);
                        break;
                    case "eqArr":
                        Rows(e.Children("e"), null, line => Add(line, how, depth + 1));
                        break;
                    case "ctrlPr" or "argPr" or "oMathParaPr":
                        break;
                    default:
                        if (!e.Name.LocalName.EndsWith("Pr", StringComparison.Ordinal))
                        {
                            Add(e, how, depth + 1);
                        }

                        break;
                }
            }

            void Rows(IEnumerable<XElement> rows, string? between, Action<XElement> each)
            {
                var first = true;
                foreach (var row in rows)
                {
                    if (!first && between is null)
                    {
                        pieces.Add(new LinePiece(how));
                    }
                    else if (!first)
                    {
                        Say(between!, how);
                    }

                    first = false;
                    each(row);
                }
            }
        }

        void Group(XElement? part, Look how, int depth)
        {
            var single = part is null || part.Descendants().Where(e => e.Name.LocalName == "t").Sum(t => t.Value.Trim().Length) <= 1
                || (part.Flat().Where(e => !e.Name.LocalName.EndsWith("Pr", StringComparison.Ordinal)).ToList() is [{ Name.LocalName: "r" } only] && only.Value.All(char.IsLetterOrDigit));
            Say(single ? string.Empty : "(", how);
            Add(part, how, depth + 1);
            Say(single ? string.Empty : ")", how);
        }

        // Single letters are italic in equations, digits and signs are not.
        void Letters(string text, Look how, bool plain)
        {
            var from = 0;
            for (var i = 1; i <= text.Length; i++)
            {
                if (i == text.Length || char.IsLetter(text[i]) != char.IsLetter(text[from]))
                {
                    Say(text[from..i], !plain && char.IsLetter(text[from]) ? how with { Italic = true } : how);
                    from = i;
                }
            }
        }
    }
}
