using ConvertUltimator.Core.Converters.Documents.Layout;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Old;

/// <summary>Turns what old Word files and RTF say about a paragraph into the shared model.</summary>
internal static class OldParagraphs
{
    public static FlowParagraph Make(IReadOnlyList<Piece> pieces, ParagraphState state, Look end, float defaultTab)
    {
        var rtl = state.RightToLeft;
        var hasBorder = state.Top is { Width: > 0 } || state.Left is { Width: > 0 } || state.Bottom is { Width: > 0 } || state.Right is { Width: > 0 };
        var (rule, line) = state.Multiple ? (LineRule.Multiple, state.Line <= 0 ? 1 : Math.Clamp(state.Line / 240f, 0.06f, 132))
            : state.Line < 0 ? (LineRule.Exact, Math.Min(-state.Line / 20f, 1584))
            : state.Line > 0 ? (LineRule.AtLeast, Math.Min(state.Line / 20f, 1584))
            : (LineRule.Multiple, 1f);
        return new FlowParagraph(pieces)
        {
            Setting = new Setting
            {
                Side = state.Side,
                RightToLeft = rtl,
                Left = Points(rtl ? state.End : state.Start),
                Right = Points(rtl ? state.Start : state.End),
                First = Points(state.First),
                Rule = rule,
                Line = line,
                Tabs = [.. state.Tabs.Values],
                DefaultTab = defaultTab,
            },
            End = end,
            Before = Math.Clamp(state.Before, 0, 31680) / 20f,
            After = Math.Clamp(state.After, 0, 31680) / 20f,
            Snug = state.Snug,
            KeepWithNext = state.KeepWithNext,
            KeepTogether = state.KeepTogether,
            NoLonelyLines = state.NoLonelyLines,
            NewPage = state.NewPage,
            Border = hasBorder ? new Edges(state.Top ?? Edge.None, state.Right ?? Edge.None, state.Bottom ?? Edge.None, state.Left ?? Edge.None) : null,
            Shade = state.Shade,
        };
    }

    private static float Points(int twips) => Math.Clamp(twips, -31680, 31680) / 20f;

    /// <summary>The number or bullet in front of a paragraph.</summary>
    /// <param name="end">The look of the paragraph mark, which the number takes unless its level says otherwise.</param>
    public static ListMark? Mark(ListCounter counter, int list, IReadOnlyList<ListLevel> levels, int level, LetterState end, SKColor? behind)
    {
        level = Math.Clamp(level, 0, levels.Count - 1);
        var (text, number) = counter.Next(list, levels, level);
        var own = levels[level];
        var state = end.Copy();
        (state.Underline, state.Hidden, state.Deleted, state.Special, state.Symbol) = (false, false, false, false, null);
        own.Letters(state);
        if (text.Length == 0 || state.Hidden)
        {
            return null;
        }

        var maker = new TextMaker { Behind = behind };
        var look = maker.Look(state);
        if (SymbolLetters.IsSigns(state.Font))
        {
            maker.Text(text, state);
            if (maker.Take() is [TextPiece sign, ..])
            {
                (text, look) = (sign.Text, sign.Look);
                if (text is "•" or "·")
                {
                    // The bullet of the sign fonts is a large one; so is Calibri's.
                    (text, look) = ("•", look with { Font = "Calibri" });
                }
                else if (look.Font == "Times New Roman" && !SymbolLetters.IsSigns(end.Font))
                {
                    look = look with { Font = maker.Look(end).Font };
                }
            }
        }

        return new ListMark(text, look, list + 1, level, own.Format is not (23 or 255), number, ListCounter.Kind(own.Format), own.Follow, own.Side);
    }

    public static NumberKind? PageKind(FieldCode code) => code.Switches.GetValueOrDefault('*') switch
    {
        null => null,
        "Arabic" or "arabic" => NumberKind.Decimal,
        "ROMAN" or "Roman" => NumberKind.UpperRoman,
        "roman" => NumberKind.LowerRoman,
        "ALPHABETIC" or "Alphabetic" => NumberKind.UpperLetter,
        "alphabetic" => NumberKind.LowerLetter,
        _ => null,
    };
}
