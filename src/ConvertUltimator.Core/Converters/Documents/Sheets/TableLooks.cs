using ConvertUltimator.Core.Converters.Documents.Layout.Charts;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Sheets;

/// <summary>Gives the cells of a table the look its style asks for. What a cell says itself goes first.</summary>
internal static class TableLooks
{
    private const int MostCells = 3_000_000;

    public static void Apply(Workbook book, WorkSheet sheet, StyledTable table, ThemeColors theme, XlsxStyles? styles)
    {
        var area = table.Area;
        if (table.Style is not { } name || Parts(name, theme, styles) is not { } parts || (long)(area.LastRow - area.Row + 1) * (area.LastColumn - area.Column + 1) > MostCells)
        {
            return;
        }

        var all = parts.GetValueOrDefault("wholeTable").Patch;
        var first = area.Row + (table.Header ? 1 : 0);
        var last = area.LastRow - (table.Totals ? 1 : 0);
        var made = new Dictionary<(int Style, int Key), int>();
        for (var r = area.Row; r <= area.LastRow; r++)
        {
            var row = sheet.Row(r);
            var body = r >= first && r <= last;
            for (var c = area.Column; c <= area.LastColumn; c++)
            {
                var at = row.Find(c);
                var cell = at >= 0 ? row.Cells[at] : new SheetCell(c, Workbook.StyleOf(sheet, row, c));

                // Cells that end up the same are worked out only once.
                var stripe = body && table.RowStripes ? Stripe(parts, "RowStripe", r - first) : null;
                var band = body && table.ColumnStripes ? Stripe(parts, "ColumnStripe", c - area.Column) : null;
                var key = (stripe is null ? 0 : stripe.EndsWith("first", StringComparison.Ordinal) ? 1 : 2) + (band is null ? 0 : band.EndsWith("first", StringComparison.Ordinal) ? 3 : 6)
                    + (r == area.Row ? 9 : 0) + (r == area.LastRow ? 18 : 0) + (c == area.Column ? 36 : 0) + (c == area.LastColumn ? 72 : 0) + (r == first ? 144 : 0) + (r == last ? 288 : 0) + (body ? 576 : 0);
                if (!made.TryGetValue((cell.Style, key), out var style))
                {
                    var patch = Edge(all, area, r, c);
                    patch = On(patch, band is null ? null : parts.GetValueOrDefault(Name(band)).Patch, area.Row, area.LastRow, c, c);
                    patch = On(patch, stripe is null ? null : parts.GetValueOrDefault(Name(stripe)).Patch, r, r, area.Column, area.LastColumn);
                    patch = On(patch, table.LastColumn && c == area.LastColumn ? parts.GetValueOrDefault("lastColumn").Patch : null, area.Row, area.LastRow, c, c);
                    patch = On(patch, table.FirstColumn && c == area.Column ? parts.GetValueOrDefault("firstColumn").Patch : null, area.Row, area.LastRow, c, c);
                    patch = On(patch, table.Totals && r == area.LastRow ? parts.GetValueOrDefault("totalRow").Patch : null, r, r, area.Column, area.LastColumn);
                    patch = On(patch, table.Header && r == area.Row ? parts.GetValueOrDefault("headerRow").Patch : null, r, r, area.Column, area.LastColumn);
                    made[(cell.Style, key)] = style = book.Style(Under(book.StyleAt(cell.Style), patch, book.Styles[0]));
                }

                row.Set(cell with { Style = style });

                StylePatch? On(StylePatch? patch, StylePatch? part, int top, int bottom, int left, int right) => part is null ? patch : Edge(part, new CellArea(top, left, bottom, right), r, c)!.Over(patch);
            }
        }
    }

    private static string Name(string stripe) => stripe.EndsWith("first", StringComparison.Ordinal) ? "first" + stripe[..^5] : "second" + stripe[..^6];

    private static string? Stripe(Dictionary<string, (StylePatch Patch, int Size)> parts, string kind, int at)
    {
        var one = parts.TryGetValue("first" + kind, out var a) ? Math.Max(1, a.Size) : 1;
        var two = parts.TryGetValue("second" + kind, out var b) ? Math.Max(1, b.Size) : 1;
        return at % (one + two) < one ? kind + "first" : kind + "second";
    }

