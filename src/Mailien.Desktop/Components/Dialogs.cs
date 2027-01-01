using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using AwAUI.Shadcn;
using AwAUI.UI;
using Mailien.AI;
using Mailien.Specs;
using Mailien.UI.Services;
using Input = AwAUI.Shadcn.Input;
using Label = AwAUI.Shadcn.Label;
using UIText = AwAUI.UI.Text;

namespace Mailien.Desktop.Components;

public sealed partial class SettingsDialog : Component
{
    const string McpSnippetJson = /*lang=json,strict*/ """
{
  "mcpServers": {
    "mailien": {
      "command": "mailien",
      "args": ["--mcp"]
    }
  }
}
""";

    MailienAwAuiHost? host;
    bool loaded;
    bool busy;
    string tab = "ai";
    string? feedback;
    string? error;

    string aiProvider = AiProviderKind.None;
    string aiModel = string.Empty;
    string aiBaseUrl = string.Empty;
    bool aiEnabled;
    bool aiHasSavedKey;
    string aiApiKeyInput = string.Empty;
    bool clearApiKey;
    bool hasDedicatedDecisionsKey;
    bool hasEffectiveDecisionsKey;
    string decisionsKeySource = "none";
    string decisionsApiKeyInput = string.Empty;
    bool clearDecisionsApiKey;
    AiConnectionTestResult? testResult;

    IReadOnlyList<UiAccountSummary> accounts = [];
    string fmEmail = string.Empty;
    string fmName = string.Empty;
    string fmToken = string.Empty;
    string fmDavSecret = string.Empty;
    string gmEmail = string.Empty;
    string gmName = string.Empty;
    string gmAppPassword = string.Empty;
    string gmOAuthEmail = string.Empty;
    string gmOAuthName = string.Empty;
    string gmOAuthToken = string.Empty;
    string customEmail = string.Empty;
    string customName = string.Empty;
    string customImapServer = string.Empty;
    string customPassword = string.Empty;
    string customCalDavUrl = string.Empty;
    string customCardDavUrl = string.Empty;
    string customDavSecret = string.Empty;
    string? editingAccountId;
    string editSecret = string.Empty;
    string editDavSecret = string.Empty;
    string editRefreshToken = string.Empty;
    string editOAuthClientJson = string.Empty;

    IReadOnlyList<UiErrorLogItem> errorLogs = [];
    UiSecretStoreDiagnostics? secretStoreDiag;

    string yamlDraft = string.Empty;
    string lastSyncedSpecYaml = string.Empty;
    string yamlSummary = string.Empty;
    string? yamlFeedback;
    string? yamlError;

    string cloudServerUrl = UiCloudSettings.DefaultServerUrl;
    string cloudAuthEmail = string.Empty;
    string cloudChallengeId = string.Empty;
    string cloudOtpCode = string.Empty;
    bool showManualCloudFields;
    bool confirmResetVault;
    string cloudUserId = string.Empty;
    string cloudAuthToken = string.Empty;
    string cloudPassphrase = string.Empty;
    UiCloudSyncStatus? cloudStatus;
    bool scamShieldEnabled = true;
    bool scamAiEscalation = true;
    bool mcpEnabled = true;
    bool notificationsEnabled = true;

    protected override void OnMount()
    {
        host = Use<MailienAwAuiHost>();
        tab = host.State.ActiveSettingsTab;
        lastSyncedSpecYaml = host.State.ActiveSpecYaml;
        yamlDraft = lastSyncedSpecYaml;
        host.State.Changed += OnStateChanged;
        if (!loaded)
        {
            loaded = true;
            _ = LoadAsync(host);
        }
    }

    protected override void OnUnmount() => host?.State.Changed -= OnStateChanged;

    void OnStateChanged() => MailienAwAuiHost.PostToUi(Root, () =>
                                  {
                                      if (host is not null)
                                      {
                                          string prevTab = tab;
                                          tab = host.State.ActiveSettingsTab;
                                          SyncSpecDraftFromState(host);
                                          if (!string.Equals(prevTab, tab, StringComparison.Ordinal) && string.Equals(tab, "logs", StringComparison.Ordinal))
                                              _ = RefreshLogsAsync(host);
                                      }
                                      Invalidate();
                                  });

    void SyncSpecDraftFromState(MailienAwAuiHost host)
    {
        string activeYaml = host.State.ActiveSpecYaml;
        if (!string.Equals(lastSyncedSpecYaml, activeYaml, StringComparison.Ordinal))
        {
            lastSyncedSpecYaml = activeYaml;
            yamlDraft = activeYaml;
        }
    }

