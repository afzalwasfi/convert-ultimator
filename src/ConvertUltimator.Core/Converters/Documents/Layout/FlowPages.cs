using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Layout;

/// <summary>Turns a text document into pages, the way a word processor does it.</summary>
internal sealed class FlowPages
{
    private const int MostPages = 20_000;
    private const float NoteLine = 9;
    private const float Tiny = 0.5f;

    private readonly Flow _flow;
    private readonly CancellationToken _ct;
    private readonly IProgress<double>? _progress;
    private readonly FlowStrips _strips;
    private readonly List<Sheet> _sheets = [];
    private readonly List<NotePiece> _endNotes = [];

    private Sheet _sheet = null!;
    private Section _section = null!;
    private List<(float Left, float Width)> _columns = [];
    private int _column;
    private float _columnTop;
    private float _y;
    private bool _fresh = true;
    private bool _afterBreak;
    private FlowBlock? _lastBlock;

    private FlowPages(Flow flow, int pages, IProgress<double>? progress, CancellationToken ct)
    {
        _flow = flow;
        _ct = ct;
        _progress = progress;
        _strips = new FlowStrips(new PageNumbers(1, pages, NumberKind.Decimal), 700, ct) { LargerGap = flow.LargerGap };
    }

    /// <exception cref="ConversionException">When there would be too many pages.</exception>
    public static List<DrawnPage> Lay(Flow flow, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var maker = new FlowPages(flow, 1, progress, ct);
        var pages = maker.Run();
        if (maker._bodyUsedTotal && pages.Count > 1)
        {
            // Only now the number of pages is known.
            pages = new FlowPages(flow, pages.Count, null, ct).Run();
        }

        return pages;
    }

    private bool _bodyUsedTotal;

    private float Bottom => _sheet.Bottom - _sheet.NotesHeight;

    private (float Left, float Width) Area => _columns[_column];

    private List<DrawnPage> Run()
    {
        _lastBlock = _flow.Sections.Count == 0 ? null : _flow.Sections[^1].Blocks.LastOrDefault();
        for (var i = 0; i < _flow.Sections.Count; i++)
        {
            Begin(_flow.Sections[i], i == 0);
            if (_columns.Count > 1 && i + 1 < _flow.Sections.Count && _flow.Sections[i + 1].Start == SectionStart.SamePage && Balance())
            {
                continue;
            }

            Body(_section.Blocks);
            _progress?.Report(0.5 * (i + 1) / _flow.Sections.Count);
        }

        if (_flow.Sections.Count == 0)
        {
            Begin(new Section([]), true);
        }

        if (_endNotes.Count > 0)
        {
            EndNotes();
        }

        ColumnLines();
        _bodyUsedTotal = _strips.UsedTotal;
        return Finish();
    }

    // Sections and pages.

    private void Begin(Section section, bool first)
    {
        var same = !first && section.Start is SectionStart.SamePage or SectionStart.NewColumn && Math.Abs(section.PageWidth - _section.PageWidth) < 1 && Math.Abs(section.PageHeight - _section.PageHeight) < 1;
        var continues = !first && same;
        ColumnLines();
        _section = section;
        if (continues)
        {
            // The columns start again under what is already on the page.
            _y = _sheet.Deepest = Math.Max(_y, _sheet.Deepest);
            _columnTop = _y;
            SetColumns();
            _column = 0;
            _sheet.Section = _sheet.IsEmpty ? section : _sheet.Section;
            _sheet.Next = section;
            if (Bottom - _y < 20)
            {
                NewPage();
            }

            return;
        }

        NewPage(section.FirstNumber, start: true);
        if (section.Start is SectionStart.EvenPage or SectionStart.OddPage && !first && (_sheet.Number % 2 == 0) != (section.Start == SectionStart.EvenPage))
        {
            _sheet.Blank = true;
            NewPage(start: true);
        }
    }

