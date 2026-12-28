using System.Text;
using System.Text.RegularExpressions;
using Mailien.Specs;

namespace Mailien.UI.Services;

public sealed partial class StarterPackCatalog
{
    static readonly string[] CanonicalOrder =
    [
        "classic-omamail",
        "auto-label-inbox",
        "dev-triage",
        "finance-receipts",
        "hey-screener"
    ];

    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]{1,62}$", RegexOptions.CultureInvariant)]
    private static partial Regex ValidSlugRegex();

    readonly Lock gate = new();
    readonly HashSet<string> builtInSlugs;
    readonly Dictionary<string, StarterPackInfo> bySlug;
    List<StarterPackInfo> packs;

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
        builtInSlugs = list
            .Where(p => !p.IsCustom)
            .Select(p => p.Slug)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        bySlug = [with(StringComparer.OrdinalIgnoreCase)];
        foreach (var p in list)
            bySlug[p.Slug] = p;

        this.packs = SortPacks(bySlug.Values);
    }

    public IReadOnlyList<StarterPackInfo> Packs
    {
        get
        {
            lock (gate)
                return [.. packs];
        }
    }

    public StarterPackInfo DefaultPack
    {
        get
        {
            lock (gate)
            {
                return bySlug.TryGetValue("classic-omamail", out var pack)
                    ? pack
                    : packs[0];
            }
        }
    }

    public bool IsBuiltInSlug(string? slug)
    {
        if (string.IsNullOrWhiteSpace(slug))
            return false;
        lock (gate)
            return builtInSlugs.Contains(slug.Trim());
    }

    public bool TryGet(string? slug, out StarterPackInfo? pack)
    {
        if (string.IsNullOrWhiteSpace(slug))
        {
            pack = null;
            return false;
        }
        lock (gate)
            return bySlug.TryGetValue(slug.Trim(), out pack);
    }

    public static string Slugify(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        var sb = new StringBuilder(raw.Length);
        bool lastWasDash = false;
        foreach (char ch in raw.Trim().ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(ch))
            {
                _ = sb.Append(ch);
                lastWasDash = false;
            }
            else if ((char.IsWhiteSpace(ch) || ch is '-' or '_' or '/' or '.') && sb.Length > 0 && !lastWasDash)
            {
                _ = sb.Append('-');
                lastWasDash = true;
            }
        }

        string slug = sb.ToString().Trim('-');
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

        string trimmedName = (name ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmedName))
            return (false, "Pack name is required.", null);

        string effectiveSlug = string.IsNullOrWhiteSpace(slug)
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
            string errMsg = string.Join("; ", validation.Errors.Select(e => $"{e.Code} ({e.Path}): {e.Message}"));
            return (false, errMsg, null);
        }

        string canonicalYaml = WorkspaceSpecCodec.SerializeYaml(spec);
        if (!string.IsNullOrWhiteSpace(UserPacksDirectory))
        {
            try
            {
                _ = Directory.CreateDirectory(UserPacksDirectory);
                string filePath = GetCustomPackFilePath(UserPacksDirectory, effectiveSlug);
                string tmpPath = $"{filePath}.{Guid.NewGuid():N}.tmp";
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
            Tags: [.. spec.Metadata.Tags],
            SpecYaml: canonicalYaml,
            IsCustom: true);

        lock (gate)
        {
            bySlug[effectiveSlug] = packInfo;
            packs = SortPacks(bySlug.Values);
        }

        CatalogChanged?.Invoke();
        return (true, null, packInfo);
    }

    public bool DeleteCustomPack(string slug)
    {
        if (string.IsNullOrWhiteSpace(slug))
            return false;

        string normalized = slug.Trim();
        lock (gate)
        {
            if (builtInSlugs.Contains(normalized))
                return false;
            if (!bySlug.TryGetValue(normalized, out var existing) || !existing.IsCustom)
                return false;
            _ = bySlug.Remove(normalized);
            packs = SortPacks(bySlug.Values);
        }

        if (!string.IsNullOrWhiteSpace(UserPacksDirectory) && ValidSlugRegex().IsMatch(normalized))
        {
            try
            {
                string filePath = GetCustomPackFilePath(UserPacksDirectory, normalized);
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

    public DateTimeOffset? TryGetCustomPackLastWriteUtc(string? slug)
    {
        if (string.IsNullOrWhiteSpace(UserPacksDirectory) || string.IsNullOrWhiteSpace(slug))
            return null;

        string normalized = Slugify(slug);
        if (!ValidSlugRegex().IsMatch(normalized))
            return null;

        try
        {
            string filePath = GetCustomPackFilePath(UserPacksDirectory, normalized);
            return File.Exists(filePath)
                ? new DateTimeOffset(File.GetLastWriteTimeUtc(filePath), TimeSpan.Zero)
                : null;
        }
        catch
        {
            return null;
        }
    }

    public (bool Ok, string? Error, StarterPackInfo? Pack) UpsertSyncedCustomPack(string slug, string specYaml)
    {
        if (string.IsNullOrWhiteSpace(specYaml))
            return (false, "Workspace spec YAML is empty.", null);

        string normalized = Slugify(slug);
        if (!ValidSlugRegex().IsMatch(normalized))
            return (false, $"Invalid synced pack slug: '{slug}'.", null);

        if (IsBuiltInSlug(normalized))
            return (false, $"'{normalized}' is a built-in pack slug.", null);

        WorkspaceSpec spec;
        try
        {
            spec = WorkspaceSpecCodec.DeserializeYaml(specYaml);
        }
        catch (Exception ex)
        {
            return (false, $"Invalid workspace spec YAML: {ex.Message}", null);
        }

        if (string.IsNullOrWhiteSpace(spec.Metadata.Name))
            spec.Metadata.Name = normalized;
        spec.Metadata.Slug = normalized;
        if (string.IsNullOrWhiteSpace(spec.Metadata.Version))
            spec.Metadata.Version = "1.0.0";
        if (string.IsNullOrWhiteSpace(spec.Metadata.Author))
            spec.Metadata.Author = "Custom";
        if (!spec.Metadata.Tags.Contains("custom", StringComparer.OrdinalIgnoreCase))
            spec.Metadata.Tags.Insert(0, "custom");

        var validation = WorkspaceSpecValidator.Validate(spec);
        if (!validation.IsValid)
        {
            string errMsg = string.Join("; ", validation.Errors.Select(e => $"{e.Code} ({e.Path}): {e.Message}"));
            return (false, errMsg, null);
        }

        string canonicalYaml = WorkspaceSpecCodec.SerializeYaml(spec);
        lock (gate)
        {
            if (bySlug.TryGetValue(normalized, out var existing) &&
                existing.IsCustom &&
                string.Equals(existing.SpecYaml, canonicalYaml, StringComparison.Ordinal))
            {
                return (true, null, existing);
            }
        }

        if (!string.IsNullOrWhiteSpace(UserPacksDirectory))
        {
            try
            {
                _ = Directory.CreateDirectory(UserPacksDirectory);
                string filePath = GetCustomPackFilePath(UserPacksDirectory, normalized);
                string tmpPath = $"{filePath}.{Guid.NewGuid():N}.tmp";
                File.WriteAllText(tmpPath, canonicalYaml, Encoding.UTF8);
                File.Move(tmpPath, filePath, overwrite: true);
            }
            catch (Exception ex)
            {
                return (false, $"Failed to save synced pack file: {ex.Message}", null);
            }
        }

        var packInfo = new StarterPackInfo(
            Slug: normalized,
            Name: spec.Metadata.Name,
            Description: spec.Metadata.Description,
            Version: spec.Metadata.Version,
            Tags: [.. spec.Metadata.Tags],
            SpecYaml: canonicalYaml,
            IsCustom: true);

        lock (gate)
        {
            bySlug[normalized] = packInfo;
            packs = SortPacks(bySlug.Values);
        }

        CatalogChanged?.Invoke();
        return (true, null, packInfo);
    }

    public static StarterPackCatalog LoadFromDirectory(string packsDirectory)
    {
        if (!Directory.Exists(packsDirectory))
            return new StarterPackCatalog();

        var loaded = new List<StarterPackInfo>();
        foreach (string? path in Directory.GetFiles(packsDirectory, "*.mailien.yaml").OrderBy(p => p, StringComparer.Ordinal))
        {
            string yaml = File.ReadAllText(path);
            loaded.Add(ParsePackInfo(yaml, Path.GetFileName(path), isCustom: false));
        }
        return loaded.Count > 0 ? new StarterPackCatalog(loaded) : new StarterPackCatalog();
    }

    static string GetCustomPackFilePath(string directory, string slug)
    {
        string fileName = $"{slug}.mailien.yaml";
        return !string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal)
            ? throw new ArgumentException("Invalid pack slug.", nameof(slug))
            : Path.Combine(directory, fileName);
    }

    static List<StarterPackInfo> SortPacks(IEnumerable<StarterPackInfo> packs) =>
        [.. packs
            .OrderBy(p => p.IsCustom ? 0 : 1)
            .ThenBy(p =>
            {
                int idx = Array.IndexOf(CanonicalOrder, p.Slug);
                return idx >= 0 ? idx : int.MaxValue;
            })
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)];

    static List<StarterPackInfo> LoadEmbeddedAndUserPacks(string? userPacksDirectory)
    {
        var results = LoadEmbeddedPacks();
        var builtInSlugs = results.Select(p => p.Slug).ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(userPacksDirectory) || !Directory.Exists(userPacksDirectory))
            return results;

        foreach (string? path in Directory.GetFiles(userPacksDirectory, "*.mailien.yaml").OrderBy(p => p, StringComparer.Ordinal))
        {
            try
            {
                string yaml = File.ReadAllText(path);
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

    static List<StarterPackInfo> LoadEmbeddedPacks()
    {
        var asm = typeof(StarterPackCatalog).Assembly;
        var results = new List<StarterPackInfo>();

        foreach (string? resourceName in asm.GetManifestResourceNames()
                     .Where(n => n.StartsWith("Mailien.UI.Packs.", StringComparison.Ordinal) &&
                                 n.EndsWith(".mailien.yaml", StringComparison.Ordinal))
                     .OrderBy(n => n, StringComparer.Ordinal))
        {
            using var stream = asm.GetManifestResourceStream(resourceName);
            if (stream is null)
                continue;

            using var reader = new StreamReader(stream);
            string yaml = reader.ReadToEnd();
            results.Add(ParsePackInfo(yaml, resourceName, isCustom: false));
        }

        return results.Count == 0 ? throw new InvalidOperationException("No embedded Mailien starter packs found in Mailien.UI.") : results;
    }

    static StarterPackInfo ParsePackInfo(string yaml, string sourceName, bool isCustom)
    {
        var spec = WorkspaceSpecCodec.DeserializeYaml(yaml);
        string fallbackSlug = Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(sourceName));
        string slug = string.IsNullOrWhiteSpace(spec.Metadata.Slug) ? fallbackSlug : spec.Metadata.Slug;
        string name = string.IsNullOrWhiteSpace(spec.Metadata.Name) ? slug : spec.Metadata.Name;
        return new StarterPackInfo(
            Slug: slug,
            Name: name,
            Description: spec.Metadata.Description,
            Version: spec.Metadata.Version,
            Tags: [.. spec.Metadata.Tags],
            SpecYaml: yaml,
            IsCustom: isCustom);
    }
}
