using Mailien.Domain;
using Mailien.Domain.Contracts;
using Mailien.Specs;

namespace Mailien.UI.Services;

public sealed class WorkspaceStateService
{
    readonly ILocalStore? localStore;
    readonly Lock persistGate = new();
    readonly Lock visibleThreadsGate = new();
    readonly List<(string SourceId, IReadOnlyList<string> ThreadIds)> visibleThreadLists = [];
    Task persistChain = Task.CompletedTask;
    readonly List<SpecHistoryEntry> history = [];
    readonly List<string> enabledOverlaySlugs = [];
    Dictionary<string, string> hostThemeTokens = [with(StringComparer.Ordinal)];

    public event Action? Changed;
    public event Action? DataChanged;

    public WorkspaceStateService(StarterPackCatalog? packCatalog = null, ILocalStore? localStore = null)
    {
        PackCatalog = packCatalog ?? new StarterPackCatalog();
        this.localStore = localStore;
        var defaultPack = PackCatalog.DefaultPack;
        ActiveSpecYaml = defaultPack.SpecYaml;
        BaseSpec = WorkspaceSpecCodec.DeserializeYaml(defaultPack.SpecYaml);
        ActiveSpec = BaseSpec;
        ActivePerspectiveId = ActiveSpec.Perspectives.FirstOrDefault()?.Id ?? string.Empty;
        _ = PushHistoryEntry(ActiveSpecYaml, "pack", $"Loaded {defaultPack.Name}", revisionId: null);
    }

    public string? SculptorDraftPrompt { get; private set; }
    public int SculptorPromptRevision { get; private set; }