    private void NewPage(int? number = null, bool start = false)
    {
        _ct.ThrowIfCancellationRequested();
        if (_sheets.Count >= MostPages)
        {
            throw new ConversionException("This document would become more than 20,000 pages, which is too many.");
        }

        ColumnLines();
        var next = number ?? (_sheets.Count == 0 ? 1 : _sheet.Number + 1);
        var carried = _sheets.Count == 0 ? [] : _sheet.NotesLeft;
        _sheet = new Sheet(_section, next, start);
        _sheets.Add(_sheet);
        _strips.Numbers = _strips.Numbers with { Page = next, Kind = _section.Numbers };

        // High headers and footers push the text away.
        var width = Math.Max(20, _section.PageWidth - _section.Left - _section.Right);
        var header = Strip.Total(_strips.Lay(Header(_sheet), width));
        var footer = Strip.Total(_strips.Lay(Footer(_sheet), width));
        _sheet.Top = header > 0 && _section.Top >= 0 ? Math.Max(_section.Top, Math.Min(_section.HeaderAt + header + _section.HeaderGap, _section.PageHeight / 2)) : Math.Abs(_section.Top);
        _sheet.Bottom = _section.PageHeight - (footer > 0 && _section.Bottom >= 0 ? Math.Max(_section.Bottom, Math.Min(_section.FooterAt + footer + _section.FooterGap, _section.PageHeight / 2)) : Math.Abs(_section.Bottom));
        if (_sheet.Bottom - _sheet.Top < 40)
        {
            (_sheet.Top, _sheet.Bottom) = (0, _section.PageHeight);
        }

        _strips.Tallest = _sheet.Bottom - _sheet.Top;
        SetColumns();
        _column = 0;
        _columnTop = _y = _sheet.Deepest = _sheet.Top;
        _fresh = true;
        if (carried.Count > 0)
        {
            AddNotes(carried);
        }
    }

    /// <summary>Between the columns that are finished, from where they start to the lowest line.</summary>
    private void ColumnLines()
    {
        if (_sheets.Count > 0 && _columns.Count > 1 && _section.ColumnLine && _sheet.Deepest > _columnTop + 1)
        {
            foreach (var (one, other) in _columns.Zip(_columns.Skip(1)))
            {
                var x = one.Left < other.Left ? (one.Left + one.Width + other.Left) / 2 : (other.Left + other.Width + one.Left) / 2;
                _sheet.Main.Line(x, _columnTop, x, _sheet.Deepest, 0.5f, SKColors.Black);
            }
        }

        _columns = [];
    }

    private void SetColumns()
    {
        _columns = [];
        var room = Math.Max(20, _section.PageWidth - _section.Left - _section.Right);
        if (_section.Columns.Count < 2)
        {
            _columns.Add((_section.Left, room));
            return;
        }

        var x = 0f;
        foreach (var (width, gap) in _section.Columns)
        {
            var wide = Math.Max(20, width);
            _columns.Add((_section.RightToLeft ? _section.Left + room - x - wide : _section.Left + x, wide));
            x += wide + gap;
        }
    }

    /// <summary>To the next column, or the next page after the last one.</summary>
    private void NextColumn()
    {
        _sheet.Deepest = Math.Max(_sheet.Deepest, _y);
        _afterBreak = true;
        if (_column + 1 < _columns.Count)
        {
            _column++;
            _y = _columnTop;
            _fresh = true;
        }
        else
        {
            NewPage();
        }
    }

    private bool Balance()
    {
        // Two short columns side by side, not one long one and an empty one.
        if (_section.Blocks.Any(b => b is not FlowParagraph p || p.Pieces.Any(x => x is FloatPiece or NewPagePiece or NewColumnPiece or NotePiece)))
        {
            return false;
        }

        var width = _columns.Min(c => c.Width);
        if (_columns.Any(c => Math.Abs(c.Width - width) > 1))
        {
            return false;
        }

        var strips = _strips.Lay(_section.Blocks, width);
        if (strips.Count == 0)
        {
            return true;
        }

        float low = strips.Max(s => s.Height), high = Bottom - _y;
        if (low > high || Pour(high) is null)
        {
            return false;
        }

        while (high - low > 1)
        {
            var middle = (low + high) / 2;
            (low, high) = Pour(middle) is null ? (middle, high) : (low, middle);
        }

        var columns = Pour(high)!;
        for (var c = 0; c < columns.Count; c++)
        {
            Strip.DrawAll(columns[c], _sheet.Main, _columns[c].Left, _y);
            _sheet.Deepest = Math.Max(_sheet.Deepest, _y + Strip.Total(columns[c]));
        }

        Mark();
        _y = _sheet.Deepest;
        return true;

        List<List<Strip>>? Pour(float height)
        {
            var made = new List<List<Strip>> { new() };
            var used = 0f;
            foreach (var strip in strips)
            {
                if (used + strip.Height > height + Tiny && !strip.Room)
                {
                    if (made.Count == _columns.Count)
                    {
                        return null;
                    }

                    made.Add([]);
                    used = 0;
                }

                if (!(strip.Room && made[^1].Count == 0 && made.Count > 1))
                {
                    made[^1].Add(strip);
                    used += strip.Height;
                }
            }

            return made;
        }
    }

