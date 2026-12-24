using System.Globalization;
using System.Text;
using System.Xml.Linq;
using ConvertUltimator.Core.Converters.Documents.Layout;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Words;

internal sealed partial class DocxFlowReader
{
    private Dictionary<string, XElement>? _footNotes;
    private Dictionary<string, XElement>? _endNotes;
    private WordPart? _footPart;
    private WordPart? _endPart;
    private int _footCount;
    private int _endCount;
    private Section? _countedSection;

    /// <summary>What stands for the number of the note that is being read.</summary>
    private string _noteMark = string.Empty;

    /// <summary>The colour of the cell or box around the text, which decides whether letters without a colour are black or white.</summary>
    private SKColor? _behind;

    private sealed class Field
    {
        public StringBuilder Code { get; } = new();

        public bool Shows { get; set; }

        public string? Link { get; set; }

        /// <summary>Set for page numbers: what the pages will show instead of the stored result.</summary>
        public (bool Total, NumberKind? Kind)? Page { get; set; }

        public bool Said { get; set; }

        /// <summary>Boxes to tick and lists to choose from have no result; this is it.</summary>
        public string? Form { get; set; }
    }

    /// <summary>One run of paragraphs: the text, a cell, a header or a note. Fields can reach over several paragraphs.</summary>
    private sealed class Story(DocxFlowReader reader, TableLook inside, int depth)
    {
        private readonly Stack<Field> _fields = [];
        private readonly List<Piece> _carried = [];
        private List<Piece> _pieces = [];
        private List<string> _names = [];
        private List<TabStop> _marginTabs = [];

        /// <summary>Boxes that hang on the next paragraph.</summary>
        public List<FloatPiece> Waiting { get; } = [];

        public Dictionary<FlowBlock, (bool Before, bool After)> Auto { get; } = new(ReferenceEqualityComparer.Instance);

        /// <summary>Gives boxes without a paragraph after them one that takes no room.</summary>
        public void Flush(List<FlowBlock> blocks, XElement? next)
        {
            if (Waiting.Count == 0 && _carried.Count == 0)
            {
                return;
            }

            var words = _carried.Count > 0;
            blocks.Add(new FlowParagraph([.. Waiting, .. _carried]) { Setting = words ? Setting.Default : Setting.Default with { Rule = LineRule.Exact, Line = 0.1f }, KeepWithNext = next is not null });
            Waiting.Clear();
            _carried.Clear();
        }

        public void Add(XElement element, List<FlowBlock> blocks)
        {
            var properties = element.Child("pPr");
            var style = reader._styles.Find(properties.Val("pStyle") ?? reader._styles.DefaultParagraph);
            var look = reader._styles.Paragraph;
            foreach (var part in inside.Paragraph)
            {
                look = look.Read(part, reader._theme, reader._numbers);
            }

            look = look.With(style.Paragraph).Read(properties, reader._theme, reader._numbers);
            var named = inside.Run.WithStyle(style.Run);
            var behind = reader._behind;
            reader._behind = look.Shade ?? behind;

            _pieces = [.. Waiting, .. _carried];
            _names = [];
            _marginTabs = [];
            Waiting.Clear();
            _carried.Clear();
            var before = _pieces.Count;
            Read(element, named, null, 0);
            DropOpenFields();

            var mark = properties.Child("rPr");
            var own = reader.Sum(named, mark);
            if (mark.Child("del") is not null || mark.Child("moveFrom") is not null)
            {
                // The end of the paragraph was deleted, so what is in it belongs to the next one.
                _carried.AddRange(_pieces);
                reader._behind = behind;
                return;
            }

            if (_pieces.Count == before && before == 0 && own.Hidden == true)
            {
                reader._behind = behind;
                return;
            }

            var end = reader.LookOf(own, Letters.Latin, null);
            var list = Mark(look, own);
            var paragraph = new FlowParagraph(_pieces)
            {
                Setting = reader.SettingOf(look, _marginTabs),
                End = end,
                Before = Math.Max(0, look.Before ?? 0),
                After = Math.Max(0, look.After ?? 0),
                Snug = look.Snug == true,
                Style = style.Name ?? "Normal",
                Heading = look.Outline is { } outline ? outline is >= 0 and < 9 ? outline + 1 : 0 : style.Heading,
                List = list,
                KeepWithNext = look.KeepNext == true,
                KeepTogether = look.KeepLines == true,
                NoLonelyLines = look.Widows != false,
                NewPage = look.NewPage == true,
                Border = Around(look),
                Shade = look.Shade,
                Names = _names,
            };
            if (look.AutoBefore == true || look.AutoAfter == true)
            {
                Auto[paragraph] = (look.AutoBefore == true, look.AutoAfter == true);
            }

            blocks.Add(paragraph);
            reader._behind = behind;
        }

