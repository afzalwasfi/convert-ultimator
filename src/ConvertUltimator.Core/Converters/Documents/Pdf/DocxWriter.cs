using System.Globalization;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using A = DocumentFormat.OpenXml.Drawing;
using Pic = DocumentFormat.OpenXml.Drawing.Pictures;
using W = DocumentFormat.OpenXml.Wordprocessing;
using Wp = DocumentFormat.OpenXml.Drawing.Wordprocessing;

namespace ConvertUltimator.Core.Converters.Documents.Pdf;

/// <summary>Writes a Word file made of real paragraphs, headings, lists and tables, without a single text box.</summary>
internal sealed class DocxWriter
{
    private readonly PdfContent _content;
    private readonly MainDocumentPart _main;
    private readonly Dictionary<string, string> _links = new(StringComparer.Ordinal);
    private readonly Dictionary<(int List, int Level), (double Indent, double First)> _levels = [];
    private readonly Dictionary<int, (TextStyle Style, double Line)> _headings = [];
    private uint _drawing;
    private Footnotes? _notes;
    private int _noteId;
    private int _noteNumber;

    private DocxWriter(PdfContent content, MainDocumentPart main) => (_content, _main) = (content, main);

    public static void Write(PdfContent content, string path, bool metadata, CancellationToken ct)
    {
        using var file = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document);
        if (metadata)
        {
            file.PackageProperties.Title = content.Title;
            file.PackageProperties.Creator = content.Author;
        }

