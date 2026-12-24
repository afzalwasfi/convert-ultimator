using ConvertUltimator.Core.Converters.Documents.Layout;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Slides;

/// <summary>Sets the text of a shape or a cell and draws it.</summary>
internal static class SlideTextBox
{
    private const float LeastScale = 0.25f;

    public static bool IsEmpty(SlideText? text) => text is null || text.Paragraphs.All(p => p.Pieces.Count == 0);

    /// <summary>How high a box of this width must be, with its padding.</summary>
    public static float Height(SlideText text, float width)
    {
        var room = Math.Max(1, width - text.Padding.Left - text.Padding.Right);
        return HeightOf(Set(text, room)) + text.Padding.Top + text.Padding.Bottom;
    }

    /// <param name="area">Where the text goes, before its padding and before it is turned.</param>
    /// <param name="turn">In degrees, around <paramref name="middle"/>.</param>
    public static void Draw(DrawnPage page, SKRect area, SlideText text, float turn, SKPoint middle)
    {
        if (IsEmpty(text))
        {
            return;
        }

        var inner = new SKRect(area.Left + text.Padding.Left, area.Top + text.Padding.Top, area.Right - text.Padding.Right, area.Bottom - text.Padding.Bottom);
        if (inner.Width < 0)
        {
            inner = new SKRect(inner.MidX, inner.Top, inner.MidX, inner.Bottom);
        }

        if (inner.Height < 0)
        {
            inner = new SKRect(inner.Left, inner.MidY, inner.Right, inner.MidY);
        }

        if (turn != 0)
        {
            page.Save(SKMatrix.CreateRotationDegrees(turn, middle.X, middle.Y));
        }

        if (text.Turn != 0)
        {
            var sideways = Math.Abs(text.Turn % 180) == 90;
            page.Save(SKMatrix.CreateRotationDegrees(text.Turn, inner.MidX, inner.MidY));
            if (sideways)
            {
                inner = SKRect.Create(inner.MidX - (inner.Height / 2), inner.MidY - (inner.Width / 2), inner.Height, inner.Width);
            }
        }

        Draw(page, inner, text);
        if (text.Turn != 0)
        {
            page.Restore();
        }

        if (turn != 0)
        {
            page.Restore();
        }
    }

    private static void Draw(DrawnPage page, SKRect inner, SlideText text)
    {
        var columns = Math.Clamp(text.Columns, 1, 16);
        var width = Math.Max(1, (inner.Width - (text.ColumnGap * (columns - 1))) / columns);
        var set = Set(text, width);
        if (text.Fit == TextFit.Shrink && inner.Height > 5)
        {
            // The program that made the file may have had other fonts, or left the shrinking to whoever opens it.
            for (var scale = 0.95f; scale >= LeastScale && HeightOf(set) > inner.Height * columns * 1.03f; scale -= 0.05f)
            {
                set = Set(Smaller(text, scale), width);
            }
        }

        if (columns > 1)
        {
            float x = inner.Left, y = inner.Top;
            foreach (var line in set)
            {
                if (y + line.Before + line.Line.Height > inner.Bottom + 1 && y > inner.Top && columns-- > 1)
                {
                    x += width + text.ColumnGap;
                    y = inner.Top;
                }

                y += y > inner.Top ? line.Before : 0;
                line.Line.Draw(page, x, y);
                y += line.Line.Height;
            }

            return;
        }

        var spare = inner.Height - HeightOf(set);
        var top = inner.Top + (text.At switch { Side.Center => spare / 2, Side.Right => spare, _ => 0 });
        var left = inner.Left;
        if (text.Middle && set.Count > 0)
        {
            var from = set.Min(l => l.Line.Left);
            var to = set.Max(l => l.Line.Left + l.Line.Width);
            left += ((inner.Width - (to - from)) / 2) - from;
        }

        foreach (var line in set)
        {
            top += line.Before;
            line.Line.Draw(page, left, top);
            top += line.Line.Height;
        }
    }

    private static float HeightOf(List<Placed> lines) => lines.Sum(l => l.Before + l.Line.Height);

    private static List<Placed> Set(SlideText text, float width)
    {
        var lines = new List<Placed>();
        var gap = 0f;
        foreach (var paragraph in text.Paragraphs)
        {
            // No room above the first paragraph, as in PowerPoint.
            var before = lines.Count == 0 ? 0 : gap + paragraph.Before;
            foreach (var line in new SetText(Pieces(paragraph, text.Stacked), paragraph.Setting with { Wrap = text.Wrap && paragraph.Setting.Wrap }, paragraph.End).Lines(width))
            {
                lines.Add(new Placed(before, line));
                before = 0;
            }

            gap = paragraph.After;
        }

        return lines;
    }

    private static IReadOnlyList<Piece> Pieces(SlideParagraph paragraph, bool stacked)
    {
        if (stacked)
        {
            return [.. paragraph.Pieces.SelectMany(p => p is TextPiece t ? t.Text.EnumerateRunes().SelectMany(r => new Piece[] { t with { Text = r.ToString() }, new LinePiece(t.Look) }) : [p]).SkipLast(1)];
        }

        if (paragraph.List is not { Text.Length: > 0 } mark || paragraph.Pieces.Count == 0)
        {
            return paragraph.Pieces;
        }

        var bullet = new TextPiece(mark.Text, mark.Look);
        var (_, wide) = new SetText([bullet], Setting.Default).Widths();
        return -paragraph.Setting.First > wide ? [bullet, new TabPiece(mark.Look), .. paragraph.Pieces] : [bullet, .. paragraph.Pieces];
    }

    private static SlideText Smaller(SlideText text, float scale)
    {
        Look L(Look look) => look with { Size = look.Size * scale };
        return text with
        {
            Paragraphs = [.. text.Paragraphs.Select(p => p with
            {
                Pieces = [.. p.Pieces.Select(piece => piece switch
                {
                    TextPiece t => t with { Look = L(t.Look) },
                    TabPiece t => new TabPiece(L(t.Look)),
                    LinePiece t => new LinePiece(L(t.Look)),
                    _ => piece,
                })],
                End = L(p.End),
                List = p.List is { } mark ? mark with { Look = L(mark.Look) } : null,
                Before = p.Before * scale,
                After = p.After * scale,
                Setting = p.Setting.Rule == LineRule.Multiple ? p.Setting with { Line = p.Setting.Line * Math.Max(0.8f, scale) } : p.Setting with { Line = p.Setting.Line * scale },
            })],
        };
    }

    private readonly record struct Placed(float Before, SetLine Line);
}