        private static Edges? Around(ParagraphLook look)
        {
            var edges = new Edges(look.Top ?? Edge.None, look.Right ?? Edge.None, look.Bottom ?? Edge.None, look.Left ?? Edge.None);
            return edges is { Top.Width: 0, Right.Width: 0, Bottom.Width: 0, Left.Width: 0 } ? null : edges;
        }

        private ListMark? Mark(ParagraphLook look, RunLook own)
        {
            if (look.Number is null or "0" || reader._numbers.Next(look.Number, look.Level ?? 0) is not { } next)
            {
                return null;
            }

            var run = own with { Underline = false };
            run = reader.Sum(run, next.Level.Run);
            var font = run.Ascii ?? run.Other;
            var bullet = next.Level.Format == "bullet";
            var text = SignFonts.Read(next.Text, font, all: bullet);
            var shown = reader.LookOf(run, Letters.Latin, null);
            if (bullet && text is "·" or "•" && SignFonts.Is(font))
            {
                // The bullet of the sign fonts is a large one; so is Calibri's.
                (text, shown) = ("•", shown with { Font = "Calibri" });
            }

            return new ListMark(text, shown, next.Id, look.Level ?? 0, !bullet && next.Level.Format != "none", next.Number, DocxFlowReader.KindOf(next.Level.Format) ?? NumberKind.Decimal, next.Level.Follow, next.Level.Side);
        }

        /// <summary>A field that never showed anything must not hide the rest of the document.</summary>
        private void DropOpenFields()
        {
            while (_fields.TryPeek(out var field) && !field.Shows)
            {
                _fields.Pop();
            }
        }

        private void Read(XElement parent, RunLook named, string? link, int nested)
        {
            if (nested > MostDepth)
            {
                return;
            }

            foreach (var element in parent.Flat())
            {
                switch (element.Name.LocalName)
                {
                    case "r":
                        Run(element, reader.Sum(named, element.Child("rPr")), link, nested);
                        break;
                    case "hyperlink":
                        var target = element.Attributes().FirstOrDefault(a => a.Name.LocalName == "id")?.Value is { } id && reader._part.Links.TryGetValue(id, out var known) ? known.Target : null;
                        var anchor = element.Attr("anchor");
                        Read(element, named, Safe(target) ?? (anchor is { Length: > 0 } ? "#" + anchor : link), nested + 1);
                        break;
                    case "bookmarkStart":
                        // Word's own mark for the last place edited.
                        if (element.Attr("name") is { Length: > 0 } name && name != "_GoBack")
                        {
                            _names.Add(name);
                        }

                        break;
                    case "fldSimple":
                        var field = Begin(null);
                        field.Code.Append(element.Attr("instr"));
                        Separate(field);
                        Read(element, named, link, nested + 1);
                        End(reader.Sum(named, element.Inside("rPr")));
                        break;
                    case "oMath" or "oMathPara":
                        if (!Quiet)
                        {
                            var math = reader.Sum(named, element.Inside("rPr"));
                            _pieces.AddRange(WordMath.Read(element, reader.LookOf(math with { Ascii = "Cambria Math", Other = "Cambria Math" }, Letters.Latin, link)));
                        }

                        break;
                }
            }
        }

        /// <summary>Between the start of a field and its result there is only code.</summary>
        private bool Quiet => _fields.Any(f => !f.Shows);

        private Field Begin(XElement? form)
        {
            var field = new Field();
            if (form.Child("checkBox") is { } box)
            {
                field.Form = (box.Switch("checked") ?? box.Switch("default") ?? false) ? "☒" : "☐";
            }
            else if (form.Child("ddList") is { } list)
            {
                field.Form = list.Children("listEntry").ElementAtOrDefault(WordXml.Whole(list.Val("result") ?? list.Val("default"))).Attr("val");
            }

            _fields.Push(field);
            return field;
        }

