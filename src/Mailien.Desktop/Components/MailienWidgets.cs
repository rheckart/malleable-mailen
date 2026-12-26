using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using AwAUI.Shadcn;
using AwAUI.UI;
using Mailien.Domain;
using Mailien.Intelligence;
using Mailien.Specs;
using Mailien.UI.Services;
using Input = AwAUI.Shadcn.Input;
using Label = AwAUI.Shadcn.Label;
using UIButton = AwAUI.UI.Button;
using UIText = AwAUI.UI.Text;

namespace Mailien.Desktop.Components;

public abstract class MailienWidgetBase : Component
{
    public IReadOnlyDictionary<string, object?> Props { get; set; } = new Dictionary<string, object?>(StringComparer.Ordinal);

    protected override bool PropsEqual(Component other)
    {
        if (other is not MailienWidgetBase o)
            return false;
        return DictionariesEqual(Props, o.Props);
    }

    protected override void AdoptProps(Component other)
    {
        if (other is not MailienWidgetBase o)
            return;
        var changed = !DictionariesEqual(Props, o.Props);
        Props = o.Props;
        if (changed)
            OnPropsUpdated();
    }

    protected virtual void OnPropsUpdated() { }

    private static bool DictionariesEqual(IReadOnlyDictionary<string, object?> a, IReadOnlyDictionary<string, object?> b)
    {
        if (ReferenceEquals(a, b))
            return true;
        if (a.Count != b.Count)
            return false;
        foreach (var (k, v) in a)
        {
            if (!b.TryGetValue(k, out var bv) || !Equals(v, bv))
                return false;
        }
        return true;
    }
}

public sealed class ScopeTreeView : MailienWidgetBase
{
    private MailienAwAuiHost? _host;
    private IReadOnlyList<UiScopeItem> _scopes = [];

    protected override void OnMount()
    {
        _host = Use<MailienAwAuiHost>();
        _host.State.Changed += OnChanged;
        _host.State.DataChanged += OnDataChanged;
        _ = LoadAsync(_host);
    }

    protected override void OnUnmount()
    {
        if (_host is not null)
        {
            _host.State.Changed -= OnChanged;
            _host.State.DataChanged -= OnDataChanged;
        }
    }

    protected override void OnPropsUpdated()
    {
        if (_host is not null) _ = LoadAsync(_host);
    }

    private void OnChanged() => MailienAwAuiHost.PostToUi(Root, Invalidate);
    private void OnDataChanged() { if (_host is not null) _ = LoadAsync(_host); }

    private async Task LoadAsync(MailienAwAuiHost host)
    {
        _scopes = await host.Data.GetScopesAsync().ConfigureAwait(false);
        MailienAwAuiHost.PostToUi(Root, Invalidate);
    }

    protected override Node Build()
    {
        var host = _host ?? Use<MailienAwAuiHost>();
        var showCounts = WidgetHelpers.GetBool(Props, "showUnreadCounts", true);
        var body = new List<Node>();

        foreach (var group in _scopes.GroupBy(s => s.Group, StringComparer.Ordinal))
        {
            var groupNodes = new List<Node> { UiHelpers.Label(group.Key, "mln-aw-group-title") };
            foreach (var scope in group)
            {
                var active = string.Equals(host.State.SearchQuery, scope.Query, StringComparison.OrdinalIgnoreCase)
                             || (string.IsNullOrWhiteSpace(host.State.SearchQuery) && string.Equals(scope.Query, "in:inbox", StringComparison.OrdinalIgnoreCase));
                var rowChildren = new List<Node> { UiHelpers.Label(scope.Label, "mln-aw-scope-label") };
                if (showCounts && scope.UnreadCount > 0)
                    rowChildren.Add(UiHelpers.Chip(scope.UnreadCount.ToString(CultureInfo.InvariantCulture), BadgeVariant.Secondary));

                var btn = new UIButton
                {
                    Class = active ? "mln-aw-scope-item active" : "mln-aw-scope-item",
                    OnClick = _ => host.State.SetSearchQuery(scope.Query),
                    Children = new NodeList(rowChildren)
                };
                groupNodes.Add(btn);
            }
            body.Add(UiHelpers.Box("mln-aw-scope-group", groupNodes));
        }

        return UiHelpers.Box("mln-aw-pane",
            UiHelpers.Box("mln-aw-pane-header", UiHelpers.Label("Scopes")),
            UiHelpers.Box("mln-aw-pane-body", body));
    }
}

public sealed class QueryThreadListView : MailienWidgetBase
{
    private MailienAwAuiHost? _host;
    private IReadOnlyList<UiThreadSummary> _threads = [];
    private string? _lastQuery;

    private string BaseQuery => WidgetHelpers.GetString(Props, "query", "in:inbox");
    private string Title => WidgetHelpers.GetString(Props, "title", "Threads");
    private string Sort => WidgetHelpers.GetString(Props, "sort", "date_desc");
    private bool ShowChips => WidgetHelpers.GetBool(Props, "showChips", true);

