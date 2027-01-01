using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using AwAUI.Platform;
using AwAUI.Shadcn;
using AwAUI.UI;
using Mailien.Domain;
using Mailien.Intelligence;
using Mailien.Specs;
using Mailien.UI.Services;
using UIButton = AwAUI.UI.Button;
using UIText = AwAUI.UI.Text;

namespace Mailien.Desktop.Components;

public abstract class MailienWidgetBase : Component
{
    public IReadOnlyDictionary<string, object?> Props { get; set; } = new Dictionary<string, object?>(StringComparer.Ordinal);

    protected override bool PropsEqual(Component other) => other is MailienWidgetBase o && DictionariesEqual(Props, o.Props);

    protected override void AdoptProps(Component other)
    {
        if (other is not MailienWidgetBase o)
            return;
        bool changed = !DictionariesEqual(Props, o.Props);
        Props = o.Props;
        if (changed)
            OnPropsUpdated();
    }

    protected virtual void OnPropsUpdated() { }

    static bool DictionariesEqual(IReadOnlyDictionary<string, object?> a, IReadOnlyDictionary<string, object?> b)
    {
        if (ReferenceEquals(a, b))
            return true;
        if (a.Count != b.Count)
            return false;
        foreach (var (k, v) in a)
        {
            if (!b.TryGetValue(k, out object? bv) || !Equals(v, bv))
                return false;
        }
        return true;
    }
}

public sealed partial class ScopeTreeView : MailienWidgetBase
{
    MailienAwAuiHost? host;
    IReadOnlyList<UiScopeItem> scopes = [];
    string? lastSearchQuery;

    protected override void OnMount()
    {
        host = Use<MailienAwAuiHost>();
        lastSearchQuery = host.State.SearchQuery;
        host.State.Changed += OnChanged;
        host.State.DataChanged += OnDataChanged;
        _ = LoadAsync(host);
    }

    protected override void OnUnmount()
    {
        if (host is not null)
        {
            host.State.Changed -= OnChanged;
            host.State.DataChanged -= OnDataChanged;
        }
    }

    protected override void OnPropsUpdated()
    {
        if (host is not null) _ = LoadAsync(host);
    }

    void OnChanged()
    {
        if (host is null)
            return;
        string current = host.State.SearchQuery;
        if (string.Equals(lastSearchQuery, current, StringComparison.Ordinal))
            return;
        lastSearchQuery = current;
        MailienAwAuiHost.PostToUi(Root, Invalidate);
    }
    void OnDataChanged() { if (host is not null) _ = LoadAsync(host); }

    async Task LoadAsync(MailienAwAuiHost host)
    {
        scopes = await host.Data.GetScopesAsync().ConfigureAwait(false);
        MailienAwAuiHost.PostToUi(Root, Invalidate);
    }

    protected override Node Build()
    {
        var host = this.host ?? Use<MailienAwAuiHost>();
        bool showCounts = WidgetHelpers.GetBool(Props, "showUnreadCounts", true);
        var body = new List<Node>();

        foreach (var group in scopes.GroupBy(s => s.Group, StringComparer.Ordinal))
        {
            var groupNodes = new List<Node> { UiHelpers.Label(group.Key, "mln-aw-group-title") };
            foreach (var scope in group)
            {
                bool active = string.Equals(host.State.SearchQuery, scope.Query, StringComparison.OrdinalIgnoreCase)
                             || (string.IsNullOrWhiteSpace(host.State.SearchQuery) && string.Equals(scope.Query, "in:inbox", StringComparison.OrdinalIgnoreCase));
                var rowChildren = new List<Node> { UiHelpers.Label(scope.Label, "mln-aw-scope-label") };
                if (showCounts && scope.UnreadCount > 0)
                    rowChildren.Add(UiHelpers.Chip(scope.UnreadCount.ToString(CultureInfo.InvariantCulture), BadgeVariant.Secondary));

                var btn = new UIButton
                {
                    Class = active ? "mln-aw-scope-item active" : "mln-aw-scope-item",
                    OnClick = _ => host.State.SetSearchQuery(scope.Query),
                    Children = [.. rowChildren]
                };
                groupNodes.Add(btn);
            }
            body.Add(UiHelpers.Box("mln-aw-scope-group", groupNodes));
        }

        return UiHelpers.Box("mln-aw-pane",
            UiHelpers.Box("mln-aw-pane-header", UiHelpers.Label("Scopes")),
            UiHelpers.ScrollBox("mln-aw-pane-body", body));
    }
}

sealed partial class ThreadRowItem : Component
{
    bool pendingShiftCheck;

    public required UiThreadSummary Thread { get; set; }
    public bool Selected { get; set; }
    public bool Checked { get; set; }
    public int CheckedCount { get; set; }
    public bool ShowChips { get; set; }
    public required IReadOnlyList<ContextMenuItemSpec> MenuItems { get; set; }
    public required Action<string, bool, bool> OnRowClick { get; set; }
    public required Action<string, bool, bool> OnToggleCheck { get; set; }
    public required Func<UiThreadSummary, ContextMenuItemSpec, Task> OnExecuteContextItem { get; set; }
    public required Action OnCustomizeMenu { get; set; }

    protected override bool PropsEqual(Component other) =>
        other is ThreadRowItem o
        && Thread == o.Thread
        && Selected == o.Selected
        && Checked == o.Checked
        && CheckedCount == o.CheckedCount
        && ShowChips == o.ShowChips
        && ReferenceEquals(MenuItems, o.MenuItems);

    protected override void AdoptProps(Component other)
    {
        if (other is not ThreadRowItem o)
            return;
        Thread = o.Thread;
        Selected = o.Selected;
        Checked = o.Checked;
        CheckedCount = o.CheckedCount;
        ShowChips = o.ShowChips;
        MenuItems = o.MenuItems;
        OnRowClick = o.OnRowClick;
        OnToggleCheck = o.OnToggleCheck;
        OnExecuteContextItem = o.OnExecuteContextItem;
        OnCustomizeMenu = o.OnCustomizeMenu;
    }

    protected override Node Build()
    {
        var thread = Thread;
        bool unread = thread.UnreadCount > 0;
        string rowClass = $"mln-aw-thread-row has-check{(Selected ? " selected" : "")}{(Checked ? " checked" : "")}";

        var contentChildren = new List<Node>
        {
            UiHelpers.Box("mln-aw-thread-top",
                UiHelpers.Label(thread.SenderName, "mln-aw-thread-sender"),
                UiHelpers.Label(UiHelpers.FormatRelativeTime(thread.LastMessageAt), "mln-aw-thread-time")),
            UiHelpers.Box("mln-aw-row",
                thread.IsStarred ? UiHelpers.Label("★", "mln-aw-star") : UiHelpers.Box(),
                UiHelpers.Label(thread.Subject, unread ? "mln-aw-thread-subject unread" : "mln-aw-thread-subject")),
            UiHelpers.Label(thread.Snippet, "mln-aw-thread-snippet")
        };

        var userLabels = thread.Labels
            .Where(UserLabelResolver.IsUserLabel)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (userLabels.Count > 0 || (ShowChips && (thread.Chips.Count > 0 || thread.LocalScamScore >= 25 || thread.HasAttachments)))
        {
            var chips = new List<Node>();
            foreach (string? lbl in userLabels)
                chips.Add(UiHelpers.Chip(lbl, BadgeVariant.Outline, "mln-aw-label-chip"));
            if (ShowChips)
            {
                foreach (string chip in thread.Chips)
                    chips.Add(UiHelpers.Chip(chip, BadgeVariant.Secondary));
                if (thread.LocalScamScore >= 25)
                    chips.Add(UiHelpers.Chip($"Risk {thread.LocalScamScore}", BadgeVariant.Destructive));
                if (thread.HasAttachments)
                    chips.Add(UiHelpers.Chip("Attachment", BadgeVariant.Outline));
            }
            contentChildren.Add(UiHelpers.Box("mln-aw-tag-row", chips));
        }

        var checkWrap = new Div
        {
            Class = "mln-aw-thread-check-wrap",
            Attributes = { ["data-thread-check"] = thread.Id },
            OnPointerDown = e => pendingShiftCheck = (e.Modifiers & KeyModifiers.Shift) != 0,
            OnClick = e => e.StopPropagation(),
            Children =
            [
                new Checkbox
                {
                    Key = $"chk-{thread.Id}",
                    Class = "mln-aw-thread-checkbox",
                    Checked = Checked,
                    CheckedChanged = isChecked =>
                    {
                        bool shift = pendingShiftCheck;
                        pendingShiftCheck = false;
                        OnToggleCheck(thread.Id, isChecked, shift);
                    }
                }
            ]
        };

        var rowDiv = new Div
        {
            Class = rowClass,
            Attributes =
            {
                ["data-thread-id"] = thread.Id,
                ["data-thread-checked"] = Checked ? "true" : "false"
            },
            OnClick = e =>
            {
                bool ctrlOrMeta = (e.Modifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0;
                bool shift = (e.Modifiers & KeyModifiers.Shift) != 0;
                OnRowClick(thread.Id, ctrlOrMeta, shift);
            },
            Children =
            [
                checkWrap,
                UiHelpers.Box("mln-aw-thread-content", contentChildren)
            ]
        };

        int bulkCount = Checked && CheckedCount > 1 ? CheckedCount : 1;
        var contextChildren = new List<Node>();
        for (int i = 0; i < MenuItems.Count; i++)
        {
            var item = MenuItems[i];
            if (item.SeparatorBefore)
                contextChildren.Add(new ContextMenuSeparator { Key = $"sep-{thread.Id}-{i}" });

            string label = QueryThreadListView.ResolveMenuLabel(item, thread, bulkCount);
            var itemNodes = new List<Node> { new UIText(label) };
            if (!string.IsNullOrWhiteSpace(item.Shortcut))
                itemNodes.Add(new ContextMenuShortcut { Key = $"shortcut-{thread.Id}-{i}", Children = [new UIText(item.Shortcut)] });

            contextChildren.Add(new ContextMenuItem
            {
                Key = $"item-{thread.Id}-{i}",
                Destructive = item.Danger,
                OnSelect = ev => _ = OnExecuteContextItem(thread, item),
                Children = [.. itemNodes]
            });
        }

        contextChildren.Add(new ContextMenuSeparator { Key = $"sep-ai-{thread.Id}" });
        contextChildren.Add(new ContextMenuItem
        {
            Key = $"item-ai-{thread.Id}",
            OnSelect = _ => OnCustomizeMenu(),
            Children = [new UIText("Customize context menu with AI…")]
        });

        return new ContextMenu
        {
            Key = thread.Id,
            Children =
            [
                new ContextMenuTrigger { Key = $"trigger-{thread.Id}", AsChild = true, Children = [rowDiv] },
                new ContextMenuContent { Key = $"content-{thread.Id}", Children = [.. contextChildren] }
            ]
        };
    }
}

public sealed partial class QueryThreadListView : MailienWidgetBase
{
    readonly string listSourceId = $"query-list:{Guid.NewGuid():N}";
    readonly Ref<Element> listScrollRef = new();
    readonly ScrollController listScrollController = new();
    MailienAwAuiHost? host;
    IReadOnlyList<UiThreadSummary> threads = [];
    string? lastQuery;
    string? lastRenderedSelectedThreadId;
    int lastRenderedSelectionRevision;
    string? lastScrolledThreadId;
    WorkspaceSpec? lastRenderedSpec;
    int lastOwnedThreadIndex = -1;
    int loadGeneration;
    bool bulkActionBusy;