        private static void Separate(Field field)
        {
            var code = field.Code.ToString().Trim();
            var parts = code.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var kind = parts.Length > 0 ? parts[0].ToUpperInvariant() : string.Empty;
            field.Shows = true;
            field.Page = kind is "PAGE" or "NUMPAGES" ? (kind == "NUMPAGES", Kind(code)) : null;
            field.Link = kind switch
            {
                "HYPERLINK" => LinkOf(code),
                "REF" or "PAGEREF" or "NOTEREF" when parts.Length > 1 && code.Contains(@"\h", StringComparison.OrdinalIgnoreCase) => "#" + parts[1],
                _ => null,
            };
        }

        private static NumberKind? Kind(string code)
        {
            var at = code.IndexOf(@"\*", StringComparison.Ordinal);
            var name = at < 0 ? string.Empty : code[(at + 2)..].Trim().Split(' ')[0].Trim('"');
            return name switch
            {
                "roman" => NumberKind.LowerRoman,
                "ROMAN" or "Roman" => NumberKind.UpperRoman,
                "alphabetic" => NumberKind.LowerLetter,
                "ALPHABETIC" or "Alphabetic" => NumberKind.UpperLetter,
                "Arabic" or "arabic" => NumberKind.Decimal,
                _ => null,
            };
        }

        /// <summary>The address in: HYPERLINK "https://..." \l "place" \o "tip"</summary>
        private static string? LinkOf(string code)
        {
            var parts = code.Split('"');
            if (parts.Length < 2)
            {
                return Safe(code.Split(' ', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(1));
            }

            return parts[0].Contains(@"\l", StringComparison.Ordinal) ? "#" + parts[1] : Safe(parts[1]);
        }

        private static string? Safe(string? target) =>
            target is not null && (target.StartsWith("http:", StringComparison.OrdinalIgnoreCase) || target.StartsWith("https:", StringComparison.OrdinalIgnoreCase) || target.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)
                || target.StartsWith("tel:", StringComparison.OrdinalIgnoreCase) || target.StartsWith("ftp:", StringComparison.OrdinalIgnoreCase) || (target.StartsWith('#') && target.Length > 1)) ? target : null;

        private void End(RunLook look)
        {
            if (!_fields.TryPop(out var field))
            {
                return;
            }

            if (!field.Shows)
            {
                Separate(field);
            }

            if (!field.Said && !Quiet && look.Hidden != true)
            {
                _fields.Push(field);
                Page(look);
                _fields.Pop();
                if (field.Form is { } form)
                {
                    Say(form, form is "☒" or "☐" ? look with { Ascii = "Segoe UI Symbol", Bold = false, Italic = false, Size = (look.Size ?? reader._styles.Run.Size ?? 10) * 1.15f } : look, null);
                }
            }
        }

        /// <summary>Puts the page number in place of the stored result.</summary>
        /// <returns>Whether the text here belongs to a page number, and must not be shown itself.</returns>
        private bool Page(RunLook look)
        {
            if (_fields.FirstOrDefault(f => f.Page is not null) is not { } field)
            {
                return false;
            }

            if (!field.Said)
            {
                field.Said = true;
                _pieces.Add(new PagePiece(reader.LookOf(look, Letters.Latin, null), field.Page!.Value.Total, field.Page.Value.Kind));
            }

            return true;
        }