    private string EffectiveQuery(MailienAwAuiHost host) =>
        string.IsNullOrWhiteSpace(host.State.SearchQuery) ? BaseQuery : host.State.SearchQuery;

    protected override void OnMount()
    {
        _host = Use<MailienAwAuiHost>();
        _host.State.Changed += OnStateChanged;
        _host.State.DataChanged += OnDataChanged;
        _ = LoadAsync(_host);
    }

    protected override void OnUnmount()
    {
        if (_host is not null)
        {
            _host.State.Changed -= OnStateChanged;
            _host.State.DataChanged -= OnDataChanged;
        }
    }

    protected override void OnPropsUpdated()
    {
        if (_host is not null) _ = LoadAsync(_host);
    }

    private void OnStateChanged()
    {
        if (_host is null)
            return;
        if (!string.Equals(_lastQuery, EffectiveQuery(_host), StringComparison.Ordinal))
            _ = LoadAsync(_host);
        else
            MailienAwAuiHost.PostToUi(Root, Invalidate);
    }

    private void OnDataChanged()
    {
        if (_host is not null)
            _ = LoadAsync(_host);
    }

    private async Task LoadAsync(MailienAwAuiHost host)
    {
        var query = EffectiveQuery(host);
        _lastQuery = query;
        _threads = await host.Data.QueryThreadsAsync(query, Sort).ConfigureAwait(false);
        if (host.State.SelectedThreadId is null && _threads.Count > 0)
            MailienAwAuiHost.PostToUi(Root, () => host.State.SelectThread(_threads[0].Id));
        else
            MailienAwAuiHost.PostToUi(Root, Invalidate);
    }

    protected override Node Build()
    {
        var host = _host ?? Use<MailienAwAuiHost>();
        var query = EffectiveQuery(host);
        var menuItems = host.State.ActiveSpec.ContextMenus.TryGetValue(ContextMenuDefaults.ThreadRowMenuKey, out var custom) && custom.Count > 0
            ? custom
            : ContextMenuDefaults.ThreadRow();

        var body = new List<Node>();
        if (_threads.Count == 0)
        {
            body.Add(UiHelpers.Box("mln-aw-empty", new UIText($"No threads match '{query}'.")));
        }
        else
        {
            foreach (var thread in _threads)
            {
                var selected = string.Equals(thread.Id, host.State.SelectedThreadId, StringComparison.Ordinal);
                var unread = thread.UnreadCount > 0;
                var rowClass = $"mln-aw-thread-row{(selected ? " selected" : "")}";

                var rowChildren = new List<Node>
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
                    foreach (var lbl in userLabels)
                        chips.Add(UiHelpers.Chip(lbl, BadgeVariant.Outline, "mln-aw-label-chip"));
                    if (ShowChips)
                    {
                        foreach (var chip in thread.Chips)
                            chips.Add(UiHelpers.Chip(chip, BadgeVariant.Secondary));
                        if (thread.LocalScamScore >= 25)
                            chips.Add(UiHelpers.Chip($"Risk {thread.LocalScamScore}", BadgeVariant.Destructive));
                        if (thread.HasAttachments)
                            chips.Add(UiHelpers.Chip("Attachment", BadgeVariant.Outline));
                    }
                    rowChildren.Add(UiHelpers.Box("mln-aw-tag-row", chips));
                }

                var rowDiv = new Div
                {
                    Class = rowClass,
                    OnClick = _ => host.State.SelectThread(thread.Id),
                    Children = new NodeList(rowChildren)
                };

                var contextChildren = new List<Node>();
                foreach (var item in menuItems)
                {
                    if (item.SeparatorBefore)
                        contextChildren.Add(new ContextMenuSeparator());

                    var label = ResolveMenuLabel(item, thread);
                    var itemNodes = new List<Node> { new UIText(label) };
                    if (!string.IsNullOrWhiteSpace(item.Shortcut))
                        itemNodes.Add(new ContextMenuShortcut { Children = [new UIText(item.Shortcut)] });

                    contextChildren.Add(new ContextMenuItem
                    {
                        Destructive = item.Danger,
                        OnSelect = ev => { _ = ExecuteContextItemAsync(host, thread, item); },
                        Children = new NodeList(itemNodes)
                    });
                }

                contextChildren.Add(new ContextMenuSeparator());
                contextChildren.Add(new ContextMenuItem
                {
                    OnSelect = _ => host.State.OpenSculptorWithPrompt("Customize the thread row right-click context menu (contextMenus.threadRow): "),
                    Children = [new UIText("Customize context menu with AI…")]
                });

                body.Add(new ContextMenu
                {
                    Key = thread.Id,
                    Children =
                    [
                        new ContextMenuTrigger { AsChild = true, Children = [rowDiv] },
                        new ContextMenuContent { Children = new NodeList(contextChildren) }
                    ]
                });
            }
        }

