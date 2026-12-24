using System.Globalization;
using System.Text;

namespace ConvertUltimator.Core.Converters.Documents.Pdf;

/// <summary>Writes the same content as plain text, a web page, Markdown or rich text.</summary>
internal static class TextWriters
{
    private static readonly UTF8Encoding Utf8 = new(false);

    private static void Save(StringBuilder text, string path)
    {
        using var file = new StreamWriter(path, false, Utf8);
        foreach (var part in text.GetChunks())
        {
            file.Write(part.Span);
        }
    }

    // ---- Plain text ----

    public static void WriteText(PdfContent content, string path, CancellationToken ct)
    {
        var text = new StringBuilder();
        Paragraph? last = null;
        foreach (var block in content.Blocks)
        {
            ct.ThrowIfCancellationRequested();
            switch (block)
            {
                case Paragraph p:
                    if (text.Length > 0 && !(p.ListId > 0 && last?.ListId == p.ListId))
                    {
                        text.AppendLine();
                    }

                    text.Append(' ', p.ListId > 0 ? 2 * p.ListLevel : 0);
                    if (p.Marker is { } marker)
                    {
                        text.Append(marker.Text).Append(' ');
                    }

                    text.AppendLine(string.Concat(p.Runs.Select(r => r.Note is null ? r.Text : $"[{r.Text.Trim()}]")).Trim(' '));
                    last = p;
                    break;
                case Table table:
                    if (text.Length > 0)
                    {
                        text.AppendLine();
                    }

                    foreach (var row in table.Rows)
                    {
                        text.AppendLine(string.Join('\t', row.Cells.Select(c => c.Text.Replace('\n', ' ').Replace('\t', ' '))).TrimEnd('\t'));
                    }

                    last = null;
                    break;
            }
        }

        foreach (var run in content.Notes)
        {
            text.AppendLine().Append(CultureInfo.InvariantCulture, $"[{run.Text.Trim()}] ").AppendLine(run.Note!.Text.Trim(' '));
        }

        Save(text, path);
    }

    // ---- HTML ----