    string BaseQuery => WidgetHelpers.GetString(Props, "query", "in:inbox");
    string Title => WidgetHelpers.GetString(Props, "title", "Threads");
    string Sort => WidgetHelpers.GetString(Props, "sort", "date_desc");
    bool ShowChips => WidgetHelpers.GetBool(Props, "showChips", true);

    string EffectiveQuery(MailienAwAuiHost host) =>
        string.IsNullOrWhiteSpace(host.State.SearchQuery) ? BaseQuery : host.State.SearchQuery;

    protected override void OnMount()
    {
        host = Use<MailienAwAuiHost>();
        lastRenderedSelectedThreadId = host.State.SelectedThreadId;
        lastRenderedSelectionRevision = host.State.SelectionRevision;
        lastRenderedSpec = host.State.ActiveSpec;
        host.State.Changed += OnStateChanged;
        host.State.DataChanged += OnDataChanged;
        _ = LoadAsync(host);
    }

    protected override void OnUnmount()
    {
        if (host is not null)
        {
            host.State.ClearVisibleThreadIds(listSourceId);
            host.State.Changed -= OnStateChanged;
            host.State.DataChanged -= OnDataChanged;
        }
    }

    protected override void OnPropsUpdated()
    {
        if (host is not null) _ = LoadAsync(host);
    }

    void OnStateChanged()
    {
        if (host is null)
            return;
        TrackOwnedSelection(host.State.SelectedThreadId, threads);
        if (!string.Equals(lastQuery, EffectiveQuery(host), StringComparison.Ordinal))
        {
            _ = LoadAsync(host);
        }
        else if (!string.Equals(lastRenderedSelectedThreadId, host.State.SelectedThreadId, StringComparison.Ordinal)
                 || lastRenderedSelectionRevision != host.State.SelectionRevision
                 || !ReferenceEquals(lastRenderedSpec, host.State.ActiveSpec))
        {
            MailienAwAuiHost.PostToUi(Root, Invalidate);
        }
    }

    void OnDataChanged()
    {
        if (host is not null)
            _ = LoadAsync(host);
    }