        return UiHelpers.Box("mln-aw-pane",
            UiHelpers.Box("mln-aw-pane-header",
                UiHelpers.Label(Title),
                UiHelpers.Label(_threads.Count.ToString(CultureInfo.InvariantCulture), "mln-aw-muted")),
            UiHelpers.Box("mln-aw-pane-body", body));
    }

    private static string ResolveMenuLabel(ContextMenuItemSpec item, UiThreadSummary thread)
    {
        if (string.IsNullOrWhiteSpace(item.AltLabel))
            return item.Label;
        return item.Action.ToLowerInvariant() switch
        {
            "toggle_star" => thread.IsStarred ? item.AltLabel! : item.Label,
            "toggle_read" => thread.UnreadCount > 0 ? item.Label : item.AltLabel!,
            _ => item.Label
        };
    }

    private async Task ExecuteContextItemAsync(MailienAwAuiHost host, UiThreadSummary thread, ContextMenuItemSpec item)
    {
        host.State.SelectThread(thread.Id);

        if (item.MacroSteps.Count > 0)
        {
            await host.Keymaps.ExecuteActionsAsync(item.MacroSteps).ConfigureAwait(false);
            MailienAwAuiHost.PostToUi(Root, () =>
            {
                host.State.RaiseDataChanged();
                host.ShowToast($"Ran '{item.Label}'", thread.Subject, ToastVariant.Info);
            });
            return;
        }

        var action = item.Action.Trim().ToLowerInvariant();
        if (action == "prompt_label")
        {
            MailienAwAuiHost.PostToUi(Root, () => host.RequestLabelPrompt(thread));
            return;
        }

        var effectiveAction = item.Action.Trim();
        if (action == "snooze" && item.Params.TryGetValue("hours", out var rawHours) && rawHours is not null)
            effectiveAction = $"snooze:{Convert.ToString(rawHours, CultureInfo.InvariantCulture)}";

        await host.Keymaps.ExecuteActionsAsync([effectiveAction]).ConfigureAwait(false);
        MailienAwAuiHost.PostToUi(Root, () =>
        {
            host.State.RaiseDataChanged();
            host.ShowToast(ResolveMenuLabel(item, thread), thread.Subject, ToastVariant.Info);
        });
    }
}

public sealed class ThreadReaderView : MailienWidgetBase
{
    private enum EmailViewMode
    {
        Starling,
        Native,
        PlainText
    }

    private MailienAwAuiHost? _host;
    private string? _loadedThreadId;
    private bool _allowRemoteImagesOnce;
    private bool _darkCanvasMode;
    private readonly Dictionary<string, EmailViewMode> _viewModeByMessageId = new(StringComparer.Ordinal);
    private IReadOnlyList<UiMessageView> _messages = [];
    private IReadOnlyList<UiLensCardView> _lensCards = [];

    protected override void OnMount()
    {
        _host = Use<MailienAwAuiHost>();
        _host.State.Changed += OnStateChanged;
        _host.State.DataChanged += OnDataChanged;
        _ = LoadAsync(_host);
    }

    protected override void OnUnmount()
    {
        if (_host is not null)
        {
            _host.State.Changed -= OnStateChanged;
            _host.State.DataChanged -= OnDataChanged;
        }
    }

    protected override void OnPropsUpdated()
    {
        if (_host is not null) _ = LoadAsync(_host);
    }

    private void OnStateChanged()
    {
        if (_host is null)
            return;
        if (!string.Equals(_loadedThreadId, _host.State.SelectedThreadId, StringComparison.Ordinal))
            _ = LoadAsync(_host);
        else
            MailienAwAuiHost.PostToUi(Root, Invalidate);
    }

    private void OnDataChanged() { if (_host is not null) _ = LoadAsync(_host); }

    private async Task LoadAsync(MailienAwAuiHost host)
    {
        var nextThreadId = host.State.SelectedThreadId;
        if (!string.Equals(_loadedThreadId, nextThreadId, StringComparison.Ordinal))
        {
            _allowRemoteImagesOnce = false;
            _loadedThreadId = nextThreadId;
        }

        if (string.IsNullOrWhiteSpace(_loadedThreadId))
        {
            _messages = [];
            _lensCards = [];
            MailienAwAuiHost.PostToUi(Root, Invalidate);
            return;
        }

        _messages = await host.Data.GetThreadMessagesAsync(_loadedThreadId, _allowRemoteImagesOnce).ConfigureAwait(false);
        _lensCards = WidgetHelpers.GetBool(Props, "showLenses", true)
            ? await host.Data.GetLensCardsAsync(_loadedThreadId).ConfigureAwait(false)
            : [];
        MailienAwAuiHost.PostToUi(Root, Invalidate);
    }

