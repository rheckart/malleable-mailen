using Mailien.Specs;

namespace Mailien.UI.Services;

public sealed class WorkspaceStateService
{
    private readonly StarterPackCatalog _packCatalog;
    private readonly List<SpecHistoryEntry> _history = [];
    private int _historyIndex = -1;
    private WorkspaceSpec _activeSpec;
    private string _activeSpecYaml;
    private ThemePalette _themePalette = ThemePalette.DefaultDark;
    private Dictionary<string, string> _hostThemeTokens = new(StringComparer.Ordinal);
    private string _breakpoint = "desktop";
    private string _activePerspectiveId = string.Empty;
    private string? _selectedThreadId;
    private string? _selectedMessageId;
    private string _searchQuery = string.Empty;
    private bool _isPackPickerOpen;
    private bool _isSculptorOpen;
    private bool _isComposeOpen;
    private bool _isSettingsOpen;
    private string _activeSettingsTab = "ai";
    private UiThreadContextMenuState? _contextMenu;
    private LensSpec? _inspectedLens;
    private string? _statusMessage;

    public event Action? Changed;
    public event Action? DataChanged;

    public WorkspaceStateService(StarterPackCatalog? packCatalog = null)
    {
        _packCatalog = packCatalog ?? new StarterPackCatalog();
        var defaultPack = _packCatalog.DefaultPack;
        _activeSpecYaml = defaultPack.SpecYaml;
        _activeSpec = WorkspaceSpecCodec.DeserializeYaml(defaultPack.SpecYaml);
        _activePerspectiveId = _activeSpec.Perspectives.FirstOrDefault()?.Id ?? string.Empty;
        PushHistoryEntry(_activeSpecYaml, "pack", $"Loaded {defaultPack.Name}");
    }

    public StarterPackCatalog PackCatalog => _packCatalog;
    public WorkspaceSpec ActiveSpec => _activeSpec;
    public string ActiveSpecYaml => _activeSpecYaml;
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
    public bool IsSculptorOpen => _isSculptorOpen;
    public bool IsComposeOpen => _isComposeOpen;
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

    public bool Undo()
    {
        if (!CanUndo)
            return false;

        _historyIndex--;
        var entry = _history[_historyIndex];
        RestoreEntry(entry);
        _statusMessage = $"Undid to: {entry.Summary}";
        Changed?.Invoke();
        return true;
    }

    public bool Redo()
    {
        if (!CanRedo)
            return false;

        _historyIndex++;
        var entry = _history[_historyIndex];
        RestoreEntry(entry);
        _statusMessage = $"Redid to: {entry.Summary}";
        Changed?.Invoke();
        return true;
    }

    public bool SwitchStarterPack(string slug)
    {
        if (!_packCatalog.TryGet(slug, out var pack) || pack is null)
            return false;

        var res = ApplySpecYaml(pack.SpecYaml, $"Switched pack: {pack.Name}", source: "pack");
        if (!res.IsValid)
            return false;

        _isPackPickerOpen = false;
        Changed?.Invoke();
        return true;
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
        Changed?.Invoke();
    }

    public void ToggleSculptor(bool? open = null)
    {
        _isSculptorOpen = open ?? !_isSculptorOpen;
        Changed?.Invoke();
    }

    public void ToggleCompose(bool? open = null)
    {
        _isComposeOpen = open ?? !_isComposeOpen;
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
        if (_historyIndex < _history.Count - 1)
            _history.RemoveRange(_historyIndex + 1, _history.Count - _historyIndex - 1);

        _activeSpec = spec;
        _activeSpecYaml = canonicalYaml;
        if (!_activeSpec.Perspectives.Any(p => string.Equals(p.Id, _activePerspectiveId, StringComparison.Ordinal)))
            _activePerspectiveId = _activeSpec.Perspectives.FirstOrDefault()?.Id ?? string.Empty;

        PushHistoryEntry(canonicalYaml, source, summary);
        _statusMessage = summary;
        Changed?.Invoke();
    }

    private void PushHistoryEntry(string canonicalYaml, string source, string summary)
    {
        var sha = WorkspaceSpecCodec.ComputeSha256Hex(canonicalYaml);
        var entry = new SpecHistoryEntry(_history.Count, canonicalYaml, sha, source, summary, DateTimeOffset.UtcNow);
        _history.Add(entry);
        _historyIndex = _history.Count - 1;
    }

    private void RestoreEntry(SpecHistoryEntry entry)
    {
        _activeSpecYaml = entry.SpecYaml;
        _activeSpec = WorkspaceSpecCodec.DeserializeYaml(entry.SpecYaml);
        if (!_activeSpec.Perspectives.Any(p => string.Equals(p.Id, _activePerspectiveId, StringComparison.Ordinal)))
            _activePerspectiveId = _activeSpec.Perspectives.FirstOrDefault()?.Id ?? string.Empty;
    }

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
