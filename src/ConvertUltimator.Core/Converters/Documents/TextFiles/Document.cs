using System.Text;

namespace ConvertUltimator.Core.Converters.Documents.TextFiles;

/// <summary>What all text formats have in common. Every reader makes one and every writer takes one.</summary>
internal sealed record Document(IReadOnlyList<Block> Blocks, string? Title = null, string? Author = null, string? Language = null);

internal enum Align
{
    None,
    Left,
    Center,
    Right,
    Justify,
}

internal abstract record Block;

/// <param name="Level">1 to 6.</param>
/// <param name="Id">For links inside the document.</param>
internal sealed record Heading(int Level, IReadOnlyList<Inline> Content, Align Align = Align.None, string? Id = null) : Block;

/// <param name="Plain">Comes from plain text, where every space counts.</param>
internal sealed record Paragraph(IReadOnlyList<Inline> Content, Align Align = Align.None, bool Plain = false, string? Id = null) : Block;

internal sealed record ListBlock(bool Ordered, int Start, IReadOnlyList<IReadOnlyList<Block>> Items) : Block;

internal sealed record Quote(IReadOnlyList<Block> Content) : Block;

internal sealed record CodeBlock(string Code, string? Language = null) : Block;

internal sealed record Rule : Block;

internal sealed record Table(IReadOnlyList<IReadOnlyList<Cell>> Rows) : Block;

internal sealed record Cell(IReadOnlyList<Block> Content, bool Header = false, int Columns = 1, int Rows = 1, Align Align = Align.None);

internal abstract record Inline;

[Flags]
internal enum Style
{
    None = 0,
    Bold = 1,
    Italic = 2,
    Underline = 4,
    Strike = 8,
    Code = 16,
    Superscript = 32,
    Subscript = 64,
}

/// <param name="Link">A web or mail address, or #id.</param>
internal sealed record Run(string Text, Style Style = Style.None, string? Link = null) : Inline;

internal sealed record Break : Inline;

/// <param name="Width">In pixels at 96 to the inch, as it should be shown; 0 for its own size.</param>
internal sealed record Picture(byte[] Bytes, string Type, int PixelWidth, int PixelHeight, int Width = 0, string Alt = "", string? Link = null) : Inline
{
    /// <summary>How wide to show it, no wider than <paramref name="most"/>.</summary>
    public (int Width, int Height) Shown(int most)
    {
        var width = Math.Clamp(Width > 0 ? Width : PixelWidth, 1, most);
        return (width, Math.Max(1, (int)Math.Round((double)PixelHeight * width / Math.Max(1, PixelWidth))));
    }
}

/// <summary>A picture that is somewhere else. It is never fetched; formats that can only hold real pictures show its description.</summary>
internal sealed record LinkedPicture(string Source, string Alt) : Inline;

internal static class DocumentText
{
    public static string Plain(IEnumerable<Inline> content) => string.Concat(content.Select(i => i switch
    {
        Run run => run.Text,
        Break => "\n",
        Picture picture => picture.Alt,
        LinkedPicture picture => picture.Alt,
        _ => string.Empty,
    }));

    public static bool IsEmpty(IReadOnlyList<Inline> content) => content.All(i => i is Break || (i is Run r && string.IsNullOrWhiteSpace(r.Text)));

    /// <summary>Arabic, Urdu, Hebrew and so on: decided by the first letter that has a direction, as Unicode says.</summary>
    public static bool IsRightToLeft(string text)
    {
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.Value is (>= 0x590 and <= 0x8FF) or (>= 0xFB1D and <= 0xFDFF) or (>= 0xFE70 and <= 0xFEFC) or (>= 0x10800 and <= 0x10FFF) or (>= 0x1E800 and <= 0x1EFFF))
            {
                if (Rune.IsLetter(rune))
                {
                    return true;
                }
            }
            else if (Rune.IsLetter(rune))
            {
                return false;
            }
        }

        return false;
    }

    public static bool IsRightToLeft(IEnumerable<Inline> content) => IsRightToLeft(Plain(content));

    /// <summary>XML can't hold most control characters, nor half of a pair.</summary>
    public static string Clean(string text)
    {
        var i = 0;
        while (i < text.Length && IsFine(text, i, out _))
        {
            i++;
        }

        if (i == text.Length)
        {
            return text;
        }

        var clean = new StringBuilder(text.Length);
        for (i = 0; i < text.Length; i++)
        {
            if (IsFine(text, i, out var pair))
            {
                clean.Append(text[i]);
                if (pair)
                {
                    clean.Append(text[++i]);
                }
            }
        }

        return clean.ToString();

        static bool IsFine(string text, int i, out bool pair)
        {
            var c = text[i];
            pair = char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]);
            return pair || c is '\t' or '\n' or '\r' or (>= ' ' and < '\uD800') or (>= '\uE000' and <= '\uFFFD');
        }
    }

    /// <summary>A language for programs that read it aloud or hyphenate, guessed from the letters when the file doesn't say.</summary>
    public static string Language(Document document)
    {
        if (!string.IsNullOrWhiteSpace(document.Language))
        {
            return document.Language;
        }

        var text = Sample(document.Blocks, 4000);
        bool Any(int from, int to) => text.Any(c => c >= from && c <= to);
        return Any(0x3040, 0x30FF) ? "ja"
            : Any(0xAC00, 0xD7A3) ? "ko"
            : Any(0x4E00, 0x9FFF) ? "zh"
            : text.Any(c => c is '\u06D2' or '\u06BA' or '\u0679' or '\u0688' or '\u0691') ? "ur"
            : Any(0x600, 0x6FF) ? "ar"
            : Any(0x590, 0x5FF) ? "he"
            : Any(0x400, 0x4FF) ? "ru"
            : Any(0x900, 0x97F) ? "hi"
            : "en";
    }

    public static string Sample(IEnumerable<Block> blocks, int most)
    {
        var text = new StringBuilder();
        Add(blocks);
        return text.ToString();

        void Add(IEnumerable<Block> some)
        {
            foreach (var block in some)
            {
                if (text.Length >= most)
                {
                    return;
                }

                switch (block)
                {
                    case Heading h: text.Append(Plain(h.Content)).Append('\n'); break;
                    case Paragraph p: text.Append(Plain(p.Content)).Append('\n'); break;
                    case ListBlock l: l.Items.ToList().ForEach(Add); break;
                    case Quote q: Add(q.Content); break;
                    case Table t: t.Rows.SelectMany(r => r).ToList().ForEach(c => Add(c.Content)); break;
                }
            }
        }
    }

    public static string TitleOf(Document document, string fallback) =>
        !string.IsNullOrWhiteSpace(document.Title) ? document.Title.Trim()
        : document.Blocks.OfType<Heading>().Select(h => Plain(h.Content).ReplaceLineEndings(" ").Trim()).FirstOrDefault(t => t.Length > 0) ?? fallback;
}