    protected override Node Build()
    {
        var host = _host ?? Use<MailienAwAuiHost>();
        var threadId = host.State.SelectedThreadId;
        if (string.IsNullOrWhiteSpace(threadId) || _messages.Count == 0)
        {
            return UiHelpers.Box("mln-aw-pane",
                UiHelpers.Box("mln-aw-pane-header", UiHelpers.Label("Reader")),
                UiHelpers.Box("mln-aw-pane-body", UiHelpers.Box("mln-aw-empty", new UIText("Select a conversation to read."))));
        }

        var latest = _messages[^1];
        var anyStarred = _messages.Any(m => m.IsStarred);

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

        var threadUserLabels = _messages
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

        foreach (var card in _lensCards)
        {
            var cls = card.Severity switch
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

        foreach (var msg in _messages)
        {
            var mode = _viewModeByMessageId.TryGetValue(msg.Id, out var savedMode)
                ? savedMode
                : EmailViewMode.Native;
            var headActions = new List<Node>();
            if (msg.HasHtmlBody)
            {
                headActions.Add(UiHelpers.Btn(
                    "Starling",
                    () =>
                    {
                        _viewModeByMessageId[msg.Id] = EmailViewMode.Starling;
                        Invalidate();
                    },
                    mode == EmailViewMode.Starling ? ButtonVariant.Secondary : ButtonVariant.Ghost,
                    ButtonSize.Xs));

                headActions.Add(UiHelpers.Btn(
                    "Native",
                    () =>
                    {
                        _viewModeByMessageId[msg.Id] = EmailViewMode.Native;
                        Invalidate();
                    },
                    mode == EmailViewMode.Native ? ButtonVariant.Secondary : ButtonVariant.Ghost,
                    ButtonSize.Xs));

                headActions.Add(UiHelpers.Btn(
                    "Plain Text",
                    () =>
                    {
                        _viewModeByMessageId[msg.Id] = EmailViewMode.PlainText;
                        Invalidate();
                    },
                    mode == EmailViewMode.PlainText ? ButtonVariant.Secondary : ButtonVariant.Ghost,
                    ButtonSize.Xs));

                if (mode != EmailViewMode.PlainText)
                {
                    headActions.Add(UiHelpers.Btn(
                        _darkCanvasMode ? "Paper" : "Dark",
                        () =>
                        {
                            _darkCanvasMode = !_darkCanvasMode;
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
                            _allowRemoteImagesOnce = true;
                            await LoadAsync(host).ConfigureAwait(false);
                        }, Invalidate), ButtonVariant.Outline, ButtonSize.Xs),
                        UiHelpers.Btn("Trust Sender Images", () => _ = host.RunUiAsync(Root, async () =>
                        {
                            await host.Data.AllowRemoteImagesForSenderAsync(msg.From.Email).ConfigureAwait(false);
                            await LoadAsync(host).ConfigureAwait(false);
                        }, Invalidate), ButtonVariant.Outline, ButtonSize.Xs))));
            }

            if (msg.HasHtmlBody && mode == EmailViewMode.Starling)
            {
                msgNodes.Add(new StarlingEmailView
                {
                    Key = $"starling-{msg.Id}",
                    Html = !string.IsNullOrWhiteSpace(msg.RichHtmlDocument) ? msg.RichHtmlDocument! : msg.SanitizedHtml,
                    FallbackNativeHtml = msg.SanitizedHtml,
                    AllowRemoteImages = !msg.HasBlockedRemoteImages,
                    PaperSurface = !_darkCanvasMode,
                    Renderer = host.StarlingRenderer,
                    FallbackImageLoader = host.ImageLoader,
                    OnOpenLink = url =>
                    {
                        if (!HtmlEmailView.TryOpenExternalUrl(url, out var err))
                            host.ShowToast("Could not open link", err ?? "Blocked URL scheme.", ToastVariant.Error);
                    }
                });
            }
            else if (msg.HasHtmlBody && mode == EmailViewMode.Native && !string.IsNullOrWhiteSpace(msg.SanitizedHtml))
            {
                msgNodes.Add(new HtmlEmailView
                {
                    Key = $"html-{msg.Id}",
                    Html = msg.SanitizedHtml,
                    PaperSurface = !_darkCanvasMode,
                    ImageLoader = host.ImageLoader,
                    OnOpenLink = url =>
                    {
                        if (!HtmlEmailView.TryOpenExternalUrl(url, out var err))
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

        var paneBody = UiHelpers.Box("mln-aw-pane-body", body);
        paneBody.Key = $"reader-body-{threadId}";

        return UiHelpers.Box("mln-aw-pane",
            UiHelpers.Box("mln-aw-pane-header",
                UiHelpers.Label(latest.Subject, "mln-aw-reader-subject"),
                UiHelpers.Label($"{_messages.Count} msg", "mln-aw-muted")),
            paneBody);
    }

    private async Task OpenReplyAsync(MailienAwAuiHost host, UiMessageView target, bool replyAll)
    {
        string? selfEmail = null;
        try
        {
            var identities = await host.Data.GetSendIdentitiesAsync().ConfigureAwait(false);
            selfEmail = identities.FirstOrDefault(i => i.IsDefault && string.Equals(i.AccountId, target.AccountId, StringComparison.Ordinal))?.Email
                        ?? identities.FirstOrDefault(i => i.IsDefault)?.Email
                        ?? identities.FirstOrDefault()?.Email;
        }
        catch
        {
            // Fall back to replying without self-deduplication.
        }

        var req = ComposeHtmlHelper.BuildReplyRequest(target, replyAll, selfEmail);
        MailienAwAuiHost.PostToUi(Root, () => host.State.OpenCompose(req));
    }

    private async Task ThreadActionAsync(MailienAwAuiHost host, string threadId, string action)
    {
        await host.Data.ApplyThreadActionAsync(threadId, action).ConfigureAwait(false);
        MailienAwAuiHost.PostToUi(Root, () =>
        {
            host.State.RaiseDataChanged();
            host.ShowToast($"Applied '{action}'", null, ToastVariant.Info);
        });
    }

    private async Task RunLensActionAsync(MailienAwAuiHost host, UiLensCardView card, CardActionSpec action)
    {
        var res = await host.Data.ExecuteLensCardActionAsync(card, action.Action, action.Params).ConfigureAwait(false);
        var ok = res.Ok;
        var message = res.Message;

        if (!string.IsNullOrEmpty(res.ClipboardText))
        {
            if (!DesktopClipboard.TryCopyText(res.ClipboardText, out var clipErr))
            {
                ok = false;
                message = string.IsNullOrWhiteSpace(clipErr)
                    ? "Could not write to system clipboard."
                    : $"Clipboard copy failed: {clipErr}";
            }
        }

        MailienAwAuiHost.PostToUi(Root, () =>
        {
            host.State.RaiseDataChanged();
            host.ShowToast(action.Label, message, ok ? ToastVariant.Success : ToastVariant.Error);
        });
    }
}

public sealed class ContactsPaneView : MailienWidgetBase
{
    private IReadOnlyList<UiContactView> _contacts = [];
    private MailienAwAuiHost? _host;

    protected override void OnMount()
    {
        _host = Use<MailienAwAuiHost>();
        _ = LoadAsync(_host);
    }

    protected override void OnPropsUpdated()
    {
        if (_host is not null) _ = LoadAsync(_host);
    }

    private async Task LoadAsync(MailienAwAuiHost host)
    {
        _contacts = await host.Data.GetContactsAsync(WidgetHelpers.GetString(Props, "query"), WidgetHelpers.GetString(Props, "group")).ConfigureAwait(false);
        MailienAwAuiHost.PostToUi(Root, Invalidate);
    }

    protected override Node Build()
    {
        var host = _host ?? Use<MailienAwAuiHost>();
        var body = _contacts.Count == 0
            ? new List<Node> { UiHelpers.Box("mln-aw-empty", new UIText("No contacts found.")) }
            : _contacts.Select(c =>
            {
                var firstEmail = c.Emails.FirstOrDefault();
                var addr = string.IsNullOrWhiteSpace(firstEmail)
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
            }).ToList();

        return UiHelpers.Box("mln-aw-pane",
            UiHelpers.Box("mln-aw-pane-header", UiHelpers.Label("Contacts")),
            UiHelpers.Box("mln-aw-pane-body", body));
    }
}

public sealed class CorrespondentDossierView : MailienWidgetBase
{
    private MailienAwAuiHost? _host;
    private UiDossierView? _dossier;

    protected override void OnMount()
    {
        _host = Use<MailienAwAuiHost>();
        _host.State.Changed += OnChanged;
        _ = LoadAsync(_host);
    }

    protected override void OnUnmount()
    {
        if (_host is not null) _host.State.Changed -= OnChanged;
    }

    protected override void OnPropsUpdated()
    {
        if (_host is not null) _ = LoadAsync(_host);
    }

    private void OnChanged() { if (_host is not null) _ = LoadAsync(_host); }

    private async Task LoadAsync(MailienAwAuiHost host)
    {
        if (string.IsNullOrWhiteSpace(host.State.SelectedThreadId))
        {
            _dossier = null;
            MailienAwAuiHost.PostToUi(Root, Invalidate);
            return;
        }
        var msgs = await host.Data.GetThreadMessagesAsync(host.State.SelectedThreadId).ConfigureAwait(false);
        var sender = msgs.LastOrDefault()?.From.Email;
        _dossier = await host.Data.GetDossierAsync(sender).ConfigureAwait(false);
        MailienAwAuiHost.PostToUi(Root, Invalidate);
    }

    protected override Node Build()
    {
        var body = new List<Node>();
        if (_dossier is null)
        {
            body.Add(UiHelpers.Box("mln-aw-empty", new UIText("Select a thread to inspect the sender.")));
        }
        else
        {
            body.Add(UiHelpers.Label(_dossier.DisplayName, "mln-aw-thread-sender"));
            body.Add(UiHelpers.Label(_dossier.Email, "mln-aw-muted"));
            if (_dossier.DomainIntel is { } intel)
                body.Add(UiHelpers.Chip($"Domain age: {intel.AgeDays}d · {intel.Registrar}", BadgeVariant.Outline));
            if (_dossier.RecentThreads.Count > 0)
            {
                body.Add(UiHelpers.Label("Recent Threads", "mln-aw-section-label"));
                foreach (var t in _dossier.RecentThreads)
                    body.Add(UiHelpers.Label($"• {t.Subject}", "mln-aw-thread-snippet"));
            }
        }
        return UiHelpers.Box("mln-aw-pane",
            UiHelpers.Box("mln-aw-pane-header", UiHelpers.Label("Correspondent Dossier")),
            UiHelpers.Box("mln-aw-pane-body", body));
    }
}

public sealed class KanbanBoardView : MailienWidgetBase
{
    private MailienAwAuiHost? _host;
    private List<(string Title, string Query, IReadOnlyList<UiThreadSummary> Threads)> _columns = [];
    private string? _lastSearchQuery;

    private string BoardTitle => WidgetHelpers.GetString(Props, "title",
        WidgetHelpers.IsLabelSourceKanban(Props) ? "Label Swimlanes" : "Kanban Board");
    private string Sort => WidgetHelpers.GetString(Props, "sort", "date_desc");
    private bool ShowChips => WidgetHelpers.GetBool(Props, "showChips", true);
    private int ColumnWidth => Math.Clamp(WidgetHelpers.GetInt(Props, "columnWidth", 290), 220, 560);

    protected override void OnMount()
    {
        _host = Use<MailienAwAuiHost>();
        _host.State.Changed += OnStateChanged;
        _host.State.DataChanged += OnDataChanged;
        _ = LoadAsync(_host);
    }

    protected override void OnUnmount()
    {
        if (_host is not null)
        {
            _host.State.Changed -= OnStateChanged;
            _host.State.DataChanged -= OnDataChanged;
        }
    }

    protected override void OnPropsUpdated()
    {
        if (_host is not null) _ = LoadAsync(_host);
    }

    private void OnStateChanged()
    {
        if (_host is null)
            return;
        var currentSearch = _host.State.SearchQuery ?? string.Empty;
        if (!string.Equals(_lastSearchQuery, currentSearch, StringComparison.Ordinal))
            _ = LoadAsync(_host);
        else
            MailienAwAuiHost.PostToUi(Root, Invalidate);
    }

    private void OnDataChanged() { if (_host is not null) _ = LoadAsync(_host); }

    private async Task LoadAsync(MailienAwAuiHost host)
    {
        IReadOnlyList<string>? availableLabels = null;
        if (WidgetHelpers.IsLabelSourceKanban(Props))
        {
            var scopes = await host.Data.GetScopesAsync().ConfigureAwait(false);
            availableLabels = scopes
                .Where(s => string.Equals(s.Group, "Labels", StringComparison.OrdinalIgnoreCase))
                .Select(s => s.Label)
                .ToList();
        }

        var search = (host.State.SearchQuery ?? string.Empty).Trim();
        _lastSearchQuery = search;

        var configs = WidgetHelpers.ResolveKanbanColumns(Props, availableLabels);
        var cols = new List<(string Title, string Query, IReadOnlyList<UiThreadSummary> Threads)>(configs.Count);
        foreach (var cfg in configs)
        {
            var effectiveQuery = string.IsNullOrEmpty(search)
                ? cfg.Query
                : $"{cfg.Query} {search}";
            var threads = await host.Data.QueryThreadsAsync(effectiveQuery, Sort).ConfigureAwait(false);
            cols.Add((cfg.Title, cfg.Query, threads));
        }

        _columns = cols;
        if (host.State.SelectedThreadId is null)
        {
            var firstThread = cols.SelectMany(c => c.Threads).FirstOrDefault();
            if (firstThread is not null)
            {
                MailienAwAuiHost.PostToUi(Root, () => host.State.SelectThread(firstThread.Id));
                return;
            }
        }

        MailienAwAuiHost.PostToUi(Root, Invalidate);
    }

    protected override Node Build()
    {
        var host = _host ?? Use<MailienAwAuiHost>();
        var colWidth = ColumnWidth;
        var colStyle = $"flex: 1 0 {colWidth}px; min-width: {colWidth}px;";
        var cols = new List<Node>(_columns.Count);

        foreach (var col in _columns)
        {
            var unreadCount = col.Threads.Sum(t => t.UnreadCount);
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
                    var selected = string.Equals(t.Id, host.State.SelectedThreadId, StringComparison.Ordinal);
                    var unread = t.UnreadCount > 0;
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
                        foreach (var chip in t.Chips)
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
                        OnClick = _ => host.State.SelectThread(t.Id),
                        Children = new NodeList(cardChildren)
                    });
                }
            }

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
                    UiHelpers.Box("mln-aw-kanban-col-body", cardNodes)
                ]
            });
        }

        return UiHelpers.Box("mln-aw-pane",
            UiHelpers.Box("mln-aw-pane-header",
                UiHelpers.Label(BoardTitle),
                UiHelpers.Label($"{_columns.Count} lanes", "mln-aw-muted")),
            UiHelpers.Box("mln-aw-kanban-body", cols));
    }
}