    async Task LoadAsync(MailienAwAuiHost host)
    {
        var ai = await host.Settings.GetAiConfigAsync().ConfigureAwait(false);
        aiProvider = AiProviderKind.Normalize(ai.Provider);
        aiModel = ai.Model;
        aiBaseUrl = ai.BaseUrl;
        aiEnabled = ai.Enabled;
        aiHasSavedKey = ai.HasApiKey;
        (hasDedicatedDecisionsKey, hasEffectiveDecisionsKey, decisionsKeySource) =
            await host.Settings.GetGeminiDecisionsKeyStatusAsync().ConfigureAwait(false);
        accounts = await host.Settings.GetAccountsAsync().ConfigureAwait(false);
        errorLogs = await host.Settings.GetErrorLogsAsync().ConfigureAwait(false);
        secretStoreDiag = await host.Settings.GetSecretStoreDiagnosticsAsync().ConfigureAwait(false);
        var cloud = await host.Settings.GetCloudSettingsAsync().ConfigureAwait(false);
        cloudServerUrl = cloud.ServerUrl;
        cloudStatus = await host.Settings.GetCloudSyncStatusAsync().ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(cloudAuthEmail))
            cloudAuthEmail = cloudStatus.AccountEmail ?? (accounts.Count > 0 ? accounts[0].Email : string.Empty);
        var sec = await host.Settings.GetSecurityMcpSettingsAsync().ConfigureAwait(false);
        scamShieldEnabled = sec.ScamShieldEnabled;
        scamAiEscalation = sec.ScamShieldAiEscalationEnabled;
        mcpEnabled = sec.McpEnabled;
        notificationsEnabled = sec.NotificationsEnabled;
        MailienAwAuiHost.PostToUi(Root, Invalidate);
    }

    protected override Node Build()
    {
        var host = this.host ?? Use<MailienAwAuiHost>();

        return new Dialog
        {
            Open = true,
            OpenChanged = open => { if (!open) host.State.ToggleSettings(false); },
            Children =
            [
                new DialogContent
                {
                    Size = DialogSize.Lg,
                    ShowCloseButton = true,
                    CloseOnEscape = true,
                    CloseOnOutsideClick = true,
                    Children =
                    [
                        new DialogHeader
                        {
                            Children =
                            [
                                new DialogTitle { Children = [new UIText("Settings")] },
                                new DialogDescription { Children = [new UIText("Configure AI providers, mail accounts, encrypted cloud sync, MCP, and WorkspaceSpec YAML.")] }
                            ]
                        },
                        new Tabs
                        {
                            Value = tab,
                            ValueChanged = v =>
                            {
                                if (!string.IsNullOrWhiteSpace(v))
                                {
                                    tab = v;
                                    feedback = null;
                                    error = null;
                                    host.State.ToggleSettings(true, v);
                                    if (string.Equals(v, "logs", StringComparison.Ordinal))
                                        _ = RefreshLogsAsync(host);
                                    Invalidate();
                                }
                            },
                            Children =
                            [
                                new TabsList
                                {
                                    Children =
                                    [
                                        new TabsTrigger { Value = "ai", Children = [new UIText("AI Client")] },
                                        new TabsTrigger { Value = "accounts", Children = [new UIText("Accounts")] },
                                        new TabsTrigger { Value = "cloud", Children = [new UIText("Cloud & Sync")] },
                                        new TabsTrigger { Value = "security", Children = [new UIText("Scam & MCP")] },
                                        new TabsTrigger { Value = "spec", Children = [new UIText("Spec / YAML")] },
                                        new TabsTrigger { Value = "logs", Children = [new UIText(errorLogs.Count > 0 ? $"Logs ({errorLogs.Count})" : "Logs")] }
                                    ]
                                },
                                new TabsContent { Value = "ai", Children = [BuildAiTab(host)] },
                                new TabsContent { Value = "accounts", Children = [BuildAccountsTab(host)] },
                                new TabsContent { Value = "cloud", Children = [BuildCloudTab(host)] },
                                new TabsContent { Value = "security", Children = [BuildSecurityTab(host)] },
                                new TabsContent { Value = "spec", Children = [BuildSpecTab(host)] },
                                new TabsContent { Value = "logs", Children = [BuildLogsTab(host)] }
                            ]
                        }
                    ]
                }
            ]
        };
    }

    Div BuildAiTab(MailienAwAuiHost host)
    {
        var providerItems = AiProviderKind.All
            .Select(p => (Node)new SelectItem { Key = $"provider-{p}", Value = p, Children = [new UIText(AiProviderKind.DisplayName(p))] })
            .ToArray();

        var nodes = new List<Node>
        {
            UiHelpers.Field("Provider", new Select
            {
                Value = aiProvider,
                ValueChanged = v =>
                {
                    aiProvider = AiProviderKind.Normalize(v);
                    aiModel = AiProviderDefaults.DefaultModel(aiProvider);
                    aiBaseUrl = AiProviderDefaults.DefaultBaseUrl(aiProvider);
                    aiEnabled = aiProvider != AiProviderKind.None;
                    testResult = null;
                    clearApiKey = false;
                    feedback = null;
                    error = null;
                    Invalidate();
                },
                Children =
                [
                    new SelectTrigger { Class = "w-full", Children = [new SelectValue { Placeholder = "Select provider" }] },
                    new SelectContent { Children = [with(providerItems)] }
                ]
            }),
            UiHelpers.Box("mln-aw-row",
                new Switch
                {
                    Id = "aw-ai-enabled",
                    Checked = aiEnabled,
                    Disabled = aiProvider == AiProviderKind.None,
                    CheckedChanged = v => { aiEnabled = v; Invalidate(); }
                },
                new Label { For = "aw-ai-enabled", Children = [new UIText("Enable AI features (Sculptor & Scam Shield)")] }),
            UiHelpers.Field("Model", UiHelpers.Box("mln-aw-row",
                new Input
                {
                    Class = "flex-1",
                    Value = aiModel,
                    ValueChanged = v => aiModel = v,
                    Placeholder = AiProviderDefaults.DefaultModel(aiProvider)
                },
                UiHelpers.Btn("Use Default", () => { aiModel = AiProviderDefaults.DefaultModel(aiProvider); Invalidate(); }))),
            UiHelpers.Field("Base URL", UiHelpers.Box("mln-aw-row",
                new Input
                {
                    Class = "flex-1",
                    Value = aiBaseUrl,
                    ValueChanged = v => aiBaseUrl = v,
                    Placeholder = AiProviderDefaults.DefaultBaseUrl(aiProvider)
                },
                UiHelpers.Btn("Use Default", () => { aiBaseUrl = AiProviderDefaults.DefaultBaseUrl(aiProvider); Invalidate(); }))),
            UiHelpers.Field(
                aiHasSavedKey && !clearApiKey ? "API Key (Stored securely in Secret Store)" : "API Key",
                UiHelpers.Box("mln-aw-row",
                    new Input
                    {
                        Class = "flex-1",
                        IsSensitive = true,
                        Value = aiApiKeyInput,
                        ValueChanged = v => aiApiKeyInput = v,
                        Placeholder = aiHasSavedKey && !clearApiKey
                            ? "Leave blank to keep stored key"
                            : (AiProviderDefaults.RequiresApiKey(aiProvider) ? "Paste API key..." : "Optional for local provider")
                    },
                    aiHasSavedKey && !clearApiKey
                        ? UiHelpers.Btn("Clear Key", () => { clearApiKey = true; aiApiKeyInput = string.Empty; Invalidate(); })
                        : UiHelpers.Chip("Secret Store", BadgeVariant.Secondary))),
            UiHelpers.Field(
                "Gemini Decisions API Key (gemini-decision-2, optional)",
                UiHelpers.Box("mln-aw-row",
                    new Input
                    {
                        Class = "flex-1",
                        IsSensitive = true,
                        Value = decisionsApiKeyInput,
                        ValueChanged = v => decisionsApiKeyInput = v,
                        Placeholder = hasDedicatedDecisionsKey && !clearDecisionsApiKey
                            ? "Leave blank to keep stored Gemini Decisions key"
                            : "Optional — reuses Gemini AI key or $GOOGLE_GEMINI_API_KEY"
                    },
                    hasDedicatedDecisionsKey && !clearDecisionsApiKey
                        ? UiHelpers.Btn("Clear", () => { clearDecisionsApiKey = true; decisionsApiKeyInput = string.Empty; Invalidate(); })
                        : UiHelpers.Chip(decisionsKeySource switch
                        {
                            "gemini_ai" => "Using Gemini key",
                            "env" => "Using env var",
                            "dedicated" => "Dedicated key",
                            _ => "Not set"
                        }, hasEffectiveDecisionsKey ? BadgeVariant.Secondary : BadgeVariant.Outline)))
        };

        if (testResult is not null)
            nodes.Add(UiHelpers.Box(testResult.Ok ? "mln-aw-ok-box" : "mln-aw-error-box", new UIText(testResult.Message)));
        if (!string.IsNullOrWhiteSpace(feedback))
            nodes.Add(UiHelpers.Box("mln-aw-ok-box", new UIText(feedback)));
        if (!string.IsNullOrWhiteSpace(error))
            nodes.Add(UiHelpers.Box("mln-aw-error-box", new UIText(error)));

        nodes.Add(UiHelpers.Box("mln-aw-row",
            UiHelpers.Btn(busy ? "Testing..." : "Test Connection", () => _ = TestConnectionAsync(host), ButtonVariant.Outline, ButtonSize.Sm, disabled: busy),
            UiHelpers.Btn("Save AI Settings", () => _ = SaveAiAsync(host), ButtonVariant.Default, ButtonSize.Sm, disabled: busy)));

        return UiHelpers.Box("mln-aw-col", nodes);
    }

    Div BuildAccountsTab(MailienAwAuiHost host)
    {
        var nodes = new List<Node> { UiHelpers.Label("Connected Accounts", "mln-aw-section-label") };
        if (accounts.Count == 0)
        {
            nodes.Add(UiHelpers.Box("mln-aw-empty", new UIText("No mail accounts configured yet. Add Fastmail, Gmail, or a custom IMAP/DAV account below.")));
        }
        else
        {
            foreach (var acct in accounts)
            {
                string syncLabel = acct.LastSyncedAt.HasValue
                    ? $"Last synced: {acct.LastSyncedAt.Value.ToLocalTime().ToString("g", CultureInfo.InvariantCulture)}"
                    : "Not synced yet";
                string subtitle = string.IsNullOrWhiteSpace(acct.ServerUrl)
                    ? $"{acct.Email} · {acct.Provider}"
                    : $"{acct.Email} · {acct.Provider} · {acct.ServerUrl}";

                var cardNodes = new List<Node>
                {
                    UiHelpers.Box("mln-aw-thread-top",
                        UiHelpers.Box("mln-aw-col",
                            UiHelpers.Label(acct.DisplayName, "mln-aw-thread-sender"),
                            UiHelpers.Label(subtitle, "mln-aw-muted"),
                            UiHelpers.Label(syncLabel, "mln-aw-muted")),
                        UiHelpers.Box("mln-aw-row",
                            UiHelpers.Btn("Test", () => _ = TestAccountAsync(host, acct.Id), ButtonVariant.Outline, ButtonSize.Sm, disabled: busy),
                            UiHelpers.Btn("Sync", () => _ = SyncAccountAsync(host, acct.Id), ButtonVariant.Outline, ButtonSize.Sm, disabled: busy),
                            UiHelpers.Btn("Update Token", () => BeginEditCredentials(acct.Id), ButtonVariant.Outline, ButtonSize.Sm, disabled: busy),
                            UiHelpers.Btn("Remove", () => _ = RemoveAccountAsync(host, acct.Id), ButtonVariant.Destructive, ButtonSize.Sm, disabled: busy)))
                };

                if (!string.IsNullOrWhiteSpace(acct.LastError))
                    cardNodes.Add(UiHelpers.Box("mln-aw-error-box", new UIText($"Last error: {acct.LastError}")));

                if (string.Equals(editingAccountId, acct.Id, StringComparison.Ordinal))
                    cardNodes.Add(BuildAccountCredentialEditor(host, acct));

                nodes.Add(UiHelpers.Box("mln-aw-message-card", cardNodes));
            }
        }

        nodes.Add(UiHelpers.Label("Add Fastmail (JMAP)", "mln-aw-section-label"));
        nodes.Add(UiHelpers.Box("mln-aw-grid-2",
            new Input { Placeholder = "you@fastmail.com", Value = fmEmail, ValueChanged = v => fmEmail = v },
            new Input { Placeholder = "Display name", Value = fmName, ValueChanged = v => fmName = v },
            new Input { IsSensitive = true, Placeholder = "JMAP API token", Value = fmToken, ValueChanged = v => fmToken = v },
            new Input { IsSensitive = true, Placeholder = "CalDAV/CardDAV app password (optional)", Value = fmDavSecret, ValueChanged = v => fmDavSecret = v }));
        nodes.Add(UiHelpers.Box("mln-aw-row",
            UiHelpers.Btn("Add Fastmail", () => _ = AddFastmailAsync(host), ButtonVariant.Default, ButtonSize.Sm, disabled: busy)));

        nodes.Add(UiHelpers.Label("Add Gmail (IMAP + App Password)", "mln-aw-section-label"));
        nodes.Add(UiHelpers.Box("mln-aw-grid-2",
            new Input { Placeholder = "you@gmail.com", Value = gmEmail, ValueChanged = v => gmEmail = v },
            new Input { Placeholder = "Display name", Value = gmName, ValueChanged = v => gmName = v },
            new Input { IsSensitive = true, Placeholder = "16-char App Password", Value = gmAppPassword, ValueChanged = v => gmAppPassword = v },
            UiHelpers.Btn("Add Gmail", () => _ = AddGmailAsync(host), ButtonVariant.Default, ButtonSize.Sm, disabled: busy)));

        nodes.Add(UiHelpers.Label("Add Gmail (OAuth Token)", "mln-aw-section-label"));
        nodes.Add(UiHelpers.Box("mln-aw-grid-2",
            new Input { Placeholder = "you@gmail.com", Value = gmOAuthEmail, ValueChanged = v => gmOAuthEmail = v },
            new Input { Placeholder = "Display name", Value = gmOAuthName, ValueChanged = v => gmOAuthName = v },
            new Input { IsSensitive = true, Placeholder = "OAuth access token", Value = gmOAuthToken, ValueChanged = v => gmOAuthToken = v },
            UiHelpers.Btn("Add Gmail OAuth", () => _ = AddGmailOAuthAsync(host), ButtonVariant.Default, ButtonSize.Sm, disabled: busy)));

        nodes.Add(UiHelpers.Label("Add Custom IMAP / CalDAV / CardDAV", "mln-aw-section-label"));
        nodes.Add(UiHelpers.Box("mln-aw-grid-2",
            new Input { Placeholder = "you@example.com", Value = customEmail, ValueChanged = v => customEmail = v },
            new Input { Placeholder = "Display name", Value = customName, ValueChanged = v => customName = v },
            new Input { Placeholder = "IMAP host (e.g. mail.example.com)", Value = customImapServer, ValueChanged = v => customImapServer = v },
            new Input { IsSensitive = true, Placeholder = "IMAP / SMTP password", Value = customPassword, ValueChanged = v => customPassword = v },
            new Input { Placeholder = "CalDAV URL (optional)", Value = customCalDavUrl, ValueChanged = v => customCalDavUrl = v },
            new Input { Placeholder = "CardDAV URL (optional)", Value = customCardDavUrl, ValueChanged = v => customCardDavUrl = v },
            new Input { IsSensitive = true, Placeholder = "DAV password (optional)", Value = customDavSecret, ValueChanged = v => customDavSecret = v },
            UiHelpers.Btn("Add Custom Account", () => _ = AddCustomAccountAsync(host), ButtonVariant.Default, ButtonSize.Sm, disabled: busy)));

        if (!string.IsNullOrWhiteSpace(feedback))
            nodes.Add(UiHelpers.Box("mln-aw-ok-box", new UIText(feedback)));
        if (!string.IsNullOrWhiteSpace(error))
            nodes.Add(UiHelpers.Box("mln-aw-error-box", new UIText(error)));

        return UiHelpers.ScrollBox("mln-aw-col mln-aw-dialog-scroll", nodes);
    }

    Div BuildCloudTab(MailienAwAuiHost host)
    {
        var status = cloudStatus;
        bool configured = status?.Configured ?? false;
        bool signedIn = status?.SignedIn ?? false;
        bool hasPassphrase = status?.HasPassphrase ?? false;
        string statusBadgeLabel = configured
            ? "Ready to sync"
            : signedIn
                ? "Passphrase needed"
                : "Not signed in";
        var statusBadgeVariant = configured
            ? BadgeVariant.Default
            : signedIn
                ? BadgeVariant.Secondary
                : BadgeVariant.Outline;
        string lastSyncedLabel = status?.LastSyncedAt.HasValue == true
            ? status.LastSyncedAt.Value.ToLocalTime().ToString("g", CultureInfo.InvariantCulture)
            : "Never";
        string activeSpecName = !string.IsNullOrWhiteSpace(status?.ActiveSpecName)
            ? status.ActiveSpecName
            : host.State.ActiveSpec.Metadata.Name;

        var statusNodes = new List<Node>
        {
            UiHelpers.Box("mln-aw-thread-top",
                UiHelpers.Label("Vault Sync Status", "mln-aw-thread-sender"),
                UiHelpers.Chip(statusBadgeLabel, statusBadgeVariant))
        };
        if (signedIn && !string.IsNullOrWhiteSpace(status?.AccountEmail))
            statusNodes.Add(UiHelpers.Label($"Signed in as {status.AccountEmail}", "mln-aw-muted"));
        statusNodes.Add(UiHelpers.Label($"Last sequence: {status?.LastSeq ?? 0} · Last synced: {lastSyncedLabel}", "mln-aw-muted"));
        statusNodes.Add(UiHelpers.Label($"Persisted spec revisions: {status?.SpecRevisionCount ?? host.State.History.Count} · Active spec: {activeSpecName}", "mln-aw-muted"));
        if (!string.IsNullOrWhiteSpace(status?.Message))
            statusNodes.Add(UiHelpers.Box(status.Ok ? "mln-aw-ok-box" : "mln-aw-error-box", new UIText(status.Message)));

        var nodes = new List<Node>
        {
            UiHelpers.Box("mln-aw-message-card", statusNodes),
            UiHelpers.Field("Cloud Sync Server URL", UiHelpers.Box("mln-aw-row",
                new Input { Class = "flex-1", Value = cloudServerUrl, ValueChanged = v => cloudServerUrl = v },
                UiHelpers.Btn("Reset Default", () => { cloudServerUrl = UiCloudSettings.DefaultServerUrl; Invalidate(); }),
                UiHelpers.Btn("Save URL", () => _ = SaveCloudSettingsAsync(host), ButtonVariant.Outline, ButtonSize.Sm, disabled: busy))),
            UiHelpers.Label("Account Sign-In", "mln-aw-section-label")
        };

        if (!signedIn)
        {
            nodes.Add(UiHelpers.Field("Account Email", UiHelpers.Box("mln-aw-row",
                new Input
                {
                    Class = "flex-1",
                    Value = cloudAuthEmail,
                    ValueChanged = v => cloudAuthEmail = v,
                    Placeholder = "you@example.com"
                },
                UiHelpers.Btn(busy ? "Sending..." : "Send Sign-In Code", () => _ = SendCloudCodeAsync(host), ButtonVariant.Outline, ButtonSize.Sm, disabled: busy))));

            if (!string.IsNullOrWhiteSpace(cloudChallengeId))
            {
                nodes.Add(UiHelpers.Field("6-Digit Verification Code", UiHelpers.Box("mln-aw-row",
                    new Input
                    {
                        Class = "flex-1",
                        Value = cloudOtpCode,
                        ValueChanged = v => cloudOtpCode = v,
                        Placeholder = "123456"
                    },
                    UiHelpers.Btn(busy ? "Verifying..." : "Verify & Sign In", () => _ = VerifyCloudCodeAsync(host), ButtonVariant.Default, ButtonSize.Sm, disabled: busy),
                    UiHelpers.Btn("Cancel", () =>
                    {
                        cloudChallengeId = string.Empty;
                        cloudOtpCode = string.Empty;
                        Invalidate();
                    }, ButtonVariant.Ghost, ButtonSize.Sm, disabled: busy))));
            }
        }
        else
        {
            nodes.Add(UiHelpers.Box("mln-aw-row",
                UiHelpers.Label($"Signed in as {status?.AccountEmail ?? "cloud account"}", "mln-aw-muted"),
                UiHelpers.Btn("Sign Out", () => _ = SignOutCloudAsync(host), ButtonVariant.Outline, ButtonSize.Sm, disabled: busy)));
        }

        nodes.Add(UiHelpers.Field("E2EE Vault Passphrase (Stored strictly in Secret Store)", new Input
        {
            IsSensitive = true,
            Value = cloudPassphrase,
            ValueChanged = v => cloudPassphrase = v,
            Placeholder = hasPassphrase ? "Leave blank to keep stored passphrase" : "Enter vault passphrase..."
        }));
        nodes.Add(UiHelpers.Label(
            "Use the same passphrase on every device — the encryption salt syncs automatically. Once configured, the top-bar Sync button also syncs your vault.",
            "mln-aw-muted"));

        nodes.Add(UiHelpers.Box("mln-aw-row",
            UiHelpers.Btn(showManualCloudFields ? "Hide Manual Token" : "Advanced: Manual Token / User ID", () =>
            {
                showManualCloudFields = !showManualCloudFields;
                Invalidate();
            }, ButtonVariant.Ghost, ButtonSize.Xs)));

        if (showManualCloudFields)
        {
            nodes.Add(UiHelpers.Field("User ID (UUID)", new Input
            {
                Value = cloudUserId,
                ValueChanged = v => cloudUserId = v,
                Placeholder = "00000000-0000-0000-0000-000000000000"
            }));
            nodes.Add(UiHelpers.Field("Auth Token (Stored strictly in Secret Store)", new Input
            {
                IsSensitive = true,
                Value = cloudAuthToken,
                ValueChanged = v => cloudAuthToken = v,
                Placeholder = "Optional bearer token (leave blank to keep stored)"
            }));
        }

        var actionButtons = new List<Node>
        {
            UiHelpers.Btn(busy ? "Syncing Vault..." : "Sync Vault Now", () => _ = SyncCloudNowAsync(host), ButtonVariant.Default, ButtonSize.Sm, disabled: busy)
        };
        if (signedIn || configured)
        {
            if (!confirmResetVault)
            {
                actionButtons.Add(UiHelpers.Btn("Reset Cloud Vault", () =>
                {
                    confirmResetVault = true;
                    Invalidate();
                }, ButtonVariant.Outline, ButtonSize.Sm, disabled: busy));
            }
            else
            {
                actionButtons.Add(UiHelpers.Btn("Confirm Reset Cloud Vault", () => _ = ResetCloudVaultAsync(host), ButtonVariant.Destructive, ButtonSize.Sm, disabled: busy));
                actionButtons.Add(UiHelpers.Btn("Cancel", () =>
                {
                    confirmResetVault = false;
                    Invalidate();
                }, ButtonVariant.Ghost, ButtonSize.Sm, disabled: busy));
            }
        }
        nodes.Add(UiHelpers.Box("mln-aw-row", actionButtons));

        if (!string.IsNullOrWhiteSpace(feedback))
            nodes.Add(UiHelpers.Box("mln-aw-ok-box", new UIText(feedback)));
        if (!string.IsNullOrWhiteSpace(error) && !string.Equals(error, status?.Message, StringComparison.Ordinal))
            nodes.Add(UiHelpers.Box("mln-aw-error-box", new UIText(error)));
        return UiHelpers.ScrollBox("mln-aw-col mln-aw-dialog-scroll", nodes);
    }

    Div BuildSpecTab(MailienAwAuiHost host)
    {
        SyncSpecDraftFromState(host);

        var (isValid, parseError, validation, parsedSpec) = ValidateDraftYaml(yamlDraft);
        var nodes = new List<Node>();

        var activeOverlays = host.State.ActiveOverlayPacks;
        if (activeOverlays.Count > 0)
        {
            var overlayChips = activeOverlays
                .Select(p => (Node)UiHelpers.Chip(p.Name, BadgeVariant.Secondary))
                .ToList();
            nodes.Add(UiHelpers.Box("mln-aw-ok-box",
                UiHelpers.Box("mln-aw-col",
                    UiHelpers.Label($"Active add-on packs ({activeOverlays.Count}) · Effective workspace: {host.State.ActiveSpec.Perspectives.Count} perspectives · {host.State.ActiveSpec.Lenses.Count} lenses · {host.State.ActiveSpec.Rules.Count} rules"),
                    UiHelpers.Box("mln-aw-tag-row", overlayChips))));
        }

        nodes.Add(
            UiHelpers.Field("Active Base WorkspaceSpec YAML", new Textarea
            {
                Class = "mln-aw-yaml-editor",
                Rows = 16,
                Value = yamlDraft,
                ValueChanged = v =>
                {
                    yamlDraft = v;
                    yamlError = null;
                    yamlFeedback = null;
                    Invalidate();
                },
                Placeholder = "specVersion: 1\nmetadata:\n  name: My Workspace\n..."
            }));

        if (isValid && parsedSpec is not null)
        {
            nodes.Add(UiHelpers.Box("mln-aw-ok-box",
                new UIText($"Valid WorkspaceSpec · {parsedSpec.Perspectives.Count} perspectives · {parsedSpec.Lenses.Count} lenses · {parsedSpec.Rules.Count} rules")));
        }
        else
        {
            string errText = !string.IsNullOrWhiteSpace(parseError)
                ? parseError
                : string.Join("\n", (validation?.Errors ?? []).Select(e => $"{e.Code} @ {e.Path}: {e.Message}"));
            nodes.Add(UiHelpers.Box("mln-aw-error-box", new UIText(errText)));
        }

        if (validation is not null && validation.Warnings.Count > 0)
        {
            string warnText = string.Join("\n", validation.Warnings.Select(w => $"Warning {w.Code} @ {w.Path}: {w.Message}"));
            nodes.Add(UiHelpers.Box("mln-aw-banner-warn", new UIText(warnText)));
        }

        nodes.Add(UiHelpers.Box("mln-aw-row",
            new Input
            {
                Class = "flex-1",
                Value = yamlSummary,
                ValueChanged = v => yamlSummary = v,
                Placeholder = "Summary (e.g. Added custom perspective)"
            },
            UiHelpers.Btn("Apply YAML", () => ApplySpecYaml(host), ButtonVariant.Default, ButtonSize.Sm, disabled: !isValid || busy),
            UiHelpers.Btn("Save as Pack", host.State.OpenPackPickerForSave, ButtonVariant.Outline, ButtonSize.Sm, disabled: busy),
            UiHelpers.Btn(busy ? "Running..." : "Run Rules", () => _ = RunRulesNowAsync(host), ButtonVariant.Secondary, ButtonSize.Sm, disabled: busy),
            UiHelpers.Btn("Format", FormatSpecYaml, ButtonVariant.Outline, ButtonSize.Sm, disabled: busy),
            UiHelpers.Btn("Reset Draft", () => ResetSpecDraft(host), ButtonVariant.Outline, ButtonSize.Sm, disabled: busy)));

        if (!string.IsNullOrWhiteSpace(yamlFeedback))
            nodes.Add(UiHelpers.Box("mln-aw-ok-box", new UIText(yamlFeedback)));
        if (!string.IsNullOrWhiteSpace(yamlError))
            nodes.Add(UiHelpers.Box("mln-aw-error-box", new UIText(yamlError)));

        nodes.Add(UiHelpers.Label("Persisted Revision History", "mln-aw-section-label"));

        var revItems = new List<Node>();
        foreach (var entry in host.State.History.OrderByDescending(e => e.Index))
        {
            bool isActive = entry.Index == host.State.HistoryIndex;
            string shortSha = entry.Sha256.Length > 8 ? entry.Sha256[..8] : entry.Sha256;
            string ts = entry.Timestamp.ToLocalTime().ToString("g", CultureInfo.InvariantCulture);

            var badges = new List<Node>();
            if (isActive)
                badges.Add(UiHelpers.Chip("Active", BadgeVariant.Default));
            badges.Add(UiHelpers.Chip(entry.Source, BadgeVariant.Secondary));
            badges.Add(UiHelpers.Label(ts, "mln-aw-muted"));
            badges.Add(UiHelpers.Chip(shortSha, BadgeVariant.Outline));

            int capturedIndex = entry.Index;
            string capturedSummary = entry.Summary;
            revItems.Add(UiHelpers.Box(isActive ? "mln-aw-rev-item active" : "mln-aw-rev-item",
                UiHelpers.Box("mln-aw-col",
                    UiHelpers.Box("mln-aw-tag-row", badges),
                    UiHelpers.Label(entry.Summary, "mln-aw-thread-subject")),
                UiHelpers.Btn("Restore", () => RestoreRevision(host, capturedIndex, capturedSummary), ButtonVariant.Outline, ButtonSize.Xs, disabled: isActive || busy)));
        }

        nodes.Add(UiHelpers.ScrollBox("mln-aw-rev-list", revItems));
        return UiHelpers.ScrollBox("mln-aw-col mln-aw-dialog-scroll", nodes);
    }

    static (bool IsValid, string? ParseError, SpecValidationResult? Result, WorkspaceSpec? Spec) ValidateDraftYaml(string draft)
    {
        if (string.IsNullOrWhiteSpace(draft))
            return (false, "YAML cannot be empty.", null, null);

        try
        {
            var parsed = WorkspaceSpecCodec.DeserializeYaml(draft);
            var validation = WorkspaceSpecValidator.Validate(parsed);
            return (validation.IsValid, null, validation, parsed);
        }
        catch (Exception ex)
        {
            return (false, $"YAML parse error: {ex.Message}", null, null);
        }
    }

    void ApplySpecYaml(MailienAwAuiHost host)
    {
        string summary = string.IsNullOrWhiteSpace(yamlSummary) ? "Edited WorkspaceSpec YAML" : yamlSummary.Trim();
        var res = host.State.ApplySpecYaml(yamlDraft, summary, "yaml-editor");
        if (!res.IsValid)
        {
            yamlError = string.Join("\n", res.Errors.Select(e => $"{e.Code} @ {e.Path}: {e.Message}"));
            yamlFeedback = null;
        }
        else
        {
            lastSyncedSpecYaml = host.State.ActiveSpecYaml;
            yamlDraft = lastSyncedSpecYaml;
            yamlSummary = string.Empty;
            yamlError = null;
            yamlFeedback = $"Applied revision: {summary}";
            host.ShowToast("Workspace spec applied", summary, ToastVariant.Success);
        }
        Invalidate();
    }

    void FormatSpecYaml()
    {
        try
        {
            var parsed = WorkspaceSpecCodec.DeserializeYaml(yamlDraft);
            yamlDraft = WorkspaceSpecCodec.SerializeYaml(parsed);
            yamlError = null;
            yamlFeedback = "Formatted YAML.";
        }
        catch (Exception ex)
        {
            yamlError = $"Cannot format invalid YAML: {ex.Message}";
            yamlFeedback = null;
        }
        Invalidate();
    }

    void ResetSpecDraft(MailienAwAuiHost host)
    {
        lastSyncedSpecYaml = host.State.ActiveSpecYaml;
        yamlDraft = lastSyncedSpecYaml;
        yamlError = null;
        yamlFeedback = "Draft reset to active spec.";
        Invalidate();
    }

    async Task RunRulesNowAsync(MailienAwAuiHost host)
    {
        busy = true;
        yamlError = null;
        yamlFeedback = null;
        Invalidate();
        try
        {
            var report = await host.Settings.RunWorkspaceRulesAsync(reprocessDeclined: false).ConfigureAwait(false);
            string summary = report.FormatSummary();
            yamlFeedback = summary;
            MailienAwAuiHost.PostToUi(Root, () =>
            {
                host.State.RaiseDataChanged();
                host.ShowToast("Rules completed", summary, report.HasErrors ? ToastVariant.Info : ToastVariant.Success);
            });
        }
        catch (Exception ex)
        {
            yamlError = ex.Message;
            MailienAwAuiHost.PostToUi(Root, () => host.ShowErrorToastWithLogsAction("Rule run failed", ex.Message));
        }
        finally
        {
            busy = false;
            MailienAwAuiHost.PostToUi(Root, Invalidate);
        }
    }

    void RestoreRevision(MailienAwAuiHost host, int index, string summary)
    {
        if (host.State.RestoreHistoryIndex(index))
        {
            lastSyncedSpecYaml = host.State.ActiveSpecYaml;
            yamlDraft = lastSyncedSpecYaml;
            yamlError = null;
            yamlFeedback = $"Restored: {summary}";
            host.ShowToast("Revision restored", summary, ToastVariant.Info);
        }
        else
        {
            yamlError = $"Could not restore revision: {summary}";
            yamlFeedback = null;
        }
        Invalidate();
    }

    Div BuildSecurityTab(MailienAwAuiHost host)
    {
        var nodes = new List<Node>
        {
            UiHelpers.Box("mln-aw-row",
                new Switch { Id = "aw-scam-local", Checked = scamShieldEnabled, CheckedChanged = v => { scamShieldEnabled = v; Invalidate(); } },
                new Label { For = "aw-scam-local", Children = [new UIText("Enable Scam Shield local heuristics")] }),
            UiHelpers.Box("mln-aw-row",
                new Switch { Id = "aw-scam-ai", Checked = scamAiEscalation, CheckedChanged = v => { scamAiEscalation = v; Invalidate(); } },
                new Label { For = "aw-scam-ai", Children = [new UIText("Escalate suspicious mail to configured AI client")] }),
            UiHelpers.Box("mln-aw-row",
                new Switch { Id = "aw-notifications", Checked = notificationsEnabled, CheckedChanged = v => { notificationsEnabled = v; Invalidate(); } },
                new Label { For = "aw-notifications", Children = [new UIText("Desktop notifications for new emails & verification codes")] }),
            UiHelpers.Box("mln-aw-row",
                new Switch { Id = "aw-mcp", Checked = mcpEnabled, CheckedChanged = v => { mcpEnabled = v; Invalidate(); } },
                new Label { For = "aw-mcp", Children = [new UIText("Enable local MCP server (mailien --mcp)")] }),
            UiHelpers.Btn("Save Security & MCP Settings", () => _ = host.RunUiAsync(Root, async () =>
            {
                await host.Settings.SaveSecurityMcpSettingsAsync(new UiSecurityMcpSettings(scamShieldEnabled, scamAiEscalation, mcpEnabled, notificationsEnabled)).ConfigureAwait(false);
                feedback = "Security and MCP settings saved.";
            }, Invalidate), ButtonVariant.Default),
            UiHelpers.Label("MCP Client Configuration (stdio)", "mln-aw-section-label"),
            UiHelpers.Box("mln-aw-code", new UIText(McpSnippetJson))
        };
        if (!string.IsNullOrWhiteSpace(feedback))
            nodes.Add(UiHelpers.Box("mln-aw-ok-box", new UIText(feedback)));
        return UiHelpers.Box("mln-aw-col", nodes);
    }

    Div BuildAccountCredentialEditor(MailienAwAuiHost host, UiAccountSummary acct)
    {
        string provider = acct.Provider.Trim().ToLowerInvariant();
        bool isJmap = provider is "jmap" or "fastmail_jmap" or "fastmail";
        bool isGmailOAuth = provider is "gmail_oauth" or "gmail_api";

        var inputs = new List<Node>();
        if (isJmap)
        {
            inputs.Add(UiHelpers.Field("New JMAP API token", new Input
            {
                IsSensitive = true,
                Placeholder = "Paste Fastmail JMAP API token...",
                Value = editSecret,
                ValueChanged = v => editSecret = v
            }));
            inputs.Add(UiHelpers.Field("CalDAV/CardDAV app password (optional)", new Input
            {
                IsSensitive = true,
                Placeholder = "Leave blank to keep existing",
                Value = editDavSecret,
                ValueChanged = v => editDavSecret = v
            }));
        }
        else if (isGmailOAuth)
        {
            inputs.Add(UiHelpers.Field("OAuth access token (optional if refresh + client JSON provided)", new Input
            {
                IsSensitive = true,
                Placeholder = "Paste Gmail OAuth access token...",
                Value = editSecret,
                ValueChanged = v => editSecret = v
            }));
            inputs.Add(UiHelpers.Field("OAuth refresh token (optional)", new Input
            {
                IsSensitive = true,
                Placeholder = "Paste Gmail OAuth refresh token...",
                Value = editRefreshToken,
                ValueChanged = v => editRefreshToken = v
            }));
            inputs.Add(UiHelpers.Field("OAuth client JSON (optional)", new Textarea
            {
                Rows = 3,
                Placeholder = /*lang=json,strict*/ "{\"installed\":{\"client_id\":\"...\",\"client_secret\":\"...\"}}",
                Value = editOAuthClientJson,
                ValueChanged = v => editOAuthClientJson = v
            }));
        }
        else
        {
            inputs.Add(UiHelpers.Field("New IMAP / SMTP password", new Input
            {
                IsSensitive = true,
                Placeholder = "Paste app password or mailbox password...",
                Value = editSecret,
                ValueChanged = v => editSecret = v
            }));
            inputs.Add(UiHelpers.Field("CalDAV/CardDAV password (optional)", new Input
            {
                IsSensitive = true,
                Placeholder = "Leave blank to keep existing",
                Value = editDavSecret,
                ValueChanged = v => editDavSecret = v
            }));
        }

        inputs.Add(UiHelpers.Box("mln-aw-row",
            UiHelpers.Btn(busy ? "Saving..." : "Save & Test", () => _ = SaveAccountCredentialsAsync(host, acct.Id), ButtonVariant.Default, ButtonSize.Sm, disabled: busy),
            UiHelpers.Btn("Cancel", CancelEditCredentials, ButtonVariant.Ghost, ButtonSize.Sm, disabled: busy)));

        return UiHelpers.Box("mln-aw-col", inputs);
    }

    Div BuildLogsTab(MailienAwAuiHost host)
    {
        var nodes = new List<Node>();

        var diag = secretStoreDiag;
        bool diagAvailable = diag?.IsAvailable ?? false;
        var keyringNodes = new List<Node>
        {
            UiHelpers.Box("mln-aw-thread-top",
                UiHelpers.Label("OS Keyring / Secret Store", "mln-aw-thread-sender"),
                UiHelpers.Chip(diag is null ? "Checking..." : (diagAvailable ? "Available" : "Unavailable"),
                    diagAvailable ? BadgeVariant.Default : BadgeVariant.Destructive)),
            UiHelpers.Label($"Backend: {diag?.Backend ?? "Checking..."}", "mln-aw-muted")
        };
        if (!string.IsNullOrWhiteSpace(diag?.LastError))
            keyringNodes.Add(UiHelpers.Box("mln-aw-error-box", new UIText(diag.LastError)));
        nodes.Add(UiHelpers.Box("mln-aw-message-card", keyringNodes));

        var failingAccounts = accounts
            .Where(a => a.Enabled && !string.IsNullOrWhiteSpace(a.LastError))
            .ToList();
        if (failingAccounts.Count > 0)
        {
            var acctNodes = new List<Node>
            {
                UiHelpers.Box("mln-aw-thread-top",
                    UiHelpers.Label($"Failing Accounts ({failingAccounts.Count})", "mln-aw-thread-sender"),
                    UiHelpers.Btn("Open Accounts", () =>
                    {
                        tab = "accounts";
                        host.State.ToggleSettings(true, "accounts");
                        Invalidate();
                    }, ButtonVariant.Outline, ButtonSize.Xs))
            };
            foreach (var acct in failingAccounts)
            {
                acctNodes.Add(UiHelpers.Box("mln-aw-error-box",
                    new UIText($"{acct.Email} ({acct.Provider}): {acct.LastError}")));
            }
            nodes.Add(UiHelpers.Box("mln-aw-message-card", acctNodes));
        }

        nodes.Add(UiHelpers.Box("mln-aw-row",
            UiHelpers.Label($"Error Log ({errorLogs.Count})", "mln-aw-section-label"),
            UiHelpers.Btn("Refresh", () => _ = RefreshLogsAsync(host), ButtonVariant.Outline, ButtonSize.Sm, disabled: busy),
            UiHelpers.Btn("Clear Logs", () => _ = ClearLogsAsync(host), ButtonVariant.Destructive, ButtonSize.Sm, disabled: busy || errorLogs.Count == 0)));

        if (errorLogs.Count == 0)
        {
            nodes.Add(UiHelpers.Box("mln-aw-empty", new UIText("No errors logged.")));
        }
        else
        {
            foreach (var entry in errorLogs)
            {
                var chips = new List<Node>
                {
                    UiHelpers.Chip(entry.Severity.ToUpperInvariant(),
                        string.Equals(entry.Severity, "error", StringComparison.OrdinalIgnoreCase)
                            ? BadgeVariant.Destructive
                            : BadgeVariant.Secondary),
                    UiHelpers.Chip(entry.Scope, BadgeVariant.Outline),
                    UiHelpers.Label(entry.CreatedAt.ToLocalTime().ToString("g", CultureInfo.InvariantCulture), "mln-aw-muted")
                };
                if (!string.IsNullOrWhiteSpace(entry.AccountId))
                    chips.Add(UiHelpers.Chip(entry.AccountId, BadgeVariant.Secondary));

                var entryNodes = new List<Node>
                {
                    UiHelpers.Box("mln-aw-tag-row", chips),
                    UiHelpers.Label(entry.Message, "mln-aw-thread-subject")
                };
                if (!string.IsNullOrWhiteSpace(entry.Detail))
                    entryNodes.Add(UiHelpers.Box("mln-aw-code", new UIText(entry.Detail)));

                nodes.Add(UiHelpers.Box("mln-aw-message-card", entryNodes));
            }
        }

        if (!string.IsNullOrWhiteSpace(feedback))
            nodes.Add(UiHelpers.Box("mln-aw-ok-box", new UIText(feedback)));
        if (!string.IsNullOrWhiteSpace(error))
            nodes.Add(UiHelpers.Box("mln-aw-error-box", new UIText(error)));

        return UiHelpers.ScrollBox("mln-aw-col mln-aw-dialog-scroll", nodes);
    }

    void BeginEditCredentials(string accountId)
    {
        editingAccountId = accountId;
        editSecret = string.Empty;
        editDavSecret = string.Empty;
        editRefreshToken = string.Empty;
        editOAuthClientJson = string.Empty;
        feedback = null;
        error = null;
        Invalidate();
    }

    void CancelEditCredentials()
    {
        editingAccountId = null;
        editSecret = string.Empty;
        editDavSecret = string.Empty;
        editRefreshToken = string.Empty;
        editOAuthClientJson = string.Empty;
        Invalidate();
    }

    async Task SaveAccountCredentialsAsync(MailienAwAuiHost host, string accountId)
    {
        busy = true;
        feedback = null;
        error = null;
        Invalidate();
        try
        {
            var req = new UiUpdateAccountCredentialsRequest(
                AccountId: accountId,
                Secret: NullIfBlank(editSecret),
                DavSecret: NullIfBlank(editDavSecret),
                RefreshToken: NullIfBlank(editRefreshToken),
                OAuthClientJson: NullIfBlank(editOAuthClientJson));
            var (ok, saveMsg) = await host.Settings.UpdateAccountCredentialsAsync(req).ConfigureAwait(false);
            if (!ok)
            {
                error = saveMsg;
                MailienAwAuiHost.PostToUi(Root, () =>
                    host.ShowErrorToastWithLogsAction("Credential update failed", saveMsg));
                return;
            }

            editingAccountId = null;
            editSecret = string.Empty;
            editDavSecret = string.Empty;
            editRefreshToken = string.Empty;
            editOAuthClientJson = string.Empty;

            var (testOk, testMsg) = await host.Settings.TestAccountConnectionAsync(accountId).ConfigureAwait(false);
            accounts = await host.Settings.GetAccountsAsync().ConfigureAwait(false);
            errorLogs = await host.Settings.GetErrorLogsAsync().ConfigureAwait(false);
            secretStoreDiag = await host.Settings.GetSecretStoreDiagnosticsAsync().ConfigureAwait(false);
            if (testOk)
            {
                feedback = $"{saveMsg} {testMsg}";
                MailienAwAuiHost.PostToUi(Root, () =>
                {
                    host.State.RaiseDataChanged();
                    host.ShowToast("Credentials updated", feedback, ToastVariant.Success);
                });
            }
            else
            {
                error = $"{saveMsg} Connection test failed: {testMsg}";
                MailienAwAuiHost.PostToUi(Root, () =>
                {
                    host.State.RaiseDataChanged();
                    host.ShowErrorToastWithLogsAction("Credentials saved, test failed", testMsg);
                });
            }
        }
        catch (Exception ex)
        {
            error = ex.Message;
            MailienAwAuiHost.PostToUi(Root, () =>
                host.ShowErrorToastWithLogsAction("Credential update error", ex.Message));
        }
        finally
        {
            busy = false;
            MailienAwAuiHost.PostToUi(Root, Invalidate);
        }
    }

    async Task RefreshLogsAsync(MailienAwAuiHost host)
    {
        busy = true;
        Invalidate();
        try
        {
            accounts = await host.Settings.GetAccountsAsync().ConfigureAwait(false);
            errorLogs = await host.Settings.GetErrorLogsAsync().ConfigureAwait(false);
            secretStoreDiag = await host.Settings.GetSecretStoreDiagnosticsAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        finally
        {
            busy = false;
            MailienAwAuiHost.PostToUi(Root, Invalidate);
        }
    }

    async Task ClearLogsAsync(MailienAwAuiHost host)
    {
        busy = true;
        feedback = null;
        error = null;
        Invalidate();
        try
        {
            await host.Settings.ClearErrorLogsAsync().ConfigureAwait(false);
            errorLogs = await host.Settings.GetErrorLogsAsync().ConfigureAwait(false);
            feedback = "Error logs cleared.";
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        finally
        {
            busy = false;
            MailienAwAuiHost.PostToUi(Root, Invalidate);
        }
    }

    AiClientConfig DraftAi() => new(
        Provider: aiProvider,
        Model: aiModel,
        BaseUrl: aiBaseUrl,
        Enabled: aiEnabled && aiProvider != AiProviderKind.None,
        HasApiKey: aiHasSavedKey && !clearApiKey);

    async Task TestConnectionAsync(MailienAwAuiHost host)
    {
        busy = true;
        feedback = null;
        error = null;
        testResult = null;
        Invalidate();
        try
        {
            string? overrideKey = string.IsNullOrWhiteSpace(aiApiKeyInput) ? null : aiApiKeyInput;
            testResult = await host.Settings.TestAiConnectionAsync(DraftAi(), overrideKey).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        finally
        {
            busy = false;
            MailienAwAuiHost.PostToUi(Root, Invalidate);
        }
    }

    async Task SaveAiAsync(MailienAwAuiHost host)
    {
        busy = true;
        feedback = null;
        error = null;
        Invalidate();
        try
        {
            string? overrideKey = string.IsNullOrWhiteSpace(aiApiKeyInput) ? null : aiApiKeyInput;
            await host.Settings.SaveAiConfigAsync(DraftAi(), overrideKey, clearApiKey).ConfigureAwait(false);
            if (clearDecisionsApiKey || !string.IsNullOrWhiteSpace(decisionsApiKeyInput))
                await host.Settings.SaveGeminiDecisionsApiKeyAsync(decisionsApiKeyInput, clearDecisionsApiKey).ConfigureAwait(false);
            var reloaded = await host.Settings.GetAiConfigAsync().ConfigureAwait(false);
            aiProvider = AiProviderKind.Normalize(reloaded.Provider);
            aiModel = reloaded.Model;
            aiBaseUrl = reloaded.BaseUrl;
            aiEnabled = reloaded.Enabled;
            aiHasSavedKey = reloaded.HasApiKey;
            aiApiKeyInput = string.Empty;
            clearApiKey = false;
            (hasDedicatedDecisionsKey, hasEffectiveDecisionsKey, decisionsKeySource) =
                await host.Settings.GetGeminiDecisionsKeyStatusAsync().ConfigureAwait(false);
            decisionsApiKeyInput = string.Empty;
            clearDecisionsApiKey = false;
            feedback = aiEnabled
                ? $"Saved {AiProviderKind.DisplayName(aiProvider)} ({aiModel}). Active immediately."
                : "AI client disabled.";
            MailienAwAuiHost.PostToUi(Root, () => host.ShowToast("AI settings saved", feedback, ToastVariant.Success));
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        finally
        {
            busy = false;
            MailienAwAuiHost.PostToUi(Root, Invalidate);
        }
    }

    async Task AddFastmailAsync(MailienAwAuiHost host)
    {
        feedback = null;
        error = null;
        if (string.IsNullOrWhiteSpace(fmEmail) || string.IsNullOrWhiteSpace(fmToken))
        {
            error = "Fastmail email and JMAP API token are required.";
            Invalidate();
            return;
        }
        busy = true;
        Invalidate();
        try
        {
            string? davSecret = string.IsNullOrWhiteSpace(fmDavSecret) ? null : fmDavSecret.Trim();
            var acct = await host.Settings.AddAccountAsync(new UiAddAccountRequest(
                fmEmail,
                fmName,
                "jmap",
                fmToken,
                "https://api.fastmail.com/jmap/session",
                DavSecret: davSecret)).ConfigureAwait(false);
            fmEmail = string.Empty;
            fmName = string.Empty;
            fmToken = string.Empty;
            fmDavSecret = string.Empty;
            accounts = await host.Settings.GetAccountsAsync().ConfigureAwait(false);
            feedback = $"Added Fastmail account {acct.Email}.";
            MailienAwAuiHost.PostToUi(Root, host.State.RaiseDataChanged);
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        finally
        {
            busy = false;
            MailienAwAuiHost.PostToUi(Root, Invalidate);
        }
    }

    async Task AddGmailAsync(MailienAwAuiHost host)
    {
        feedback = null;
        error = null;
        if (string.IsNullOrWhiteSpace(gmEmail) || string.IsNullOrWhiteSpace(gmAppPassword))
        {
            error = "Gmail address and app password are required.";
            Invalidate();
            return;
        }
        busy = true;
        Invalidate();
        try
        {
            var acct = await host.Settings.AddAccountAsync(new UiAddAccountRequest(gmEmail, gmName, "imap", gmAppPassword, "imap.gmail.com")).ConfigureAwait(false);
            gmEmail = string.Empty;
            gmName = string.Empty;
            gmAppPassword = string.Empty;
            accounts = await host.Settings.GetAccountsAsync().ConfigureAwait(false);
            feedback = $"Added Gmail account {acct.Email}.";
            MailienAwAuiHost.PostToUi(Root, host.State.RaiseDataChanged);
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        finally
        {
            busy = false;
            MailienAwAuiHost.PostToUi(Root, Invalidate);
        }
    }

    async Task AddGmailOAuthAsync(MailienAwAuiHost host)
    {
        feedback = null;
        error = null;
        if (string.IsNullOrWhiteSpace(gmOAuthEmail) || string.IsNullOrWhiteSpace(gmOAuthToken))
        {
            error = "Gmail address and OAuth access token are required.";
            Invalidate();
            return;
        }
        busy = true;
        Invalidate();
        try
        {
            var acct = await host.Settings.AddAccountAsync(new UiAddAccountRequest(
                gmOAuthEmail,
                gmOAuthName,
                "gmail_oauth",
                gmOAuthToken)).ConfigureAwait(false);
            gmOAuthEmail = string.Empty;
            gmOAuthName = string.Empty;
            gmOAuthToken = string.Empty;
            accounts = await host.Settings.GetAccountsAsync().ConfigureAwait(false);
            feedback = $"Added Gmail OAuth account {acct.Email}.";
            MailienAwAuiHost.PostToUi(Root, host.State.RaiseDataChanged);
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        finally
        {
            busy = false;
            MailienAwAuiHost.PostToUi(Root, Invalidate);
        }
    }

    async Task AddCustomAccountAsync(MailienAwAuiHost host)
    {
        feedback = null;
        error = null;
        if (string.IsNullOrWhiteSpace(customEmail) || string.IsNullOrWhiteSpace(customImapServer) || string.IsNullOrWhiteSpace(customPassword))
        {
            error = "Email, IMAP host, and password are required for custom accounts.";
            Invalidate();
            return;
        }
        busy = true;
        Invalidate();
        try
        {
            var acct = await host.Settings.AddAccountAsync(new UiAddAccountRequest(
                customEmail,
                customName,
                "imap_smtp",
                customPassword,
                customImapServer.Trim(),
                NullIfBlank(customCalDavUrl),
                NullIfBlank(customCardDavUrl),
                NullIfBlank(customDavSecret))).ConfigureAwait(false);
            customEmail = string.Empty;
            customName = string.Empty;
            customImapServer = string.Empty;
            customPassword = string.Empty;
            customCalDavUrl = string.Empty;
            customCardDavUrl = string.Empty;
            customDavSecret = string.Empty;
            accounts = await host.Settings.GetAccountsAsync().ConfigureAwait(false);
            feedback = $"Added custom account {acct.Email}.";
            MailienAwAuiHost.PostToUi(Root, host.State.RaiseDataChanged);
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        finally
        {
            busy = false;
            MailienAwAuiHost.PostToUi(Root, Invalidate);
        }
    }

    async Task TestAccountAsync(MailienAwAuiHost host, string id)
    {
        busy = true;
        feedback = null;
        error = null;
        Invalidate();
        try
        {
            var (ok, message) = await host.Settings.TestAccountConnectionAsync(id).ConfigureAwait(false);
            if (ok)
                feedback = message;
            else
                error = message;
            MailienAwAuiHost.PostToUi(Root, () =>
            {
                if (ok)
                    host.ShowToast("Connection OK", message, ToastVariant.Success);
                else
                    host.ShowErrorToastWithLogsAction("Connection failed", message);
            });
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        finally
        {
            busy = false;
            MailienAwAuiHost.PostToUi(Root, Invalidate);
        }
    }

    async Task SyncAccountAsync(MailienAwAuiHost host, string id)
    {
        busy = true;
        feedback = null;
        error = null;
        Invalidate();
        try
        {
            string message = await host.Settings.SyncAccountAsync(id).ConfigureAwait(false);
            accounts = await host.Settings.GetAccountsAsync().ConfigureAwait(false);
            errorLogs = await host.Settings.GetErrorLogsAsync().ConfigureAwait(false);
            var syncedAcct = accounts.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.Ordinal));
            bool hasError = message.StartsWith("Sync failed:", StringComparison.OrdinalIgnoreCase)
                           || !string.IsNullOrWhiteSpace(syncedAcct?.LastError);
            if (hasError)
            {
                error = !string.IsNullOrWhiteSpace(syncedAcct?.LastError) ? syncedAcct.LastError : message;
                feedback = null;
            }
            else
            {
                feedback = message;
                error = null;
            }

            MailienAwAuiHost.PostToUi(Root, () =>
            {
                host.State.RaiseDataChanged();
                if (hasError)
                    host.ShowErrorToastWithLogsAction("Account sync error", error);
                else
                    host.ShowToast("Account synced", message, ToastVariant.Info);
            });
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        finally
        {
            busy = false;
            MailienAwAuiHost.PostToUi(Root, Invalidate);
        }
    }

    async Task RemoveAccountAsync(MailienAwAuiHost host, string id)
    {
        busy = true;
        feedback = null;
        error = null;
        Invalidate();
        try
        {
            await host.Settings.RemoveAccountAsync(id).ConfigureAwait(false);
            accounts = await host.Settings.GetAccountsAsync().ConfigureAwait(false);
            feedback = "Account removed.";
            MailienAwAuiHost.PostToUi(Root, host.State.RaiseDataChanged);
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        finally
        {
            busy = false;
            MailienAwAuiHost.PostToUi(Root, Invalidate);
        }
    }

    async Task SaveCloudSettingsAsync(MailienAwAuiHost host)
    {
        busy = true;
        feedback = null;
        error = null;
        Invalidate();
        try
        {
            await host.Settings.SaveCloudSettingsAsync(new UiCloudSettings(cloudServerUrl)).ConfigureAwait(false);
            cloudStatus = await host.Settings.GetCloudSyncStatusAsync().ConfigureAwait(false);
            feedback = "Cloud sync URL saved.";
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        finally
        {
            busy = false;
            MailienAwAuiHost.PostToUi(Root, Invalidate);
        }
    }

    async Task SendCloudCodeAsync(MailienAwAuiHost host)
    {
        busy = true;
        feedback = null;
        error = null;
        confirmResetVault = false;
        Invalidate();
        try
        {
            await host.Settings.SaveCloudSettingsAsync(new UiCloudSettings(cloudServerUrl)).ConfigureAwait(false);
            var res = await host.Settings.StartCloudSignInAsync(cloudAuthEmail, cloudServerUrl).ConfigureAwait(false);
            if (res.Ok && !string.IsNullOrWhiteSpace(res.ChallengeId))
            {
                cloudChallengeId = res.ChallengeId;
                cloudOtpCode = string.Empty;
                feedback = res.Message ?? "Verification code sent. Check your email.";
            }
            else
            {
                error = res.Message ?? "Failed to send sign-in code.";
            }
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        finally
        {
            busy = false;
            MailienAwAuiHost.PostToUi(Root, Invalidate);
        }
    }

    async Task VerifyCloudCodeAsync(MailienAwAuiHost host)
    {
        busy = true;
        feedback = null;
        error = null;
        confirmResetVault = false;
        Invalidate();
        try
        {
            await host.Settings.SaveCloudSettingsAsync(new UiCloudSettings(cloudServerUrl)).ConfigureAwait(false);
            var status = await host.Settings.VerifyCloudSignInAsync(
                cloudChallengeId,
                cloudOtpCode,
                NullIfBlank(cloudPassphrase),
                cloudServerUrl).ConfigureAwait(false);
            cloudStatus = status;
            if (status.Ok)
            {
                cloudChallengeId = string.Empty;
                cloudOtpCode = string.Empty;
                if (!string.IsNullOrWhiteSpace(cloudPassphrase))
                    cloudPassphrase = string.Empty;
                feedback = status.Message ?? "Signed in to cloud sync.";
                MailienAwAuiHost.PostToUi(Root, () =>
                {
                    host.State.RaiseDataChanged();
                    host.ShowToast("Cloud sync signed in", feedback, ToastVariant.Success);
                });
            }
            else
            {
                error = status.Message ?? "Sign-in verification failed.";
            }
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        finally
        {
            busy = false;
            MailienAwAuiHost.PostToUi(Root, Invalidate);
        }
    }

    async Task SignOutCloudAsync(MailienAwAuiHost host)
    {
        busy = true;
        feedback = null;
        error = null;
        confirmResetVault = false;
        Invalidate();
        try
        {
            cloudStatus = await host.Settings.SignOutCloudAsync().ConfigureAwait(false);
            cloudChallengeId = string.Empty;
            cloudOtpCode = string.Empty;
            cloudAuthToken = string.Empty;
            cloudUserId = string.Empty;
            cloudPassphrase = string.Empty;
            feedback = cloudStatus.Message ?? "Signed out of cloud sync.";
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        finally
        {
            busy = false;
            MailienAwAuiHost.PostToUi(Root, Invalidate);
        }
    }

    async Task ResetCloudVaultAsync(MailienAwAuiHost host)
    {
        busy = true;
        feedback = null;
        error = null;
        confirmResetVault = false;
        Invalidate();
        try
        {
            var status = await host.Settings.ResetCloudVaultAsync().ConfigureAwait(false);
            cloudStatus = status;
            if (status.Ok)
                feedback = status.Message ?? "Cloud vault cleared.";
            else
                error = status.Message ?? "Failed to reset cloud vault.";
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        finally
        {
            busy = false;
            MailienAwAuiHost.PostToUi(Root, Invalidate);
        }
    }

    async Task SyncCloudNowAsync(MailienAwAuiHost host)
    {
        busy = true;
        feedback = null;
        error = null;
        confirmResetVault = false;
        Invalidate();
        try
        {
            await host.Settings.SaveCloudSettingsAsync(new UiCloudSettings(cloudServerUrl)).ConfigureAwait(false);
            var status = await host.Settings.SyncCloudNowAsync(
                NullIfBlank(cloudPassphrase),
                NullIfBlank(cloudAuthToken),
                NullIfBlank(cloudUserId)).ConfigureAwait(false);
            cloudStatus = status;
            if (status.Ok)
            {
                cloudPassphrase = string.Empty;
                cloudAuthToken = string.Empty;
                feedback = status.Message ?? $"Vault synced (seq {status.LastSeq}).";
                MailienAwAuiHost.PostToUi(Root, () =>
                {
                    host.State.RaiseDataChanged();
                    host.ShowToast("Vault synced", feedback, ToastVariant.Success);
                });
            }
            else
            {
                error = status.Message ?? "Cloud sync failed.";
                MailienAwAuiHost.PostToUi(Root, () =>
                    host.ShowToast("Cloud sync failed", error, ToastVariant.Error));
            }
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        finally
        {
            busy = false;
            MailienAwAuiHost.PostToUi(Root, Invalidate);
        }
    }

    static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

public sealed partial class PackPickerDialog : Component
{
    MailienAwAuiHost? host;
    bool showSaveForm;
    string packName = string.Empty;
    string packSlug = string.Empty;
    bool nameEditedManually;
    bool slugEditedManually;
    bool descEditedManually;
    bool tagsEditedManually;
    string packDescription = string.Empty;
    string packTags = string.Empty;
    bool saveCurrentViewOnly;
    bool includeRulesAndLenses = true;
    bool includeOverlays = true;
    string? saveError;

    protected override void OnMount()
    {
        host = Use<MailienAwAuiHost>();
        host.State.Changed += OnStateChanged;
        host.State.PackCatalog.CatalogChanged += OnStateChanged;
        if (host.State.ConsumePackPickerStartInSaveMode())
        {
            BeginSaveForm(host);
            Invalidate();
        }
    }

    protected override void OnUnmount()
    {
        if (host is not null)
        {
            host.State.Changed -= OnStateChanged;
            host.State.PackCatalog.CatalogChanged -= OnStateChanged;
        }
    }

    void OnStateChanged() => MailienAwAuiHost.PostToUi(Root, () =>
                                  {
                                      if (host is not null && host.State.ConsumePackPickerStartInSaveMode())
                                          BeginSaveForm(host);
                                      Invalidate();
                                  });

    void BeginSaveForm(MailienAwAuiHost host)
    {
        showSaveForm = true;
        saveError = null;
        nameEditedManually = false;
        slugEditedManually = false;
        descEditedManually = false;
        tagsEditedManually = false;

        bool isBuiltInBase = host.State.PackCatalog.IsBuiltInSlug(host.State.BaseSpec.Metadata.Slug);
        bool hasMultipleViews = host.State.BaseSpec.Perspectives.Count > 1;
        var activeView = host.State.ActivePerspective;
        bool isOnSecondaryView = activeView is not null &&
                                host.State.BaseSpec.Perspectives.Count > 1 &&
                                !string.Equals(activeView.Id, host.State.BaseSpec.Perspectives[0].Id, StringComparison.Ordinal);

        // When sculpting a view (e.g. TweetDeck) on top of a built-in pack, default to saving just that view as a clean layout pack.
        saveCurrentViewOnly = activeView is not null && (isOnSecondaryView || (isBuiltInBase && hasMultipleViews));
        includeRulesAndLenses = !saveCurrentViewOnly;
        includeOverlays = includeRulesAndLenses && host.State.ActiveOverlayPacks.Count > 0;

        ApplySuggestedMetadata(host);
    }

    void ApplySuggestedMetadata(MailienAwAuiHost host)
    {
        var current = host.State.BaseSpec.Metadata;
        bool isBuiltInBase = host.State.PackCatalog.IsBuiltInSlug(current.Slug);
        var activeView = host.State.ActivePerspective;

        string suggestedName;
        string suggestedSlug;
        string suggestedDesc;
        string suggestedTags;

        if (saveCurrentViewOnly && activeView is not null)
        {
            suggestedName = string.IsNullOrWhiteSpace(activeView.Title) ? "Custom Layout" : activeView.Title.Trim();
            suggestedSlug = StarterPackCatalog.Slugify(suggestedName);
            if (string.IsNullOrEmpty(suggestedSlug) || host.State.PackCatalog.IsBuiltInSlug(suggestedSlug))
                suggestedSlug = StarterPackCatalog.Slugify($"{suggestedName}-layout");
            suggestedDesc = $"Custom layout pack for the {suggestedName} view.";
            suggestedTags = suggestedSlug;
        }
        else if (!isBuiltInBase && !string.IsNullOrWhiteSpace(current.Name))
        {
            suggestedName = current.Name.Trim();
            suggestedSlug = !string.IsNullOrWhiteSpace(current.Slug)
                ? current.Slug
                : StarterPackCatalog.Slugify(suggestedName);
            suggestedDesc = string.IsNullOrWhiteSpace(current.Description)
                ? $"Custom workspace pack with {host.State.BaseSpec.Perspectives.Count} view(s)."
                : current.Description;
            suggestedTags = string.Join(", ", current.Tags.Where(t => !string.Equals(t, "starter", StringComparison.OrdinalIgnoreCase)));
        }
        else
        {
            string baseTitle = activeView is not null && !string.IsNullOrWhiteSpace(activeView.Title)
                ? $"{activeView.Title.Trim()} Workspace"
                : "My Custom Workspace";
            suggestedName = baseTitle;
            suggestedSlug = StarterPackCatalog.Slugify(baseTitle);
            if (string.IsNullOrEmpty(suggestedSlug) || host.State.PackCatalog.IsBuiltInSlug(suggestedSlug))
                suggestedSlug = $"{suggestedSlug}-custom";
            suggestedDesc = $"Custom workspace pack with {host.State.BaseSpec.Perspectives.Count} view(s).";
            suggestedTags = "workspace";
        }

        if (!nameEditedManually)
            packName = suggestedName;
        if (!slugEditedManually)
            packSlug = suggestedSlug;
        if (!descEditedManually)
            packDescription = suggestedDesc;
        if (!tagsEditedManually)
            packTags = suggestedTags;
    }

    void SaveCurrentPack(MailienAwAuiHost host)
    {
        saveError = null;
        var tags = packTags
            .Split([',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

        string? onlyViewId = saveCurrentViewOnly ? host.State.ActivePerspective?.Id : null;
        var (ok, error, pack) = host.State.SaveCurrentWorkspaceAsPack(
            name: packName,
            slug: packSlug,
            description: packDescription,
            tags: tags.Count > 0 ? tags : null,
            includeOverlayRules: includeRulesAndLenses && includeOverlays,
            activateAfterSave: true,
            onlyPerspectiveId: onlyViewId,
            includeRulesAndLenses: includeRulesAndLenses);

        if (!ok || pack is null)
        {
            saveError = error ?? "Could not save custom pack.";
            Invalidate();
            return;
        }

        showSaveForm = false;
        host.ShowToast("Custom pack saved", $"{pack.Name} ({pack.Slug})", ToastVariant.Success);
        Invalidate();
    }

    protected override Node Build()
    {
        var host = this.host ??= Use<MailienAwAuiHost>();
        if (host.State.ConsumePackPickerStartInSaveMode())
            BeginSaveForm(host);

        string? baseSlug = host.State.BaseSpec.Metadata.Slug;
        var activeOverlays = host.State.ActiveOverlayPacks;
        var activeView = host.State.ActivePerspective;

        var summaryChips = new List<Node>
        {
            UiHelpers.Chip($"Layout: {host.State.BaseSpec.Metadata.Name}", BadgeVariant.Default)
        };
        foreach (var ov in activeOverlays)
            summaryChips.Add(UiHelpers.Chip($"+ {ov.Name}", BadgeVariant.Secondary));

        var topControls = UiHelpers.Box("mln-aw-thread-top",
            UiHelpers.Box("mln-aw-tag-row", summaryChips),
            UiHelpers.Btn(
                showSaveForm ? "Hide Save Form" : "Save Current as Pack",
                () =>
                {
                    if (showSaveForm)
                    {
                        showSaveForm = false;
                        saveError = null;
                    }
                    else
                    {
                        BeginSaveForm(host);
                    }
                    Invalidate();
                },
                showSaveForm ? ButtonVariant.Outline : ButtonVariant.Default,
                ButtonSize.Sm));

        var dialogBody = new List<Node>();
        if (showSaveForm)
        {
            var baseViews = host.State.BaseSpec.Perspectives;
            var savedViews = saveCurrentViewOnly && activeView is not null
                ? new[] { activeView }
                : [.. baseViews];
            int effectiveRuleCount = !includeRulesAndLenses
                ? 0
                : (includeOverlays ? host.State.ActiveSpec.Rules.Count : host.State.BaseSpec.Rules.Count);
            int effectiveLensCount = !includeRulesAndLenses
                ? 0
                : (includeOverlays ? host.State.ActiveSpec.Lenses.Count : host.State.BaseSpec.Lenses.Count);
            string savedViewNames = string.Join(", ", savedViews.Select(v => v.Title));
            string previewSummary = $"Will save: {savedViews.Length} view{(savedViews.Length == 1 ? "" : "s")} ({savedViewNames}) · {effectiveRuleCount} rule{(effectiveRuleCount == 1 ? "" : "s")} · {effectiveLensCount} lens{(effectiveLensCount == 1 ? "" : "es")}";

            var scopeRow = new List<Node>();
            if (activeView is not null)
            {
                scopeRow.Add(UiHelpers.Btn(
                    $"Current view only ({activeView.Title})",
                    () =>
                    {
                        saveCurrentViewOnly = true;
                        includeRulesAndLenses = false;
                        includeOverlays = false;
                        ApplySuggestedMetadata(host);
                        Invalidate();
                    },
                    saveCurrentViewOnly ? ButtonVariant.Default : ButtonVariant.Outline,
                    ButtonSize.Xs));
            }
            scopeRow.Add(UiHelpers.Btn(
                $"All views ({baseViews.Count})",
                () =>
                {
                    saveCurrentViewOnly = false;
                    includeRulesAndLenses = true;
                    includeOverlays = activeOverlays.Count > 0;
                    ApplySuggestedMetadata(host);
                    Invalidate();
                },
                !saveCurrentViewOnly ? ButtonVariant.Default : ButtonVariant.Outline,
                ButtonSize.Xs));

            var formNodes = new List<Node>
            {
                UiHelpers.Label("Save Current Workspace as Reusable Pack", "mln-aw-section-label"),
                UiHelpers.Box("mln-aw-row", scopeRow),
                UiHelpers.Box("mln-aw-ok-box", new UIText(previewSummary)),
                UiHelpers.Box("mln-aw-grid-2",
                    UiHelpers.Field("Pack Name", new Input
                    {
                        Key = "pack-save-name",
                        Class = "w-full min-w-0 overflow-hidden",
                        Value = packName,
                        ValueChanged = v =>
                        {
                            nameEditedManually = true;
                            packName = v;
                            if (!slugEditedManually)
                            {
                                packSlug = StarterPackCatalog.Slugify(v);
                                Invalidate();
                            }
                        },
                        Placeholder = "e.g. TweetDeck Labels"
                    }),
                    UiHelpers.Field("Slug (file name & id)", new Input
                    {
                        Key = "pack-save-slug",
                        Class = "w-full min-w-0 overflow-hidden",
                        Value = packSlug,
                        ValueChanged = v =>
                        {
                            slugEditedManually = true;
                            packSlug = v;
                        },
                        Placeholder = "e.g. tweetdeck-labels"
                    })),
                UiHelpers.Field("Description", new Input
                {
                    Key = "pack-save-desc",
                    Class = "w-full min-w-0 overflow-hidden",
                    Value = packDescription,
                    ValueChanged = v =>
                    {
                        descEditedManually = true;
                        packDescription = v;
                    },
                    Placeholder = "Short summary of views and rules in this pack"
                }),
                UiHelpers.Field("Tags (comma-separated, optional)", new Input
                {
                    Key = "pack-save-tags",
                    Class = "w-full min-w-0 overflow-hidden",
                    Value = packTags,
                    ValueChanged = v =>
                    {
                        tagsEditedManually = true;
                        packTags = v;
                    },
                    Placeholder = "tweetdeck, labels, workflow"
                })
            };

            int baseRuleCount = host.State.BaseSpec.Rules.Count;
            int baseLensCount = host.State.BaseSpec.Lenses.Count;
            if (baseRuleCount > 0 || baseLensCount > 0 || activeOverlays.Count > 0)
            {
                formNodes.Add(UiHelpers.Box("mln-aw-row",
                    new Switch
                    {
                        Id = "aw-pack-save-rules",
                        Checked = includeRulesAndLenses,
                        CheckedChanged = v =>
                        {
                            includeRulesAndLenses = v;
                            if (!v) includeOverlays = false;
                            Invalidate();
                        }
                    },
                    new Label
                    {
                        For = "aw-pack-save-rules",
                        Children = [new UIText($"Include rules & lenses ({baseRuleCount} rule{(baseRuleCount == 1 ? "" : "s")}, {baseLensCount} lens{(baseLensCount == 1 ? "" : "es")})")]
                    }));
            }

            if (includeRulesAndLenses && activeOverlays.Count > 0)
            {
                formNodes.Add(UiHelpers.Box("mln-aw-row",
                    new Switch
                    {
                        Id = "aw-pack-save-overlays",
                        Checked = includeOverlays,
                        CheckedChanged = v => { includeOverlays = v; Invalidate(); }
                    },
                    new Label
                    {
                        For = "aw-pack-save-overlays",
                        Children = [new UIText($"Also bundle rules & lenses from {activeOverlays.Count} active add-on pack(s)")]
                    }));
            }

            if (!string.IsNullOrWhiteSpace(host.State.PackCatalog.UserPacksDirectory))
            {
                string previewSlug = string.IsNullOrWhiteSpace(packSlug) ? "<slug>" : StarterPackCatalog.Slugify(packSlug);
                formNodes.Add(UiHelpers.Label(
                    $"Saved to {System.IO.Path.Combine(host.State.PackCatalog.UserPacksDirectory!, $"{previewSlug}.mailien.yaml")}",
                    "mln-aw-muted"));
            }

            if (!string.IsNullOrWhiteSpace(saveError))
                formNodes.Add(UiHelpers.Box("mln-aw-error-box", new UIText(saveError)));

            formNodes.Add(UiHelpers.Box("mln-aw-row",
                UiHelpers.Btn("Save Pack", () => SaveCurrentPack(host), ButtonVariant.Default, ButtonSize.Sm),
                UiHelpers.Btn("Cancel", () => { showSaveForm = false; saveError = null; Invalidate(); }, ButtonVariant.Outline, ButtonSize.Sm)));

            dialogBody.Add(UiHelpers.Box("mln-aw-lens-card", formNodes));
        }

        var cards = new List<Node>();
        foreach (var pack in host.State.PackCatalog.Packs)
        {
            bool isCurrentLayout = string.Equals(baseSlug, pack.Slug, StringComparison.OrdinalIgnoreCase);
            bool isOverlayEnabled = host.State.IsOverlayPackEnabled(pack.Slug);
            var (viewCount, ruleCount, lensCount) = InspectPackCounts(pack.SpecYaml);
            string countsLabel = $"{viewCount} view{(viewCount == 1 ? "" : "s")} · {ruleCount} rule{(ruleCount == 1 ? "" : "s")} · {lensCount} lens{(lensCount == 1 ? "" : "es")}";

            var tagChips = new List<Node> { UiHelpers.Chip(countsLabel, BadgeVariant.Secondary) };
            foreach (string t in pack.Tags)
                tagChips.Add(UiHelpers.Chip(t, BadgeVariant.Outline));

            var capturedPack = pack;
            var controls = new List<Node>
            {
                UiHelpers.Btn(
                    isCurrentLayout ? "Active Layout" : "Use Layout",
                    () =>
                    {
                        host.State.SetSearchQuery(string.Empty);
                        _ = host.State.SwitchStarterPack(capturedPack.Slug);
                        host.ShowToast("Layout pack applied", capturedPack.Name, ToastVariant.Success);
                    },
                    isCurrentLayout ? ButtonVariant.Outline : ButtonVariant.Default,
                    ButtonSize.Sm)
            };

            if (ruleCount > 0 || lensCount > 0)
            {
                string switchId = $"aw-pack-overlay-{capturedPack.Slug}";
                controls.Add(UiHelpers.Box("mln-aw-row",
                    new Switch
                    {
                        Id = switchId,
                        Checked = isOverlayEnabled,
                        CheckedChanged = enabled =>
                        {
                            _ = host.State.SetOverlayPackEnabled(capturedPack.Slug, enabled);
                            host.ShowToast(
                                enabled ? "Rules & lenses enabled" : "Rules & lenses disabled",
                                capturedPack.Name,
                                ToastVariant.Info);
                        }
                    },
                    new Label
                    {
                        For = switchId,
                        Children = [new UIText(isOverlayEnabled ? "Rules active" : "Add rules & lenses")]
                    }));
            }

            if (capturedPack.IsCustom)
            {
                controls.Add(UiHelpers.Btn(
                    "Delete",
                    () =>
                    {
                        if (host.State.DeleteCustomPack(capturedPack.Slug))
                            host.ShowToast("Custom pack deleted", capturedPack.Name, ToastVariant.Info);
                    },
                    ButtonVariant.Destructive,
                    ButtonSize.Xs));
            }

            var headerBadges = new List<Node>();
            if (capturedPack.IsCustom)
                headerBadges.Add(UiHelpers.Chip("Custom", BadgeVariant.Default));
            headerBadges.Add(UiHelpers.Chip($"v{pack.Version}", isCurrentLayout || isOverlayEnabled ? BadgeVariant.Default : BadgeVariant.Secondary));

            cards.Add(new Card
            {
                Key = $"pack-card-{pack.Slug}",
                Children =
                [
                    new CardHeader
                    {
                        Key = $"pack-header-{pack.Slug}",
                        Children =
                        [
                            UiHelpers.Box("mln-aw-thread-top",
                                new CardTitle { Children = [new UIText(pack.Name)] },
                                UiHelpers.Box("mln-aw-row", headerBadges)),
                            new CardDescription { Key = $"pack-desc-{pack.Slug}", Children = [new UIText(pack.Description)] }
                        ]
                    },
                    new CardContent
                    {
                        Key = $"pack-content-{pack.Slug}",
                        Class = "mln-aw-col",
                        Children =
                        [
                            UiHelpers.Box("mln-aw-tag-row", tagChips),
                            UiHelpers.Box("mln-aw-row", controls)
                        ]
                    }
                ]
            });
        }

        dialogBody.Add(UiHelpers.Box("mln-aw-grid-2", cards));

        return new Dialog
        {
            Open = true,
            OpenChanged = open => { if (!open) host.State.TogglePackPicker(false); },
            Children =
            [
                new DialogContent
                {
                    Size = DialogSize.Lg,
                    ShowCloseButton = true,
                    CloseOnEscape = true,
                    CloseOnOutsideClick = true,
                    Children =
                    [
                        new DialogHeader
                        {
                            Children =
                            [
                                new DialogTitle { Children = [new UIText("Workspace Packs")] },
                                new DialogDescription { Children = [new UIText("Pick one Display Layout pack, toggle on any Rules & Lenses packs, or save your current sculpted setup as a reusable custom pack.")] }
                            ]
                        },
                        topControls,
                        UiHelpers.ScrollBox("mln-aw-dialog-scroll", UiHelpers.Box("mln-aw-col", dialogBody))
                    ]
                }
            ]
        };
    }

    static (int Views, int Rules, int Lenses) InspectPackCounts(string yaml)
    {
        try
        {
            var spec = WorkspaceSpecCodec.DeserializeYaml(yaml);
            return (spec.Perspectives.Count, spec.Rules.Count, spec.Lenses.Count);
        }
        catch
        {
            return (0, 0, 0);
        }
    }
}

public sealed partial class LensInspectorDialog : Component
{
    LensSpec? loaded;
    string name = string.Empty;
    string ns = string.Empty;
    string query = string.Empty;
    string script = string.Empty;
    string? error;

    protected override Node Build()
    {
        var host = Use<MailienAwAuiHost>();
        var lens = host.State.InspectedLens;
        if (lens is null)
            return UiHelpers.Box();

        if (!ReferenceEquals(loaded, lens))
        {
            loaded = lens;
            name = lens.Name;
            ns = lens.AnnotationNamespace;
            query = lens.MatchQuery;
            script = lens.ExtractorScript ?? string.Empty;
            error = null;
        }

        var body = new List<Node>
        {
            UiHelpers.Field("Name", new Input { Value = name, ValueChanged = v => name = v }),
            UiHelpers.Field("Annotation Namespace", new Input { Value = ns, ValueChanged = v => ns = v }),
            UiHelpers.Field("Match Query", new Input { Value = query, ValueChanged = v => query = v }),
            UiHelpers.Field("Extractor Script (optional Lua)", new Textarea { Value = script, ValueChanged = v => script = v, Rows = 5 })
        };
        if (!string.IsNullOrWhiteSpace(error))
            body.Add(UiHelpers.Box("mln-aw-error-box", new UIText(error)));

        return new Dialog
        {
            Open = true,
            OpenChanged = open => { if (!open) host.State.CloseLensInspector(); },
            Children =
            [
                new DialogContent
                {
                    Size = DialogSize.Lg,
                    ShowCloseButton = true,
                    CloseOnEscape = true,
                    CloseOnOutsideClick = true,
                    Children =
                    [
                        new DialogHeader
                        {
                            Children = [new DialogTitle { Children = [new UIText($"Inspect / Fork Lens — {lens.Name}")] }]
                        },
                        UiHelpers.Box("mln-aw-col", body),
                        new DialogFooter
                        {
                            Children =
                            [
                                UiHelpers.Btn("Fork Lens", () =>
                                {
                                    var res = host.State.ForkLens(lens, name);
                                    error = res.IsValid ? null : string.Join("; ", res.Errors.Select(e => e.Message));
                                    if (res.IsValid) host.ShowToast("Lens forked", name, ToastVariant.Success);
                                    Invalidate();
                                }, ButtonVariant.Default),
                                UiHelpers.Btn("Save to Spec", () =>
                                {
                                    var updated = new LensSpec
                                    {
                                        Id = lens.Id,
                                        Name = name,
                                        Description = lens.Description,
                                        AnnotationNamespace = ns,
                                        MatchQuery = query,
                                        ExtractorScript = string.IsNullOrWhiteSpace(script) ? null : script,
                                        RegexExtractors = lens.RegexExtractors,
                                        ListChipTemplate = lens.ListChipTemplate,
                                        Card = lens.Card
                                    };
                                    var res = host.State.SaveLens(updated);
                                    error = res.IsValid ? null : string.Join("; ", res.Errors.Select(e => e.Message));
                                    if (res.IsValid) host.ShowToast("Lens saved", name, ToastVariant.Success);
                                    Invalidate();
                                }, ButtonVariant.Outline)
                            ]
                        }
                    ]
                }
            ]
        };
    }
}

public sealed class LabelPromptDialog : Component
{
    static readonly string[] QuickLabels = ["VIP", "Work", "PaperTrail", "FollowUp"];
    string labelInput = string.Empty;

    public UiThreadSummary? Thread { get; set; }
    public IReadOnlyList<UiThreadSummary>? Threads { get; set; }
    public Action? OnClose { get; set; }

    IReadOnlyList<UiThreadSummary> ResolveTargetThreads() =>
        Threads is { Count: > 0 }
            ? Threads
            : Thread is not null
                ? [Thread]
                : [];

    protected override bool PropsEqual(Component other) =>
        other is LabelPromptDialog o
        && Equals(Thread?.Id, o.Thread?.Id)
        && ThreadListsEqual(Threads, o.Threads)
        && Equals(OnClose, o.OnClose);

    static bool ThreadListsEqual(IReadOnlyList<UiThreadSummary>? a, IReadOnlyList<UiThreadSummary>? b)
    {
        if (ReferenceEquals(a, b))
            return true;
        if (a is null || b is null || a.Count != b.Count)
            return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (!string.Equals(a[i].Id, b[i].Id, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    protected override void AdoptProps(Component other)
    {
        if (other is LabelPromptDialog o)
        {
            Thread = o.Thread;
            Threads = o.Threads;
            OnClose = o.OnClose;
        }
    }

    protected override Node Build()
    {
        var host = Use<MailienAwAuiHost>();
        var targetThreads = ResolveTargetThreads();
        if (targetThreads.Count == 0)
            return UiHelpers.Box();

        string description = targetThreads.Count == 1
            ? targetThreads[0].Subject
            : $"{targetThreads.Count} selected threads";

        var builtIns = new HashSet<string>(["Inbox", "Archive", "Trash", "Sent", "Drafts", "Starred", "Snoozed"], StringComparer.OrdinalIgnoreCase);
        var chips = targetThreads
            .SelectMany(static t => t.Labels)
            .Where(l => !builtIns.Contains(l))
            .Concat(QuickLabels)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(8)
            .Select(lbl =>
            {
                bool allHaveIt = targetThreads.All(t => t.Labels.Contains(lbl, StringComparer.OrdinalIgnoreCase));
                return (Node)UiHelpers.Btn(
                    allHaveIt ? $"× {lbl}" : $"+ {lbl}",
                    () => _ = ApplyAsync(host, targetThreads, allHaveIt ? "remove_label" : "label", lbl),
                    allHaveIt ? ButtonVariant.Default : ButtonVariant.Outline,
                    ButtonSize.Xs);
            })
            .ToList();

        return new Dialog
        {
            Open = true,
            OpenChanged = open => { if (!open) OnClose?.Invoke(); },
            Children =
            [
                new DialogContent
                {
                    Size = DialogSize.Sm,
                    ShowCloseButton = true,
                    CloseOnEscape = true,
                    CloseOnOutsideClick = true,
                    Children =
                    [
                        new DialogHeader
                        {
                            Children =
                            [
                                new DialogTitle { Children = [new UIText("Manage Labels")] },
                                new DialogDescription { Children = [new UIText(description)] }
                            ]
                        },
                        UiHelpers.Box("mln-aw-col",
                            UiHelpers.Box("mln-aw-row",
                                new Input { Class = "flex-1", Placeholder = "New label...", Value = labelInput, ValueChanged = v => labelInput = v },
                                UiHelpers.Btn("Add", () =>
                                {
                                    if (!string.IsNullOrWhiteSpace(labelInput))
                                        _ = ApplyAsync(host, targetThreads, "label", labelInput.Trim());
                                }, ButtonVariant.Default)),
                            UiHelpers.Box("mln-aw-tag-row", chips))
                    ]
                }
            ]
        };
    }

    async Task ApplyAsync(MailienAwAuiHost host, IReadOnlyList<UiThreadSummary> targetThreads, string action, string label)
    {
        var ids = targetThreads.Select(static t => t.Id).ToList();
        await host.Data.ApplyThreadsActionAsync(ids, action, label).ConfigureAwait(false);
        MailienAwAuiHost.PostToUi(Root, () =>
        {
            labelInput = string.Empty;
            host.State.RaiseDataChanged();
            string summary = targetThreads.Count == 1
                ? targetThreads[0].Subject
                : $"{targetThreads.Count} threads";
            host.ShowToast(action == "label" ? $"Added '{label}'" : $"Removed '{label}'", summary, ToastVariant.Info);
            OnClose?.Invoke();
        });
    }
}
