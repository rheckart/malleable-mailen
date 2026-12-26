using Mailien.Domain;
using Mailien.Domain.Contracts;
using Mailien.Specs;

namespace Mailien.UI.Services;

public sealed class WorkspaceStateService
{
    private readonly StarterPackCatalog _packCatalog;
    private readonly ILocalStore? _localStore;
    private readonly object _persistGate = new();
    private Task _persistChain = Task.CompletedTask;
    private readonly List<SpecHistoryEntry> _history = [];
    private int _historyIndex = -1;
    private WorkspaceSpec _baseSpec;
    private WorkspaceSpec _activeSpec;
    private string _activeSpecYaml;
    private readonly List<string> _enabledOverlaySlugs = [];
    private ThemePalette _themePalette = ThemePalette.DefaultDark;
    private Dictionary<string, string> _hostThemeTokens = new(StringComparer.Ordinal);
    private string _breakpoint = "desktop";
    private string _activePerspectiveId = string.Empty;
    private string? _selectedThreadId;
    private string? _selectedMessageId;
    private string _searchQuery = string.Empty;
    private bool _isPackPickerOpen;
    private bool _packPickerStartInSaveMode;
    private bool _isSculptorOpen;
    private bool _isComposeOpen;
    private UiComposeRequest? _activeComposeRequest;
    private int _composeRequestRevision;
    private bool _isSettingsOpen;
    private string _activeSettingsTab = "ai";
    private UiThreadContextMenuState? _contextMenu;
    private LensSpec? _inspectedLens;
    private string? _statusMessage;

    public event Action? Changed;
    public event Action? DataChanged;

    public WorkspaceStateService(StarterPackCatalog? packCatalog = null, ILocalStore? localStore = null)
    {
        _packCatalog = packCatalog ?? new StarterPackCatalog();
        _localStore = localStore;
        var defaultPack = _packCatalog.DefaultPack;
        _activeSpecYaml = defaultPack.SpecYaml;
        _baseSpec = WorkspaceSpecCodec.DeserializeYaml(defaultPack.SpecYaml);
        _activeSpec = _baseSpec;
        _activePerspectiveId = _activeSpec.Perspectives.FirstOrDefault()?.Id ?? string.Empty;
        PushHistoryEntry(_activeSpecYaml, "pack", $"Loaded {defaultPack.Name}", revisionId: null);
    }

    private int _sculptorPromptRevision;

    public string? SculptorDraftPrompt { get; private set; }
    public int SculptorPromptRevision => _sculptorPromptRevision;