public sealed class AnnotationTableView : MailienWidgetBase
{
    private MailienAwAuiHost? _host;
    private IReadOnlyList<UiAnnotationRow> _rows = [];

    protected override void OnMount()
    {
        _host = Use<MailienAwAuiHost>();
        _host.State.Changed += OnStateChanged;
        _host.State.DataChanged += OnDataChanged;
        _ = LoadAsync(_host);
    }

    protected override void OnUnmount()
    {
        if (_host is not null)
        {
            _host.State.Changed -= OnStateChanged;
            _host.State.DataChanged -= OnDataChanged;
        }
    }

    protected override void OnPropsUpdated()
    {
        if (_host is not null) _ = LoadAsync(_host);
    }

    private void OnStateChanged() => MailienAwAuiHost.PostToUi(Root, Invalidate);
    private void OnDataChanged() { if (_host is not null) _ = LoadAsync(_host); }

    private async Task LoadAsync(MailienAwAuiHost host)
    {
        var ns = WidgetHelpers.GetString(Props, "namespace", "mailien.receipt");
        _rows = await host.Data.QueryAnnotationsAsync(ns, WidgetHelpers.GetString(Props, "query"), WidgetHelpers.GetString(Props, "sortBy")).ConfigureAwait(false);
        MailienAwAuiHost.PostToUi(Root, Invalidate);
    }