    private void Mark()
    {
        _fresh = false;
        _afterBreak = false;
        _sheet.IsEmpty = false;
    }

    // What is in the text.

    private void Body(IReadOnlyList<FlowBlock> blocks)
    {
        for (var i = 0; i < blocks.Count; i++)
        {
            _ct.ThrowIfCancellationRequested();
            if (i % 200 == 199)
            {
                _progress?.Report(0.5 * i / blocks.Count);
            }

            KeepWithNext(blocks, i);
            switch (blocks[i])
            {
                case FlowParagraph paragraph:
                    Paragraph(paragraph, i > 0 ? blocks[i - 1] as FlowParagraph : null, i + 1 < blocks.Count ? blocks[i + 1] as FlowParagraph : null);
                    break;
                case FlowTable { Float: { } place } table:
                    FloatingTable(table, place);
                    break;
                case FlowTable table:
                    Table(table);
                    break;
            }
        }
    }

    /// <summary>A heading never stands alone at the bottom of a page.</summary>
    private void KeepWithNext(IReadOnlyList<FlowBlock> blocks, int i)
    {
        if (_fresh || blocks[i] is not FlowParagraph { KeepWithNext: true } || (i > 0 && blocks[i - 1] is FlowParagraph { KeepWithNext: true }))
        {
            return;
        }

        var needed = 0f;
        var end = i;
        for (; end < blocks.Count && end - i < 30 && blocks[end] is FlowParagraph { KeepWithNext: true } kept; end++)
        {
            needed += _strips.Before(kept, end > 0 ? blocks[end - 1] as FlowParagraph : null) + Strip.Total(_strips.Lay([kept with { Before = 0, After = 0 }], Area.Width)) + FlowStrips.After(kept, end + 1 < blocks.Count ? blocks[end + 1] as FlowParagraph : null);
        }

        if (end < blocks.Count)
        {
            needed += blocks[end] switch
            {
                FlowParagraph next => next.Before + First(next),
                FlowTable { Float: null } table => _strips.Plan(table, Area.Width, 0) is var plan ? plan.Heights.Take(plan.Headers + 1).Sum() : 0,
                _ => 0,
            };
        }

        if (needed > Bottom - _y && needed < _sheet.Bottom - _columnTop)
        {
            NextColumn();
        }

        float First(FlowParagraph paragraph)
        {
            var lines = _strips.Prepare(paragraph, Area.Width).Lines(Area.Width);
            var count = paragraph.KeepTogether || (paragraph.NoLonelyLines && lines.Count <= 3) ? lines.Count : paragraph.NoLonelyLines ? 2 : 1;
            return lines.Take(count).Sum(l => l.Height);
        }
    }

    private void Paragraph(FlowParagraph paragraph, FlowParagraph? previous, FlowParagraph? next)
    {
        if (paragraph.NewPage && !(_fresh && _column == 0 && _sheet.IsEmpty))
        {
            NewPage();
            _afterBreak = false;
        }

        // A page break in the middle makes two parts of it.
        var from = 0;
        for (var i = 0; i < paragraph.Pieces.Count; i++)
        {
            if (paragraph.Pieces[i] is NewPagePiece or NewColumnPiece)
            {
                var part = paragraph with { Pieces = [.. paragraph.Pieces.Skip(from).Take(i - from)], After = 0, List = from == 0 ? paragraph.List : null, Names = from == 0 ? paragraph.Names : [], Before = from == 0 ? paragraph.Before : 0 };
                if (part.Pieces.Count > 0 || (from == 0 && !_fresh && (part.Shade is not null || part.Border is not null) && _y + (part.End.Size * 1.5f) < Bottom))
                {
                    // Without any text there is still a band to see.
                    Lines(part, previous, null);
                }

                if (paragraph.Pieces[i] is NewColumnPiece)
                {
                    NextColumn();
                }
                else
                {
                    NewPage();
                }

                _afterBreak = false;
                from = i + 1;
            }
        }

        if (from == 0)
        {
            Lines(paragraph, previous, next);
        }
        else if (from < paragraph.Pieces.Count)
        {
            // Nothing is left after a break at the very end; Word then has no empty line on the new page either.
            Lines(paragraph with { Pieces = [.. paragraph.Pieces.Skip(from)], Before = 0, List = null, Names = [] }, null, next);
        }
    }