    void TrackOwnedSelection(string? selectedThreadId, IReadOnlyList<UiThreadSummary> list)
    {
        if (string.IsNullOrWhiteSpace(selectedThreadId))
            return;
        for (int i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i].Id, selectedThreadId, StringComparison.Ordinal))
            {
                lastOwnedThreadIndex = i;
                return;
            }
        }
    }

    async Task LoadAsync(MailienAwAuiHost host)
    {
        int generation = System.Threading.Interlocked.Increment(ref loadGeneration);
        string? previousQuery = lastQuery;
        var previousThreads = threads;
        string query = EffectiveQuery(host);
        bool queryChanged = previousQuery is not null && !string.Equals(previousQuery, query, StringComparison.Ordinal);
        lastQuery = query;

        var loadedThreads = await host.Data.QueryThreadsAsync(query, Sort).ConfigureAwait(false);
        if (generation != System.Threading.Volatile.Read(ref loadGeneration))
            return;

        threads = loadedThreads;

        MailienAwAuiHost.PostToUi(Root, () =>
        {
            if (generation != System.Threading.Volatile.Read(ref loadGeneration))
                return;

            List<string> loadedIds = [.. loadedThreads.Select(static t => t.Id)];
            host.State.SetVisibleThreadIds(listSourceId, loadedIds);
            if (previousThreads.Count > 0 && host.State.HasMultiSelection)
            {
                var loadedIdSet = new HashSet<string>(loadedIds, StringComparer.Ordinal);
                var disappeared = previousThreads
                    .Where(t => !loadedIdSet.Contains(t.Id))
                    .Select(static t => t.Id)
                    .ToList();
                if (disappeared.Count > 0)
                    _ = host.State.UncheckThreads(disappeared);
            }

            if (queryChanged)
            {
                lastScrolledThreadId = null;
                listScrollController.JumpTo(0, 0);
            }

            string? currentSelected = host.State.SelectedThreadId;
            bool selectedStillInList = !string.IsNullOrWhiteSpace(currentSelected)
                && loadedThreads.Any(t => string.Equals(t.Id, currentSelected, StringComparison.Ordinal));

            if (selectedStillInList)
            {
                TrackOwnedSelection(currentSelected, loadedThreads);
                Invalidate();
                return;
            }

            int previousIndex = -1;
            if (!string.IsNullOrWhiteSpace(currentSelected))
            {
                for (int i = 0; i < previousThreads.Count; i++)
                {
                    if (string.Equals(previousThreads[i].Id, currentSelected, StringComparison.Ordinal))
                    {
                        previousIndex = i;
                        break;
                    }
                }
            }
            else if (lastOwnedThreadIndex >= 0)
            {
                previousIndex = lastOwnedThreadIndex;
            }

            bool selectedLeftThisList = previousIndex >= 0 && !string.IsNullOrWhiteSpace(currentSelected);
            bool shouldReconcile = currentSelected is null || selectedLeftThisList || queryChanged;

            if (shouldReconcile)
            {
                if (loadedThreads.Count > 0)
                {
                    int nextIndex = previousIndex >= 0 && !queryChanged
                        ? Math.Min(previousIndex, loadedThreads.Count - 1)
                        : 0;
                    string nextId = loadedThreads[nextIndex].Id;
                    lastOwnedThreadIndex = nextIndex;
                    host.State.SelectThread(nextId);
                    Invalidate();
                    return;
                }

                lastOwnedThreadIndex = -1;
                if (currentSelected is not null)
                    host.State.SelectThread(null);
            }

            Invalidate();
        });
    }

    static readonly IReadOnlyList<ContextMenuItemSpec> DefaultThreadRowMenu = ContextMenuDefaults.ThreadRow();

    protected override Node Build()
    {
        var host = this.host ?? Use<MailienAwAuiHost>();
        string query = EffectiveQuery(host);
        lastRenderedSelectedThreadId = host.State.SelectedThreadId;
        lastRenderedSelectionRevision = host.State.SelectionRevision;
        lastRenderedSpec = host.State.ActiveSpec;
        var menuItems = host.State.ActiveSpec.ContextMenus.TryGetValue(ContextMenuDefaults.ThreadRowMenuKey, out var custom) && custom.Count > 0
            ? custom
            : DefaultThreadRowMenu;

        List<string> orderedIds = [.. threads.Select(static t => t.Id)];
        List<UiThreadSummary> checkedInList = [.. threads.Where(t => host.State.IsThreadChecked(t.Id))];
        int checkedCount = checkedInList.Count;
        bool allChecked = threads.Count > 0 && checkedCount == threads.Count;
        bool someChecked = checkedCount > 0 && checkedCount < threads.Count;

        var body = new List<Node>();
        if (threads.Count == 0)
        {
            body.Add(UiHelpers.Box("mln-aw-empty", new UIText($"No threads match '{query}'.")));
        }
        else
        {
            void HandleRowClick(string id, bool ctrlOrMeta, bool shift)
            {
                if (shift)
                {
                    host.State.SelectThreadRange(id, orderedIds, additive: ctrlOrMeta);
                }
                else if (ctrlOrMeta)
                {
                    host.State.ToggleThreadChecked(id);
                }
                else
                {
                    host.State.SelectThread(id);
                }
            }

            void HandleToggleCheck(string id, bool isChecked, bool shift)
            {
                if (shift)
                    host.State.SelectThreadRange(id, orderedIds, additive: true);
                else
                    host.State.SetThreadChecked(id, isChecked);
            }

            Task ExecuteItem(UiThreadSummary t, ContextMenuItemSpec item) => ExecuteContextItemAsync(host, t, item);
            void CustomizeMenu() => host.State.OpenSculptorWithPrompt("Customize the thread row right-click context menu (contextMenus.threadRow): ");

            foreach (var thread in threads)
            {
                bool selected = string.Equals(thread.Id, host.State.SelectedThreadId, StringComparison.Ordinal);
                bool isChecked = host.State.IsThreadChecked(thread.Id);
                body.Add(new ThreadRowItem
                {
                    Key = thread.Id,
                    Thread = thread,
                    Selected = selected,
                    Checked = isChecked,
                    CheckedCount = checkedCount,
                    ShowChips = ShowChips,
                    MenuItems = menuItems,
                    OnRowClick = HandleRowClick,
                    OnToggleCheck = HandleToggleCheck,
                    OnExecuteContextItem = ExecuteItem,
                    OnCustomizeMenu = CustomizeMenu
                });
            }
        }

        var paneBody = UiHelpers.ScrollBox("mln-aw-pane-body", body);
        paneBody.Ref = listScrollRef;
        paneBody.ScrollController = listScrollController;

        if (host.State.SelectedThreadId is { } selectedId
            && !string.IsNullOrWhiteSpace(selectedId)
            && !string.Equals(lastScrolledThreadId, selectedId, StringComparison.Ordinal)
            && threads.Any(t => string.Equals(t.Id, selectedId, StringComparison.Ordinal)))
        {
            ScheduleScrollSelectedIntoView(host, selectedId);
        }

        var headerLeft = new List<Node>();
        if (threads.Count > 0)
        {
            headerLeft.Add(new Div
            {
                Class = "mln-aw-select-all-wrap",
                Attributes = { ["data-thread-select-all"] = "true" },
                Children =
                [
                    new Checkbox
                    {
                        Key = $"select-all-{listSourceId}",
                        Class = "mln-aw-thread-checkbox",
                        Checked = allChecked,
                        Indeterminate = someChecked,
                        CheckedChanged = nextChecked =>
                        {
                            if (allChecked || !nextChecked)
                                _ = host.State.UncheckThreads(orderedIds);
                            else
                                host.State.SelectAllThreads(orderedIds);
                        }
                    }
                ]
            });
        }
        headerLeft.Add(UiHelpers.Label(Title));

        Node headerRight = checkedCount > 0
            ? UiHelpers.Label($"{checkedCount} selected", "mln-aw-selection-count")
            : UiHelpers.Label(threads.Count.ToString(CultureInfo.InvariantCulture), "mln-aw-muted");

        var paneChildren = new List<Node>
        {
            UiHelpers.Box("mln-aw-pane-header",
                UiHelpers.Box("mln-aw-pane-header-left", headerLeft),
                headerRight)
        };

        if (checkedCount > 0)
            paneChildren.Add(BuildBulkActionBar(host, query, checkedInList));

        paneChildren.Add(paneBody);
        return UiHelpers.Box("mln-aw-pane", paneChildren);
    }

    Div BuildBulkActionBar(MailienAwAuiHost host, string query, IReadOnlyList<UiThreadSummary> selectedThreads)
    {
        bool anyUnread = selectedThreads.Any(static t => t.UnreadCount > 0);
        bool anyUnstarred = selectedThreads.Any(static t => !t.IsStarred);
        bool isTrashView = query.Contains("in:trash", StringComparison.OrdinalIgnoreCase)
            || selectedThreads.All(static t => t.Labels.Contains("Trash", StringComparer.OrdinalIgnoreCase));

        var actions = new List<Node>
        {
            UiHelpers.Btn(
                "Archive",
                () => _ = ExecuteBulkActionAsync(host, selectedThreads, "archive", "Archived", clearsSelection: true),
                ButtonVariant.Outline,
                ButtonSize.Xs,
                disabled: bulkActionBusy),
            UiHelpers.Btn(
                anyUnread ? "Mark read" : "Mark unread",
                () => _ = ExecuteBulkActionAsync(
                    host,
                    selectedThreads,
                    anyUnread ? "mark_read" : "mark_unread",
                    anyUnread ? "Marked read" : "Marked unread",
                    clearsSelection: false),
                ButtonVariant.Outline,
                ButtonSize.Xs,
                disabled: bulkActionBusy),
            UiHelpers.Btn(
                anyUnstarred ? "Star" : "Unstar",
                () => _ = ExecuteBulkActionAsync(
                    host,
                    selectedThreads,
                    anyUnstarred ? "star" : "unstar",
                    anyUnstarred ? "Starred" : "Unstarred",
                    clearsSelection: false),
                ButtonVariant.Outline,
                ButtonSize.Xs,
                disabled: bulkActionBusy),
            UiHelpers.Btn(
                "Label…",
                () => host.RequestLabelPrompt(selectedThreads),
                ButtonVariant.Outline,
                ButtonSize.Xs,
                disabled: bulkActionBusy),
            UiHelpers.Btn(
                "Snooze",
                () => _ = ExecuteBulkActionAsync(host, selectedThreads, "snooze", "Snoozed", value: "16", clearsSelection: true),
                ButtonVariant.Outline,
                ButtonSize.Xs,
                disabled: bulkActionBusy),
            isTrashView
                ? UiHelpers.Btn(
                    "Delete forever",
                    () => _ = ExecuteBulkActionAsync(host, selectedThreads, "purge", "Deleted forever", clearsSelection: true),
                    ButtonVariant.Destructive,
                    ButtonSize.Xs,
                    disabled: bulkActionBusy)
                : UiHelpers.Btn(
                    "Trash",
                    () => _ = ExecuteBulkActionAsync(host, selectedThreads, "trash", "Moved to Trash", clearsSelection: true),
                    ButtonVariant.Destructive,
                    ButtonSize.Xs,
                    disabled: bulkActionBusy),
            UiHelpers.Btn(
                "Clear",
                () => _ = host.State.ClearMultiSelection(),
                ButtonVariant.Ghost,
                ButtonSize.Xs,
                disabled: bulkActionBusy)
        };

        return new Div
        {
            Class = "mln-aw-bulk-bar",
            Attributes = { ["data-bulk-bar"] = "true" },
            Children = [.. actions]
        };
    }

    async Task ExecuteBulkActionAsync(
        MailienAwAuiHost host,
        IReadOnlyList<UiThreadSummary> selectedThreads,
        string action,
        string toastTitle,
        string? value = null,
        bool clearsSelection = false)
    {
        if (bulkActionBusy || selectedThreads.Count == 0)
            return;

        bulkActionBusy = true;
        Invalidate();
        try
        {
            var ids = selectedThreads.Select(static t => t.Id).ToList();
            await host.Data.ApplyThreadsActionAsync(ids, action, value).ConfigureAwait(false);
            MailienAwAuiHost.PostToUi(Root, () =>
            {
                if (clearsSelection)
                {
                    _ = host.State.UncheckThreads(ids);
                    if (!string.IsNullOrWhiteSpace(host.State.SelectedThreadId)
                        && ids.Contains(host.State.SelectedThreadId, StringComparer.Ordinal))
                    {
                        host.State.SelectThread(null);
                    }
                }
                host.State.RaiseDataChanged();
                string desc = ids.Count == 1 ? selectedThreads[0].Subject : $"{ids.Count} threads";
                host.ShowToast(toastTitle, desc, ToastVariant.Info);
            });
        }
        catch (Exception ex)
        {
            MailienAwAuiHost.PostToUi(Root, () =>
                host.ShowToast("Bulk action failed", ex.Message, ToastVariant.Error));
        }
        finally
        {
            MailienAwAuiHost.PostToUi(Root, () =>
            {
                bulkActionBusy = false;
                Invalidate();
            });
        }
    }

    void ScheduleScrollSelectedIntoView(MailienAwAuiHost host, string targetId) =>
        Root?.RequestAfterLayout(() =>
        {
            if (!string.Equals(host.State.SelectedThreadId, targetId, StringComparison.Ordinal))
                return;
            var listScroll = listScrollRef.Current;
            var rowEl = DesktopScrollHelper.FindDescendantByAttribute(listScroll, "data-thread-id", targetId)
                ?? DesktopScrollHelper.FindSelectedThreadRow(listScroll);
            if (DesktopScrollHelper.ScrollChildIntoView(listScroll, rowEl))
                lastScrolledThreadId = targetId;
        });

    internal static string ResolveMenuLabel(ContextMenuItemSpec item, UiThreadSummary thread, int targetCount = 1)
    {
        string baseLabel = string.IsNullOrWhiteSpace(item.AltLabel)
            ? item.Label
            : item.Action.ToLowerInvariant() switch
            {
                "toggle_star" => thread.IsStarred ? item.AltLabel : item.Label,
                "toggle_read" => thread.UnreadCount > 0 ? item.Label : item.AltLabel,
                _ => item.Label
            };

        return targetCount > 1 && !string.Equals(item.Action, "open_dossier", StringComparison.OrdinalIgnoreCase)
            ? $"{baseLabel} ({targetCount})"
            : baseLabel;
    }

    async Task ExecuteContextItemAsync(MailienAwAuiHost host, UiThreadSummary thread, ContextMenuItemSpec item)
    {
        var targetIds = host.State.GetActionTargetThreadIds(thread.Id);
        List<UiThreadSummary> targetThreads = [.. threads.Where(t => targetIds.Contains(t.Id, StringComparer.Ordinal))];
        if (targetThreads.Count == 0)
            targetThreads = [thread];

        if (targetIds.Count <= 1)
            host.State.SelectThread(thread.Id);

        string toastDesc = targetThreads.Count == 1 ? thread.Subject : $"{targetThreads.Count} threads";

        if (item.MacroSteps.Count > 0)
        {
            _ = await host.Keymaps.ExecuteActionsAsync(item.MacroSteps, targetThreadIds: targetIds).ConfigureAwait(false);
            MailienAwAuiHost.PostToUi(Root, () =>
                host.ShowToast($"Ran '{item.Label}'", toastDesc, ToastVariant.Info));
            return;
        }

        string action = item.Action.Trim().ToLowerInvariant();
        if (action == "prompt_label")
        {
            MailienAwAuiHost.PostToUi(Root, () => host.RequestLabelPrompt(targetThreads));
            return;
        }

        string effectiveAction = item.Action.Trim();
        if (action == "snooze" && item.Params.TryGetValue("hours", out object? rawHours) && rawHours is not null)
            effectiveAction = $"snooze:{Convert.ToString(rawHours, CultureInfo.InvariantCulture)}";

        _ = await host.Keymaps.ExecuteActionsAsync([effectiveAction], targetThreadIds: targetIds).ConfigureAwait(false);
        MailienAwAuiHost.PostToUi(Root, () =>
            host.ShowToast(ResolveMenuLabel(item, thread, targetThreads.Count), toastDesc, ToastVariant.Info));
    }
}

