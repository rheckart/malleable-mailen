using Mailien.Specs;

namespace Mailien.UI.Services;

public sealed class KeymapService(WorkspaceStateService state, IMailienUiDataAdapter data)
{
    readonly WorkspaceStateService state = state ?? throw new ArgumentNullException(nameof(state));
    readonly IMailienUiDataAdapter data = data ?? throw new ArgumentNullException(nameof(data));

    public string? PendingChordPrefix { get; private set; }

    public void ClearPendingChord() => PendingChordPrefix = null;

    public static string NormalizeKeyChord(string key, bool ctrl = false, bool shift = false, bool alt = false, bool meta = false)
    {
        if (string.IsNullOrWhiteSpace(key))
            return string.Empty;

        var parts = new List<string>(4);
        if (ctrl) parts.Add("Ctrl");
        if (alt) parts.Add("Alt");
        if (meta) parts.Add("Meta");

        bool isSingleSymbol = key.Length == 1 && !char.IsLetterOrDigit(key[0]);
        if (shift && !isSingleSymbol)
            parts.Add("Shift");

        string normalizedKey = key.Length == 1
            ? (ctrl || alt || meta ? key.ToUpperInvariant() : key)
            : key.Trim();
        parts.Add(normalizedKey);
        return string.Join('+', parts);
    }