    private void Lines(FlowParagraph paragraph, FlowParagraph? previous, FlowParagraph? next)
    {
        // Room above is left out at the top of a page, unless the document itself starts the page here.
        if (!(_fresh && _afterBreak))
        {
            _y += _strips.Before(paragraph, previous);
        }

        var (left, width) = Area;
        var text = _strips.Prepare(paragraph, width);
        foreach (var piece in text.Marks.Select(m => m.Tag).OfType<FloatPiece>())
        {
            Float(piece);
        }

        _endNotes.AddRange(text.Marks.Select(m => m.Tag).OfType<NotePiece>().Where(n => n.AtEnd));
        if (paragraph.Pieces.Count > 0 && paragraph.Pieces.All(p => p is FloatPiece) && _sheet.Obstacles.Any(o => o.FullWidth))
        {
            // Only an anchor: its empty line doesn't have to clear the picture.
        }

        var frame = new ParagraphFrame(paragraph, _fresh ? null : previous, next, width);
        var at = 0;
        var first = true;
        List<SetLine>? ahead = null;
        var index = 0;
        while (true)
        {
            (left, width) = Area;
            var beside = _sheet.Obstacles.Count > 0;
            if (!beside && ahead is null)
            {
                ahead = [];
                for (var from = at; ;)
                {
                    var one = text.Next(from, width);
                    ahead.Add(one);
                    if (one.Last)
                    {
                        break;
                    }

                    from = one.End;
                }

                index = 0;
            }

            var (line, skip) = beside ? FlowStrips.NextLine(text, at, width, left, _y, _sheet.Obstacles) : (ahead![index], 0f);
            var above = first ? frame.Above : 0;
            var below = line.Last ? frame.Below : 0;
            var height = above + line.Height + below;
            var notes = FlowStrips.Notes(text, line);
            var noteRoom = notes is null ? 0 : NoteHeight(notes);

            // Leaving a single line behind, or taking a single one along, looks like a mistake.
            var need = skip + height + Math.Min(noteRoom, (_sheet.Bottom - _sheet.Top) / 2);
            if (!beside && !_fresh)
            {
                var rest = ahead!.Count - index;
                if (paragraph.KeepTogether && first)
                {
                    var all = ahead.Sum(l => l.Height) + frame.Above + frame.Below;
                    need = all < _sheet.Bottom - _columnTop ? Math.Max(need, all) : need;
                }
                else if (paragraph.NoLonelyLines && rest >= 2 && (first || rest == 2))
                {
                    var two = need + ahead[index + 1].Height + (ahead[index + 1].Last ? frame.Below : 0);
                    var three = first && rest == 3 ? two + ahead[index + 2].Height : two;
                    need = Math.Max(need, three);
                }
            }

            if (need > Bottom - _y + Tiny && !_fresh && !(ReferenceEquals(paragraph, _lastBlock) && first && line.Last && IsBlank(paragraph) && Bottom - _y > height / 2))
            {
                NextColumn();
                frame = first ? new ParagraphFrame(paragraph, null, next, Area.Width) : frame;
                if (Math.Abs(Area.Width - width) > 0.1f)
                {
                    text = _strips.Prepare(paragraph, Area.Width);
                    frame = new ParagraphFrame(paragraph, null, next, Area.Width);
                }

                ahead = null;
                continue;
            }

            _y += skip;
            if (first)
            {
                FlowStrips.Name(_sheet.Main, paragraph, left, _y);
            }

            frame.Draw(_sheet.Main, left, _y, height, first, line.Last);
            line.Draw(_sheet.Main, left, _y + above);
            _y += height;
            Mark();
            if (notes is not null)
            {
                AddNotes([.. notes.SelectMany(NoteStrips)]);
            }

            first = false;
            index++;
            if (line.Last)
            {
                break;
            }

            at = line.End;
        }

        var after = FlowStrips.After(paragraph, next);
        if (frame.JoinsBelow && _y + after + _strips.Before(next!, paragraph) is var to && to > _y && to < Bottom - 12)
        {
            frame.Draw(_sheet.Main, left, _y, to - _y, first: false, last: false);
        }

        _y += after;
        _sheet.Deepest = Math.Max(_sheet.Deepest, Math.Min(_y, _sheet.Bottom));
    }