public sealed partial class ThreadReaderView : MailienWidgetBase
{
    enum EmailViewMode
    {
        Native,
        PlainText
    }

    readonly ScrollController readerScrollController = new();
    MailienAwAuiHost? host;
    string? loadedThreadId;
    int loadGeneration;
    bool allowRemoteImagesOnce;
    bool darkCanvasMode;
    readonly Dictionary<string, EmailViewMode> viewModeByMessageId = [with(StringComparer.Ordinal)];
    Dictionary<string, IReadOnlyList<HtmlEmailNode>> preParsedAstByMessageId = [with(StringComparer.Ordinal)];
    IReadOnlyList<UiMessageView> messages = [];
    IReadOnlyList<UiLensCardView> lensCards = [];

    protected override void OnMount()
    {
        host = Use<MailienAwAuiHost>();
        host.State.Changed += OnStateChanged;
        host.State.DataChanged += OnDataChanged;
        _ = LoadAsync(host);
    }

    protected override void OnUnmount()
    {
        if (host is not null)
        {
            host.State.Changed -= OnStateChanged;
            host.State.DataChanged -= OnDataChanged;
        }
    }

    protected override void OnPropsUpdated()
    {
        if (host is not null) _ = LoadAsync(host);
    }

    void OnStateChanged()
    {
        if (host is null)
            return;
        if (!string.Equals(loadedThreadId, host.State.SelectedThreadId, StringComparison.Ordinal))
            _ = LoadAsync(host);
    }

    void OnDataChanged() { if (host is not null) _ = LoadAsync(host); }

    async Task LoadAsync(MailienAwAuiHost host)
    {
        int generation = System.Threading.Interlocked.Increment(ref loadGeneration);
        string? nextThreadId = host.State.SelectedThreadId;
        if (!string.Equals(loadedThreadId, nextThreadId, StringComparison.Ordinal))
        {
            allowRemoteImagesOnce = false;
            loadedThreadId = nextThreadId;
            messages = [];
            lensCards = [];
            preParsedAstByMessageId = [with(StringComparer.Ordinal)];
            MailienAwAuiHost.PostToUi(Root, () => readerScrollController.JumpTo(0, 0));
        }

        if (string.IsNullOrWhiteSpace(nextThreadId))
        {
            messages = [];
            lensCards = [];
            preParsedAstByMessageId = [with(StringComparer.Ordinal)];
            MailienAwAuiHost.PostToUi(Root, Invalidate);
            return;
        }

        var loadedMessages = await host.Data.GetThreadMessagesAsync(nextThreadId, allowRemoteImagesOnce).ConfigureAwait(false);
        var loadedCards = WidgetHelpers.GetBool(Props, "showLenses", true)
            ? await host.Data.GetLensCardsAsync(nextThreadId).ConfigureAwait(false)
            : [];

        var parsedAsts = new Dictionary<string, IReadOnlyList<HtmlEmailNode>>(StringComparer.Ordinal);
        foreach (var msg in loadedMessages)
        {
            if (msg.HasHtmlBody && !string.IsNullOrWhiteSpace(msg.SanitizedHtml))
                parsedAsts[msg.Id] = HtmlEmailDocumentParser.Parse(msg.SanitizedHtml);
        }

        if (generation != System.Threading.Volatile.Read(ref loadGeneration)
            || !string.Equals(host.State.SelectedThreadId, nextThreadId, StringComparison.Ordinal))
        {
            return;
        }

        messages = loadedMessages;
        lensCards = loadedCards;
        preParsedAstByMessageId = parsedAsts;
        MailienAwAuiHost.PostToUi(Root, Invalidate);
    }