    private IReadOnlyList<string> ResolveColumns()
    {
        var declared = WidgetHelpers.GetStringList(Props, "columns");
        if (declared.Count > 0)
            return declared;
        return _rows.SelectMany(r => r.Fields.Keys).Distinct(StringComparer.Ordinal).ToList();
    }

    protected override Node Build()
    {
        var host = _host ?? Use<MailienAwAuiHost>();
        var ns = WidgetHelpers.GetString(Props, "namespace", "mailien.receipt");
        var body = new List<Node>();
        if (_rows.Count == 0)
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

            foreach (var row in _rows)
            {
                var selected = string.Equals(row.ThreadId, host.State.SelectedThreadId, StringComparison.Ordinal);
                var cells = cols
                    .Select(col =>
                    {
                        var text = row.Fields.TryGetValue(col, out var val) ? val : "-";
                        return (Node)new Div { Class = "mln-aw-table-cell", Children = [new UIText(text)] };
                    })
                    .Append(new Div { Class = "mln-aw-table-cell mln-aw-muted", Children = [new UIText(UiHelpers.FormatRelativeTime(row.UpdatedAt))] })
                    .ToList();

                body.Add(new Div
                {
                    Class = selected ? "mln-aw-table-row selected" : "mln-aw-table-row",
                    OnClick = _ => host.State.SelectThread(row.ThreadId),
                    Children = new NodeList(cells)
                });
            }
        }
        return UiHelpers.Box("mln-aw-pane",
            UiHelpers.Box("mln-aw-pane-header",
                UiHelpers.Label($"Annotations ({ns})"),
                UiHelpers.Label(_rows.Count.ToString(CultureInfo.InvariantCulture), "mln-aw-muted")),
            UiHelpers.Box("mln-aw-pane-body", body));
    }
}