    /// <summary>Nothing to see: at the very end it doesn't get a page of its own when only a part of its line is missing.</summary>
    private static bool IsBlank(FlowParagraph paragraph) =>
        paragraph.Border is null && paragraph.Shade is null && paragraph.List is null && paragraph.Setting.Tabs.All(t => t.Leader is null)
        && paragraph.Pieces.All(p => p is TextPiece text ? string.IsNullOrWhiteSpace(text.Text) && Plain(text.Look) : p is TabPiece tab && Plain(tab.Look));

    private static bool Plain(Look look) => !look.Underline && !look.Strike && look.Back is null;

    private void Float(FloatPiece piece)
    {
        var (size, draw) = _strips.LayFloat(piece, Area.Width, 0);
        var page = new SKRect(0, 0, _section.PageWidth, _section.PageHeight);
        var margin = new SKRect(_section.Left, _sheet.Top, _section.PageWidth - _section.Right, _sheet.Bottom);
        var area = FlowStrips.Place(piece, size, page, margin, SKRect.Create(Area.Left, _y, Area.Width, 0), _y);

        // What hangs from a paragraph goes to the next page with it.
        if (piece.DownFrom == Reference.Paragraph && piece.Wrap != Wrap.None && !_fresh && area.Bottom > _sheet.Bottom + Tiny && size.Height < _sheet.Bottom - _sheet.Top)
        {
            NextColumn();
            area = FlowStrips.Place(piece, size, page, margin, SKRect.Create(Area.Left, _y, Area.Width, 0), _y);
        }

        if (piece.DownFrom == Reference.Paragraph && area.Bottom > _section.PageHeight && size.Height < _section.PageHeight)
        {
            area.Offset(0, _section.PageHeight - area.Bottom);
        }

        if (piece.Wrap != Wrap.None)
        {
            _sheet.Obstacles.Add(new Obstacle(FlowStrips.Around(area, piece.Away), piece.Wrap == Wrap.Above));
        }

        draw(piece.Behind ? _sheet.Under : _sheet.Over, area);
        _sheet.IsEmpty = false;
    }

    private void FloatingTable(FlowTable table, FloatPiece place)
    {
        var plan = _strips.Plan(table with { Float = null, Indent = 0, Side = Side.Left }, Area.Width, 0);
        if (plan.Heights.Sum() > (_sheet.Bottom - _sheet.Top) * 0.9f)
        {
            // Too high to stand beside anything.
            Table(table with { Float = null });
            return;
        }

        var strips = plan.Strips().ToList();
        Float(place with { Width = plan.Width, Height = Strip.Total(strips), Grows = false, Blocks = [], Fill = null, Line = null, Shape = (page, area) => Strip.DrawAll(strips, page, area.Left, area.Top), Wrap = place.Wrap == Wrap.None ? Wrap.Around : place.Wrap });
    }

