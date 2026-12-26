using Mailien.Specs;

namespace Mailien.UI.Services;

public sealed class KeymapService
{
    private readonly WorkspaceStateService _state;
    private readonly IMailienUiDataAdapter _data;
    private string? _pendingChordPrefix;

    public KeymapService(WorkspaceStateService state, IMailienUiDataAdapter data)
    {
        _state = state ?? throw new ArgumentNullException(nameof(state));
        _data = data ?? throw new ArgumentNullException(nameof(data));
    }

    public string? PendingChordPrefix => _pendingChordPrefix;

    public void ClearPendingChord() => _pendingChordPrefix = null;

    public static string NormalizeKeyChord(string key, bool ctrl = false, bool shift = false, bool alt = false, bool meta = false)
    {
        if (string.IsNullOrWhiteSpace(key))
            return string.Empty;

        var parts = new List<string>(4);
        if (ctrl) parts.Add("Ctrl");
        if (alt) parts.Add("Alt");
        if (meta) parts.Add("Meta");

        var isSingleSymbol = key.Length == 1 && !char.IsLetterOrDigit(key[0]);
        if (shift && !isSingleSymbol)
            parts.Add("Shift");

        var normalizedKey = key.Length == 1
            ? (ctrl || alt || meta ? key.ToUpperInvariant() : key)
            : key.Trim();
        parts.Add(normalizedKey);
        return string.Join('+', parts);
    }