        private void Run(XElement run, RunLook look, string? link, int nested)
        {
            foreach (var part in run.Elements())
            {
                var kind = part.Name.LocalName;
                switch (kind)
                {
                    case "fldChar":
                        switch (part.Attr("fldCharType"))
                        {
                            case "begin":
                                Begin(part.Child("ffData"));
                                break;
                            case "separate" when _fields.TryPeek(out var open) && !open.Shows:
                                Separate(open);
                                break;
                            case "end":
                                End(look);
                                break;
                        }

                        continue;
                    case "instrText":
                        if (_fields.TryPeek(out var field) && !field.Shows && field.Code.Length < 10_000)
                        {
                            field.Code.Append(part.Value);
                        }

                        continue;
                    case "rPr" or "delText" or "delInstrText":
                        continue;
                }

                if (Quiet || look.Hidden == true)
                {
                    continue;
                }

                var target = _fields.Select(f => f.Link).FirstOrDefault(l => l is not null) ?? link;
                switch (kind)
                {
                    case "t":
                        if (!Page(look))
                        {
                            var keep = part.Attribute(XNamespace.Xml + "space")?.Value == "preserve";
                            Say(keep ? part.Value : part.Value.Trim(' ', '\t', '\r', '\n'), look, target);
                            if (_fields.TryPeek(out var form) && form.Form is not null)
                            {
                                form.Said = true;
                            }
                        }

                        break;
                    case "tab":
                        _pieces.Add(new TabPiece(reader.LookOf(look, Letters.Latin, target)));
                        break;
                    case "ptab":
                        // Goes to the middle or the right edge, whatever tabs the paragraph has.
                        var room = reader._room;
                        if (part.Attr("alignment") is "center" or "right" && _marginTabs.All(t => t.At != room))
                        {
                            _marginTabs = [new TabStop(room / 2, TabKind.Center), new TabStop(room, TabKind.Right)];
                        }

                        _pieces.Add(new TabPiece(reader.LookOf(look, Letters.Latin, target)));
                        break;
                    case "noBreakHyphen":
                        Say("\u2011", look, target);
                        break;
                    case "softHyphen":
                        Say("\u00AD", look, target);
                        break;
                    case "sym":
                        if (int.TryParse(part.Attr("char"), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var code) && code is > 0x20 and < 0xD800 or >= 0xE000 and < 0xFFFE)
                        {
                            var font = part.Attr("font");
                            var sign = code >= 0xF000 || !SignFonts.Is(font) ? (char)code : (char)(code + 0xF000);
                            var text = SignFonts.Read(sign.ToString(), font);
                            Say(text, SignFonts.Is(font) ? look with { Ascii = Signs(font), Other = Signs(font) } : look with { Ascii = font ?? look.Ascii, Other = font ?? look.Other }, target);
                        }

                        break;
                    case "br":
                        var type = part.Attr("type");
                        _pieces.Add(type switch { "page" => new NewPagePiece(), "column" => new NewColumnPiece(), _ => new LinePiece(reader.LookOf(look, Letters.Latin, null)) });
                        if (depth == 0 && type is "page" or "column")
                        {
                            reader.NextColumn(type == "page");
                        }

                        break;
                    case "cr":
                        _pieces.Add(new LinePiece(reader.LookOf(look, Letters.Latin, null)));
                        break;
                    case "footnoteReference" or "endnoteReference":
                        if (reader.Note(part, reader.LookOf(look, Letters.Latin, null), kind == "endnoteReference", depth) is { } note)
                        {
                            _pieces.Add(note);
                        }

                        break;
                    case "footnoteRef" or "endnoteRef":
                        Say(reader._noteMark, look, null);
                        break;
                    case "drawing" or "pict" or "object":
                        _pieces.AddRange(reader.Drawn(part, target, depth + nested + 1));
                        break;
                    case "AlternateContent":
                        foreach (var inner in part.Flat().Take(1))
                        {
                            // The other form is there when this one leads to nothing.
                            var made = reader.Drawn(inner, target, depth + nested + 1);
                            _pieces.AddRange(made.Count > 0 || part.Child("Fallback") is not { } older ? made : older.Elements().SelectMany(e => reader.Drawn(e, target, depth + nested + 1)));
                        }

                        break;
                    case "ruby":
                        foreach (var inner in part.Child("rubyBase").Flat().Where(e => e.Name.LocalName == "r"))
                        {
                            Run(inner, look, link, nested + 1);
                        }

                        Say($"（{string.Concat(part.Child("rt")?.Descendants().Where(e => e.Name.LocalName == "t").Select(t => t.Value) ?? [])}）", look with { Size = (look.Size ?? 10) * 0.6f }, null);
                        break;
                }
            }
        }