    private void Table(FlowTable table)
    {
        if (table.Rows.Count == 0)
        {
            return;
        }

        var plan = _strips.Plan(table, Area.Width, 0);
        var poured = new Dictionary<object, int>();
        var rows = new List<TablePlan.RowPart>();
        var top = _y;
        var used = 0f;

        // Text goes around pictures, a table starts under them.
        foreach (var obstacle in _sheet.Obstacles.Where(o => o.Area.Top < _y + plan.Heights[0] && o.Area.Bottom > _y && o.Area.Right > Area.Left + plan.X && o.Area.Left < Area.Left + plan.X + plan.Width).OrderBy(o => o.Area.Bottom))
        {
            top = _y = Math.Max(_y, obstacle.Area.Bottom);
        }

        var heads = plan.Heights.Take(plan.Headers).Sum();
        var pageRoom = _sheet.Bottom - _columnTop;
        if (heads > pageRoom / 2)
        {
            heads = 0;
        }

        for (var r = 0; r < plan.Heights.Length;)
        {
            _ct.ThrowIfCancellationRequested();
            var height = plan.Heights[r];
            var notes = plan.Notes(r);
            var noteRoom = notes.Count == 0 ? 0 : Math.Min(NoteHeight(notes), pageRoom / 2);
            var left = Bottom - top - used - noteRoom;
            var started = rows.Count > 0 && rows[^1].Row == r;
            var keep = r + 1 < plan.Heights.Length && table.Rows[r].Cells.Any(c => c.Blocks is [FlowParagraph { KeepWithNext: true }, ..]) && (r == 0 || !table.Rows[r - 1].Cells.Any(c => c.Blocks is [FlowParagraph { KeepWithNext: true }, ..]));
            var together = height;
            for (var k = r + 1; keep && k < plan.Heights.Length; k++)
            {
                together += plan.Heights[k];
                keep = table.Rows[k].Cells.Any(c => c.Blocks is [FlowParagraph { KeepWithNext: true }, ..]);
            }

            // Repeated rows never stand alone at the bottom.
            if (r < plan.Headers && plan.Headers < plan.Heights.Length)
            {
                together = Math.Max(together, plan.Heights.Skip(r).Take(plan.Headers - r + 1).Sum());
            }

            var needed = together < pageRoom - heads ? together : height;
            if (needed <= left + Tiny)
            {
                rows.Add(new TablePlan.RowPart(r, height, true, true));
                used += height;
                if (notes.Count > 0)
                {
                    AddNotes([.. notes.SelectMany(NoteStrips)]);
                }

                r++;
                continue;
            }

            var empty = _fresh && (rows.Count == 0 || (heads > 0 && rows.Count == plan.Headers && r >= plan.Headers));
            var cut = height <= left + Tiny && !empty ? 0 : plan.Cut(r, left, poured);
            if (cut <= 0 && empty)
            {
                // It doesn't fit on any page, so it has to go here.
                cut = Math.Max(left, 1);
            }

            if (cut > 0)
            {
                rows.Add(new TablePlan.RowPart(r, Math.Min(cut, height), !started, false));
                used += Math.Min(cut, height);
            }

            Flush();
            if (cut > 0)
            {
                var rest = plan.Rest(r, poured);
                if (rest <= 0)
                {
                    r++;
                }
                else
                {
                    plan.Heights[r] = rest;
                }
            }

            _y = top + used;
            NextColumn();
            (top, used) = (_y, 0);
            if (heads > 0 && r >= plan.Headers && r < plan.Heights.Length)
            {
                for (var h = 0; h < plan.Headers; h++)
                {
                    rows.Add(new TablePlan.RowPart(h, plan.Heights[h], true, true));
                }

                used = heads;
            }
        }

        Flush();
        _y = top + used;
        _sheet.Deepest = Math.Max(_sheet.Deepest, _y);

        void Flush()
        {
            if (rows.Count == 0)
            {
                return;
            }

            // Repeated rows start from their beginning on every page.
            var heading = rows.TakeWhile(p => p.Row < plan.Headers).ToList();
            if (heading.Count > 0)
            {
                plan.Draw(_sheet.Main, Area.Left, top, heading, []);
            }

            if (rows.Count > heading.Count)
            {
                plan.Draw(_sheet.Main, Area.Left, top + heading.Sum(h => h.Height), [.. rows.Skip(heading.Count)], poured);
            }

            rows.Clear();
            Mark();
        }
    }

    // Notes, headers and the end.

    private List<Strip> NoteStrips(NotePiece note)
    {
        var width = Math.Max(20, _columns.Count > 1 ? Area.Width : _section.PageWidth - _section.Left - _section.Right);
        return _strips.Lay(note.Blocks, width);
    }

    private float NoteHeight(IReadOnlyList<NotePiece> notes) => notes.SelectMany(NoteStrips).Sum(s => s.Height) + (_sheet.Notes.Count == 0 ? NoteLine : 0);

