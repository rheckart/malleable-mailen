using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using AwAUI.Platform;
using AwAUI.Shadcn;
using AwAUI.UI;
using Mailien.Domain;
using Mailien.Intelligence;
using Mailien.UI.Services;
using Input = AwAUI.Shadcn.Input;
using Label = AwAUI.Shadcn.Label;
using UIText = AwAUI.UI.Text;

namespace Mailien.Desktop.Components;

public sealed class ComposeDialog : Component
{
    private bool _expanded;
    private EmailComposerView? _composer;

    protected override Node Build()
    {
        var host = Use<MailienAwAuiHost>();
        var sizeClass = _expanded ? "mln-aw-compose-dialog expanded" : "mln-aw-compose-dialog";

        var composer = new EmailComposerView
        {
            Key = "dialog-email-composer",
            ShowDialogControls = true,
            IsExpanded = _expanded,
            OnToggleExpand = () =>
            {
                _expanded = !_expanded;
                Invalidate();
            },
            OnRequestClose = () => host.State.ToggleCompose(false),
            OnInstanceReady = c => _composer = c
        };

        return new Dialog
        {
            Open = true,
            OpenChanged = open =>
            {
                if (!open)
                {
                    if (_composer is not null)
                        _composer.HandleHostCloseRequest(host);
                    else
                        host.State.ToggleCompose(false);
                }
            },
            Children =
            [
                new DialogContent
                {
                    Size = DialogSize.Xl,
                    Class = sizeClass,
                    ShowCloseButton = true,
                    CloseOnEscape = true,
                    CloseOnOutsideClick = false,
                    OnEscapeKeyDown = ev =>
                    {
                        if (_composer is not null && _composer.TryDismissTransientUi())
                        {
                            ev.PreventDefault();
                            return;
                        }
                        if (_composer is not null)
                        {
                            ev.PreventDefault();
                            _composer.HandleHostCloseRequest(host);
                        }
                    },
                    Children = [composer]
                }
            ]
        };
    }
}

public sealed class EmailComposerView : Component
{
    private enum ComposerViewMode
    {
        Split,
        Compose,
        HtmlSource,
        Preview
    }

    private enum RecipientField
    {
        None,
        To,
        Cc,
        Bcc
    }

    private enum ToolbarSubBar
    {
        None,
        Colors,
        Link,
        Image,
        Table,
        Button
    }

    private sealed record ContactSuggestion(
        string Key,
        string Label,
        string SubLabel,
        bool IsGroup,
        IReadOnlyList<EmailAddress> Addresses,
        string? OrgOrGroup);

    private const long MaxAttachmentWarningBytes = 25L * 1024 * 1024;

    private static readonly (string Label, string Css)[] FontFamilies =
    [
        ("Sans", ComposeHtmlHelper.DefaultFontFamily),
        ("Serif", "Georgia, 'Times New Roman', serif"),
        ("Arial", "Arial, Helvetica, sans-serif"),
        ("Mono", "ui-monospace, SFMono-Regular, Menlo, Monaco, Consolas, monospace")
    ];

    private static readonly string[] FontSizes = ["12px", "14px", "16px", "20px", "24px"];

    private static readonly string[] ColorSwatches =
    [
        "#111827", "#374151", "#dc2626", "#ea580c", "#ca8a04",
        "#16a34a", "#2563eb", "#7c3aed", "#db2777", "#ffffff"
    ];

    private static readonly string[] HighlightSwatches =
    [
        "#fef08a", "#bbf7d0", "#bfdbfe", "#fbcfe8", "#fed7aa", "#e5e7eb"
    ];

    private MailienAwAuiHost? _host;
    private readonly HtmlEmailSanitizer _sanitizer = new();
    private bool _loaded;
    private int _lastComposeRevision = -1;
    private bool _sending;
    private bool _savingDraft;
    private bool _dirty;
    private bool _unmounted;

    // Identities & Drafts & Contacts
    private IReadOnlyList<UiSendIdentity> _identities = [];
    private string _selectedIdentityKey = string.Empty;
    private string? _pendingAccountId;
    private string? _pendingFromEmail;
    private IReadOnlyList<UiContactView> _contacts = [];
    private IReadOnlyList<UiDraftSummary> _drafts = [];

    // Envelope fields
    private string _modeKind = "new";
    private string? _draftId;
    private string? _replyToThreadId;
    private string? _replyToMessageId;
    private string? _references;
    private readonly List<EmailAddress> _toChips = [];
    private readonly List<EmailAddress> _ccChips = [];
    private readonly List<EmailAddress> _bccChips = [];
    private string _toInput = string.Empty;
    private string _ccInput = string.Empty;
    private string _bccInput = string.Empty;
    private string _replyTo = string.Empty;
    private bool _showBcc;
    private bool _showReplyTo;
    private string _subject = string.Empty;

    // Contacts autocomplete / browser
    private RecipientField _activeRecipientField = RecipientField.None;
    private int _highlightedSuggestionIndex;
    private bool _showContactsBrowser;
    private string _contactsFilter = string.Empty;
    private bool _showDraftsPanel;

    // Body / HTML / Preview state
    private bool _htmlFormat = true;
    private ComposerViewMode _viewMode = ComposerViewMode.Split;
    private string _body = string.Empty;
    private string _rawHtml = string.Empty;
    private bool _sourceIsAuthoritative;
    private string _fontFamily = ComposeHtmlHelper.DefaultFontFamily;
    private string _fontSize = ComposeHtmlHelper.DefaultFontSize;
    private bool _useStarlingPreview;
    private bool _paperPreview = true;
    private readonly Ref<Element> _bodyRef = new();
    private int _lastSelStart;
    private int _lastSelEnd;
    private readonly Stack<string> _undoStack = new();
    private readonly Stack<string> _redoStack = new();

    // Formatting sub-bars
    private ToolbarSubBar _activeSubBar = ToolbarSubBar.None;
    private string _customHexColor = "#2563eb";
    private string _linkText = string.Empty;
    private string _linkUrl = "https://";
    private string _imageUrl = "https://";
    private string _imageAlt = string.Empty;
    private string _imageWidth = string.Empty;
    private int _tableRows = 3;
    private int _tableCols = 3;
    private bool _tableIncludeHeader = true;
    private string _ctaLabel = "View Details";
    private string _ctaUrl = "https://";
    private string _ctaColor = "#2563eb";

    // Attachments
    private readonly List<UiComposeAttachment> _attachments = [];
    private bool _showPathAttachBar;
    private string _pathAttachInput = string.Empty;

    // Feedback & Validation
    private string? _error;
    private string? _softWarning;
    private string? _statusHint;

    public bool CompactMode { get; set; }
    public bool ShowDialogControls { get; set; }
    public bool IsExpanded { get; set; }
    public string? InitialTemplate { get; set; }
    public Action? OnToggleExpand { get; set; }
    public Action? OnRequestClose { get; set; }
    public Action<EmailComposerView>? OnInstanceReady { get; set; }

    protected override bool PropsEqual(Component other) =>
        other is EmailComposerView o
        && CompactMode == o.CompactMode
        && ShowDialogControls == o.ShowDialogControls
        && IsExpanded == o.IsExpanded
        && string.Equals(InitialTemplate, o.InitialTemplate, StringComparison.Ordinal);

    protected override void AdoptProps(Component other)
    {
        if (other is not EmailComposerView o)
            return;

        CompactMode = o.CompactMode;
        ShowDialogControls = o.ShowDialogControls;
        IsExpanded = o.IsExpanded;
        InitialTemplate = o.InitialTemplate;
        OnToggleExpand = o.OnToggleExpand;
        OnRequestClose = o.OnRequestClose;
        OnInstanceReady = o.OnInstanceReady;
        OnInstanceReady?.Invoke(this);
    }

    protected override void OnMount()
    {
        _host = Use<MailienAwAuiHost>();
        OnInstanceReady?.Invoke(this);
        _host.State.Changed += OnStateChanged;

        if (CompactMode)
            _viewMode = ComposerViewMode.Compose;

        if (!_loaded)
        {
            _loaded = true;
            _lastComposeRevision = _host.State.ComposeRequestRevision;
            if (!CompactMode && _host.State.ActiveComposeRequest is { } req)
                ApplyComposeRequest(req);
            else if (!string.IsNullOrWhiteSpace(InitialTemplate))
                _body = InitialTemplate!;

            _ = LoadInitialDataAsync(_host);
        }
    }

    protected override void OnUnmount()
    {
        _unmounted = true;
        if (_host is not null)
            _host.State.Changed -= OnStateChanged;
    }

    private void OnStateChanged()
    {
        MailienAwAuiHost.PostToUi(Root, () =>
        {
            if (_unmounted || _host is null || CompactMode)
                return;

            if (_host.State.ComposeRequestRevision != _lastComposeRevision)
            {
                _lastComposeRevision = _host.State.ComposeRequestRevision;
                ResetComposerFields();
                if (_host.State.ActiveComposeRequest is { } req)
                    ApplyComposeRequest(req);
                SelectBestIdentity();
                Invalidate();
            }
        });
    }

    private async Task LoadInitialDataAsync(MailienAwAuiHost host)
    {
        try
        {
            var identitiesTask = host.Data.GetSendIdentitiesAsync();
            var contactsTask = host.Data.GetContactsAsync();
            var draftsTask = host.Data.GetDraftsAsync();
            await Task.WhenAll(identitiesTask, contactsTask, draftsTask).ConfigureAwait(false);

            _identities = identitiesTask.Result;
            _contacts = contactsTask.Result;
            _drafts = draftsTask.Result;

            MailienAwAuiHost.PostToUi(Root, () =>
            {
                if (_unmounted)
                    return;
                SelectBestIdentity();
                Invalidate();
            });
        }
        catch (Exception ex)
        {
            MailienAwAuiHost.PostToUi(Root, () =>
            {
                if (_unmounted)
                    return;
                _error = $"Failed to load composer data: {ex.Message}";
                Invalidate();
            });
        }
    }

    private void SelectBestIdentity()
    {
        if (_identities.Count == 0)
        {
            _selectedIdentityKey = string.Empty;
            return;
        }

        if (!string.IsNullOrWhiteSpace(_pendingFromEmail))
        {
            var byEmail = _identities.FirstOrDefault(i => string.Equals(i.Email, _pendingFromEmail, StringComparison.OrdinalIgnoreCase));
            if (byEmail is not null)
            {
                _selectedIdentityKey = byEmail.Key;
                return;
            }
        }

        if (!string.IsNullOrWhiteSpace(_pendingAccountId))
        {
            var byAcct = _identities.FirstOrDefault(i => string.Equals(i.AccountId, _pendingAccountId, StringComparison.Ordinal) && i.IsDefault)
                         ?? _identities.FirstOrDefault(i => string.Equals(i.AccountId, _pendingAccountId, StringComparison.Ordinal));
            if (byAcct is not null)
            {
                _selectedIdentityKey = byAcct.Key;
                return;
            }
        }

        if (string.IsNullOrWhiteSpace(_selectedIdentityKey) || !_identities.Any(i => string.Equals(i.Key, _selectedIdentityKey, StringComparison.Ordinal)))
        {
            _selectedIdentityKey = _identities.FirstOrDefault(i => i.IsDefault)?.Key ?? _identities[0].Key;
        }
    }

