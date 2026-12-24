using ConvertUltimator.Core.Converters.Documents.Layout;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Old;

/// <summary>What the changes to a table row and to a section mean.</summary>
internal static class DocRows
{
    private const int MostCells = 64;

    public static void Apply(RowState row, ReadOnlySpan<byte> bytes, DocStyles styles) => Apply(row, bytes, styles, 0);

    private static void Apply(RowState row, ReadOnlySpan<byte> bytes, DocStyles styles, int depth)
    {
        var changes = new DocChanges(bytes);
        var far = 0;
        while (changes.Next())
        {
            var value = changes.Value;
            switch (changes.Code)
            {
                case 0x563A when depth == 0:
                    foreach (var part in styles.TableStyle(value.U16(0)))
                    {
                        Apply(row, part, styles, 9);
                    }

                    break;
                case 0x6645 or 0x6646 or 0x646B when depth < 1 && far++ < 4 && value.U32(0) != 0:
                    Apply(row, styles.Far(value.I32(0)), styles, depth + 1);
                    break;
                case 0x5400 or 0x548A:
                    row.Side = changes.Number switch
                    {
                        1 => Side.Center,
                        2 => changes.Code == 0x548A && row.RightToLeft ? Side.Left : Side.Right,
                        _ => Side.Left,
                    };
                    break;
                case 0x9601:
                    Move(row, changes.Number - row.Gap - row.Left);
                    break;
                case 0x9602:
                    row.Gap = Math.Clamp(changes.Number, 0, 2000);
                    break;
                case 0x3403 or 0x3466:
                    row.KeepTogether = changes.On;
                    break;
                case 0x3404:
                    row.Header = changes.On;
                    break;
                case 0x9407:
                    row.Height = changes.Number;
                    break;
                case 0x560B:
                    row.RightToLeft = changes.Number != 0;
                    break;
                case 0x3615:
                    row.Fit = changes.On;
                    break;
                case 0xD605:
                    Borders(row, value, 4);
                    break;
                case 0xD613:
                    Borders(row, value, 8);
                    break;
                case 0xD608:
                    Define(row, value);
                    break;
                case 0xD609:
                    for (var i = 0; i < value.Length / 2 && i < row.Cells.Count; i++)
                    {
                        row.Cells[i].Shade = DocValues.ShortShade(value.U16(i * 2));
                    }

                    break;
                case 0xD612 or 0xD616 or 0xD60C:
                    var first = changes.Code switch
                    {
                        0xD616 => 22,
                        0xD60C => 44,
                        _ => 0,
                    };
                    for (var i = 0; i < value.Length / 10 && first + i < row.Cells.Count; i++)
                    {
                        row.Cells[first + i].Shade = DocValues.LongShade(value[(i * 10)..]);
                    }

                    break;
                case 0xD62D or 0xD62E:
                    for (var i = (int)value.U8(0); i < value.U8(1) && i < row.Cells.Count; i += changes.Code == 0xD62E ? 2 : 1)
                    {
                        row.Cells[i].Shade = DocValues.LongShade(value.Part(2, 10));
                    }

                    break;
                case 0xD61A or 0xD61B or 0xD61C or 0xD61D:
                    Colors(row, value, changes.Code - 0xD61A);
                    break;
                case 0xD620 or 0xD62F:
                    var edge = changes.Code == 0xD620 ? DocValues.ShortBorder(value.Part(3, 4)) : DocValues.LongBorder(value.Part(3, 8));
                    for (var i = (int)value.U8(0); i < value.U8(1) && i < row.Cells.Count; i++)
                    {
                        Sides(row.Cells[i], value.U8(2), edge);
                    }

                    break;
                case 0x7621:
                    for (var i = 0; i < value.U8(1) && row.Cells.Count < MostCells; i++)
                    {
                        var at = Math.Min(value.U8(0) + i, row.Cells.Count);
                        Move(row, at, value.U16(2));
                        row.Cells.Insert(at, new CellState { End = (at > 0 ? row.Cells[at - 1].End : row.Left) + value.U16(2) });
                    }

                    break;
                case 0x5622:
                    for (var i = Math.Min((int)value.U8(1), row.Cells.Count) - 1; i >= value.U8(0); i--)
                    {
                        var wide = row.Cells[i].End - (i > 0 ? row.Cells[i - 1].End : row.Left);
                        row.Cells.RemoveAt(i);
                        Move(row, i, -wide);
                    }

                    break;
                case 0x7623:
                    for (var i = (int)value.U8(0); i < value.U8(1) && i < row.Cells.Count; i++)
                    {
                        Move(row, i, value.U16(2) - (row.Cells[i].End - (i > 0 ? row.Cells[i - 1].End : row.Left)));
                    }

                    break;
                case 0x5624 or 0x5625:
                    for (var i = (int)value.U8(0); i < value.U8(1) && i < row.Cells.Count; i++)
                    {
                        row.Cells[i].Across = changes.Code == 0x5625 ? Merge.None : i == value.U8(0) ? Merge.First : Merge.More;
                    }

                    break;
                case 0xD62B when value.U8(0) < row.Cells.Count:
                    row.Cells[value.U8(0)].Down = Down(value.U8(1));
                    break;
                case 0xD62C:
                    for (var i = (int)value.U8(0); i < value.U8(1) && i < row.Cells.Count; i++)
                    {
                        row.Cells[i].TextAt = At(value.U8(2));
                    }

                    break;
                case 0x7629:
                    for (var i = (int)value.U8(0); i < value.U8(1) && i < row.Cells.Count; i++)
                    {
                        row.Cells[i].Turn = Turn(value.U16(2));
                    }

                    break;
                case 0xD632 or 0xD634 or 0xD63E when value.U8(3) is 3 or 0x13:
                    for (var side = 0; side < 4; side++)
                    {
                        // The bits stand for top, left, bottom and right.
                        if ((value[2] & (1 << side)) != 0)
                        {
                            var place = side switch
                            {
                                0 => 1,
                                1 => 0,
                                2 => 3,
                                _ => 2,
                            };
                            var room = Math.Min(value.U16(4), (ushort)31680);
                            if (changes.Code != 0xD632)
                            {
                                row.Padding[place] = room;
                            }
                            else
                            {
                                for (var i = (int)value.U8(0); i < value.U8(1) && i < row.Cells.Count; i++)
                                {
                                    row.Cells[i].Padding[place] = room;
                                }
                            }
                        }
                    }

                    break;
                case 0x360D:
                    DocStyles.Place(row.InFrame(), value.U8(0));
                    break;
                case 0x940E:
                    row.InFrame().X = DocStyles.Special(changes.Number);
                    break;
                case 0x940F:
                    row.InFrame().Y = DocStyles.Special(changes.Number);
                    break;
                case 0x9410:
                    row.InFrame().AwayX = Math.Max(0, changes.Number);
                    break;
                case 0x9411:
                    row.InFrame().AwayY = Math.Max(0, changes.Number);
                    break;
            }
        }
    }

