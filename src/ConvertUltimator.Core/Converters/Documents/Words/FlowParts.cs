using System.Runtime.CompilerServices;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.TextFiles;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Words;

/// <summary>What everything that writes a <see cref="Flow"/> into a file needs to know about it.</summary>
internal static class FlowParts
{
    private const int MostDepth = 60;

    /// <summary>All paragraphs in the order they are read, also those in tables, boxes, notes and headers.</summary>
    public static IEnumerable<FlowParagraph> Paragraphs(Flow flow)
    {
        foreach (var section in flow.Sections)
        {
            foreach (var paragraph in Paragraphs(section.Blocks, 0))
            {
                yield return paragraph;
            }
        }

        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var story in flow.Sections.SelectMany(Stories))
        {
            if (seen.Add(story))
            {
                foreach (var paragraph in Paragraphs(story, 0))
                {
                    yield return paragraph;
                }
            }
        }
    }

    private static IEnumerable<IReadOnlyList<FlowBlock>> Stories(Section s) => new[] { s.Header, s.FirstHeader, s.EvenHeader, s.Footer, s.FirstFooter, s.EvenFooter }.OfType<IReadOnlyList<FlowBlock>>();

    /// <summary>How many cells and boxes can stand in one another before only their words are kept. The layout stops soon after.</summary>
    public const int MostInside = 10;

    public static IEnumerable<FlowParagraph> Paragraphs(IReadOnlyList<FlowBlock> blocks, int depth)
    {
        if (depth > MostDepth)
        {
            yield break;
        }

        foreach (var block in blocks)
        {
            if (block is FlowParagraph paragraph)
            {
                yield return paragraph;
                foreach (var inner in paragraph.Pieces.SelectMany(p => p switch
                {
                    NotePiece note => Paragraphs(note.Blocks, depth + 1),
                    FloatPiece box => InBox(box, depth + 1),
                    _ => [],
                }))
                {
                    yield return inner;
                }
            }
            else if (block is FlowTable table)
            {
                foreach (var inner in table.Rows.SelectMany(r => r.Cells).SelectMany(c => Paragraphs(c.Blocks, depth + 1)))
                {
                    yield return inner;
                }
            }
        }
    }

    private static IEnumerable<FlowParagraph> InBox(FloatPiece box, int depth) => depth > MostDepth ? [] : Paragraphs(box.Blocks, depth).Concat(box.Parts.SelectMany(p => InBox(p, depth + 1)));

    /// <summary>The look that most letters of a paragraph have.</summary>
    public static Look MainLook(FlowParagraph paragraph)
    {
        Look? first = null;
        Dictionary<Look, int>? counts = null;
        foreach (var text in paragraph.Pieces.OfType<TextPiece>())
        {
            var look = Plain(text.Look);
            if (first is null)
            {
                first = look;
            }
            else if (counts is null && look == first)
            {
                continue;
            }

            counts ??= new() { [first] = paragraph.Pieces.OfType<TextPiece>().First().Text.Length };
            counts[look] = counts.GetValueOrDefault(look) + text.Text.Length;
        }

        return counts is { Count: > 0 } ? counts.MaxBy(c => c.Value).Key : first ?? Plain(paragraph.End);
    }

    public static Look Plain(Look look) => look.Link is null ? look : look with { Link = null };

    /// <summary>"heading 1", "Heading 1" and "Heading1" are one style to people and to programs.</summary>
    public static string StyleOf(FlowParagraph paragraph)
    {
        var name = string.IsNullOrWhiteSpace(paragraph.Style) ? paragraph.Heading > 0 ? "heading " + paragraph.Heading : "Normal" : DocumentText.Clean(paragraph.Style).Trim();
        var plain = name.Replace(" ", string.Empty, StringComparison.Ordinal);
        if (plain.Length == 8 && plain.StartsWith("heading", StringComparison.OrdinalIgnoreCase) && plain[7] is >= '1' and <= '9')
        {
            return "heading " + plain[7];
        }

        return name is "Standard" or "Default Paragraph Style" || name.Equals("normal", StringComparison.OrdinalIgnoreCase) ? "Normal" : name.Length > 100 ? name[..100] : name;
    }

    /// <param name="Paragraph">One that looks like most of the style.</param>
    internal sealed record CommonStyle(string Name, FlowParagraph Paragraph, Look Look);

    /// <summary>
    /// The styles in use, "Normal" first. A <see cref="Flow"/> only knows how each paragraph ends up looking, so the most common look of a style becomes the style.
    /// </summary>
    /// <param name="key">The same for paragraphs that look the same.</param>
    public static List<CommonStyle> Styles(Flow flow, Func<FlowParagraph, string> key)
    {
        var groups = new Dictionary<string, List<FlowParagraph>>();
        foreach (var paragraph in Paragraphs(flow))
        {
            var name = StyleOf(paragraph);
            if (!groups.TryGetValue(name, out var group))
            {
                groups[name] = group = [];
            }

            group.Add(paragraph);
        }

        CommonStyle normal;
        if (groups.Remove("Normal", out var plain))
        {
            normal = Make("Normal", plain);
        }
        else
        {
            // Files where every paragraph has a style of its own: letters as in most of the text.
            var most = groups.Values.MaxBy(g => g.Sum(p => p.Pieces.OfType<TextPiece>().Sum(t => t.Text.Length)));
            normal = new CommonStyle("Normal", new FlowParagraph([]), most is null ? Look.Default : MainLook(most[0]));
        }

        return [normal, .. groups.Select(g => Make(g.Key, g.Value))];

        CommonStyle Make(string name, List<FlowParagraph> group)
        {
            // Of equals the first. Large documents show it soon enough.
            var some = group.Where(p => p.Pieces.Count > 0).Take(2000).DefaultIfEmpty(group[0]).ToList();
            return new CommonStyle(name, some.GroupBy(key).MaxBy(g => g.Count())!.First(), some.GroupBy(MainLook).MaxBy(g => g.Count())!.Key);
        }
    }

    private static readonly ConditionalWeakTable<byte[], Stored> Known = [];

    /// <param name="Type">Such as "image/png". Empty when no program could show it.</param>
    internal sealed record Stored(byte[] Bytes, string Extension, string Type);

    /// <summary>The picture in a form that office programs know.</summary>
    public static Stored? Picture(byte[] bytes)
    {
        var stored = Known.GetValue(bytes, Make);
        return stored.Type.Length == 0 ? null : stored;

        static Stored Make(byte[] bytes)
        {
            try
            {
                if (Pictures.Read(bytes) is { } picture)
                {
                    picture = Pictures.Common(picture);
                    return new Stored(picture.Bytes, Pictures.Extension(picture), Pictures.MediaType(picture));
                }
            }
            catch (ImageMagick.MagickException)
            {
                return new Stored([], string.Empty, string.Empty);
            }

            var start = bytes.AsSpan();
            var emf = start.Length > 44 && start.StartsWith((ReadOnlySpan<byte>)[1, 0, 0, 0]) && start[40..44].SequenceEqual(" EMF"u8);
            var wmf = start.StartsWith((ReadOnlySpan<byte>)[0xD7, 0xCD, 0xC6, 0x9A]);
            if (emf || wmf)
            {
                return new Stored(bytes, emf ? ".emf" : ".wmf", emf ? "image/x-emf" : "image/x-wmf");
            }

            // Windows drawings in one of their other wrappings.
            return Drawing.Load(bytes) is { Width: > 0, Height: > 0 } drawing && Paint(drawing.Width, drawing.Height, drawing.Draw) is { } painted
                ? new Stored(painted, ".png", "image/png")
                : new Stored([], string.Empty, string.Empty);
        }
    }

    /// <summary>Something that only this app can draw, as a picture with a clear background.</summary>
    public static byte[]? Paint(float width, float height, Action<DrawnPage, SKRect> draw)
    {
        if (width < 0.5f || height < 0.5f)
        {
            return null;
        }

        var scale = Math.Clamp(2400 / Math.Max(width, height), 0.1f, 3);
        using var surface = SKSurface.Create(new SKImageInfo(Math.Max(1, (int)(width * scale)), Math.Max(1, (int)(height * scale)), SKColorType.Rgba8888, SKAlphaType.Premul));
        if (surface is null)
        {
            return null;
        }

        surface.Canvas.Clear(SKColors.Transparent);
        surface.Canvas.Scale(scale);
        var page = new DrawnPage(width, height);
        draw(page, new SKRect(0, 0, width, height));
        page.Draw(surface.Canvas, new Dictionary<SKTypeface, SKTypeface>());
        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    /// <summary>The table with a width for each column, for formats that don't fit columns to what is in them.</summary>
    public static FlowTable WithWidths(FlowTable table, float room, bool largerGap, CancellationToken ct)
    {
        var strips = new FlowStrips(new PageNumbers(1, 1, NumberKind.Decimal), 700, ct) { LargerGap = largerGap };
        return table with { Columns = TablePlan.Widths(strips, table, Math.Max(20, room)) };
    }

    /// <summary>The width that text has in a section.</summary>
    public static float RoomOf(Section section) => section.Columns.Count > 1 ? section.Columns[0].Width : section.PageWidth - section.Left - section.Right;

    /// <summary>The distance from the top of the page to the text where a header with a fixed gap pushes it down. Other formats have no such gap.</summary>
    public static Section WithRoom(Section section, bool largerGap, CancellationToken ct)
    {
        if (section.HeaderGap <= 0 && section.FooterGap <= 0)
        {
            return section;
        }

        var strips = new FlowStrips(new PageNumbers(1, 1, section.Numbers), section.PageHeight, ct) { LargerGap = largerGap };
        var width = Math.Max(20, section.PageWidth - section.Left - section.Right);
        float Tall(params ReadOnlySpan<IReadOnlyList<FlowBlock>?> stories)
        {
            var most = 0f;
            foreach (var story in stories)
            {
                most = Math.Max(most, story is null ? 0 : Strip.Total(strips.Lay(story, width)));
            }

            return most;
        }

        var (above, below) = (Tall(section.Header, section.FirstHeader, section.EvenHeader), Tall(section.Footer, section.FirstFooter, section.EvenFooter));
        return section with
        {
            Top = above > 0 && section.HeaderGap > 0 ? Math.Min(section.PageHeight / 2, Math.Max(section.Top, section.HeaderAt + above + section.HeaderGap)) : section.Top,
            Bottom = below > 0 && section.FooterGap > 0 ? Math.Min(section.PageHeight / 2, Math.Max(section.Bottom, section.FooterAt + below + section.FooterGap)) : section.Bottom,
        };
    }
}

