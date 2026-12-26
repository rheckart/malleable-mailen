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
    bool expanded;
    EmailComposerView? composer;

    protected override Node Build()
    {
        var host = Use<MailienAwAuiHost>();
        string sizeClass = expanded ? "mln-aw-compose-dialog expanded" : "mln-aw-compose-dialog";

        var composer = new EmailComposerView
        {
            Key = "dialog-email-composer",
            ShowDialogControls = true,
            IsExpanded = expanded,
            OnToggleExpand = () =>
            {
                expanded = !expanded;
                Invalidate();
            },
            OnRequestClose = () => host.State.ToggleCompose(false),
            OnInstanceReady = c => this.composer = c
        };

        return new Dialog
        {
            Open = true,
            OpenChanged = open =>
            {
                if (!open)
                {
                    if (this.composer is not null)
                        this.composer.HandleHostCloseRequest(host);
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
                        if (this.composer is not null && this.composer.TryDismissTransientUi())
                        {
                            ev.PreventDefault();
                            return;
                        }
                        if (this.composer is not null)
                        {
                            ev.PreventDefault();
                            this.composer.HandleHostCloseRequest(host);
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
    enum ComposerViewMode
    {
        Split,
        Compose,
        HtmlSource,
        Preview
    }

    enum RecipientField
    {
        None,
        To,
        Cc,
        Bcc
    }

    internal enum ToolbarSubBar
    {
        None,
        Colors,
        Link,
        Image,
        Table,
        Button
    }

    sealed record ContactSuggestion(
        string Key,
        string Label,
        string SubLabel,
        bool IsGroup,
        IReadOnlyList<EmailAddress> Addresses,
        string? OrgOrGroup);

    const long MaxAttachmentWarningBytes = 25L * 1024 * 1024;

    static readonly (string Label, string Css)[] FontFamilies =
    [
        ("Sans", ComposeHtmlHelper.DefaultFontFamily),
        ("Serif", "Georgia, 'Times New Roman', serif"),
        ("Arial", "Arial, Helvetica, sans-serif"),
        ("Mono", "ui-monospace, SFMono-Regular, Menlo, Monaco, Consolas, monospace")
    ];

    static readonly string[] FontSizes = ["12px", "14px", "16px", "20px", "24px"];

    static readonly string[] ColorSwatches =
    [
        "#111827", "#374151", "#dc2626", "#ea580c", "#ca8a04",
        "#16a34a", "#2563eb", "#7c3aed", "#db2777", "#ffffff"
    ];

    static readonly string[] HighlightSwatches =
    [
        "#fef08a", "#bbf7d0", "#bfdbfe", "#fbcfe8", "#fed7aa", "#e5e7eb"
    ];

    MailienAwAuiHost? host;
    readonly HtmlEmailSanitizer sanitizer = new();
    bool loaded;
    int lastComposeRevision = -1;
    bool sending;
    bool savingDraft;
    bool dirty;
    bool unmounted;

    // Identities & Drafts & Contacts
    IReadOnlyList<UiSendIdentity> identities = [];
    string selectedIdentityKey = string.Empty;
    string? pendingAccountId;
    string? pendingFromEmail;
    IReadOnlyList<UiContactView> contacts = [];
    IReadOnlyList<UiDraftSummary> drafts = [];

    // Envelope fields
    string? draftId;
    string? replyToThreadId;
    string? replyToMessageId;
    string? references;
    readonly List<EmailAddress> toChips = [];
    readonly List<EmailAddress> ccChips = [];
    readonly List<EmailAddress> bccChips = [];
    string toInput = string.Empty;
    string ccInput = string.Empty;
    string bccInput = string.Empty;
    string replyTo = string.Empty;
    bool showBcc;
    bool showReplyTo;
    string subject = string.Empty;

    // Contacts autocomplete / browser
    RecipientField activeRecipientField = RecipientField.None;
    int highlightedSuggestionIndex;
    bool showContactsBrowser;
    string contactsFilter = string.Empty;
    bool showDraftsPanel;

    // Body / HTML / Preview state
    bool htmlFormat = true;
    ComposerViewMode viewMode = ComposerViewMode.Split;
    string body = string.Empty;
    string rawHtml = string.Empty;
    bool sourceIsAuthoritative;
    string fontFamily = ComposeHtmlHelper.DefaultFontFamily;
    string fontSize = ComposeHtmlHelper.DefaultFontSize;
    bool useStarlingPreview;
    bool paperPreview = true;
    readonly Ref<Element> bodyRef = new();
    int lastSelStart;
    int lastSelEnd;
    readonly Stack<string> undoStack = new();
    readonly Stack<string> redoStack = new();

    // Formatting sub-bars
    internal ToolbarSubBar ActiveSubBar { get; set; } = ToolbarSubBar.None;
    string customHexColor = "#2563eb";
    string linkText = string.Empty;
    string linkUrl = "https://";
    string imageUrl = "https://";
    string imageAlt = string.Empty;
    string imageWidth = string.Empty;
    int tableRows = 3;
    int tableCols = 3;
    bool tableIncludeHeader = true;
    string ctaLabel = "View Details";
    string ctaUrl = "https://";
    string ctaColor = "#2563eb";

    // Attachments
    readonly List<UiComposeAttachment> attachments = [];
    bool showPathAttachBar;
    string pathAttachInput = string.Empty;

    // Feedback & Validation
    string? error;
    string? softWarning;
    string? statusHint;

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
        host = Use<MailienAwAuiHost>();
        OnInstanceReady?.Invoke(this);
        host.State.Changed += OnStateChanged;

        if (CompactMode)
            viewMode = ComposerViewMode.Compose;

        if (!loaded)
        {
            loaded = true;
            lastComposeRevision = host.State.ComposeRequestRevision;
            if (!CompactMode && host.State.ActiveComposeRequest is { } req)
                ApplyComposeRequest(req);
            else if (!string.IsNullOrWhiteSpace(InitialTemplate))
                body = InitialTemplate!;

            _ = LoadInitialDataAsync(host);
        }
    }

    protected override void OnUnmount()
    {
        unmounted = true;
        host?.State.Changed -= OnStateChanged;
    }

    void OnStateChanged() => MailienAwAuiHost.PostToUi(Root, () =>
                                  {
                                      if (unmounted || host is null || CompactMode)
                                          return;

                                      if (host.State.ComposeRequestRevision != lastComposeRevision)
                                      {
                                          lastComposeRevision = host.State.ComposeRequestRevision;
                                          ResetComposerFields();
                                          if (host.State.ActiveComposeRequest is { } req)
                                              ApplyComposeRequest(req);
                                          SelectBestIdentity();
                                          Invalidate();
                                      }
                                  });

    async Task LoadInitialDataAsync(MailienAwAuiHost host)
    {
        try
        {
            var identitiesTask = host.Data.GetSendIdentitiesAsync();
            var contactsTask = host.Data.GetContactsAsync();
            var draftsTask = host.Data.GetDraftsAsync();
            await Task.WhenAll(identitiesTask, contactsTask, draftsTask).ConfigureAwait(false);

            identities = identitiesTask.Result;
            contacts = contactsTask.Result;
            drafts = draftsTask.Result;

            MailienAwAuiHost.PostToUi(Root, () =>
            {
                if (unmounted)
                    return;
                SelectBestIdentity();
                Invalidate();
            });
        }
        catch (Exception ex)
        {
            MailienAwAuiHost.PostToUi(Root, () =>
            {
                if (unmounted)
                    return;
                error = $"Failed to load composer data: {ex.Message}";
                Invalidate();
            });
        }
    }

    void SelectBestIdentity()
    {
        if (identities.Count == 0)
        {
            selectedIdentityKey = string.Empty;
            return;
        }

        if (!string.IsNullOrWhiteSpace(pendingFromEmail))
        {
            var byEmail = identities.FirstOrDefault(i => string.Equals(i.Email, pendingFromEmail, StringComparison.OrdinalIgnoreCase));
            if (byEmail is not null)
            {
                selectedIdentityKey = byEmail.Key;
                return;
            }
        }

        if (!string.IsNullOrWhiteSpace(pendingAccountId))
        {
            var byAcct = identities.FirstOrDefault(i => string.Equals(i.AccountId, pendingAccountId, StringComparison.Ordinal) && i.IsDefault)
                         ?? identities.FirstOrDefault(i => string.Equals(i.AccountId, pendingAccountId, StringComparison.Ordinal));
            if (byAcct is not null)
            {
                selectedIdentityKey = byAcct.Key;
                return;
            }
        }

        if (string.IsNullOrWhiteSpace(selectedIdentityKey) || !identities.Any(i => string.Equals(i.Key, selectedIdentityKey, StringComparison.Ordinal)))
        {
            selectedIdentityKey = identities.FirstOrDefault(i => i.IsDefault)?.Key ?? identities[0].Key;
        }
    }

    UiSendIdentity? SelectedIdentity =>
        identities.FirstOrDefault(i => string.Equals(i.Key, selectedIdentityKey, StringComparison.Ordinal))
        ?? (identities.Count > 0 ? identities[0] : null);

    public bool TryDismissTransientUi()
    {
        if (ActiveSubBar != ToolbarSubBar.None)
        {
            ActiveSubBar = ToolbarSubBar.None;
            Invalidate();
            return true;
        }
        if (activeRecipientField != RecipientField.None)
        {
            activeRecipientField = RecipientField.None;
            Invalidate();
            return true;
        }
        if (showContactsBrowser)
        {
            showContactsBrowser = false;
            Invalidate();
            return true;
        }
        if (showDraftsPanel)
        {
            showDraftsPanel = false;
            Invalidate();
            return true;
        }
        return false;
    }

    public void HandleHostCloseRequest(MailienAwAuiHost host)
    {
        if (dirty && !sending && identities.Count > 0)
        {
            _ = AutoSaveAndCloseAsync(host);
            return;
        }
        OnRequestClose?.Invoke();
    }

    async Task AutoSaveAndCloseAsync(MailienAwAuiHost host)
    {
        try
        {
            CommitAllPendingRecipientInputs();
            var draft = BuildComposeDraft();
            _ = await host.Data.SaveDraftAsync(draft).ConfigureAwait(false);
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

    void ApplyComposeRequest(UiComposeRequest req)
    {
        ModeTitle = string.IsNullOrWhiteSpace(req.Kind) ? "new" : req.Kind;
        draftId = req.DraftId;
        pendingAccountId = req.AccountId;
        pendingFromEmail = req.FromEmail;
        replyToThreadId = req.ReplyToThreadId;
        replyToMessageId = req.ReplyToMessageId;
        references = req.References;

        if (!string.IsNullOrWhiteSpace(req.To))
            AddAddressesToList(toChips, ComposeHtmlHelper.ParseAddressList(req.To));
        if (!string.IsNullOrWhiteSpace(req.Cc))
            AddAddressesToList(ccChips, ComposeHtmlHelper.ParseAddressList(req.Cc));
        if (!string.IsNullOrWhiteSpace(req.Bcc))
        {
            AddAddressesToList(bccChips, ComposeHtmlHelper.ParseAddressList(req.Bcc));
            showBcc = true;
        }
        if (!string.IsNullOrWhiteSpace(req.ReplyTo))
        {
            replyTo = req.ReplyTo;
            showReplyTo = true;
        }

        subject = req.Subject ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(req.BodyHtml))
        {
            htmlFormat = true;
            rawHtml = req.BodyHtml;
            body = req.BodyHtml;
            sourceIsAuthoritative = ComposeHtmlHelper.IsFullHtmlDocument(req.BodyHtml);
        }
        else if (!string.IsNullOrWhiteSpace(req.BodyText))
        {
            body = req.BodyText;
            rawHtml = string.Empty;
            sourceIsAuthoritative = false;
        }

        dirty = false;
    }

    void ResetComposerFields()
    {
        ModeTitle = "new";
        draftId = null;
        pendingAccountId = null;
        pendingFromEmail = null;
        replyToThreadId = null;
        replyToMessageId = null;
        references = null;
        toChips.Clear();
        ccChips.Clear();
        bccChips.Clear();
        toInput = string.Empty;
        ccInput = string.Empty;
        bccInput = string.Empty;
        replyTo = string.Empty;
        showBcc = false;
        showReplyTo = false;
        subject = string.Empty;
        body = string.Empty;
        rawHtml = string.Empty;
        sourceIsAuthoritative = false;
        attachments.Clear();
        activeRecipientField = RecipientField.None;
        ActiveSubBar = ToolbarSubBar.None;
        showContactsBrowser = false;
        showDraftsPanel = false;
        showPathAttachBar = false;
        pathAttachInput = string.Empty;
        error = null;
        softWarning = null;
        statusHint = null;
        dirty = false;
        undoStack.Clear();
        redoStack.Clear();
    }

    string ModeTitle { get => field switch
    {
        "reply" => "Reply",
        "reply_all" => "Reply All",
        "forward" => "Forward Message",
        "draft" => "Edit Draft",
        _ => "New Message"
    }; set; } = "new";

    string EffectivePreviewHtml()
    {
        if (!htmlFormat)
        {
            string encoded = WebUtility.HtmlEncode(body)
                .Replace("\r\n", "<br />", StringComparison.Ordinal)
                .Replace("\n", "<br />", StringComparison.Ordinal);
            return $"<div style=\"font-family:monospace;white-space:pre-wrap;\">{encoded}</div>";
        }

        string html = sourceIsAuthoritative
            ? rawHtml
            : ComposeHtmlHelper.BuildEmailHtml(body, fontFamily, fontSize);

        return ComposeHtmlHelper.ResolveInlineCidImagesForPreview(html, attachments);
    }

    (string? BodyHtml, string BodyText) BuildFinalBody()
    {
        if (!htmlFormat)
            return (null, body);

        string html = sourceIsAuthoritative
            ? rawHtml
            : ComposeHtmlHelper.BuildEmailHtml(body, fontFamily, fontSize);

        if (string.IsNullOrWhiteSpace(html))
            return (null, string.Empty);

        string plain = ComposeHtmlHelper.HtmlToPlainText(html);
        return (html, plain);
    }

    UiComposeDraft BuildComposeDraft()
    {
        var identity = SelectedIdentity;
        var (bodyHtml, bodyText) = BuildFinalBody();
        return new UiComposeDraft(
            To: ComposeHtmlHelper.FormatAddressList(toChips),
            Cc: ComposeHtmlHelper.FormatAddressList(ccChips),
            Bcc: ComposeHtmlHelper.FormatAddressList(bccChips),
            Subject: subject.Trim(),
            BodyText: bodyText,
            ReplyToThreadId: replyToThreadId,
            ReplyToMessageId: replyToMessageId,
            Mode: CompactMode ? "inline" : "dialog",
            AccountId: identity?.AccountId,
            IdentityId: identity?.IdentityId,
            FromEmail: identity?.Email,
            FromName: identity?.DisplayName,
            ReplyTo: string.IsNullOrWhiteSpace(replyTo) ? identity?.ReplyTo : replyTo.Trim(),
            BodyHtml: bodyHtml,
            References: references,
            Attachments: [.. attachments],
            DraftId: draftId);
    }

    protected override Node Build()
    {
        var host = this.host ??= Use<MailienAwAuiHost>();

        var rootChildren = new List<Node>
        {
            BuildTopHeader(host)
        };

        if (showDraftsPanel)
            rootChildren.Add(BuildDraftsPanel(host));

        if (showContactsBrowser)
            rootChildren.Add(BuildContactsBrowserPanel());

        rootChildren.Add(BuildEnvelopeFields(host));
        rootChildren.Add(BuildToolbarRow());

        if (ActiveSubBar != ToolbarSubBar.None && htmlFormat && viewMode != ComposerViewMode.Preview)
            rootChildren.Add(BuildActiveSubBar());

        rootChildren.Add(BuildEditorAndPreviewArea(host));
        rootChildren.Add(BuildAttachmentsStrip());

        if (!string.IsNullOrWhiteSpace(error))
            rootChildren.Add(UiHelpers.Box("mln-aw-error-box", new UIText(error)));

        if (!string.IsNullOrWhiteSpace(softWarning))
        {
            rootChildren.Add(UiHelpers.Box("mln-aw-banner-warn",
                UiHelpers.Label(softWarning),
                UiHelpers.Box("mln-aw-row",
                    UiHelpers.Btn("Send Anyway", () => _ = SendAsync(host, skipWarnings: true), ButtonVariant.Default, ButtonSize.Xs, disabled: sending),
                    UiHelpers.Btn("Dismiss", () => { softWarning = null; Invalidate(); }, ButtonVariant.Ghost, ButtonSize.Xs))));
        }

        rootChildren.Add(BuildFooter(host));

        return new Div
        {
            Class = CompactMode ? "mln-aw-compose-root compact" : "mln-aw-compose-root",
            OnKeyDown = e => HandleComposerKeyDown(host, e),
            Children = [.. rootChildren]
        };
    }

    Div BuildTopHeader(MailienAwAuiHost host)
    {
        var rightBtns = new List<Node>
        {
            UiHelpers.Btn(
                drafts.Count > 0 ? $"Drafts ({drafts.Count})" : "Drafts",
                () =>
                {
                    showDraftsPanel = !showDraftsPanel;
                    if (showDraftsPanel)
                    {
                        showContactsBrowser = false;
                        _ = RefreshDraftsAsync(host);
                    }
                    Invalidate();
                },
                showDraftsPanel ? ButtonVariant.Secondary : ButtonVariant.Outline,
                ButtonSize.Xs),
            UiHelpers.Btn(
                "Contacts",
                () =>
                {
                    showContactsBrowser = !showContactsBrowser;
                    if (showContactsBrowser)
                        showDraftsPanel = false;
                    Invalidate();
                },
                showContactsBrowser ? ButtonVariant.Secondary : ButtonVariant.Outline,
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
                draftId is not null ? UiHelpers.Chip("Draft", BadgeVariant.Secondary) : UiHelpers.Box()),
            UiHelpers.Box("mln-aw-row", rightBtns));
    }

    Div BuildEnvelopeFields(MailienAwAuiHost host)
    {
        var rows = new List<Node>();

        // From row
        var fromControl = identities.Count == 0
            ? (Node)UiHelpers.Box("mln-aw-row",
                UiHelpers.Label("No accounts configured.", "mln-aw-muted"),
                UiHelpers.Btn("Add Account", () => host.State.OpenSettings("accounts"), ButtonVariant.Outline, ButtonSize.Xs))
            : new Select
            {
                Key = "compose-from-select",
                Value = selectedIdentityKey,
                ValueChanged = val =>
                {
                    if (!string.IsNullOrWhiteSpace(val))
                    {
                        selectedIdentityKey = val;
                        dirty = true;
                        Invalidate();
                    }
                },
                Children =
                [
                    new SelectTrigger { Class = "flex-1 min-w-0", Children = [new SelectValue { Placeholder = "Select sender address" }] },
                    new SelectContent
                    {
                        Children = [.. identities.Select(id =>
                        {
                            string label = identities.Select(x => x.AccountId).Distinct(StringComparer.Ordinal).Count() > 1
                                ? $"{id.Formatted} · {id.Provider}"
                                : id.Formatted;
                            return (Node)new SelectItem
                            {
                                Value = id.Key,
                                TextValue = id.Formatted,
                                Children = [new UIText(label)]
                            };
                        })]
                    }
                ]
            };

        var fromToggles = new List<Node>
        {
            UiHelpers.Btn(showBcc ? "Hide Bcc" : "+ Bcc", () => { showBcc = !showBcc; Invalidate(); }, ButtonVariant.Ghost, ButtonSize.Xs),
            UiHelpers.Btn(showReplyTo ? "Hide Reply-To" : "+ Reply-To", () => { showReplyTo = !showReplyTo; Invalidate(); }, ButtonVariant.Ghost, ButtonSize.Xs)
        };

        rows.Add(UiHelpers.Box("mln-aw-compose-field-row",
            UiHelpers.Label("From", "mln-aw-compose-field-label"),
            new Div { Class = "flex-1 min-w-0 flex flex-row items-center gap-2", Children = [with([fromControl])] },
            UiHelpers.Box("mln-aw-row", fromToggles)));

        // To row
        rows.Add(BuildRecipientRow(RecipientField.To, "To", toChips, toInput, "Add recipient or search contacts...",
            v => UpdateRecipientInput(RecipientField.To, v)));

        // Cc row
        rows.Add(BuildRecipientRow(RecipientField.Cc, "Cc", ccChips, ccInput, "Add Cc or search contacts...",
            v => UpdateRecipientInput(RecipientField.Cc, v)));

        // Bcc row (toggleable)
        if (showBcc || bccChips.Count > 0)
        {
            rows.Add(BuildRecipientRow(RecipientField.Bcc, "Bcc", bccChips, bccInput, "Add Bcc or search contacts...",
                v => UpdateRecipientInput(RecipientField.Bcc, v)));
        }

        // Reply-To row (toggleable)
        if (showReplyTo || !string.IsNullOrWhiteSpace(replyTo))
        {
            rows.Add(UiHelpers.Box("mln-aw-compose-field-row",
                UiHelpers.Label("Reply-To", "mln-aw-compose-field-label"),
                new Input
                {
                    Key = "compose-replyto-input",
                    Class = "flex-1 min-w-0",
                    Value = replyTo,
                    ValueChanged = v => { replyTo = v; dirty = true; },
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
                Value = subject,
                ValueChanged = v =>
                {
                    subject = v;
                    dirty = true;
                    softWarning = null;
                },
                Placeholder = "Subject"
            }));

        return UiHelpers.Box("mln-aw-compose-fields", rows);
    }

    Div BuildRecipientRow(
        RecipientField field,
        string label,
        List<EmailAddress> chips,
        string inputValue,
        string placeholder,
        Action<string> onInputChanged)
    {
        var boxItems = new List<Node>();
        for (int i = 0; i < chips.Count; i++)
        {
            var addr = chips[i];
            int idx = i;
            bool isValid = ComposeHtmlHelper.IsValidEmail(addr.Email);
            boxItems.Add(new Div
            {
                Class = isValid ? "mln-aw-recipient-chip" : "mln-aw-recipient-chip invalid",
                Children = [with([
                    new UIText(addr.Formatted),
                    new AwAUI.UI.Button
                    {
                        Class = "mln-aw-recipient-remove",
                        OnClick = _ =>
                        {
                            if (idx >= 0 && idx < chips.Count)
                            {
                                chips.RemoveAt(idx);
                                dirty = true;
                                error = null;
                                Invalidate();
                            }
                        },
                        Children = [new UIText("×")]
                    }
                ])]
            });
        }

        string inputKey = $"compose-recipient-{field.ToString().ToLowerInvariant()}";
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
                    if (activeRecipientField != field)
                    {
                        activeRecipientField = field;
                        highlightedSuggestionIndex = 0;
                        Invalidate();
                    }
                },
                OnKeyDown = e => HandleRecipientKeyDown(field, e),
                Children = [.. boxItems]
            }
        };

        if (activeRecipientField == field)
        {
            var suggestions = BuildContactSuggestions(inputValue, chips);
            if (suggestions.Count > 0)
            {
                var optionNodes = new List<Node>(suggestions.Count);
                for (int i = 0; i < suggestions.Count; i++)
                {
                    var s = suggestions[i];
                    bool highlighted = i == highlightedSuggestionIndex;
                    var captured = s;
                    var meta = new List<Node>
                    {
                        UiHelpers.Label(captured.Label, "mln-aw-thread-sender"),
                        UiHelpers.Label(captured.SubLabel, "mln-aw-muted")
                    };
                    var rightBadge = !string.IsNullOrWhiteSpace(captured.OrgOrGroup)
                        ? (Node)UiHelpers.Chip(captured.OrgOrGroup, captured.IsGroup ? BadgeVariant.Default : BadgeVariant.Outline)
                        : UiHelpers.Box();

                    optionNodes.Add(new Div
                    {
                        Key = $"{field}-sug-{captured.Key}",
                        Class = highlighted ? "mln-aw-contact-option active" : "mln-aw-contact-option",
                        OnClick = _ => ApplyContactSuggestion(field, captured),
                        Children = [with([
                            UiHelpers.Box("mln-aw-col", meta),
                            rightBadge
                        ])]
                    });
                }

                fieldWrap.Add(UiHelpers.Box("mln-aw-contact-dropdown", optionNodes));
            }
        }

        return UiHelpers.Box("mln-aw-compose-field-row",
            UiHelpers.Label(label, "mln-aw-compose-field-label"),
            new Div { Class = "flex-1 min-w-0 flex flex-col gap-1", Children = [.. fieldWrap] });
    }

    void UpdateRecipientInput(RecipientField field, string value)
    {
        value ??= string.Empty;
        activeRecipientField = field;
        highlightedSuggestionIndex = 0;
        error = null;

        // Auto-commit comma/semicolon/newline separated lists (covers typing ',' and pasting lists!).
        if (value.Contains(',', StringComparison.Ordinal)
            || value.Contains(';', StringComparison.Ordinal)
            || value.Contains('\n', StringComparison.Ordinal))
        {
            int lastSep = Math.Max(value.LastIndexOf(','), Math.Max(value.LastIndexOf(';'), value.LastIndexOf('\n')));
            string toCommit = value[..lastSep];
            string remainder = value[(lastSep + 1)..].TrimStart();
            var parsed = ComposeHtmlHelper.ParseAddressList(toCommit);
            if (parsed.Count > 0)
            {
                AddAddressesToList(GetRecipientList(field), parsed);
                dirty = true;
            }
            SetRecipientInputRaw(field, remainder);
            Invalidate();
            return;
        }

        SetRecipientInputRaw(field, value);
        Invalidate();
    }

    void HandleRecipientKeyDown(RecipientField field, KeyEvent e)
    {
        if (string.Equals(e.Key, "ArrowDown", StringComparison.Ordinal))
        {
            int count = BuildContactSuggestions(GetRecipientInputRaw(field), GetRecipientList(field)).Count;
            if (count > 0)
            {
                highlightedSuggestionIndex = (highlightedSuggestionIndex + 1) % count;
                e.PreventDefault();
                Invalidate();
            }
        }
        else if (string.Equals(e.Key, "ArrowUp", StringComparison.Ordinal))
        {
            int count = BuildContactSuggestions(GetRecipientInputRaw(field), GetRecipientList(field)).Count;
            if (count > 0)
            {
                highlightedSuggestionIndex = (highlightedSuggestionIndex - 1 + count) % count;
                e.PreventDefault();
                Invalidate();
            }
        }
        else if (string.Equals(e.Key, "Tab", StringComparison.Ordinal))
        {
            string raw = GetRecipientInputRaw(field);
            if (!string.IsNullOrWhiteSpace(raw))
                CommitRecipientOrHighlighted(field);
            else
                activeRecipientField = RecipientField.None;
        }
        else if (string.Equals(e.Key, "Backspace", StringComparison.Ordinal))
        {
            string raw = GetRecipientInputRaw(field);
            var list = GetRecipientList(field);
            if (string.IsNullOrEmpty(raw) && list.Count > 0)
            {
                list.RemoveAt(list.Count - 1);
                dirty = true;
                Invalidate();
            }
        }
        else if (string.Equals(e.Key, "Escape", StringComparison.Ordinal) && activeRecipientField == field)
        {
            activeRecipientField = RecipientField.None;
            e.PreventDefault();
            Invalidate();
        }
    }

    void CommitRecipientOrHighlighted(RecipientField field)
    {
        string raw = GetRecipientInputRaw(field).Trim();
        if (string.IsNullOrWhiteSpace(raw))
            return;

        var list = GetRecipientList(field);
        var suggestions = BuildContactSuggestions(raw, list);
        if (suggestions.Count > 0 && highlightedSuggestionIndex >= 0 && highlightedSuggestionIndex < suggestions.Count
            && !ComposeHtmlHelper.IsValidEmail(ComposeHtmlHelper.ParseSingleAddress(raw).Email))
        {
            ApplyContactSuggestion(field, suggestions[highlightedSuggestionIndex]);
            return;
        }

        var parsed = ComposeHtmlHelper.ParseAddressList(raw);
        if (parsed.Count > 0)
        {
            AddAddressesToList(list, parsed);
            dirty = true;
        }
        SetRecipientInputRaw(field, string.Empty);
        activeRecipientField = RecipientField.None;
        highlightedSuggestionIndex = 0;
        Invalidate();
    }

    void CommitAllPendingRecipientInputs()
    {
        foreach (var field in new[] { RecipientField.To, RecipientField.Cc, RecipientField.Bcc })
        {
            string raw = GetRecipientInputRaw(field).Trim();
            if (!string.IsNullOrWhiteSpace(raw))
            {
                AddAddressesToList(GetRecipientList(field), ComposeHtmlHelper.ParseAddressList(raw));
                SetRecipientInputRaw(field, string.Empty);
            }
        }
    }

    void ApplyContactSuggestion(RecipientField field, ContactSuggestion suggestion)
    {
        AddAddressesToList(GetRecipientList(field), suggestion.Addresses);
        SetRecipientInputRaw(field, string.Empty);
        activeRecipientField = RecipientField.None;
        highlightedSuggestionIndex = 0;
        dirty = true;
        error = null;
        Invalidate();
    }

    List<ContactSuggestion> BuildContactSuggestions(string query, IReadOnlyList<EmailAddress> existing)
    {
        string q = (query ?? string.Empty).Trim();
        var existingEmails = new HashSet<string>(existing.Select(e => e.Email), StringComparer.OrdinalIgnoreCase);
        var suggestions = new List<ContactSuggestion>();

        // 1. Group suggestions when query matches a group name.
        if (q.Length >= 1)
        {
            var groups = new Dictionary<string, List<EmailAddress>>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in contacts)
            {
                string? primary = c.Emails.Count > 0 ? c.Emails[0] : null;
                if (string.IsNullOrWhiteSpace(primary))
                    continue;
                foreach (string g in c.Groups)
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
        foreach (var c in contacts)
        {
            foreach (string email in c.Emails)
            {
                if (string.IsNullOrWhiteSpace(email) || existingEmails.Contains(email))
                    continue;

                bool matches = q.Length == 0
                              || c.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase)
                              || email.Contains(q, StringComparison.OrdinalIgnoreCase)
                              || (c.Organization?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
                              || c.Groups.Any(g => g.Contains(q, StringComparison.OrdinalIgnoreCase));

                if (!matches)
                    continue;

                string? badge = !string.IsNullOrWhiteSpace(c.Organization)
                    ? c.Organization
                    : (c.Groups.Count > 0 ? c.Groups[0] : null);
                suggestions.Add(new ContactSuggestion(
                    Key: $"{c.Id}:{email}",
                    Label: string.IsNullOrWhiteSpace(c.DisplayName) ? email : c.DisplayName,
                    SubLabel: email,
                    IsGroup: false,
                    Addresses: [new EmailAddress(c.DisplayName, email)],
                    OrgOrGroup: badge));
            }
        }

        return [.. suggestions.Take(8)];
    }

    List<EmailAddress> GetRecipientList(RecipientField field) => field switch
    {
        RecipientField.To => toChips,
        RecipientField.Cc => ccChips,
        RecipientField.Bcc => bccChips,
        _ => toChips
    };

    string GetRecipientInputRaw(RecipientField field) => field switch
    {
        RecipientField.To => toInput,
        RecipientField.Cc => ccInput,
        RecipientField.Bcc => bccInput,
        _ => string.Empty
    };

    void SetRecipientInputRaw(RecipientField field, string value)
    {
        switch (field)
        {
            case RecipientField.To: toInput = value; break;
            case RecipientField.Cc: ccInput = value; break;
            case RecipientField.Bcc: bccInput = value; break;
            case RecipientField.None:
                break;
            default:
                break;
        }
    }

    static void AddAddressesToList(List<EmailAddress> target, IEnumerable<EmailAddress> incoming)
    {
        var seen = new HashSet<string>(target.Select(a => a.Email), StringComparer.OrdinalIgnoreCase);
        foreach (var addr in incoming)
        {
            string email = addr.Email.Trim();
            if (string.IsNullOrWhiteSpace(email))
                continue;
            if (seen.Add(email))
                target.Add(new EmailAddress(addr.Name.Trim(), email));
        }
    }

    Div BuildContactsBrowserPanel()
    {
        string filter = contactsFilter.Trim();
        var filtered = contacts.Where(c =>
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
                string email = c.Emails.Count > 0 ? c.Emails[0] : string.Empty;
                if (string.IsNullOrWhiteSpace(email))
                    continue;
                var addr = new EmailAddress(c.DisplayName, email);
                items.Add(UiHelpers.Box("mln-aw-thread-top",
                    UiHelpers.Box("mln-aw-col",
                        UiHelpers.Label(c.DisplayName, "mln-aw-thread-sender"),
                        UiHelpers.Label(email, "mln-aw-muted")),
                    UiHelpers.Box("mln-aw-row",
                        UiHelpers.Btn("+ To", () => { AddAddressesToList(toChips, [addr]); dirty = true; Invalidate(); }, ButtonVariant.Outline, ButtonSize.Xs),
                        UiHelpers.Btn("+ Cc", () => { AddAddressesToList(ccChips, [addr]); dirty = true; Invalidate(); }, ButtonVariant.Outline, ButtonSize.Xs),
                        UiHelpers.Btn("+ Bcc", () => { showBcc = true; AddAddressesToList(bccChips, [addr]); dirty = true; Invalidate(); }, ButtonVariant.Outline, ButtonSize.Xs))));
            }
        }

        return UiHelpers.Box("mln-aw-contact-browser",
            UiHelpers.Box("mln-aw-row",
                new Input
                {
                    Key = "compose-contacts-filter",
                    Class = "flex-1 min-w-0",
                    Value = contactsFilter,
                    ValueChanged = v => { contactsFilter = v; Invalidate(); },
                    Placeholder = "Filter contacts by name, email, or group..."
                },
                UiHelpers.Btn("Close", () => { showContactsBrowser = false; Invalidate(); }, ButtonVariant.Ghost, ButtonSize.Xs)),
            UiHelpers.Box("mln-aw-col", items));
    }

    Div BuildDraftsPanel(MailienAwAuiHost host)
    {
        var items = new List<Node>();
        if (drafts.Count == 0)
        {
            items.Add(UiHelpers.Label("No saved drafts.", "mln-aw-muted"));
        }
        else
        {
            foreach (var d in drafts)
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
                UiHelpers.Btn("Close", () => { showDraftsPanel = false; Invalidate(); }, ButtonVariant.Ghost, ButtonSize.Xs)),
            UiHelpers.Box("mln-aw-col", items));
    }

    Div BuildToolbarRow()
    {
        var topStrip = new List<Node>
        {
            UiHelpers.Btn("HTML", () =>
            {
                if (!htmlFormat)
                {
                    htmlFormat = true;
                    dirty = true;
                    Invalidate();
                }
            }, htmlFormat ? ButtonVariant.Secondary : ButtonVariant.Ghost, ButtonSize.Xs),
            UiHelpers.Btn("Plain Text", () =>
            {
                if (htmlFormat)
                {
                    body = ComposeHtmlHelper.HtmlToPlainText(sourceIsAuthoritative ? rawHtml : ComposeHtmlHelper.BuildEmailHtml(body, fontFamily, fontSize));
                    sourceIsAuthoritative = false;
                    htmlFormat = false;
                    viewMode = ComposerViewMode.Compose;
                    ActiveSubBar = ToolbarSubBar.None;
                    dirty = true;
                    Invalidate();
                }
            }, !htmlFormat ? ButtonVariant.Secondary : ButtonVariant.Ghost, ButtonSize.Xs)
        };

        if (htmlFormat)
        {
            topStrip.Add(UiHelpers.Label("|", "mln-aw-muted"));
            topStrip.Add(UiHelpers.Btn("Split", () => SwitchViewMode(ComposerViewMode.Split),
                viewMode == ComposerViewMode.Split ? ButtonVariant.Secondary : ButtonVariant.Ghost, ButtonSize.Xs));
            topStrip.Add(UiHelpers.Btn("Compose", () => SwitchViewMode(ComposerViewMode.Compose),
                viewMode == ComposerViewMode.Compose ? ButtonVariant.Secondary : ButtonVariant.Ghost, ButtonSize.Xs));
            topStrip.Add(UiHelpers.Btn("HTML Source", () => SwitchViewMode(ComposerViewMode.HtmlSource),
                viewMode == ComposerViewMode.HtmlSource ? ButtonVariant.Secondary : ButtonVariant.Ghost, ButtonSize.Xs));
            topStrip.Add(UiHelpers.Btn("Preview", () => SwitchViewMode(ComposerViewMode.Preview),
                viewMode == ComposerViewMode.Preview ? ButtonVariant.Secondary : ButtonVariant.Ghost, ButtonSize.Xs));
        }

        if (!htmlFormat || viewMode == ComposerViewMode.Preview)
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
            UiHelpers.Btn("Undo", UndoBody, ButtonVariant.Ghost, ButtonSize.Xs, disabled: undoStack.Count == 0),
            UiHelpers.Btn("Redo", RedoBody, ButtonVariant.Ghost, ButtonSize.Xs, disabled: redoStack.Count == 0)
        };

        var fontStrip = new List<Node> { UiHelpers.Label("Font:", "mln-aw-muted") };
        foreach (var (name, css) in FontFamilies)
        {
            string capturedCss = css;
            fontStrip.Add(UiHelpers.Btn(name, () =>
            {
                fontFamily = capturedCss;
                dirty = true;
                Invalidate();
            }, string.Equals(fontFamily, capturedCss, StringComparison.Ordinal) ? ButtonVariant.Secondary : ButtonVariant.Ghost, ButtonSize.Xs));
        }
        fontStrip.Add(UiHelpers.Label("Size:", "mln-aw-muted"));
        foreach (string sz in FontSizes)
        {
            string capturedSz = sz;
            fontStrip.Add(UiHelpers.Btn(sz, () =>
            {
                fontSize = capturedSz;
                dirty = true;
                Invalidate();
            }, string.Equals(fontSize, capturedSz, StringComparison.Ordinal) ? ButtonVariant.Secondary : ButtonVariant.Ghost, ButtonSize.Xs));
        }

        return UiHelpers.Box("mln-aw-col",
            UiHelpers.Box("mln-aw-compose-toolbar", topStrip.Concat(fontStrip)),
            UiHelpers.Box("mln-aw-compose-toolbar", fmt));
    }

    internal Div BuildActiveSubBar()
    {
        switch (ActiveSubBar)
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
                            ActiveSubBar = ToolbarSubBar.None;
                        }
                    }).ToList();

                    var bgSwatches = HighlightSwatches.Select(hex => (Node)new AwAUI.UI.Button
                    {
                        Class = "mln-aw-color-swatch",
                        Style = $"background-color:{hex};",
                        OnClick = _ =>
                        {
                            ApplyWrap($"<span style=\"background-color:{hex};padding:0 2px;\">", "</span>", "highlighted");
                            ActiveSubBar = ToolbarSubBar.None;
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
                                Value = customHexColor,
                                ValueChanged = v => customHexColor = v,
                                Placeholder = "#2563eb"
                            },
                            UiHelpers.Btn("Apply Text", () =>
                            {
                                string safe = ComposeHtmlHelper.SanitizeCssColor(customHexColor, "#2563eb");
                                ApplyWrap($"<span style=\"color:{safe};\">", "</span>", "colored text");
                                ActiveSubBar = ToolbarSubBar.None;
                            }, ButtonVariant.Outline, ButtonSize.Xs),
                            UiHelpers.Btn("Done", () => { ActiveSubBar = ToolbarSubBar.None; Invalidate(); }, ButtonVariant.Ghost, ButtonSize.Xs)));
                }

            case ToolbarSubBar.Link:
                return UiHelpers.Box("mln-aw-compose-subbar",
                    UiHelpers.Box("mln-aw-row",
                        new Input { Key = "compose-link-text", Class = "flex-1 min-w-0", Value = linkText, ValueChanged = v => linkText = v, Placeholder = "Link text (optional)" },
                        new Input { Key = "compose-link-url", Class = "flex-1 min-w-0", Value = linkUrl, ValueChanged = v => linkUrl = v, Placeholder = "https://example.org" },
                        UiHelpers.Btn("Insert Link", () =>
                        {
                            string url = linkUrl.Trim();
                            if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                                && !url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                                && !url.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
                            {
                                error = "Link URL must start with https://, http://, or mailto:.";
                                Invalidate();
                                return;
                            }
                            string label = string.IsNullOrWhiteSpace(linkText) ? url : linkText.Trim();
                            InsertSnippet($"<a href=\"{WebUtility.HtmlEncode(url)}\" style=\"color:#1d4ed8;text-decoration:underline;\">{WebUtility.HtmlEncode(label)}</a>");
                            linkText = string.Empty;
                            linkUrl = "https://";
                            ActiveSubBar = ToolbarSubBar.None;
                            error = null;
                        }, ButtonVariant.Default, ButtonSize.Xs),
                        UiHelpers.Btn("Cancel", () => { ActiveSubBar = ToolbarSubBar.None; Invalidate(); }, ButtonVariant.Ghost, ButtonSize.Xs)));

            case ToolbarSubBar.Image:
                return UiHelpers.Box("mln-aw-compose-subbar",
                    UiHelpers.Box("mln-aw-row",
                        UiHelpers.Btn("Pick Local Image", () => _ = PickInlineImageAsync(), ButtonVariant.Outline, ButtonSize.Xs),
                        new Input { Key = "compose-img-url", Class = "flex-1 min-w-0", Value = imageUrl, ValueChanged = v => imageUrl = v, Placeholder = "https://example.org/image.png" },
                        new Input { Key = "compose-img-alt", Class = "mln-aw-compose-short-input", Value = imageAlt, ValueChanged = v => imageAlt = v, Placeholder = "Alt text" },
                        new Input { Key = "compose-img-width", Class = "mln-aw-compose-xs-input", Value = imageWidth, ValueChanged = v => imageWidth = v, Placeholder = "Width px" },
                        UiHelpers.Btn("Insert URL", () =>
                        {
                            string url = imageUrl.Trim();
                            if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                                && !url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                            {
                                error = "Image URL must start with https:// or http://.";
                                Invalidate();
                                return;
                            }
                            string widthAttr = int.TryParse(imageWidth.Trim(), out int w) && w > 0 ? $" width=\"{w}\"" : string.Empty;
                            InsertSnippet($"<img src=\"{WebUtility.HtmlEncode(url)}\" alt=\"{WebUtility.HtmlEncode(imageAlt.Trim())}\"{widthAttr} style=\"max-width:100%;height:auto;\" />");
                            imageUrl = "https://";
                            imageAlt = string.Empty;
                            imageWidth = string.Empty;
                            ActiveSubBar = ToolbarSubBar.None;
                            error = null;
                        }, ButtonVariant.Default, ButtonSize.Xs),
                        UiHelpers.Btn("Cancel", () => { ActiveSubBar = ToolbarSubBar.None; Invalidate(); }, ButtonVariant.Ghost, ButtonSize.Xs)));

            case ToolbarSubBar.Table:
                return UiHelpers.Box("mln-aw-compose-subbar",
                    UiHelpers.Box("mln-aw-row",
                        UiHelpers.Label("Rows:", "mln-aw-muted"),
                        UiHelpers.Btn("-", () => { tableRows = Math.Max(1, tableRows - 1); Invalidate(); }, ButtonVariant.Outline, ButtonSize.Xs),
                        UiHelpers.Label(tableRows.ToString(CultureInfo.InvariantCulture)),
                        UiHelpers.Btn("+", () => { tableRows = Math.Min(10, tableRows + 1); Invalidate(); }, ButtonVariant.Outline, ButtonSize.Xs),
                        UiHelpers.Label("Cols:", "mln-aw-muted"),
                        UiHelpers.Btn("-", () => { tableCols = Math.Max(1, tableCols - 1); Invalidate(); }, ButtonVariant.Outline, ButtonSize.Xs),
                        UiHelpers.Label(tableCols.ToString(CultureInfo.InvariantCulture)),
                        UiHelpers.Btn("+", () => { tableCols = Math.Min(8, tableCols + 1); Invalidate(); }, ButtonVariant.Outline, ButtonSize.Xs),
                        new Switch { Id = "compose-table-header", Checked = tableIncludeHeader, CheckedChanged = v => { tableIncludeHeader = v; Invalidate(); } },
                        new Label { For = "compose-table-header", Children = [new UIText("Header row")] },
                        UiHelpers.Btn("Insert Table", () =>
                        {
                            InsertSnippet("\n" + ComposeHtmlHelper.BuildHtmlTableSnippet(tableRows, tableCols, tableIncludeHeader) + "\n");
                            ActiveSubBar = ToolbarSubBar.None;
                        }, ButtonVariant.Default, ButtonSize.Xs),
                        UiHelpers.Btn("Cancel", () => { ActiveSubBar = ToolbarSubBar.None; Invalidate(); }, ButtonVariant.Ghost, ButtonSize.Xs)));

            case ToolbarSubBar.Button:
                return UiHelpers.Box("mln-aw-compose-subbar",
                    UiHelpers.Box("mln-aw-row",
                        new Input { Key = "compose-cta-label", Class = "flex-1 min-w-0", Value = ctaLabel, ValueChanged = v => ctaLabel = v, Placeholder = "Button label" },
                        new Input { Key = "compose-cta-url", Class = "flex-1 min-w-0", Value = ctaUrl, ValueChanged = v => ctaUrl = v, Placeholder = "https://example.org" },
                        new Input { Key = "compose-cta-color", Class = "mln-aw-compose-short-input", Value = ctaColor, ValueChanged = v => ctaColor = v, Placeholder = "#2563eb" },
                        UiHelpers.Btn("Insert Button", () =>
                        {
                            InsertSnippet("\n" + ComposeHtmlHelper.BuildCtaButtonSnippet(ctaLabel, ctaUrl, ctaColor) + "\n");
                            ActiveSubBar = ToolbarSubBar.None;
                        }, ButtonVariant.Default, ButtonSize.Xs),
                        UiHelpers.Btn("Cancel", () => { ActiveSubBar = ToolbarSubBar.None; Invalidate(); }, ButtonVariant.Ghost, ButtonSize.Xs)));
            case ToolbarSubBar.None:
            default:
                return UiHelpers.Box();
        }
    }

    Div BuildEditorAndPreviewArea(MailienAwAuiHost host)
    {
        bool showRawEditor = htmlFormat && (viewMode == ComposerViewMode.HtmlSource || (viewMode == ComposerViewMode.Split && sourceIsAuthoritative));
        var editorNode = new Div
        {
            Class = "mln-aw-compose-editor-pane",
            Children = [with([
                new Textarea
                {
                    Key = showRawEditor ? "compose-raw-html-textarea" : "compose-body-textarea",
                    Ref = bodyRef,
                    Class = showRawEditor ? "mln-aw-compose-editor mln-aw-compose-html-src" : "mln-aw-compose-editor",
                    Value = showRawEditor ? rawHtml : body,
                    Rows = CompactMode ? 6 : 12,
                    Placeholder = !htmlFormat
                        ? "Write your plain text message..."
                        : showRawEditor
                            ? "<!DOCTYPE html>\n<html>\n  <body>\n    <h1>Hello</h1>\n    <p>Full HTML email supported...</p>\n  </body>\n</html>"
                            : "Write your message... supports rich HTML tags, Markdown (**bold**, # headings, - lists, [links](url)), and toolbar formatting.",
                    ValueChanged = v =>
                    {
                        CaptureSelection();
                        if (showRawEditor)
                        {
                            rawHtml = v;
                            sourceIsAuthoritative = true;
                        }
                        else
                        {
                            body = v;
                            sourceIsAuthoritative = false;
                        }
                        dirty = true;
                        softWarning = null;
                        if (viewMode is ComposerViewMode.Split)
                            Invalidate();
                    }
                }
            ])]
        };

        if (!htmlFormat || viewMode == ComposerViewMode.Compose || viewMode == ComposerViewMode.HtmlSource)
            return editorNode;

        var previewPane = BuildPreviewPane(host);
        return viewMode == ComposerViewMode.Preview ? previewPane : UiHelpers.Box("mln-aw-compose-split", editorNode, previewPane);
    }

    Div BuildPreviewPane(MailienAwAuiHost host)
    {
        string previewHtml = EffectivePreviewHtml();
        var header = UiHelpers.Box("mln-aw-compose-preview-head",
            UiHelpers.Label("Live Preview", "mln-aw-section-label"),
            UiHelpers.Box("mln-aw-row",
                UiHelpers.Btn("Native", () => { useStarlingPreview = false; Invalidate(); },
                    !useStarlingPreview ? ButtonVariant.Secondary : ButtonVariant.Ghost, ButtonSize.Xs),
                UiHelpers.Btn("Starling", () => { useStarlingPreview = true; Invalidate(); },
                    useStarlingPreview ? ButtonVariant.Secondary : ButtonVariant.Ghost, ButtonSize.Xs),
                UiHelpers.Btn(paperPreview ? "Paper" : "Dark", () => { paperPreview = !paperPreview; Invalidate(); },
                    ButtonVariant.Ghost, ButtonSize.Xs)));

        Node rendered;
        if (string.IsNullOrWhiteSpace(previewHtml))
        {
            rendered = UiHelpers.Box("mln-aw-empty", new UIText("Preview updates live as you type HTML or formatted text."));
        }
        else if (useStarlingPreview)
        {
            var rich = HtmlEmailSanitizer.SanitizeForWebEngine(previewHtml, allowRemoteImages: true);
            var nativeFallback = sanitizer.Sanitize(previewHtml, allowRemoteImages: true);
            rendered = new StarlingEmailView
            {
                Key = "compose-preview-starling",
                Html = rich.Html,
                FallbackNativeHtml = nativeFallback.Html,
                AllowRemoteImages = true,
                PaperSurface = paperPreview,
                Renderer = host.StarlingRenderer,
                FallbackImageLoader = host.ImageLoader,
                OnOpenLink = url => HtmlEmailView.TryOpenExternalUrl(url, out _)
            };
        }
        else
        {
            var sanitized = sanitizer.Sanitize(previewHtml, allowRemoteImages: true);
            rendered = new HtmlEmailView
            {
                Key = "compose-preview-native",
                Html = sanitized.Html,
                PaperSurface = paperPreview,
                ImageLoader = host.ImageLoader,
                OnOpenLink = url => HtmlEmailView.TryOpenExternalUrl(url, out _)
            };
        }

        return UiHelpers.Box("mln-aw-compose-preview-pane",
            header,
            UiHelpers.Box("mln-aw-compose-preview-body", rendered));
    }

    Div BuildAttachmentsStrip()
    {
        long totalBytes = attachments.Sum(a => a.SizeBytes);
        var chips = new List<Node>
        {
            UiHelpers.Btn("Attach File", () => _ = PickAttachmentsAsync(), ButtonVariant.Outline, ButtonSize.Xs),
            UiHelpers.Btn("+ Path", () => { showPathAttachBar = !showPathAttachBar; Invalidate(); }, ButtonVariant.Ghost, ButtonSize.Xs)
        };

        for (int i = 0; i < attachments.Count; i++)
        {
            var att = attachments[i];
            int idx = i;
            string label = att.IsInline
                ? $"Inline: {att.Filename} ({ComposeHtmlHelper.FormatFileSize(att.SizeBytes)})"
                : $"{att.Filename} ({ComposeHtmlHelper.FormatFileSize(att.SizeBytes)})";
            chips.Add(new Div
            {
                Class = "mln-aw-recipient-chip",
                Children = [with([
                    new UIText(label),
                    new AwAUI.UI.Button
                    {
                        Class = "mln-aw-recipient-remove",
                        OnClick = _ =>
                        {
                            if (idx >= 0 && idx < attachments.Count)
                            {
                                attachments.RemoveAt(idx);
                                dirty = true;
                                Invalidate();
                            }
                        },
                        Children = [new UIText("×")]
                    }
                ])]
            });
        }

        if (attachments.Count > 0)
            chips.Add(UiHelpers.Label($"Total: {ComposeHtmlHelper.FormatFileSize(totalBytes)}", "mln-aw-muted"));

        var sectionNodes = new List<Node> { UiHelpers.Box("mln-aw-row", chips) };
        if (totalBytes > MaxAttachmentWarningBytes)
            sectionNodes.Add(UiHelpers.Label("Warning: total attachments exceed 25 MB; many mail servers reject large messages.", "mln-aw-muted"));

        if (showPathAttachBar)
        {
            sectionNodes.Add(UiHelpers.Box("mln-aw-row",
                new Input
                {
                    Key = "compose-attach-path",
                    Class = "flex-1 min-w-0",
                    Value = pathAttachInput,
                    ValueChanged = v => pathAttachInput = v,
                    Placeholder = "/path/to/file.pdf"
                },
                UiHelpers.Btn("Add", () => AttachFromPath(pathAttachInput, inline: false), ButtonVariant.Default, ButtonSize.Xs)));
        }

        return UiHelpers.Box("mln-aw-compose-attachments", sectionNodes);
    }

    Div BuildFooter(MailienAwAuiHost host)
    {
        int charCount = (htmlFormat && sourceIsAuthoritative ? rawHtml : body).Length;
        string statusText = !string.IsNullOrWhiteSpace(statusHint)
            ? statusHint
            : $"{charCount} chars{(htmlFormat ? " · HTML" : " · Plain")} · Ctrl+Enter to send";

        return UiHelpers.Box("mln-aw-compose-footer",
            UiHelpers.Box("mln-aw-row",
                UiHelpers.Btn("Discard", () => _ = DiscardAsync(host), ButtonVariant.Outline, ButtonSize.Sm, disabled: sending),
                UiHelpers.Btn(savingDraft ? "Saving..." : "Save Draft", () => _ = SaveDraftManualAsync(host), ButtonVariant.Outline, ButtonSize.Sm, disabled: sending || savingDraft)),
            UiHelpers.Label(statusText, "mln-aw-muted"),
            UiHelpers.Box("mln-aw-row",
                UiHelpers.Btn(sending ? "Sending..." : "Send", () => _ = SendAsync(host, skipWarnings: false), ButtonVariant.Default, ButtonSize.Sm, disabled: sending)));
    }

    void SwitchViewMode(ComposerViewMode next)
    {
        if (viewMode == next)
            return;

        if (next == ComposerViewMode.HtmlSource && !sourceIsAuthoritative)
        {
            rawHtml = string.IsNullOrWhiteSpace(body)
                ? string.Empty
                : ComposeHtmlHelper.BuildEmailHtml(body, fontFamily, fontSize);
            sourceIsAuthoritative = true;
        }
        else if (next == ComposerViewMode.Compose && sourceIsAuthoritative)
        {
            if (!string.IsNullOrWhiteSpace(rawHtml))
                body = rawHtml;
            sourceIsAuthoritative = false;
        }

        viewMode = next;
        Invalidate();
    }

    ButtonVariant SubBarVariant(ToolbarSubBar target) =>
        ActiveSubBar == target ? ButtonVariant.Secondary : ButtonVariant.Ghost;

    void ToggleSubBar(ToolbarSubBar target)
    {
        ActiveSubBar = ActiveSubBar == target ? ToolbarSubBar.None : target;
        Invalidate();
    }

    void PushUndoSnapshot(string current)
    {
        if (undoStack.Count >= 40)
        {
            var items = undoStack.ToArray().Take(39).Reverse().ToList();
            undoStack.Clear();
            foreach (string? it in items) undoStack.Push(it);
        }
        undoStack.Push(current);
        redoStack.Clear();
    }

    void UndoBody()
    {
        if (undoStack.Count == 0)
            return;
        string current = sourceIsAuthoritative ? rawHtml : body;
        redoStack.Push(current);
        string prev = undoStack.Pop();
        if (sourceIsAuthoritative) rawHtml = prev;
        else body = prev;
        dirty = true;
        Invalidate();
    }

    void RedoBody()
    {
        if (redoStack.Count == 0)
            return;
        string current = sourceIsAuthoritative ? rawHtml : body;
        undoStack.Push(current);
        string next = redoStack.Pop();
        if (sourceIsAuthoritative) rawHtml = next;
        else body = next;
        dirty = true;
        Invalidate();
    }

    void CaptureSelection()
    {
        var input = FindInputElement(bodyRef.Current);
        if (input is not null)
        {
            lastSelStart = input.SelectionStart;
            lastSelEnd = input.SelectionEnd;
        }
    }

    static InputElement? FindInputElement(Element? root)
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

    void ApplyWrap(string prefix, string suffix, string placeholder)
    {
        CaptureSelection();
        string current = sourceIsAuthoritative ? rawHtml : body;
        PushUndoSnapshot(current);
        int selStart = lastSelStart > 0 || lastSelEnd > 0 ? lastSelStart : current.Length;
        int selEnd = lastSelEnd >= selStart ? lastSelEnd : selStart;
        var (updated, ns, ne) = ComposeHtmlHelper.WrapSelection(current, selStart, selEnd, prefix, suffix, placeholder);
        if (sourceIsAuthoritative) rawHtml = updated;
        else body = updated;
        lastSelStart = ns;
        lastSelEnd = ne;
        dirty = true;
        Invalidate();
    }

    void ApplyBlockTag(string tag) => ApplyWrap($"<{tag}>", $"</{tag}>", tag == "p" ? "Paragraph" : "Heading");

    void ApplyLineList(string itemTag, string listTag)
    {
        CaptureSelection();
        string current = sourceIsAuthoritative ? rawHtml : body;
        PushUndoSnapshot(current);
        int selStart = lastSelStart > 0 || lastSelEnd > 0 ? lastSelStart : current.Length;
        int selEnd = lastSelEnd >= selStart ? lastSelEnd : selStart;
        var (updated, ns, ne) = ComposeHtmlHelper.PrefixSelectedLines(current, selStart, selEnd, itemTag, listTag);
        if (sourceIsAuthoritative) rawHtml = updated;
        else body = updated;
        lastSelStart = ns;
        lastSelEnd = ne;
        dirty = true;
        Invalidate();
    }

    void InsertSnippet(string snippet)
    {
        CaptureSelection();
        string current = sourceIsAuthoritative ? rawHtml : body;
        PushUndoSnapshot(current);
        int pos = Math.Clamp(lastSelEnd > 0 ? lastSelEnd : current.Length, 0, current.Length);
        string updated = current.Insert(pos, snippet);
        if (sourceIsAuthoritative) rawHtml = updated;
        else body = updated;
        lastSelStart = pos + snippet.Length;
        lastSelEnd = lastSelStart;
        dirty = true;
        Invalidate();
    }

    void InsertActiveSignature()
    {
        string? sig = SelectedIdentity?.SignatureHtml;
        if (string.IsNullOrWhiteSpace(sig))
            return;
        InsertSnippet($"\n<div class=\"mailien-signature\" style=\"margin-top:16px;\">--<br />{sig}</div>");
    }

    void ClearSelectionFormatting()
    {
        CaptureSelection();
        string current = sourceIsAuthoritative ? rawHtml : body;
        PushUndoSnapshot(current);
        if (lastSelEnd > lastSelStart && lastSelEnd <= current.Length)
        {
            string cleaned = ComposeHtmlHelper.StripHtmlTags(current[lastSelStart..lastSelEnd]);
            string updated = string.Concat(current.AsSpan(0, lastSelStart), cleaned, current.AsSpan(lastSelEnd));
            if (sourceIsAuthoritative) rawHtml = updated;
            else body = updated;
        }
        else
        {
            string cleaned = ComposeHtmlHelper.StripHtmlTags(current);
            if (sourceIsAuthoritative) rawHtml = cleaned;
            else body = cleaned;
        }
        dirty = true;
        Invalidate();
    }

    internal void HandleComposerKeyDown(MailienAwAuiHost host, KeyEvent e)
    {
        bool ctrl = (e.Modifiers & KeyModifiers.Control) != 0 || (e.Modifiers & KeyModifiers.Meta) != 0;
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
        else if (htmlFormat && string.Equals(e.Key, "b", StringComparison.OrdinalIgnoreCase))
        {
            e.PreventDefault();
            ApplyWrap("<strong>", "</strong>", "bold text");
        }
        else if (htmlFormat && string.Equals(e.Key, "i", StringComparison.OrdinalIgnoreCase))
        {
            e.PreventDefault();
            ApplyWrap("<em>", "</em>", "italic text");
        }
        else if (htmlFormat && string.Equals(e.Key, "u", StringComparison.OrdinalIgnoreCase))
        {
            e.PreventDefault();
            ApplyWrap("<u>", "</u>", "underlined text");
        }
        else if (htmlFormat && string.Equals(e.Key, "k", StringComparison.OrdinalIgnoreCase))
        {
            e.PreventDefault();
            ToggleSubBar(ToolbarSubBar.Link);
        }
    }

    async Task PickAttachmentsAsync()
    {
        var provider = Root?.Platform?.Files;
        if (provider is null || !provider.IsSupported)
        {
            showPathAttachBar = true;
            statusHint = "Native file picker unavailable — paste a local file path below.";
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
                string name = string.IsNullOrWhiteSpace(file.Name) ? Path.GetFileName(file.Path ?? "attachment") : file.Name;
                attachments.Add(new UiComposeAttachment(
                    Filename: name,
                    MimeType: ComposeHtmlHelper.InferMimeType(name),
                    Content: ms.ToArray(),
                    IsInline: false,
                    LocalPath: file.Path));
            }
            dirty = true;
            MailienAwAuiHost.PostToUi(Root, Invalidate);
        }
        catch (Exception ex)
        {
            MailienAwAuiHost.PostToUi(Root, () =>
            {
                error = $"Could not attach file: {ex.Message}";
                Invalidate();
            });
        }
    }

    async Task PickInlineImageAsync()
    {
        var provider = Root?.Platform?.Files;
        if (provider is null || !provider.IsSupported)
        {
            showPathAttachBar = true;
            statusHint = "Enter an https:// image URL or attach via file path.";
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
            string name = string.IsNullOrWhiteSpace(file.Name) ? Path.GetFileName(file.Path ?? "image.png") : file.Name;
            string cid = $"img-{Guid.NewGuid():N}@mailien";
            attachments.Add(new UiComposeAttachment(
                Filename: name,
                MimeType: ComposeHtmlHelper.InferMimeType(name),
                Content: ms.ToArray(),
                IsInline: true,
                ContentId: cid,
                LocalPath: file.Path));
            ActiveSubBar = ToolbarSubBar.None;
            MailienAwAuiHost.PostToUi(Root, () => InsertSnippet($"<img src=\"cid:{cid}\" alt=\"{WebUtility.HtmlEncode(name)}\" style=\"max-width:100%;height:auto;\" />"));
        }
        catch (Exception ex)
        {
            MailienAwAuiHost.PostToUi(Root, () =>
            {
                error = $"Could not insert image: {ex.Message}";
                Invalidate();
            });
        }
    }

    void AttachFromPath(string rawPath, bool inline)
    {
        string path = (rawPath ?? string.Empty).Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            error = $"File not found: {path}";
            Invalidate();
            return;
        }

        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            string name = Path.GetFileName(path);
            string? cid = inline ? $"img-{Guid.NewGuid():N}@mailien" : null;
            attachments.Add(new UiComposeAttachment(
                Filename: name,
                MimeType: ComposeHtmlHelper.InferMimeType(name),
                Content: bytes,
                IsInline: inline,
                ContentId: cid,
                LocalPath: path));
            pathAttachInput = string.Empty;
            showPathAttachBar = false;
            dirty = true;
            error = null;
            Invalidate();
        }
        catch (Exception ex)
        {
            error = $"Could not read file: {ex.Message}";
            Invalidate();
        }
    }

    async Task RefreshDraftsAsync(MailienAwAuiHost host)
    {
        try
        {
            drafts = await host.Data.GetDraftsAsync().ConfigureAwait(false);
            MailienAwAuiHost.PostToUi(Root, Invalidate);
        }
        catch
        {
            // Keep UI responsive.
        }
    }

    async Task LoadDraftIntoComposerAsync(MailienAwAuiHost host, string draftId)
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
                attachments.AddRange(draft.Attachments);
            SelectBestIdentity();
            showDraftsPanel = false;
            Invalidate();
        });
    }

    async Task DeleteDraftFromPanelAsync(MailienAwAuiHost host, string draftId)
    {
        await host.Data.DeleteDraftAsync(draftId).ConfigureAwait(false);
        if (string.Equals(this.draftId, draftId, StringComparison.Ordinal))
            this.draftId = null;
        await RefreshDraftsAsync(host).ConfigureAwait(false);
    }

    async Task SaveDraftManualAsync(MailienAwAuiHost host)
    {
        CommitAllPendingRecipientInputs();
        savingDraft = true;
        error = null;
        Invalidate();
        try
        {
            var draft = BuildComposeDraft();
            draftId = await host.Data.SaveDraftAsync(draft).ConfigureAwait(false);
            dirty = false;
            drafts = await host.Data.GetDraftsAsync().ConfigureAwait(false);
            statusHint = $"Draft saved at {DateTimeOffset.Now:t}";
            MailienAwAuiHost.PostToUi(Root, () =>
                host.ShowToast("Draft saved", string.IsNullOrWhiteSpace(draft.Subject) ? "(No subject)" : draft.Subject, ToastVariant.Info));
        }
        catch (Exception ex)
        {
            error = $"Could not save draft: {ex.Message}";
        }
        finally
        {
            savingDraft = false;
            MailienAwAuiHost.PostToUi(Root, Invalidate);
        }
    }

    async Task DiscardAsync(MailienAwAuiHost host)
    {
        if (!string.IsNullOrWhiteSpace(draftId))
        {
            try
            {
                await host.Data.DeleteDraftAsync(draftId).ConfigureAwait(false);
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

    async Task SendAsync(MailienAwAuiHost host, bool skipWarnings)
    {
        if (sending)
            return;

        CommitAllPendingRecipientInputs();
        error = null;
        softWarning = null;

        var allRecipients = toChips.Concat(ccChips).Concat(bccChips).ToList();
        if (allRecipients.Count == 0)
        {
            error = "Enter at least one recipient in To, Cc, or Bcc.";
            Invalidate();
            return;
        }

        var invalid = allRecipients.Where(a => !ComposeHtmlHelper.IsValidEmail(a.Email)).ToList();
        if (invalid.Count > 0)
        {
            error = $"Invalid email address: {string.Join(", ", invalid.Select(i => i.Formatted))}";
            Invalidate();
            return;
        }

        if (!string.IsNullOrWhiteSpace(replyTo) && !ComposeHtmlHelper.IsValidEmail(ComposeHtmlHelper.ParseSingleAddress(replyTo).Email))
        {
            error = $"Invalid Reply-To address: {replyTo}";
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
                softWarning = string.Join(" ", warnings);
                Invalidate();
                return;
            }
        }

        sending = true;
        Invalidate();
        try
        {
            await host.Data.SendMessageAsync(draft).ConfigureAwait(false);
            MailienAwAuiHost.PostToUi(Root, () =>
            {
                dirty = false;
                string sentSubject = string.IsNullOrWhiteSpace(draft.Subject) ? "(No subject)" : draft.Subject;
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
            error = $"Send failed: {ex.Message}";
            MailienAwAuiHost.PostToUi(Root, () =>
                host.ShowToast("Send failed", ex.Message, ToastVariant.Error));
        }
        finally
        {
            sending = false;
            MailienAwAuiHost.PostToUi(Root, Invalidate);
        }
    }
}