    private static void Move(RowState row, int by)
    {
        row.Left += by;
        Move(row, 0, by);
    }

    private static void Move(RowState row, int from, int by)
    {
        for (var i = Math.Max(0, from); i < row.Cells.Count; i++)
        {
            row.Cells[i].End += by;
        }
    }

    private static void Borders(RowState row, ReadOnlySpan<byte> value, int size)
    {
        Edge? One(ReadOnlySpan<byte> all, int i) => size == 4 ? DocValues.ShortBorder(all.Part(i * size, size)) : DocValues.LongBorder(all.Part(i * size, size));
        row.Top = One(value, 0) ?? row.Top;
        row.Start = One(value, 1) ?? row.Start;
        row.Bottom = One(value, 2) ?? row.Bottom;
        row.Right = One(value, 3) ?? row.Right;
        row.Across = One(value, 4) ?? row.Across;
        row.Down = One(value, 5) ?? row.Down;
    }

    private static void Define(RowState row, ReadOnlySpan<byte> value)
    {
        var count = Math.Min((int)value.U8(0), MostCells);
        row.Cells.Clear();
        row.Left = value.I16(1);
        int before = 0;
        for (var i = 0; i < count; i++)
        {
            var state = new CellState { End = value.I16(3 + (i * 2)) };
            var cell = value.Part(1 + ((value.U8(0) + 1) * 2) + (i * 20), 20);
            if (cell.Length == 20)
            {
                var how = cell.U16(0);

                // Which of the values means "first" changed over time, but a group always begins with its first.
                var merge = how & 3;
                state.Across = merge == 0 ? Merge.None : before == 0 || (before == 1 && merge == 1) || (before >= 2 && row.Cells[i - 1].Across != Merge.None && merge >= 2 && Began(row, value, i) >= 2) ? Merge.First : Merge.More;
                before = merge;
                state.Turn = Turn((how >> 2) & 7);
                state.Down = Down((how >> 5) & 3);
                state.TextAt = At((how >> 7) & 3);
                state.Top = Own(cell.Slice(4, 4));
                state.Left = Own(cell.Slice(8, 4));
                state.Bottom = Own(cell.Slice(12, 4));
                state.Right = Own(cell.Slice(16, 4));
            }

            row.Cells.Add(state);
        }
    }

    /// <summary>The value that the group of merged cells before a cell began with.</summary>
    private static int Began(RowState row, ReadOnlySpan<byte> value, int cell)
    {
        for (var i = cell - 1; i >= 0; i--)
        {
            if (row.Cells[i].Across == Merge.First)
            {
                return value.U16(1 + ((value.U8(0) + 1) * 2) + (i * 20)) & 3;
            }
        }

        return 0;
    }

    /// <summary>All zeros is a cell that leaves its line to the table.</summary>
    private static Edge? Own(ReadOnlySpan<byte> value) => value.U32(0) == 0 ? null : DocValues.ShortBorder(value);

