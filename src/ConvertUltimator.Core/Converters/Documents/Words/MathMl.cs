using System.Xml.Linq;
using ConvertUltimator.Core.Converters.Documents.Layout;

namespace ConvertUltimator.Core.Converters.Documents.Words;

/// <summary>Writes an equation from an OpenDocument file in one line that can be read, like <see cref="WordMath"/>.</summary>
internal static class MathMl
{
    private const int MostDepth = 60;

    public static List<Piece> Read(XElement math, Look look)
    {
        var pieces = new List<Piece>();
        Add(math, look, 0);
        return pieces;

        void Say(string text, Look how) => pieces.Add(new TextPiece(text, how));

        void Group(XElement? e, Look how, int depth)
        {
            // One letter or number needs no brackets.
            var plain = e is not null && string.Concat(e.Value.Where(c => !char.IsWhiteSpace(c))).Length <= 1;
            if (!plain)
            {
                Say("(", how);
            }

            Add(e, how, depth + 1);
            if (!plain)
            {
                Say(")", how);
            }
        }

        void Add(XElement? e, Look how, int depth)
        {
            if (e is null || depth > MostDepth)
            {
                return;
            }

            var inner = e.Elements().ToList();
            XElement? At(int i) => inner.ElementAtOrDefault(i);
            switch (e.Name.LocalName)
            {
                case "annotation" or "annotation-xml":
                    break;
                case "mi" or "mn" or "mtext" or "ms":
                    Say(e.Value.Trim(), how with { Italic = e.Name.LocalName == "mi" && e.Value.Trim().Length == 1 && e.Attr("mathvariant") != "normal" });
                    break;
                case "mo":
                    var sign = e.Value.Trim();
                    Say(sign is "+" or "−" or "-" or "=" or "<" or ">" or "≤" or "≥" or "≠" or "≈" or "±" or "∓" or "→" or "⇒" or "⇔" or "∈" or "×" or "÷" ? $" {(sign == "-" ? "−" : sign)} " : sign, how);
                    break;
                case "mspace":
                    Say(" ", how);
                    break;
                case "mfrac":
                    Group(At(0), how, depth);
                    Say("/", how);
                    Group(At(1), how, depth);
                    break;
                case "msqrt":
                    Say("√(", how);
                    inner.ForEach(i => Add(i, how, depth + 1));
                    Say(")", how);
                    break;
                case "mroot":
                    Add(At(1), how with { Script = Script.Super }, depth + 1);
                    Say("√(", how);
                    Add(At(0), how, depth + 1);
                    Say(")", how);
                    break;
                case "msup" or "mover":
                    Add(At(0), how, depth + 1);
                    Add(At(1), how with { Script = Script.Super }, depth + 1);
                    break;
                case "msub" or "munder":
                    Add(At(0), how, depth + 1);
                    Add(At(1), how with { Script = Script.Sub }, depth + 1);
                    break;
                case "msubsup" or "munderover":
                    Add(At(0), how, depth + 1);
                    Add(At(1), how with { Script = Script.Sub }, depth + 1);
                    Add(At(2), how with { Script = Script.Super }, depth + 1);
                    break;
                case "mfenced":
                    Say(e.Attr("open") ?? "(", how);
                    for (var i = 0; i < inner.Count; i++)
                    {
                        Say(i > 0 ? ", " : string.Empty, how);
                        Add(inner[i], how, depth + 1);
                    }

                    Say(e.Attr("close") ?? ")", how);
                    break;
                case "mtable":
                    Say("[", how);
                    for (var i = 0; i < inner.Count; i++)
                    {
                        Say(i > 0 ? "; " : string.Empty, how);
                        Add(inner[i], how, depth + 1);
                    }

                    Say("]", how);
                    break;
                case "mtr":
                    for (var i = 0; i < inner.Count; i++)
                    {
                        Say(i > 0 ? ", " : string.Empty, how);
                        Add(inner[i], how, depth + 1);
                    }

                    break;
                default:
                    inner.ForEach(i => Add(i, how, depth + 1));
                    break;
            }
        }
    }
}
