using Mailien.Domain;

namespace Mailien.Crypto;

public static class CloudSyncMerger
{
    public static SyncableStateSnapshot Merge(SyncableStateSnapshot baseState, SyncableStateSnapshot incoming)
    {
        ArgumentNullException.ThrowIfNull(baseState);
        ArgumentNullException.ThrowIfNull(incoming);

        // 1. Trusted senders (LWW by CreatedAt)
        var trusted = new Dictionary<string, ScamTrustedSender>(StringComparer.Ordinal);
        foreach (var t in baseState.ScamTrustedSenders)
        {
            string key = t.SenderEmail.Trim().ToLowerInvariant();
            if (key.Length == 0) continue;
            if (!trusted.TryGetValue(key, out var existing) || t.CreatedAt >= existing.CreatedAt)
                trusted[key] = t with { SenderEmail = key };
        }
        foreach (var t in incoming.ScamTrustedSenders)
        {
            string key = t.SenderEmail.Trim().ToLowerInvariant();
            if (key.Length == 0) continue;
            if (!trusted.TryGetValue(key, out var existing) || t.CreatedAt >= existing.CreatedAt)
                trusted[key] = t with { SenderEmail = key };
        }

        // 2. Blocked entries (LWW by CreatedAt; never carry RemoteRuleId)
        var blocked = new Dictionary<(string Kind, string Value), ScamBlockedEntry>();
        void AddBlocked(ScamBlockedEntry b)
        {
            string kind = b.Kind.Trim().ToLowerInvariant();
            if (kind is not ("sender" or "domain")) return;
            string val = b.Value.Trim().ToLowerInvariant();
            if (kind == "domain") val = val.TrimStart('@');
            if (val.Length == 0) return;

            var normalized = b with { Kind = kind, Value = val, Reason = b.Reason.Trim(), RemoteRuleId = null };
            if (!blocked.TryGetValue((kind, val), out var existing))
            {
                blocked[(kind, val)] = normalized;
            }
            else if (normalized.CreatedAt >= existing.CreatedAt)
            {
                string reason = normalized.Reason.Length > 0 ? normalized.Reason : existing.Reason;
                blocked[(kind, val)] = normalized with { Reason = reason };
            }
        }
        foreach (var b in baseState.ScamBlockedEntries) AddBlocked(b);
        foreach (var b in incoming.ScamBlockedEntries) AddBlocked(b);

        // 3. Remote image allowlist (LWW by CreatedAt)
        var allowlist = new Dictionary<(string Kind, string Value), RemoteImageAllowEntry>();
        void AddAllow(RemoteImageAllowEntry a)
        {
            string kind = a.Kind.Trim().ToLowerInvariant();
            if (kind is not ("sender" or "thread")) return;
            string val = kind == "sender" ? a.Value.Trim().ToLowerInvariant() : a.Value.Trim();
            if (val.Length == 0) return;
            if (!allowlist.TryGetValue((kind, val), out var existing) || a.CreatedAt >= existing.CreatedAt)
                allowlist[(kind, val)] = a with { Kind = kind, Value = val };
        }
        foreach (var a in baseState.RemoteImageAllowlist) AddAllow(a);
        foreach (var a in incoming.RemoteImageAllowlist) AddAllow(a);

        // 4. Scam user verdicts (LWW by CheckedAt)
        var verdicts = new Dictionary<string, ScamUserVerdictEntry>(StringComparer.Ordinal);
        void AddVerdict(ScamUserVerdictEntry v)
        {
            string msgId = v.MessageId.Trim();
            string verdict = v.UserVerdict.Trim().ToLowerInvariant();
            if (msgId.Length == 0 || verdict is not ("safe" or "scam")) return;
            if (!verdicts.TryGetValue(msgId, out var existing) || v.CheckedAt >= existing.CheckedAt)
                verdicts[msgId] = v with { MessageId = msgId, UserVerdict = verdict };
        }
        foreach (var v in baseState.ScamUserVerdicts) AddVerdict(v);
        foreach (var v in incoming.ScamUserVerdicts) AddVerdict(v);

        // 5. STRICT 14-key preference allowlist (LWW by ExportedAtMs)
        var prefs = new Dictionary<string, string>(StringComparer.Ordinal);
        var baseSafe = SyncableStateSnapshot.FilterSafePreferences(baseState.Preferences);
        var incSafe = SyncableStateSnapshot.FilterSafePreferences(incoming.Preferences);
        if (incoming.ExportedAtMs >= baseState.ExportedAtMs)
        {
            foreach (var (k, v) in baseSafe) prefs[k] = v;
            foreach (var (k, v) in incSafe) prefs[k] = v;
        }
        else
        {
            foreach (var (k, v) in incSafe) prefs[k] = v;
            foreach (var (k, v) in baseSafe) prefs[k] = v;
        }

        // 6. Workspace specs (immutable by Id; newest active revision wins)
        var specs = new Dictionary<string, SpecRevisionRecord>(StringComparer.Ordinal);
        SpecRevisionRecord? activeSpec = null;
        void AddSpec(SpecRevisionRecord s)
        {
            if (string.IsNullOrWhiteSpace(s.Id)) return;
            _ = specs.TryAdd(s.Id, s with { IsActive = false });
            if (s.IsActive && (activeSpec is null || s.CreatedAt > activeSpec.CreatedAt))
                activeSpec = s;
        }
        foreach (var s in baseState.WorkspaceSpecs) AddSpec(s);
        foreach (var s in incoming.WorkspaceSpecs) AddSpec(s);
        if (activeSpec is not null && specs.TryGetValue(activeSpec.Id, out var existingActive))
            specs[activeSpec.Id] = existingActive with { IsActive = true };

        // 7. Installed packs (LWW by UpdatedAt; preserve SpecYaml/IsCustom and respect Deleted tombstones)
        var packs = new Dictionary<string, SyncedPackRef>(StringComparer.Ordinal);
        void AddPack(SyncedPackRef p)
        {
            if (string.IsNullOrWhiteSpace(p.Slug)) return;
            var normalized = p.Deleted ? p with { Enabled = false, SpecYaml = null } : p;
            if (!packs.TryGetValue(normalized.Slug, out var existing))
            {
                packs[normalized.Slug] = normalized;
                return;
            }

            if (normalized.UpdatedAt >= existing.UpdatedAt)
            {
                bool isCustom = normalized.IsCustom || existing.IsCustom;
                packs[normalized.Slug] = normalized.Deleted
                    ? normalized with { Enabled = false, SpecYaml = null, IsCustom = isCustom }
                    : normalized with
                    {
                        SpecYaml = !string.IsNullOrWhiteSpace(normalized.SpecYaml) ? normalized.SpecYaml : existing.SpecYaml,
                        IsCustom = isCustom
                    };
            }
            else if (!existing.Deleted &&
                     string.IsNullOrWhiteSpace(existing.SpecYaml) &&
                     !string.IsNullOrWhiteSpace(normalized.SpecYaml))
            {
                packs[normalized.Slug] = existing with
                {
                    SpecYaml = normalized.SpecYaml,
                    IsCustom = existing.IsCustom || normalized.IsCustom
                };
            }
        }
        foreach (var p in baseState.InstalledPacks) AddPack(p);
        foreach (var p in incoming.InstalledPacks) AddPack(p);

        // 8. Keymaps (LWW by ExportedAtMs)
        var keymaps = new Dictionary<string, string>(StringComparer.Ordinal);
        if (incoming.ExportedAtMs >= baseState.ExportedAtMs)
        {
            foreach (var (k, v) in baseState.Keymaps) keymaps[k] = v;
            foreach (var (k, v) in incoming.Keymaps) keymaps[k] = v;
        }
        else
        {
            foreach (var (k, v) in incoming.Keymaps) keymaps[k] = v;
            foreach (var (k, v) in baseState.Keymaps) keymaps[k] = v;
        }

        // 9. Annotations (LWW by UpdatedAt)
        var annotations = new Dictionary<(string, string, string), AnnotationRecord>();
        void AddAnnotation(AnnotationRecord ann)
        {
            if (string.IsNullOrWhiteSpace(ann.EntityType) ||
                string.IsNullOrWhiteSpace(ann.EntityId) ||
                string.IsNullOrWhiteSpace(ann.Namespace))
            {
                return;
            }

            var key = (ann.EntityType, ann.EntityId, ann.Namespace);
            if (!annotations.TryGetValue(key, out var existing) || ann.UpdatedAt >= existing.UpdatedAt)
                annotations[key] = ann;
        }
        foreach (var a in baseState.Annotations) AddAnnotation(a);
        foreach (var a in incoming.Annotations) AddAnnotation(a);

        // 10. Synced accounts (LWW by UpdatedAt; preserve secrets unless deleted)
        var accounts = new Dictionary<string, SyncedAccountEntry>(StringComparer.Ordinal);
        void AddAccount(SyncedAccountEntry acc)
        {
            if (string.IsNullOrWhiteSpace(acc.Id))
                return;

            var normalized = acc.Deleted
                ? acc with { Enabled = false, Secrets = null }
                : acc;
            if (!accounts.TryGetValue(normalized.Id, out var existing))
            {
                accounts[normalized.Id] = normalized;
                return;
            }

            if (normalized.UpdatedAt >= existing.UpdatedAt)
            {
                accounts[normalized.Id] = normalized.Deleted
                    ? normalized with { Enabled = false, Secrets = null }
                    : normalized with
                    {
                        Secrets = normalized.Secrets is { Count: > 0 } ? normalized.Secrets : existing.Secrets
                    };
            }
            else if (!existing.Deleted &&
                     (existing.Secrets is null || existing.Secrets.Count == 0) &&
                     normalized.Secrets is { Count: > 0 })
            {
                accounts[normalized.Id] = existing with { Secrets = normalized.Secrets };
            }
        }
        foreach (var a in baseState.Accounts) AddAccount(a);
        foreach (var a in incoming.Accounts) AddAccount(a);

        return new SyncableStateSnapshot
        {
            SchemaVersion = Math.Max(baseState.SchemaVersion, incoming.SchemaVersion),
            ExportedAtMs = Math.Max(baseState.ExportedAtMs, incoming.ExportedAtMs),
            ScamTrustedSenders = [.. trusted.Values.OrderBy(t => t.SenderEmail, StringComparer.Ordinal)],
            ScamBlockedEntries = [.. blocked.Values.OrderBy(b => b.Kind, StringComparer.Ordinal).ThenBy(b => b.Value, StringComparer.Ordinal)],
            RemoteImageAllowlist = [.. allowlist.Values.OrderBy(a => a.Kind, StringComparer.Ordinal).ThenBy(a => a.Value, StringComparer.Ordinal)],
            ScamUserVerdicts = [.. verdicts.Values.OrderBy(v => v.CheckedAt).ThenBy(v => v.MessageId, StringComparer.Ordinal)],
            Preferences = prefs,
            WorkspaceSpecs = [.. specs.Values.OrderBy(s => s.CreatedAt).ThenBy(s => s.Id, StringComparer.Ordinal)],
            InstalledPacks = [.. packs.Values.OrderBy(p => p.Slug, StringComparer.Ordinal)],
            Keymaps = keymaps,
            Annotations = [.. annotations.Values.OrderBy(a => a.EntityType, StringComparer.Ordinal)
                .ThenBy(a => a.EntityId, StringComparer.Ordinal)
                .ThenBy(a => a.Namespace, StringComparer.Ordinal)],
            Accounts = [.. accounts.Values.OrderBy(a => a.CreatedAt).ThenBy(a => a.Id, StringComparer.Ordinal)]
        };
    }
}