/// <summary>One level of a list as other programs want it: a pattern to count with instead of the finished numbers.</summary>
/// <param name="Pattern">Text, and in place of numbers -1 for the first level, -2 for the second and so on.</param>
internal sealed record ListLevel(IReadOnlyList<(string Text, int Level)> Pattern, bool Ordered, NumberKind Kind, int Start, Look Look, Look Beside, ListFollow Follow, Side Side, float Left, float First)
{
    public bool Counts(ListLevel other) => Ordered == other.Ordered && Kind == other.Kind && Pattern.SequenceEqual(other.Pattern);
}

internal sealed class ListPlan(int id)
{
    public const int Most = 9;

    public int Id { get; } = id;

    public ListLevel?[] Levels { get; } = new ListLevel?[Most];

    /// <summary>What a level counts from when it was already counted before this plan began.</summary>
    public int?[] Before { get; init; } = new int?[Most];
}

/// <param name="Restart">Set when counting on would give another number than the one that is shown.</param>
internal sealed record ListUse(ListPlan Plan, int Level, int? Restart);

/// <summary>Turns finished numbers back into lists that count by themselves.</summary>
internal sealed class ListBook
{
    private readonly Dictionary<FlowParagraph, ListUse> _uses = new(ReferenceEqualityComparer.Instance as IEqualityComparer<FlowParagraph>);