    public async Task<bool> TryDispatchKeyAsync(string rawKeyChord, string? context = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rawKeyChord))
            return false;

        string effectiveContext = string.IsNullOrWhiteSpace(context) ? this.state.ActivePerspectiveId : context;
        string candidate = rawKeyChord.Trim();

        // 1. Check multi-key chord completion against WorkspaceSpec.Keymaps first.
        if (PendingChordPrefix is not null)
        {
            string combined = $"{PendingChordPrefix} {candidate}";
            PendingChordPrefix = null;
            var chordMatch = FindKeymap(combined, effectiveContext);
            if (chordMatch is not null)
                return await ExecuteActionsAsync(chordMatch.Actions, ct);
        }

        // 2. Check if this key starts a declared multi-key chord.
        if (this.state.ActiveSpec.Keymaps.Any(k => MatchesContext(k, effectiveContext) && IsChordPrefix(k.Keys, candidate)))
        {
            PendingChordPrefix = candidate;
            return true;
        }

        // 3. Exact match in WorkspaceSpec.Keymaps (context-specific wins over global).
        var matched = FindKeymap(candidate, effectiveContext);
        if (matched is not null)
            return await ExecuteActionsAsync(matched.Actions, ct);

        // 4. Perspective shortcut matching (e.g. Ctrl+1..Ctrl+9).
        foreach (var perspective in this.state.ActiveSpec.Perspectives)
        {
            if (!string.IsNullOrWhiteSpace(perspective.Shortcut) &&
                ChordsEqual(perspective.Shortcut, candidate))
            {
                this.state.SetPerspective(perspective.Id);
                return true;
            }
        }

        if (candidate.Length == 6 && candidate.StartsWith("Ctrl+", StringComparison.OrdinalIgnoreCase) &&
            char.IsDigit(candidate[5]) && candidate[5] is >= '1' and <= '9')
        {
            return this.state.SelectPerspectiveByIndex(candidate[5] - '0');
        }

        // 5. Built-in Spec Time-Machine, Sculptor, and Settings shortcuts.
        if (ChordsEqual(candidate, "Ctrl+Z"))
            return this.state.Undo();
        if (ChordsEqual(candidate, "Ctrl+Shift+Z") || ChordsEqual(candidate, "Ctrl+Y"))
            return this.state.Redo();
        if (ChordsEqual(candidate, "Ctrl+K"))
        {
            this.state.ToggleSculptor();
            return true;
        }
        if (ChordsEqual(candidate, "Ctrl+,"))
        {
            this.state.OpenSettings();
            return true;
        }

        bool matchesActivePerspective = string.IsNullOrWhiteSpace(context)
            || string.Equals(context, this.state.ActivePerspectiveId, StringComparison.OrdinalIgnoreCase);
        if (matchesActivePerspective && ActivePerspectiveSupportsThreadNavigation())
        {
            if (ChordsEqual(candidate, "j"))
                return await ExecuteActionsAsync(["select_next"], ct);
            if (ChordsEqual(candidate, "k"))
                return await ExecuteActionsAsync(["select_prev"], ct);
            if (ChordsEqual(candidate, "x"))
                return await ExecuteActionsAsync(["toggle_select"], ct);
            if (ChordsEqual(candidate, "Ctrl+A") || ChordsEqual(candidate, "Meta+A"))
                return await ExecuteActionsAsync(["select_all"], ct);
        }

        return false;
    }

    public Task<bool> ExecuteActionsAsync(IReadOnlyList<string> actions, CancellationToken ct = default) =>
        ExecuteActionsAsync(actions, targetThreadIds: null, ct);

    public async Task<bool> ExecuteActionsAsync(
        IReadOnlyList<string> actions,
        IReadOnlyList<string>? targetThreadIds,
        CancellationToken ct = default)
    {
        if (actions.Count == 0)
            return false;

        bool executedAny = false;
        foreach (string action in actions)
        {
            if (string.IsNullOrWhiteSpace(action))
                continue;

            string trimmed = action.Trim();
            executedAny |= await ExecuteSingleActionAsync(trimmed, targetThreadIds, ct);
        }
        return executedAny;
    }

    IReadOnlyList<string> ResolveTargets(IReadOnlyList<string>? explicitTargets) =>
        explicitTargets is { Count: > 0 }
            ? explicitTargets
            : this.state.GetActionTargetThreadIds();

    async Task<bool> ExecuteSingleActionAsync(string action, IReadOnlyList<string>? explicitTargets, CancellationToken ct)
    {
        if (action.StartsWith("switch_perspective:", StringComparison.OrdinalIgnoreCase))
        {
            string id = action["switch_perspective:".Length..].Trim();
            this.state.SetPerspective(id);
            return true;
        }

        if (action.StartsWith("search:", StringComparison.OrdinalIgnoreCase))
        {
            this.state.SetSearchQuery(action["search:".Length..].Trim());
            return true;
        }

        if (action.StartsWith("label:", StringComparison.OrdinalIgnoreCase))
        {
            var targets = ResolveTargets(explicitTargets);
            if (targets.Count == 0)
                return false;
            string label = action["label:".Length..].Trim();
            await this.data.ApplyThreadsActionAsync(targets, "label", label, ct);
            this.state.Notify(FormatBulkActionNotice($"Added label '{label}' to", targets.Count));
            this.state.RaiseDataChanged();
            return true;
        }

        if (action.StartsWith("remove_label:", StringComparison.OrdinalIgnoreCase))
        {
            var targets = ResolveTargets(explicitTargets);
            if (targets.Count == 0)
                return false;
            string label = action["remove_label:".Length..].Trim();
            await this.data.ApplyThreadsActionAsync(targets, "remove_label", label, ct);
            this.state.Notify(FormatBulkActionNotice($"Removed label '{label}' from", targets.Count));
            this.state.RaiseDataChanged();
            return true;
        }

        if (action.StartsWith("snooze:", StringComparison.OrdinalIgnoreCase))
        {
            var targets = ResolveTargets(explicitTargets);
            if (targets.Count == 0)
                return false;
            string hours = action["snooze:".Length..].Trim();
            string effectiveHours = string.IsNullOrEmpty(hours) ? "16" : hours;
            await this.data.ApplyThreadsActionAsync(targets, "snooze", effectiveHours, ct);
            ClearRemovedSelection(targets);
            this.state.Notify(targets.Count == 1
                ? $"Snoozed thread for {effectiveHours}h."
                : $"Snoozed {targets.Count} threads for {effectiveHours}h.");
            this.state.RaiseDataChanged();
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
            case "toggle_select":
                if (!string.IsNullOrWhiteSpace(this.state.SelectedThreadId))
                {
                    this.state.ToggleThreadChecked(this.state.SelectedThreadId);
                    return true;
                }
                return false;
            case "select_all":
            {
                var visibleIds = this.state.GetNavigableThreadIds();
                if (visibleIds.Count == 0)
                    return false;
                this.state.SelectAllThreads(visibleIds);
                return true;
            }
            case "clear_selection":
                return this.state.ClearMultiSelection();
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
            {
                var targets = ResolveTargets(explicitTargets);
                if (targets.Count > 0)
                {
                    string normalizedAction = action.ToLowerInvariant();
                    await this.data.ApplyThreadsActionAsync(targets, normalizedAction, ct: ct);
                    if (normalizedAction is "archive" or "trash" or "purge")
                        ClearRemovedSelection(targets);
                    this.state.Notify(FormatBulkActionNotice($"Applied '{action}' to", targets.Count));
                    this.state.RaiseDataChanged();
                    return true;
                }
                return false;
            }
            case "snooze":
            {
                var targets = ResolveTargets(explicitTargets);
                if (targets.Count > 0)
                {
                    await this.data.ApplyThreadsActionAsync(targets, "snooze", "16", ct);
                    ClearRemovedSelection(targets);
                    this.state.Notify(targets.Count == 1
                        ? "Snoozed thread until tomorrow."
                        : $"Snoozed {targets.Count} threads until tomorrow.");
                    this.state.RaiseDataChanged();
                    return true;
                }
                return false;
            }
            case "open_dossier":
                if (this.state.ActiveSpec.Perspectives.FirstOrDefault(p => LayoutContainsComponent(p.Layout, "CorrespondentDossier")) is { } dossierPerspective)
                {
                    this.state.SetPerspective(dossierPerspective.Id);
                    return true;
                }
                this.state.Notify("Showing sender details for selected thread.");
                return true;
            case "open_compose":
                this.state.ToggleCompose(true);
                return true;
            case "reply":
            case "reply_all":
            case "forward":
                if (this.state.SelectedThreadId is { } rfThreadId)
                {
                    var msgs = await this.data.GetThreadMessagesAsync(rfThreadId, ct: ct);
                    var latest = msgs.Count > 0 ? msgs[^1] : null;
                    if (latest is null)
                        return false;
                    string lower = action.ToLowerInvariant();
                    UiComposeRequest req;
                    if (lower == "forward")
                    {
                        req = ComposeHtmlHelper.BuildForwardRequest(latest);
                    }
                    else
                    {
                        var identities = await this.data.GetSendIdentitiesAsync(ct);
                        string? selfEmail = identities.FirstOrDefault(i => i.IsDefault)?.Email ?? (identities.Count > 0 ? identities[0].Email : null);
                        req = ComposeHtmlHelper.BuildReplyRequest(latest, lower == "reply_all", selfEmail);
                    }
                    this.state.OpenCompose(req);
                    return true;
                }
                return false;
            case "open_sculptor":
                this.state.ToggleSculptor(true);
                return true;
            case "open_pack_picker":
                this.state.TogglePackPicker(true);
                return true;
            case "open_settings":
                this.state.OpenSettings();
                return true;
            case "undo_spec":
                return this.state.Undo();
            case "redo_spec":
                return this.state.Redo();
            default:
                this.state.Notify($"Action '{action}' queued.");
                return true;
        }
    }

    void ClearRemovedSelection(IReadOnlyList<string> removedThreadIds)
    {
        _ = this.state.UncheckThreads(removedThreadIds);
        if (!string.IsNullOrWhiteSpace(this.state.SelectedThreadId)
            && removedThreadIds.Contains(this.state.SelectedThreadId, StringComparer.Ordinal))
        {
            this.state.SelectThread(null);
        }
    }

    static string FormatBulkActionNotice(string prefix, int count) =>
        count == 1 ? $"{prefix} thread." : $"{prefix} {count} threads.";

    static bool LayoutContainsComponent(LayoutNode node, string component)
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

    bool ActivePerspectiveSupportsThreadNavigation()
    {
        if (this.state.GetNavigableThreadIds().Count > 0)
            return true;

        var layout = ResolveActiveLayout(this.state.ActivePerspective);
        return layout is not null
            && (LayoutContainsComponent(layout, "QueryThreadList")
                || LayoutContainsComponent(layout, "DigestPanel")
                || LayoutContainsComponent(layout, "AnnotationTable")
                || LayoutContainsComponent(layout, "KanbanBoard")
                || LayoutContainsComponent(layout, "ScamFeed"));
    }

    LayoutNode? ResolveActiveLayout(PerspectiveSpec? perspective) =>
        perspective is null
            ? null
            : this.state.IsMobile && perspective.MobileLayout is not null
                ? perspective.MobileLayout
                : perspective.Layout;

    static LayoutNode? FindPrimaryListNode(LayoutNode? node)
    {
        if (node is null)
            return null;

        if (string.Equals(node.Component, "QueryThreadList", StringComparison.OrdinalIgnoreCase)
            || string.Equals(node.Component, "DigestPanel", StringComparison.OrdinalIgnoreCase))
        {
            return node;
        }

        foreach (var child in node.Children)
        {
            if (FindPrimaryListNode(child) is { } found)
                return found;
        }

        return null;
    }

    async Task MoveSelectionAsync(int delta, CancellationToken ct)
    {
        var visibleIds = this.state.GetNavigableThreadIds();
        if (visibleIds.Count > 0)
        {
            int visibleCurrentIndex = -1;
            if (this.state.SelectedThreadId is not null)
            {
                for (int i = 0; i < visibleIds.Count; i++)
                {
                    if (string.Equals(visibleIds[i], this.state.SelectedThreadId, StringComparison.Ordinal))
                    {
                        visibleCurrentIndex = i;
                        break;
                    }
                }
            }

            int visibleNextIndex = visibleCurrentIndex < 0
                ? 0
                : Math.Clamp(visibleCurrentIndex + delta, 0, visibleIds.Count - 1);
            this.state.SelectThread(visibleIds[visibleNextIndex]);
            return;
        }

        var listNode = FindPrimaryListNode(ResolveActiveLayout(this.state.ActivePerspective));
        string defaultQuery = listNode is not null
            ? WidgetHelpers.GetString(listNode.Props, "query", "in:inbox")
            : "in:inbox";
        string query = string.IsNullOrWhiteSpace(this.state.SearchQuery) ? defaultQuery : this.state.SearchQuery;
        string? sort = listNode is not null ? WidgetHelpers.GetString(listNode.Props, "sort") : null;
        if (string.IsNullOrWhiteSpace(sort))
            sort = null;

        var threads = await this.data.QueryThreadsAsync(query, sort, ct: ct);
        if (threads.Count == 0)
            return;

        int currentIndex = -1;
        if (this.state.SelectedThreadId is not null)
        {
            for (int i = 0; i < threads.Count; i++)
            {
                if (string.Equals(threads[i].Id, this.state.SelectedThreadId, StringComparison.Ordinal))
                {
                    currentIndex = i;
                    break;
                }
            }
        }

        int nextIndex = currentIndex < 0
            ? 0
            : Math.Clamp(currentIndex + delta, 0, threads.Count - 1);
        this.state.SelectThread(threads[nextIndex].Id);
    }

    KeymapSpec? FindKeymap(string chord, string? context)
    {
        KeymapSpec? fallback = null;
        foreach (var km in this.state.ActiveSpec.Keymaps)
        {
            if (!ChordsEqual(km.Keys, chord))
                continue;

            if (!string.IsNullOrWhiteSpace(km.Context))
            {
                if (string.Equals(km.Context, context, StringComparison.OrdinalIgnoreCase))
                    return km;
            }
            else
            {
                fallback ??= km;
            }
        }
        return fallback;
    }

    static bool MatchesContext(KeymapSpec km, string? context) =>
        string.IsNullOrWhiteSpace(km.Context) || string.Equals(km.Context, context, StringComparison.OrdinalIgnoreCase);

    static bool IsChordPrefix(string declaredKeys, string prefix)
    {
        string[] parts = declaredKeys.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length > 1 && ChordsEqual(parts[0], prefix);
    }

    static bool ChordsEqual(string a, string b)
    {
        string[] partsA = a.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string[] partsB = b.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (partsA.Length != partsB.Length)
            return false;

        for (int i = 0; i < partsA.Length; i++)
        {
            string tokenA = partsA[i];
            string tokenB = partsB[i];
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