    protected override Node Build()
    {
        var host = this.host ?? Use<MailienAwAuiHost>();
        string? threadId = host.State.SelectedThreadId;
        if (string.IsNullOrWhiteSpace(threadId)
            || !string.Equals(loadedThreadId, threadId, StringComparison.Ordinal)
            || messages.Count == 0)
        {
            var emptyBody = UiHelpers.ScrollBox("mln-aw-pane-body", UiHelpers.Box("mln-aw-empty", new UIText("Select a conversation to read.")));
            emptyBody.Key = "reader-body";
            emptyBody.ScrollController = readerScrollController;
            return UiHelpers.Box("mln-aw-pane",
                UiHelpers.Box("mln-aw-pane-header", UiHelpers.Label("Reader")),
                emptyBody);
        }

        var latest = messages[^1];
        bool anyStarred = messages.Any(m => m.IsStarred);

        var body = new List<Node>
        {
            UiHelpers.Box("mln-aw-row",
                UiHelpers.Btn("Reply", () => _ = OpenReplyAsync(host, latest, replyAll: false), ButtonVariant.Default),
                UiHelpers.Btn("Reply All", () => _ = OpenReplyAsync(host, latest, replyAll: true)),
                UiHelpers.Btn("Forward", () => host.State.OpenCompose(ComposeHtmlHelper.BuildForwardRequest(latest))),
                UiHelpers.Btn(anyStarred ? "Unstar" : "Star", () => _ = ThreadActionAsync(host, threadId, "toggle_star")),
                UiHelpers.Btn("Mark Unread", () => _ = ThreadActionAsync(host, threadId, "mark_unread")),
                UiHelpers.Btn("Archive", () => _ = ThreadActionAsync(host, threadId, "archive")),
                UiHelpers.Btn("Trash", () => _ = ThreadActionAsync(host, threadId, "trash"), ButtonVariant.Destructive))
        };

        var threadUserLabels = messages
            .SelectMany(m => m.Labels)
            .Where(UserLabelResolver.IsUserLabel)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(l => l, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (threadUserLabels.Count > 0)
        {
            body.Add(UiHelpers.Box("mln-aw-tag-row",
                threadUserLabels.Select(lbl => (Node)UiHelpers.Chip(lbl, BadgeVariant.Secondary, "mln-aw-label-chip")).ToList()));
        }

        foreach (var card in lensCards)
        {
            string cls = card.Severity switch
            {
                "danger" => "mln-aw-lens-card danger",
                "warning" => "mln-aw-lens-card warning",
                _ => "mln-aw-lens-card"
            };
            var cardNodes = new List<Node>
            {
                UiHelpers.Box("mln-aw-thread-top",
                    UiHelpers.Label(card.Title, "mln-aw-thread-sender"),
                    UiHelpers.Box("mln-aw-row",
                        string.IsNullOrWhiteSpace(card.Badge) ? UiHelpers.Box() : UiHelpers.Chip(card.Badge!, BadgeVariant.Secondary),
                        card.SourceLens is not null
                            ? UiHelpers.Btn("Inspect / Fork", () => host.State.OpenLensInspector(card.SourceLens), ButtonVariant.Ghost, ButtonSize.Xs)
                            : UiHelpers.Box()))
            };
            if (card.Fields.Count > 0)
            {
                cardNodes.Add(UiHelpers.Box("mln-aw-tag-row",
                    card.Fields.Select(kv => (Node)UiHelpers.Chip($"{kv.Key}: {kv.Value}", BadgeVariant.Outline)).ToList()));
            }
            if (card.Actions.Count > 0)
            {
                cardNodes.Add(UiHelpers.Box("mln-aw-row",
                    card.Actions.Select(a => (Node)UiHelpers.Btn(a.Label, () => _ = RunLensActionAsync(host, card, a), ButtonVariant.Outline, ButtonSize.Xs)).ToList()));
            }
            body.Add(UiHelpers.Box(cls, cardNodes));
        }

        foreach (var msg in messages)
        {
            var mode = viewModeByMessageId.TryGetValue(msg.Id, out var savedMode)
                ? savedMode
                : EmailViewMode.Native;
            var headActions = new List<Node>();
            if (msg.HasHtmlBody)
            {
                headActions.Add(UiHelpers.Btn(
                    "Native",
                    () =>
                    {
                        viewModeByMessageId[msg.Id] = EmailViewMode.Native;
                        Invalidate();
                    },
                    mode == EmailViewMode.Native ? ButtonVariant.Secondary : ButtonVariant.Ghost,
                    ButtonSize.Xs));

                headActions.Add(UiHelpers.Btn(
                    "Plain Text",
                    () =>
                    {
                        viewModeByMessageId[msg.Id] = EmailViewMode.PlainText;
                        Invalidate();
                    },
                    mode == EmailViewMode.PlainText ? ButtonVariant.Secondary : ButtonVariant.Ghost,
                    ButtonSize.Xs));

                if (mode != EmailViewMode.PlainText)
                {
                    headActions.Add(UiHelpers.Btn(
                        darkCanvasMode ? "Paper" : "Dark",
                        () =>
                        {
                            darkCanvasMode = !darkCanvasMode;
                            Invalidate();
                        },
                        ButtonVariant.Ghost,
                        ButtonSize.Xs));
                }
            }

            headActions.Add(UiHelpers.Btn("Reply", () => _ = OpenReplyAsync(host, msg, replyAll: false), ButtonVariant.Ghost, ButtonSize.Xs));
            headActions.Add(UiHelpers.Btn("Reply All", () => _ = OpenReplyAsync(host, msg, replyAll: true), ButtonVariant.Ghost, ButtonSize.Xs));
            headActions.Add(UiHelpers.Btn("Fwd", () => host.State.OpenCompose(ComposeHtmlHelper.BuildForwardRequest(msg)), ButtonVariant.Ghost, ButtonSize.Xs));
            headActions.Add(msg.LocalScamScore >= 25
                ? UiHelpers.Chip($"Scam risk {msg.LocalScamScore}", BadgeVariant.Destructive)
                : UiHelpers.Chip("Verified", BadgeVariant.Outline));

            var msgNodes = new List<Node>
            {
                UiHelpers.Box("mln-aw-message-head",
                    UiHelpers.Box("mln-aw-col",
                        UiHelpers.Label($"{msg.From.Name} <{msg.From.Email}>", "mln-aw-thread-sender"),
                        UiHelpers.Label(msg.Date.ToLocalTime().ToString("g", CultureInfo.InvariantCulture), "mln-aw-muted")),
                    UiHelpers.Box("mln-aw-row", headActions))
            };

            if (msg.HasBlockedRemoteImages)
            {
                msgNodes.Add(UiHelpers.Box("mln-aw-banner-warn",
                    UiHelpers.Label($"Blocked {msg.BlockedImageUrls.Count} remote tracking image(s)."),
                    UiHelpers.Box("mln-aw-row",
                        UiHelpers.Btn("Load Images", () => _ = host.RunUiAsync(Root, async () =>
                        {
                            allowRemoteImagesOnce = true;
                            await LoadAsync(host).ConfigureAwait(false);
                        }, Invalidate), ButtonVariant.Outline, ButtonSize.Xs),
                        UiHelpers.Btn("Trust Sender Images", () => _ = host.RunUiAsync(Root, async () =>
                        {
                            await host.Data.AllowRemoteImagesForSenderAsync(msg.From.Email).ConfigureAwait(false);
                            await LoadAsync(host).ConfigureAwait(false);
                        }, Invalidate), ButtonVariant.Outline, ButtonSize.Xs))));
            }

            if (msg.HasHtmlBody && mode == EmailViewMode.Native && !string.IsNullOrWhiteSpace(msg.SanitizedHtml))
            {
                _ = preParsedAstByMessageId.TryGetValue(msg.Id, out var preParsed);
                msgNodes.Add(new HtmlEmailView
                {
                    Key = $"html-{msg.Id}",
                    Html = msg.SanitizedHtml,
                    PreParsedAst = preParsed,
                    PaperSurface = !darkCanvasMode,
                    ImageLoader = host.ImageLoader,
                    OnOpenLink = url =>
                    {
                        if (!HtmlEmailView.TryOpenExternalUrl(url, out string? err))
                            host.ShowToast("Could not open link", err ?? "Blocked URL scheme.", ToastVariant.Error);
                    }
                });
            }
            else
            {
                msgNodes.Add(UiHelpers.Label(
                    HtmlEmailDocumentParser.StripLeadingMimeHeaders(msg.BodyText),
                    "mln-aw-message-body"));
            }

            if (msg.Attachments.Count > 0)
            {
                msgNodes.Add(UiHelpers.Box("mln-aw-tag-row",
                    msg.Attachments.Select(a => (Node)UiHelpers.Chip($"📎 {a.Filename}", BadgeVariant.Outline)).ToList()));
            }

            body.Add(UiHelpers.Box("mln-aw-message-card", msgNodes));
        }

        var paneBody = UiHelpers.ScrollBox("mln-aw-pane-body", body);
        paneBody.Key = "reader-body";
        paneBody.ScrollController = readerScrollController;

        return UiHelpers.Box("mln-aw-pane",
            UiHelpers.Box("mln-aw-pane-header",
                UiHelpers.Label(latest.Subject, "mln-aw-reader-subject"),
                UiHelpers.Label($"{messages.Count} msg", "mln-aw-muted")),
            paneBody);
    }

    async Task OpenReplyAsync(MailienAwAuiHost host, UiMessageView target, bool replyAll)
    {
        string? selfEmail = null;
        try
        {
            var identities = await host.Data.GetSendIdentitiesAsync().ConfigureAwait(false);
            selfEmail = identities.FirstOrDefault(i => i.IsDefault && string.Equals(i.AccountId, target.AccountId, StringComparison.Ordinal))?.Email
                        ?? identities.FirstOrDefault(i => i.IsDefault)?.Email
                        ?? (identities.Count > 0 ? identities[0].Email : null);
        }
        catch
        {
            // Fall back to replying without self-deduplication.
        }

        var req = ComposeHtmlHelper.BuildReplyRequest(target, replyAll, selfEmail);
        MailienAwAuiHost.PostToUi(Root, () => host.State.OpenCompose(req));
    }

    static bool IsListRemovingAction(string action) =>
        action.Trim().ToLowerInvariant() is "trash" or "purge" or "archive" or "snooze" or "copy_and_trash" or "delete";

    async Task ThreadActionAsync(MailienAwAuiHost host, string threadId, string action)
    {
        bool clearSelection = IsListRemovingAction(action)
            && string.Equals(host.State.SelectedThreadId, threadId, StringComparison.Ordinal);
        if (clearSelection)
        {
            MailienAwAuiHost.PostToUi(Root, () =>
            {
                loadedThreadId = null;
                messages = [];
                lensCards = [];
                preParsedAstByMessageId = [with(StringComparer.Ordinal)];
                readerScrollController.JumpTo(0, 0);
                host.State.SelectThread(null);
            });
        }

        try
        {
            await host.Data.ApplyThreadActionAsync(threadId, action).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            MailienAwAuiHost.PostToUi(Root, () =>
            {
                host.State.RaiseDataChanged();
                host.ShowToast($"Failed to apply '{action}'", ex.Message, ToastVariant.Error);
            });
            return;
        }

        MailienAwAuiHost.PostToUi(Root, () =>
        {
            host.State.RaiseDataChanged();
            host.ShowToast($"Applied '{action}'", null, ToastVariant.Info);
        });
    }

    async Task RunLensActionAsync(MailienAwAuiHost host, UiLensCardView card, CardActionSpec action)
    {
        bool isCopyAndTrash = string.Equals(action.Action, "copy_and_trash", StringComparison.OrdinalIgnoreCase);
        bool clearOptimistic = isCopyAndTrash
            && string.Equals(host.State.SelectedThreadId, card.ThreadId, StringComparison.Ordinal);

        if (isCopyAndTrash && card.Fields.TryGetValue("code", out string? otpCode) && !string.IsNullOrWhiteSpace(otpCode))
        {
            bool isSensitive = string.Equals(card.Namespace, "otp", StringComparison.OrdinalIgnoreCase)
                || string.Equals(card.LensId, OtpLens.LensId, StringComparison.OrdinalIgnoreCase);
            if (!DesktopClipboard.TryCopyText(otpCode.Trim(), out string? clipErr, sensitive: isSensitive))
            {
                MailienAwAuiHost.PostToUi(Root, () =>
                    host.ShowToast(action.Label, string.IsNullOrWhiteSpace(clipErr) ? "Could not write to system clipboard." : $"Clipboard copy failed: {clipErr}", ToastVariant.Error));
                return;
            }
        }

        if (clearOptimistic)
        {
            MailienAwAuiHost.PostToUi(Root, () =>
            {
                loadedThreadId = null;
                messages = [];
                lensCards = [];
                preParsedAstByMessageId = [with(StringComparer.Ordinal)];
                readerScrollController.JumpTo(0, 0);
                host.State.SelectThread(null);
            });
        }

        UiMailboxActionResult res;
        try
        {
            res = await host.Data.ExecuteLensCardActionAsync(card, action.Action, action.Params).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            MailienAwAuiHost.PostToUi(Root, () =>
            {
                host.State.RaiseDataChanged();
                host.ShowToast(action.Label, ex.Message, ToastVariant.Error);
            });
            return;
        }

        bool ok = res.Ok;
        string message = res.Message;

        if (!isCopyAndTrash && !string.IsNullOrEmpty(res.ClipboardText))
        {
            bool isSensitive = string.Equals(card.Namespace, "otp", StringComparison.OrdinalIgnoreCase)
                || string.Equals(card.LensId, OtpLens.LensId, StringComparison.OrdinalIgnoreCase);
            if (!DesktopClipboard.TryCopyText(res.ClipboardText, out string? clipErr, sensitive: isSensitive))
            {
                ok = false;
                message = string.IsNullOrWhiteSpace(clipErr)
                    ? "Could not write to system clipboard."
                    : $"Clipboard copy failed: {clipErr}";
            }
        }

        bool clearSelection = ok
            && !clearOptimistic
            && IsListRemovingAction(action.Action)
            && string.Equals(host.State.SelectedThreadId, card.ThreadId, StringComparison.Ordinal);

        MailienAwAuiHost.PostToUi(Root, () =>
        {
            if (clearSelection)
            {
                loadedThreadId = null;
                messages = [];
                lensCards = [];
                preParsedAstByMessageId = [with(StringComparer.Ordinal)];
                readerScrollController.JumpTo(0, 0);
                host.State.SelectThread(null);
            }
            host.State.RaiseDataChanged();
            host.ShowToast(action.Label, message, ok ? ToastVariant.Success : ToastVariant.Error);
        });
    }
}

public sealed partial class ContactsPaneView : MailienWidgetBase
{
    IReadOnlyList<UiContactView> contacts = [];
    MailienAwAuiHost? host;

    protected override void OnMount()
    {
        host = Use<MailienAwAuiHost>();
        _ = LoadAsync(host);
    }

    protected override void OnPropsUpdated()
    {
        if (host is not null) _ = LoadAsync(host);
    }