    public async Task<bool> TryDispatchKeyAsync(string rawKeyChord, string? context = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rawKeyChord))
            return false;

        var effectiveContext = string.IsNullOrWhiteSpace(context) ? _state.ActivePerspectiveId : context;
        var candidate = rawKeyChord.Trim();

        // 1. Check multi-key chord completion against WorkspaceSpec.Keymaps first.
        if (_pendingChordPrefix is not null)
        {
            var combined = $"{_pendingChordPrefix} {candidate}";
            _pendingChordPrefix = null;
            var chordMatch = FindKeymap(combined, effectiveContext);
            if (chordMatch is not null)
                return await ExecuteActionsAsync(chordMatch.Actions, ct);
        }

        // 2. Check if this key starts a declared multi-key chord.
        if (_state.ActiveSpec.Keymaps.Any(k => MatchesContext(k, effectiveContext) && IsChordPrefix(k.Keys, candidate)))
        {
            _pendingChordPrefix = candidate;
            return true;
        }

        // 3. Exact match in WorkspaceSpec.Keymaps (context-specific wins over global).
        var matched = FindKeymap(candidate, effectiveContext);
        if (matched is not null)
            return await ExecuteActionsAsync(matched.Actions, ct);

        // 4. Perspective shortcut matching (e.g. Ctrl+1..Ctrl+9).
        foreach (var perspective in _state.ActiveSpec.Perspectives)
        {
            if (!string.IsNullOrWhiteSpace(perspective.Shortcut) &&
                ChordsEqual(perspective.Shortcut, candidate))
            {
                _state.SetPerspective(perspective.Id);
                return true;
            }
        }

        if (candidate.Length == 6 && candidate.StartsWith("Ctrl+", StringComparison.OrdinalIgnoreCase) &&
            char.IsDigit(candidate[5]) && candidate[5] is >= '1' and <= '9')
        {
            return _state.SelectPerspectiveByIndex(candidate[5] - '0');
        }

        // 5. Built-in Spec Time-Machine, Sculptor, and Settings shortcuts.
        if (ChordsEqual(candidate, "Ctrl+Z"))
            return _state.Undo();
        if (ChordsEqual(candidate, "Ctrl+Shift+Z") || ChordsEqual(candidate, "Ctrl+Y"))
            return _state.Redo();
        if (ChordsEqual(candidate, "Ctrl+K"))
        {
            _state.ToggleSculptor();
            return true;
        }
        if (ChordsEqual(candidate, "Ctrl+,"))
        {
            _state.OpenSettings();
            return true;
        }

        return false;
    }

    public async Task<bool> ExecuteActionsAsync(IReadOnlyList<string> actions, CancellationToken ct = default)
    {
        if (actions.Count == 0)
            return false;

        var executedAny = false;
        foreach (var action in actions)
        {
            if (string.IsNullOrWhiteSpace(action))
                continue;

            var trimmed = action.Trim();
            executedAny |= await ExecuteSingleActionAsync(trimmed, ct);
        }
        return executedAny;
    }

    private async Task<bool> ExecuteSingleActionAsync(string action, CancellationToken ct)
    {
        if (action.StartsWith("switch_perspective:", StringComparison.OrdinalIgnoreCase))
        {
            var id = action["switch_perspective:".Length..].Trim();
            _state.SetPerspective(id);
            return true;
        }

        if (action.StartsWith("search:", StringComparison.OrdinalIgnoreCase))
        {
            _state.SetSearchQuery(action["search:".Length..].Trim());
            return true;
        }

        if (action.StartsWith("label:", StringComparison.OrdinalIgnoreCase) && _state.SelectedThreadId is { } lblThread)
        {
            await _data.ApplyThreadActionAsync(lblThread, "label", action["label:".Length..].Trim(), ct);
            _state.RaiseDataChanged();
            return true;
        }

        if (action.StartsWith("snooze:", StringComparison.OrdinalIgnoreCase) && _state.SelectedThreadId is { } snzThread)
        {
            var hours = action["snooze:".Length..].Trim();
            await _data.ApplyThreadActionAsync(snzThread, "snooze", string.IsNullOrEmpty(hours) ? "16" : hours, ct);
            _state.Notify($"Snoozed thread for {(string.IsNullOrEmpty(hours) ? "16" : hours)}h.");
            _state.RaiseDataChanged();
            return true;
        }

        switch (action.ToLowerInvariant())
        {
            case "select_next":
                await MoveSelectionAsync(1, ct);
                return true;
            case "select_prev":
                await MoveSelectionAsync(-1, ct);
                return true;
            case "archive":
            case "trash":
            case "purge":
            case "star":
            case "unstar":
            case "toggle_star":
            case "toggle_read":
            case "mark_read":
            case "mark_unread":
            case "scam_check":
                if (_state.SelectedThreadId is { } threadId)
                {
                    await _data.ApplyThreadActionAsync(threadId, action.ToLowerInvariant(), ct: ct);
                    _state.Notify($"Applied '{action}' to thread.");
                    _state.RaiseDataChanged();
                    return true;
                }
                return false;
            case "snooze":
                if (_state.SelectedThreadId is { } snoozeThreadId)
                {
                    await _data.ApplyThreadActionAsync(snoozeThreadId, "snooze", "16", ct);
                    _state.Notify("Snoozed thread until tomorrow.");
                    _state.RaiseDataChanged();
                    return true;
                }
                return false;
            case "open_dossier":
                if (_state.ActiveSpec.Perspectives.FirstOrDefault(p => LayoutContainsComponent(p.Layout, "CorrespondentDossier")) is { } dossierPerspective)
                {
                    _state.SetPerspective(dossierPerspective.Id);
                    return true;
                }
                _state.Notify("Showing sender details for selected thread.");
                return true;
            case "open_compose":
                _state.ToggleCompose(true);
                return true;
            case "reply":
            case "reply_all":
            case "forward":
                if (_state.SelectedThreadId is { } rfThreadId)
                {
                    var msgs = await _data.GetThreadMessagesAsync(rfThreadId, ct: ct);
                    var latest = msgs.LastOrDefault();
                    if (latest is null)
                        return false;
                    var lower = action.ToLowerInvariant();
                    UiComposeRequest req;
                    if (lower == "forward")
                    {
                        req = ComposeHtmlHelper.BuildForwardRequest(latest);
                    }
                    else
                    {
                        var identities = await _data.GetSendIdentitiesAsync(ct);
                        var selfEmail = identities.FirstOrDefault(i => i.IsDefault)?.Email ?? identities.FirstOrDefault()?.Email;
                        req = ComposeHtmlHelper.BuildReplyRequest(latest, lower == "reply_all", selfEmail);
                    }
                    _state.OpenCompose(req);
                    return true;
                }
                return false;
            case "open_sculptor":
                _state.ToggleSculptor(true);
                return true;
            case "open_pack_picker":
                _state.TogglePackPicker(true);
                return true;
            case "open_settings":
                _state.OpenSettings();
                return true;
            case "undo_spec":
                return _state.Undo();
            case "redo_spec":
                return _state.Redo();
            default:
                _state.Notify($"Action '{action}' queued.");
                return true;
        }
    }

    private static bool LayoutContainsComponent(LayoutNode node, string component)
    {
        if (string.Equals(node.Component, component, StringComparison.OrdinalIgnoreCase))
            return true;
        foreach (var child in node.Children)
        {
            if (LayoutContainsComponent(child, component))
                return true;
        }
        return false;
    }

    private async Task MoveSelectionAsync(int delta, CancellationToken ct)
    {
        var query = string.IsNullOrWhiteSpace(_state.SearchQuery) ? "in:inbox" : _state.SearchQuery;
        var threads = await _data.QueryThreadsAsync(query, ct: ct);
        if (threads.Count == 0)
            return;

        var currentIndex = -1;
        if (_state.SelectedThreadId is not null)
        {
            for (int i = 0; i < threads.Count; i++)
            {
                if (string.Equals(threads[i].Id, _state.SelectedThreadId, StringComparison.Ordinal))
                {
                    currentIndex = i;
                    break;
                }
            }
        }

        var nextIndex = currentIndex < 0
            ? 0
            : Math.Clamp(currentIndex + delta, 0, threads.Count - 1);
        _state.SelectThread(threads[nextIndex].Id);
    }

    private KeymapSpec? FindKeymap(string chord, string? context)
    {
        KeymapSpec? fallback = null;
        foreach (var km in _state.ActiveSpec.Keymaps)
        {
            if (!ChordsEqual(km.Keys, chord))
                continue;

            if (!string.IsNullOrWhiteSpace(km.Context))
            {
                if (string.Equals(km.Context, context, StringComparison.OrdinalIgnoreCase))
                    return km;
            }
            else if (fallback is null)
            {
                fallback = km;
            }
        }
        return fallback;
    }

    private static bool MatchesContext(KeymapSpec km, string? context) =>
        string.IsNullOrWhiteSpace(km.Context) || string.Equals(km.Context, context, StringComparison.OrdinalIgnoreCase);

    private static bool IsChordPrefix(string declaredKeys, string prefix)
    {
        var parts = declaredKeys.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length > 1 && ChordsEqual(parts[0], prefix);
    }

    private static bool ChordsEqual(string a, string b)
    {
        var partsA = a.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var partsB = b.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (partsA.Length != partsB.Length)
            return false;

        for (int i = 0; i < partsA.Length; i++)
        {
            var tokenA = partsA[i];
            var tokenB = partsB[i];
            if (tokenA.Length == 1 && tokenB.Length == 1)
            {
                // Preserve case distinction for single un-modified keys (e.g. 'j' vs 'J').
                if (!string.Equals(tokenA, tokenB, StringComparison.Ordinal))
                    return false;
            }
            else if (!string.Equals(tokenA, tokenB, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        return true;
    }
}
