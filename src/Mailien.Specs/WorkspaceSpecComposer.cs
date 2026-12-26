namespace Mailien.Specs;

/// <summary>
/// Composes a base display/layout <see cref="WorkspaceSpec"/> with zero or more enabled
/// add-on/overlay packs (merging their rules, lenses, MCP exports, and declared capabilities
/// while preserving the base pack's perspectives, theme, keymaps, and context menus).
/// </summary>
public static class WorkspaceSpecComposer
{
    public static WorkspaceSpec Compose(
        WorkspaceSpec baseSpec,
        IReadOnlyList<WorkspaceSpec>? overlaySpecs)
    {
        ArgumentNullException.ThrowIfNull(baseSpec);

        // Deep-clone via canonical YAML so callers cannot accidentally mutate cached pack instances.
        var composed = WorkspaceSpecCodec.DeserializeYaml(WorkspaceSpecCodec.SerializeYaml(baseSpec));
        if (overlaySpecs is null || overlaySpecs.Count == 0)
            return composed;

        string? baseSlug = baseSpec.Metadata.Slug?.Trim();
        var seenRuleIds = new HashSet<string>(
            composed.Rules.Select(r => r.Id).Where(id => !string.IsNullOrWhiteSpace(id)),
            StringComparer.OrdinalIgnoreCase);
        var seenLensIds = new HashSet<string>(
            composed.Lenses.Select(l => l.Id).Where(id => !string.IsNullOrWhiteSpace(id)),
            StringComparer.OrdinalIgnoreCase);
        var seenMcpIds = new HashSet<string>(
            composed.McpExports.Select(m => m.Id).Where(id => !string.IsNullOrWhiteSpace(id)),
            StringComparer.OrdinalIgnoreCase);
        var seenCapabilities = new HashSet<string>(
            composed.DeclaredCapabilities.Where(c => !string.IsNullOrWhiteSpace(c)),
            StringComparer.OrdinalIgnoreCase);

        foreach (var rawOverlay in overlaySpecs)
        {
            if (rawOverlay is null)
                continue;

            string? overlaySlug = rawOverlay.Metadata.Slug?.Trim();
            if (!string.IsNullOrWhiteSpace(baseSlug) &&
                !string.IsNullOrWhiteSpace(overlaySlug) &&
                string.Equals(baseSlug, overlaySlug, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var overlay = WorkspaceSpecCodec.DeserializeYaml(WorkspaceSpecCodec.SerializeYaml(rawOverlay));

            foreach (var rule in overlay.Rules)
            {
                if (string.IsNullOrWhiteSpace(rule.Id) || seenRuleIds.Add(rule.Id))
                    composed.Rules.Add(rule);
            }

            foreach (var lens in overlay.Lenses)
            {
                if (string.IsNullOrWhiteSpace(lens.Id) || seenLensIds.Add(lens.Id))
                    composed.Lenses.Add(lens);
            }

            foreach (var export in overlay.McpExports)
            {
                if (string.IsNullOrWhiteSpace(export.Id) || seenMcpIds.Add(export.Id))
                    composed.McpExports.Add(export);
            }

            foreach (string cap in overlay.DeclaredCapabilities)
            {
                if (!string.IsNullOrWhiteSpace(cap) && seenCapabilities.Add(cap))
                    composed.DeclaredCapabilities.Add(cap);
            }
        }

        return composed;
    }
}