    private static void Colors(RowState row, ReadOnlySpan<byte> value, int side)
    {
        for (var i = 0; i < value.Length / 4 && i < row.Cells.Count; i++)
        {
            var bytes = value.Slice(i * 4, 4);
            if (bytes.U32(0) == uint.MaxValue)
            {
                continue;
            }

            var color = DocValues.Color(bytes) ?? SKColors.Black;
            var cell = row.Cells[i];
            switch (side)
            {
                case 0:
                    cell.Top = cell.Top is { } top ? top with { Color = color } : null;
                    break;
                case 1:
                    cell.Left = cell.Left is { } left ? left with { Color = color } : null;
                    break;
                case 2:
                    cell.Bottom = cell.Bottom is { } bottom ? bottom with { Color = color } : null;
                    break;
                default:
                    cell.Right = cell.Right is { } right ? right with { Color = color } : null;
                    break;
            }
        }
    }

    private static void Sides(CellState cell, int sides, Edge? edge)
    {
        cell.Top = (sides & 1) != 0 ? edge : cell.Top;
        cell.Left = (sides & 2) != 0 ? edge : cell.Left;
        cell.Bottom = (sides & 4) != 0 ? edge : cell.Bottom;
        cell.Right = (sides & 8) != 0 ? edge : cell.Right;
    }

    private static Merge Down(int value) => value switch
    {
        1 => Merge.More,
        2 or 3 => Merge.First,
        _ => Merge.None,
    };

    private static Side At(int value) => value switch
    {
        1 => Side.Center,
        2 => Side.Right,
        _ => Side.Left,
    };

    private static float Turn(int flow) => flow switch
    {
        1 or 5 => 90,
        3 => 270,
        _ => 0,
    };

    public static void Apply(SectionState state, ReadOnlySpan<byte> bytes)
    {
        var changes = new DocChanges(bytes);
        while (changes.Next())
        {
            var value = changes.Value;
            switch (changes.Code)
            {
                case 0x3009:
                    state.Start = changes.Number switch
                    {
                        0 => SectionStart.SamePage,
                        1 => SectionStart.NewColumn,
                        3 => SectionStart.EvenPage,
                        4 => SectionStart.OddPage,
                        _ => SectionStart.NewPage,
                    };
                    break;
                case 0x300A:
                    state.FirstIsDifferent = changes.On;
                    break;
                case 0x500B:
                    state.Columns = value.U16(0) + 1;
                    break;
                case 0x900C:
                    state.ColumnGap = value.U16(0);
                    break;
                case 0x3005:
                    state.Even = changes.On;
                    break;
                case 0xF203:
                    state.Each[value.U8(0)] = (value.U16(1), state.Each.GetValueOrDefault(value.U8(0)).Gap);
                    break;
                case 0xF204:
                    state.Each[value.U8(0)] = (state.Each.GetValueOrDefault(value.U8(0)).Width, value.U16(1));
                    break;
                case 0x300E:
                    state.Numbers = ListCounter.Kind(changes.Number);
                    break;
                case 0x3011:
                    state.Restart = changes.On;
                    break;
                case 0x501C:
                    state.FirstNumber = value.U16(0);
                    break;
                case 0x7044:
                    state.FirstNumber = Math.Clamp(changes.Number, 0, 1_000_000);
                    break;
                case 0x303C:
                    state.NotesRestart = changes.Number == 1;
                    break;
                case 0x5040:
                    state.NoteKind = ListCounter.Kind(changes.Number);
                    break;
                case 0x5042:
                    state.EndNoteKind = ListCounter.Kind(changes.Number);
                    break;
                case 0xB017:
                    state.HeaderAt = value.U16(0);
                    break;
                case 0xB018:
                    state.FooterAt = value.U16(0);
                    break;
                case 0x3019:
                    state.ColumnLine = changes.On;
                    break;
                case 0xB01F:
                    state.PageWidth = value.U16(0);
                    break;
                case 0xB020:
                    state.PageHeight = value.U16(0);
                    break;
                case 0xB021:
                    state.Left = value.U16(0);
                    break;
                case 0xB022:
                    state.Right = value.U16(0);
                    break;
                case 0x9023:
                    state.Top = value.I16(0);
                    break;
                case 0x9024:
                    state.Bottom = value.I16(0);
                    break;
                case 0xB025:
                    state.Gutter = value.U16(0);
                    break;
                case 0x3228:
                    state.RightToLeft = changes.On;
                    break;
                case 0x702B or 0x702C or 0x702D or 0x702E:
                    state.Border[Turned(changes.Code - 0x702B)] = DocValues.ShortBorder(value);
                    break;
                case 0xD234 or 0xD235 or 0xD236 or 0xD237:
                    state.Border[Turned(changes.Code - 0xD234)] = DocValues.LongBorder(value);
                    break;
            }
        }
    }

    /// <summary>Files go top, left, bottom, right; the model goes round with the clock.</summary>
    private static int Turned(int side) => side switch
    {
        1 => 3,
        3 => 1,
        _ => side,
    };
}