    /// <summary>A patch for a block, for one cell of it: lines around the block are only at its edges.</summary>
    private static StylePatch? Edge(StylePatch? patch, CellArea block, int row, int column) => patch is null ? null : patch with
    {
        Top = row == block.Row ? patch.Top : patch.Within,
        Bottom = row == block.LastRow ? patch.Bottom : patch.Within,
        Left = column == block.Column ? patch.Left : patch.Beside,
        Right = column == block.LastColumn ? patch.Right : patch.Beside,
    };

    private static CellStyle Under(CellStyle own, StylePatch? patch, CellStyle usual)
    {
        if (patch is null)
        {
            return own;
        }

        var made = patch.Apply(own);
        return made with
        {
            Font = made.Font with { Color = own.Font.Color != usual.Font.Color ? own.Font.Color : made.Font.Color, Bold = own.Font.Bold || made.Font.Bold },
            Fill = own.Fill ?? made.Fill,
            Left = own.Left.Kind != LineKind.None ? own.Left : made.Left,
            Right = own.Right.Kind != LineKind.None ? own.Right : made.Right,
            Top = own.Top.Kind != LineKind.None ? own.Top : made.Top,
            Bottom = own.Bottom.Kind != LineKind.None ? own.Bottom : made.Bottom,
        };
    }