    private void AddNotes(IReadOnlyList<Strip> strips)
    {
        var most = _sheet.Bottom - _sheet.Top - 40;
        foreach (var whole in strips)
        {
            // Something in a note that is higher than any page, such as a table row, starts at the top of the next one and runs out at the bottom.
            var strip = whole;
            if (whole.Height > most && _sheet.Notes.Count == 0 && _sheet.NotesLeft.Count == 0 && _y <= _sheet.Top + 1)
            {
                strip = whole with { Height = Math.Max(1, most - NoteLine) };
            }

            // A very long note goes on at the bottom of the next page.
            var room = _sheet.Bottom - Math.Max(_y, _sheet.Top + 40) - _sheet.NotesHeight - (_sheet.Notes.Count == 0 ? NoteLine : 0);
            if (_sheet.NotesLeft.Count > 0 || (strip.Height > room + Tiny && _sheet.Notes.Count > 0) || strip.Height > room + 40)
            {
                _sheet.NotesLeft.Add(whole);
                continue;
            }

            _sheet.NotesHeight += strip.Height + (_sheet.Notes.Count == 0 ? NoteLine : 0);
            _sheet.Notes.Add(strip);
        }
    }

    private void EndNotes()
    {
        _section = _section with { };
        Lines(new FlowParagraph([]) { Border = Edges.None with { Bottom = new Edge(0.5f, SKColors.Black) }, After = 6, Setting = Setting.Default with { Right = Area.Width * 0.67f } }, null, null);
        Body([.. _endNotes.SelectMany(n => n.Blocks)]);
    }

    private IReadOnlyList<FlowBlock> Header(Sheet sheet) => sheet.Blank ? [] : Beside(Choose(sheet, sheet.Section.Header, sheet.Section.FirstHeader, sheet.Section.EvenHeader));

    private IReadOnlyList<FlowBlock> Footer(Sheet sheet) => sheet.Blank ? [] : Beside(Choose(sheet, sheet.Section.Footer, sheet.Section.FirstFooter, sheet.Section.EvenFooter));

    /// <summary>Two pictures side by side in a header, one in the line and one floating: the line doesn't go under the other one, and the text of the page starts where the line ends.</summary>
    private static IReadOnlyList<FlowBlock> Beside(IReadOnlyList<FlowBlock> blocks)
    {
        return !blocks.Any(IsRow) ? blocks : [.. blocks.Select(b => IsRow(b) && b is FlowParagraph p ? p with { Pieces = [.. p.Pieces.Select(x => x is FloatPiece { Wrap: Wrap.Above } f ? f with { Wrap = Wrap.None } : x)] } : b)];

        static bool IsRow(FlowBlock block)
        {
            if (block is not FlowParagraph paragraph || !paragraph.Pieces.Any(p => p is PicturePiece) || paragraph.Pieces.Any(p => p is not (PicturePiece or FloatPiece { InLine: false })))
            {
                return false;
            }

            var end = paragraph.Setting.Left + paragraph.Setting.First + paragraph.Pieces.OfType<PicturePiece>().Sum(p => p.Width);
            var floats = paragraph.Pieces.OfType<FloatPiece>().ToList();
            return !paragraph.Setting.RightToLeft && paragraph.Setting.Side is not (Side.Center or Side.Right) && floats.Count > 0 && floats.All(f => f.Wrap == Wrap.Above && f.Across is null && f.AcrossFrom != Reference.Page && f.X >= end);
        }
    }

    private IReadOnlyList<FlowBlock> Choose(Sheet sheet, IReadOnlyList<FlowBlock>? usual, IReadOnlyList<FlowBlock>? first, IReadOnlyList<FlowBlock>? even) =>
        (sheet.Start && sheet.Section.FirstIsDifferent ? first : _flow.EvenAndOdd && sheet.Number % 2 == 0 ? even : usual) ?? [];