public sealed class DigestPanelView : MailienWidgetBase
{
    private MailienAwAuiHost? _host;
    private IReadOnlyList<UiThreadSummary> _threads = [];

    protected override void OnMount()
    {
        _host = Use<MailienAwAuiHost>();
        _host.State.DataChanged += OnDataChanged;
        _ = LoadAsync(_host);
    }

    protected override void OnUnmount()
    {
        if (_host is not null) _host.State.DataChanged -= OnDataChanged;
    }

    protected override void OnPropsUpdated()
    {
        if (_host is not null) _ = LoadAsync(_host);
    }

    private void OnDataChanged() { if (_host is not null) _ = LoadAsync(_host); }

    private async Task LoadAsync(MailienAwAuiHost host)
    {
        _threads = await host.Data.QueryThreadsAsync(WidgetHelpers.GetString(Props, "query", "in:inbox")).ConfigureAwait(false);
        MailienAwAuiHost.PostToUi(Root, Invalidate);
    }

    protected override Node Build()
    {
        var host = _host ?? Use<MailienAwAuiHost>();
        var title = WidgetHelpers.GetString(Props, "title", "Digest");
        var body = _threads.Count == 0
            ? new List<Node> { UiHelpers.Box("mln-aw-empty", new UIText($"No items match '{WidgetHelpers.GetString(Props, "query", "in:inbox")}'.")) }
            : _threads.Select(t => (Node)new Div
            {
                Class = "mln-aw-thread-row",
                OnClick = _ => host.State.SelectThread(t.Id),
                Children = [UiHelpers.Label(t.Subject, "mln-aw-thread-subject"), UiHelpers.Label(t.Snippet, "mln-aw-thread-snippet")]
            }).ToList();
        return UiHelpers.Box("mln-aw-pane",
            UiHelpers.Box("mln-aw-pane-header",
                UiHelpers.Label(title),
                UiHelpers.Label(_threads.Count.ToString(CultureInfo.InvariantCulture), "mln-aw-muted")),
            UiHelpers.Box("mln-aw-pane-body", body));
    }
}