        private void Say(string text, RunLook look, string? link)
        {
            if (text.Length == 0)
            {
                return;
            }

            var font = look.Ascii;
            if (SignFonts.Is(font) || text.AsSpan().ContainsAnyInRange('\uF020', '\uF0FF'))
            {
                text = SignFonts.Read(text, font);
            }

            // Each kind of letter has a font of its own.
            var from = 0;
            var kind = KindOf(text, 0, look, Letters.Latin);
            for (var i = 1; i <= text.Length; i++)
            {
                var next = i == text.Length ? (Letters)(-1) : KindOf(text, i, look, kind);
                if (next != kind)
                {
                    Put(text[from..i], reader.LookOf(look, kind, link));
                    (from, kind) = (i, next);
                }
            }
        }

        private void Put(string text, Look look)
        {
            // Word splits words into many runs that look the same.
            if (_pieces.Count > 0 && _pieces[^1] is TextPiece last && last.Text.Length < 2000 && last.Look == look)
            {
                _pieces[^1] = new TextPiece(last.Text + text, look);
            }
            else
            {
                _pieces.Add(new TextPiece(text, look));
            }
        }

        private static Letters KindOf(string text, int at, RunLook look, Letters before)
        {
            if (look.RightToLeft == true || look.IsComplex == true)
            {
                return Letters.Complex;
            }

            var c = text[at];
            return c switch
            {
                ' ' => before,
                < '\u0590' => Letters.Latin,
                < '\u0900' or (>= '\uFB1D' and <= '\uFDFF') or (>= '\uFE70' and <= '\uFEFC') => Letters.Arabic,
                (>= '\u2E80' and <= '\uA4CF') or (>= '\uAC00' and <= '\uD7AF') or (>= '\uF900' and <= '\uFAFF') or (>= '\uFF00' and <= '\uFFEF') or (>= '\u1100' and <= '\u11FF') => Letters.EastAsian,
                (>= '\uD840' and <= '\uD87F') => Letters.EastAsian,
                (>= '\uDC00' and <= '\uDFFF') => before,
                _ => Letters.Latin,
            };
        }
    }

    private enum Letters
    {
        Latin,
        EastAsian,

        /// <summary>In a run that says so: with the size and weight for such letters.</summary>
        Complex,

        /// <summary>Such letters in a run that doesn't say it.</summary>
        Arabic,
    }

    private static string Signs(string? font) => string.Equals(font, "Symbol", StringComparison.OrdinalIgnoreCase) ? "Times New Roman" : "Segoe UI Symbol";

    /// <summary>Adds the character style and the direct formatting of a run to the styles around it. Document defaults come under it later.</summary>
    private RunLook Sum(RunLook named, XElement? properties)
    {
        if (properties is null)
        {
            return named;
        }

        var style = _styles.Find(properties.Val("rStyle"));
        return named.WithStyle(style.Run).With(RunLook.Read(properties, _theme));
    }

    private Look LookOf(RunLook run, Letters kind, string? link)
    {
        var look = _styles.Run.With(run);
        var complex = kind == Letters.Complex;
        var font = kind switch
        {
            Letters.Complex or Letters.Arabic => look.Complex ?? look.Ascii,
            Letters.EastAsian => look.EastAsia ?? look.Other,
            _ => look.Ascii ?? look.Other,
        };
        if (SignFonts.Is(font))
        {
            font = Signs(font);
        }

        var back = look.Highlight is { } marker && marker != SKColor.Empty ? marker : look.Shade;
        var behind = back ?? _behind;
        return new Look
        {
            Font = _fonts.Find(font ?? "Times New Roman"),
            Size = (complex ? look.ComplexSize ?? look.Size : look.Size) ?? 10,
            Bold = (complex ? look.ComplexBold ?? false : look.Bold) == true,
            Italic = (complex ? look.ComplexItalic ?? false : look.Italic) == true,
            Underline = look.Underline == true,
            Strike = look.Strike == true,
            Color = look.Color ?? (behind is { Alpha: > 128 } dark && ((dark.Red * 0.3f) + (dark.Green * 0.59f) + (dark.Blue * 0.11f)) < 75 ? SKColors.White : SKColors.Black),
            Back = back,
            Script = look.Script ?? Script.None,
            Case = look.Caps == true ? Case.Upper : look.SmallCaps == true ? Case.Small : Case.AsIs,
            Rise = look.Rise ?? 0,
            Spacing = look.Spacing ?? 0,
            Stretch = look.Stretch ?? 1,
            Link = link,
        };
    }

