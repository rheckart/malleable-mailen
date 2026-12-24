using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Mailien.Specs;

namespace Mailien.UI.Services;

public sealed partial class StarterPackCatalog
{
    private static readonly string[] CanonicalOrder =
    [
        "classic-omamail",
        "auto-label-inbox",
        "dev-triage",
        "finance-receipts",
        "hey-screener"
    ];

    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]{1,62}$", RegexOptions.CultureInvariant)]
    private static partial Regex ValidSlugRegex();

    private readonly Lock _gate = new();
    private readonly HashSet<string> _builtInSlugs;
    private readonly Dictionary<string, StarterPackInfo> _bySlug;
    private List<StarterPackInfo> _packs;

    public string? UserPacksDirectory { get; }

    public event Action? CatalogChanged;

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public StarterPackCatalog()
        : this(LoadEmbeddedPacks(), userPacksDirectory: null)
    {
    }

    public StarterPackCatalog(string? userPacksDirectory)
        : this(LoadEmbeddedAndUserPacks(userPacksDirectory), userPacksDirectory)
    {
    }

    public StarterPackCatalog(IEnumerable<StarterPackInfo> packs, string? userPacksDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(packs);
        UserPacksDirectory = string.IsNullOrWhiteSpace(userPacksDirectory) ? null : userPacksDirectory.Trim();

        var list = packs.ToList();
        _builtInSlugs = list
            .Where(p => !p.IsCustom)
            .Select(p => p.Slug)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        _bySlug = new Dictionary<string, StarterPackInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in list)
            _bySlug[p.Slug] = p;

        _packs = SortPacks(_bySlug.Values);
    }

    public IReadOnlyList<StarterPackInfo> Packs
    {
        get
        {
            lock (_gate)
                return _packs.ToList();
        }
    }

    public StarterPackInfo DefaultPack
    {
        get
        {
            lock (_gate)
            {
                return _bySlug.TryGetValue("classic-omamail", out var pack)
                    ? pack
                    : _packs[0];
            }
        }
    }

    public bool IsBuiltInSlug(string? slug)
    {
        if (string.IsNullOrWhiteSpace(slug))
            return false;
        lock (_gate)
            return _builtInSlugs.Contains(slug.Trim());
    }

    public bool TryGet(string? slug, out StarterPackInfo? pack)
    {
        if (string.IsNullOrWhiteSpace(slug))
        {
            pack = null;
            return false;
        }
        lock (_gate)
            return _bySlug.TryGetValue(slug.Trim(), out pack);
    }

    public static string Slugify(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        var sb = new StringBuilder(raw.Length);
        var lastWasDash = false;
        foreach (var ch in raw.Trim().ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(ch))
            {
                sb.Append(ch);
                lastWasDash = false;
            }
            else if ((char.IsWhiteSpace(ch) || ch is '-' or '_' or '/' or '.') && sb.Length > 0 && !lastWasDash)
            {
                sb.Append('-');
                lastWasDash = true;
            }
        }

        var slug = sb.ToString().Trim('-');
        if (slug.Length > 63)
            slug = slug[..63].TrimEnd('-');
        return slug;
    }

    public (bool Ok, string? Error, StarterPackInfo? Pack) SaveCustomPack(
        string specYaml,
        string name,
        string? slug = null,
        string? description = null,
        IReadOnlyList<string>? tags = null)
    {
        if (string.IsNullOrWhiteSpace(specYaml))
            return (false, "Workspace spec YAML is empty.", null);

        var trimmedName = (name ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmedName))
            return (false, "Pack name is required.", null);

        var effectiveSlug = string.IsNullOrWhiteSpace(slug)
            ? Slugify(trimmedName)
            : Slugify(slug);

        if (!ValidSlugRegex().IsMatch(effectiveSlug))
            return (false, "Pack slug must be 2–63 lowercase letters, digits, or hyphens (e.g. 'tweetdeck-labels').", null);

        if (IsBuiltInSlug(effectiveSlug))
            return (false, $"'{effectiveSlug}' is a built-in pack slug. Choose a different slug for your custom pack.", null);

        WorkspaceSpec spec;
        try
        {
            spec = WorkspaceSpecCodec.DeserializeYaml(specYaml);
        }
        catch (Exception ex)
        {
            return (false, $"Invalid workspace spec YAML: {ex.Message}", null);
        }

        spec.Metadata.Name = trimmedName;
        spec.Metadata.Slug = effectiveSlug;
        if (description is not null)
            spec.Metadata.Description = description.Trim();
        if (string.IsNullOrWhiteSpace(spec.Metadata.Version))
            spec.Metadata.Version = "1.0.0";
        if (string.IsNullOrWhiteSpace(spec.Metadata.Author))
            spec.Metadata.Author = "Custom";

        var mergedTags = (tags is { Count: > 0 } ? tags : spec.Metadata.Tags)
            .Select(t => t?.Trim() ?? string.Empty)
            .Where(t => t.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (!mergedTags.Contains("custom", StringComparer.OrdinalIgnoreCase))
            mergedTags.Insert(0, "custom");
        spec.Metadata.Tags = mergedTags;

        var validation = WorkspaceSpecValidator.Validate(spec);
        if (!validation.IsValid)
        {
            var errMsg = string.Join("; ", validation.Errors.Select(e => $"{e.Code} ({e.Path}): {e.Message}"));
            return (false, errMsg, null);
        }

        var canonicalYaml = WorkspaceSpecCodec.SerializeYaml(spec);
        if (!string.IsNullOrWhiteSpace(UserPacksDirectory))
        {
            try
            {
                Directory.CreateDirectory(UserPacksDirectory);
                var filePath = GetCustomPackFilePath(UserPacksDirectory, effectiveSlug);
                var tmpPath = $"{filePath}.{Guid.NewGuid():N}.tmp";
                File.WriteAllText(tmpPath, canonicalYaml, Encoding.UTF8);
                File.Move(tmpPath, filePath, overwrite: true);
            }
            catch (Exception ex)
            {
                return (false, $"Failed to save pack file: {ex.Message}", null);
            }
        }

        var packInfo = new StarterPackInfo(
            Slug: effectiveSlug,
            Name: spec.Metadata.Name,
            Description: spec.Metadata.Description,
            Version: spec.Metadata.Version,
            Tags: spec.Metadata.Tags.ToList(),
            SpecYaml: canonicalYaml,
            IsCustom: true);

        lock (_gate)
        {
            _bySlug[effectiveSlug] = packInfo;
            _packs = SortPacks(_bySlug.Values);
        }

        CatalogChanged?.Invoke();
        return (true, null, packInfo);
    }

    public bool DeleteCustomPack(string slug)
    {
        if (string.IsNullOrWhiteSpace(slug))
            return false;

        var normalized = slug.Trim();
        lock (_gate)
        {
            if (_builtInSlugs.Contains(normalized))
                return false;
            if (!_bySlug.TryGetValue(normalized, out var existing) || !existing.IsCustom)
                return false;
            _bySlug.Remove(normalized);
            _packs = SortPacks(_bySlug.Values);
        }

        if (!string.IsNullOrWhiteSpace(UserPacksDirectory) && ValidSlugRegex().IsMatch(normalized))
        {
            try
            {
                var filePath = GetCustomPackFilePath(UserPacksDirectory, normalized);
                if (File.Exists(filePath))
                    File.Delete(filePath);
            }
            catch
            {
                // Best-effort file cleanup.
            }
        }

        CatalogChanged?.Invoke();
        return true;
    }

    public static StarterPackCatalog LoadFromDirectory(string packsDirectory)
    {
        if (!Directory.Exists(packsDirectory))
            return new StarterPackCatalog();

        var loaded = new List<StarterPackInfo>();
        foreach (var path in Directory.GetFiles(packsDirectory, "*.mailien.yaml").OrderBy(p => p, StringComparer.Ordinal))
        {
            var yaml = File.ReadAllText(path);
            loaded.Add(ParsePackInfo(yaml, Path.GetFileName(path), isCustom: false));
        }
        return loaded.Count > 0 ? new StarterPackCatalog(loaded) : new StarterPackCatalog();
    }

    private static string GetCustomPackFilePath(string directory, string slug)
    {
        var fileName = $"{slug}.mailien.yaml";
        if (!string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal))
            throw new ArgumentException("Invalid pack slug.", nameof(slug));
        return Path.Combine(directory, fileName);
    }

    private static List<StarterPackInfo> SortPacks(IEnumerable<StarterPackInfo> packs) =>
        packs
            .OrderBy(p => p.IsCustom ? 0 : 1)
            .ThenBy(p =>
            {
                var idx = Array.IndexOf(CanonicalOrder, p.Slug);
                return idx >= 0 ? idx : int.MaxValue;
            })
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static List<StarterPackInfo> LoadEmbeddedAndUserPacks(string? userPacksDirectory)
    {
        var results = LoadEmbeddedPacks();
        var builtInSlugs = results.Select(p => p.Slug).ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(userPacksDirectory) || !Directory.Exists(userPacksDirectory))
            return results;

        foreach (var path in Directory.GetFiles(userPacksDirectory, "*.mailien.yaml").OrderBy(p => p, StringComparer.Ordinal))
        {
            try
            {
                var yaml = File.ReadAllText(path);
                var info = ParsePackInfo(yaml, Path.GetFileName(path), isCustom: true);
                if (builtInSlugs.Contains(info.Slug))
                    continue;
                var spec = WorkspaceSpecCodec.DeserializeYaml(yaml);
                if (!WorkspaceSpecValidator.Validate(spec).IsValid)
                    continue;
                results.Add(info);
            }
            catch
            {
                // Skip invalid or corrupt user pack files safely.
            }
        }

        return results;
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
            results.Add(ParsePackInfo(yaml, resourceName, isCustom: false));
        }

        if (results.Count == 0)
            throw new InvalidOperationException("No embedded Mailien starter packs found in Mailien.UI.");

        return results;
    }

    private static StarterPackInfo ParsePackInfo(string yaml, string sourceName, bool isCustom)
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
            SpecYaml: yaml,
            IsCustom: isCustom);
    }
}