    private UiSendIdentity? SelectedIdentity =>
        _identities.FirstOrDefault(i => string.Equals(i.Key, _selectedIdentityKey, StringComparison.Ordinal))
        ?? _identities.FirstOrDefault();

    public bool TryDismissTransientUi()
    {
        if (_activeSubBar != ToolbarSubBar.None)
        {
            _activeSubBar = ToolbarSubBar.None;
            Invalidate();
            return true;
        }
        if (_activeRecipientField != RecipientField.None)
        {
            _activeRecipientField = RecipientField.None;
            Invalidate();
            return true;
        }
        if (_showContactsBrowser)
        {
            _showContactsBrowser = false;
            Invalidate();
            return true;
        }
        if (_showDraftsPanel)
        {
            _showDraftsPanel = false;
            Invalidate();
            return true;
        }
        return false;
    }

    public void HandleHostCloseRequest(MailienAwAuiHost host)
    {
        if (_dirty && !_sending && _identities.Count > 0)
        {
            _ = AutoSaveAndCloseAsync(host);
            return;
        }
        OnRequestClose?.Invoke();
    }

    private async Task AutoSaveAndCloseAsync(MailienAwAuiHost host)
    {
        try
        {
            CommitAllPendingRecipientInputs();
            var draft = BuildComposeDraft();
            await host.Data.SaveDraftAsync(draft).ConfigureAwait(false);
            MailienAwAuiHost.PostToUi(Root, () =>
            {
                host.ShowToast("Draft saved", string.IsNullOrWhiteSpace(draft.Subject) ? "(No subject)" : draft.Subject, ToastVariant.Info);
                OnRequestClose?.Invoke();
            });
        }
        catch
        {
            MailienAwAuiHost.PostToUi(Root, () => OnRequestClose?.Invoke());
        }
    }

    private void ApplyComposeRequest(UiComposeRequest req)
    {
        _modeKind = string.IsNullOrWhiteSpace(req.Kind) ? "new" : req.Kind;
        _draftId = req.DraftId;
        _pendingAccountId = req.AccountId;
        _pendingFromEmail = req.FromEmail;
        _replyToThreadId = req.ReplyToThreadId;
        _replyToMessageId = req.ReplyToMessageId;
        _references = req.References;

        if (!string.IsNullOrWhiteSpace(req.To))
            AddAddressesToList(_toChips, ComposeHtmlHelper.ParseAddressList(req.To));
        if (!string.IsNullOrWhiteSpace(req.Cc))
            AddAddressesToList(_ccChips, ComposeHtmlHelper.ParseAddressList(req.Cc));
        if (!string.IsNullOrWhiteSpace(req.Bcc))
        {
            AddAddressesToList(_bccChips, ComposeHtmlHelper.ParseAddressList(req.Bcc));
            _showBcc = true;
        }
        if (!string.IsNullOrWhiteSpace(req.ReplyTo))
        {
            _replyTo = req.ReplyTo!;
            _showReplyTo = true;
        }

        _subject = req.Subject ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(req.BodyHtml))
        {
            _htmlFormat = true;
            _rawHtml = req.BodyHtml!;
            _body = req.BodyHtml!;
            _sourceIsAuthoritative = ComposeHtmlHelper.IsFullHtmlDocument(req.BodyHtml);
        }
        else if (!string.IsNullOrWhiteSpace(req.BodyText))
        {
            _body = req.BodyText!;
            _rawHtml = string.Empty;
            _sourceIsAuthoritative = false;
        }