    /// <summary>Only what has a meaning in HTML is replaced, so letters of all languages stay readable in the source.</summary>
    private static string Safe(string text) => text.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal).Replace(">", "&gt;", StringComparison.Ordinal).Replace("\"", "&quot;", StringComparison.Ordinal);

    public static void WriteHtml(PdfContent content, string path, bool metadata, CancellationToken ct)
    {
        var body = content.Body;
        var html = new StringBuilder();
        var title = metadata ? content.Title : null;
        title ??= content.Blocks.OfType<Paragraph>().FirstOrDefault(p => p.Heading > 0)?.Text ?? "Document";
        html.Append("<!DOCTYPE html>\n<html>\n<head>\n<meta charset=\"utf-8\">\n<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">\n<title>").Append(Safe(title)).Append("</title>\n<style>\n")
            .Append("body{max-width:50rem;margin:2rem auto;padding:0 1rem;line-height:1.5;font-size:").Append(body.Size.Invariant()).Append("pt;font-family:").Append(FontStack(body.Font)).Append("}\n")
            .Append("table{border-collapse:collapse;margin:1rem 0}\ntd,th{padding:.25rem .6rem;vertical-align:top;text-align:start}\ntable.grid td,table.grid th{border:1px solid #888}\nimg{max-width:100%;height:auto}\ntd p,th p{margin:0}\n</style>\n</head>\n<body>\n");
        var open = new Stack<(string Tag, int Id)>();
        void Close(int depth)
        {
            while (open.Count > depth)
            {
                html.Append("</li>\n</").Append(open.Pop().Tag).Append(">\n");
            }
        }

        foreach (var block in content.Blocks)
        {
            ct.ThrowIfCancellationRequested();
            if (block is Paragraph { ListId: > 0, Marker: { } marker } point)
            {
                if (open.Count > 0 && open.Peek().Id != point.ListId)
                {
                    Close(0);
                }

                Close(point.ListLevel + 1);
                if (open.Count == point.ListLevel + 1)
                {
                    html.Append("</li>\n");
                }

                while (open.Count < point.ListLevel + 1)
                {
                    var tag = marker.Ordered ? "ol" : "ul";
                    html.Append('<').Append(tag);
                    if (marker.Ordered)
                    {
                        html.Append(marker.Kind == '1' ? string.Empty : $" type=\"{marker.Kind}\"").Append(marker.Number == 1 ? string.Empty : $" start=\"{marker.Number.ToString(CultureInfo.InvariantCulture)}\"");
                    }

                    html.Append(point.Rtl ? " dir=\"rtl\">\n" : ">\n");
                    open.Push((tag, point.ListId));
                    if (open.Count < point.ListLevel + 1)
                    {
                        html.Append("<li>");
                    }
                }

                html.Append("<li>");
                AddHtml(html, point.Runs, body);
                continue;
            }

            Close(0);
            switch (block)
            {
                case Paragraph p:
                    AddParagraph(html, p, body, p.Heading > 0 ? "h" + p.Heading.ToString(CultureInfo.InvariantCulture) : "p");
                    html.Append('\n');
                    break;
                case Table table:
                    html.Append("<table").Append(table.Grid ? " class=\"grid\"" : string.Empty).Append(table.Rtl ? " dir=\"rtl\">\n" : ">\n");
                    for (var r = 0; r < table.Rows.Count; r++)
                    {
                        html.Append("<tr>");
                        foreach (var cell in table.Rows[r].Cells.Where(c => c.RowSpan > 0))
                        {
                            var tag = r < table.HeaderRows ? "th" : "td";
                            html.Append('<').Append(tag);
                            if (cell.ColumnSpan > 1)
                            {
                                html.Append(CultureInfo.InvariantCulture, $" colspan=\"{cell.ColumnSpan}\"");
                            }

                            if (cell.RowSpan > 1)
                            {
                                html.Append(CultureInfo.InvariantCulture, $" rowspan=\"{cell.RowSpan}\"");
                            }

                            var style = (cell.Fill is { } fill ? $"background:#{fill:x6};" : string.Empty) + (cell.Content.Count > 0 && cell.Content[0].Align is Align.Center or Align.End ? cell.Content[0].Align == Align.Center ? "text-align:center" : "text-align:end" : string.Empty);
                            html.Append(style.Length > 0 ? $" style=\"{style}\">" : ">");
                            for (var i = 0; i < cell.Content.Count; i++)
                            {
                                if (i > 0)
                                {
                                    html.Append("<br>");
                                }

                                if (cell.Content[i].Marker is { } bullet)
                                {
                                    html.Append(Safe(bullet.Text)).Append(' ');
                                }

                                AddHtml(html, cell.Content[i].Runs, tag == "th" ? body with { Bold = true } : body);
                            }

                            html.Append("</").Append(tag).Append('>');
                        }

                        html.Append("</tr>\n");
                    }

                    html.Append("</table>\n");
                    break;
                case Picture { Data: { Length: > 0 } data } picture:
                    html.Append("<p><img alt=\"\" style=\"width:").Append((picture.Box.Width * 96 / 72).Invariant("0")).Append("px\" src=\"data:image/").Append(picture.Kind == "jpg" ? "jpeg" : "png").Append(";base64,").Append(Convert.ToBase64String(data)).Append("\"></p>\n");
                    break;
            }
        }

        Close(0);
        var notes = content.Notes.ToList();
        if (notes.Count > 0)
        {
            html.Append("<hr>\n");
        }

        foreach (var run in notes)
        {
            html.Append("<p><small><sup>").Append(Safe(run.Text.Trim())).Append("</sup> ");
            AddHtml(html, run.Note!.Runs, body with { Size = run.Note.Size });
            html.Append("</small></p>\n");
        }

        html.Append("</body>\n</html>\n");
        Save(html, path);
    }

    private static string FontStack(string font) => $"\"{font}\"," + (FontNames.IsMono(font) ? "monospace" : font is "Times New Roman" or "Georgia" or "Cambria" || font.Contains("Serif", StringComparison.OrdinalIgnoreCase) ? "serif" : "sans-serif");

    private static void AddParagraph(StringBuilder html, Paragraph p, TextStyle body, string tag)
    {
        html.Append('<').Append(tag);
        if (p.Rtl)
        {
            html.Append(" dir=\"rtl\"");
        }

        var style = p.Align switch { Align.Center => "text-align:center;", Align.End => "text-align:end;", Align.Justify => "text-align:justify;", _ => string.Empty };
        if (p.Shade is { } shade)
        {
            style += $"background:#{shade:x6};";
        }

        if (style.Length > 0)
        {
            html.Append(" style=\"").Append(style).Append('"');
        }

        html.Append('>');
        if (p.Marker is { } marker)
        {
            html.Append(Safe(marker.Text)).Append(' ');
        }

        var basis = p.Heading > 0 && p.Runs.Count > 0 ? p.Runs[0].Style with { Bold = true, Italic = false, Color = null } : body;
        AddHtml(html, p.Runs, basis);
        html.Append("</").Append(tag).Append('>');
    }

    private static void AddHtml(StringBuilder html, List<TextRun> runs, TextStyle basis)
    {
        foreach (var run in runs)
        {
            var s = run.Style;
            var css = (s.Color is { } color && color != basis.Color ? $"color:#{color:x6};" : string.Empty)
                + (Math.Abs(s.Size - basis.Size) > 0.6 ? $"font-size:{(s.Size / basis.Size).Invariant()}em;" : string.Empty)
                + (s.Font != basis.Font ? $"font-family:{FontStack(s.Font).Replace('"', '\'')};" : string.Empty);
            var tags = new List<string>();
            void Open(string tag, string more = "")
            {
                html.Append('<').Append(tag).Append(more).Append('>');
                tags.Add(tag);
            }

            if (s.Link is { } link)
            {
                Open("a", $" href=\"{Safe(link)}\"");
            }

            if (css.Length > 0)
            {
                Open("span", $" style=\"{css}\"");
            }

            if (s.Bold && !basis.Bold)
            {
                Open("strong");
            }

            if (s.Italic && !basis.Italic)
            {
                Open("em");
            }

            if (s.Underline && s.Link is null)
            {
                Open("u");
            }

            if (s.Strike)
            {
                Open("s");
            }

            if (s.Script != 0)
            {
                Open(s.Script > 0 ? "sup" : "sub");
            }

            html.Append(Safe(run.Text).Replace("\t", "&emsp;", StringComparison.Ordinal));
            for (var i = tags.Count - 1; i >= 0; i--)
            {
                html.Append("</").Append(tags[i]).Append('>');
            }
        }
    }

    // ---- Markdown ----

    public static void WriteMarkdown(PdfContent content, string path, CancellationToken ct)
    {
        var text = new StringBuilder();
        Paragraph? last = null;
        foreach (var block in content.Blocks)
        {
            ct.ThrowIfCancellationRequested();
            switch (block)
            {
                case Paragraph { ListId: > 0, Marker: { } marker } p:
                    if (text.Length > 0 && last?.ListId != p.ListId)
                    {
                        // Two lists in a row would be read as one.
                        text.Append(last is { ListId: > 0 } ? "\n<!-- -->\n\n" : "\n");
                    }

                    text.Append(' ', 4 * p.ListLevel).Append(marker.Ordered ? marker.Number.ToString(CultureInfo.InvariantCulture) + (marker.Pattern[^1] == ')' ? ") " : ". ") : "- ").Append(Marked(p.Runs, false)).Append('\n');
                    last = p;
                    break;
                case Paragraph p:
                    text.Append(text.Length > 0 ? "\n" : string.Empty).Append(p.Heading > 0 ? new string('#', p.Heading) + " " : string.Empty);
                    var start = text.Length;
                    text.Append(Marked(p.Runs, p.Heading > 0)).Append('\n');
                    if (p.Heading == 0)
                    {
                        EscapeStart(text, start);
                    }

                    last = p;
                    break;
                case Table { Rows.Count: > 0 } table:
                    text.Append(text.Length > 0 ? "\n" : string.Empty);
                    var width = table.Widths.Count;
                    if (table.HeaderRows == 0)
                    {
                        text.Append('|').Insert(text.Length, "   |", width).Append('\n').Append('|').Insert(text.Length, " --- |", width).Append('\n');
                    }

                    for (var r = 0; r < table.Rows.Count; r++)
                    {
                        text.Append('|');
                        foreach (var cell in table.Rows[r].Cells)
                        {
                            text.Append(' ').Append(string.Join("<br>", cell.Content.Select(p => (p.Marker is { } m ? m.Text + " " : string.Empty) + Marked(p.Runs, r < table.HeaderRows).Replace("|", "\\|", StringComparison.Ordinal)))).Append(" |").Insert(text.Length, "  |", cell.ColumnSpan - 1);
                        }

                        text.Append('\n');
                        if (r == 0 && table.HeaderRows > 0)
                        {
                            text.Append('|').Insert(text.Length, " --- |", width).Append('\n');
                        }
                    }

                    last = null;
                    break;
            }
        }

        foreach (var run in content.Notes)
        {
            text.Append("\n<sup>").Append(run.Text.Trim()).Append("</sup> ").Append(Marked(run.Note!.Runs, false)).Append('\n');
        }

        Save(text, path);
    }

    /// <summary>A line that only happens to start with "1." or "#" must stay text.</summary>
    private static void EscapeStart(StringBuilder text, int start)
    {
        if (start >= text.Length)
        {
            return;
        }

        if (text[start] is '#' or '-' or '+' or '>' or '=')
        {
            text.Insert(start, '\\');
            return;
        }

        var i = start;
        while (i < text.Length && i < start + 9 && char.IsAsciiDigit(text[i]))
        {
            i++;
        }

        if (i > start && i < text.Length && text[i] is '.' or ')')
        {
            text.Insert(i, '\\');
        }
    }

    private static string Marked(List<TextRun> runs, bool heading)
    {
        // Sizes and colours don't exist here, so runs that differ only in those are one.
        var parts = new List<(string Text, bool Bold, bool Italic, bool Strike, string? Link)>();
        foreach (var run in runs)
        {
            var next = (Text: run.Note is null ? run.Text.Replace('\t', ' ') : $"\u0002{run.Text.Trim()}\u0003", Bold: run.Style.Bold && !heading, run.Style.Italic, run.Style.Strike, run.Style.Link);
            if (parts.Count > 0 && parts[^1] is var p && ((p.Bold, p.Italic, p.Strike, p.Link) == (next.Bold, next.Italic, next.Strike, next.Link) || string.IsNullOrWhiteSpace(next.Text)))
            {
                parts[^1] = p with { Text = p.Text + next.Text };
            }
            else
            {
                parts.Add(next);
            }
        }

        var text = new StringBuilder();
        foreach (var (raw, bold, italic, strike, link) in parts)
        {
            // Marks only work when they touch the word, so spaces go outside.
            var core = raw.Trim();
            if (core.Length == 0)
            {
                text.Append(raw);
                continue;
            }

            var mark = (bold ? "**" : string.Empty) + (italic ? "*" : string.Empty) + (strike ? "~~" : string.Empty);
            var end = new string([.. mark.Reverse()]);
            var clean = new StringBuilder();
            foreach (var c in core)
            {
                if (c is '*' or '_' or '`' or '[' or ']' or '<' or '\\')
                {
                    clean.Append('\\');
                }

                clean.Append(c);
            }

            var lead = raw.IndexOf(core, StringComparison.Ordinal);
            text.Append(raw, 0, lead).Append(link is null ? string.Empty : "[").Append(mark).Append(clean).Append(end)
                .Append(link is null ? string.Empty : $"](<{link.Replace(">", "%3E", StringComparison.Ordinal)}>)").Append(raw, lead + core.Length, raw.Length - lead - core.Length);
        }

        // Footnote numbers, kept apart so their marks aren't escaped.
        return text.Replace("\u0002", "<sup>").Replace("\u0003", "</sup>").ToString().Trim();
    }

    // ---- Rich text ----

    public static void WriteRtf(PdfContent content, string path, bool metadata, CancellationToken ct)
    {
        var fonts = new List<string> { content.Body.Font };
        var colors = new List<int> { 0 };
        var body = new StringBuilder();
        var first = true;
        foreach (var page in content.Pages)
        {
            ct.ThrowIfCancellationRequested();
            var fresh = !first && !page.Continues;
            first = false;
            foreach (var zone in page.Zones)
            {
                for (var c = 0; c < zone.Columns.Count; c++)
                {
                    foreach (var block in zone.Columns[c])
                    {
                        if (fresh)
                        {
                            body.Append("\\page\n");
                            fresh = false;
                        }

                        AddRtf(body, block, content.Body, fonts, colors, zone.Edges[c].Left, block.Before);
                    }
                }
            }
        }

        var width = content.Pages.Count > 0 ? content.Pages[0].Width : 595;
        var height = content.Pages.Count > 0 ? content.Pages[0].Height : 842;
        var margins = content.Margins;
        var text = new StringBuilder("{\\rtf1\\ansi\\ansicpg1252\\uc1\\deff0\n{\\fonttbl");
        for (var i = 0; i < fonts.Count; i++)
        {
            text.Append(CultureInfo.InvariantCulture, $"{{\\f{i}\\fnil\\fcharset0 {fonts[i]};}}");
        }

        text.Append("}\n{\\colortbl;");
        foreach (var color in colors)
        {
            text.Append(CultureInfo.InvariantCulture, $"\\red{(color >> 16) & 255}\\green{(color >> 8) & 255}\\blue{color & 255};");
        }

        text.Append("}\n{\\stylesheet{\\s0 Normal;}");
        for (var i = 1; i <= 6; i++)
        {
            text.Append(CultureInfo.InvariantCulture, $"{{\\s{i}\\outlinelevel{i - 1} heading {i};}}");
        }

        text.Append("}\n");
        if (metadata && content.Title is { } title)
        {
            text.Append("{\\info{\\title ");
            Escape(text, title);
            text.Append("}}\n");
        }

        text.Append(CultureInfo.InvariantCulture, $"\\paperw{Twips(width)}\\paperh{Twips(height)}\\margl{Twips(margins.Left)}\\margr{Twips(margins.Right)}\\margt{Twips(margins.Top)}\\margb{Twips(margins.Bottom)}{(width > height ? "\\landscape" : string.Empty)}\n");
        text.Append(body).Append("}\n");
        using var file = new StreamWriter(path, false, Encoding.ASCII);
        foreach (var part in text.GetChunks())
        {
            file.Write(part.Span);
        }
    }

    private static int Twips(double points) => (int)Math.Round(points * 20);

    private static void AddRtf(StringBuilder rtf, Block block, TextStyle body, List<string> fonts, List<int> colors, double left, double before)
    {
        switch (block)
        {
            case Paragraph p:
                Format(rtf, p, before, false);
                Runs(rtf, p, body, fonts, colors);
                rtf.Append("\\par\n");
                break;
            case Picture { Data: { Length: > 0 } data } picture:
                rtf.Append(CultureInfo.InvariantCulture, $"\\pard\\sb{Twips(before)}{(picture.Align == Align.Center ? "\\qc" : picture.Align == Align.End ? "\\qr" : string.Empty)} {{\\pict{(picture.Kind == "jpg" ? "\\jpegblip" : "\\pngblip")}\\picwgoal{Twips(picture.Box.Width)}\\pichgoal{Twips(picture.Box.Height)}\n");
                rtf.Append(Convert.ToHexStringLower(data)).Append("}\\par\n");
                break;
            case Table table:
                foreach (var row in table.Rows)
                {
                    rtf.Append(CultureInfo.InvariantCulture, $"\\trowd{(table.Rtl ? "\\rtlrow" : string.Empty)}\\trgaph60\\trleft{Twips(table.Box.Left - left)}");
                    var at = table.Box.Left - left;
                    foreach (var cell in row.Cells)
                    {
                        at += table.Widths.Skip(cell.Column).Take(cell.ColumnSpan).Sum();
                        rtf.Append(cell.RowSpan == 0 ? "\\clvmrg" : cell.RowSpan > 1 ? "\\clvmgf" : string.Empty);
                        if (cell.Fill is { } fill)
                        {
                            rtf.Append(CultureInfo.InvariantCulture, $"\\clcbpat{Index(colors, fill) + 1}");
                        }

                        rtf.Append(table.Grid ? "\\clbrdrt\\brdrs\\brdrw10\\clbrdrl\\brdrs\\brdrw10\\clbrdrb\\brdrs\\brdrw10\\clbrdrr\\brdrs\\brdrw10" : string.Empty).Append(CultureInfo.InvariantCulture, $"\\cellx{Twips(at)}");
                    }

                    rtf.Append('\n');
                    foreach (var cell in row.Cells)
                    {
                        if (cell.Content.Count == 0)
                        {
                            rtf.Append("\\pard\\intbl ");
                        }

                        for (var i = 0; i < cell.Content.Count; i++)
                        {
                            Format(rtf, cell.Content[i], 0, true);
                            Runs(rtf, cell.Content[i], body, fonts, colors);
                            rtf.Append(i < cell.Content.Count - 1 ? "\\par\n" : string.Empty);
                        }

                        rtf.Append("\\cell\n");
                    }

                    rtf.Append("\\row\n");
                }

                rtf.Append("\\pard\\fs2\\par\n");
                break;
        }
    }

    private static int Index<T>(List<T> list, T value)
    {
        var at = list.IndexOf(value);
        if (at < 0)
        {
            list.Add(value);
            at = list.Count - 1;
        }

        return at;
    }

    private static void Format(StringBuilder rtf, Paragraph p, double before, bool inCell)
    {
        rtf.Append(inCell ? "\\pard\\intbl" : "\\pard");
        if (p.Heading > 0)
        {
            rtf.Append(CultureInfo.InvariantCulture, $"\\s{p.Heading}\\outlinelevel{p.Heading - 1}\\keepn");
        }

        rtf.Append(p.Rtl ? "\\rtlpar" : string.Empty).Append(CultureInfo.InvariantCulture, $"\\sb{Twips(before)}");
        rtf.Append(p.Align switch { Align.Center => "\\qc", Align.End => p.Rtl ? "\\ql" : "\\qr", Align.Justify => "\\qj", _ => p.Rtl ? "\\qr" : string.Empty });
        if (p.Align is Align.Start or Align.Justify && (p.Indent != 0 || p.FirstLine != 0))
        {
            rtf.Append(CultureInfo.InvariantCulture, $"{(p.Rtl ? "\\ri" : "\\li")}{Twips(p.Indent)}\\fi{Twips(p.FirstLine)}");
        }

        foreach (var tab in p.Tabs.Where(t => t.Position > 0).OrderBy(t => t.Position))
        {
            rtf.Append(tab.AtEnd ? "\\tqr" : string.Empty).Append(tab.Dots ? "\\tldot" : string.Empty).Append(CultureInfo.InvariantCulture, $"\\tx{Twips(tab.Position)}");
        }

        rtf.Append(' ');
    }

    private static void Runs(StringBuilder rtf, Paragraph p, TextStyle body, List<string> fonts, List<int> colors)
    {
        if (p.Marker is { } marker)
        {
            Run(rtf, marker.Text + "\t", FontNames.IsSymbol(marker.Style.Font) ? marker.Style with { Font = body.Font } : marker.Style, p.Rtl, fonts, colors);
        }

        foreach (var run in p.Runs)
        {
            if (run.Style.Link is { } link)
            {
                rtf.Append("{\\field{\\*\\fldinst{HYPERLINK \"");
                Escape(rtf, link);
                rtf.Append("\"}}{\\fldrslt ");
            }

            foreach (var (text, right) in DocxWriter.Directions(run.Text, p.Rtl))
            {
                Run(rtf, text, run.Style, right, fonts, colors);
            }

            if (run.Note is { } note)
            {
                rtf.Append("{\\footnote\\pard {\\super ");
                Escape(rtf, run.Text.Trim());
                rtf.Append("} ");
                Runs(rtf, note, body, fonts, colors);
                rtf.Append('}');
            }

            rtf.Append(run.Style.Link is null ? string.Empty : "}}");
        }
    }

    private static void Run(StringBuilder rtf, string text, TextStyle s, bool rtl, List<string> fonts, List<int> colors)
    {
        var half = (int)Math.Round(s.Size * 2);
        var font = Index(fonts, s.Font);

        // Right-to-left text takes its look from the "associated" settings.
        rtf.Append(CultureInfo.InvariantCulture, $"{{{(rtl ? "\\rtlch" : "\\ltrch")}\\f{font}\\fs{half}{(rtl ? $"\\af{font}\\afs{half}" : string.Empty)}");
        rtf.Append(s.Bold ? "\\b" : string.Empty).Append(s.Bold && rtl ? "\\ab" : string.Empty).Append(s.Italic ? "\\i" : string.Empty).Append(s.Underline ? "\\ul" : string.Empty).Append(s.Strike ? "\\strike" : string.Empty).Append(s.Script > 0 ? "\\super" : s.Script < 0 ? "\\sub" : string.Empty);
        if (s.Color is { } color)
        {
            rtf.Append(CultureInfo.InvariantCulture, $"\\cf{Index(colors, color) + 1}");
        }

        rtf.Append(' ');
        Escape(rtf, text);
        rtf.Append('}');
    }

    private static void Escape(StringBuilder rtf, string text)
    {
        foreach (var c in text)
        {
            switch (c)
            {
                case '\\' or '{' or '}':
                    rtf.Append('\\').Append(c);
                    break;
                case '\t':
                    rtf.Append("\\tab ");
                    break;
                case '\n':
                    rtf.Append("\\line ");
                    break;
                case < '\u0080':
                    rtf.Append(c);
                    break;
                default:
                    rtf.Append(CultureInfo.InvariantCulture, $"\\u{(short)c}?");
                    break;
            }
        }
    }
}