    async Task LoadAsync(MailienAwAuiHost host)
    {
        contacts = await host.Data.GetContactsAsync(WidgetHelpers.GetString(Props, "query"), WidgetHelpers.GetString(Props, "group")).ConfigureAwait(false);
        MailienAwAuiHost.PostToUi(Root, Invalidate);
    }

    protected override Node Build()
    {
        var host = this.host ?? Use<MailienAwAuiHost>();
        var body = contacts.Count == 0
            ? new List<Node> { UiHelpers.Box("mln-aw-empty", new UIText("No contacts found.")) }
            : [.. contacts.Select(c =>
            {
                string? firstEmail = c.Emails.Count > 0 ? c.Emails[0] : null;
                string addr = string.IsNullOrWhiteSpace(firstEmail)
                    ? string.Empty
                    : new EmailAddress(c.DisplayName, firstEmail).Formatted;
                return (Node)UiHelpers.Box("mln-aw-message-card",
                    UiHelpers.Box("mln-aw-thread-top",
                        UiHelpers.Box("mln-aw-col",
                            UiHelpers.Label(c.DisplayName, "mln-aw-thread-sender"),
                            UiHelpers.Label(string.Join(", ", c.Emails), "mln-aw-muted")),
                        !string.IsNullOrWhiteSpace(addr)
                            ? UiHelpers.Btn("Email", () => host.State.OpenCompose(new UiComposeRequest(To: addr)), ButtonVariant.Outline, ButtonSize.Xs)
                            : UiHelpers.Box()));
            })];

        return UiHelpers.Box("mln-aw-pane",
            UiHelpers.Box("mln-aw-pane-header", UiHelpers.Label("Contacts")),
            UiHelpers.ScrollBox("mln-aw-pane-body", body));
    }
}

public sealed partial class CorrespondentDossierView : MailienWidgetBase
{
    MailienAwAuiHost? host;
    UiDossierView? dossier;

    protected override void OnMount()
    {
        host = Use<MailienAwAuiHost>();
        host.State.Changed += OnChanged;
        _ = LoadAsync(host);
    }

    protected override void OnUnmount() => host?.State.Changed -= OnChanged;

    protected override void OnPropsUpdated()
    {
        if (host is not null) _ = LoadAsync(host);
    }

    void OnChanged() { if (host is not null) _ = LoadAsync(host); }

    async Task LoadAsync(MailienAwAuiHost host)
    {
        if (string.IsNullOrWhiteSpace(host.State.SelectedThreadId))
        {
            dossier = null;
            MailienAwAuiHost.PostToUi(Root, Invalidate);
            return;
        }
        var msgs = await host.Data.GetThreadMessagesAsync(host.State.SelectedThreadId).ConfigureAwait(false);
        string? sender = msgs.Count > 0 ? msgs[^1].From.Email : null;
        dossier = await host.Data.GetDossierAsync(sender).ConfigureAwait(false);
        MailienAwAuiHost.PostToUi(Root, Invalidate);
    }

    protected override Node Build()
    {
        var body = new List<Node>();
        if (dossier is null)
        {
            body.Add(UiHelpers.Box("mln-aw-empty", new UIText("Select a thread to inspect the sender.")));
        }
        else
        {
            body.Add(UiHelpers.Label(dossier.DisplayName, "mln-aw-thread-sender"));
            body.Add(UiHelpers.Label(dossier.Email, "mln-aw-muted"));
            if (dossier.DomainIntel is { } intel)
                body.Add(UiHelpers.Chip($"Domain age: {intel.AgeDays}d · {intel.Registrar}", BadgeVariant.Outline));
            if (dossier.RecentThreads.Count > 0)
            {
                body.Add(UiHelpers.Label("Recent Threads", "mln-aw-section-label"));
                foreach (var t in dossier.RecentThreads)
                    body.Add(UiHelpers.Label($"• {t.Subject}", "mln-aw-thread-snippet"));
            }
        }
        return UiHelpers.Box("mln-aw-pane",
            UiHelpers.Box("mln-aw-pane-header", UiHelpers.Label("Correspondent Dossier")),
            UiHelpers.ScrollBox("mln-aw-pane-body", body));
    }
}

public sealed partial class KanbanBoardView : MailienWidgetBase
{
    readonly string listSourceId = $"kanban:{Guid.NewGuid():N}";
    readonly Dictionary<string, Ref<Element>> columnScrollRefs = [with(StringComparer.Ordinal)];
    MailienAwAuiHost? host;
    List<(string Title, string Query, IReadOnlyList<UiThreadSummary> Threads)> columns = [];
    string? lastSearchQuery;
    string? lastScrolledThreadId;

    string BoardTitle => WidgetHelpers.GetString(Props, "title",
        WidgetHelpers.IsLabelSourceKanban(Props) ? "Label Swimlanes" : "Kanban Board");
    string Sort => WidgetHelpers.GetString(Props, "sort", "date_desc");
    bool ShowChips => WidgetHelpers.GetBool(Props, "showChips", true);
    int ColumnWidth => Math.Clamp(WidgetHelpers.GetInt(Props, "columnWidth", 290), 220, 560);

    protected override void OnMount()
    {
        host = Use<MailienAwAuiHost>();
        host.State.Changed += OnStateChanged;
        host.State.DataChanged += OnDataChanged;
        _ = LoadAsync(host);
    }

    protected override void OnUnmount()
    {
        if (host is not null)
        {
            host.State.ClearVisibleThreadIds(listSourceId);
            host.State.Changed -= OnStateChanged;
            host.State.DataChanged -= OnDataChanged;
        }
    }

    protected override void OnPropsUpdated()
    {
        if (host is not null) _ = LoadAsync(host);
    }

    void OnStateChanged()
    {
        if (host is null)
            return;
        string currentSearch = host.State.SearchQuery ?? string.Empty;
        if (!string.Equals(lastSearchQuery, currentSearch, StringComparison.Ordinal))
            _ = LoadAsync(host);
        else
            MailienAwAuiHost.PostToUi(Root, Invalidate);
    }

    void OnDataChanged() { if (host is not null) _ = LoadAsync(host); }

    async Task LoadAsync(MailienAwAuiHost host)
    {
        IReadOnlyList<string>? availableLabels = null;
        if (WidgetHelpers.IsLabelSourceKanban(Props))
        {
            var scopes = await host.Data.GetScopesAsync().ConfigureAwait(false);
            availableLabels = [.. scopes
                .Where(s => string.Equals(s.Group, "Labels", StringComparison.OrdinalIgnoreCase))
                .Select(s => s.Label)];
        }

        string search = (host.State.SearchQuery ?? string.Empty).Trim();
        lastSearchQuery = search;

        var configs = WidgetHelpers.ResolveKanbanColumns(Props, availableLabels);
        var cols = new List<(string Title, string Query, IReadOnlyList<UiThreadSummary> Threads)>(configs.Count);
        foreach (var cfg in configs)
        {
            string effectiveQuery = string.IsNullOrEmpty(search)
                ? cfg.Query
                : $"{cfg.Query} {search}";
            var threads = await host.Data.QueryThreadsAsync(effectiveQuery, Sort).ConfigureAwait(false);
            cols.Add((cfg.Title, cfg.Query, threads));
        }

        var previousColumns = columns;
        columns = cols;
        var allThreads = cols.SelectMany(c => c.Threads).ToList();
        host.State.SetVisibleThreadIds(listSourceId, [.. allThreads.Select(static t => t.Id).Distinct(StringComparer.Ordinal)]);
        string? currentSelected = host.State.SelectedThreadId;
        bool stillPresent = !string.IsNullOrWhiteSpace(currentSelected)
            && allThreads.Any(t => string.Equals(t.Id, currentSelected, StringComparison.Ordinal));
        bool wasPresent = !string.IsNullOrWhiteSpace(currentSelected)
            && previousColumns.SelectMany(c => c.Threads).Any(t => string.Equals(t.Id, currentSelected, StringComparison.Ordinal));

        if (!stillPresent && (currentSelected is null || wasPresent))
        {
            string? nextId = allThreads.FirstOrDefault()?.Id;
            if (!string.Equals(currentSelected, nextId, StringComparison.Ordinal))
            {
                MailienAwAuiHost.PostToUi(Root, () => host.State.SelectThread(nextId));
                return;
            }
        }

        MailienAwAuiHost.PostToUi(Root, Invalidate);
    }

