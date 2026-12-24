using System.Xml.Linq;

namespace ConvertUltimator.Core.Converters.Documents.Slides.Pptx;

/// <summary>One part of the file with what it refers to.</summary>
internal sealed record Part(string Name, XElement Root, IReadOnlyDictionary<string, Relation> Relations)
{
    public Relation? Find(string? id) => id is not null && Relations.TryGetValue(id, out var relation) ? relation : null;

    /// <param name="kind">The end of the type, such as "slideLayout".</param>
    public Relation? First(string kind) => Relations.Values.FirstOrDefault(r => r.Kind == kind);
}

/// <param name="Target">The name of a part, or an address when it is outside.</param>
internal sealed record Relation(string Kind, string Target, bool Outside);

internal sealed class Package(ZipGuard zip)
{
    private readonly Dictionary<string, Part?> _parts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, byte[]?> _files = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Null when it isn't there.</summary>
    public Part? Open(string? name)
    {
        if (name is null)
        {
            return null;
        }

        if (!_parts.TryGetValue(name, out var part))
        {
            _parts[name] = part = zip.Xml(name)?.Root is { } root ? new Part(name, Plain(root), Relations(name)) : null;
        }

        return part;
    }

    public Part? Open(Relation? relation) => relation is { Outside: false } ? Open(relation.Target) : null;

    /// <summary>A picture or other file. The same array each time, so it is opened and saved only once.</summary>
    public byte[]? File(Relation? relation)
    {
        // Pictures on the web are never fetched.
        if (relation is not { Outside: false })
        {
            return null;
        }

        if (!_files.TryGetValue(relation.Target, out var bytes))
        {
            _files[relation.Target] = bytes = zip.Has(relation.Target) ? zip.Bytes(relation.Target) : null;
        }

        return bytes;
    }

    public Dictionary<string, Relation> Relations(string part)
    {
        var slash = part.LastIndexOf('/');
        var found = new Dictionary<string, Relation>(StringComparer.Ordinal);
        foreach (var item in zip.Xml($"{part[..(slash + 1)]}_rels/{part[(slash + 1)..]}.rels")?.Root.Kids("Relationship") ?? [])
        {
            if (item.Text("Id") is { } id && item.Text("Target") is { } target)
            {
                var outside = item.Text("TargetMode") == "External";
                found.TryAdd(id, new Relation((item.Text("Type") ?? string.Empty).Split('/')[^1], outside ? target : ZipGuard.Resolve(part, target), outside));
            }
        }

        return found;
    }

    /// <summary>Newer things come with a stand-in for programs that don't know them. The stand-in is what is taken, if there is one.</summary>
    private static XElement Plain(XElement root)
    {
        foreach (var choice in root.Descendants().Where(e => e.Name.LocalName == "AlternateContent").Reverse().ToList())
        {
            var taken = choice.Kid("Fallback") is { HasElements: true } fallback ? fallback : choice.Kid("Choice");
            choice.ReplaceWith(taken?.Elements().ToArray() ?? []);
        }

        return root;
    }
}