    private static Dictionary<string, (StylePatch Patch, int Size)>? Parts(string name, ThemeColors theme, XlsxStyles? styles)
    {
        if (styles is not null && styles.TableStyles.TryGetValue(name, out var own))
        {
            return own;
        }

        const string Start = "TableStyle";
        if (!name.StartsWith(Start, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var kind = name[Start.Length..].TrimEnd("0123456789".ToCharArray()).ToLowerInvariant();
        if (!int.TryParse(name.AsSpan(Start.Length + kind.Length), out var number) || number is < 1 or > 28)
        {
            return null;
        }

        // Each group of seven goes through the text colour and the six accents.
        var group = (number - 1) / 7;
        var place = (number - 1) % 7;
        var main = place == 0 ? theme["dk1"]!.Value : theme["accent" + (char)('0' + place)]!.Value;
        var dark = theme["dk1"]!.Value;
        var paper = theme["lt1"]!.Value;
        var light = Pale(0.8);
        var middle = Pale(0.6);
        var soft = Pale(0.4);
        var parts = new Dictionary<string, (StylePatch Patch, int Size)>();
        switch (kind, group)
        {
            case ("light", 0):
                Set("wholeTable", new StylePatch { Top = Thin(main), Bottom = Thin(main), Color = place == 0 ? dark : ThemeColors.Tint(main, -0.25) });
                Set("headerRow", new StylePatch { Bold = true, Bottom = Thin(main) });
                Set("totalRow", new StylePatch { Bold = true, Top = Thin(main) });
                Set("firstRowStripe", new StylePatch { Fill = Pale(place == 0 ? 0.85 : 0.8) });
                break;
            case ("light", 1):
                Set("wholeTable", new StylePatch { Top = Thin(main), Bottom = Thin(main), Left = Thin(main), Right = Thin(main) });
                Set("headerRow", new StylePatch { Bold = true, Color = paper, Fill = main });
                Set("totalRow", new StylePatch { Bold = true, Top = new CellLine(LineKind.Double, main) });
                Set("firstRowStripe", new StylePatch { Top = Thin(main), Bottom = Thin(main) });
                break;
            case ("light", _):
                Set("wholeTable", new StylePatch { Top = Thin(main), Bottom = Thin(main), Left = Thin(main), Right = Thin(main), Within = Thin(main), Beside = Thin(main) });
                Set("headerRow", new StylePatch { Bold = true, Bottom = new CellLine(LineKind.Medium, main) });
                Set("totalRow", new StylePatch { Bold = true, Top = new CellLine(LineKind.Double, main) });
                Set("firstRowStripe", new StylePatch { Fill = Pale(place == 0 ? 0.85 : 0.8) });
                break;
            case ("medium", 0):
                Set("wholeTable", new StylePatch { Top = Thin(soft), Bottom = Thin(soft), Left = Thin(soft), Right = Thin(soft), Within = Thin(soft) });
                Set("headerRow", new StylePatch { Bold = true, Color = paper, Fill = main });
                Set("totalRow", new StylePatch { Bold = true, Top = new CellLine(LineKind.Double, main) });
                Set("firstRowStripe", new StylePatch { Fill = Pale(place == 0 ? 0.85 : 0.8) });
                break;
            case ("medium", 1):
                Set("wholeTable", new StylePatch { Fill = light, Within = Thin(paper), Beside = Thin(paper) });
                Set("headerRow", new StylePatch { Bold = true, Color = paper, Fill = main, Bottom = new CellLine(LineKind.Thick, paper) });
                Set("totalRow", new StylePatch { Bold = true, Color = paper, Fill = main, Top = new CellLine(LineKind.Thick, paper) });
                Set("firstRowStripe", new StylePatch { Fill = middle });
                Set("firstColumnStripe", new StylePatch { Fill = middle });
                Set("firstColumn", new StylePatch { Bold = true, Color = paper, Fill = main });
                Set("lastColumn", new StylePatch { Bold = true, Color = paper, Fill = main });
                return parts;
            case ("medium", 2):
                Set("wholeTable", new StylePatch { Top = new CellLine(LineKind.Medium, dark), Bottom = new CellLine(LineKind.Medium, dark) });
                Set("headerRow", new StylePatch { Bold = true, Color = paper, Fill = main, Bottom = new CellLine(LineKind.Medium, dark) });
                Set("totalRow", new StylePatch { Bold = true, Top = new CellLine(LineKind.Double, dark) });
                Set("firstRowStripe", new StylePatch { Fill = ThemeColors.Tint(paper, -0.15) });
                Set("firstColumn", new StylePatch { Bold = true, Color = paper, Fill = main });
                Set("lastColumn", new StylePatch { Bold = true, Color = paper, Fill = main });
                break;
            case ("medium", _):
                Set("wholeTable", new StylePatch { Fill = light, Top = Thin(soft), Bottom = Thin(soft), Left = Thin(soft), Right = Thin(soft), Within = Thin(soft), Beside = Thin(soft) });
                Set("headerRow", new StylePatch { Bold = true });
                Set("totalRow", new StylePatch { Bold = true, Top = new CellLine(LineKind.Medium, main) });
                Set("firstRowStripe", new StylePatch { Fill = middle });
                break;
            case ("dark", 0):
                Set("wholeTable", new StylePatch { Color = paper, Fill = place == 0 ? ThemeColors.Tint(dark, 0.45) : main });
                Set("headerRow", new StylePatch { Bold = true, Fill = dark, Bottom = new CellLine(LineKind.Medium, paper) });
                Set("totalRow", new StylePatch { Bold = true, Fill = ThemeColors.Tint(main, place == 0 ? 0.15 : -0.5), Top = new CellLine(LineKind.Medium, paper) });
                Set("firstRowStripe", new StylePatch { Fill = place == 0 ? ThemeColors.Tint(dark, 0.25) : ThemeColors.Tint(main, -0.25) });
                break;
            default:
                // Dark 8 to 11 mix two accents.
                var second = place == 0 ? dark : theme["accent" + (char)('0' + Math.Min(6, (place * 2)))]!.Value;
                main = place == 0 ? dark : theme["accent" + (char)('0' + Math.Min(5, (place * 2) - 1))]!.Value;
                Set("wholeTable", new StylePatch { Fill = Pale(place == 0 ? 0.85 : 0.8) });
                Set("headerRow", new StylePatch { Bold = true, Color = paper, Fill = second });
                Set("totalRow", new StylePatch { Bold = true, Top = new CellLine(LineKind.Double, dark) });
                Set("firstRowStripe", new StylePatch { Fill = Pale(place == 0 ? 0.65 : 0.6) });
                break;
        }

        parts.TryAdd("firstColumn", (new StylePatch { Bold = true }, 1));
        parts.TryAdd("lastColumn", (new StylePatch { Bold = true }, 1));
        if (parts.TryGetValue("firstRowStripe", out var stripe) && stripe.Patch.Fill is { } fill)
        {
            parts["firstColumnStripe"] = (new StylePatch { Fill = fill }, 1);
        }

        return parts;

        void Set(string part, StylePatch patch) => parts[part] = (patch, 1);

        SKColor Pale(double tint) => main == SKColors.Black ? ThemeColors.Tint(paper, tint - 1) : ThemeColors.Tint(main, tint);

        static CellLine Thin(SKColor color) => new(LineKind.Thin, color);
    }
}