    protected override Node Build()
    {
        var host = this.host ?? Use<MailienAwAuiHost>();
        int colWidth = ColumnWidth;
        string colStyle = $"flex: 1 0 {colWidth}px; min-width: {colWidth}px;";
        var cols = new List<Node>(columns.Count);
        Ref<Element>? scrollColumnRef = null;
        string? selectedId = host.State.SelectedThreadId;

        foreach (var col in columns)
        {
            if (!columnScrollRefs.TryGetValue(col.Title, out var colRef))
            {
                colRef = new Ref<Element>();
                columnScrollRefs[col.Title] = colRef;
            }

            int unreadCount = col.Threads.Sum(t => t.UnreadCount);
            var headerBadges = new List<Node>();
            if (unreadCount > 0)
                headerBadges.Add(UiHelpers.Chip($"{unreadCount} new", BadgeVariant.Default));
            headerBadges.Add(UiHelpers.Chip(col.Threads.Count.ToString(CultureInfo.InvariantCulture), BadgeVariant.Secondary));

            var cardNodes = new List<Node>();
            if (col.Threads.Count == 0)
            {
                cardNodes.Add(UiHelpers.Box("mln-aw-empty", new UIText("No matching threads.")));
            }
            else
            {
                foreach (var t in col.Threads)
                {
                    bool selected = string.Equals(t.Id, selectedId, StringComparison.Ordinal);
                    if (selected && scrollColumnRef is null)
                        scrollColumnRef = colRef;
                    bool unread = t.UnreadCount > 0;
                    var cardChildren = new List<Node>
                    {
                        UiHelpers.Box("mln-aw-thread-top",
                            UiHelpers.Label(t.SenderName, "mln-aw-thread-sender"),
                            UiHelpers.Label(UiHelpers.FormatRelativeTime(t.LastMessageAt), "mln-aw-thread-time")),
                        UiHelpers.Box("mln-aw-row",
                            t.IsStarred ? UiHelpers.Label("★", "mln-aw-star") : UiHelpers.Box(),
                            UiHelpers.Label(t.Subject, unread ? "mln-aw-thread-subject unread" : "mln-aw-thread-subject")),
                        UiHelpers.Label(t.Snippet, "mln-aw-thread-snippet")
                    };

                    if (ShowChips && (t.Chips.Count > 0 || t.LocalScamScore >= 25 || t.HasAttachments))
                    {
                        var chips = new List<Node>();
                        foreach (string chip in t.Chips)
                            chips.Add(UiHelpers.Chip(chip, BadgeVariant.Secondary));
                        if (t.LocalScamScore >= 25)
                            chips.Add(UiHelpers.Chip($"Risk {t.LocalScamScore}", BadgeVariant.Destructive));
                        if (t.HasAttachments)
                            chips.Add(UiHelpers.Chip("Attachment", BadgeVariant.Outline));
                        cardChildren.Add(UiHelpers.Box("mln-aw-tag-row", chips));
                    }

                    cardNodes.Add(new Div
                    {
                        Key = $"{col.Title}:{t.Id}",
                        Class = selected ? "mln-aw-thread-row selected" : "mln-aw-thread-row",
                        Attributes = { ["data-thread-id"] = t.Id },
                        OnClick = _ => host.State.SelectThread(t.Id),
                        Children = [.. cardChildren]
                    });
                }
            }

            var colBody = UiHelpers.ScrollBox("mln-aw-kanban-col-body", cardNodes);
            colBody.Ref = colRef;

            cols.Add(new Div
            {
                Key = $"col:{col.Title}",
                Class = "mln-aw-kanban-col",
                Style = colStyle,
                Children =
                [
                    UiHelpers.Box("mln-aw-kanban-col-head",
                        UiHelpers.Label(col.Title, "mln-aw-thread-sender"),
                        UiHelpers.Box("mln-aw-row", headerBadges)),
                    colBody
                ]
            });
        }

        if (scrollColumnRef is not null
            && !string.IsNullOrWhiteSpace(selectedId)
            && !string.Equals(lastScrolledThreadId, selectedId, StringComparison.Ordinal))
        {
            var capturedColRef = scrollColumnRef;
            string targetId = selectedId;
            Root?.RequestAfterLayout(() =>
            {
                if (!string.Equals(host.State.SelectedThreadId, targetId, StringComparison.Ordinal))
                    return;
                var listScroll = capturedColRef.Current;
                var rowEl = DesktopScrollHelper.FindDescendantByAttribute(listScroll, "data-thread-id", targetId)
                    ?? DesktopScrollHelper.FindSelectedThreadRow(listScroll);
                if (DesktopScrollHelper.ScrollChildIntoView(listScroll, rowEl))
                    lastScrolledThreadId = targetId;
            });
        }

        return UiHelpers.Box("mln-aw-pane",
            UiHelpers.Box("mln-aw-pane-header",
                UiHelpers.Label(BoardTitle),
                UiHelpers.Label($"{columns.Count} lanes", "mln-aw-muted")),
            UiHelpers.ScrollBox("mln-aw-kanban-body", cols));
    }
}

public sealed partial class AnnotationTableView : MailienWidgetBase
{
    readonly string listSourceId = $"annotations:{Guid.NewGuid():N}";
    readonly Ref<Element> listScrollRef = new();
    readonly ScrollController listScrollController = new();
    MailienAwAuiHost? host;
    IReadOnlyList<UiAnnotationRow> rows = [];
    string? lastScrolledThreadId;

    protected override void OnMount()
    {
        host = Use<MailienAwAuiHost>();
        host.State.Changed += OnStateChanged;
        host.State.DataChanged += OnDataChanged;
        _ = LoadAsync(host);
    }

    protected override void OnUnmount()
    {
        if (host is not null)
        {
            host.State.ClearVisibleThreadIds(listSourceId);
            host.State.Changed -= OnStateChanged;
            host.State.DataChanged -= OnDataChanged;
        }
    }

    protected override void OnPropsUpdated()
    {
        if (host is not null) _ = LoadAsync(host);
    }

    void OnStateChanged() => MailienAwAuiHost.PostToUi(Root, Invalidate);
    void OnDataChanged() { if (host is not null) _ = LoadAsync(host); }

    async Task LoadAsync(MailienAwAuiHost host)
    {
        string ns = WidgetHelpers.GetString(Props, "namespace", "mailien.receipt");
        rows = await host.Data.QueryAnnotationsAsync(ns, WidgetHelpers.GetString(Props, "query"), WidgetHelpers.GetString(Props, "sortBy")).ConfigureAwait(false);
        host.State.SetVisibleThreadIds(listSourceId, [.. rows.Select(static r => r.ThreadId).Where(static id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal)]);
        MailienAwAuiHost.PostToUi(Root, Invalidate);
    }

    IReadOnlyList<string> ResolveColumns()
    {
        var declared = WidgetHelpers.GetStringList(Props, "columns");
        return declared.Count > 0 ? declared : [.. rows.SelectMany(r => r.Fields.Keys).Distinct(StringComparer.Ordinal)];
    }

    protected override Node Build()
    {
        var host = this.host ?? Use<MailienAwAuiHost>();
        string ns = WidgetHelpers.GetString(Props, "namespace", "mailien.receipt");
        var body = new List<Node>();
        if (rows.Count == 0)
        {
            body.Add(UiHelpers.Box("mln-aw-empty", new UIText($"No annotations extracted for '{ns}'.")));
        }
        else
        {
            var cols = ResolveColumns();
            var headerCells = cols
                .Select(c => (Node)new Div { Class = "mln-aw-table-cell", Children = [new UIText(c)] })
                .Append(new Div { Class = "mln-aw-table-cell", Children = [new UIText("Updated")] })
                .ToList();
            body.Add(UiHelpers.Box("mln-aw-table-row head", headerCells));

            foreach (var row in rows)
            {
                bool selected = string.Equals(row.ThreadId, host.State.SelectedThreadId, StringComparison.Ordinal);
                var cells = cols
                    .Select(col =>
                    {
                        string text = row.Fields.TryGetValue(col, out string? val) ? val : "-";
                        return (Node)new Div { Class = "mln-aw-table-cell", Children = [new UIText(text)] };
                    })
                    .Append(new Div { Class = "mln-aw-table-cell mln-aw-muted", Children = [new UIText(UiHelpers.FormatRelativeTime(row.UpdatedAt))] })
                    .ToList();

                body.Add(new Div
                {
                    Class = selected ? "mln-aw-table-row selected" : "mln-aw-table-row",
                    Attributes = { ["data-thread-id"] = row.ThreadId },
                    OnClick = _ => host.State.SelectThread(row.ThreadId),
                    Children = [.. cells]
                });
            }
        }
        var paneBody = UiHelpers.ScrollBox("mln-aw-pane-body", body);
        paneBody.Ref = listScrollRef;
        paneBody.ScrollController = listScrollController;
        if (host.State.SelectedThreadId is { } selectedId
            && !string.IsNullOrWhiteSpace(selectedId)
            && !string.Equals(lastScrolledThreadId, selectedId, StringComparison.Ordinal)
            && rows.Any(r => string.Equals(r.ThreadId, selectedId, StringComparison.Ordinal)))
        {
            Root?.RequestAfterLayout(() =>
            {
                if (!string.Equals(host.State.SelectedThreadId, selectedId, StringComparison.Ordinal))
                    return;
                var listScroll = listScrollRef.Current;
                var rowEl = DesktopScrollHelper.FindDescendantByAttribute(listScroll, "data-thread-id", selectedId)
                    ?? DesktopScrollHelper.FindSelectedThreadRow(listScroll);
                if (DesktopScrollHelper.ScrollChildIntoView(listScroll, rowEl))
                    lastScrolledThreadId = selectedId;
            });
        }
        return UiHelpers.Box("mln-aw-pane",
            UiHelpers.Box("mln-aw-pane-header",
                UiHelpers.Label($"Annotations ({ns})"),
                UiHelpers.Label(rows.Count.ToString(CultureInfo.InvariantCulture), "mln-aw-muted")),
            paneBody);
    }
}

public sealed partial class DigestPanelView : MailienWidgetBase
{
    readonly string listSourceId = $"digest:{Guid.NewGuid():N}";
    readonly Ref<Element> listScrollRef = new();
    readonly ScrollController listScrollController = new();
    MailienAwAuiHost? host;
    IReadOnlyList<UiThreadSummary> threads = [];
    string? lastRenderedSelectedThreadId;
    string? lastScrolledThreadId;

    protected override void OnMount()
    {
        host = Use<MailienAwAuiHost>();
        lastRenderedSelectedThreadId = host.State.SelectedThreadId;
        host.State.Changed += OnStateChanged;
        host.State.DataChanged += OnDataChanged;
        _ = LoadAsync(host);
    }

    protected override void OnUnmount()
    {
        if (host is not null)
        {
            host.State.ClearVisibleThreadIds(listSourceId);
            host.State.Changed -= OnStateChanged;
            host.State.DataChanged -= OnDataChanged;
        }
    }

    protected override void OnPropsUpdated()
    {
        if (host is not null) _ = LoadAsync(host);
    }

