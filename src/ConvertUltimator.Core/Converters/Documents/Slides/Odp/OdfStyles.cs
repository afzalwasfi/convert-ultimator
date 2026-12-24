using System.Xml.Linq;

namespace ConvertUltimator.Core.Converters.Documents.Slides.Odp;

/// <summary>A style and those it is based on, beginning with what counts most.</summary>
internal readonly record struct StyleChain(IReadOnlyList<XElement> Styles)
{
    public static readonly StyleChain None = new([]);

    /// <summary>Such as the "graphic-properties" of each style. LibreOffice has its own namespace for some of them.</summary>
    public IEnumerable<XElement> Parts(string kind) => Styles.SelectMany(s => s.Elements().Where(e => e.Name.LocalName == kind));

    public string? Get(string kind, string name) => Parts(kind).Select(p => p.Get(name)).FirstOrDefault(v => v is not null);

    public string? Graphic(string name) => Get("graphic-properties", name);

    public StyleChain Then(StyleChain other) => new([.. Styles, .. other.Styles]);
}

/// <summary>All styles of a file. Those of the slides and those of the master pages are kept apart, as they may use the same names.</summary>
internal sealed class OdfStyles
{
    private const int DeepestChain = 50;

    private readonly Dictionary<(string Family, string Name), XElement> _common = [];
    private readonly Dictionary<(string Family, string Name), XElement> _slide = [];
    private readonly Dictionary<(string Family, string Name), XElement> _master = [];
    private readonly Dictionary<string, XElement> _defaults = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _fonts = new(StringComparer.Ordinal);

    public OdfStyles(XElement? styles, XElement content)
    {
        Collect(_common, styles.One("office:styles"));
        Collect(_master, styles.One("office:automatic-styles"));
        Collect(_common, content.One("office:styles"));
        Collect(_slide, content.One("office:automatic-styles"));
        foreach (var face in new[] { content, styles }.SelectMany(r => r.One("office:font-face-decls").All("style:font-face")))
        {
            if (face.Get("style:name") is { } name && face.Get("svg:font-family") is { } family)
            {
                _fonts.TryAdd(name, Family(family));
            }
        }
    }

    /// <param name="kind">Such as "gradient", for things that are found by their name only.</param>
    public XElement? Named(string kind, string? name) => name is not null && _common.TryGetValue((kind, name), out var found) ? found : null;

    /// <summary>One of the styles of the slides that is found by its name only.</summary>
    public XElement? Own(string kind, string? name) => Find(kind, name, false);

    public XElement? Page(string? layout) => Find("page-layout", layout, true) ?? Find("page-layout", layout, false);

    public XElement? List(string? name, bool master) => Find("list-style", name, master);

    public string? Font(string? name) => name is null ? null : _fonts.GetValueOrDefault(name, name);

    /// <summary>The first name of a list such as "'Times New Roman', serif".</summary>
    public static string Family(string family) => family.Split(',')[0].Trim().Trim('\'', '"');

    public StyleChain Chain(string family, string? name, bool master)
    {
        var styles = new List<XElement>();
        while (Find(family, name, master) is { } style && styles.Count < DeepestChain)
        {
            styles.Add(style);
            name = style.Get("style:parent-style-name");
        }

        return new StyleChain(styles);
    }

    public StyleChain Default(string family) => _defaults.TryGetValue(family, out var style) ? new StyleChain([style]) : StyleChain.None;

    private XElement? Find(string family, string? name, bool master) => name is null ? null : (master ? _master : _slide).TryGetValue((family, name), out var own) || _common.TryGetValue((family, name), out own) ? own : null;

    private void Collect(Dictionary<(string Family, string Name), XElement> into, XElement? styles)
    {
        foreach (var style in styles?.Elements() ?? [])
        {
            if (style.Is("style:default-style"))
            {
                _defaults.TryAdd(style.Get("style:family") ?? string.Empty, style);
            }
            else if (style.Is("style:style") && style.Get("style:name") is { } name)
            {
                into.TryAdd((style.Get("style:family") ?? string.Empty, name), style);
            }
            else if ((style.Get("style:name") ?? style.Get("draw:name") ?? style.Get("table:name")) is { } other)
            {
                into.TryAdd((style.Name.LocalName, other), style);
            }
        }
    }
}