    public StarterPackCatalog PackCatalog => _packCatalog;
    public WorkspaceSpec BaseSpec => _baseSpec;
    public WorkspaceSpec ActiveSpec => _activeSpec;
    public string ActiveSpecYaml => _activeSpecYaml;
    public string EffectiveSpecYaml =>
        _enabledOverlaySlugs.Count == 0
            ? _activeSpecYaml
            : WorkspaceSpecCodec.SerializeYaml(_activeSpec);
    public IReadOnlyList<string> EnabledOverlayPackSlugs => _enabledOverlaySlugs.AsReadOnly();
    public IReadOnlyList<StarterPackInfo> ActiveOverlayPacks
    {
        get
        {
            var baseSlug = _baseSpec.Metadata.Slug;
            var list = new List<StarterPackInfo>();
            foreach (var slug in _enabledOverlaySlugs)
            {
                if (!string.IsNullOrWhiteSpace(baseSlug) &&
                    string.Equals(slug, baseSlug, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (_packCatalog.TryGet(slug, out var pack) && pack is not null)
                    list.Add(pack);
            }
            return list;
        }
    }
    public IReadOnlyList<SpecHistoryEntry> History => _history.AsReadOnly();
    public int HistoryIndex => _historyIndex;
    public bool CanUndo => _historyIndex > 0;
    public bool CanRedo => _historyIndex >= 0 && _historyIndex < _history.Count - 1;
    public string ActivePerspectiveId => _activePerspectiveId;

    public PerspectiveSpec? ActivePerspective =>
        _activeSpec.Perspectives.FirstOrDefault(p => string.Equals(p.Id, _activePerspectiveId, StringComparison.Ordinal))
        ?? _activeSpec.Perspectives.FirstOrDefault();

    public string Breakpoint => _breakpoint;
    public bool IsMobile => string.Equals(_breakpoint, "mobile", StringComparison.OrdinalIgnoreCase);
    public string? SelectedThreadId => _selectedThreadId;
    public string? SelectedMessageId => _selectedMessageId;
    public string SearchQuery => _searchQuery;
    public bool IsPackPickerOpen => _isPackPickerOpen;
    public bool PackPickerStartInSaveMode => _packPickerStartInSaveMode;
    public bool IsSculptorOpen => _isSculptorOpen;
    public bool IsComposeOpen => _isComposeOpen;
    public UiComposeRequest? ActiveComposeRequest => _activeComposeRequest;
    public int ComposeRequestRevision => _composeRequestRevision;
    public bool IsSettingsOpen => _isSettingsOpen;
    public string ActiveSettingsTab => _activeSettingsTab;
    public UiThreadContextMenuState? ContextMenu => _contextMenu;
    public LensSpec? InspectedLens => _inspectedLens;
    public string? StatusMessage => _statusMessage;
    public ThemePalette ThemePalette => _themePalette;

    public IReadOnlyDictionary<string, string> EffectiveThemeTokens
    {
        get
        {
            var tokens = new Dictionary<string, string>(_themePalette.ToCssVariables(), StringComparer.Ordinal);
            foreach (var (k, v) in _hostThemeTokens)
            {
                if (!string.IsNullOrWhiteSpace(v))
                    tokens[k] = v;
            }
            if (!string.IsNullOrWhiteSpace(_activeSpec.Theme.Accent))
                tokens["--accent"] = _activeSpec.Theme.Accent!;
            foreach (var (k, v) in _activeSpec.Theme.Tokens)
            {
                var cssKey = k.StartsWith("--", StringComparison.Ordinal) ? k : $"--{k}";
                if (!string.IsNullOrWhiteSpace(v))
                    tokens[cssKey] = v;
            }
            tokens["--font-scale"] = _activeSpec.Theme.FontScale.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
            return tokens;
        }
    }

    public SpecValidationResult ApplySpec(WorkspaceSpec spec, string summary, string source = "manual")
    {
        ArgumentNullException.ThrowIfNull(spec);
        var validation = WorkspaceSpecValidator.Validate(spec);
        if (!validation.IsValid)
            return validation;

        var canonicalYaml = WorkspaceSpecCodec.SerializeYaml(spec);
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

        var canonicalYaml = WorkspaceSpecCodec.SerializeYaml(parsed);
        var cloned = WorkspaceSpecCodec.DeserializeYaml(canonicalYaml);
        CommitSpec(cloned, canonicalYaml, summary, source);
        return validation;
    }

    public async Task FlushPersistenceAsync(CancellationToken ct = default)
    {
        Task pending;
        lock (_persistGate)
        {
            pending = _persistChain;
        }
        await pending.WaitAsync(ct).ConfigureAwait(false);
    }

    public async Task LoadPersistedRevisionsAsync(CancellationToken ct = default)
    {
        if (_localStore is null)
            return;

        await FlushPersistenceAsync(ct).ConfigureAwait(false);

        // Restore persisted add-on/overlay packs (from local SQLite or E2EE cloud sync).
        var installedPacks = await _localStore.GetInstalledPacksAsync(ct).ConfigureAwait(false);
        _enabledOverlaySlugs.Clear();
        foreach (var installed in installedPacks.Where(p => p.Enabled))
        {
            if (_packCatalog.TryGet(installed.Slug, out var known) && known is not null &&
                !_enabledOverlaySlugs.Contains(known.Slug, StringComparer.OrdinalIgnoreCase))
            {
                _enabledOverlaySlugs.Add(known.Slug);
            }
        }

        var revisions = await _localStore.ListSpecRevisionsAsync(limit: 100, ct).ConfigureAwait(false);
        if (revisions.Count == 0)
        {
            RecomposeActiveSpec();
            if (_history.Count == 0)
                return;

            var initial = _history[0];
            var revId = string.IsNullOrWhiteSpace(initial.RevisionId)
                ? NewRevisionId()
                : initial.RevisionId;
            if (!string.Equals(initial.RevisionId, revId, StringComparison.Ordinal))
            {
                _history[0] = initial with { RevisionId = revId };
                initial = _history[0];
            }

            await _localStore.AddSpecRevisionAsync(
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
        for (var i = 0; i < ordered.Count; i++)
        {
            var rev = ordered[i];
            var sha = string.IsNullOrWhiteSpace(rev.Sha256)
                ? WorkspaceSpecCodec.ComputeSha256Hex(rev.SpecYaml)
                : rev.Sha256;
            var summary = string.IsNullOrWhiteSpace(rev.Summary)
                ? $"Revision ({rev.Source})"
                : rev.Summary;
            entries.Add(new SpecHistoryEntry(i, rev.SpecYaml, sha, rev.Source, summary, rev.CreatedAt, rev.Id));
        }

        var activeId = ordered.LastOrDefault(r => r.IsActive)?.Id;
        if (string.IsNullOrWhiteSpace(activeId))
        {
            var activeRev = await _localStore.GetActiveSpecRevisionAsync(ct).ConfigureAwait(false);
            activeId = activeRev?.Id;
        }

        var targetIdx = !string.IsNullOrWhiteSpace(activeId)
            ? entries.FindIndex(e => string.Equals(e.RevisionId, activeId, StringComparison.Ordinal))
            : -1;
        if (targetIdx < 0)
            targetIdx = entries.Count - 1;

        var resolvedIdx = -1;
        WorkspaceSpec? resolvedSpec = null;
        string? resolvedYaml = null;

        if (TryDeserializeValidSpec(entries[targetIdx].SpecYaml, out var preferredSpec, out var preferredYaml))
        {
            resolvedIdx = targetIdx;
            resolvedSpec = preferredSpec;
            resolvedYaml = preferredYaml;
        }
        else
        {
            for (var i = entries.Count - 1; i >= 0; i--)
            {
                if (i == targetIdx)
                    continue;
                if (TryDeserializeValidSpec(entries[i].SpecYaml, out var fallbackSpec, out var fallbackYaml))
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
            _history.Clear();
            _history.AddRange(entries);
            _historyIndex = resolvedIdx;
            _baseSpec = resolvedSpec;
            _activeSpecYaml = resolvedYaml;
            RecomposeActiveSpec();
            if (!_activeSpec.Perspectives.Any(p => string.Equals(p.Id, _activePerspectiveId, StringComparison.Ordinal)))
                _activePerspectiveId = _activeSpec.Perspectives.FirstOrDefault()?.Id ?? string.Empty;

            if (resolvedIdx != targetIdx)
                _statusMessage = $"Fell back to valid revision: {entries[resolvedIdx].Summary}";
        }
        else
        {
            var defaultPack = _packCatalog.DefaultPack;
            _activeSpecYaml = defaultPack.SpecYaml;
            _baseSpec = WorkspaceSpecCodec.DeserializeYaml(defaultPack.SpecYaml);
            RecomposeActiveSpec();
            _activePerspectiveId = _activeSpec.Perspectives.FirstOrDefault()?.Id ?? string.Empty;
            _history.Clear();
            _historyIndex = -1;
            PushHistoryEntry(_activeSpecYaml, "pack", $"Loaded {defaultPack.Name}", revisionId: null);
            _statusMessage = $"Persisted revisions were invalid; loaded {defaultPack.Name}.";
        }

        Changed?.Invoke();
    }

    public bool Undo()
    {
        if (!CanUndo)
            return false;

        return RestoreHistoryIndexCore(_historyIndex - 1, entry => $"Undid to: {entry.Summary}");
    }

    public bool Redo()
    {
        if (!CanRedo)
            return false;

        return RestoreHistoryIndexCore(_historyIndex + 1, entry => $"Redid to: {entry.Summary}");
    }

    public bool RestoreHistoryIndex(int index)
        => RestoreHistoryIndexCore(index, entry => $"Restored: {entry.Summary}");

    public bool RestoreRevision(string revisionId)
    {
        if (string.IsNullOrWhiteSpace(revisionId))
            return false;

        var idx = _history.FindIndex(e => string.Equals(e.RevisionId, revisionId, StringComparison.Ordinal));
        return idx >= 0 && RestoreHistoryIndex(idx);
    }

    public bool SwitchStarterPack(string slug)
    {
        if (!_packCatalog.TryGet(slug, out var pack) || pack is null)
            return false;

        var res = ApplySpecYaml(pack.SpecYaml, $"Switched layout pack: {pack.Name}", source: "pack");
        if (!res.IsValid)
            return false;

        _isPackPickerOpen = false;
        Changed?.Invoke();
        return true;
    }

    public bool IsOverlayPackEnabled(string? slug)
    {
        if (string.IsNullOrWhiteSpace(slug))
            return false;
        return _enabledOverlaySlugs.Any(s => string.Equals(s, slug.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public bool SetOverlayPackEnabled(string slug, bool enabled)
    {
        if (!_packCatalog.TryGet(slug, out var pack) || pack is null)
            return false;

        var alreadyEnabled = IsOverlayPackEnabled(pack.Slug);
        if (alreadyEnabled == enabled)
            return true;

        if (enabled)
            _enabledOverlaySlugs.Add(pack.Slug);
        else
            _enabledOverlaySlugs.RemoveAll(s => string.Equals(s, pack.Slug, StringComparison.OrdinalIgnoreCase));

        RecomposeActiveSpec();

        var sha = WorkspaceSpecCodec.ComputeSha256Hex(pack.SpecYaml);
        var packRef = new SyncedPackRef(pack.Slug, pack.Version, sha, enabled, DateTimeOffset.UtcNow);
        EnqueuePersistence(store => store.UpsertInstalledPackAsync(packRef));

        _statusMessage = enabled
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
        var sourceYaml = includeRulesAndLenses && includeOverlayRules ? EffectiveSpecYaml : ActiveSpecYaml;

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

        var preparedYaml = WorkspaceSpecCodec.SerializeYaml(spec);
        var (ok, error, pack) = _packCatalog.SaveCustomPack(preparedYaml, name, slug, description, tags);
        if (!ok || pack is null)
            return (false, error ?? "Could not save custom pack.", null);

        if (activateAfterSave)
        {
            var res = ApplySpecYaml(pack.SpecYaml, $"Saved custom pack: {pack.Name}", source: "pack");
            if (!res.IsValid)
                return (false, string.Join("; ", res.Errors.Select(e => e.Message)), null);
        }
        else
        {
            _statusMessage = $"Saved custom pack: {pack.Name}";
            Changed?.Invoke();
        }

        return (true, null, pack);
    }

    public bool DeleteCustomPack(string slug)
    {
        if (string.IsNullOrWhiteSpace(slug))
            return false;

        if (IsOverlayPackEnabled(slug))
            SetOverlayPackEnabled(slug, false);

        var deleted = _packCatalog.DeleteCustomPack(slug);
        if (deleted)
        {
            _statusMessage = $"Deleted custom pack: {slug}";
            Changed?.Invoke();
        }
        return deleted;
    }

    public void SetPerspective(string perspectiveId)
    {
        if (_activeSpec.Perspectives.Any(p => string.Equals(p.Id, perspectiveId, StringComparison.Ordinal)))
        {
            _activePerspectiveId = perspectiveId;
            Changed?.Invoke();
        }
    }

    public bool SelectPerspectiveByIndex(int oneBasedIndex)
    {
        var idx = oneBasedIndex - 1;
        if (idx < 0 || idx >= _activeSpec.Perspectives.Count)
            return false;

        _activePerspectiveId = _activeSpec.Perspectives[idx].Id;
        Changed?.Invoke();
        return true;
    }

    public void SelectThread(string? threadId, string? messageId = null)
    {
        if (string.Equals(_selectedThreadId, threadId, StringComparison.Ordinal) &&
            string.Equals(_selectedMessageId, messageId, StringComparison.Ordinal))
        {
            return;
        }

        _selectedThreadId = threadId;
        _selectedMessageId = messageId;
        Changed?.Invoke();
    }

    public void SetBreakpoint(string breakpoint)
    {
        var normalized = string.Equals(breakpoint, "mobile", StringComparison.OrdinalIgnoreCase)
            ? "mobile"
            : "desktop";
        if (string.Equals(_breakpoint, normalized, StringComparison.Ordinal))
            return;

        _breakpoint = normalized;
        Changed?.Invoke();
    }

    public void SetSearchQuery(string? query)
    {
        var normalized = query ?? string.Empty;
        if (string.Equals(_searchQuery, normalized, StringComparison.Ordinal))
            return;

        _searchQuery = normalized;
        Changed?.Invoke();
    }

    public void ApplyThemePalette(ThemePalette palette, IReadOnlyDictionary<string, string>? extraTokens = null)
    {
        ArgumentNullException.ThrowIfNull(palette);
        _themePalette = palette;
        if (extraTokens is not null)
        {
            _hostThemeTokens = new Dictionary<string, string>(extraTokens, StringComparer.Ordinal);
        }
        Changed?.Invoke();
    }

    public void ApplyThemeOverride(IReadOnlyDictionary<string, string> tokens, string? mode = null)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        foreach (var (k, v) in tokens)
        {
            var cssKey = k.StartsWith("--", StringComparison.Ordinal) ? k : $"--{k}";
            if (!string.IsNullOrWhiteSpace(v))
                _hostThemeTokens[cssKey] = v;
        }

        if (!string.IsNullOrWhiteSpace(mode))
        {
            var basePalette = string.Equals(mode, "light", StringComparison.OrdinalIgnoreCase)
                ? ThemePalette.DefaultLight
                : ThemePalette.DefaultDark;
            _themePalette = basePalette;
        }
        Changed?.Invoke();
    }

    public void OpenLensInspector(LensSpec lens)
    {
        ArgumentNullException.ThrowIfNull(lens);
        _inspectedLens = CloneLens(lens);
        Changed?.Invoke();
    }

    public void CloseLensInspector()
    {
        if (_inspectedLens is null)
            return;
        _inspectedLens = null;
        Changed?.Invoke();
    }

    public SpecValidationResult ForkLens(LensSpec sourceLens, string? customName = null)
    {
        ArgumentNullException.ThrowIfNull(sourceLens);
        var clonedSpec = WorkspaceSpecCodec.DeserializeYaml(_activeSpecYaml);
        var suffix = 1;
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
            _inspectedLens = CloneLens(forked);
            Changed?.Invoke();
        }
        return res;
    }

    public SpecValidationResult SaveLens(LensSpec updatedLens)
    {
        ArgumentNullException.ThrowIfNull(updatedLens);
        var clonedSpec = WorkspaceSpecCodec.DeserializeYaml(_activeSpecYaml);
        var existingIdx = clonedSpec.Lenses.FindIndex(l => string.Equals(l.Id, updatedLens.Id, StringComparison.Ordinal));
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
            _inspectedLens = CloneLens(copy);
            Changed?.Invoke();
        }
        return res;
    }

    public void TogglePackPicker(bool? open = null)
    {
        _isPackPickerOpen = open ?? !_isPackPickerOpen;
        if (!_isPackPickerOpen)
            _packPickerStartInSaveMode = false;
        Changed?.Invoke();
    }

    public void OpenPackPickerForSave()
    {
        _packPickerStartInSaveMode = true;
        _isPackPickerOpen = true;
        _isSettingsOpen = false;
        _contextMenu = null;
        Changed?.Invoke();
    }

    public bool ConsumePackPickerStartInSaveMode()
    {
        var val = _packPickerStartInSaveMode;
        _packPickerStartInSaveMode = false;
        return val;
    }

    public void ToggleSculptor(bool? open = null)
    {
        _isSculptorOpen = open ?? !_isSculptorOpen;
        Changed?.Invoke();
    }

    public void SetSculptorDraftPrompt(string? prompt)
    {
        SculptorDraftPrompt = string.IsNullOrEmpty(prompt) ? null : prompt;
    }

    public void OpenSculptorWithPrompt(string prompt)
    {
        SculptorDraftPrompt = string.IsNullOrWhiteSpace(prompt) ? null : prompt.Trim();
        _sculptorPromptRevision++;
        _isSculptorOpen = true;
        _contextMenu = null;
        Changed?.Invoke();
    }

    public string? ConsumeSculptorDraftPrompt()
    {
        var prompt = SculptorDraftPrompt;
        SculptorDraftPrompt = null;
        return prompt;
    }

    public void OpenCompose(UiComposeRequest? request = null)
    {
        _activeComposeRequest = request;
        _composeRequestRevision++;
        _isComposeOpen = true;
        _contextMenu = null;
        Changed?.Invoke();
    }

    public void ToggleCompose(bool? open = null)
    {
        var next = open ?? !_isComposeOpen;
        _isComposeOpen = next;
        if (next)
        {
            _activeComposeRequest = null;
            _composeRequestRevision++;
            _contextMenu = null;
        }
        else
        {
            _activeComposeRequest = null;
        }
        Changed?.Invoke();
    }

    public void OpenSettings(string tab = "ai")
    {
        _activeSettingsTab = string.IsNullOrWhiteSpace(tab) ? "ai" : tab.Trim().ToLowerInvariant();
        _isSettingsOpen = true;
        _contextMenu = null;
        Changed?.Invoke();
    }

    public void ToggleSettings(bool? open = null, string? tab = null)
    {
        if (!string.IsNullOrWhiteSpace(tab))
            _activeSettingsTab = tab.Trim().ToLowerInvariant();
        _isSettingsOpen = open ?? !_isSettingsOpen;
        if (_isSettingsOpen)
            _contextMenu = null;
        Changed?.Invoke();
    }

    public void OpenThreadContextMenu(UiThreadSummary thread, double clientX, double clientY)
    {
        ArgumentNullException.ThrowIfNull(thread);
        _contextMenu = new UiThreadContextMenuState(thread, clientX, clientY);
        Changed?.Invoke();
    }

    public void CloseContextMenu()
    {
        if (_contextMenu is null)
            return;
        _contextMenu = null;
        Changed?.Invoke();
    }

    public void Notify(string? message)
    {
        _statusMessage = message;
        Changed?.Invoke();
    }

    public void RaiseDataChanged()
    {
        DataChanged?.Invoke();
        Changed?.Invoke();
    }

    private void CommitSpec(WorkspaceSpec spec, string canonicalYaml, string summary, string source)
    {
        var previousPerspectiveIds = _activeSpec.Perspectives
            .Select(p => p.Id)
            .ToHashSet(StringComparer.Ordinal);

        if (_historyIndex < _history.Count - 1)
            _history.RemoveRange(_historyIndex + 1, _history.Count - _historyIndex - 1);

        _baseSpec = spec;
        _activeSpecYaml = canonicalYaml;
        RecomposeActiveSpec();
        if (!_activeSpec.Perspectives.Any(p => string.Equals(p.Id, _activePerspectiveId, StringComparison.Ordinal)))
        {
            _activePerspectiveId = _activeSpec.Perspectives.FirstOrDefault()?.Id ?? string.Empty;
        }
        else if (string.Equals(source, "ai-sculptor", StringComparison.OrdinalIgnoreCase))
        {
            var addedPerspective = _activeSpec.Perspectives
                .FirstOrDefault(p => !previousPerspectiveIds.Contains(p.Id));
            if (addedPerspective is not null)
                _activePerspectiveId = addedPerspective.Id;
        }

        var revId = NewRevisionId();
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

        _statusMessage = summary;
        Changed?.Invoke();
    }

    private SpecHistoryEntry PushHistoryEntry(string canonicalYaml, string source, string summary, string? revisionId)
    {
        var sha = WorkspaceSpecCodec.ComputeSha256Hex(canonicalYaml);
        var now = DateTimeOffset.UtcNow;
        if (_history.Count > 0)
        {
            var lastTs = _history[^1].Timestamp;
            if (now.ToUnixTimeMilliseconds() <= lastTs.ToUnixTimeMilliseconds())
                now = lastTs.AddMilliseconds(1);
        }

        var entry = new SpecHistoryEntry(_history.Count, canonicalYaml, sha, source, summary, now, revisionId);
        _history.Add(entry);
        _historyIndex = _history.Count - 1;
        return entry;
    }

    private bool RestoreHistoryIndexCore(int index, Func<SpecHistoryEntry, string> messageFactory)
    {
        if (index < 0 || index >= _history.Count)
            return false;

        var entry = _history[index];
        if (!TryRestoreEntry(entry))
            return false;

        _historyIndex = index;
        if (!string.IsNullOrWhiteSpace(entry.RevisionId))
        {
            var revId = entry.RevisionId;
            EnqueuePersistence(store => store.SetActiveSpecRevisionAsync(revId));
        }

        _statusMessage = messageFactory(entry);
        Changed?.Invoke();
        return true;
    }

    private bool TryRestoreEntry(SpecHistoryEntry entry)
    {
        if (!TryDeserializeValidSpec(entry.SpecYaml, out var spec, out _) || spec is null)
            return false;

        _activeSpecYaml = entry.SpecYaml;
        _baseSpec = spec;
        RecomposeActiveSpec();
        if (!_activeSpec.Perspectives.Any(p => string.Equals(p.Id, _activePerspectiveId, StringComparison.Ordinal)))
            _activePerspectiveId = _activeSpec.Perspectives.FirstOrDefault()?.Id ?? string.Empty;
        return true;
    }

    private void RecomposeActiveSpec()
    {
        if (_enabledOverlaySlugs.Count == 0)
        {
            _activeSpec = _baseSpec;
            return;
        }

        var overlays = new List<WorkspaceSpec>();
        foreach (var slug in _enabledOverlaySlugs)
        {
            if (_packCatalog.TryGet(slug, out var pack) && pack is not null)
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

        _activeSpec = WorkspaceSpecComposer.Compose(_baseSpec, overlays);
    }

    private static bool TryDeserializeValidSpec(string yaml, out WorkspaceSpec? spec, out string? normalizedYaml)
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

    private void EnqueuePersistence(Func<ILocalStore, Task> work)
    {
        if (_localStore is null)
            return;

        var store = _localStore;
        lock (_persistGate)
        {
            _persistChain = _persistChain.ContinueWith(
                async _ =>
                {
                    try
                    {
                        await work(store).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _statusMessage = $"Spec persistence warning: {ex.Message}";
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default).Unwrap();
        }
    }

    private static string NewRevisionId() => $"rev-{Guid.NewGuid():N}";

    private static LensSpec CloneLens(LensSpec lens) => new()
    {
        Id = lens.Id,
        Name = lens.Name,
        Description = lens.Description,
        AnnotationNamespace = lens.AnnotationNamespace,
        MatchQuery = lens.MatchQuery,
        ExtractorScript = lens.ExtractorScript,
        ListChipTemplate = lens.ListChipTemplate,
        RegexExtractors = lens.RegexExtractors.Select(r => new RegexExtractorSpec
        {
            Field = r.Field,
            Source = r.Source,
            Pattern = r.Pattern,
            Group = r.Group,
            ValueType = r.ValueType
        }).ToList(),
        Card = lens.Card is null
            ? null
            : new CardTemplateSpec
            {
                Title = lens.Card.Title,
                Subtitle = lens.Card.Subtitle,
                Badge = lens.Card.Badge,
                Severity = lens.Card.Severity,
                Fields = lens.Card.Fields.Select(f => new CardFieldSpec { Label = f.Label, Template = f.Template }).ToList(),
                Actions = lens.Card.Actions.Select(a => new CardActionSpec
                {
                    Label = a.Label,
                    Action = a.Action,
                    Params = new Dictionary<string, object?>(a.Params, StringComparer.Ordinal)
                }).ToList()
            }
    };
}