        _dirty = false;
    }

    private void ResetComposerFields()
    {
        _modeKind = "new";
        _draftId = null;
        _pendingAccountId = null;
        _pendingFromEmail = null;
        _replyToThreadId = null;
        _replyToMessageId = null;
        _references = null;
        _toChips.Clear();
        _ccChips.Clear();
        _bccChips.Clear();
        _toInput = string.Empty;
        _ccInput = string.Empty;
        _bccInput = string.Empty;
        _replyTo = string.Empty;
        _showBcc = false;
        _showReplyTo = false;
        _subject = string.Empty;
        _body = string.Empty;
        _rawHtml = string.Empty;
        _sourceIsAuthoritative = false;
        _attachments.Clear();
        _activeRecipientField = RecipientField.None;
        _activeSubBar = ToolbarSubBar.None;
        _showContactsBrowser = false;
        _showDraftsPanel = false;
        _showPathAttachBar = false;
        _pathAttachInput = string.Empty;
        _error = null;
        _softWarning = null;
        _statusHint = null;
        _dirty = false;
        _undoStack.Clear();
        _redoStack.Clear();
    }

    private string ModeTitle => _modeKind switch
    {
        "reply" => "Reply",
        "reply_all" => "Reply All",
        "forward" => "Forward Message",
        "draft" => "Edit Draft",
        _ => "New Message"
    };

    private string EffectivePreviewHtml()
    {
        if (!_htmlFormat)
        {
            var encoded = WebUtility.HtmlEncode(_body)
                .Replace("\r\n", "<br />", StringComparison.Ordinal)
                .Replace("\n", "<br />", StringComparison.Ordinal);
            return $"<div style=\"font-family:monospace;white-space:pre-wrap;\">{encoded}</div>";
        }

        var html = _sourceIsAuthoritative
            ? _rawHtml
            : ComposeHtmlHelper.BuildEmailHtml(_body, _fontFamily, _fontSize);

        return ComposeHtmlHelper.ResolveInlineCidImagesForPreview(html, _attachments);
    }

    private (string? BodyHtml, string BodyText) BuildFinalBody()
    {
        if (!_htmlFormat)
            return (null, _body);

        var html = _sourceIsAuthoritative
            ? _rawHtml
            : ComposeHtmlHelper.BuildEmailHtml(_body, _fontFamily, _fontSize);

        if (string.IsNullOrWhiteSpace(html))
            return (null, string.Empty);

        var plain = ComposeHtmlHelper.HtmlToPlainText(html);
        return (html, plain);
    }

    private UiComposeDraft BuildComposeDraft()
    {
        var identity = SelectedIdentity;
        var (bodyHtml, bodyText) = BuildFinalBody();
        return new UiComposeDraft(
            To: ComposeHtmlHelper.FormatAddressList(_toChips),
            Cc: ComposeHtmlHelper.FormatAddressList(_ccChips),
            Bcc: ComposeHtmlHelper.FormatAddressList(_bccChips),
            Subject: _subject.Trim(),
            BodyText: bodyText,
            ReplyToThreadId: _replyToThreadId,
            ReplyToMessageId: _replyToMessageId,
            Mode: CompactMode ? "inline" : "dialog",
            AccountId: identity?.AccountId,
            IdentityId: identity?.IdentityId,
            FromEmail: identity?.Email,
            FromName: identity?.DisplayName,
            ReplyTo: string.IsNullOrWhiteSpace(_replyTo) ? identity?.ReplyTo : _replyTo.Trim(),
            BodyHtml: bodyHtml,
            References: _references,
            Attachments: _attachments.ToList(),
            DraftId: _draftId);
    }

    protected override Node Build()
    {
        var host = _host ??= Use<MailienAwAuiHost>();

        var rootChildren = new List<Node>
        {
            BuildTopHeader(host)
        };

        if (_showDraftsPanel)
            rootChildren.Add(BuildDraftsPanel(host));

        if (_showContactsBrowser)
            rootChildren.Add(BuildContactsBrowserPanel());

        rootChildren.Add(BuildEnvelopeFields(host));
        rootChildren.Add(BuildToolbarRow());

        if (_activeSubBar != ToolbarSubBar.None && _htmlFormat && _viewMode != ComposerViewMode.Preview)
            rootChildren.Add(BuildActiveSubBar(host));

        rootChildren.Add(BuildEditorAndPreviewArea(host));
        rootChildren.Add(BuildAttachmentsStrip(host));

        if (!string.IsNullOrWhiteSpace(_error))
            rootChildren.Add(UiHelpers.Box("mln-aw-error-box", new UIText(_error)));

        if (!string.IsNullOrWhiteSpace(_softWarning))
        {
            rootChildren.Add(UiHelpers.Box("mln-aw-banner-warn",
                UiHelpers.Label(_softWarning),
                UiHelpers.Box("mln-aw-row",
                    UiHelpers.Btn("Send Anyway", () => _ = SendAsync(host, skipWarnings: true), ButtonVariant.Default, ButtonSize.Xs, disabled: _sending),
                    UiHelpers.Btn("Dismiss", () => { _softWarning = null; Invalidate(); }, ButtonVariant.Ghost, ButtonSize.Xs))));
        }

        rootChildren.Add(BuildFooter(host));

        return new Div
        {
            Class = CompactMode ? "mln-aw-compose-root compact" : "mln-aw-compose-root",
            OnKeyDown = e => HandleComposerKeyDown(host, e),
            Children = new NodeList(rootChildren)
        };
    }

    private Node BuildTopHeader(MailienAwAuiHost host)
    {
        var rightBtns = new List<Node>
        {
            UiHelpers.Btn(
                _drafts.Count > 0 ? $"Drafts ({_drafts.Count})" : "Drafts",
                () =>
                {
                    _showDraftsPanel = !_showDraftsPanel;
                    if (_showDraftsPanel)
                    {
                        _showContactsBrowser = false;
                        _ = RefreshDraftsAsync(host);
                    }
                    Invalidate();
                },
                _showDraftsPanel ? ButtonVariant.Secondary : ButtonVariant.Outline,
                ButtonSize.Xs),
            UiHelpers.Btn(
                "Contacts",
                () =>
                {
                    _showContactsBrowser = !_showContactsBrowser;
                    if (_showContactsBrowser)
                        _showDraftsPanel = false;
                    Invalidate();
                },
                _showContactsBrowser ? ButtonVariant.Secondary : ButtonVariant.Outline,
                ButtonSize.Xs)
        };

        if (ShowDialogControls && OnToggleExpand is not null)
        {
            rightBtns.Add(UiHelpers.Btn(
                IsExpanded ? "Compact" : "Expand",
                OnToggleExpand,
                ButtonVariant.Ghost,
                ButtonSize.Xs));
        }

        return UiHelpers.Box("mln-aw-compose-header",
            UiHelpers.Box("mln-aw-row",
                UiHelpers.Label(ModeTitle, "mln-aw-compose-title"),
                _draftId is not null ? UiHelpers.Chip("Draft", BadgeVariant.Secondary) : UiHelpers.Box()),
            UiHelpers.Box("mln-aw-row", rightBtns));
    }

    private Node BuildEnvelopeFields(MailienAwAuiHost host)
    {
        var rows = new List<Node>();

        // From row
        var fromControl = _identities.Count == 0
            ? (Node)UiHelpers.Box("mln-aw-row",
                UiHelpers.Label("No accounts configured.", "mln-aw-muted"),
                UiHelpers.Btn("Add Account", () => host.State.OpenSettings("accounts"), ButtonVariant.Outline, ButtonSize.Xs))
            : new Select
            {
                Key = "compose-from-select",
                Value = _selectedIdentityKey,
                ValueChanged = val =>
                {
                    if (!string.IsNullOrWhiteSpace(val))
                    {
                        _selectedIdentityKey = val;
                        _dirty = true;
                        Invalidate();
                    }
                },
                Children =
                [
                    new SelectTrigger { Class = "flex-1 min-w-0", Children = [new SelectValue { Placeholder = "Select sender address" }] },
                    new SelectContent
                    {
                        Children = new NodeList(_identities.Select(id =>
                        {
                            var label = _identities.Select(x => x.AccountId).Distinct(StringComparer.Ordinal).Count() > 1
                                ? $"{id.Formatted} · {id.Provider}"
                                : id.Formatted;
                            return (Node)new SelectItem
                            {
                                Value = id.Key,
                                TextValue = id.Formatted,
                                Children = [new UIText(label)]
                            };
                        }))
                    }
                ]
            };

        var fromToggles = new List<Node>
        {
            UiHelpers.Btn(_showBcc ? "Hide Bcc" : "+ Bcc", () => { _showBcc = !_showBcc; Invalidate(); }, ButtonVariant.Ghost, ButtonSize.Xs),
            UiHelpers.Btn(_showReplyTo ? "Hide Reply-To" : "+ Reply-To", () => { _showReplyTo = !_showReplyTo; Invalidate(); }, ButtonVariant.Ghost, ButtonSize.Xs)
        };

        rows.Add(UiHelpers.Box("mln-aw-compose-field-row",
            UiHelpers.Label("From", "mln-aw-compose-field-label"),
            new Div { Class = "flex-1 min-w-0 flex flex-row items-center gap-2", Children = new NodeList([fromControl]) },
            UiHelpers.Box("mln-aw-row", fromToggles)));

        // To row
        rows.Add(BuildRecipientRow(RecipientField.To, "To", _toChips, _toInput, "Add recipient or search contacts...",
            v => UpdateRecipientInput(RecipientField.To, v)));

        // Cc row
        rows.Add(BuildRecipientRow(RecipientField.Cc, "Cc", _ccChips, _ccInput, "Add Cc or search contacts...",
            v => UpdateRecipientInput(RecipientField.Cc, v)));

        // Bcc row (toggleable)
        if (_showBcc || _bccChips.Count > 0)
        {
            rows.Add(BuildRecipientRow(RecipientField.Bcc, "Bcc", _bccChips, _bccInput, "Add Bcc or search contacts...",
                v => UpdateRecipientInput(RecipientField.Bcc, v)));
        }

        // Reply-To row (toggleable)
        if (_showReplyTo || !string.IsNullOrWhiteSpace(_replyTo))
        {
            rows.Add(UiHelpers.Box("mln-aw-compose-field-row",
                UiHelpers.Label("Reply-To", "mln-aw-compose-field-label"),
                new Input
                {
                    Key = "compose-replyto-input",
                    Class = "flex-1 min-w-0",
                    Value = _replyTo,
                    ValueChanged = v => { _replyTo = v; _dirty = true; },
                    Placeholder = "reply-to@example.org"
                }));
        }

        // Subject row
        rows.Add(UiHelpers.Box("mln-aw-compose-field-row",
            UiHelpers.Label("Subject", "mln-aw-compose-field-label"),
            new Input
            {
                Key = "compose-subject-input",
                Class = "flex-1 min-w-0",
                Value = _subject,
                ValueChanged = v =>
                {
                    _subject = v;
                    _dirty = true;
                    _softWarning = null;
                },
                Placeholder = "Subject"
            }));

        return UiHelpers.Box("mln-aw-compose-fields", rows);
    }

    private Node BuildRecipientRow(
        RecipientField field,
        string label,
        List<EmailAddress> chips,
        string inputValue,
        string placeholder,
        Action<string> onInputChanged)
    {
        var boxItems = new List<Node>();
        for (var i = 0; i < chips.Count; i++)
        {
            var addr = chips[i];
            var idx = i;
            var isValid = ComposeHtmlHelper.IsValidEmail(addr.Email);
            boxItems.Add(new Div
            {
                Class = isValid ? "mln-aw-recipient-chip" : "mln-aw-recipient-chip invalid",
                Children = new NodeList([
                    new UIText(addr.Formatted),
                    new AwAUI.UI.Button
                    {
                        Class = "mln-aw-recipient-remove",
                        OnClick = _ =>
                        {
                            if (idx >= 0 && idx < chips.Count)
                            {
                                chips.RemoveAt(idx);
                                _dirty = true;
                                _error = null;
                                Invalidate();
                            }
                        },
                        Children = [new UIText("×")]
                    }
                ])
            });
        }

        var inputKey = $"compose-recipient-{field.ToString().ToLowerInvariant()}";
        boxItems.Add(new Input
        {
            Key = inputKey,
            Class = "mln-aw-recipient-input",
            Value = inputValue,
            ValueChanged = onInputChanged,
            Placeholder = chips.Count == 0 ? placeholder : "Add another...",
            OnSubmit = _ => CommitRecipientOrHighlighted(field)
        });

        var fieldWrap = new List<Node>
        {
            new Div
            {
                Class = "mln-aw-recipient-box",
                OnClick = _ =>
                {
                    if (_activeRecipientField != field)
                    {
                        _activeRecipientField = field;
                        _highlightedSuggestionIndex = 0;
                        Invalidate();
                    }
                },
                OnKeyDown = e => HandleRecipientKeyDown(field, e),
                Children = new NodeList(boxItems)
            }
        };

        if (_activeRecipientField == field)
        {
            var suggestions = BuildContactSuggestions(inputValue, chips);
            if (suggestions.Count > 0)
            {
                var optionNodes = new List<Node>(suggestions.Count);
                for (var i = 0; i < suggestions.Count; i++)
                {
                    var s = suggestions[i];
                    var highlighted = i == _highlightedSuggestionIndex;
                    var captured = s;
                    var meta = new List<Node>
                    {
                        UiHelpers.Label(captured.Label, "mln-aw-thread-sender"),
                        UiHelpers.Label(captured.SubLabel, "mln-aw-muted")
                    };
                    var rightBadge = !string.IsNullOrWhiteSpace(captured.OrgOrGroup)
                        ? (Node)UiHelpers.Chip(captured.OrgOrGroup!, captured.IsGroup ? BadgeVariant.Default : BadgeVariant.Outline)
                        : UiHelpers.Box();

                    optionNodes.Add(new Div
                    {
                        Key = $"{field}-sug-{captured.Key}",
                        Class = highlighted ? "mln-aw-contact-option active" : "mln-aw-contact-option",
                        OnClick = _ => ApplyContactSuggestion(field, captured),
                        Children = new NodeList([
                            UiHelpers.Box("mln-aw-col", meta),
                            rightBadge
                        ])
                    });
                }

                fieldWrap.Add(UiHelpers.Box("mln-aw-contact-dropdown", optionNodes));
            }
        }

        return UiHelpers.Box("mln-aw-compose-field-row",
            UiHelpers.Label(label, "mln-aw-compose-field-label"),
            new Div { Class = "flex-1 min-w-0 flex flex-col gap-1", Children = new NodeList(fieldWrap) });
    }

    private void UpdateRecipientInput(RecipientField field, string value)
    {
        value ??= string.Empty;
        _activeRecipientField = field;
        _highlightedSuggestionIndex = 0;
        _error = null;

        // Auto-commit comma/semicolon/newline separated lists (covers typing ',' and pasting lists!).
        if (value.Contains(',', StringComparison.Ordinal)
            || value.Contains(';', StringComparison.Ordinal)
            || value.Contains('\n', StringComparison.Ordinal))
        {
            var lastSep = Math.Max(value.LastIndexOf(','), Math.Max(value.LastIndexOf(';'), value.LastIndexOf('\n')));
            var toCommit = value[..lastSep];
            var remainder = value[(lastSep + 1)..].TrimStart();
            var parsed = ComposeHtmlHelper.ParseAddressList(toCommit);
            if (parsed.Count > 0)
            {
                AddAddressesToList(GetRecipientList(field), parsed);
                _dirty = true;
            }
            SetRecipientInputRaw(field, remainder);
            Invalidate();
            return;
        }

        SetRecipientInputRaw(field, value);
        Invalidate();
    }

    private void HandleRecipientKeyDown(RecipientField field, KeyEvent e)
    {
        if (string.Equals(e.Key, "ArrowDown", StringComparison.Ordinal))
        {
            var count = BuildContactSuggestions(GetRecipientInputRaw(field), GetRecipientList(field)).Count;
            if (count > 0)
            {
                _highlightedSuggestionIndex = (_highlightedSuggestionIndex + 1) % count;
                e.PreventDefault();
                Invalidate();
            }
        }
        else if (string.Equals(e.Key, "ArrowUp", StringComparison.Ordinal))
        {
            var count = BuildContactSuggestions(GetRecipientInputRaw(field), GetRecipientList(field)).Count;
            if (count > 0)
            {
                _highlightedSuggestionIndex = (_highlightedSuggestionIndex - 1 + count) % count;
                e.PreventDefault();
                Invalidate();
            }
        }
        else if (string.Equals(e.Key, "Tab", StringComparison.Ordinal))
        {
            var raw = GetRecipientInputRaw(field);
            if (!string.IsNullOrWhiteSpace(raw))
                CommitRecipientOrHighlighted(field);
            else
                _activeRecipientField = RecipientField.None;
        }
        else if (string.Equals(e.Key, "Backspace", StringComparison.Ordinal))
        {
            var raw = GetRecipientInputRaw(field);
            var list = GetRecipientList(field);
            if (string.IsNullOrEmpty(raw) && list.Count > 0)
            {
                list.RemoveAt(list.Count - 1);
                _dirty = true;
                Invalidate();
            }
        }
        else if (string.Equals(e.Key, "Escape", StringComparison.Ordinal) && _activeRecipientField == field)
        {
            _activeRecipientField = RecipientField.None;
            e.PreventDefault();
            Invalidate();
        }
    }

    private void CommitRecipientOrHighlighted(RecipientField field)
    {
        var raw = GetRecipientInputRaw(field).Trim();
        if (string.IsNullOrWhiteSpace(raw))
            return;

        var list = GetRecipientList(field);
        var suggestions = BuildContactSuggestions(raw, list);
        if (suggestions.Count > 0 && _highlightedSuggestionIndex >= 0 && _highlightedSuggestionIndex < suggestions.Count
            && !ComposeHtmlHelper.IsValidEmail(ComposeHtmlHelper.ParseSingleAddress(raw).Email))
        {
            ApplyContactSuggestion(field, suggestions[_highlightedSuggestionIndex]);
            return;
        }

        var parsed = ComposeHtmlHelper.ParseAddressList(raw);
        if (parsed.Count > 0)
        {
            AddAddressesToList(list, parsed);
            _dirty = true;
        }
        SetRecipientInputRaw(field, string.Empty);
        _activeRecipientField = RecipientField.None;
        _highlightedSuggestionIndex = 0;
        Invalidate();
    }

    private void CommitAllPendingRecipientInputs()
    {
        foreach (var field in new[] { RecipientField.To, RecipientField.Cc, RecipientField.Bcc })
        {
            var raw = GetRecipientInputRaw(field).Trim();
            if (!string.IsNullOrWhiteSpace(raw))
            {
                AddAddressesToList(GetRecipientList(field), ComposeHtmlHelper.ParseAddressList(raw));
                SetRecipientInputRaw(field, string.Empty);
            }
        }
    }

    private void ApplyContactSuggestion(RecipientField field, ContactSuggestion suggestion)
    {
        AddAddressesToList(GetRecipientList(field), suggestion.Addresses);
        SetRecipientInputRaw(field, string.Empty);
        _activeRecipientField = RecipientField.None;
        _highlightedSuggestionIndex = 0;
        _dirty = true;
        _error = null;
        Invalidate();
    }

    private List<ContactSuggestion> BuildContactSuggestions(string query, IReadOnlyList<EmailAddress> existing)
    {
        var q = (query ?? string.Empty).Trim();
        var existingEmails = new HashSet<string>(existing.Select(e => e.Email), StringComparer.OrdinalIgnoreCase);
        var suggestions = new List<ContactSuggestion>();

        // 1. Group suggestions when query matches a group name.
        if (q.Length >= 1)
        {
            var groups = new Dictionary<string, List<EmailAddress>>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in _contacts)
            {
                var primary = c.Emails.FirstOrDefault();
                if (string.IsNullOrWhiteSpace(primary))
                    continue;
                foreach (var g in c.Groups)
                {
                    if (!g.Contains(q, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!groups.TryGetValue(g, out var members))
                    {
                        members = [];
                        groups[g] = members;
                    }
                    members.Add(new EmailAddress(c.DisplayName, primary));
                }
            }

            foreach (var (groupName, members) in groups.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (members.Count >= 2)
                {
                    suggestions.Add(new ContactSuggestion(
                        Key: $"grp:{groupName}",
                        Label: $"Add group '{groupName}' ({members.Count})",
                        SubLabel: string.Join(", ", members.Select(m => m.Email).Take(3)),
                        IsGroup: true,
                        Addresses: members,
                        OrgOrGroup: "Group"));
                }
            }
        }

        // 2. Individual contact suggestions (flattened per email).
        foreach (var c in _contacts)
        {
            foreach (var email in c.Emails)
            {
                if (string.IsNullOrWhiteSpace(email) || existingEmails.Contains(email))
                    continue;

                var matches = q.Length == 0
                              || c.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase)
                              || email.Contains(q, StringComparison.OrdinalIgnoreCase)
                              || (c.Organization?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
                              || c.Groups.Any(g => g.Contains(q, StringComparison.OrdinalIgnoreCase));

                if (!matches)
                    continue;

                var badge = !string.IsNullOrWhiteSpace(c.Organization)
                    ? c.Organization
                    : c.Groups.FirstOrDefault();
                suggestions.Add(new ContactSuggestion(
                    Key: $"{c.Id}:{email}",
                    Label: string.IsNullOrWhiteSpace(c.DisplayName) ? email : c.DisplayName,
                    SubLabel: email,
                    IsGroup: false,
                    Addresses: [new EmailAddress(c.DisplayName, email)],
                    OrgOrGroup: badge));
            }
        }

        return suggestions.Take(8).ToList();
    }

    private List<EmailAddress> GetRecipientList(RecipientField field) => field switch
    {
        RecipientField.To => _toChips,
        RecipientField.Cc => _ccChips,
        RecipientField.Bcc => _bccChips,
        _ => _toChips
    };

    private string GetRecipientInputRaw(RecipientField field) => field switch
    {
        RecipientField.To => _toInput,
        RecipientField.Cc => _ccInput,
        RecipientField.Bcc => _bccInput,
        _ => string.Empty
    };

    private void SetRecipientInputRaw(RecipientField field, string value)
    {
        switch (field)
        {
            case RecipientField.To: _toInput = value; break;
            case RecipientField.Cc: _ccInput = value; break;
            case RecipientField.Bcc: _bccInput = value; break;
        }
    }

    private static void AddAddressesToList(List<EmailAddress> target, IEnumerable<EmailAddress> incoming)
    {
        var seen = new HashSet<string>(target.Select(a => a.Email), StringComparer.OrdinalIgnoreCase);
        foreach (var addr in incoming)
        {
            var email = addr.Email.Trim();
            if (string.IsNullOrWhiteSpace(email))
                continue;
            if (seen.Add(email))
                target.Add(new EmailAddress(addr.Name.Trim(), email));
        }
    }

    private Node BuildContactsBrowserPanel()
    {
        var filter = _contactsFilter.Trim();
        var filtered = _contacts.Where(c =>
            filter.Length == 0
            || c.DisplayName.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || c.Emails.Any(e => e.Contains(filter, StringComparison.OrdinalIgnoreCase))
            || (c.Organization?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false)
            || c.Groups.Any(g => g.Contains(filter, StringComparison.OrdinalIgnoreCase))).ToList();

        var items = new List<Node>();
        if (filtered.Count == 0)
        {
            items.Add(UiHelpers.Label("No matching contacts.", "mln-aw-muted"));
        }
        else
        {
            foreach (var c in filtered.Take(40))
            {
                var email = c.Emails.FirstOrDefault() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(email))
                    continue;
                var addr = new EmailAddress(c.DisplayName, email);
                items.Add(UiHelpers.Box("mln-aw-thread-top",
                    UiHelpers.Box("mln-aw-col",
                        UiHelpers.Label(c.DisplayName, "mln-aw-thread-sender"),
                        UiHelpers.Label(email, "mln-aw-muted")),
                    UiHelpers.Box("mln-aw-row",
                        UiHelpers.Btn("+ To", () => { AddAddressesToList(_toChips, [addr]); _dirty = true; Invalidate(); }, ButtonVariant.Outline, ButtonSize.Xs),
                        UiHelpers.Btn("+ Cc", () => { AddAddressesToList(_ccChips, [addr]); _dirty = true; Invalidate(); }, ButtonVariant.Outline, ButtonSize.Xs),
                        UiHelpers.Btn("+ Bcc", () => { _showBcc = true; AddAddressesToList(_bccChips, [addr]); _dirty = true; Invalidate(); }, ButtonVariant.Outline, ButtonSize.Xs))));
            }
        }

        return UiHelpers.Box("mln-aw-contact-browser",
            UiHelpers.Box("mln-aw-row",
                new Input
                {
                    Key = "compose-contacts-filter",
                    Class = "flex-1 min-w-0",
                    Value = _contactsFilter,
                    ValueChanged = v => { _contactsFilter = v; Invalidate(); },
                    Placeholder = "Filter contacts by name, email, or group..."
                },
                UiHelpers.Btn("Close", () => { _showContactsBrowser = false; Invalidate(); }, ButtonVariant.Ghost, ButtonSize.Xs)),
            UiHelpers.Box("mln-aw-col", items));
    }

    private Node BuildDraftsPanel(MailienAwAuiHost host)
    {
        var items = new List<Node>();
        if (_drafts.Count == 0)
        {
            items.Add(UiHelpers.Label("No saved drafts.", "mln-aw-muted"));
        }
        else
        {
            foreach (var d in _drafts)
            {
                var captured = d;
                items.Add(UiHelpers.Box("mln-aw-thread-top",
                    UiHelpers.Box("mln-aw-col",
                        UiHelpers.Label(captured.Subject, "mln-aw-thread-sender"),
                        UiHelpers.Label($"To: {(string.IsNullOrWhiteSpace(captured.To) ? "(none)" : captured.To)} · {captured.UpdatedAt.ToLocalTime().ToString("g", CultureInfo.InvariantCulture)}", "mln-aw-muted")),
                    UiHelpers.Box("mln-aw-row",
                        UiHelpers.Btn("Open", () => _ = LoadDraftIntoComposerAsync(host, captured.Id), ButtonVariant.Outline, ButtonSize.Xs),
                        UiHelpers.Btn("Delete", () => _ = DeleteDraftFromPanelAsync(host, captured.Id), ButtonVariant.Destructive, ButtonSize.Xs))));
            }
        }

        return UiHelpers.Box("mln-aw-compose-drafts-panel",
            UiHelpers.Box("mln-aw-thread-top",
                UiHelpers.Label("Saved Drafts", "mln-aw-section-label"),
                UiHelpers.Btn("Close", () => { _showDraftsPanel = false; Invalidate(); }, ButtonVariant.Ghost, ButtonSize.Xs)),
            UiHelpers.Box("mln-aw-col", items));
    }

    private Node BuildToolbarRow()
    {
        var topStrip = new List<Node>
        {
            UiHelpers.Btn("HTML", () =>
            {
                if (!_htmlFormat)
                {
                    _htmlFormat = true;
                    _dirty = true;
                    Invalidate();
                }
            }, _htmlFormat ? ButtonVariant.Secondary : ButtonVariant.Ghost, ButtonSize.Xs),
            UiHelpers.Btn("Plain Text", () =>
            {
                if (_htmlFormat)
                {
                    _body = ComposeHtmlHelper.HtmlToPlainText(_sourceIsAuthoritative ? _rawHtml : ComposeHtmlHelper.BuildEmailHtml(_body, _fontFamily, _fontSize));
                    _sourceIsAuthoritative = false;
                    _htmlFormat = false;
                    _viewMode = ComposerViewMode.Compose;
                    _activeSubBar = ToolbarSubBar.None;
                    _dirty = true;
                    Invalidate();
                }
            }, !_htmlFormat ? ButtonVariant.Secondary : ButtonVariant.Ghost, ButtonSize.Xs)
        };

        if (_htmlFormat)
        {
            topStrip.Add(UiHelpers.Label("|", "mln-aw-muted"));
            topStrip.Add(UiHelpers.Btn("Split", () => SwitchViewMode(ComposerViewMode.Split),
                _viewMode == ComposerViewMode.Split ? ButtonVariant.Secondary : ButtonVariant.Ghost, ButtonSize.Xs));
            topStrip.Add(UiHelpers.Btn("Compose", () => SwitchViewMode(ComposerViewMode.Compose),
                _viewMode == ComposerViewMode.Compose ? ButtonVariant.Secondary : ButtonVariant.Ghost, ButtonSize.Xs));
            topStrip.Add(UiHelpers.Btn("HTML Source", () => SwitchViewMode(ComposerViewMode.HtmlSource),
                _viewMode == ComposerViewMode.HtmlSource ? ButtonVariant.Secondary : ButtonVariant.Ghost, ButtonSize.Xs));
            topStrip.Add(UiHelpers.Btn("Preview", () => SwitchViewMode(ComposerViewMode.Preview),
                _viewMode == ComposerViewMode.Preview ? ButtonVariant.Secondary : ButtonVariant.Ghost, ButtonSize.Xs));
        }

        if (!_htmlFormat || _viewMode == ComposerViewMode.Preview)
            return UiHelpers.Box("mln-aw-compose-toolbar", topStrip);

        var fmt = new List<Node>
        {
            // Block headings
            UiHelpers.Btn("P", () => ApplyBlockTag("p"), ButtonVariant.Ghost, ButtonSize.Xs),
            UiHelpers.Btn("H1", () => ApplyBlockTag("h1"), ButtonVariant.Ghost, ButtonSize.Xs),
            UiHelpers.Btn("H2", () => ApplyBlockTag("h2"), ButtonVariant.Ghost, ButtonSize.Xs),
            UiHelpers.Btn("H3", () => ApplyBlockTag("h3"), ButtonVariant.Ghost, ButtonSize.Xs),
            // Inline formatting
            UiHelpers.Btn("B", () => ApplyWrap("<strong>", "</strong>", "bold text"), ButtonVariant.Outline, ButtonSize.Xs),
            UiHelpers.Btn("I", () => ApplyWrap("<em>", "</em>", "italic text"), ButtonVariant.Outline, ButtonSize.Xs),
            UiHelpers.Btn("U", () => ApplyWrap("<u>", "</u>", "underlined text"), ButtonVariant.Outline, ButtonSize.Xs),
            UiHelpers.Btn("S", () => ApplyWrap("<s>", "</s>", "strikethrough"), ButtonVariant.Outline, ButtonSize.Xs),
            UiHelpers.Btn("</>", () => ApplyWrap("<code style=\"background:#f3f4f6;padding:1px 4px;border-radius:3px;font-family:monospace;\">", "</code>", "code"), ButtonVariant.Outline, ButtonSize.Xs),
            // Structure
            UiHelpers.Btn("• List", () => ApplyLineList("li", "ul"), ButtonVariant.Ghost, ButtonSize.Xs),
            UiHelpers.Btn("1. List", () => ApplyLineList("li", "ol"), ButtonVariant.Ghost, ButtonSize.Xs),
            UiHelpers.Btn("Quote", () => ApplyWrap("<blockquote style=\"margin:8px 0;padding:6px 12px;border-left:3px solid #9ca3af;color:#4b5563;\">", "</blockquote>", "Quote"), ButtonVariant.Ghost, ButtonSize.Xs),
            UiHelpers.Btn("Code", () => ApplyWrap("<pre style=\"background:#f3f4f6;padding:10px;border-radius:6px;overflow-x:auto;\"><code>", "</code></pre>", "code block"), ButtonVariant.Ghost, ButtonSize.Xs),
            UiHelpers.Btn("HR", () => InsertSnippet("\n<hr style=\"border:none;border-top:1px solid #d1d5db;margin:12px 0;\" />\n"), ButtonVariant.Ghost, ButtonSize.Xs),
            // Align
            UiHelpers.Btn("Left", () => ApplyWrap("<div style=\"text-align:left;\">", "</div>", "Text"), ButtonVariant.Ghost, ButtonSize.Xs),
            UiHelpers.Btn("Center", () => ApplyWrap("<div style=\"text-align:center;\">", "</div>", "Centered text"), ButtonVariant.Ghost, ButtonSize.Xs),
            UiHelpers.Btn("Right", () => ApplyWrap("<div style=\"text-align:right;\">", "</div>", "Right-aligned text"), ButtonVariant.Ghost, ButtonSize.Xs),
            // Rich insert sub-bars
            UiHelpers.Btn("Color", () => ToggleSubBar(ToolbarSubBar.Colors), SubBarVariant(ToolbarSubBar.Colors), ButtonSize.Xs),
            UiHelpers.Btn("Link", () => ToggleSubBar(ToolbarSubBar.Link), SubBarVariant(ToolbarSubBar.Link), ButtonSize.Xs),
            UiHelpers.Btn("Image", () => ToggleSubBar(ToolbarSubBar.Image), SubBarVariant(ToolbarSubBar.Image), ButtonSize.Xs),
            UiHelpers.Btn("Table", () => ToggleSubBar(ToolbarSubBar.Table), SubBarVariant(ToolbarSubBar.Table), ButtonSize.Xs),
            UiHelpers.Btn("Button", () => ToggleSubBar(ToolbarSubBar.Button), SubBarVariant(ToolbarSubBar.Button), ButtonSize.Xs),
            // Signature / Cleanup / History
            UiHelpers.Btn("Sig", InsertActiveSignature, ButtonVariant.Ghost, ButtonSize.Xs, disabled: string.IsNullOrWhiteSpace(SelectedIdentity?.SignatureHtml)),
            UiHelpers.Btn("Clear", ClearSelectionFormatting, ButtonVariant.Ghost, ButtonSize.Xs),
            UiHelpers.Btn("Undo", UndoBody, ButtonVariant.Ghost, ButtonSize.Xs, disabled: _undoStack.Count == 0),
            UiHelpers.Btn("Redo", RedoBody, ButtonVariant.Ghost, ButtonSize.Xs, disabled: _redoStack.Count == 0)
        };

        var fontStrip = new List<Node> { UiHelpers.Label("Font:", "mln-aw-muted") };
        foreach (var (name, css) in FontFamilies)
        {
            var capturedCss = css;
            fontStrip.Add(UiHelpers.Btn(name, () =>
            {
                _fontFamily = capturedCss;
                _dirty = true;
                Invalidate();
            }, string.Equals(_fontFamily, capturedCss, StringComparison.Ordinal) ? ButtonVariant.Secondary : ButtonVariant.Ghost, ButtonSize.Xs));
        }
        fontStrip.Add(UiHelpers.Label("Size:", "mln-aw-muted"));
        foreach (var sz in FontSizes)
        {
            var capturedSz = sz;
            fontStrip.Add(UiHelpers.Btn(sz, () =>
            {
                _fontSize = capturedSz;
                _dirty = true;
                Invalidate();
            }, string.Equals(_fontSize, capturedSz, StringComparison.Ordinal) ? ButtonVariant.Secondary : ButtonVariant.Ghost, ButtonSize.Xs));
        }

        return UiHelpers.Box("mln-aw-col",
            UiHelpers.Box("mln-aw-compose-toolbar", topStrip.Concat(fontStrip)),
            UiHelpers.Box("mln-aw-compose-toolbar", fmt));
    }

    private Node BuildActiveSubBar(MailienAwAuiHost host)
    {
        switch (_activeSubBar)
        {
            case ToolbarSubBar.Colors:
            {
                var fgSwatches = ColorSwatches.Select(hex => (Node)new AwAUI.UI.Button
                {
                    Class = "mln-aw-color-swatch",
                    Style = $"background-color:{hex};",
                    OnClick = _ =>
                    {
                        ApplyWrap($"<span style=\"color:{hex};\">", "</span>", "colored text");
                        _activeSubBar = ToolbarSubBar.None;
                    }
                }).ToList();

                var bgSwatches = HighlightSwatches.Select(hex => (Node)new AwAUI.UI.Button
                {
                    Class = "mln-aw-color-swatch",
                    Style = $"background-color:{hex};",
                    OnClick = _ =>
                    {
                        ApplyWrap($"<span style=\"background-color:{hex};padding:0 2px;\">", "</span>", "highlighted");
                        _activeSubBar = ToolbarSubBar.None;
                    }
                }).ToList();

                return UiHelpers.Box("mln-aw-compose-subbar",
                    UiHelpers.Box("mln-aw-row",
                        UiHelpers.Label("Text:", "mln-aw-muted"),
                        UiHelpers.Box("mln-aw-row", fgSwatches),
                        UiHelpers.Label("Highlight:", "mln-aw-muted"),
                        UiHelpers.Box("mln-aw-row", bgSwatches)),
                    UiHelpers.Box("mln-aw-row",
                        new Input
                        {
                            Key = "compose-hex-input",
                            Class = "mln-aw-compose-short-input",
                            Value = _customHexColor,
                            ValueChanged = v => _customHexColor = v,
                            Placeholder = "#2563eb"
                        },
                        UiHelpers.Btn("Apply Text", () =>
                        {
                            var safe = ComposeHtmlHelper.SanitizeCssColor(_customHexColor, "#2563eb");
                            ApplyWrap($"<span style=\"color:{safe};\">", "</span>", "colored text");
                            _activeSubBar = ToolbarSubBar.None;
                        }, ButtonVariant.Outline, ButtonSize.Xs),
                        UiHelpers.Btn("Done", () => { _activeSubBar = ToolbarSubBar.None; Invalidate(); }, ButtonVariant.Ghost, ButtonSize.Xs)));
            }

            case ToolbarSubBar.Link:
                return UiHelpers.Box("mln-aw-compose-subbar",
                    UiHelpers.Box("mln-aw-row",
                        new Input { Key = "compose-link-text", Class = "flex-1 min-w-0", Value = _linkText, ValueChanged = v => _linkText = v, Placeholder = "Link text (optional)" },
                        new Input { Key = "compose-link-url", Class = "flex-1 min-w-0", Value = _linkUrl, ValueChanged = v => _linkUrl = v, Placeholder = "https://example.org" },
                        UiHelpers.Btn("Insert Link", () =>
                        {
                            var url = _linkUrl.Trim();
                            if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                                && !url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                                && !url.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
                            {
                                _error = "Link URL must start with https://, http://, or mailto:.";
                                Invalidate();
                                return;
                            }
                            var label = string.IsNullOrWhiteSpace(_linkText) ? url : _linkText.Trim();
                            InsertSnippet($"<a href=\"{WebUtility.HtmlEncode(url)}\" style=\"color:#1d4ed8;text-decoration:underline;\">{WebUtility.HtmlEncode(label)}</a>");
                            _linkText = string.Empty;
                            _linkUrl = "https://";
                            _activeSubBar = ToolbarSubBar.None;
                            _error = null;
                        }, ButtonVariant.Default, ButtonSize.Xs),
                        UiHelpers.Btn("Cancel", () => { _activeSubBar = ToolbarSubBar.None; Invalidate(); }, ButtonVariant.Ghost, ButtonSize.Xs)));

            case ToolbarSubBar.Image:
                return UiHelpers.Box("mln-aw-compose-subbar",
                    UiHelpers.Box("mln-aw-row",
                        UiHelpers.Btn("Pick Local Image", () => _ = PickInlineImageAsync(host), ButtonVariant.Outline, ButtonSize.Xs),
                        new Input { Key = "compose-img-url", Class = "flex-1 min-w-0", Value = _imageUrl, ValueChanged = v => _imageUrl = v, Placeholder = "https://example.org/image.png" },
                        new Input { Key = "compose-img-alt", Class = "mln-aw-compose-short-input", Value = _imageAlt, ValueChanged = v => _imageAlt = v, Placeholder = "Alt text" },
                        new Input { Key = "compose-img-width", Class = "mln-aw-compose-xs-input", Value = _imageWidth, ValueChanged = v => _imageWidth = v, Placeholder = "Width px" },
                        UiHelpers.Btn("Insert URL", () =>
                        {
                            var url = _imageUrl.Trim();
                            if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                                && !url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                            {
                                _error = "Image URL must start with https:// or http://.";
                                Invalidate();
                                return;
                            }
                            var widthAttr = int.TryParse(_imageWidth.Trim(), out var w) && w > 0 ? $" width=\"{w}\"" : string.Empty;
                            InsertSnippet($"<img src=\"{WebUtility.HtmlEncode(url)}\" alt=\"{WebUtility.HtmlEncode(_imageAlt.Trim())}\"{widthAttr} style=\"max-width:100%;height:auto;\" />");
                            _imageUrl = "https://";
                            _imageAlt = string.Empty;
                            _imageWidth = string.Empty;
                            _activeSubBar = ToolbarSubBar.None;
                            _error = null;
                        }, ButtonVariant.Default, ButtonSize.Xs),
                        UiHelpers.Btn("Cancel", () => { _activeSubBar = ToolbarSubBar.None; Invalidate(); }, ButtonVariant.Ghost, ButtonSize.Xs)));

            case ToolbarSubBar.Table:
                return UiHelpers.Box("mln-aw-compose-subbar",
                    UiHelpers.Box("mln-aw-row",
                        UiHelpers.Label("Rows:", "mln-aw-muted"),
                        UiHelpers.Btn("-", () => { _tableRows = Math.Max(1, _tableRows - 1); Invalidate(); }, ButtonVariant.Outline, ButtonSize.Xs),
                        UiHelpers.Label(_tableRows.ToString(CultureInfo.InvariantCulture)),
                        UiHelpers.Btn("+", () => { _tableRows = Math.Min(10, _tableRows + 1); Invalidate(); }, ButtonVariant.Outline, ButtonSize.Xs),
                        UiHelpers.Label("Cols:", "mln-aw-muted"),
                        UiHelpers.Btn("-", () => { _tableCols = Math.Max(1, _tableCols - 1); Invalidate(); }, ButtonVariant.Outline, ButtonSize.Xs),
                        UiHelpers.Label(_tableCols.ToString(CultureInfo.InvariantCulture)),
                        UiHelpers.Btn("+", () => { _tableCols = Math.Min(8, _tableCols + 1); Invalidate(); }, ButtonVariant.Outline, ButtonSize.Xs),
                        new Switch { Id = "compose-table-header", Checked = _tableIncludeHeader, CheckedChanged = v => { _tableIncludeHeader = v; Invalidate(); } },
                        new Label { For = "compose-table-header", Children = [new UIText("Header row")] },
                        UiHelpers.Btn("Insert Table", () =>
                        {
                            InsertSnippet("\n" + ComposeHtmlHelper.BuildHtmlTableSnippet(_tableRows, _tableCols, _tableIncludeHeader) + "\n");
                            _activeSubBar = ToolbarSubBar.None;
                        }, ButtonVariant.Default, ButtonSize.Xs),
                        UiHelpers.Btn("Cancel", () => { _activeSubBar = ToolbarSubBar.None; Invalidate(); }, ButtonVariant.Ghost, ButtonSize.Xs)));

            case ToolbarSubBar.Button:
                return UiHelpers.Box("mln-aw-compose-subbar",
                    UiHelpers.Box("mln-aw-row",
                        new Input { Key = "compose-cta-label", Class = "flex-1 min-w-0", Value = _ctaLabel, ValueChanged = v => _ctaLabel = v, Placeholder = "Button label" },
                        new Input { Key = "compose-cta-url", Class = "flex-1 min-w-0", Value = _ctaUrl, ValueChanged = v => _ctaUrl = v, Placeholder = "https://example.org" },
                        new Input { Key = "compose-cta-color", Class = "mln-aw-compose-short-input", Value = _ctaColor, ValueChanged = v => _ctaColor = v, Placeholder = "#2563eb" },
                        UiHelpers.Btn("Insert Button", () =>
                        {
                            InsertSnippet("\n" + ComposeHtmlHelper.BuildCtaButtonSnippet(_ctaLabel, _ctaUrl, _ctaColor) + "\n");
                            _activeSubBar = ToolbarSubBar.None;
                        }, ButtonVariant.Default, ButtonSize.Xs),
                        UiHelpers.Btn("Cancel", () => { _activeSubBar = ToolbarSubBar.None; Invalidate(); }, ButtonVariant.Ghost, ButtonSize.Xs)));

            default:
                return UiHelpers.Box();
        }
    }

    private Node BuildEditorAndPreviewArea(MailienAwAuiHost host)
    {
        var showRawEditor = _htmlFormat && (_viewMode == ComposerViewMode.HtmlSource || (_viewMode == ComposerViewMode.Split && _sourceIsAuthoritative));
        var editorNode = new Div
        {
            Class = "mln-aw-compose-editor-pane",
            Children = new NodeList([
                new Textarea
                {
                    Key = showRawEditor ? "compose-raw-html-textarea" : "compose-body-textarea",
                    Ref = _bodyRef,
                    Class = showRawEditor ? "mln-aw-compose-editor mln-aw-compose-html-src" : "mln-aw-compose-editor",
                    Value = showRawEditor ? _rawHtml : _body,
                    Rows = CompactMode ? 6 : 12,
                    Placeholder = !_htmlFormat
                        ? "Write your plain text message..."
                        : showRawEditor
                            ? "<!DOCTYPE html>\n<html>\n  <body>\n    <h1>Hello</h1>\n    <p>Full HTML email supported...</p>\n  </body>\n</html>"
                            : "Write your message... supports rich HTML tags, Markdown (**bold**, # headings, - lists, [links](url)), and toolbar formatting.",
                    ValueChanged = v =>
                    {
                        CaptureSelection();
                        if (showRawEditor)
                        {
                            _rawHtml = v;
                            _sourceIsAuthoritative = true;
                        }
                        else
                        {
                            _body = v;
                            _sourceIsAuthoritative = false;
                        }
                        _dirty = true;
                        _softWarning = null;
                        if (_viewMode is ComposerViewMode.Split)
                            Invalidate();
                    }
                }
            ])
        };

        if (!_htmlFormat || _viewMode == ComposerViewMode.Compose || _viewMode == ComposerViewMode.HtmlSource)
            return editorNode;

        var previewPane = BuildPreviewPane(host);
        if (_viewMode == ComposerViewMode.Preview)
            return previewPane;

        return UiHelpers.Box("mln-aw-compose-split", editorNode, previewPane);
    }

    private Node BuildPreviewPane(MailienAwAuiHost host)
    {
        var previewHtml = EffectivePreviewHtml();
        var header = UiHelpers.Box("mln-aw-compose-preview-head",
            UiHelpers.Label("Live Preview", "mln-aw-section-label"),
            UiHelpers.Box("mln-aw-row",
                UiHelpers.Btn("Native", () => { _useStarlingPreview = false; Invalidate(); },
                    !_useStarlingPreview ? ButtonVariant.Secondary : ButtonVariant.Ghost, ButtonSize.Xs),
                UiHelpers.Btn("Starling", () => { _useStarlingPreview = true; Invalidate(); },
                    _useStarlingPreview ? ButtonVariant.Secondary : ButtonVariant.Ghost, ButtonSize.Xs),
                UiHelpers.Btn(_paperPreview ? "Paper" : "Dark", () => { _paperPreview = !_paperPreview; Invalidate(); },
                    ButtonVariant.Ghost, ButtonSize.Xs)));

        Node rendered;
        if (string.IsNullOrWhiteSpace(previewHtml))
        {
            rendered = UiHelpers.Box("mln-aw-empty", new UIText("Preview updates live as you type HTML or formatted text."));
        }
        else if (_useStarlingPreview)
        {
            var rich = HtmlEmailSanitizer.SanitizeForWebEngine(previewHtml, allowRemoteImages: true);
            var nativeFallback = _sanitizer.Sanitize(previewHtml, allowRemoteImages: true);
            rendered = new StarlingEmailView
            {
                Key = "compose-preview-starling",
                Html = rich.Html,
                FallbackNativeHtml = nativeFallback.Html,
                AllowRemoteImages = true,
                PaperSurface = _paperPreview,
                Renderer = host.StarlingRenderer,
                FallbackImageLoader = host.ImageLoader,
                OnOpenLink = url => HtmlEmailView.TryOpenExternalUrl(url, out _)
            };
        }
        else
        {
            var sanitized = _sanitizer.Sanitize(previewHtml, allowRemoteImages: true);
            rendered = new HtmlEmailView
            {
                Key = "compose-preview-native",
                Html = sanitized.Html,
                PaperSurface = _paperPreview,
                ImageLoader = host.ImageLoader,
                OnOpenLink = url => HtmlEmailView.TryOpenExternalUrl(url, out _)
            };
        }

        return UiHelpers.Box("mln-aw-compose-preview-pane",
            header,
            UiHelpers.Box("mln-aw-compose-preview-body", rendered));
    }

    private Node BuildAttachmentsStrip(MailienAwAuiHost host)
    {
        var totalBytes = _attachments.Sum(a => a.SizeBytes);
        var chips = new List<Node>
        {
            UiHelpers.Btn("Attach File", () => _ = PickAttachmentsAsync(host), ButtonVariant.Outline, ButtonSize.Xs),
            UiHelpers.Btn("+ Path", () => { _showPathAttachBar = !_showPathAttachBar; Invalidate(); }, ButtonVariant.Ghost, ButtonSize.Xs)
        };

        for (var i = 0; i < _attachments.Count; i++)
        {
            var att = _attachments[i];
            var idx = i;
            var label = att.IsInline
                ? $"Inline: {att.Filename} ({ComposeHtmlHelper.FormatFileSize(att.SizeBytes)})"
                : $"{att.Filename} ({ComposeHtmlHelper.FormatFileSize(att.SizeBytes)})";
            chips.Add(new Div
            {
                Class = "mln-aw-recipient-chip",
                Children = new NodeList([
                    new UIText(label),
                    new AwAUI.UI.Button
                    {
                        Class = "mln-aw-recipient-remove",
                        OnClick = _ =>
                        {
                            if (idx >= 0 && idx < _attachments.Count)
                            {
                                _attachments.RemoveAt(idx);
                                _dirty = true;
                                Invalidate();
                            }
                        },
                        Children = [new UIText("×")]
                    }
                ])
            });
        }

        if (_attachments.Count > 0)
            chips.Add(UiHelpers.Label($"Total: {ComposeHtmlHelper.FormatFileSize(totalBytes)}", "mln-aw-muted"));

        var sectionNodes = new List<Node> { UiHelpers.Box("mln-aw-row", chips) };
        if (totalBytes > MaxAttachmentWarningBytes)
            sectionNodes.Add(UiHelpers.Label("Warning: total attachments exceed 25 MB; many mail servers reject large messages.", "mln-aw-muted"));

        if (_showPathAttachBar)
        {
            sectionNodes.Add(UiHelpers.Box("mln-aw-row",
                new Input
                {
                    Key = "compose-attach-path",
                    Class = "flex-1 min-w-0",
                    Value = _pathAttachInput,
                    ValueChanged = v => _pathAttachInput = v,
                    Placeholder = "/path/to/file.pdf"
                },
                UiHelpers.Btn("Add", () => AttachFromPath(_pathAttachInput, inline: false), ButtonVariant.Default, ButtonSize.Xs)));
        }

        return UiHelpers.Box("mln-aw-compose-attachments", sectionNodes);
    }

    private Node BuildFooter(MailienAwAuiHost host)
    {
        var charCount = (_htmlFormat && _sourceIsAuthoritative ? _rawHtml : _body).Length;
        var statusText = !string.IsNullOrWhiteSpace(_statusHint)
            ? _statusHint!
            : $"{charCount} chars{(_htmlFormat ? " · HTML" : " · Plain")} · Ctrl+Enter to send";

        return UiHelpers.Box("mln-aw-compose-footer",
            UiHelpers.Box("mln-aw-row",
                UiHelpers.Btn("Discard", () => _ = DiscardAsync(host), ButtonVariant.Outline, ButtonSize.Sm, disabled: _sending),
                UiHelpers.Btn(_savingDraft ? "Saving..." : "Save Draft", () => _ = SaveDraftManualAsync(host), ButtonVariant.Outline, ButtonSize.Sm, disabled: _sending || _savingDraft)),
            UiHelpers.Label(statusText, "mln-aw-muted"),
            UiHelpers.Box("mln-aw-row",
                UiHelpers.Btn(_sending ? "Sending..." : "Send", () => _ = SendAsync(host, skipWarnings: false), ButtonVariant.Default, ButtonSize.Sm, disabled: _sending)));
    }

    private void SwitchViewMode(ComposerViewMode next)
    {
        if (_viewMode == next)
            return;

        if (next == ComposerViewMode.HtmlSource && !_sourceIsAuthoritative)
        {
            _rawHtml = string.IsNullOrWhiteSpace(_body)
                ? string.Empty
                : ComposeHtmlHelper.BuildEmailHtml(_body, _fontFamily, _fontSize);
            _sourceIsAuthoritative = true;
        }
        else if (next == ComposerViewMode.Compose && _sourceIsAuthoritative)
        {
            if (!string.IsNullOrWhiteSpace(_rawHtml))
                _body = _rawHtml;
            _sourceIsAuthoritative = false;
        }

        _viewMode = next;
        Invalidate();
    }

    private ButtonVariant SubBarVariant(ToolbarSubBar target) =>
        _activeSubBar == target ? ButtonVariant.Secondary : ButtonVariant.Ghost;

    private void ToggleSubBar(ToolbarSubBar target)
    {
        _activeSubBar = _activeSubBar == target ? ToolbarSubBar.None : target;
        Invalidate();
    }

    private void PushUndoSnapshot(string current)
    {
        if (_undoStack.Count >= 40)
        {
            var items = _undoStack.ToArray().Take(39).Reverse().ToList();
            _undoStack.Clear();
            foreach (var it in items) _undoStack.Push(it);
        }
        _undoStack.Push(current);
        _redoStack.Clear();
    }

    private void UndoBody()
    {
        if (_undoStack.Count == 0)
            return;
        var current = _sourceIsAuthoritative ? _rawHtml : _body;
        _redoStack.Push(current);
        var prev = _undoStack.Pop();
        if (_sourceIsAuthoritative) _rawHtml = prev;
        else _body = prev;
        _dirty = true;
        Invalidate();
    }

    private void RedoBody()
    {
        if (_redoStack.Count == 0)
            return;
        var current = _sourceIsAuthoritative ? _rawHtml : _body;
        _undoStack.Push(current);
        var next = _redoStack.Pop();
        if (_sourceIsAuthoritative) _rawHtml = next;
        else _body = next;
        _dirty = true;
        Invalidate();
    }

    private void CaptureSelection()
    {
        var input = FindInputElement(_bodyRef.Current);
        if (input is not null)
        {
            _lastSelStart = input.SelectionStart;
            _lastSelEnd = input.SelectionEnd;
        }
    }

    private static InputElement? FindInputElement(Element? root)
    {
        if (root is null)
            return null;
        if (root is InputElement ie)
            return ie;
        foreach (var child in root.Children)
        {
            var found = FindInputElement(child);
            if (found is not null)
                return found;
        }
        return null;
    }

    private void ApplyWrap(string prefix, string suffix, string placeholder)
    {
        CaptureSelection();
        var current = _sourceIsAuthoritative ? _rawHtml : _body;
        PushUndoSnapshot(current);
        var selStart = _lastSelStart > 0 || _lastSelEnd > 0 ? _lastSelStart : current.Length;
        var selEnd = _lastSelEnd >= selStart ? _lastSelEnd : selStart;
        var (updated, ns, ne) = ComposeHtmlHelper.WrapSelection(current, selStart, selEnd, prefix, suffix, placeholder);
        if (_sourceIsAuthoritative) _rawHtml = updated;
        else _body = updated;
        _lastSelStart = ns;
        _lastSelEnd = ne;
        _dirty = true;
        Invalidate();
    }

    private void ApplyBlockTag(string tag)
    {
        ApplyWrap($"<{tag}>", $"</{tag}>", tag == "p" ? "Paragraph" : "Heading");
    }

    private void ApplyLineList(string itemTag, string listTag)
    {
        CaptureSelection();
        var current = _sourceIsAuthoritative ? _rawHtml : _body;
        PushUndoSnapshot(current);
        var selStart = _lastSelStart > 0 || _lastSelEnd > 0 ? _lastSelStart : current.Length;
        var selEnd = _lastSelEnd >= selStart ? _lastSelEnd : selStart;
        var (updated, ns, ne) = ComposeHtmlHelper.PrefixSelectedLines(current, selStart, selEnd, itemTag, listTag);
        if (_sourceIsAuthoritative) _rawHtml = updated;
        else _body = updated;
        _lastSelStart = ns;
        _lastSelEnd = ne;
        _dirty = true;
        Invalidate();
    }

    private void InsertSnippet(string snippet)
    {
        CaptureSelection();
        var current = _sourceIsAuthoritative ? _rawHtml : _body;
        PushUndoSnapshot(current);
        var pos = Math.Clamp(_lastSelEnd > 0 ? _lastSelEnd : current.Length, 0, current.Length);
        var updated = current.Insert(pos, snippet);
        if (_sourceIsAuthoritative) _rawHtml = updated;
        else _body = updated;
        _lastSelStart = pos + snippet.Length;
        _lastSelEnd = _lastSelStart;
        _dirty = true;
        Invalidate();
    }

    private void InsertActiveSignature()
    {
        var sig = SelectedIdentity?.SignatureHtml;
        if (string.IsNullOrWhiteSpace(sig))
            return;
        InsertSnippet($"\n<div class=\"mailien-signature\" style=\"margin-top:16px;\">--<br />{sig}</div>");
    }

    private void ClearSelectionFormatting()
    {
        CaptureSelection();
        var current = _sourceIsAuthoritative ? _rawHtml : _body;
        PushUndoSnapshot(current);
        if (_lastSelEnd > _lastSelStart && _lastSelEnd <= current.Length)
        {
            var cleaned = ComposeHtmlHelper.StripHtmlTags(current[_lastSelStart.._lastSelEnd]);
            var updated = string.Concat(current.AsSpan(0, _lastSelStart), cleaned, current.AsSpan(_lastSelEnd));
            if (_sourceIsAuthoritative) _rawHtml = updated;
            else _body = updated;
        }
        else
        {
            var cleaned = ComposeHtmlHelper.StripHtmlTags(current);
            if (_sourceIsAuthoritative) _rawHtml = cleaned;
            else _body = cleaned;
        }
        _dirty = true;
        Invalidate();
    }

    private void HandleComposerKeyDown(MailienAwAuiHost host, KeyEvent e)
    {
        var ctrl = (e.Modifiers & KeyModifiers.Control) != 0 || (e.Modifiers & KeyModifiers.Meta) != 0;
        if (!ctrl)
            return;

        if (string.Equals(e.Key, "Enter", StringComparison.Ordinal))
        {
            e.PreventDefault();
            _ = SendAsync(host, skipWarnings: false);
        }
        else if (string.Equals(e.Key, "s", StringComparison.OrdinalIgnoreCase))
        {
            e.PreventDefault();
            _ = SaveDraftManualAsync(host);
        }
        else if (_htmlFormat && string.Equals(e.Key, "b", StringComparison.OrdinalIgnoreCase))
        {
            e.PreventDefault();
            ApplyWrap("<strong>", "</strong>", "bold text");
        }
        else if (_htmlFormat && string.Equals(e.Key, "i", StringComparison.OrdinalIgnoreCase))
        {
            e.PreventDefault();
            ApplyWrap("<em>", "</em>", "italic text");
        }
        else if (_htmlFormat && string.Equals(e.Key, "u", StringComparison.OrdinalIgnoreCase))
        {
            e.PreventDefault();
            ApplyWrap("<u>", "</u>", "underlined text");
        }
        else if (_htmlFormat && string.Equals(e.Key, "k", StringComparison.OrdinalIgnoreCase))
        {
            e.PreventDefault();
            ToggleSubBar(ToolbarSubBar.Link);
        }
    }

    private async Task PickAttachmentsAsync(MailienAwAuiHost host)
    {
        var provider = Root?.Platform?.Files;
        if (provider is null || !provider.IsSupported)
        {
            _showPathAttachBar = true;
            _statusHint = "Native file picker unavailable — paste a local file path below.";
            Invalidate();
            return;
        }

        try
        {
            var res = await provider.PickFilesAsync(new FilePickerOptions
            {
                Title = "Attach files",
                AllowMultiple = true
            }).ConfigureAwait(false);
            if (!res.IsOk || res.Value is null || res.Value.Count == 0)
                return;

            foreach (var file in res.Value)
            {
                await using var stream = await file.OpenReadAsync().ConfigureAwait(false);
                using var ms = new MemoryStream();
                await stream.CopyToAsync(ms).ConfigureAwait(false);
                var name = string.IsNullOrWhiteSpace(file.Name) ? Path.GetFileName(file.Path ?? "attachment") : file.Name;
                _attachments.Add(new UiComposeAttachment(
                    Filename: name,
                    MimeType: ComposeHtmlHelper.InferMimeType(name),
                    Content: ms.ToArray(),
                    IsInline: false,
                    LocalPath: file.Path));
            }
            _dirty = true;
            MailienAwAuiHost.PostToUi(Root, Invalidate);
        }
        catch (Exception ex)
        {
            MailienAwAuiHost.PostToUi(Root, () =>
            {
                _error = $"Could not attach file: {ex.Message}";
                Invalidate();
            });
        }
    }

    private async Task PickInlineImageAsync(MailienAwAuiHost host)
    {
        var provider = Root?.Platform?.Files;
        if (provider is null || !provider.IsSupported)
        {
            _showPathAttachBar = true;
            _statusHint = "Enter an https:// image URL or attach via file path.";
            Invalidate();
            return;
        }

        try
        {
            var imgType = new FilePickerFileType("Images");
            imgType.Patterns.Add("*.png");
            imgType.Patterns.Add("*.jpg");
            imgType.Patterns.Add("*.jpeg");
            imgType.Patterns.Add("*.gif");
            imgType.Patterns.Add("*.webp");
            var options = new FilePickerOptions
            {
                Title = "Insert inline image",
                AllowMultiple = false
            };
            options.FileTypes.Add(imgType);
            var res = await provider.PickFilesAsync(options).ConfigureAwait(false);
            if (!res.IsOk || res.Value is null || res.Value.Count == 0)
                return;

            var file = res.Value[0];
            await using var stream = await file.OpenReadAsync().ConfigureAwait(false);
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms).ConfigureAwait(false);
            var name = string.IsNullOrWhiteSpace(file.Name) ? Path.GetFileName(file.Path ?? "image.png") : file.Name;
            var cid = $"img-{Guid.NewGuid():N}@mailien";
            _attachments.Add(new UiComposeAttachment(
                Filename: name,
                MimeType: ComposeHtmlHelper.InferMimeType(name),
                Content: ms.ToArray(),
                IsInline: true,
                ContentId: cid,
                LocalPath: file.Path));
            _activeSubBar = ToolbarSubBar.None;
            MailienAwAuiHost.PostToUi(Root, () =>
            {
                InsertSnippet($"<img src=\"cid:{cid}\" alt=\"{WebUtility.HtmlEncode(name)}\" style=\"max-width:100%;height:auto;\" />");
            });
        }
        catch (Exception ex)
        {
            MailienAwAuiHost.PostToUi(Root, () =>
            {
                _error = $"Could not insert image: {ex.Message}";
                Invalidate();
            });
        }
    }

    private void AttachFromPath(string rawPath, bool inline)
    {
        var path = (rawPath ?? string.Empty).Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            _error = $"File not found: {path}";
            Invalidate();
            return;
        }

        try
        {
            var bytes = File.ReadAllBytes(path);
            var name = Path.GetFileName(path);
            var cid = inline ? $"img-{Guid.NewGuid():N}@mailien" : null;
            _attachments.Add(new UiComposeAttachment(
                Filename: name,
                MimeType: ComposeHtmlHelper.InferMimeType(name),
                Content: bytes,
                IsInline: inline,
                ContentId: cid,
                LocalPath: path));
            _pathAttachInput = string.Empty;
            _showPathAttachBar = false;
            _dirty = true;
            _error = null;
            Invalidate();
        }
        catch (Exception ex)
        {
            _error = $"Could not read file: {ex.Message}";
            Invalidate();
        }
    }

    private async Task RefreshDraftsAsync(MailienAwAuiHost host)
    {
        try
        {
            _drafts = await host.Data.GetDraftsAsync().ConfigureAwait(false);
            MailienAwAuiHost.PostToUi(Root, Invalidate);
        }
        catch
        {
            // Keep UI responsive.
        }
    }

    private async Task LoadDraftIntoComposerAsync(MailienAwAuiHost host, string draftId)
    {
        var draft = await host.Data.GetDraftAsync(draftId).ConfigureAwait(false);
        if (draft is null)
            return;

        MailienAwAuiHost.PostToUi(Root, () =>
        {
            ResetComposerFields();
            ApplyComposeRequest(new UiComposeRequest(
                Kind: "draft",
                AccountId: draft.AccountId,
                IdentityId: draft.IdentityId,
                FromEmail: draft.FromEmail,
                To: draft.To,
                Cc: draft.Cc,
                Bcc: draft.Bcc,
                ReplyTo: draft.ReplyTo,
                Subject: draft.Subject,
                BodyText: draft.BodyText,
                BodyHtml: draft.BodyHtml,
                ReplyToThreadId: draft.ReplyToThreadId,
                ReplyToMessageId: draft.ReplyToMessageId,
                References: draft.References,
                DraftId: draft.DraftId));
            if (draft.Attachments is { Count: > 0 })
                _attachments.AddRange(draft.Attachments);
            SelectBestIdentity();
            _showDraftsPanel = false;
            Invalidate();
        });
    }

    private async Task DeleteDraftFromPanelAsync(MailienAwAuiHost host, string draftId)
    {
        await host.Data.DeleteDraftAsync(draftId).ConfigureAwait(false);
        if (string.Equals(_draftId, draftId, StringComparison.Ordinal))
            _draftId = null;
        await RefreshDraftsAsync(host).ConfigureAwait(false);
    }

    private async Task SaveDraftManualAsync(MailienAwAuiHost host)
    {
        CommitAllPendingRecipientInputs();
        _savingDraft = true;
        _error = null;
        Invalidate();
        try
        {
            var draft = BuildComposeDraft();
            _draftId = await host.Data.SaveDraftAsync(draft).ConfigureAwait(false);
            _dirty = false;
            _drafts = await host.Data.GetDraftsAsync().ConfigureAwait(false);
            _statusHint = $"Draft saved at {DateTimeOffset.Now:t}";
            MailienAwAuiHost.PostToUi(Root, () =>
                host.ShowToast("Draft saved", string.IsNullOrWhiteSpace(draft.Subject) ? "(No subject)" : draft.Subject, ToastVariant.Info));
        }
        catch (Exception ex)
        {
            _error = $"Could not save draft: {ex.Message}";
        }
        finally
        {
            _savingDraft = false;
            MailienAwAuiHost.PostToUi(Root, Invalidate);
        }
    }

    private async Task DiscardAsync(MailienAwAuiHost host)
    {
        if (!string.IsNullOrWhiteSpace(_draftId))
        {
            try
            {
                await host.Data.DeleteDraftAsync(_draftId!).ConfigureAwait(false);
            }
            catch
            {
                // Still clear UI state.
            }
        }

        MailienAwAuiHost.PostToUi(Root, () =>
        {
            ResetComposerFields();
            SelectBestIdentity();
            if (OnRequestClose is not null)
                OnRequestClose();
            else
                Invalidate();
        });
    }

    private async Task SendAsync(MailienAwAuiHost host, bool skipWarnings)
    {
        if (_sending)
            return;

        CommitAllPendingRecipientInputs();
        _error = null;
        _softWarning = null;

        var allRecipients = _toChips.Concat(_ccChips).Concat(_bccChips).ToList();
        if (allRecipients.Count == 0)
        {
            _error = "Enter at least one recipient in To, Cc, or Bcc.";
            Invalidate();
            return;
        }

        var invalid = allRecipients.Where(a => !ComposeHtmlHelper.IsValidEmail(a.Email)).ToList();
        if (invalid.Count > 0)
        {
            _error = $"Invalid email address: {string.Join(", ", invalid.Select(i => i.Formatted))}";
            Invalidate();
            return;
        }

        if (!string.IsNullOrWhiteSpace(_replyTo) && !ComposeHtmlHelper.IsValidEmail(ComposeHtmlHelper.ParseSingleAddress(_replyTo).Email))
        {
            _error = $"Invalid Reply-To address: {_replyTo}";
            Invalidate();
            return;
        }

        var draft = BuildComposeDraft();
        if (!skipWarnings)
        {
            var warnings = new List<string>();
            if (string.IsNullOrWhiteSpace(draft.Subject))
                warnings.Add("Subject is empty.");
            if (ComposeHtmlHelper.DetectMissingAttachmentHint(draft.Subject, draft.BodyText, draft.Attachments?.Count ?? 0))
                warnings.Add("Your message mentions an attachment, but no file is attached.");
            if (warnings.Count > 0)
            {
                _softWarning = string.Join(" ", warnings);
                Invalidate();
                return;
            }
        }

        _sending = true;
        Invalidate();
        try
        {
            await host.Data.SendMessageAsync(draft).ConfigureAwait(false);
            MailienAwAuiHost.PostToUi(Root, () =>
            {
                _dirty = false;
                var sentSubject = string.IsNullOrWhiteSpace(draft.Subject) ? "(No subject)" : draft.Subject;
                ResetComposerFields();
                SelectBestIdentity();
                host.State.RaiseDataChanged();
                host.ShowToast("Message sent", sentSubject, ToastVariant.Success);
                if (OnRequestClose is not null)
                    OnRequestClose();
            });
        }
        catch (Exception ex)
        {
            _error = $"Send failed: {ex.Message}";
            MailienAwAuiHost.PostToUi(Root, () =>
                host.ShowToast("Send failed", ex.Message, ToastVariant.Error));
        }
        finally
        {
            _sending = false;
            MailienAwAuiHost.PostToUi(Root, Invalidate);
        }
    }
}