public sealed class CardRailView : MailienWidgetBase
{
    private MailienAwAuiHost? _host;
    private IReadOnlyList<UiLensCardView> _cards = [];

    protected override void OnMount()
    {
        _host = Use<MailienAwAuiHost>();
        _ = LoadAsync(_host);
    }

    protected override void OnPropsUpdated()
    {
        if (_host is not null) _ = LoadAsync(_host);
    }

    private async Task LoadAsync(MailienAwAuiHost host)
    {
        _cards = await host.Data.GetLensCardsAsync(limit: WidgetHelpers.GetInt(Props, "limit", 20)).ConfigureAwait(false);
        MailienAwAuiHost.PostToUi(Root, Invalidate);
    }

    protected override Node Build()
    {
        var body = _cards.Count == 0
            ? new List<Node> { UiHelpers.Box("mln-aw-empty", new UIText("No active lens cards.")) }
            : _cards.Select(c => (Node)UiHelpers.Box("mln-aw-lens-card",
                UiHelpers.Label(c.Title, "mln-aw-thread-sender"),
                UiHelpers.Label(c.Subtitle ?? string.Empty, "mln-aw-muted"))).ToList();
        return UiHelpers.Box("mln-aw-pane",
            UiHelpers.Box("mln-aw-pane-header", UiHelpers.Label("Active Cards")),
            UiHelpers.Box("mln-aw-pane-body", body));
    }
}

public sealed class ScamFeedView : MailienWidgetBase
{
    private MailienAwAuiHost? _host;
    private IReadOnlyList<UiScamAlertView> _alerts = [];

    protected override void OnMount()
    {
        _host = Use<MailienAwAuiHost>();
        _host.State.DataChanged += OnDataChanged;
        _ = LoadAsync(_host);
    }

    protected override void OnUnmount()
    {
        if (_host is not null) _host.State.DataChanged -= OnDataChanged;
    }

    protected override void OnPropsUpdated()
    {
        if (_host is not null) _ = LoadAsync(_host);
    }

    private void OnDataChanged() { if (_host is not null) _ = LoadAsync(_host); }

    private async Task LoadAsync(MailienAwAuiHost host)
    {
        _alerts = await host.Data.GetScamAlertsAsync(WidgetHelpers.GetInt(Props, "minScore", 25), WidgetHelpers.GetBool(Props, "includeTrusted", false)).ConfigureAwait(false);
        MailienAwAuiHost.PostToUi(Root, Invalidate);
    }

    protected override Node Build()
    {
        var host = _host ?? Use<MailienAwAuiHost>();
        var body = _alerts.Count == 0
            ? new List<Node> { UiHelpers.Box("mln-aw-empty", new UIText("No flagged scam alerts.")) }
            : _alerts.Select(a => (Node)UiHelpers.Box("mln-aw-lens-card danger",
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
                    }, Invalidate), ButtonVariant.Outline, ButtonSize.Xs)))).ToList();
        return UiHelpers.Box("mln-aw-pane",
            UiHelpers.Box("mln-aw-pane-header", UiHelpers.Label("Scam Shield Feed")),
            UiHelpers.Box("mln-aw-pane-body", body));
    }
}

public sealed class ComposePaneView : MailienWidgetBase
{
    protected override Node Build()
    {
        return UiHelpers.Box("mln-aw-pane",
            UiHelpers.Box("mln-aw-pane-header", UiHelpers.Label("Compose")),
            UiHelpers.Box("mln-aw-pane-body",
                new EmailComposerView
                {
                    Key = "pane-email-composer",
                    CompactMode = true,
                    InitialTemplate = WidgetHelpers.GetString(Props, "template")
                }));
    }
}