    void OnStateChanged()
    {
        if (host is null || string.Equals(lastRenderedSelectedThreadId, host.State.SelectedThreadId, StringComparison.Ordinal))
            return;
        MailienAwAuiHost.PostToUi(Root, Invalidate);
    }

    void OnDataChanged() { if (host is not null) _ = LoadAsync(host); }

    async Task LoadAsync(MailienAwAuiHost host)
    {
        threads = await host.Data.QueryThreadsAsync(WidgetHelpers.GetString(Props, "query", "in:inbox")).ConfigureAwait(false);
        host.State.SetVisibleThreadIds(listSourceId, [.. threads.Select(static t => t.Id)]);
        MailienAwAuiHost.PostToUi(Root, Invalidate);
    }

    protected override Node Build()
    {
        var host = this.host ?? Use<MailienAwAuiHost>();
        lastRenderedSelectedThreadId = host.State.SelectedThreadId;
        string title = WidgetHelpers.GetString(Props, "title", "Digest");
        var body = threads.Count == 0
            ? new List<Node> { UiHelpers.Box("mln-aw-empty", new UIText($"No items match '{WidgetHelpers.GetString(Props, "query", "in:inbox")}'.")) }
            : [.. threads.Select(t =>
            {
                bool selected = string.Equals(t.Id, host.State.SelectedThreadId, StringComparison.Ordinal);
                return (Node)new Div
                {
                    Class = selected ? "mln-aw-thread-row selected" : "mln-aw-thread-row",
                    Attributes = { ["data-thread-id"] = t.Id },
                    OnClick = _ => host.State.SelectThread(t.Id),
                    Children = [UiHelpers.Label(t.Subject, "mln-aw-thread-subject"), UiHelpers.Label(t.Snippet, "mln-aw-thread-snippet")]
                };
            })];
        var paneBody = UiHelpers.ScrollBox("mln-aw-pane-body", body);
        paneBody.Ref = listScrollRef;
        paneBody.ScrollController = listScrollController;
        if (host.State.SelectedThreadId is { } selectedId
            && !string.IsNullOrWhiteSpace(selectedId)
            && !string.Equals(lastScrolledThreadId, selectedId, StringComparison.Ordinal)
            && threads.Any(t => string.Equals(t.Id, selectedId, StringComparison.Ordinal)))
        {
            Root?.RequestAfterLayout(() =>
            {
                if (!string.Equals(host.State.SelectedThreadId, selectedId, StringComparison.Ordinal))
                    return;
                var listScroll = listScrollRef.Current;
                var rowEl = DesktopScrollHelper.FindDescendantByAttribute(listScroll, "data-thread-id", selectedId)
                    ?? DesktopScrollHelper.FindSelectedThreadRow(listScroll);
                if (DesktopScrollHelper.ScrollChildIntoView(listScroll, rowEl))
                    lastScrolledThreadId = selectedId;
            });
        }
        return UiHelpers.Box("mln-aw-pane",
            UiHelpers.Box("mln-aw-pane-header",
                UiHelpers.Label(title),
                UiHelpers.Label(threads.Count.ToString(CultureInfo.InvariantCulture), "mln-aw-muted")),
            paneBody);
    }
}

public sealed partial class CardRailView : MailienWidgetBase
{
    MailienAwAuiHost? host;
    IReadOnlyList<UiLensCardView> cards = [];

    protected override void OnMount()
    {
        host = Use<MailienAwAuiHost>();
        _ = LoadAsync(host);
    }

    protected override void OnPropsUpdated()
    {
        if (host is not null) _ = LoadAsync(host);
    }

    async Task LoadAsync(MailienAwAuiHost host)
    {
        cards = await host.Data.GetLensCardsAsync(limit: WidgetHelpers.GetInt(Props, "limit", 20)).ConfigureAwait(false);
        MailienAwAuiHost.PostToUi(Root, Invalidate);
    }

    protected override Node Build()
    {
        var body = cards.Count == 0
            ? new List<Node> { UiHelpers.Box("mln-aw-empty", new UIText("No active lens cards.")) }
            : [.. cards.Select(c => (Node)UiHelpers.Box("mln-aw-lens-card",
                UiHelpers.Label(c.Title, "mln-aw-thread-sender"),
                UiHelpers.Label(c.Subtitle ?? string.Empty, "mln-aw-muted")))];
        return UiHelpers.Box("mln-aw-pane",
            UiHelpers.Box("mln-aw-pane-header", UiHelpers.Label("Active Cards")),
            UiHelpers.ScrollBox("mln-aw-pane-body", body));
    }
}

public sealed partial class ScamFeedView : MailienWidgetBase
{
    readonly string listSourceId = $"scam:{Guid.NewGuid():N}";
    readonly Ref<Element> listScrollRef = new();
    readonly ScrollController listScrollController = new();
    MailienAwAuiHost? host;
    IReadOnlyList<UiScamAlertView> alerts = [];
    string? lastRenderedSelectedThreadId;
    string? lastScrolledThreadId;

    protected override void OnMount()
    {
        host = Use<MailienAwAuiHost>();
        lastRenderedSelectedThreadId = host.State.SelectedThreadId;
        host.State.Changed += OnStateChanged;
        host.State.DataChanged += OnDataChanged;
        _ = LoadAsync(host);
    }

    protected override void OnUnmount()
    {
        if (host is not null)
        {
            host.State.ClearVisibleThreadIds(listSourceId);
            host.State.Changed -= OnStateChanged;
            host.State.DataChanged -= OnDataChanged;
        }
    }

    protected override void OnPropsUpdated()
    {
        if (host is not null) _ = LoadAsync(host);
    }

    void OnStateChanged()
    {
        if (host is null || string.Equals(lastRenderedSelectedThreadId, host.State.SelectedThreadId, StringComparison.Ordinal))
            return;
        MailienAwAuiHost.PostToUi(Root, Invalidate);
    }

    void OnDataChanged() { if (host is not null) _ = LoadAsync(host); }

    async Task LoadAsync(MailienAwAuiHost host)
    {
        alerts = await host.Data.GetScamAlertsAsync(WidgetHelpers.GetInt(Props, "minScore", 25), WidgetHelpers.GetBool(Props, "includeTrusted", false)).ConfigureAwait(false);
        host.State.SetVisibleThreadIds(listSourceId, [.. alerts.Select(static a => a.ThreadId).Where(static id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal)]);
        MailienAwAuiHost.PostToUi(Root, Invalidate);
    }

    protected override Node Build()
    {
        var host = this.host ?? Use<MailienAwAuiHost>();
        lastRenderedSelectedThreadId = host.State.SelectedThreadId;
        var body = alerts.Count == 0
            ? new List<Node> { UiHelpers.Box("mln-aw-empty", new UIText("No flagged scam alerts.")) }
            : [.. alerts.Select(a =>
            {
                bool selected = string.Equals(a.ThreadId, host.State.SelectedThreadId, StringComparison.Ordinal);
                var card = UiHelpers.Box(
                    selected ? "mln-aw-lens-card danger selected" : "mln-aw-lens-card danger",
                    UiHelpers.Box("mln-aw-thread-top",
                        UiHelpers.Label(a.Subject, "mln-aw-thread-sender"),
                        UiHelpers.Chip($"Score {a.LocalScore}", BadgeVariant.Destructive)),
                    UiHelpers.Label($"{a.SenderName} <{a.SenderEmail}> · Domain age: {a.DomainAgeDays}d", "mln-aw-muted"),
                    UiHelpers.Box("mln-aw-row",
                        UiHelpers.Btn("Inspect", () => host.State.SelectThread(a.ThreadId), ButtonVariant.Outline, ButtonSize.Xs),
                        UiHelpers.Btn("Mark Safe", () => _ = host.RunUiAsync(Root, async () =>
                        {
                            await host.Data.SetScamVerdictAsync(a.MessageId, "safe").ConfigureAwait(false);
                            await LoadAsync(host).ConfigureAwait(false);
                        }, Invalidate), ButtonVariant.Outline, ButtonSize.Xs)));
                card.Attributes["data-thread-id"] = a.ThreadId;
                return (Node)card;
            })];
        var paneBody = UiHelpers.ScrollBox("mln-aw-pane-body", body);
        paneBody.Ref = listScrollRef;
        paneBody.ScrollController = listScrollController;
        if (host.State.SelectedThreadId is { } selectedId
            && !string.IsNullOrWhiteSpace(selectedId)
            && !string.Equals(lastScrolledThreadId, selectedId, StringComparison.Ordinal)
            && alerts.Any(a => string.Equals(a.ThreadId, selectedId, StringComparison.Ordinal)))
        {
            Root?.RequestAfterLayout(() =>
            {
                if (!string.Equals(host.State.SelectedThreadId, selectedId, StringComparison.Ordinal))
                    return;
                var listScroll = listScrollRef.Current;
                var rowEl = DesktopScrollHelper.FindDescendantByAttribute(listScroll, "data-thread-id", selectedId)
                    ?? DesktopScrollHelper.FindSelectedThreadRow(listScroll);
                if (DesktopScrollHelper.ScrollChildIntoView(listScroll, rowEl))
                    lastScrolledThreadId = selectedId;
            });
        }
        return UiHelpers.Box("mln-aw-pane",
            UiHelpers.Box("mln-aw-pane-header", UiHelpers.Label("Scam Shield Feed")),
            paneBody);
    }
}

public sealed partial class ComposePaneView : MailienWidgetBase
{
    protected override Node Build() => UiHelpers.Box("mln-aw-pane",
            UiHelpers.Box("mln-aw-pane-header", UiHelpers.Label("Compose")),
            UiHelpers.ScrollBox("mln-aw-pane-body",
                new EmailComposerView
                {
                    Key = "pane-email-composer",
                    CompactMode = true,
                    InitialTemplate = WidgetHelpers.GetString(Props, "template")
                }));
}