        new DocxWriter(content, file.AddMainDocumentPart()).Write(ct);
    }

    private void Write(CancellationToken ct)
    {
        FindStyles();
        WriteStyles();
        WriteLists();
        _main.AddNewPart<DocumentSettingsPart>().Settings = new Settings(
            new DefaultTabStop { Val = 720 },
            new Compatibility(new CompatibilitySetting { Name = CompatSettingNameValues.CompatibilityMode, Uri = "http://schemas.microsoft.com/office/word", Val = "15" }));

        // Written piece by piece, so a long document never exists in memory twice.
        using var writer = OpenXmlWriter.Create(_main);
        writer.WriteStartDocument();
        writer.WriteStartElement(new Document());
        writer.WriteStartElement(new Body());
        WriteBody(writer, ct);
        writer.WriteEndElement();
        writer.WriteEndElement();
    }

    private static int Twips(double points) => (int)Math.Round(points * 20);

    private static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Color(int color) => color.ToString("X6", CultureInfo.InvariantCulture);

    // ---- Sections ----

    private sealed record Section(double Width, double Height, double Left, double Right, IReadOnlyList<(double Width, double Gap)> Columns, bool NewPage)
    {
        public bool Fits(Section other)
        {
            if (Math.Abs(Width - other.Width) > 3 || Math.Abs(Height - other.Height) > 3 || Columns.Count != other.Columns.Count || Math.Abs(Left - other.Left) > 8)
            {
                return false;
            }

            for (var i = 0; i < Columns.Count && Columns.Count > 1; i++)
            {
                if (Math.Abs(Columns[i].Width - other.Columns[i].Width) > 12)
                {
                    return false;
                }
            }

            return true;
        }
    }

    private static Section SectionFor(PageLayout page, Zone? zone, bool newPage, Section? last)
    {
        if (zone is null || page.Scanned)
        {
            var (left, right) = last is null ? (56.0, 56.0) : (last.Left, last.Right);
            return new Section(page.Width, page.Height, left, right, [(page.Width - left - right, 0)], newPage);
        }

        var edges = zone.Edges;
        var start = Math.Max(0, edges.Min(e => e.Left));
        var ordered = edges.OrderBy(e => e.Left).ToList();
        if (ordered.Count == 1)
        {
            // Two points of extra room, because a line that is a hair too long would wrap.
            return new Section(page.Width, page.Height, start, Math.Max(6, page.Width - ordered[0].Right - 2), [(ordered[0].Right - start, 0)], newPage);
        }

        var steps = Enumerable.Range(1, ordered.Count - 1).Select(i => ordered[i].Left - ordered[i - 1].Left).ToList();
        var widest = ordered.Max(e => e.Right - e.Left);
        var columns = new List<(double, double)>();
        if (steps.Max() - steps.Min() < 6 && steps.Min() - widest > 5 && ordered.Min(e => e.Right - e.Left) > 0.8 * widest)
        {
            var width = widest + 1;
            columns.AddRange(ordered.Select((_, i) => (width, i < steps.Count ? steps[0] - width : 0)));
            return new Section(page.Width, page.Height, start, Math.Max(6, page.Width - (start + (steps[0] * steps.Count) + width)), columns, newPage);
        }

        for (var i = 0; i < ordered.Count; i++)
        {
            var width = ordered[i].Right - ordered[i].Left + 1;
            columns.Add((width, i < steps.Count ? Math.Max(5, steps[i] - width) : 0));
        }

        return new Section(page.Width, page.Height, start, Math.Max(6, page.Width - start - columns.Sum(c => c.Item1 + c.Item2)), columns, newPage);
    }

    private SectionProperties Properties(Section section, bool first)
    {
        var result = new SectionProperties();
        if (first)
        {
            if (_content.Header is { } header)
            {
                var part = _main.AddNewPart<HeaderPart>();
                part.Header = new Header(EdgeParagraphs(header, "Header"));
                result.AppendChild(new HeaderReference { Type = HeaderFooterValues.Default, Id = _main.GetIdOfPart(part) });
            }

            if (_content.Footer is { } footer)
            {
                var part = _main.AddNewPart<FooterPart>();
                part.Footer = new Footer(EdgeParagraphs(footer, "Footer"));
                result.AppendChild(new FooterReference { Type = HeaderFooterValues.Default, Id = _main.GetIdOfPart(part) });
            }
        }

        var (_, top, _, bottom) = _content.Margins;
        result.AppendChild(new SectionType { Val = section.NewPage ? SectionMarkValues.NextPage : SectionMarkValues.Continuous });
        var size = new PageSize { Width = (uint)Twips(section.Width), Height = (uint)Twips(section.Height) };
        if (section.Width > section.Height)
        {
            size.Orient = PageOrientationValues.Landscape;
        }

        result.AppendChild(size);
        result.AppendChild(new PageMargin
        {
            Left = (uint)Twips(section.Left), Right = (uint)Twips(section.Right), Top = Twips(top), Bottom = Twips(bottom), Gutter = 0,
            Header = (uint)Twips(_content.Header is null ? Math.Min(top, 36) : _content.HeaderTop), Footer = (uint)Twips(_content.Footer is null ? Math.Min(bottom, 36) : _content.FooterBottom),
        });
        if (first && _content.FirstNumber != 1 && (_content.Header ?? _content.Footer) is not null)
        {
            result.AppendChild(new PageNumberType { Start = _content.FirstNumber });
        }

        if (section.Columns.Count > 1)
        {
            var columns = new Columns { ColumnCount = (short)section.Columns.Count };
            if (section.Columns.Select(c => Math.Round(c.Width)).Distinct().Count() == 1)
            {
                columns.EqualWidth = true;
                columns.Space = Text(Twips(section.Columns[0].Gap));
            }
            else
            {
                columns.EqualWidth = false;
                foreach (var (width, gap) in section.Columns)
                {
                    columns.AppendChild(new Column { Width = Text(Twips(width)), Space = Text(Twips(gap)) });
                }
            }

            result.AppendChild(columns);
        }

        if (first && _content.FirstPageDiffers)
        {
            result.AppendChild(new TitlePage());
        }

        return result;
    }

    // ---- Body ----

    private void WriteBody(OpenXmlWriter writer, CancellationToken ct)
    {
        Section? section = null;
        var firstSection = true;
        OpenXmlElement? pending = null;

        // One element is held back, because the end of a section is stored in its last paragraph.
        void Put(OpenXmlElement element)
        {
            if (pending is not null)
            {
                writer.WriteElement(pending);
            }

            // Two tables in a row would become one.
            if (pending is W.Table && element is W.Table)
            {
                writer.WriteElement(Small());
            }

            pending = element;
        }

        void Begin(Section next)
        {
            if (section is not null)
            {
                if (pending is not W.Paragraph)
                {
                    Put(Small());
                }

                var paragraph = (W.Paragraph)pending!;
                (paragraph.ParagraphProperties ??= new ParagraphProperties()).AppendChild(Properties(section, firstSection));
                firstSection = false;
            }

            section = next;
        }

        for (var p = 0; p < _content.Pages.Count; p++)
        {
            ct.ThrowIfCancellationRequested();
            var page = _content.Pages[p];
            var newPage = p > 0;
            var behind = page.Behind;
            if (page.Zones.Count == 0)
            {
                // The rest of the last text was all there was, or the page is empty.
                if (!page.Continues)
                {
                    var blank = SectionFor(page, null, newPage, section);
                    var fits = section?.Fits(blank) == true;
                    if (!fits)
                    {
                        Begin(blank);
                    }

                    var empty = Small();
                    empty.ParagraphProperties!.PageBreakBefore = newPage && fits ? new PageBreakBefore() : null;
                    Attach(empty, behind);
                    Put(empty);
                }

                continue;
            }

            foreach (var zone in page.Zones)
            {
                var next = SectionFor(page, zone, newPage, section);
                var breakPage = newPage;
                if (section is null || !section.Fits(next))
                {
                    Begin(next);
                    breakPage = false;
                }

                breakPage &= !page.Continues;
                newPage = false;
                for (var c = 0; c < zone.Columns.Count; c++)
                {
                    var breakColumn = c > 0 && !zone.Joined.Contains(c);
                    foreach (var block in zone.Columns[c])
                    {
                        // A table can't start a page or column itself, nor keep a distance.
                        if (block is Table table)
                        {
                            if (breakPage || breakColumn || behind.Count > 0 || pending is null or W.Table)
                            {
                                var small = Small(Math.Max(1, table.Before));
                                Break(small, breakPage, breakColumn);
                                Attach(small, behind);
                                Put(small);
                            }
                            else if (table.Before > 0 && pending is W.Paragraph above)
                            {
                                ((above.ParagraphProperties ??= new ParagraphProperties()).SpacingBetweenLines ??= new SpacingBetweenLines()).After = Text(Twips(table.Before));
                            }

                            Put(TableOf(table, zone.Edges[c].Left, zone.Edges[c].Right));
                        }
                        else
                        {
                            var made = block is Picture picture ? PictureParagraph(picture, zone.Edges[c].Right - zone.Edges[c].Left) : ParagraphOf((Paragraph)block);
                            Break(made, breakPage, breakColumn);
                            Attach(made, behind);
                            Put(made);
                        }

                        breakPage = breakColumn = false;
                        behind = [];
                    }
                }
            }
        }

        if (pending is null or W.Table)
        {
            Put(Small());
        }

        writer.WriteElement(pending!);
        writer.WriteElement(Properties(section ?? new Section(595, 842, 56, 56, [(483, 0)], false), firstSection));
    }

    private static void Break(W.Paragraph paragraph, bool page, bool column)
    {
        if (page)
        {
            (paragraph.ParagraphProperties ??= new ParagraphProperties()).PageBreakBefore = new PageBreakBefore();
        }
        else if (column)
        {
            paragraph.InsertAfter(new Run(new Break { Type = BreakValues.Column }), paragraph.ParagraphProperties);
        }
    }

    /// <summary>A paragraph that takes almost no room.</summary>
    private static W.Paragraph Small(double height = 1) => new(new ParagraphProperties(
        new SpacingBetweenLines { Before = "0", After = "0", Line = Text(Math.Max(20, Twips(Math.Min(height, 1000)))), LineRule = LineSpacingRuleValues.Exact },
        new ParagraphMarkRunProperties(new FontSize { Val = "2" })));

    // ---- Text ----

    private TextStyle Base(int heading) => heading > 0 && _headings.TryGetValue(heading, out var style) ? style.Style : _content.Body;

    private double BaseLine(int heading) => heading > 0 && _headings.TryGetValue(heading, out var style) ? style.Line : LineOf(_content.BodyLineHeight, _content.Body.Size, _content.Body.Font);

    /// <summary>Line spacing as Word counts it: 1 is normal for the font.</summary>
    private static double LineOf(double height, double size, string font)
    {
        var lines = height / (size * FontNames.LineRatio(font));
        return Math.Abs(lines - 1) < 0.04 ? 1 : Math.Round(Math.Clamp(lines, 0.55, 4), 2);
    }

    private W.Paragraph ParagraphOf(Paragraph p, bool inCell = false)
    {
        var properties = new ParagraphProperties();
        if (p.Heading > 0)
        {
            properties.AppendChild(new ParagraphStyleId { Val = "Heading" + Text(p.Heading) });
        }
        else if (p.ListId > 0)
        {
            properties.AppendChild(new ParagraphStyleId { Val = "ListParagraph" });
        }

        if (p.ListId > 0)
        {
            properties.AppendChild(new NumberingProperties(new NumberingLevelReference { Val = p.ListLevel }, new NumberingId { Val = p.ListId }));
        }

        if (p.Shade is { } shade)
        {
            properties.AppendChild(new Shading { Val = ShadingPatternValues.Clear, Color = "auto", Fill = Color(shade) });
        }

        if (p.Tabs.Count > 0)
        {
            var tabs = new Tabs();
            foreach (var tab in p.Tabs.Where(t => t.Position is > 0 and < 1500).DistinctBy(t => Twips(t.Position)).OrderBy(t => t.Position).Take(60))
            {
                var stop = new W.TabStop { Val = tab.AtEnd ? TabStopValues.Right : TabStopValues.Left, Position = Twips(tab.Position) };
                if (tab.Dots)
                {
                    stop.Leader = TabStopLeaderCharValues.Dot;
                }

                tabs.AppendChild(stop);
            }

            if (tabs.HasChildren)
            {
                properties.AppendChild(tabs);
            }
        }

        if (p.Rtl)
        {
            properties.AppendChild(new BiDi());
        }

        var font = p.Runs.Count > 0 ? p.Runs[0].Style.Font : _content.Body.Font;
        var line = LineOf(p.LineHeight, p.Size, font);
        var spacing = new SpacingBetweenLines();
        if (p.Before > 0 && !inCell)
        {
            spacing.Before = Text(Twips(p.Before));
        }

        if (p.After > 0 && !inCell)
        {
            spacing.After = Text(Twips(p.After));
        }

        if (Math.Abs(line - (inCell ? 1 : BaseLine(p.Heading))) > 0.04 || inCell)
        {
            spacing.Line = Text((int)Math.Round((inCell ? Math.Min(line, 1.2) : line) * 240));
            spacing.LineRule = LineSpacingRuleValues.Auto;
        }

        if (spacing.HasAttributes)
        {
            properties.AppendChild(spacing);
        }

        AddIndent(properties, p);
        if (p.Align != Align.Start)
        {
            // In right-to-left paragraphs Word reads "right" as the end of the line, which is on the left.
            properties.AppendChild(new Justification { Val = p.Align switch { Align.Center => JustificationValues.Center, Align.End => JustificationValues.Right, _ => JustificationValues.Both } });
        }

        var result = new W.Paragraph();
        if (properties.HasChildren)
        {
            result.AppendChild(properties);
        }

        AddRuns(result, p.Runs, Base(p.Heading), p.Rtl);
        return result;
    }

    private void AddIndent(ParagraphProperties properties, Paragraph p)
    {
        var (indent, first) = (Math.Clamp(p.Indent, -100, 1000), Math.Clamp(p.FirstLine, -300, 300));
        if (p.Align is Align.Center or Align.End || (p.ListId > 0 && _levels.TryGetValue((p.ListId, p.ListLevel), out var level) && Math.Abs(level.Indent - indent) < 2.5))
        {
            return;
        }

        if (indent == 0 && first == 0)
        {
            return;
        }

        var result = new Indentation { Left = Text(Twips(indent)) };
        if (first > 0)
        {
            result.FirstLine = Text(Twips(first));
        }
        else if (first < 0)
        {
            result.Hanging = Text(Twips(-first));
        }

        properties.AppendChild(result);
    }

    private void AddRuns(OpenXmlCompositeElement parent, List<TextRun> runs, TextStyle basis, bool rtl)
    {
        Hyperlink? link = null;
        string? address = null;
        for (var i = 0; i < runs.Count; i++)
        {
            var run = runs[i];
            if (run.Style.Link != address)
            {
                address = run.Style.Link;
                link = address is null ? null : new Hyperlink { Id = LinkId(address), History = true };
                if (link is not null)
                {
                    parent.AppendChild(link);
                }
            }

            OpenXmlCompositeElement target = link is null ? parent : link;
            if (run.Field != Field.None)
            {
                target.AppendChild(new SimpleField(new Run(RunStyle(run.Style, basis, run.Text, false), new W.Text(run.Text))) { Instruction = run.Field == Field.Page ? " PAGE " : " NUMPAGES " });
                continue;
            }

            if (run.Note is { } note)
            {
                target.AppendChild(NoteMark(run, note));
                continue;
            }

            foreach (var (text, right) in Directions(run.Text, rtl))
            {
                var made = new Run();
                if (RunStyle(run.Style, basis, text, right) is { HasChildren: true } style)
                {
                    made.AppendChild(style);
                }

                var from = 0;
                for (var k = 0; k <= text.Length; k++)
                {
                    if (k < text.Length && text[k] is not ('\t' or '\n'))
                    {
                        continue;
                    }

                    if (k > from)
                    {
                        made.AppendChild(new W.Text(text[from..k]) { Space = SpaceProcessingModeValues.Preserve });
                    }

                    if (k < text.Length)
                    {
                        made.AppendChild(text[k] == '\t' ? new TabChar() : (OpenXmlElement)new Break());
                    }

                    from = k + 1;
                }

                target.AppendChild(made);
            }
        }
    }

    /// <summary>Word numbers footnotes itself; one that is out of order keeps the mark that was printed.</summary>
    private Run NoteMark(TextRun run, Paragraph note)
    {
        if (_notes is null)
        {
            _notes = _main.AddNewPart<FootnotesPart>().Footnotes = new Footnotes(
                new Footnote(new W.Paragraph(new Run(new SeparatorMark()))) { Type = FootnoteEndnoteValues.Separator, Id = -1 },
                new Footnote(new W.Paragraph(new Run(new ContinuationSeparatorMark()))) { Type = FootnoteEndnoteValues.ContinuationSeparator, Id = 0 });
        }

        var own = run.Text.Trim();
        var counted = own == Text(_noteNumber + 1);
        _noteNumber += counted ? 1 : 0;
        var id = ++_noteId;
        RunProperties Raised() => new(new RunStyle { Val = "FootnoteReference" });

        var paragraph = new W.Paragraph(new ParagraphProperties(new ParagraphStyleId { Val = "FootnoteText" }));
        if (note.Rtl)
        {
            paragraph.ParagraphProperties!.AppendChild(new BiDi());
        }

        paragraph.AppendChild(new Run(Raised(), counted ? new FootnoteReferenceMark() : new W.Text(own)));
        paragraph.AppendChild(new Run(new W.Text(" ") { Space = SpaceProcessingModeValues.Preserve }));
        AddRuns(paragraph, note.Runs.ConvertAll(r => r with { Note = null, Style = r.Style with { Link = null } }), _content.Body, note.Rtl);
        _notes.AppendChild(new Footnote(paragraph) { Id = id });

        var mark = new Run(Raised(), new FootnoteReference { Id = id, CustomMarkFollows = counted ? null : true });
        if (!counted)
        {
            mark.AppendChild(new W.Text(own));
        }

        return mark;
    }

    private string LinkId(string address)
    {
        if (!_links.TryGetValue(address, out var id))
        {
            _links[address] = id = _main.AddHyperlinkRelationship(new Uri(address), true).Id;
        }

        return id;
    }

    /// <summary>Word wants to be told which pieces are written from right to left.</summary>
    internal static IEnumerable<(string Text, bool Rtl)> Directions(string text, bool paragraph)
    {
        var from = 0;
        var current = paragraph;
        var known = false;
        var split = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            var strong = TextOrder.IsRtl(c) ? true : char.IsLetter(c) ? false : (bool?)null;
            if (strong is not { } direction)
            {
                continue;
            }

            if (known && direction != current)
            {
                // Spaces between the two go with the direction of the paragraph.
                var at = direction == paragraph ? split : i;
                yield return (text[from..at], current);
                from = at;
            }
            else if (!known && direction != paragraph && i > 0)
            {
                yield return (text[..i], paragraph);
                from = i;
            }

            (current, known, split) = (direction, true, i + 1);
        }

        if (known && current != paragraph && split < text.Length)
        {
            yield return (text[from..split], current);
            yield return (text[split..], paragraph);
        }
        else if (from < text.Length)
        {
            yield return (text[from..], known ? current : paragraph);
        }
    }

    private static RunProperties RunStyle(TextStyle style, TextStyle basis, string text, bool rtl)
    {
        var result = new RunProperties();
        var asian = text.Any(TextOrder.IsEastAsian);
        if (style.Font != basis.Font || asian)
        {
            var fonts = new RunFonts { Ascii = style.Font, HighAnsi = style.Font, ComplexScript = style.Font };
            if (asian)
            {
                (fonts.EastAsia, fonts.Hint) = (style.Font, FontTypeHintValues.EastAsia);
            }

            result.AppendChild(fonts);
        }

        if (style.Bold != basis.Bold)
        {
            result.AppendChild(new Bold { Val = style.Bold ? null : false });
            result.AppendChild(new BoldComplexScript { Val = style.Bold ? null : false });
        }

        if (style.Italic != basis.Italic)
        {
            result.AppendChild(new Italic { Val = style.Italic ? null : false });
            result.AppendChild(new ItalicComplexScript { Val = style.Italic ? null : false });
        }

        if (style.Strike)
        {
            result.AppendChild(new Strike());
        }

        if (style.Color != basis.Color)
        {
            result.AppendChild(new Color { Val = style.Color is { } c ? Color(c) : "auto" });
        }

        if (Math.Abs(style.Size - basis.Size) > 0.2)
        {
            var half = Text(Math.Clamp((int)Math.Round(style.Size * 2), 2, 3276));
            result.AppendChild(new FontSize { Val = half });
            result.AppendChild(new FontSizeComplexScript { Val = half });
        }

        if (style.Underline)
        {
            result.AppendChild(new Underline { Val = UnderlineValues.Single });
        }

        if (style.Script != 0)
        {
            result.AppendChild(new VerticalTextAlignment { Val = style.Script > 0 ? VerticalPositionValues.Superscript : VerticalPositionValues.Subscript });
        }

        if (rtl)
        {
            result.AppendChild(new RightToLeftText());
            result.AppendChild(new Languages { Bidi = TextOrder.IsUrdu(text) ? "ur-PK" : text.Any(c => c is >= '\u0590' and <= '\u05FF') ? "he-IL" : "ar-SA" });
        }
        else if (asian)
        {
            result.AppendChild(new Languages { EastAsia = TextOrder.CultureOf(text) });
        }

        return result;
    }

    private IEnumerable<OpenXmlElement> EdgeParagraphs(Paragraph source, string style)
    {
        var properties = new ParagraphProperties(new ParagraphStyleId { Val = style });
        if (source.Rtl)
        {
            properties.AppendChild(new BiDi());
        }

        if (source.Align != Align.Start)
        {
            properties.AppendChild(new Justification { Val = source.Align == Align.Center ? JustificationValues.Center : JustificationValues.Right });
        }

        var paragraph = new W.Paragraph(properties);

        // Links would need their own list in this part of the file.
        AddRuns(paragraph, source.Runs.ConvertAll(r => r with { Style = r.Style with { Link = null } }), _content.Body, source.Rtl);
        return [paragraph];
    }

    // ---- Tables ----

    private W.Table TableOf(Table table, double left, double right)
    {
        var total = table.Widths.Sum();
        var padding = Math.Clamp(table.Padding - 0.5, 0, 6);
        var properties = new TableProperties();
        if (table.Grid)
        {
            properties.AppendChild(new TableStyle { Val = "TableGrid" });
        }

        if (table.Rtl)
        {
            properties.AppendChild(new BiDiVisual());
        }

        properties.AppendChild(new TableWidth { Width = Text(Twips(total)), Type = TableWidthUnitValues.Dxa });
        var (before, after) = (table.Box.Left - left, right - table.Box.Right);
        if (Math.Abs(before - after) < 6 && before > 10)
        {
            properties.AppendChild(new TableJustification { Val = TableRowAlignmentValues.Center });
        }
        else
        {
            var indent = table.Rtl ? after : before;
            if (Math.Abs(indent) > 1)
            {
                properties.AppendChild(new TableIndentation { Width = Twips(Math.Clamp(indent, -100, 1000)), Type = TableWidthUnitValues.Dxa });
            }
        }

        properties.AppendChild(new TableLayout { Type = TableLayoutValues.Fixed });
        properties.AppendChild(new TableCellMarginDefault(
            new TableCellLeftMargin { Width = (short)Twips(padding), Type = TableWidthValues.Dxa },
            new TableCellRightMargin { Width = (short)Twips(padding), Type = TableWidthValues.Dxa }));
        properties.AppendChild(new TableLook { Val = "04A0", FirstRow = table.HeaderRows > 0, FirstColumn = false, NoVerticalBand = true });

        var result = new W.Table(properties, new TableGrid(table.Widths.Select(w => new GridColumn { Width = Text(Twips(w)) })));
        for (var r = 0; r < table.Rows.Count; r++)
        {
            var row = table.Rows[r];
            var rowProperties = new TableRowProperties(new CantSplit());
            if (row.Height > 4)
            {
                rowProperties.AppendChild(new TableRowHeight { Val = (uint)Twips(Math.Min(row.Height, 1500)), HeightType = HeightRuleValues.AtLeast });
            }

            if (r < table.HeaderRows)
            {
                rowProperties.AppendChild(new TableHeader());
            }

            var made = new W.TableRow(rowProperties);
            foreach (var cell in row.Cells)
            {
                made.AppendChild(CellOf(table, row, cell, r == table.Rows.Count - 1));
            }

            result.AppendChild(made);
        }

        return result;
    }

    private W.TableCell CellOf(Table table, TableRow row, TableCell cell, bool last)
    {
        var properties = new TableCellProperties(new TableCellWidth { Width = Text(Twips(table.Widths.Skip(cell.Column).Take(cell.ColumnSpan).Sum())), Type = TableWidthUnitValues.Dxa });
        if (cell.ColumnSpan > 1)
        {
            properties.AppendChild(new GridSpan { Val = cell.ColumnSpan });
        }

        if (cell.RowSpan != 1)
        {
            properties.AppendChild(new VerticalMerge { Val = cell.RowSpan == 0 ? MergedCellValues.Continue : MergedCellValues.Restart });
        }

        if (row.LineAbove || (last && table.LineBelow))
        {
            var borders = new TableCellBorders();
            if (row.LineAbove)
            {
                borders.AppendChild(new TopBorder { Val = BorderValues.Single, Size = 6, Color = "auto" });
            }

            if (last && table.LineBelow)
            {
                borders.AppendChild(new BottomBorder { Val = BorderValues.Single, Size = 6, Color = "auto" });
            }

            properties.AppendChild(borders);
        }

        if (cell.Fill is { } fill)
        {
            properties.AppendChild(new Shading { Val = ShadingPatternValues.Clear, Color = "auto", Fill = Color(fill) });
        }

        if (cell.Middle)
        {
            properties.AppendChild(new TableCellVerticalAlignment { Val = TableVerticalAlignmentValues.Center });
        }

        var result = new W.TableCell(properties);
        foreach (var paragraph in cell.Content)
        {
            result.AppendChild(ParagraphOf(paragraph, inCell: true));
        }

        if (cell.Content.Count == 0)
        {
            result.AppendChild(new W.Paragraph(new ParagraphProperties(new SpacingBetweenLines { Line = "240", LineRule = LineSpacingRuleValues.Auto })));
        }

        return result;
    }

    // ---- Pictures ----

    private W.Paragraph PictureParagraph(Picture picture, double width)
    {
        var properties = new ParagraphProperties();
        if (picture.WholePage)
        {
            var page = Small();
            Attach(page, [picture]);
            return page;
        }

        properties.AppendChild(new SpacingBetweenLines { Before = Text(Twips(picture.Before)), Line = "240", LineRule = LineSpacingRuleValues.Auto });
        if (picture.Indent > 1)
        {
            properties.AppendChild(new Indentation { Left = Text(Twips(picture.Indent)) });
        }

        if (picture.Align != Align.Start)
        {
            properties.AppendChild(new Justification { Val = picture.Align == Align.Center ? JustificationValues.Center : JustificationValues.Right });
        }

        var result = new W.Paragraph(properties);
        if (picture.Data is { Length: > 0 })
        {
            var scale = Math.Min(1, (width + 2) / Math.Max(1, picture.Box.Width));
            var (cx, cy) = (Emu(picture.Box.Width * scale), Emu(picture.Box.Height * scale));
            var id = ++_drawing;
            result.AppendChild(new Run(new Drawing(new Wp.Inline(
                new Wp.Extent { Cx = cx, Cy = cy },
                new Wp.DocProperties { Id = id, Name = "Picture " + id.ToString(CultureInfo.InvariantCulture) },
                Graphic(picture, id, cx, cy)) { DistanceFromTop = 0, DistanceFromBottom = 0, DistanceFromLeft = 0, DistanceFromRight = 0 })));
        }

        return result;
    }

    private static long Emu(double points) => Math.Max(1, (long)Math.Round(points * 12700));

    /// <summary>Hangs pictures on a paragraph at their place on the page: scans, and pictures that lie under text.</summary>
    private void Attach(W.Paragraph paragraph, List<Picture> pictures)
    {
        foreach (var picture in pictures)
        {
            if (picture.Data is not { Length: > 0 })
            {
                continue;
            }

            var id = ++_drawing;
            var (cx, cy) = (Emu(picture.Box.Width), Emu(picture.Box.Height));
            var anchor = new Wp.Anchor(
                new Wp.SimplePosition { X = 0, Y = 0 },
                new Wp.HorizontalPosition(new Wp.PositionOffset(((long)(picture.Box.Left * 12700)).ToString(CultureInfo.InvariantCulture))) { RelativeFrom = Wp.HorizontalRelativePositionValues.Page },
                new Wp.VerticalPosition(new Wp.PositionOffset(((long)(picture.Box.Top * 12700)).ToString(CultureInfo.InvariantCulture))) { RelativeFrom = Wp.VerticalRelativePositionValues.Page },
                new Wp.Extent { Cx = cx, Cy = cy },
                new Wp.WrapNone(),
                new Wp.DocProperties { Id = id, Name = "Picture " + id.ToString(CultureInfo.InvariantCulture) },
                Graphic(picture, id, cx, cy))
            {
                DistanceFromTop = 0, DistanceFromBottom = 0, DistanceFromLeft = 0, DistanceFromRight = 0, SimplePos = false, RelativeHeight = id, BehindDoc = picture.Behind, Locked = false, LayoutInCell = true, AllowOverlap = true,
            };
            paragraph.AppendChild(new Run(new Drawing(anchor)));
        }
    }

    private A.Graphic Graphic(Picture picture, uint id, long cx, long cy)
    {
        var part = _main.AddImagePart(picture.Kind == "jpg" ? ImagePartType.Jpeg : ImagePartType.Png);
        using (var stream = new MemoryStream(picture.Data!, writable: false))
        {
            part.FeedData(stream);
        }

        return new A.Graphic(new A.GraphicData(new Pic.Picture(
            new Pic.NonVisualPictureProperties(new Pic.NonVisualDrawingProperties { Id = id, Name = "Picture " + id.ToString(CultureInfo.InvariantCulture) }, new Pic.NonVisualPictureDrawingProperties()),
            new Pic.BlipFill(new A.Blip { Embed = _main.GetIdOfPart(part) }, new A.Stretch(new A.FillRectangle())),
            new Pic.ShapeProperties(new A.Transform2D(new A.Offset { X = 0, Y = 0 }, new A.Extents { Cx = cx, Cy = cy }), new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle })))
        { Uri = "http://schemas.openxmlformats.org/drawingml/2006/picture" });
    }

    // ---- Styles and lists ----

    private void FindStyles()
    {
        foreach (var group in _content.Blocks.OfType<Paragraph>().Where(p => p.Heading > 0).GroupBy(p => p.Heading))
        {
            // The look that most headings of this level share.
            var style = group.SelectMany(p => p.Runs).Where(r => !string.IsNullOrWhiteSpace(r.Text)).GroupBy(r => r.Style with { Underline = false, Strike = false, Script = 0, Link = null }).MaxBy(g => g.Sum(r => r.Text.Length))!.Key;
            var lines = group.Where(p => p.Lines > 1).Select(p => LineOf(p.LineHeight, p.Size, style.Font)).DefaultIfEmpty(1).First();
            _headings[group.Key] = (style, lines);
        }
    }

    private void WriteStyles()
    {
        var body = _content.Body;
        var styles = new Styles(
            new DocDefaults(
                new RunPropertiesDefault(new RunPropertiesBaseStyle(
                    new RunFonts { Ascii = body.Font, HighAnsi = body.Font, EastAsia = body.Font, ComplexScript = body.Font },
                    new FontSize { Val = Text((int)Math.Round(body.Size * 2)) },
                    new FontSizeComplexScript { Val = Text((int)Math.Round(body.Size * 2)) })),
                new ParagraphPropertiesDefault()),
            new Style(new StyleName { Val = "Normal" }, new PrimaryStyle(), new StyleParagraphProperties(new SpacingBetweenLines { Before = "0", After = "0", Line = Text((int)Math.Round(BaseLine(0) * 240)), LineRule = LineSpacingRuleValues.Auto })) { Type = StyleValues.Paragraph, StyleId = "Normal", Default = true });
        for (var level = 1; level <= 6; level++)
        {
            var (style, line) = _headings.TryGetValue(level, out var found) ? found : (body with { Bold = true, Size = Math.Max(body.Size, body.Size + (2 * (4 - level))) }, 1);
            var run = new StyleRunProperties(new RunFonts { Ascii = style.Font, HighAnsi = style.Font, EastAsia = style.Font, ComplexScript = style.Font });
            if (style.Bold)
            {
                run.AppendChild(new Bold());
                run.AppendChild(new BoldComplexScript());
            }

            if (style.Italic)
            {
                run.AppendChild(new Italic());
                run.AppendChild(new ItalicComplexScript());
            }

            if (style.Color is { } color)
            {
                run.AppendChild(new Color { Val = Color(color) });
            }

            run.AppendChild(new FontSize { Val = Text((int)Math.Round(style.Size * 2)) });
            run.AppendChild(new FontSizeComplexScript { Val = Text((int)Math.Round(style.Size * 2)) });
            styles.AppendChild(new Style(
                new StyleName { Val = "heading " + Text(level) }, new BasedOn { Val = "Normal" }, new NextParagraphStyle { Val = "Normal" }, new UIPriority { Val = 9 }, new PrimaryStyle(),
                new StyleParagraphProperties(new KeepNext(), new KeepLines(), new SpacingBetweenLines { Line = Text((int)Math.Round(line * 240)), LineRule = LineSpacingRuleValues.Auto }, new OutlineLevel { Val = level - 1 }),
                run)
            { Type = StyleValues.Paragraph, StyleId = "Heading" + Text(level) });
        }

        styles.Append(
            new Style(new StyleName { Val = "List Paragraph" }, new BasedOn { Val = "Normal" }, new UIPriority { Val = 34 }, new PrimaryStyle()) { Type = StyleValues.Paragraph, StyleId = "ListParagraph" },
            new Style(new StyleName { Val = "header" }, new BasedOn { Val = "Normal" }, new UIPriority { Val = 99 }) { Type = StyleValues.Paragraph, StyleId = "Header" },
            new Style(new StyleName { Val = "footer" }, new BasedOn { Val = "Normal" }, new UIPriority { Val = 99 }) { Type = StyleValues.Paragraph, StyleId = "Footer" },
            new Style(new StyleName { Val = "footnote text" }, new BasedOn { Val = "Normal" }, new UIPriority { Val = 99 }) { Type = StyleValues.Paragraph, StyleId = "FootnoteText" },
            new Style(new StyleName { Val = "footnote reference" }, new UIPriority { Val = 99 }, new StyleRunProperties(new VerticalTextAlignment { Val = VerticalPositionValues.Superscript })) { Type = StyleValues.Character, StyleId = "FootnoteReference" },
            new Style(new StyleName { Val = "Normal Table" }, new UIPriority { Val = 99 }, new SemiHidden(), new UnhideWhenUsed(), new StyleTableProperties(
                new TableIndentation { Width = 0, Type = TableWidthUnitValues.Dxa },
                new TableCellMarginDefault(new TopMargin { Width = "0", Type = TableWidthUnitValues.Dxa }, new TableCellLeftMargin { Width = 108, Type = TableWidthValues.Dxa }, new BottomMargin { Width = "0", Type = TableWidthUnitValues.Dxa }, new TableCellRightMargin { Width = 108, Type = TableWidthValues.Dxa }))) { Type = StyleValues.Table, StyleId = "TableNormal", Default = true },
            new Style(new StyleName { Val = "Table Grid" }, new BasedOn { Val = "TableNormal" }, new UIPriority { Val = 39 }, new StyleTableProperties(new TableBorders(
                new TopBorder { Val = BorderValues.Single, Size = 4, Color = "auto" }, new LeftBorder { Val = BorderValues.Single, Size = 4, Color = "auto" }, new BottomBorder { Val = BorderValues.Single, Size = 4, Color = "auto" }, new RightBorder { Val = BorderValues.Single, Size = 4, Color = "auto" },
                new InsideHorizontalBorder { Val = BorderValues.Single, Size = 4, Color = "auto" }, new InsideVerticalBorder { Val = BorderValues.Single, Size = 4, Color = "auto" }))) { Type = StyleValues.Table, StyleId = "TableGrid" });
        _main.AddNewPart<StyleDefinitionsPart>().Styles = styles;
    }

    private void WriteLists()
    {
        var points = _content.Blocks.OfType<Paragraph>().Concat(_content.Tables.SelectMany(t => t.Rows).SelectMany(r => r.Cells).SelectMany(c => c.Content)).Where(p => p.ListId > 0).GroupBy(p => p.ListId).OrderBy(g => g.Key).ToList();
        if (points.Count == 0)
        {
            return;
        }

        var numbering = new Numbering();
        var instances = new List<NumberingInstance>();
        foreach (var list in points)
        {
            var shape = new AbstractNum(new MultiLevelType { Val = MultiLevelValues.HybridMultilevel }) { AbstractNumberId = list.Key };
            foreach (var level in list.GroupBy(p => p.ListLevel).OrderBy(g => g.Key))
            {
                var first = level.First();
                var marker = first.Marker!;
                _levels[(list.Key, level.Key)] = (first.Indent, first.FirstLine);
                var made = new Level(
                    new StartNumberingValue { Val = marker.Ordered ? marker.Number : 1 },
                    new NumberingFormat
                    {
                        Val = marker.Kind switch
                        {
                            '1' => NumberFormatValues.Decimal,
                            'a' => NumberFormatValues.LowerLetter,
                            'A' => NumberFormatValues.UpperLetter,
                            'i' => NumberFormatValues.LowerRoman,
                            'I' => NumberFormatValues.UpperRoman,
                            _ => NumberFormatValues.Bullet,
                        },
                    },
                    new LevelText { Val = marker.Ordered ? marker.Pattern.Replace("%", "%" + Text(level.Key + 1), StringComparison.Ordinal) : marker.Text },
                    new LevelJustification { Val = LevelJustificationValues.Left },
                    new PreviousParagraphProperties(new Indentation { Left = Text(Twips(Math.Max(0, first.Indent))), Hanging = Text(Twips(Math.Clamp(-first.FirstLine, 0, 200))) }))
                { LevelIndex = level.Key };
                var look = new NumberingSymbolRunProperties();
                if (!marker.Ordered)
                {
                    look.AppendChild(new RunFonts { Ascii = "Arial", HighAnsi = "Arial", ComplexScript = "Arial", Hint = FontTypeHintValues.Default });
                }

                if (marker.Ordered && marker.Style.Bold)
                {
                    look.AppendChild(new Bold());
                }

                if (marker.Style.Color is { } color)
                {
                    look.AppendChild(new Color { Val = Color(color) });
                }

                if (look.HasChildren)
                {
                    made.AppendChild(look);
                }

                shape.AppendChild(made);
            }

            numbering.AppendChild(shape);
            instances.Add(new NumberingInstance(new AbstractNumId { Val = list.Key }) { NumberID = list.Key });
        }

        // The schema wants every definition before the first list that uses one.
        numbering.Append(instances);
        _main.AddNewPart<NumberingDefinitionsPart>().Numbering = numbering;
    }
}