    public ListBook(Flow flow)
    {
        var states = new Dictionary<int, (ListPlan Plan, int?[] Counts)>();
        foreach (var paragraph in FlowParts.Paragraphs(flow))
        {
            if (paragraph.List is not { Text.Length: > 0 } mark || mark.Level is < 0 or >= ListPlan.Most || _uses.ContainsKey(paragraph))
            {
                continue;
            }

            if (!states.TryGetValue(mark.Id, out var state))
            {
                states[mark.Id] = state = (New(new int?[ListPlan.Most]), new int?[ListPlan.Most]);
            }

            var (plan, counts) = state;
            var at = mark.Level;
            if (Pattern(mark, plan, counts) is not { } pattern)
            {
                continue;
            }

            var setting = paragraph.Setting;
            var start = setting.RightToLeft ? setting.Right : setting.Left;
            var level = new ListLevel(pattern, mark.Ordered, mark.Kind, mark.Ordered ? mark.Number : 1, mark.Look, paragraph.End, mark.Follow, mark.Side, start, setting.First);
            if (plan.Levels[at] is { } known && !known.Counts(level))
            {
                plan = New((int?[])counts.Clone());
                states[mark.Id] = (plan, counts);
            }

            var isNew = plan.Levels[at] is null;
            plan.Levels[at] ??= level;
            int? restart = null;
            if (mark.Ordered)
            {
                var expected = counts[at] is { } last && !(isNew && plan.Before[at] is not null) ? last + 1 : plan.Levels[at]!.Start;
                restart = expected == mark.Number ? null : mark.Number;
                counts[at] = mark.Number;
            }

            Array.Fill(counts, null, at + 1, ListPlan.Most - at - 1);
            _uses[paragraph] = new ListUse(plan, at, restart);
        }
    }