    private List<DrawnPage> Finish()
    {
        while (_sheet.NotesLeft.Count > 0)
        {
            var before = _sheet.NotesLeft.Count;
            NewPage();
            if (_sheet.NotesLeft.Count >= before)
            {
                break;
            }
        }

        var pages = new List<DrawnPage>(_sheets.Count);
        foreach (var sheet in _sheets)
        {
            _ct.ThrowIfCancellationRequested();
            var section = sheet.Section;
            var page = new DrawnPage(section.PageWidth, section.PageHeight);
            if (_flow.Paper is { } paper && paper != SKColors.White)
            {
                page.Fill(new SKRect(0, 0, section.PageWidth, section.PageHeight), paper);
            }

            _strips.Numbers = new PageNumbers(sheet.Number, _sheets.Count, section.Numbers);
            _strips.Tallest = section.PageHeight;
            var width = Math.Max(20, section.PageWidth - section.Left - section.Right);

            // Boxes in a header are measured from the page, but it is laid out from its own corner.
            Strip.DrawAll(_strips.Lay(Moved(Header(sheet), section, section.HeaderAt), width), page, section.Left, section.HeaderAt);
            var footer = _strips.Lay(Footer(sheet), width);
            var footerTop = section.PageHeight - section.FooterAt - Strip.Total(footer);
            page.Add(sheet.Under, 0, 0);
            page.Add(sheet.Main, 0, 0);

            // After the text, so that it is also read and copied in this order.
            Strip.DrawAll(_strips.Lay(Moved(Footer(sheet), section, footerTop), width), page, section.Left, footerTop);
            if (sheet.Notes.Count > 0)
            {
                var y = sheet.Bottom - sheet.NotesHeight;
                page.Line(section.Left, y + 4, section.Left + Math.Min(144, width), y + 4, 0.5f, SKColors.Black);
                Strip.DrawAll(sheet.Notes, page, section.Left, y + NoteLine);
            }

            page.Add(sheet.Over, 0, 0);
            if (section.Border is { } border)
            {
                ParagraphFrame.Box(page, new SKRect(border.Left.Space, border.Top.Space, section.PageWidth - border.Right.Space, section.PageHeight - border.Bottom.Space), border);
            }

            pages.Add(page);
        }

        return pages;
    }

    /// <summary>Boxes measured from the page or its margins, seen from the corner where the header starts.</summary>
    private IReadOnlyList<FlowBlock> Moved(IReadOnlyList<FlowBlock> blocks, Section section, float top)
    {
        if (!blocks.OfType<FlowParagraph>().Any(p => p.Pieces.Any(x => x is FloatPiece)))
        {
            return blocks;
        }

        return [.. blocks.Select(b => b is not FlowParagraph p ? b : p with { Pieces = [.. p.Pieces.Select(x => x is FloatPiece f ? Move(f) : x)] })];

        FloatPiece Move(FloatPiece f)
        {
            var (size, _) = _strips.LayFloat(f, section.PageWidth - section.Left - section.Right, 1);
            var page = new SKRect(0, 0, section.PageWidth, section.PageHeight);
            var margin = new SKRect(section.Left, section.Top, section.PageWidth - section.Right, section.PageHeight - section.Bottom);
            var area = FlowStrips.Place(f, size, page, margin, SKRect.Create(section.Left, 0, margin.Width, 0), 0);

            // Text in headers doesn't make room for them.
            var free = f.DownFrom != Reference.Paragraph;
            return f with { AcrossFrom = Reference.Column, Across = null, X = area.Left - section.Left, DownFrom = free ? Reference.Page : Reference.Paragraph, Down = null, Y = free ? area.Top - top : area.Top, Wrap = free ? Wrap.None : f.Wrap };
        }
    }

    private sealed class Sheet(Section section, int number, bool start)
    {
        public Section Section { get; set; } = section;

        /// <summary>The section that goes on under it on the same page.</summary>
        public Section? Next { get; set; }

        public int Number { get; } = number;

        /// <summary>The first page of its section.</summary>
        public bool Start { get; } = start;

        public bool Blank { get; set; }

        public DrawnPage Under { get; } = new(section.PageWidth, section.PageHeight);

        public DrawnPage Main { get; } = new(section.PageWidth, section.PageHeight);

        public DrawnPage Over { get; } = new(section.PageWidth, section.PageHeight);

        public List<Obstacle> Obstacles { get; } = [];

        public List<Strip> Notes { get; } = [];

        public List<Strip> NotesLeft { get; } = [];

        public float NotesHeight { get; set; }

        public float Top { get; set; }

        public float Bottom { get; set; }

        /// <summary>How far down anything reaches, in any column.</summary>
        public float Deepest { get; set; }

        public bool IsEmpty { get; set; } = true;
    }
}
