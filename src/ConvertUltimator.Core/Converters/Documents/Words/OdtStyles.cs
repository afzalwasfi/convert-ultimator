using System.Xml.Linq;
using ConvertUltimator.Core.Converters.Documents.Layout;

namespace ConvertUltimator.Core.Converters.Documents.Words;

/// <summary>What a style with everything under it says about letters, paragraphs and the thing itself: a box, table, cell or section.</summary>
/// <param name="Name">The nearest style that has a name people see.</param>
/// <param name="Chain">From the style itself down to the one everything stands on.</param>
/// <param name="Automatic">The first of the chain was made for one place in the text only.</param>
internal sealed record OdtStyle(string? Name, OdtLook Text, OdtLook Paragraph, OdtLook Own, IReadOnlyList<XElement> Chain, bool Automatic)
{
    /// <summary>The first in the chain that says something.</summary>
    public string? Says(string name) => Chain.Select(s => s.Attr(name)).FirstOrDefault(v => v is not null);
}

/// <summary>The styles of an OpenDocument file. The text and the page headers each have automatic styles of their own.</summary>
internal sealed class OdtStyles
{
    private const int MostParents = 60;

    private readonly Dictionary<(string Family, string Name), XElement> _named = [];
    private readonly Dictionary<string, XElement> _defaults = [];
    private readonly Dictionary<(string Family, string Name), XElement>[] _automatic = [[], []];
    private readonly Dictionary<string, XElement>[] _automaticLists = [[], []];
    private readonly Dictionary<string, XElement> _lists = [];
    private readonly Dictionary<(int Scope, string Family, string? Name), OdtStyle> _known = [];
    private readonly Dictionary<(OdtLook Under, int Scope, string Name), OdtLook> _spans = [];

    public OdtStyles(XElement? styles, XElement? content)
    {
        Fonts.Add(styles.Child("font-face-decls"));
        Fonts.Add(content.Child("font-face-decls"));
        var named = styles.Child("styles") ?? content.Child("styles");
        Add(named, _named, _lists);
        Add(content.Child("automatic-styles"), _automatic[0], _automaticLists[0]);
        Add(styles.Child("automatic-styles"), _automatic[1], _automaticLists[1]);
        foreach (var style in named.Children("default-style"))
        {
            _defaults.TryAdd(style.Attr("family") ?? string.Empty, style);
        }

        Outline = named.Child("outline-style");
        foreach (var notes in named.Children("notes-configuration"))
        {
            Notes.TryAdd(notes.Attr("note-class") ?? string.Empty, notes);
        }
    }

    public OdtFonts Fonts { get; } = new();

    public XElement? Outline { get; }

    public Dictionary<string, XElement> Notes { get; } = [];

    /// <summary>True while headers and footers are read.</summary>
    public bool InPages { get; set; }

    private int Scope => InPages ? 1 : 0;

    private static void Add(XElement? holder, Dictionary<(string Family, string Name), XElement> styles, Dictionary<string, XElement> lists)
    {
        foreach (var style in holder?.Elements() ?? [])
        {
            if (style.Attr("name") is not { } name)
            {
                continue;
            }

            switch (style.Name.LocalName)
            {
                case "style":
                    styles.TryAdd((style.Attr("family") ?? string.Empty, name), style);
                    break;
                case "page-layout":
                    styles.TryAdd(("page-layout", name), style);
                    break;
                case "list-style":
                    lists.TryAdd(name, style);
                    break;
            }
        }
    }

    public XElement? List(string? name) => name is null ? null : _automaticLists[Scope].GetValueOrDefault(name) ?? _lists.GetValueOrDefault(name);

    public XElement? Layout(string? name) => name is null ? null : _automatic[1].GetValueOrDefault(("page-layout", name)) ?? _automatic[0].GetValueOrDefault(("page-layout", name)) ?? _named.GetValueOrDefault(("page-layout", name));

    public bool Has(string family, string name) => _named.ContainsKey((family, name));

    public OdtStyle Find(string family, string? name)
    {
        if (_known.TryGetValue((Scope, family, name), out var known))
        {
            return known;
        }

        var chain = Chain(family, name, out var automatic);
        var from = _defaults.GetValueOrDefault(family);
        OdtLook text = OdtLook.Empty, paragraph = OdtLook.Empty, own = OdtLook.Empty;
        foreach (var style in chain.Reverse().Prepend(from))
        {
            text = text.With(style.Child("text-properties"), Fonts);
            paragraph = paragraph.With(style.Child("paragraph-properties"));
            own = own.With(style.Child(family + "-properties"));
        }

        var shown = chain.Skip(automatic ? 1 : 0).FirstOrDefault();
        return _known[(Scope, family, name)] = new OdtStyle(shown.Attr("display-name") ?? shown.Attr("name")?.Replace("_20_", " ", StringComparison.Ordinal), text, paragraph, own, chain, automatic);
    }

    /// <summary>A text style on top of letters that already have a look.</summary>
    public OdtLook Span(OdtLook under, string? name)
    {
        if (name is null)
        {
            return under;
        }

        if (!_spans.TryGetValue((under, Scope, name), out var look))
        {
            look = under;
            foreach (var style in Chain("text", name, out _).Reverse())
            {
                look = look.With(style.Child("text-properties"), Fonts);
            }

            _spans[(under, Scope, name)] = look;
        }

        return look;
    }

    private IReadOnlyList<XElement> Chain(string family, string? name, out bool automatic)
    {
        var chain = new List<XElement>();
        automatic = name is not null && _automatic[Scope].ContainsKey((family, name));
        var style = name is null ? null : _automatic[Scope].GetValueOrDefault((family, name)) ?? _named.GetValueOrDefault((family, name));
        while (style is not null && chain.Count < MostParents && !chain.Contains(style))
        {
            chain.Add(style);
            style = style.Attr("parent-style-name") is { } parent ? _named.GetValueOrDefault((family, parent)) : null;
        }

        return chain;
    }
}
