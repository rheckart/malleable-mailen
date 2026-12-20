using System.Reflection;
using Mailien.Specs;

namespace Mailien.UI.Services;

public sealed class StarterPackCatalog
{
    private static readonly string[] CanonicalOrder =
    [
        "classic-omamail",
        "dev-triage",
        "finance-receipts",
        "hey-screener"
    ];

    private readonly IReadOnlyList<StarterPackInfo> _packs;
    private readonly Dictionary<string, StarterPackInfo> _bySlug;

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public StarterPackCatalog()
        : this(LoadEmbeddedPacks())
    {
    }

    public StarterPackCatalog(IEnumerable<StarterPackInfo> packs)
    {
        ArgumentNullException.ThrowIfNull(packs);
        var list = packs.ToList();
        _packs = list
            .OrderBy(p =>
            {
                var idx = Array.IndexOf(CanonicalOrder, p.Slug);
                return idx >= 0 ? idx : int.MaxValue;
            })
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        _bySlug = _packs.ToDictionary(p => p.Slug, StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlyList<StarterPackInfo> Packs => _packs;

    public StarterPackInfo DefaultPack =>
        TryGet("classic-omamail", out var pack) && pack is not null
            ? pack
            : _packs[0];

    public bool TryGet(string? slug, out StarterPackInfo? pack)
    {
        if (string.IsNullOrWhiteSpace(slug))
        {
            pack = null;
            return false;
        }
        return _bySlug.TryGetValue(slug.Trim(), out pack);
    }

    public static StarterPackCatalog LoadFromDirectory(string packsDirectory)
    {
        if (!Directory.Exists(packsDirectory))
            return new StarterPackCatalog();

        var loaded = new List<StarterPackInfo>();
        foreach (var path in Directory.GetFiles(packsDirectory, "*.mailien.yaml").OrderBy(p => p, StringComparer.Ordinal))
        {
            var yaml = File.ReadAllText(path);
            loaded.Add(ParsePackInfo(yaml, Path.GetFileName(path)));
        }
        return loaded.Count > 0 ? new StarterPackCatalog(loaded) : new StarterPackCatalog();
    }

    private static List<StarterPackInfo> LoadEmbeddedPacks()
    {
        var asm = typeof(StarterPackCatalog).Assembly;
        var results = new List<StarterPackInfo>();

        foreach (var resourceName in asm.GetManifestResourceNames()
                     .Where(n => n.StartsWith("Mailien.UI.Packs.", StringComparison.Ordinal) &&
                                 n.EndsWith(".mailien.yaml", StringComparison.Ordinal))
                     .OrderBy(n => n, StringComparer.Ordinal))
        {
            using var stream = asm.GetManifestResourceStream(resourceName);
            if (stream is null)
                continue;

            using var reader = new StreamReader(stream);
            var yaml = reader.ReadToEnd();
            results.Add(ParsePackInfo(yaml, resourceName));
        }

        if (results.Count == 0)
            throw new InvalidOperationException("No embedded Mailien starter packs found in Mailien.UI.");

        return results;
    }

    private static StarterPackInfo ParsePackInfo(string yaml, string sourceName)
    {
        var spec = WorkspaceSpecCodec.DeserializeYaml(yaml);
        var fallbackSlug = Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(sourceName));
        var slug = string.IsNullOrWhiteSpace(spec.Metadata.Slug) ? fallbackSlug : spec.Metadata.Slug!;
        var name = string.IsNullOrWhiteSpace(spec.Metadata.Name) ? slug : spec.Metadata.Name;
        return new StarterPackInfo(
            Slug: slug,
            Name: name,
            Description: spec.Metadata.Description,
            Version: spec.Metadata.Version,
            Tags: spec.Metadata.Tags.ToList(),
            SpecYaml: yaml);
    }
}