    public List<ListPlan> Plans { get; } = [];

    /// <summary>Null when the mark has to be written as plain text.</summary>
    public ListUse? Find(FlowParagraph paragraph) => _uses.GetValueOrDefault(paragraph);

    private ListPlan New(int?[] before)
    {
        var plan = new ListPlan(Plans.Count + 1) { Before = before };
        Plans.Add(plan);
        return plan;
    }

    private static List<(string Text, int Level)>? Pattern(ListMark mark, ListPlan plan, int?[] counts)
    {
        if (!mark.Ordered)
        {
            return [(mark.Text, 0)];
        }

        var own = Numbering.Text(mark.Number, mark.Kind);
        var at = mark.Text.LastIndexOf(own, StringComparison.Ordinal);
        if (at < 0)
        {
            return null;
        }

        var parts = new List<(string Text, int Level)>();
        Put(mark.Text[(at + own.Length)..], 0);
        Put(string.Empty, -mark.Level - 1);
        var rest = mark.Text[..at];
        for (var level = mark.Level - 1; level >= 0 && rest.Length > 0; level--)
        {
            if ((counts[level] ?? plan.Levels[level]?.Start) is { } number && plan.Levels[level] is { Ordered: true } above && Numbering.Text(number, above.Kind) is var shown && rest.LastIndexOf(shown, StringComparison.Ordinal) is >= 0 and var there)
            {
                Put(rest[(there + shown.Length)..], 0);
                Put(string.Empty, -level - 1);
                rest = rest[..there];
            }
        }

        Put(rest, 0);
        parts.Reverse();
        return parts;

        void Put(string text, int level)
        {
            if (text.Length > 0 || level < 0)
            {
                parts.Add((text, level));
            }
        }
    }
}