    public StarterPackCatalog PackCatalog { get; }
    public WorkspaceSpec BaseSpec { get; private set; }
    public WorkspaceSpec ActiveSpec { get; private set; }
    public string ActiveSpecYaml { get; private set; }
    public string EffectiveSpecYaml =>
        enabledOverlaySlugs.Count == 0
            ? ActiveSpecYaml
            : WorkspaceSpecCodec.SerializeYaml(ActiveSpec);
    public IReadOnlyList<string> EnabledOverlayPackSlugs => enabledOverlaySlugs.AsReadOnly();
    public IReadOnlyList<StarterPackInfo> ActiveOverlayPacks
    {
        get
        {
            string? baseSlug = BaseSpec.Metadata.Slug;
            var list = new List<StarterPackInfo>();
            foreach (string slug in enabledOverlaySlugs)
            {
                if (!string.IsNullOrWhiteSpace(baseSlug) &&
                    string.Equals(slug, baseSlug, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (PackCatalog.TryGet(slug, out var pack) && pack is not null)
                    list.Add(pack);
            }
            return list;
        }
    }
    public IReadOnlyList<SpecHistoryEntry> History => history.AsReadOnly();
    public int HistoryIndex { get; private set; } = -1;
    public bool CanUndo => HistoryIndex > 0;
    public bool CanRedo => HistoryIndex >= 0 && HistoryIndex < history.Count - 1;
    public string ActivePerspectiveId { get; private set; } = string.Empty;

    public PerspectiveSpec? ActivePerspective =>
        ActiveSpec.Perspectives.FirstOrDefault(p => string.Equals(p.Id, ActivePerspectiveId, StringComparison.Ordinal))
        ?? ActiveSpec.Perspectives.FirstOrDefault();

    public string Breakpoint { get; private set; } = "desktop";
    public bool IsMobile => string.Equals(Breakpoint, "mobile", StringComparison.OrdinalIgnoreCase);
    public bool IsMobileReaderOpen { get; private set; }
    public bool IsMobileScopesOpen { get; private set; }
    public string? SelectedThreadId { get; private set; }
    public string? SelectedMessageId { get; private set; }
    public string SearchQuery { get; private set; } = string.Empty;
    public bool IsPackPickerOpen { get; private set; }
    public bool PackPickerStartInSaveMode { get; private set; }
    public bool IsSculptorOpen { get; private set; }
    public bool IsComposeOpen { get; private set; }
    public UiComposeRequest? ActiveComposeRequest { get; private set; }
    public int ComposeRequestRevision { get; private set; }
    public bool IsSettingsOpen { get; private set; }
    public string ActiveSettingsTab { get; private set; } = "ai";
    public UiThreadContextMenuState? ContextMenu { get; private set; }
    public LensSpec? InspectedLens { get; private set; }
    public string? StatusMessage { get; private set; }
    public ThemePalette ThemePalette { get; private set; } = ThemePalette.DefaultDark;

    public IReadOnlyDictionary<string, string> EffectiveThemeTokens
    {
        get
        {
            var tokens = new Dictionary<string, string>(ThemePalette.ToCssVariables(), StringComparer.Ordinal);
            foreach (var (k, v) in hostThemeTokens)
            {
                if (!string.IsNullOrWhiteSpace(v))
                    tokens[k] = v;
            }
            if (!string.IsNullOrWhiteSpace(ActiveSpec.Theme.Accent))
                tokens["--accent"] = ActiveSpec.Theme.Accent;
            foreach (var (k, v) in ActiveSpec.Theme.Tokens)
            {
                string cssKey = k.StartsWith("--", StringComparison.Ordinal) ? k : $"--{k}";
                if (!string.IsNullOrWhiteSpace(v))
                    tokens[cssKey] = v;
            }
            tokens["--font-scale"] = ActiveSpec.Theme.FontScale.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
            return tokens;
        }
    }

    public SpecValidationResult ApplySpec(WorkspaceSpec spec, string summary, string source = "manual")
    {
        ArgumentNullException.ThrowIfNull(spec);
        var validation = WorkspaceSpecValidator.Validate(spec);
        if (!validation.IsValid)
            return validation;

        string canonicalYaml = WorkspaceSpecCodec.SerializeYaml(spec);
        var cloned = WorkspaceSpecCodec.DeserializeYaml(canonicalYaml);
        CommitSpec(cloned, canonicalYaml, summary, source);
        return validation;
    }

    public SpecValidationResult ApplySpecYaml(string specYaml, string summary, string source = "manual")
    {
        if (string.IsNullOrWhiteSpace(specYaml))
        {
            return new SpecValidationResult(
                false,
                [new SpecValidationIssue("MLNSTATE001", "spec", "Spec YAML cannot be empty.")],
                []);
        }

        WorkspaceSpec parsed;
        try
        {
            parsed = WorkspaceSpecCodec.DeserializeYaml(specYaml);
        }
        catch (Exception ex)
        {
            return new SpecValidationResult(
                false,
                [new SpecValidationIssue("MLNSTATE002", "spec", $"YAML parse error: {ex.Message}")],
                []);
        }

        var validation = WorkspaceSpecValidator.Validate(parsed);
        if (!validation.IsValid)
            return validation;

        string canonicalYaml = WorkspaceSpecCodec.SerializeYaml(parsed);
        var cloned = WorkspaceSpecCodec.DeserializeYaml(canonicalYaml);
        CommitSpec(cloned, canonicalYaml, summary, source);
        return validation;
    }

    public async Task FlushPersistenceAsync(CancellationToken ct = default)
    {
        Task pending;
        lock (persistGate)
        {
            pending = persistChain;
        }
        await pending.WaitAsync(ct).ConfigureAwait(false);
    }

    public async Task LoadPersistedRevisionsAsync(CancellationToken ct = default)
    {
        if (localStore is null)
            return;

        await FlushPersistenceAsync(ct).ConfigureAwait(false);

        // Restore persisted custom packs, deletion tombstones, and add-on/overlay packs (from local SQLite or E2EE cloud sync).
        var installedPacks = await localStore.GetInstalledPacksAsync(ct).ConfigureAwait(false);
        foreach (var installed in installedPacks)
        {
            if (PackCatalog.IsBuiltInSlug(installed.Slug))
                continue;
            if (!installed.IsCustom && string.IsNullOrWhiteSpace(installed.SpecYaml))
                continue;

            if (installed.Deleted)
                _ = PackCatalog.DeleteCustomPack(installed.Slug);
            else if (!string.IsNullOrWhiteSpace(installed.SpecYaml))
                _ = PackCatalog.UpsertSyncedCustomPack(installed.Slug, installed.SpecYaml);
        }

        await EnsureLocalCustomPacksPersistedAsync(ct).ConfigureAwait(false);

        enabledOverlaySlugs.Clear();
        foreach (var installed in installedPacks.Where(p => p.Enabled && !p.Deleted))
        {
            if (PackCatalog.TryGet(installed.Slug, out var known) && known is not null &&
                !enabledOverlaySlugs.Contains(known.Slug, StringComparer.OrdinalIgnoreCase))
            {
                enabledOverlaySlugs.Add(known.Slug);
            }
        }

        var revisions = await localStore.ListSpecRevisionsAsync(limit: 100, ct).ConfigureAwait(false);
        if (revisions.Count == 0)
        {
            RecomposeActiveSpec();
            if (history.Count == 0)
                return;

            var initial = history[0];
            string revId = string.IsNullOrWhiteSpace(initial.RevisionId)
                ? NewRevisionId()
                : initial.RevisionId;
            if (!string.Equals(initial.RevisionId, revId, StringComparison.Ordinal))
            {
                history[0] = initial with { RevisionId = revId };
                initial = history[0];
            }

            await localStore.AddSpecRevisionAsync(
                new SpecRevisionRecord(
                    initial.RevisionId!,
                    initial.SpecYaml,
                    initial.Sha256,
                    initial.Source,
                    initial.Summary,
                    initial.Timestamp,
                    IsActive: true),
                ct).ConfigureAwait(false);
            Changed?.Invoke();
            return;
        }

        var ordered = revisions
            .OrderBy(r => r.CreatedAt)
            .ThenBy(r => r.Id, StringComparer.Ordinal)
            .ToList();

        var entries = new List<SpecHistoryEntry>(ordered.Count);
        for (int i = 0; i < ordered.Count; i++)
        {
            var rev = ordered[i];
            string sha = string.IsNullOrWhiteSpace(rev.Sha256)
                ? WorkspaceSpecCodec.ComputeSha256Hex(rev.SpecYaml)
                : rev.Sha256;
            string summary = string.IsNullOrWhiteSpace(rev.Summary)
                ? $"Revision ({rev.Source})"
                : rev.Summary;
            entries.Add(new SpecHistoryEntry(i, rev.SpecYaml, sha, rev.Source, summary, rev.CreatedAt, rev.Id));
        }

        string? activeId = ordered.LastOrDefault(r => r.IsActive)?.Id;
        if (string.IsNullOrWhiteSpace(activeId))
        {
            var activeRev = await localStore.GetActiveSpecRevisionAsync(ct).ConfigureAwait(false);
            activeId = activeRev?.Id;
        }

        int targetIdx = !string.IsNullOrWhiteSpace(activeId)
            ? entries.FindIndex(e => string.Equals(e.RevisionId, activeId, StringComparison.Ordinal))
            : -1;
        if (targetIdx < 0)
            targetIdx = entries.Count - 1;

        int resolvedIdx = -1;
        WorkspaceSpec? resolvedSpec = null;
        string? resolvedYaml = null;

        if (TryDeserializeValidSpec(entries[targetIdx].SpecYaml, out var preferredSpec, out string? preferredYaml))
        {
            resolvedIdx = targetIdx;
            resolvedSpec = preferredSpec;
            resolvedYaml = preferredYaml;
        }
        else
        {
            for (int i = entries.Count - 1; i >= 0; i--)
            {
                if (i == targetIdx)
                    continue;
                if (TryDeserializeValidSpec(entries[i].SpecYaml, out var fallbackSpec, out string? fallbackYaml))
                {
                    resolvedIdx = i;
                    resolvedSpec = fallbackSpec;
                    resolvedYaml = fallbackYaml;
                    break;
                }
            }
        }

        if (resolvedSpec is not null && resolvedYaml is not null && resolvedIdx >= 0)
        {
            history.Clear();
            history.AddRange(entries);
            HistoryIndex = resolvedIdx;
            BaseSpec = resolvedSpec;
            ActiveSpecYaml = resolvedYaml;
            RecomposeActiveSpec();
            if (!ActiveSpec.Perspectives.Any(p => string.Equals(p.Id, ActivePerspectiveId, StringComparison.Ordinal)))
                ActivePerspectiveId = ActiveSpec.Perspectives.FirstOrDefault()?.Id ?? string.Empty;

            if (resolvedIdx != targetIdx)
                StatusMessage = $"Fell back to valid revision: {entries[resolvedIdx].Summary}";
        }
        else
        {
            var defaultPack = PackCatalog.DefaultPack;
            ActiveSpecYaml = defaultPack.SpecYaml;
            BaseSpec = WorkspaceSpecCodec.DeserializeYaml(defaultPack.SpecYaml);
            RecomposeActiveSpec();
            ActivePerspectiveId = ActiveSpec.Perspectives.FirstOrDefault()?.Id ?? string.Empty;
            history.Clear();
            HistoryIndex = -1;
            _ = PushHistoryEntry(ActiveSpecYaml, "pack", $"Loaded {defaultPack.Name}", revisionId: null);
            StatusMessage = $"Persisted revisions were invalid; loaded {defaultPack.Name}.";
        }

        Changed?.Invoke();
    }

    public bool Undo() => CanUndo && RestoreHistoryIndexCore(HistoryIndex - 1, entry => $"Undid to: {entry.Summary}");

    public bool Redo() => CanRedo && RestoreHistoryIndexCore(HistoryIndex + 1, entry => $"Redid to: {entry.Summary}");

    public bool RestoreHistoryIndex(int index)
        => RestoreHistoryIndexCore(index, entry => $"Restored: {entry.Summary}");

    public bool RestoreRevision(string revisionId)
    {
        if (string.IsNullOrWhiteSpace(revisionId))
            return false;

        int idx = history.FindIndex(e => string.Equals(e.RevisionId, revisionId, StringComparison.Ordinal));
        return idx >= 0 && RestoreHistoryIndex(idx);
    }

    public bool SwitchStarterPack(string slug)
    {
        if (!PackCatalog.TryGet(slug, out var pack) || pack is null)
            return false;

        var res = ApplySpecYaml(pack.SpecYaml, $"Switched layout pack: {pack.Name}", source: "pack");
        if (!res.IsValid)
            return false;

        IsPackPickerOpen = false;
        Changed?.Invoke();
        return true;
    }

    public bool IsOverlayPackEnabled(string? slug) => !string.IsNullOrWhiteSpace(slug)
            && enabledOverlaySlugs.Any(s => string.Equals(s, slug.Trim(), StringComparison.OrdinalIgnoreCase));

    public bool SetOverlayPackEnabled(string slug, bool enabled)
    {
        if (!PackCatalog.TryGet(slug, out var pack) || pack is null)
            return false;

        bool alreadyEnabled = IsOverlayPackEnabled(pack.Slug);
        if (alreadyEnabled == enabled)
            return true;

        if (enabled)
            enabledOverlaySlugs.Add(pack.Slug);
        else
            _ = enabledOverlaySlugs.RemoveAll(s => string.Equals(s, pack.Slug, StringComparison.OrdinalIgnoreCase));

        RecomposeActiveSpec();

        string sha = WorkspaceSpecCodec.ComputeSha256Hex(pack.SpecYaml);
        var packRef = new SyncedPackRef(
            pack.Slug,
            pack.Version,
            sha,
            enabled,
            DateTimeOffset.UtcNow,
            SpecYaml: pack.IsCustom ? pack.SpecYaml : null,
            IsCustom: pack.IsCustom,
            Deleted: false);
        EnqueuePersistence(store => store.UpsertInstalledPackAsync(packRef));

        StatusMessage = enabled
            ? $"Enabled rules & lenses from {pack.Name}"
            : $"Disabled rules & lenses from {pack.Name}";
        Changed?.Invoke();
        return true;
    }

    public bool ToggleOverlayPack(string slug) =>
        SetOverlayPackEnabled(slug, !IsOverlayPackEnabled(slug));

    public (bool Ok, string? Error, StarterPackInfo? Pack) SaveCurrentWorkspaceAsPack(
        string name,
        string? slug = null,
        string? description = null,
        IReadOnlyList<string>? tags = null,
        bool includeOverlayRules = true,
        bool activateAfterSave = true,
        string? onlyPerspectiveId = null,
        bool includeRulesAndLenses = true)
    {
        string sourceYaml = includeRulesAndLenses && includeOverlayRules ? EffectiveSpecYaml : ActiveSpecYaml;

        WorkspaceSpec spec;
        try
        {
            spec = WorkspaceSpecCodec.DeserializeYaml(sourceYaml);
        }
        catch (Exception ex)
        {
            return (false, $"Could not read current workspace spec: {ex.Message}", null);
        }

        if (!string.IsNullOrWhiteSpace(onlyPerspectiveId))
        {
            var matched = spec.Perspectives.FirstOrDefault(p =>
                string.Equals(p.Id, onlyPerspectiveId.Trim(), StringComparison.Ordinal));
            if (matched is null)
                return (false, $"View '{onlyPerspectiveId}' was not found in the active workspace.", null);

            matched.Shortcut = "Ctrl+1";
            spec.Perspectives = [matched];
        }

        if (!includeRulesAndLenses)
        {
            spec.Rules = [];
            spec.Lenses = [];
            spec.McpExports = [];
            spec.DeclaredCapabilities = ["read:mail"];
        }

        string preparedYaml = WorkspaceSpecCodec.SerializeYaml(spec);
        var (ok, error, pack) = PackCatalog.SaveCustomPack(preparedYaml, name, slug, description, tags);
        if (!ok || pack is null)
            return (false, error ?? "Could not save custom pack.", null);

        string sha = WorkspaceSpecCodec.ComputeSha256Hex(pack.SpecYaml);
        var packRef = new SyncedPackRef(
            pack.Slug,
            pack.Version,
            sha,
            IsOverlayPackEnabled(pack.Slug),
            DateTimeOffset.UtcNow,
            SpecYaml: pack.SpecYaml,
            IsCustom: true,
            Deleted: false);
        EnqueuePersistence(store => store.UpsertInstalledPackAsync(packRef));

        if (activateAfterSave)
        {
            var res = ApplySpecYaml(pack.SpecYaml, $"Saved custom pack: {pack.Name}", source: "pack");
            if (!res.IsValid)
                return (false, string.Join("; ", res.Errors.Select(e => e.Message)), null);
        }
        else
        {
            StatusMessage = $"Saved custom pack: {pack.Name}";
            Changed?.Invoke();
        }

        return (true, null, pack);
    }

    public async Task EnsureLocalCustomPacksPersistedAsync(CancellationToken ct = default)
    {
        if (localStore is null)
            return;

        var installed = await localStore.GetInstalledPacksAsync(ct).ConfigureAwait(false);
        var bySlug = installed.ToDictionary(p => p.Slug, p => p, StringComparer.OrdinalIgnoreCase);

        foreach (var pack in PackCatalog.Packs.Where(p => p.IsCustom))
        {
            string sha = WorkspaceSpecCodec.ComputeSha256Hex(pack.SpecYaml);
            if (!bySlug.TryGetValue(pack.Slug, out var row))
            {
                var updatedAt = PackCatalog.TryGetCustomPackLastWriteUtc(pack.Slug) ?? DateTimeOffset.UtcNow;
                await localStore.UpsertInstalledPackAsync(
                    new SyncedPackRef(
                        pack.Slug,
                        pack.Version,
                        sha,
                        IsOverlayPackEnabled(pack.Slug),
                        updatedAt,
                        SpecYaml: pack.SpecYaml,
                        IsCustom: true,
                        Deleted: false),
                    ct).ConfigureAwait(false);
            }
            else if (!row.Deleted && string.IsNullOrWhiteSpace(row.SpecYaml))
            {
                await localStore.UpsertInstalledPackAsync(
                    row with
                    {
                        Version = pack.Version,
                        Sha256 = sha,
                        SpecYaml = pack.SpecYaml,
                        IsCustom = true,
                        Deleted = false,
                        UpdatedAt = DateTimeOffset.UtcNow
                    },
                    ct).ConfigureAwait(false);
            }
        }
    }

    public bool DeleteCustomPack(string slug)
    {
        if (string.IsNullOrWhiteSpace(slug))
            return false;

        string normalized = slug.Trim();
        if (!PackCatalog.TryGet(normalized, out var existing) || existing is null || !existing.IsCustom)
            return false;

        string version = existing.Version;
        string sha = WorkspaceSpecCodec.ComputeSha256Hex(existing.SpecYaml);
        if (IsOverlayPackEnabled(existing.Slug))
        {
            _ = enabledOverlaySlugs.RemoveAll(s => string.Equals(s, existing.Slug, StringComparison.OrdinalIgnoreCase));
            RecomposeActiveSpec();
        }

        bool deleted = PackCatalog.DeleteCustomPack(existing.Slug);
        if (deleted)
        {
            var tombstone = new SyncedPackRef(
                existing.Slug,
                version,
                sha,
                Enabled: false,
                DateTimeOffset.UtcNow,
                SpecYaml: null,
                IsCustom: true,
                Deleted: true);
            EnqueuePersistence(store => store.UpsertInstalledPackAsync(tombstone));

            StatusMessage = $"Deleted custom pack: {existing.Slug}";
            Changed?.Invoke();
        }
        return deleted;
    }

    public void SetPerspective(string perspectiveId)
    {
        if (ActiveSpec.Perspectives.Any(p => string.Equals(p.Id, perspectiveId, StringComparison.Ordinal)))
        {
            ActivePerspectiveId = perspectiveId;
            IsMobileReaderOpen = false;
            IsMobileScopesOpen = false;
            Changed?.Invoke();
        }
    }

    public bool SelectPerspectiveByIndex(int oneBasedIndex)
    {
        int idx = oneBasedIndex - 1;
        if (idx < 0 || idx >= ActiveSpec.Perspectives.Count)
            return false;

        ActivePerspectiveId = ActiveSpec.Perspectives[idx].Id;
        IsMobileReaderOpen = false;
        IsMobileScopesOpen = false;
        Changed?.Invoke();
        return true;
    }

    public void SetVisibleThreadIds(string sourceId, IReadOnlyList<string> threadIds)
    {
        if (string.IsNullOrWhiteSpace(sourceId))
            return;

        List<string> normalized = threadIds is null
            ? []
            : [.. threadIds.Where(static id => !string.IsNullOrWhiteSpace(id))];

        lock (visibleThreadsGate)
        {
            for (int i = 0; i < visibleThreadLists.Count; i++)
            {
                if (string.Equals(visibleThreadLists[i].SourceId, sourceId, StringComparison.Ordinal))
                {
                    visibleThreadLists[i] = (sourceId, normalized);
                    return;
                }
            }
            visibleThreadLists.Add((sourceId, normalized));
        }
    }

    public void ClearVisibleThreadIds(string sourceId)
    {
        if (string.IsNullOrWhiteSpace(sourceId))
            return;

        lock (visibleThreadsGate)
        {
            _ = visibleThreadLists.RemoveAll(entry => string.Equals(entry.SourceId, sourceId, StringComparison.Ordinal));
        }
    }

    public IReadOnlyList<string> GetNavigableThreadIds()
    {
        string? selected = SelectedThreadId;
        lock (visibleThreadsGate)
        {
            if (!string.IsNullOrWhiteSpace(selected))
            {
                for (int i = 0; i < visibleThreadLists.Count; i++)
                {
                    var ids = visibleThreadLists[i].ThreadIds;
                    if (ids.Contains(selected, StringComparer.Ordinal))
                        return ids;
                }
            }

            for (int i = 0; i < visibleThreadLists.Count; i++)
            {
                var ids = visibleThreadLists[i].ThreadIds;
                if (ids.Count > 0)
                    return ids;
            }
        }

        return [];
    }

    public void SelectThread(string? threadId, string? messageId = null)
    {
        bool closeReader = string.IsNullOrWhiteSpace(threadId) && IsMobileReaderOpen;
        if (string.Equals(SelectedThreadId, threadId, StringComparison.Ordinal) &&
            string.Equals(SelectedMessageId, messageId, StringComparison.Ordinal) &&
            !closeReader)
        {
            return;
        }

        SelectedThreadId = threadId;
        SelectedMessageId = messageId;
        if (closeReader)
            IsMobileReaderOpen = false;
        Changed?.Invoke();
    }

    public void OpenMobileReader(string threadId, string? messageId = null)
    {
        if (string.IsNullOrWhiteSpace(threadId))
            return;

        SelectedThreadId = threadId;
        SelectedMessageId = messageId;
        IsMobileReaderOpen = true;
        IsMobileScopesOpen = false;
        Changed?.Invoke();
    }

    public void CloseMobileReader()
    {
        if (!IsMobileReaderOpen)
            return;

        IsMobileReaderOpen = false;
        Changed?.Invoke();
    }

    public void ToggleMobileScopes(bool? open = null)
    {
        bool next = open ?? !IsMobileScopesOpen;
        if (IsMobileScopesOpen == next)
            return;

        IsMobileScopesOpen = next;
        Changed?.Invoke();
    }

    public void SetBreakpoint(string breakpoint)
    {
        string normalized = string.Equals(breakpoint, "mobile", StringComparison.OrdinalIgnoreCase)
            ? "mobile"
            : "desktop";
        if (string.Equals(Breakpoint, normalized, StringComparison.Ordinal))
            return;

        Breakpoint = normalized;
        if (!IsMobile)
        {
            IsMobileReaderOpen = false;
            IsMobileScopesOpen = false;
        }
        Changed?.Invoke();
    }

    public void SetSearchQuery(string? query)
    {
        string normalized = query ?? string.Empty;
        bool closeScopes = IsMobileScopesOpen;
        if (string.Equals(SearchQuery, normalized, StringComparison.Ordinal) && !closeScopes)
            return;

        SearchQuery = normalized;
        if (closeScopes)
            IsMobileScopesOpen = false;
        Changed?.Invoke();
    }

    public void ApplyThemePalette(ThemePalette palette, IReadOnlyDictionary<string, string>? extraTokens = null)
    {
        ArgumentNullException.ThrowIfNull(palette);
        ThemePalette = palette;
        if (extraTokens is not null)
        {
            hostThemeTokens = new Dictionary<string, string>(extraTokens, StringComparer.Ordinal);
        }
        Changed?.Invoke();
    }

    public void ApplyThemeOverride(IReadOnlyDictionary<string, string> tokens, string? mode = null)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        foreach (var (k, v) in tokens)
        {
            string cssKey = k.StartsWith("--", StringComparison.Ordinal) ? k : $"--{k}";
            if (!string.IsNullOrWhiteSpace(v))
                hostThemeTokens[cssKey] = v;
        }

        if (!string.IsNullOrWhiteSpace(mode))
        {
            var basePalette = string.Equals(mode, "light", StringComparison.OrdinalIgnoreCase)
                ? ThemePalette.DefaultLight
                : ThemePalette.DefaultDark;
            ThemePalette = basePalette;
        }
        Changed?.Invoke();
    }

    public void OpenLensInspector(LensSpec lens)
    {
        ArgumentNullException.ThrowIfNull(lens);
        InspectedLens = CloneLens(lens);
        Changed?.Invoke();
    }

    public void CloseLensInspector()
    {
        if (InspectedLens is null)
            return;
        InspectedLens = null;
        Changed?.Invoke();
    }

    public SpecValidationResult ForkLens(LensSpec sourceLens, string? customName = null)
    {
        ArgumentNullException.ThrowIfNull(sourceLens);
        var clonedSpec = WorkspaceSpecCodec.DeserializeYaml(ActiveSpecYaml);
        int suffix = 1;
        string forkedId;
        do
        {
            forkedId = $"{sourceLens.Id}-fork-{suffix++}";
        } while (clonedSpec.Lenses.Any(l => string.Equals(l.Id, forkedId, StringComparison.OrdinalIgnoreCase)));

        var forked = CloneLens(sourceLens);
        forked.Id = forkedId;
        forked.Name = string.IsNullOrWhiteSpace(customName) ? $"{sourceLens.Name} (Fork)" : customName.Trim();
        forked.AnnotationNamespace = $"{sourceLens.AnnotationNamespace}.fork{suffix - 1}";

        clonedSpec.Lenses.Add(forked);
        var res = ApplySpec(clonedSpec, $"Forked lens '{sourceLens.Name}' as '{forked.Name}'", source: "lens-fork");
        if (res.IsValid)
        {
            InspectedLens = CloneLens(forked);
            Changed?.Invoke();
        }
        return res;
    }

    public SpecValidationResult SaveLens(LensSpec updatedLens)
    {
        ArgumentNullException.ThrowIfNull(updatedLens);
        var clonedSpec = WorkspaceSpecCodec.DeserializeYaml(ActiveSpecYaml);
        int existingIdx = clonedSpec.Lenses.FindIndex(l => string.Equals(l.Id, updatedLens.Id, StringComparison.Ordinal));
        var copy = CloneLens(updatedLens);
        string summary;
        if (existingIdx >= 0)
        {
            clonedSpec.Lenses[existingIdx] = copy;
            summary = $"Updated lens '{copy.Name}'";
        }
        else
        {
            clonedSpec.Lenses.Add(copy);
            summary = $"Added lens '{copy.Name}'";
        }

        var res = ApplySpec(clonedSpec, summary, source: "lens-edit");
        if (res.IsValid)
        {
            InspectedLens = CloneLens(copy);
            Changed?.Invoke();
        }
        return res;
    }

    public void TogglePackPicker(bool? open = null)
    {
        IsPackPickerOpen = open ?? !IsPackPickerOpen;
        if (!IsPackPickerOpen)
            PackPickerStartInSaveMode = false;
        Changed?.Invoke();
    }

    public void OpenPackPickerForSave()
    {
        PackPickerStartInSaveMode = true;
        IsPackPickerOpen = true;
        IsSettingsOpen = false;
        ContextMenu = null;
        Changed?.Invoke();
    }

    public bool ConsumePackPickerStartInSaveMode()
    {
        bool val = PackPickerStartInSaveMode;
        PackPickerStartInSaveMode = false;
        return val;
    }

    public void ToggleSculptor(bool? open = null)
    {
        IsSculptorOpen = open ?? !IsSculptorOpen;
        Changed?.Invoke();
    }

    public void SetSculptorDraftPrompt(string? prompt) => SculptorDraftPrompt = string.IsNullOrEmpty(prompt) ? null : prompt;

    public void OpenSculptorWithPrompt(string prompt)
    {
        SculptorDraftPrompt = string.IsNullOrWhiteSpace(prompt) ? null : prompt.Trim();
        SculptorPromptRevision++;
        IsSculptorOpen = true;
        ContextMenu = null;
        Changed?.Invoke();
    }

    public string? ConsumeSculptorDraftPrompt()
    {
        string? prompt = SculptorDraftPrompt;
        SculptorDraftPrompt = null;
        return prompt;
    }

    public void OpenCompose(UiComposeRequest? request = null)
    {
        ActiveComposeRequest = request;
        ComposeRequestRevision++;
        IsComposeOpen = true;
        ContextMenu = null;
        Changed?.Invoke();
    }

    public void ToggleCompose(bool? open = null)
    {
        bool next = open ?? !IsComposeOpen;
        IsComposeOpen = next;
        if (next)
        {
            ActiveComposeRequest = null;
            ComposeRequestRevision++;
            ContextMenu = null;
        }
        else
        {
            ActiveComposeRequest = null;
        }
        Changed?.Invoke();
    }

    public void OpenSettings(string tab = "ai")
    {
        ActiveSettingsTab = string.IsNullOrWhiteSpace(tab) ? "ai" : tab.Trim().ToLowerInvariant();
        IsSettingsOpen = true;
        ContextMenu = null;
        Changed?.Invoke();
    }

    public void ToggleSettings(bool? open = null, string? tab = null)
    {
        if (!string.IsNullOrWhiteSpace(tab))
            ActiveSettingsTab = tab.Trim().ToLowerInvariant();
        IsSettingsOpen = open ?? !IsSettingsOpen;
        if (IsSettingsOpen)
            ContextMenu = null;
        Changed?.Invoke();
    }

    public void OpenThreadContextMenu(UiThreadSummary thread, double clientX, double clientY)
    {
        ArgumentNullException.ThrowIfNull(thread);
        ContextMenu = new UiThreadContextMenuState(thread, clientX, clientY);
        Changed?.Invoke();
    }

    public void CloseContextMenu()
    {
        if (ContextMenu is null)
            return;
        ContextMenu = null;
        Changed?.Invoke();
    }

    public void Notify(string? message)
    {
        StatusMessage = message;
        Changed?.Invoke();
    }

    public void RaiseDataChanged()
    {
        DataChanged?.Invoke();
        Changed?.Invoke();
    }

    void CommitSpec(WorkspaceSpec spec, string canonicalYaml, string summary, string source)
    {
        var previousPerspectiveIds = ActiveSpec.Perspectives
            .Select(p => p.Id)
            .ToHashSet(StringComparer.Ordinal);

        if (HistoryIndex < history.Count - 1)
            history.RemoveRange(HistoryIndex + 1, history.Count - HistoryIndex - 1);

        BaseSpec = spec;
        ActiveSpecYaml = canonicalYaml;
        RecomposeActiveSpec();
        if (!ActiveSpec.Perspectives.Any(p => string.Equals(p.Id, ActivePerspectiveId, StringComparison.Ordinal)))
        {
            ActivePerspectiveId = ActiveSpec.Perspectives.FirstOrDefault()?.Id ?? string.Empty;
        }
        else if (string.Equals(source, "ai-sculptor", StringComparison.OrdinalIgnoreCase))
        {
            var addedPerspective = ActiveSpec.Perspectives
                .FirstOrDefault(p => !previousPerspectiveIds.Contains(p.Id));
            if (addedPerspective is not null)
                ActivePerspectiveId = addedPerspective.Id;
        }

        string revId = NewRevisionId();
        var entry = PushHistoryEntry(canonicalYaml, source, summary, revId);
        EnqueuePersistence(store => store.AddSpecRevisionAsync(
            new SpecRevisionRecord(
                revId,
                entry.SpecYaml,
                entry.Sha256,
                entry.Source,
                entry.Summary,
                entry.Timestamp,
                IsActive: true)));

        StatusMessage = summary;
        Changed?.Invoke();
    }

    SpecHistoryEntry PushHistoryEntry(string canonicalYaml, string source, string summary, string? revisionId)
    {
        string sha = WorkspaceSpecCodec.ComputeSha256Hex(canonicalYaml);
        var now = DateTimeOffset.UtcNow;
        if (history.Count > 0)
        {
            var lastTs = history[^1].Timestamp;
            if (now.ToUnixTimeMilliseconds() <= lastTs.ToUnixTimeMilliseconds())
                now = lastTs.AddMilliseconds(1);
        }

        var entry = new SpecHistoryEntry(history.Count, canonicalYaml, sha, source, summary, now, revisionId);
        history.Add(entry);
        HistoryIndex = history.Count - 1;
        return entry;
    }

    bool RestoreHistoryIndexCore(int index, Func<SpecHistoryEntry, string> messageFactory)
    {
        if (index < 0 || index >= history.Count)
            return false;

        var entry = history[index];
        if (!TryRestoreEntry(entry))
            return false;

        HistoryIndex = index;
        if (!string.IsNullOrWhiteSpace(entry.RevisionId))
        {
            string revId = entry.RevisionId;
            EnqueuePersistence(store => store.SetActiveSpecRevisionAsync(revId));
        }

        StatusMessage = messageFactory(entry);
        Changed?.Invoke();
        return true;
    }

    bool TryRestoreEntry(SpecHistoryEntry entry)
    {
        if (!TryDeserializeValidSpec(entry.SpecYaml, out var spec, out _) || spec is null)
            return false;

        ActiveSpecYaml = entry.SpecYaml;
        BaseSpec = spec;
        RecomposeActiveSpec();
        if (!ActiveSpec.Perspectives.Any(p => string.Equals(p.Id, ActivePerspectiveId, StringComparison.Ordinal)))
            ActivePerspectiveId = ActiveSpec.Perspectives.FirstOrDefault()?.Id ?? string.Empty;
        return true;
    }

    void RecomposeActiveSpec()
    {
        if (enabledOverlaySlugs.Count == 0)
        {
            ActiveSpec = BaseSpec;
            return;
        }

        var overlays = new List<WorkspaceSpec>();
        foreach (string slug in enabledOverlaySlugs)
        {
            if (PackCatalog.TryGet(slug, out var pack) && pack is not null)
            {
                try
                {
                    overlays.Add(WorkspaceSpecCodec.DeserializeYaml(pack.SpecYaml));
                }
                catch
                {
                    // Skip malformed overlay packs safely.
                }
            }
        }

        ActiveSpec = WorkspaceSpecComposer.Compose(BaseSpec, overlays);
    }

    static bool TryDeserializeValidSpec(string yaml, out WorkspaceSpec? spec, out string? normalizedYaml)
    {
        spec = null;
        normalizedYaml = null;
        if (string.IsNullOrWhiteSpace(yaml))
            return false;

        try
        {
            var parsed = WorkspaceSpecCodec.DeserializeYaml(yaml);
            var validation = WorkspaceSpecValidator.Validate(parsed);
            if (!validation.IsValid)
                return false;

            spec = parsed;
            normalizedYaml = yaml;
            return true;
        }
        catch
        {
            return false;
        }
    }

    void EnqueuePersistence(Func<ILocalStore, Task> work)
    {
        if (localStore is null)
            return;

        var store = localStore;
        lock (persistGate)
        {
            persistChain = persistChain.ContinueWith(
                async _ =>
                {
                    try
                    {
                        await work(store).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        StatusMessage = $"Spec persistence warning: {ex.Message}";
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default).Unwrap();
        }
    }

    static string NewRevisionId() => $"rev-{Guid.NewGuid():N}";

    static LensSpec CloneLens(LensSpec lens) => new()
    {
        Id = lens.Id,
        Name = lens.Name,
        Description = lens.Description,
        AnnotationNamespace = lens.AnnotationNamespace,
        MatchQuery = lens.MatchQuery,
        ExtractorScript = lens.ExtractorScript,
        ListChipTemplate = lens.ListChipTemplate,
        RegexExtractors = [.. lens.RegexExtractors.Select(r => new RegexExtractorSpec
        {
            Field = r.Field,
            Source = r.Source,
            Pattern = r.Pattern,
            Group = r.Group,
            ValueType = r.ValueType
        })],
        Card = lens.Card is null
            ? null
            : new CardTemplateSpec
            {
                Title = lens.Card.Title,
                Subtitle = lens.Card.Subtitle,
                Badge = lens.Card.Badge,
                Severity = lens.Card.Severity,
                Fields = [.. lens.Card.Fields.Select(f => new CardFieldSpec { Label = f.Label, Template = f.Template })],
                Actions = [.. lens.Card.Actions.Select(a => new CardActionSpec
                {
                    Label = a.Label,
                    Action = a.Action,
                    Params = new Dictionary<string, object?>(a.Params, StringComparer.Ordinal)
                })]
            }
    };
}