    private Setting SettingOf(ParagraphLook look, List<TabStop> marginTabs)
    {
        var rtl = look.RightToLeft == true;
        var (start, end) = (look.Start ?? 0, look.End ?? 0);
        var side = look.Align switch
        {
            "center" => Side.Center,
            "both" or "distribute" or "lowKashida" or "mediumKashida" or "highKashida" or "thaiDistribute" => Side.Justify,

            // In Word "left" means the side where lines start, which is on the right in Arabic.
            "right" or "end" => rtl ? Side.Left : Side.Right,
            _ => rtl ? Side.Right : Side.Left,
        };
        var (rule, line) = (look.LineRule, look.Line) switch
        {
            (_, null) => (LineRule.Multiple, 1f),
            ("exact", { } l) => (LineRule.Exact, Math.Abs(l)),
            ("atLeast", { } l) => (LineRule.AtLeast, Math.Abs(l)),
            (_, { } l) when l < 0 => (LineRule.Exact, -l),
            (_, { } l) => (LineRule.Multiple, l == 0 ? 1 : l / 12),
        };
        return new Setting
        {
            Side = side,
            RightToLeft = rtl,
            Left = rtl ? end : start,
            Right = rtl ? start : end,
            First = look.First ?? 0,
            Rule = rule,
            Line = line,
            Tabs = marginTabs.Count > 0 ? marginTabs : look.Tabs.Count == 0 ? [] : [.. look.Tabs.Select(t => t.Stop).OfType<TabStop>().OrderBy(t => t.At)],
            DefaultTab = Tab(),
        };
    }

    // Notes.

    private NotePiece? Note(XElement reference, Look look, bool atEnd, int depth)
    {
        // Notes in notes, and notes in headers, don't exist.
        if (_noteMark.Length > 0 || depth > MostDepth || reference.Attr("id") is not { } id)
        {
            return null;
        }

        var notes = atEnd ? _endNotes ??= Load("endnote", out _endPart) : _footNotes ??= Load("footnote", out _footPart);
        if (!notes.TryGetValue(id, out var note))
        {
            return null;
        }

        var name = atEnd ? "endnotePr" : "footnotePr";
        var rules = _settings.Child(name);
        if (!ReferenceEquals(_countedSection, _page))
        {
            _countedSection = _page;
            _footCount = _settings.Child("footnotePr").Val("numRestart") == "eachSect" ? 0 : _footCount;
            _endCount = _settings.Child("endnotePr").Val("numRestart") == "eachSect" ? 0 : _endCount;
        }

        string mark;
        if (reference.Attr("customMarkFollows") is { } custom && WordXml.IsOn(custom))
        {
            mark = string.Empty;
        }
        else
        {
            var number = (atEnd ? ++_endCount : ++_footCount) + WordXml.Whole(rules.Val("numStart"), 1) - 1;
            mark = WordNumbers.Format(number, rules.Val("numFmt") ?? (atEnd ? "lowerRoman" : "decimal"));
        }

        var (part, room, behind) = (_part, _room, _behind);
        _part = (atEnd ? _endPart : _footPart) ?? _part;
        _noteMark = mark.Length == 0 ? "\u200B" : mark;
        _room = Math.Max(20, _page.PageWidth - _page.Left - _page.Right);
        _behind = null;
        var blocks = Blocks([.. note.Flat()], TableLook.None, depth + 1);
        (_part, _room, _behind, _noteMark) = (part, room, behind, string.Empty);
        return new NotePiece(mark, look, blocks, atEnd);

        Dictionary<string, XElement> Load(string kind, out WordPart? from)
        {
            var root = Related(kind + "s");
            var target = _main.Links.Values.FirstOrDefault(l => l.Type.EndsWith("/" + kind + "s", StringComparison.Ordinal)).Target;
            from = target is null ? null : Part(target);
            var all = new Dictionary<string, XElement>();
            foreach (var e in root.Children(kind))
            {
                if (e.Attr("id") is { } own)
                {
                    all.TryAdd(own, e);
                }
            }

            return all;
        }
    }
}
