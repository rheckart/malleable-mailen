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

public sealed class SettingsDialog : Component
{
    private const string McpSnippetJson = """
{
  "mcpServers": {
    "mailien": {
      "command": "mailien",
      "args": ["--mcp"]
    }
  }
}
""";

    private MailienAwAuiHost? _host;
    private bool _loaded;
    private bool _busy;
    private string _tab = "ai";
    private string? _feedback;
    private string? _error;

    private string _aiProvider = AiProviderKind.None;
    private string _aiModel = string.Empty;
    private string _aiBaseUrl = string.Empty;
    private bool _aiEnabled;
    private bool _aiHasSavedKey;
    private string _aiApiKeyInput = string.Empty;
    private bool _clearApiKey;
    private bool _hasDedicatedDecisionsKey;
    private bool _hasEffectiveDecisionsKey;
    private string _decisionsKeySource = "none";
    private string _decisionsApiKeyInput = string.Empty;
    private bool _clearDecisionsApiKey;
    private AiConnectionTestResult? _testResult;

    private IReadOnlyList<UiAccountSummary> _accounts = [];
    private string _fmEmail = string.Empty;
    private string _fmName = string.Empty;
    private string _fmToken = string.Empty;
    private string _fmDavSecret = string.Empty;
    private string _gmEmail = string.Empty;
    private string _gmName = string.Empty;
    private string _gmAppPassword = string.Empty;
    private string _gmOAuthEmail = string.Empty;
    private string _gmOAuthName = string.Empty;
    private string _gmOAuthToken = string.Empty;
    private string _customEmail = string.Empty;
    private string _customName = string.Empty;
    private string _customImapServer = string.Empty;
    private string _customPassword = string.Empty;
    private string _customCalDavUrl = string.Empty;
    private string _customCardDavUrl = string.Empty;
    private string _customDavSecret = string.Empty;
    private string? _editingAccountId;
    private string _editSecret = string.Empty;
    private string _editDavSecret = string.Empty;
    private string _editRefreshToken = string.Empty;
    private string _editOAuthClientJson = string.Empty;

    private IReadOnlyList<UiErrorLogItem> _errorLogs = [];
    private UiSecretStoreDiagnostics? _secretStoreDiag;

    private string _yamlDraft = string.Empty;
    private string _lastSyncedSpecYaml = string.Empty;
    private string _yamlSummary = string.Empty;
    private string? _yamlFeedback;
    private string? _yamlError;

    private string _cloudServerUrl = UiCloudSettings.DefaultServerUrl;
    private string _cloudUserId = string.Empty;
    private string _cloudAuthToken = string.Empty;
    private string _cloudPassphrase = string.Empty;
    private UiCloudSyncStatus? _cloudStatus;
    private bool _scamShieldEnabled = true;
    private bool _scamAiEscalation = true;
    private bool _mcpEnabled = true;

    protected override void OnMount()
    {
        _host = Use<MailienAwAuiHost>();
        _tab = _host.State.ActiveSettingsTab;
        _lastSyncedSpecYaml = _host.State.ActiveSpecYaml;
        _yamlDraft = _lastSyncedSpecYaml;
        _host.State.Changed += OnStateChanged;
        if (!_loaded)
        {
            _loaded = true;
            _ = LoadAsync(_host);
        }
    }

    protected override void OnUnmount()
    {
        if (_host is not null)
            _host.State.Changed -= OnStateChanged;
    }

    private void OnStateChanged()
    {
        MailienAwAuiHost.PostToUi(Root, () =>
        {
            if (_host is not null)
            {
                var prevTab = _tab;
                _tab = _host.State.ActiveSettingsTab;
                SyncSpecDraftFromState(_host);
                if (!string.Equals(prevTab, _tab, StringComparison.Ordinal) && string.Equals(_tab, "logs", StringComparison.Ordinal))
                    _ = RefreshLogsAsync(_host);
            }
            Invalidate();
        });
    }

    private void SyncSpecDraftFromState(MailienAwAuiHost host)
    {
        var activeYaml = host.State.ActiveSpecYaml;
        if (!string.Equals(_lastSyncedSpecYaml, activeYaml, StringComparison.Ordinal))
        {
            _lastSyncedSpecYaml = activeYaml;
            _yamlDraft = activeYaml;
        }
    }

    private async Task LoadAsync(MailienAwAuiHost host)
    {
        var ai = await host.Settings.GetAiConfigAsync().ConfigureAwait(false);
        _aiProvider = AiProviderKind.Normalize(ai.Provider);
        _aiModel = ai.Model;
        _aiBaseUrl = ai.BaseUrl;
        _aiEnabled = ai.Enabled;
        _aiHasSavedKey = ai.HasApiKey;
        (_hasDedicatedDecisionsKey, _hasEffectiveDecisionsKey, _decisionsKeySource) =
            await host.Settings.GetGeminiDecisionsKeyStatusAsync().ConfigureAwait(false);
        _accounts = await host.Settings.GetAccountsAsync().ConfigureAwait(false);
        _errorLogs = await host.Settings.GetErrorLogsAsync().ConfigureAwait(false);
        _secretStoreDiag = await host.Settings.GetSecretStoreDiagnosticsAsync().ConfigureAwait(false);
        var cloud = await host.Settings.GetCloudSettingsAsync().ConfigureAwait(false);
        _cloudServerUrl = cloud.ServerUrl;
        _cloudStatus = await host.Settings.GetCloudSyncStatusAsync().ConfigureAwait(false);
        var sec = await host.Settings.GetSecurityMcpSettingsAsync().ConfigureAwait(false);
        _scamShieldEnabled = sec.ScamShieldEnabled;
        _scamAiEscalation = sec.ScamShieldAiEscalationEnabled;
        _mcpEnabled = sec.McpEnabled;
        MailienAwAuiHost.PostToUi(Root, Invalidate);
    }

    protected override Node Build()
    {
        var host = _host ?? Use<MailienAwAuiHost>();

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
                            Value = _tab,
                            ValueChanged = v =>
                            {
                                if (!string.IsNullOrWhiteSpace(v))
                                {
                                    _tab = v;
                                    _feedback = null;
                                    _error = null;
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
                                        new TabsTrigger { Value = "logs", Children = [new UIText(_errorLogs.Count > 0 ? $"Logs ({_errorLogs.Count})" : "Logs")] }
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

    private Node BuildAiTab(MailienAwAuiHost host)
    {
        var providerItems = AiProviderKind.All
            .Select(p => (Node)new SelectItem { Value = p, Children = [new UIText(AiProviderKind.DisplayName(p))] })
            .ToArray();

        var nodes = new List<Node>
        {
            UiHelpers.Field("Provider", new Select
            {
                Value = _aiProvider,
                ValueChanged = v =>
                {
                    _aiProvider = AiProviderKind.Normalize(v);
                    _aiModel = AiProviderDefaults.DefaultModel(_aiProvider);
                    _aiBaseUrl = AiProviderDefaults.DefaultBaseUrl(_aiProvider);
                    _aiEnabled = _aiProvider != AiProviderKind.None;
                    _testResult = null;
                    _clearApiKey = false;
                    _feedback = null;
                    _error = null;
                    Invalidate();
                },
                Children =
                [
                    new SelectTrigger { Class = "w-full", Children = [new SelectValue { Placeholder = "Select provider" }] },
                    new SelectContent { Children = new NodeList(providerItems) }
                ]
            }),
            UiHelpers.Box("mln-aw-row",
                new Switch
                {
                    Id = "aw-ai-enabled",
                    Checked = _aiEnabled,
                    Disabled = _aiProvider == AiProviderKind.None,
                    CheckedChanged = v => { _aiEnabled = v; Invalidate(); }
                },
                new Label { For = "aw-ai-enabled", Children = [new UIText("Enable AI features (Sculptor & Scam Shield)")] }),
            UiHelpers.Field("Model", UiHelpers.Box("mln-aw-row",
                new Input
                {
                    Class = "flex-1",
                    Value = _aiModel,
                    ValueChanged = v => _aiModel = v,
                    Placeholder = AiProviderDefaults.DefaultModel(_aiProvider)
                },
                UiHelpers.Btn("Use Default", () => { _aiModel = AiProviderDefaults.DefaultModel(_aiProvider); Invalidate(); }))),
            UiHelpers.Field("Base URL", UiHelpers.Box("mln-aw-row",
                new Input
                {
                    Class = "flex-1",
                    Value = _aiBaseUrl,
                    ValueChanged = v => _aiBaseUrl = v,
                    Placeholder = AiProviderDefaults.DefaultBaseUrl(_aiProvider)
                },
                UiHelpers.Btn("Use Default", () => { _aiBaseUrl = AiProviderDefaults.DefaultBaseUrl(_aiProvider); Invalidate(); }))),
            UiHelpers.Field(
                _aiHasSavedKey && !_clearApiKey ? "API Key (Stored securely in Secret Store)" : "API Key",
                UiHelpers.Box("mln-aw-row",
                    new Input
                    {
                        Class = "flex-1",
                        IsSensitive = true,
                        Value = _aiApiKeyInput,
                        ValueChanged = v => _aiApiKeyInput = v,
                        Placeholder = _aiHasSavedKey && !_clearApiKey
                            ? "Leave blank to keep stored key"
                            : (AiProviderDefaults.RequiresApiKey(_aiProvider) ? "Paste API key..." : "Optional for local provider")
                    },
                    _aiHasSavedKey && !_clearApiKey
                        ? (Node)UiHelpers.Btn("Clear Key", () => { _clearApiKey = true; _aiApiKeyInput = string.Empty; Invalidate(); })
                        : UiHelpers.Chip("Secret Store", BadgeVariant.Secondary))),
            UiHelpers.Field(
                "Gemini Decisions API Key (gemini-decision-2, optional)",
                UiHelpers.Box("mln-aw-row",
                    new Input
                    {
                        Class = "flex-1",
                        IsSensitive = true,
                        Value = _decisionsApiKeyInput,
                        ValueChanged = v => _decisionsApiKeyInput = v,
                        Placeholder = _hasDedicatedDecisionsKey && !_clearDecisionsApiKey
                            ? "Leave blank to keep stored Gemini Decisions key"
                            : "Optional — reuses Gemini AI key or $GOOGLE_GEMINI_API_KEY"
                    },
                    _hasDedicatedDecisionsKey && !_clearDecisionsApiKey
                        ? (Node)UiHelpers.Btn("Clear", () => { _clearDecisionsApiKey = true; _decisionsApiKeyInput = string.Empty; Invalidate(); })
                        : UiHelpers.Chip(_decisionsKeySource switch
                        {
                            "gemini_ai" => "Using Gemini key",
                            "env" => "Using env var",
                            "dedicated" => "Dedicated key",
                            _ => "Not set"
                        }, _hasEffectiveDecisionsKey ? BadgeVariant.Secondary : BadgeVariant.Outline)))
        };

        if (_testResult is not null)
            nodes.Add(UiHelpers.Box(_testResult.Ok ? "mln-aw-ok-box" : "mln-aw-error-box", new UIText(_testResult.Message)));
        if (!string.IsNullOrWhiteSpace(_feedback))
            nodes.Add(UiHelpers.Box("mln-aw-ok-box", new UIText(_feedback)));
        if (!string.IsNullOrWhiteSpace(_error))
            nodes.Add(UiHelpers.Box("mln-aw-error-box", new UIText(_error)));

        nodes.Add(UiHelpers.Box("mln-aw-row",
            UiHelpers.Btn(_busy ? "Testing..." : "Test Connection", () => _ = TestConnectionAsync(host), ButtonVariant.Outline, ButtonSize.Sm, disabled: _busy),
            UiHelpers.Btn("Save AI Settings", () => _ = SaveAiAsync(host), ButtonVariant.Default, ButtonSize.Sm, disabled: _busy)));

        return UiHelpers.Box("mln-aw-col", nodes);
    }

    private Node BuildAccountsTab(MailienAwAuiHost host)
    {
        var nodes = new List<Node> { UiHelpers.Label("Connected Accounts", "mln-aw-section-label") };
        if (_accounts.Count == 0)
        {
            nodes.Add(UiHelpers.Box("mln-aw-empty", new UIText("No mail accounts configured yet. Add Fastmail, Gmail, or a custom IMAP/DAV account below.")));
        }
        else
        {
            foreach (var acct in _accounts)
            {
                var syncLabel = acct.LastSyncedAt.HasValue
                    ? $"Last synced: {acct.LastSyncedAt.Value.ToLocalTime().ToString("g", CultureInfo.InvariantCulture)}"
                    : "Not synced yet";
                var subtitle = string.IsNullOrWhiteSpace(acct.ServerUrl)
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
                            UiHelpers.Btn("Test", () => _ = TestAccountAsync(host, acct.Id), ButtonVariant.Outline, ButtonSize.Sm, disabled: _busy),
                            UiHelpers.Btn("Sync", () => _ = SyncAccountAsync(host, acct.Id), ButtonVariant.Outline, ButtonSize.Sm, disabled: _busy),
                            UiHelpers.Btn("Update Token", () => BeginEditCredentials(acct.Id), ButtonVariant.Outline, ButtonSize.Sm, disabled: _busy),
                            UiHelpers.Btn("Remove", () => _ = RemoveAccountAsync(host, acct.Id), ButtonVariant.Destructive, ButtonSize.Sm, disabled: _busy)))
                };

                if (!string.IsNullOrWhiteSpace(acct.LastError))
                    cardNodes.Add(UiHelpers.Box("mln-aw-error-box", new UIText($"Last error: {acct.LastError}")));

                if (string.Equals(_editingAccountId, acct.Id, StringComparison.Ordinal))
                    cardNodes.Add(BuildAccountCredentialEditor(host, acct));

                nodes.Add(UiHelpers.Box("mln-aw-message-card", cardNodes));
            }
        }

        nodes.Add(UiHelpers.Label("Add Fastmail (JMAP)", "mln-aw-section-label"));
        nodes.Add(UiHelpers.Box("mln-aw-grid-2",
            new Input { Placeholder = "you@fastmail.com", Value = _fmEmail, ValueChanged = v => _fmEmail = v },
            new Input { Placeholder = "Display name", Value = _fmName, ValueChanged = v => _fmName = v },
            new Input { IsSensitive = true, Placeholder = "JMAP API token", Value = _fmToken, ValueChanged = v => _fmToken = v },
            new Input { IsSensitive = true, Placeholder = "CalDAV/CardDAV app password (optional)", Value = _fmDavSecret, ValueChanged = v => _fmDavSecret = v }));
        nodes.Add(UiHelpers.Box("mln-aw-row",
            UiHelpers.Btn("Add Fastmail", () => _ = AddFastmailAsync(host), ButtonVariant.Default, ButtonSize.Sm, disabled: _busy)));

        nodes.Add(UiHelpers.Label("Add Gmail (IMAP + App Password)", "mln-aw-section-label"));
        nodes.Add(UiHelpers.Box("mln-aw-grid-2",
            new Input { Placeholder = "you@gmail.com", Value = _gmEmail, ValueChanged = v => _gmEmail = v },
            new Input { Placeholder = "Display name", Value = _gmName, ValueChanged = v => _gmName = v },
            new Input { IsSensitive = true, Placeholder = "16-char App Password", Value = _gmAppPassword, ValueChanged = v => _gmAppPassword = v },
            UiHelpers.Btn("Add Gmail", () => _ = AddGmailAsync(host), ButtonVariant.Default, ButtonSize.Sm, disabled: _busy)));

        nodes.Add(UiHelpers.Label("Add Gmail (OAuth Token)", "mln-aw-section-label"));
        nodes.Add(UiHelpers.Box("mln-aw-grid-2",
            new Input { Placeholder = "you@gmail.com", Value = _gmOAuthEmail, ValueChanged = v => _gmOAuthEmail = v },
            new Input { Placeholder = "Display name", Value = _gmOAuthName, ValueChanged = v => _gmOAuthName = v },
            new Input { IsSensitive = true, Placeholder = "OAuth access token", Value = _gmOAuthToken, ValueChanged = v => _gmOAuthToken = v },
            UiHelpers.Btn("Add Gmail OAuth", () => _ = AddGmailOAuthAsync(host), ButtonVariant.Default, ButtonSize.Sm, disabled: _busy)));

        nodes.Add(UiHelpers.Label("Add Custom IMAP / CalDAV / CardDAV", "mln-aw-section-label"));
        nodes.Add(UiHelpers.Box("mln-aw-grid-2",
            new Input { Placeholder = "you@example.com", Value = _customEmail, ValueChanged = v => _customEmail = v },
            new Input { Placeholder = "Display name", Value = _customName, ValueChanged = v => _customName = v },
            new Input { Placeholder = "IMAP host (e.g. mail.example.com)", Value = _customImapServer, ValueChanged = v => _customImapServer = v },
            new Input { IsSensitive = true, Placeholder = "IMAP / SMTP password", Value = _customPassword, ValueChanged = v => _customPassword = v },
            new Input { Placeholder = "CalDAV URL (optional)", Value = _customCalDavUrl, ValueChanged = v => _customCalDavUrl = v },
            new Input { Placeholder = "CardDAV URL (optional)", Value = _customCardDavUrl, ValueChanged = v => _customCardDavUrl = v },
            new Input { IsSensitive = true, Placeholder = "DAV password (optional)", Value = _customDavSecret, ValueChanged = v => _customDavSecret = v },
            UiHelpers.Btn("Add Custom Account", () => _ = AddCustomAccountAsync(host), ButtonVariant.Default, ButtonSize.Sm, disabled: _busy)));

        if (!string.IsNullOrWhiteSpace(_feedback))
            nodes.Add(UiHelpers.Box("mln-aw-ok-box", new UIText(_feedback)));
        if (!string.IsNullOrWhiteSpace(_error))
            nodes.Add(UiHelpers.Box("mln-aw-error-box", new UIText(_error)));

        return UiHelpers.Box("mln-aw-col mln-aw-dialog-scroll", nodes);
    }

    private Node BuildCloudTab(MailienAwAuiHost host)
    {
        var status = _cloudStatus;
        var configured = status?.Configured ?? false;
        var lastSyncedLabel = status?.LastSyncedAt.HasValue == true
            ? status.LastSyncedAt.Value.ToLocalTime().ToString("g", CultureInfo.InvariantCulture)
            : "Never";
        var activeSpecName = !string.IsNullOrWhiteSpace(status?.ActiveSpecName)
            ? status.ActiveSpecName!
            : host.State.ActiveSpec.Metadata.Name;

        var statusNodes = new List<Node>
        {
            UiHelpers.Box("mln-aw-thread-top",
                UiHelpers.Label("Vault Sync Status", "mln-aw-thread-sender"),
                UiHelpers.Chip(configured ? "Configured" : "Not configured", configured ? BadgeVariant.Default : BadgeVariant.Outline)),
            UiHelpers.Label($"Last sequence: {status?.LastSeq ?? 0} · Last synced: {lastSyncedLabel}", "mln-aw-muted"),
            UiHelpers.Label($"Persisted spec revisions: {status?.SpecRevisionCount ?? host.State.History.Count} · Active spec: {activeSpecName}", "mln-aw-muted")
        };
        if (!string.IsNullOrWhiteSpace(status?.Message))
            statusNodes.Add(UiHelpers.Box(status.Ok ? "mln-aw-ok-box" : "mln-aw-error-box", new UIText(status.Message)));

        var nodes = new List<Node>
        {
            UiHelpers.Box("mln-aw-message-card", statusNodes),
            UiHelpers.Field("Cloud Sync Server URL", UiHelpers.Box("mln-aw-row",
                new Input { Class = "flex-1", Value = _cloudServerUrl, ValueChanged = v => _cloudServerUrl = v },
                UiHelpers.Btn("Reset Default", () => { _cloudServerUrl = UiCloudSettings.DefaultServerUrl; Invalidate(); }))),
            UiHelpers.Field("User ID / Email", new Input
            {
                Value = _cloudUserId,
                ValueChanged = v => _cloudUserId = v,
                Placeholder = "you@example.com"
            }),
            UiHelpers.Field("Auth Token (Stored strictly in Secret Store)", new Input
            {
                IsSensitive = true,
                Value = _cloudAuthToken,
                ValueChanged = v => _cloudAuthToken = v,
                Placeholder = "Optional bearer token (leave blank to keep stored)"
            }),
            UiHelpers.Field("E2EE Vault Passphrase (Stored strictly in Secret Store)", new Input
            {
                IsSensitive = true,
                Value = _cloudPassphrase,
                ValueChanged = v => _cloudPassphrase = v,
                Placeholder = configured ? "Leave blank to keep stored passphrase" : "Enter vault passphrase..."
            }),
            UiHelpers.Label("Point to Mailien Cloud or your own self-hosted Mailien.Server. Sync blobs stay end-to-end encrypted; credentials are stored only in ISecretStore.", "mln-aw-muted"),
            UiHelpers.Box("mln-aw-row",
                UiHelpers.Btn("Save Cloud Settings", () => _ = SaveCloudSettingsAsync(host), ButtonVariant.Outline, ButtonSize.Sm, disabled: _busy),
                UiHelpers.Btn(_busy ? "Syncing Vault..." : "Sync Vault Now", () => _ = SyncCloudNowAsync(host), ButtonVariant.Default, ButtonSize.Sm, disabled: _busy))
        };
        if (!string.IsNullOrWhiteSpace(_feedback))
            nodes.Add(UiHelpers.Box("mln-aw-ok-box", new UIText(_feedback)));
        if (!string.IsNullOrWhiteSpace(_error))
            nodes.Add(UiHelpers.Box("mln-aw-error-box", new UIText(_error)));
        return UiHelpers.Box("mln-aw-col mln-aw-dialog-scroll", nodes);
    }

    private Node BuildSpecTab(MailienAwAuiHost host)
    {
        SyncSpecDraftFromState(host);

        var (isValid, parseError, validation, parsedSpec) = ValidateDraftYaml(_yamlDraft);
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
                Value = _yamlDraft,
                ValueChanged = v =>
                {
                    _yamlDraft = v;
                    _yamlError = null;
                    _yamlFeedback = null;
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
            var errText = !string.IsNullOrWhiteSpace(parseError)
                ? parseError
                : string.Join("\n", (validation?.Errors ?? []).Select(e => $"{e.Code} @ {e.Path}: {e.Message}"));
            nodes.Add(UiHelpers.Box("mln-aw-error-box", new UIText(errText)));
        }

        if (validation is not null && validation.Warnings.Count > 0)
        {
            var warnText = string.Join("\n", validation.Warnings.Select(w => $"Warning {w.Code} @ {w.Path}: {w.Message}"));
            nodes.Add(UiHelpers.Box("mln-aw-banner-warn", new UIText(warnText)));
        }

        nodes.Add(UiHelpers.Box("mln-aw-row",
            new Input
            {
                Class = "flex-1",
                Value = _yamlSummary,
                ValueChanged = v => _yamlSummary = v,
                Placeholder = "Summary (e.g. Added custom perspective)"
            },
            UiHelpers.Btn("Apply YAML", () => ApplySpecYaml(host), ButtonVariant.Default, ButtonSize.Sm, disabled: !isValid || _busy),
            UiHelpers.Btn("Save as Pack", () => host.State.OpenPackPickerForSave(), ButtonVariant.Outline, ButtonSize.Sm, disabled: _busy),
            UiHelpers.Btn(_busy ? "Running..." : "Run Rules", () => _ = RunRulesNowAsync(host), ButtonVariant.Secondary, ButtonSize.Sm, disabled: _busy),
            UiHelpers.Btn("Format", FormatSpecYaml, ButtonVariant.Outline, ButtonSize.Sm, disabled: _busy),
            UiHelpers.Btn("Reset Draft", () => ResetSpecDraft(host), ButtonVariant.Outline, ButtonSize.Sm, disabled: _busy)));

        if (!string.IsNullOrWhiteSpace(_yamlFeedback))
            nodes.Add(UiHelpers.Box("mln-aw-ok-box", new UIText(_yamlFeedback)));
        if (!string.IsNullOrWhiteSpace(_yamlError))
            nodes.Add(UiHelpers.Box("mln-aw-error-box", new UIText(_yamlError)));

        nodes.Add(UiHelpers.Label("Persisted Revision History", "mln-aw-section-label"));

        var revItems = new List<Node>();
        foreach (var entry in host.State.History.OrderByDescending(e => e.Index))
        {
            var isActive = entry.Index == host.State.HistoryIndex;
            var shortSha = entry.Sha256.Length > 8 ? entry.Sha256[..8] : entry.Sha256;
            var ts = entry.Timestamp.ToLocalTime().ToString("g", CultureInfo.InvariantCulture);

            var badges = new List<Node>();
            if (isActive)
                badges.Add(UiHelpers.Chip("Active", BadgeVariant.Default));
            badges.Add(UiHelpers.Chip(entry.Source, BadgeVariant.Secondary));
            badges.Add(UiHelpers.Label(ts, "mln-aw-muted"));
            badges.Add(UiHelpers.Chip(shortSha, BadgeVariant.Outline));

            var capturedIndex = entry.Index;
            var capturedSummary = entry.Summary;
            revItems.Add(UiHelpers.Box(isActive ? "mln-aw-rev-item active" : "mln-aw-rev-item",
                UiHelpers.Box("mln-aw-col",
                    UiHelpers.Box("mln-aw-tag-row", badges),
                    UiHelpers.Label(entry.Summary, "mln-aw-thread-subject")),
                UiHelpers.Btn("Restore", () => RestoreRevision(host, capturedIndex, capturedSummary), ButtonVariant.Outline, ButtonSize.Xs, disabled: isActive || _busy)));
        }

        nodes.Add(UiHelpers.Box("mln-aw-rev-list", revItems));
        return UiHelpers.Box("mln-aw-col mln-aw-dialog-scroll", nodes);
    }

    private static (bool IsValid, string? ParseError, SpecValidationResult? Result, WorkspaceSpec? Spec) ValidateDraftYaml(string draft)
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

    private void ApplySpecYaml(MailienAwAuiHost host)
    {
        var summary = string.IsNullOrWhiteSpace(_yamlSummary) ? "Edited WorkspaceSpec YAML" : _yamlSummary.Trim();
        var res = host.State.ApplySpecYaml(_yamlDraft, summary, "yaml-editor");
        if (!res.IsValid)
        {
            _yamlError = string.Join("\n", res.Errors.Select(e => $"{e.Code} @ {e.Path}: {e.Message}"));
            _yamlFeedback = null;
        }
        else
        {
            _lastSyncedSpecYaml = host.State.ActiveSpecYaml;
            _yamlDraft = _lastSyncedSpecYaml;
            _yamlSummary = string.Empty;
            _yamlError = null;
            _yamlFeedback = $"Applied revision: {summary}";
            host.ShowToast("Workspace spec applied", summary, ToastVariant.Success);
        }
        Invalidate();
    }

    private void FormatSpecYaml()
    {
        try
        {
            var parsed = WorkspaceSpecCodec.DeserializeYaml(_yamlDraft);
            _yamlDraft = WorkspaceSpecCodec.SerializeYaml(parsed);
            _yamlError = null;
            _yamlFeedback = "Formatted YAML.";
        }
        catch (Exception ex)
        {
            _yamlError = $"Cannot format invalid YAML: {ex.Message}";
            _yamlFeedback = null;
        }
        Invalidate();
    }

    private void ResetSpecDraft(MailienAwAuiHost host)
    {
        _lastSyncedSpecYaml = host.State.ActiveSpecYaml;
        _yamlDraft = _lastSyncedSpecYaml;
        _yamlError = null;
        _yamlFeedback = "Draft reset to active spec.";
        Invalidate();
    }

    private async Task RunRulesNowAsync(MailienAwAuiHost host)
    {
        _busy = true;
        _yamlError = null;
        _yamlFeedback = null;
        Invalidate();
        try
        {
            var report = await host.Settings.RunWorkspaceRulesAsync(reprocessDeclined: false).ConfigureAwait(false);
            var summary = report.FormatSummary();
            _yamlFeedback = summary;
            MailienAwAuiHost.PostToUi(Root, () =>
            {
                host.State.RaiseDataChanged();
                host.ShowToast("Rules completed", summary, report.HasErrors ? ToastVariant.Info : ToastVariant.Success);
            });
        }
        catch (Exception ex)
        {
            _yamlError = ex.Message;
            MailienAwAuiHost.PostToUi(Root, () => host.ShowErrorToastWithLogsAction("Rule run failed", ex.Message));
        }
        finally
        {
            _busy = false;
            MailienAwAuiHost.PostToUi(Root, Invalidate);
        }
    }

    private void RestoreRevision(MailienAwAuiHost host, int index, string summary)
    {
        if (host.State.RestoreHistoryIndex(index))
        {
            _lastSyncedSpecYaml = host.State.ActiveSpecYaml;
            _yamlDraft = _lastSyncedSpecYaml;
            _yamlError = null;
            _yamlFeedback = $"Restored: {summary}";
            host.ShowToast("Revision restored", summary, ToastVariant.Info);
        }
        else
        {
            _yamlError = $"Could not restore revision: {summary}";
            _yamlFeedback = null;
        }
        Invalidate();
    }

    private Node BuildSecurityTab(MailienAwAuiHost host)
    {
        var nodes = new List<Node>
        {
            UiHelpers.Box("mln-aw-row",
                new Switch { Id = "aw-scam-local", Checked = _scamShieldEnabled, CheckedChanged = v => { _scamShieldEnabled = v; Invalidate(); } },
                new Label { For = "aw-scam-local", Children = [new UIText("Enable Scam Shield local heuristics")] }),
            UiHelpers.Box("mln-aw-row",
                new Switch { Id = "aw-scam-ai", Checked = _scamAiEscalation, CheckedChanged = v => { _scamAiEscalation = v; Invalidate(); } },
                new Label { For = "aw-scam-ai", Children = [new UIText("Escalate suspicious mail to configured AI client")] }),
            UiHelpers.Box("mln-aw-row",
                new Switch { Id = "aw-mcp", Checked = _mcpEnabled, CheckedChanged = v => { _mcpEnabled = v; Invalidate(); } },
                new Label { For = "aw-mcp", Children = [new UIText("Enable local MCP server (mailien --mcp)")] }),
            UiHelpers.Btn("Save Security & MCP Settings", () => _ = host.RunUiAsync(Root, async () =>
            {
                await host.Settings.SaveSecurityMcpSettingsAsync(new UiSecurityMcpSettings(_scamShieldEnabled, _scamAiEscalation, _mcpEnabled)).ConfigureAwait(false);
                _feedback = "Security and MCP settings saved.";
            }, Invalidate), ButtonVariant.Default),
            UiHelpers.Label("MCP Client Configuration (stdio)", "mln-aw-section-label"),
            UiHelpers.Box("mln-aw-code", new UIText(McpSnippetJson))
        };
        if (!string.IsNullOrWhiteSpace(_feedback))
            nodes.Add(UiHelpers.Box("mln-aw-ok-box", new UIText(_feedback)));
        return UiHelpers.Box("mln-aw-col", nodes);
    }

    private Node BuildAccountCredentialEditor(MailienAwAuiHost host, UiAccountSummary acct)
    {
        var provider = acct.Provider.Trim().ToLowerInvariant();
        var isJmap = provider is "jmap" or "fastmail_jmap" or "fastmail";
        var isGmailOAuth = provider is "gmail_oauth" or "gmail_api";

        var inputs = new List<Node>();
        if (isJmap)
        {
            inputs.Add(UiHelpers.Field("New JMAP API token", new Input
            {
                IsSensitive = true,
                Placeholder = "Paste Fastmail JMAP API token...",
                Value = _editSecret,
                ValueChanged = v => _editSecret = v
            }));
            inputs.Add(UiHelpers.Field("CalDAV/CardDAV app password (optional)", new Input
            {
                IsSensitive = true,
                Placeholder = "Leave blank to keep existing",
                Value = _editDavSecret,
                ValueChanged = v => _editDavSecret = v
            }));
        }
        else if (isGmailOAuth)
        {
            inputs.Add(UiHelpers.Field("OAuth access token (optional if refresh + client JSON provided)", new Input
            {
                IsSensitive = true,
                Placeholder = "Paste Gmail OAuth access token...",
                Value = _editSecret,
                ValueChanged = v => _editSecret = v
            }));
            inputs.Add(UiHelpers.Field("OAuth refresh token (optional)", new Input
            {
                IsSensitive = true,
                Placeholder = "Paste Gmail OAuth refresh token...",
                Value = _editRefreshToken,
                ValueChanged = v => _editRefreshToken = v
            }));
            inputs.Add(UiHelpers.Field("OAuth client JSON (optional)", new Textarea
            {
                Rows = 3,
                Placeholder = "{\"installed\":{\"client_id\":\"...\",\"client_secret\":\"...\"}}",
                Value = _editOAuthClientJson,
                ValueChanged = v => _editOAuthClientJson = v
            }));
        }
        else
        {
            inputs.Add(UiHelpers.Field("New IMAP / SMTP password", new Input
            {
                IsSensitive = true,
                Placeholder = "Paste app password or mailbox password...",
                Value = _editSecret,
                ValueChanged = v => _editSecret = v
            }));
            inputs.Add(UiHelpers.Field("CalDAV/CardDAV password (optional)", new Input
            {
                IsSensitive = true,
                Placeholder = "Leave blank to keep existing",
                Value = _editDavSecret,
                ValueChanged = v => _editDavSecret = v
            }));
        }

        inputs.Add(UiHelpers.Box("mln-aw-row",
            UiHelpers.Btn(_busy ? "Saving..." : "Save & Test", () => _ = SaveAccountCredentialsAsync(host, acct.Id), ButtonVariant.Default, ButtonSize.Sm, disabled: _busy),
            UiHelpers.Btn("Cancel", CancelEditCredentials, ButtonVariant.Ghost, ButtonSize.Sm, disabled: _busy)));

        return UiHelpers.Box("mln-aw-col", inputs);
    }

    private Node BuildLogsTab(MailienAwAuiHost host)
    {
        var nodes = new List<Node>();

        var diag = _secretStoreDiag;
        var diagAvailable = diag?.IsAvailable ?? false;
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

        var failingAccounts = _accounts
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
                        _tab = "accounts";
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
            UiHelpers.Label($"Error Log ({_errorLogs.Count})", "mln-aw-section-label"),
            UiHelpers.Btn("Refresh", () => _ = RefreshLogsAsync(host), ButtonVariant.Outline, ButtonSize.Sm, disabled: _busy),
            UiHelpers.Btn("Clear Logs", () => _ = ClearLogsAsync(host), ButtonVariant.Destructive, ButtonSize.Sm, disabled: _busy || _errorLogs.Count == 0)));

        if (_errorLogs.Count == 0)
        {
            nodes.Add(UiHelpers.Box("mln-aw-empty", new UIText("No errors logged.")));
        }
        else
        {
            foreach (var entry in _errorLogs)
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

        if (!string.IsNullOrWhiteSpace(_feedback))
            nodes.Add(UiHelpers.Box("mln-aw-ok-box", new UIText(_feedback)));
        if (!string.IsNullOrWhiteSpace(_error))
            nodes.Add(UiHelpers.Box("mln-aw-error-box", new UIText(_error)));

        return UiHelpers.Box("mln-aw-col mln-aw-dialog-scroll", nodes);
    }

    private void BeginEditCredentials(string accountId)
    {
        _editingAccountId = accountId;
        _editSecret = string.Empty;
        _editDavSecret = string.Empty;
        _editRefreshToken = string.Empty;
        _editOAuthClientJson = string.Empty;
        _feedback = null;
        _error = null;
        Invalidate();
    }

    private void CancelEditCredentials()
    {
        _editingAccountId = null;
        _editSecret = string.Empty;
        _editDavSecret = string.Empty;
        _editRefreshToken = string.Empty;
        _editOAuthClientJson = string.Empty;
        Invalidate();
    }

    private async Task SaveAccountCredentialsAsync(MailienAwAuiHost host, string accountId)
    {
        _busy = true;
        _feedback = null;
        _error = null;
        Invalidate();
        try
        {
            var req = new UiUpdateAccountCredentialsRequest(
                AccountId: accountId,
                Secret: NullIfBlank(_editSecret),
                DavSecret: NullIfBlank(_editDavSecret),
                RefreshToken: NullIfBlank(_editRefreshToken),
                OAuthClientJson: NullIfBlank(_editOAuthClientJson));
            var (ok, saveMsg) = await host.Settings.UpdateAccountCredentialsAsync(req).ConfigureAwait(false);
            if (!ok)
            {
                _error = saveMsg;
                MailienAwAuiHost.PostToUi(Root, () =>
                    host.ShowErrorToastWithLogsAction("Credential update failed", saveMsg));
                return;
            }

            _editingAccountId = null;
            _editSecret = string.Empty;
            _editDavSecret = string.Empty;
            _editRefreshToken = string.Empty;
            _editOAuthClientJson = string.Empty;

            var (testOk, testMsg) = await host.Settings.TestAccountConnectionAsync(accountId).ConfigureAwait(false);
            _accounts = await host.Settings.GetAccountsAsync().ConfigureAwait(false);
            _errorLogs = await host.Settings.GetErrorLogsAsync().ConfigureAwait(false);
            _secretStoreDiag = await host.Settings.GetSecretStoreDiagnosticsAsync().ConfigureAwait(false);
            if (testOk)
            {
                _feedback = $"{saveMsg} {testMsg}";
                MailienAwAuiHost.PostToUi(Root, () =>
                {
                    host.State.RaiseDataChanged();
                    host.ShowToast("Credentials updated", _feedback, ToastVariant.Success);
                });
            }
            else
            {
                _error = $"{saveMsg} Connection test failed: {testMsg}";
                MailienAwAuiHost.PostToUi(Root, () =>
                {
                    host.State.RaiseDataChanged();
                    host.ShowErrorToastWithLogsAction("Credentials saved, test failed", testMsg);
                });
            }
        }
        catch (Exception ex)
        {
            _error = ex.Message;
            MailienAwAuiHost.PostToUi(Root, () =>
                host.ShowErrorToastWithLogsAction("Credential update error", ex.Message));
        }
        finally
        {
            _busy = false;
            MailienAwAuiHost.PostToUi(Root, Invalidate);
        }
    }

    private async Task RefreshLogsAsync(MailienAwAuiHost host)
    {
        _busy = true;
        Invalidate();
        try
        {
            _accounts = await host.Settings.GetAccountsAsync().ConfigureAwait(false);
            _errorLogs = await host.Settings.GetErrorLogsAsync().ConfigureAwait(false);
            _secretStoreDiag = await host.Settings.GetSecretStoreDiagnosticsAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _error = ex.Message;
        }
        finally
        {
            _busy = false;
            MailienAwAuiHost.PostToUi(Root, Invalidate);
        }
    }

    private async Task ClearLogsAsync(MailienAwAuiHost host)
    {
        _busy = true;
        _feedback = null;
        _error = null;
        Invalidate();
        try
        {
            await host.Settings.ClearErrorLogsAsync().ConfigureAwait(false);
            _errorLogs = await host.Settings.GetErrorLogsAsync().ConfigureAwait(false);
            _feedback = "Error logs cleared.";
        }
        catch (Exception ex)
        {
            _error = ex.Message;
        }
        finally
        {
            _busy = false;
            MailienAwAuiHost.PostToUi(Root, Invalidate);
        }
    }

    private AiClientConfig DraftAi() => new(
        Provider: _aiProvider,
        Model: _aiModel,
        BaseUrl: _aiBaseUrl,
        Enabled: _aiEnabled && _aiProvider != AiProviderKind.None,
        HasApiKey: _aiHasSavedKey && !_clearApiKey);

    private async Task TestConnectionAsync(MailienAwAuiHost host)
    {
        _busy = true;
        _feedback = null;
        _error = null;
        _testResult = null;
        Invalidate();
        try
        {
            var overrideKey = string.IsNullOrWhiteSpace(_aiApiKeyInput) ? null : _aiApiKeyInput;
            _testResult = await host.Settings.TestAiConnectionAsync(DraftAi(), overrideKey).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _error = ex.Message;
        }
        finally
        {
            _busy = false;
            MailienAwAuiHost.PostToUi(Root, Invalidate);
        }
    }

    private async Task SaveAiAsync(MailienAwAuiHost host)
    {
        _busy = true;
        _feedback = null;
        _error = null;
        Invalidate();
        try
        {
            var overrideKey = string.IsNullOrWhiteSpace(_aiApiKeyInput) ? null : _aiApiKeyInput;
            await host.Settings.SaveAiConfigAsync(DraftAi(), overrideKey, _clearApiKey).ConfigureAwait(false);
            if (_clearDecisionsApiKey || !string.IsNullOrWhiteSpace(_decisionsApiKeyInput))
                await host.Settings.SaveGeminiDecisionsApiKeyAsync(_decisionsApiKeyInput, _clearDecisionsApiKey).ConfigureAwait(false);
            var reloaded = await host.Settings.GetAiConfigAsync().ConfigureAwait(false);
            _aiProvider = AiProviderKind.Normalize(reloaded.Provider);
            _aiModel = reloaded.Model;
            _aiBaseUrl = reloaded.BaseUrl;
            _aiEnabled = reloaded.Enabled;
            _aiHasSavedKey = reloaded.HasApiKey;
            _aiApiKeyInput = string.Empty;
            _clearApiKey = false;
            (_hasDedicatedDecisionsKey, _hasEffectiveDecisionsKey, _decisionsKeySource) =
                await host.Settings.GetGeminiDecisionsKeyStatusAsync().ConfigureAwait(false);
            _decisionsApiKeyInput = string.Empty;
            _clearDecisionsApiKey = false;
            _feedback = _aiEnabled
                ? $"Saved {AiProviderKind.DisplayName(_aiProvider)} ({_aiModel}). Active immediately."
                : "AI client disabled.";
            MailienAwAuiHost.PostToUi(Root, () => host.ShowToast("AI settings saved", _feedback, ToastVariant.Success));
        }
        catch (Exception ex)
        {
            _error = ex.Message;
        }
        finally
        {
            _busy = false;
            MailienAwAuiHost.PostToUi(Root, Invalidate);
        }
    }

    private async Task AddFastmailAsync(MailienAwAuiHost host)
    {
        _feedback = null;
        _error = null;
        if (string.IsNullOrWhiteSpace(_fmEmail) || string.IsNullOrWhiteSpace(_fmToken))
        {
            _error = "Fastmail email and JMAP API token are required.";
            Invalidate();
            return;
        }
        _busy = true;
        Invalidate();
        try
        {
            var davSecret = string.IsNullOrWhiteSpace(_fmDavSecret) ? null : _fmDavSecret.Trim();
            var acct = await host.Settings.AddAccountAsync(new UiAddAccountRequest(
                _fmEmail,
                _fmName,
                "jmap",
                _fmToken,
                "https://api.fastmail.com/jmap/session",
                DavSecret: davSecret)).ConfigureAwait(false);
            _fmEmail = string.Empty;
            _fmName = string.Empty;
            _fmToken = string.Empty;
            _fmDavSecret = string.Empty;
            _accounts = await host.Settings.GetAccountsAsync().ConfigureAwait(false);
            _feedback = $"Added Fastmail account {acct.Email}.";
            MailienAwAuiHost.PostToUi(Root, () => host.State.RaiseDataChanged());
        }
        catch (Exception ex)
        {
            _error = ex.Message;
        }
        finally
        {
            _busy = false;
            MailienAwAuiHost.PostToUi(Root, Invalidate);
        }
    }

    private async Task AddGmailAsync(MailienAwAuiHost host)
    {
        _feedback = null;
        _error = null;
        if (string.IsNullOrWhiteSpace(_gmEmail) || string.IsNullOrWhiteSpace(_gmAppPassword))
        {
            _error = "Gmail address and app password are required.";
            Invalidate();
            return;
        }
        _busy = true;
        Invalidate();
        try
        {
            var acct = await host.Settings.AddAccountAsync(new UiAddAccountRequest(_gmEmail, _gmName, "imap", _gmAppPassword, "imap.gmail.com")).ConfigureAwait(false);
            _gmEmail = string.Empty;
            _gmName = string.Empty;
            _gmAppPassword = string.Empty;
            _accounts = await host.Settings.GetAccountsAsync().ConfigureAwait(false);
            _feedback = $"Added Gmail account {acct.Email}.";
            MailienAwAuiHost.PostToUi(Root, () => host.State.RaiseDataChanged());
        }
        catch (Exception ex)
        {
            _error = ex.Message;
        }
        finally
        {
            _busy = false;
            MailienAwAuiHost.PostToUi(Root, Invalidate);
        }
    }

    private async Task AddGmailOAuthAsync(MailienAwAuiHost host)
    {
        _feedback = null;
        _error = null;
        if (string.IsNullOrWhiteSpace(_gmOAuthEmail) || string.IsNullOrWhiteSpace(_gmOAuthToken))
        {
            _error = "Gmail address and OAuth access token are required.";
            Invalidate();
            return;
        }
        _busy = true;
        Invalidate();
        try
        {
            var acct = await host.Settings.AddAccountAsync(new UiAddAccountRequest(
                _gmOAuthEmail,
                _gmOAuthName,
                "gmail_oauth",
                _gmOAuthToken)).ConfigureAwait(false);
            _gmOAuthEmail = string.Empty;
            _gmOAuthName = string.Empty;
            _gmOAuthToken = string.Empty;
            _accounts = await host.Settings.GetAccountsAsync().ConfigureAwait(false);
            _feedback = $"Added Gmail OAuth account {acct.Email}.";
            MailienAwAuiHost.PostToUi(Root, () => host.State.RaiseDataChanged());
        }
        catch (Exception ex)
        {
            _error = ex.Message;
        }
        finally
        {
            _busy = false;
            MailienAwAuiHost.PostToUi(Root, Invalidate);
        }
    }

    private async Task AddCustomAccountAsync(MailienAwAuiHost host)
    {
        _feedback = null;
        _error = null;
        if (string.IsNullOrWhiteSpace(_customEmail) || string.IsNullOrWhiteSpace(_customImapServer) || string.IsNullOrWhiteSpace(_customPassword))
        {
            _error = "Email, IMAP host, and password are required for custom accounts.";
            Invalidate();
            return;
        }
        _busy = true;
        Invalidate();
        try
        {
            var acct = await host.Settings.AddAccountAsync(new UiAddAccountRequest(
                _customEmail,
                _customName,
                "imap_smtp",
                _customPassword,
                _customImapServer.Trim(),
                NullIfBlank(_customCalDavUrl),
                NullIfBlank(_customCardDavUrl),
                NullIfBlank(_customDavSecret))).ConfigureAwait(false);
            _customEmail = string.Empty;
            _customName = string.Empty;
            _customImapServer = string.Empty;
            _customPassword = string.Empty;
            _customCalDavUrl = string.Empty;
            _customCardDavUrl = string.Empty;
            _customDavSecret = string.Empty;
            _accounts = await host.Settings.GetAccountsAsync().ConfigureAwait(false);
            _feedback = $"Added custom account {acct.Email}.";
            MailienAwAuiHost.PostToUi(Root, () => host.State.RaiseDataChanged());
        }
        catch (Exception ex)
        {
            _error = ex.Message;
        }
        finally
        {
            _busy = false;
            MailienAwAuiHost.PostToUi(Root, Invalidate);
        }
    }

    private async Task TestAccountAsync(MailienAwAuiHost host, string id)
    {
        _busy = true;
        _feedback = null;
        _error = null;
        Invalidate();
        try
        {
            var (ok, message) = await host.Settings.TestAccountConnectionAsync(id).ConfigureAwait(false);
            if (ok)
                _feedback = message;
            else
                _error = message;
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
            _error = ex.Message;
        }
        finally
        {
            _busy = false;
            MailienAwAuiHost.PostToUi(Root, Invalidate);
        }
    }

    private async Task SyncAccountAsync(MailienAwAuiHost host, string id)
    {
        _busy = true;
        _feedback = null;
        _error = null;
        Invalidate();
        try
        {
            var message = await host.Settings.SyncAccountAsync(id).ConfigureAwait(false);
            _accounts = await host.Settings.GetAccountsAsync().ConfigureAwait(false);
            _errorLogs = await host.Settings.GetErrorLogsAsync().ConfigureAwait(false);
            var syncedAcct = _accounts.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.Ordinal));
            var hasError = message.StartsWith("Sync failed:", StringComparison.OrdinalIgnoreCase)
                           || !string.IsNullOrWhiteSpace(syncedAcct?.LastError);
            if (hasError)
            {
                _error = !string.IsNullOrWhiteSpace(syncedAcct?.LastError) ? syncedAcct.LastError : message;
                _feedback = null;
            }
            else
            {
                _feedback = message;
                _error = null;
            }

            MailienAwAuiHost.PostToUi(Root, () =>
            {
                host.State.RaiseDataChanged();
                if (hasError)
                    host.ShowErrorToastWithLogsAction("Account sync error", _error);
                else
                    host.ShowToast("Account synced", message, ToastVariant.Info);
            });
        }
        catch (Exception ex)
        {
            _error = ex.Message;
        }
        finally
        {
            _busy = false;
            MailienAwAuiHost.PostToUi(Root, Invalidate);
        }
    }

    private async Task RemoveAccountAsync(MailienAwAuiHost host, string id)
    {
        _busy = true;
        _feedback = null;
        _error = null;
        Invalidate();
        try
        {
            await host.Settings.RemoveAccountAsync(id).ConfigureAwait(false);
            _accounts = await host.Settings.GetAccountsAsync().ConfigureAwait(false);
            _feedback = "Account removed.";
            MailienAwAuiHost.PostToUi(Root, () => host.State.RaiseDataChanged());
        }
        catch (Exception ex)
        {
            _error = ex.Message;
        }
        finally
        {
            _busy = false;
            MailienAwAuiHost.PostToUi(Root, Invalidate);
        }
    }

    private async Task SaveCloudSettingsAsync(MailienAwAuiHost host)
    {
        _busy = true;
        _feedback = null;
        _error = null;
        Invalidate();
        try
        {
            await host.Settings.SaveCloudSettingsAsync(new UiCloudSettings(_cloudServerUrl)).ConfigureAwait(false);
            _cloudStatus = await host.Settings.GetCloudSyncStatusAsync().ConfigureAwait(false);
            _feedback = "Cloud sync URL saved.";
        }
        catch (Exception ex)
        {
            _error = ex.Message;
        }
        finally
        {
            _busy = false;
            MailienAwAuiHost.PostToUi(Root, Invalidate);
        }
    }

    private async Task SyncCloudNowAsync(MailienAwAuiHost host)
    {
        _busy = true;
        _feedback = null;
        _error = null;
        Invalidate();
        try
        {
            await host.Settings.SaveCloudSettingsAsync(new UiCloudSettings(_cloudServerUrl)).ConfigureAwait(false);
            var status = await host.Settings.SyncCloudNowAsync(
                NullIfBlank(_cloudPassphrase),
                NullIfBlank(_cloudAuthToken),
                NullIfBlank(_cloudUserId)).ConfigureAwait(false);
            _cloudStatus = status;
            if (status.Ok)
            {
                _cloudPassphrase = string.Empty;
                _cloudAuthToken = string.Empty;
                _feedback = status.Message ?? $"Vault synced (seq {status.LastSeq}).";
                MailienAwAuiHost.PostToUi(Root, () =>
                {
                    host.State.RaiseDataChanged();
                    host.ShowToast("Vault synced", _feedback, ToastVariant.Success);
                });
            }
            else
            {
                _error = status.Message ?? "Cloud sync failed.";
                MailienAwAuiHost.PostToUi(Root, () =>
                    host.ShowToast("Cloud sync failed", _error, ToastVariant.Error));
            }
        }
        catch (Exception ex)
        {
            _error = ex.Message;
        }
        finally
        {
            _busy = false;
            MailienAwAuiHost.PostToUi(Root, Invalidate);
        }
    }

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

public sealed class PackPickerDialog : Component
{
    private MailienAwAuiHost? _host;
    private bool _showSaveForm;
    private string _packName = string.Empty;
    private string _packSlug = string.Empty;
    private bool _nameEditedManually;
    private bool _slugEditedManually;
    private bool _descEditedManually;
    private bool _tagsEditedManually;
    private string _packDescription = string.Empty;
    private string _packTags = string.Empty;
    private bool _saveCurrentViewOnly;
    private bool _includeRulesAndLenses = true;
    private bool _includeOverlays = true;
    private string? _saveError;

    protected override void OnMount()
    {
        _host = Use<MailienAwAuiHost>();
        _host.State.Changed += OnStateChanged;
        if (_host.State.ConsumePackPickerStartInSaveMode())
        {
            BeginSaveForm(_host);
            Invalidate();
        }
    }

    protected override void OnUnmount()
    {
        if (_host is not null)
            _host.State.Changed -= OnStateChanged;
    }

    private void OnStateChanged()
    {
        MailienAwAuiHost.PostToUi(Root, () =>
        {
            if (_host is not null && _host.State.ConsumePackPickerStartInSaveMode())
                BeginSaveForm(_host);
            Invalidate();
        });
    }

    private void BeginSaveForm(MailienAwAuiHost host)
    {
        _showSaveForm = true;
        _saveError = null;
        _nameEditedManually = false;
        _slugEditedManually = false;
        _descEditedManually = false;
        _tagsEditedManually = false;

        var isBuiltInBase = host.State.PackCatalog.IsBuiltInSlug(host.State.BaseSpec.Metadata.Slug);
        var hasMultipleViews = host.State.BaseSpec.Perspectives.Count > 1;
        var activeView = host.State.ActivePerspective;
        var isOnSecondaryView = activeView is not null &&
                                host.State.BaseSpec.Perspectives.Count > 1 &&
                                !string.Equals(activeView.Id, host.State.BaseSpec.Perspectives[0].Id, StringComparison.Ordinal);

        // When sculpting a view (e.g. TweetDeck) on top of a built-in pack, default to saving just that view as a clean layout pack.
        _saveCurrentViewOnly = activeView is not null && (isOnSecondaryView || (isBuiltInBase && hasMultipleViews));
        _includeRulesAndLenses = !_saveCurrentViewOnly;
        _includeOverlays = _includeRulesAndLenses && host.State.ActiveOverlayPacks.Count > 0;

        ApplySuggestedMetadata(host);
    }

    private void ApplySuggestedMetadata(MailienAwAuiHost host)
    {
        var current = host.State.BaseSpec.Metadata;
        var isBuiltInBase = host.State.PackCatalog.IsBuiltInSlug(current.Slug);
        var activeView = host.State.ActivePerspective;

        string suggestedName;
        string suggestedSlug;
        string suggestedDesc;
        string suggestedTags;

        if (_saveCurrentViewOnly && activeView is not null)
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
                ? current.Slug!
                : StarterPackCatalog.Slugify(suggestedName);
            suggestedDesc = string.IsNullOrWhiteSpace(current.Description)
                ? $"Custom workspace pack with {host.State.BaseSpec.Perspectives.Count} view(s)."
                : current.Description;
            suggestedTags = string.Join(", ", current.Tags.Where(t => !string.Equals(t, "starter", StringComparison.OrdinalIgnoreCase)));
        }
        else
        {
            var baseTitle = activeView is not null && !string.IsNullOrWhiteSpace(activeView.Title)
                ? $"{activeView.Title.Trim()} Workspace"
                : "My Custom Workspace";
            suggestedName = baseTitle;
            suggestedSlug = StarterPackCatalog.Slugify(baseTitle);
            if (string.IsNullOrEmpty(suggestedSlug) || host.State.PackCatalog.IsBuiltInSlug(suggestedSlug))
                suggestedSlug = $"{suggestedSlug}-custom";
            suggestedDesc = $"Custom workspace pack with {host.State.BaseSpec.Perspectives.Count} view(s).";
            suggestedTags = "workspace";
        }

        if (!_nameEditedManually)
            _packName = suggestedName;
        if (!_slugEditedManually)
            _packSlug = suggestedSlug;
        if (!_descEditedManually)
            _packDescription = suggestedDesc;
        if (!_tagsEditedManually)
            _packTags = suggestedTags;
    }

    private void SaveCurrentPack(MailienAwAuiHost host)
    {
        _saveError = null;
        var tags = _packTags
            .Split([',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

        var onlyViewId = _saveCurrentViewOnly ? host.State.ActivePerspective?.Id : null;
        var (ok, error, pack) = host.State.SaveCurrentWorkspaceAsPack(
            name: _packName,
            slug: _packSlug,
            description: _packDescription,
            tags: tags.Count > 0 ? tags : null,
            includeOverlayRules: _includeRulesAndLenses && _includeOverlays,
            activateAfterSave: true,
            onlyPerspectiveId: onlyViewId,
            includeRulesAndLenses: _includeRulesAndLenses);

        if (!ok || pack is null)
        {
            _saveError = error ?? "Could not save custom pack.";
            Invalidate();
            return;
        }

        _showSaveForm = false;
        host.ShowToast("Custom pack saved", $"{pack.Name} ({pack.Slug})", ToastVariant.Success);
        Invalidate();
    }

    protected override Node Build()
    {
        var host = _host ??= Use<MailienAwAuiHost>();
        if (host.State.ConsumePackPickerStartInSaveMode())
            BeginSaveForm(host);

        var baseSlug = host.State.BaseSpec.Metadata.Slug;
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
                _showSaveForm ? "Hide Save Form" : "Save Current as Pack",
                () =>
                {
                    if (_showSaveForm)
                    {
                        _showSaveForm = false;
                        _saveError = null;
                    }
                    else
                    {
                        BeginSaveForm(host);
                    }
                    Invalidate();
                },
                _showSaveForm ? ButtonVariant.Outline : ButtonVariant.Default,
                ButtonSize.Sm));

        var dialogBody = new List<Node>();
        if (_showSaveForm)
        {
            var baseViews = host.State.BaseSpec.Perspectives;
            var savedViews = _saveCurrentViewOnly && activeView is not null
                ? new[] { activeView }
                : baseViews.ToArray();
            var effectiveRuleCount = !_includeRulesAndLenses
                ? 0
                : (_includeOverlays ? host.State.ActiveSpec.Rules.Count : host.State.BaseSpec.Rules.Count);
            var effectiveLensCount = !_includeRulesAndLenses
                ? 0
                : (_includeOverlays ? host.State.ActiveSpec.Lenses.Count : host.State.BaseSpec.Lenses.Count);
            var savedViewNames = string.Join(", ", savedViews.Select(v => v.Title));
            var previewSummary = $"Will save: {savedViews.Length} view{(savedViews.Length == 1 ? "" : "s")} ({savedViewNames}) · {effectiveRuleCount} rule{(effectiveRuleCount == 1 ? "" : "s")} · {effectiveLensCount} lens{(effectiveLensCount == 1 ? "" : "es")}";

            var scopeRow = new List<Node>();
            if (activeView is not null)
            {
                scopeRow.Add(UiHelpers.Btn(
                    $"Current view only ({activeView.Title})",
                    () =>
                    {
                        _saveCurrentViewOnly = true;
                        _includeRulesAndLenses = false;
                        _includeOverlays = false;
                        ApplySuggestedMetadata(host);
                        Invalidate();
                    },
                    _saveCurrentViewOnly ? ButtonVariant.Default : ButtonVariant.Outline,
                    ButtonSize.Xs));
            }
            scopeRow.Add(UiHelpers.Btn(
                $"All views ({baseViews.Count})",
                () =>
                {
                    _saveCurrentViewOnly = false;
                    _includeRulesAndLenses = true;
                    _includeOverlays = activeOverlays.Count > 0;
                    ApplySuggestedMetadata(host);
                    Invalidate();
                },
                !_saveCurrentViewOnly ? ButtonVariant.Default : ButtonVariant.Outline,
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
                        Value = _packName,
                        ValueChanged = v =>
                        {
                            _nameEditedManually = true;
                            _packName = v;
                            if (!_slugEditedManually)
                            {
                                _packSlug = StarterPackCatalog.Slugify(v);
                                Invalidate();
                            }
                        },
                        Placeholder = "e.g. TweetDeck Labels"
                    }),
                    UiHelpers.Field("Slug (file name & id)", new Input
                    {
                        Key = "pack-save-slug",
                        Class = "w-full min-w-0 overflow-hidden",
                        Value = _packSlug,
                        ValueChanged = v =>
                        {
                            _slugEditedManually = true;
                            _packSlug = v;
                        },
                        Placeholder = "e.g. tweetdeck-labels"
                    })),
                UiHelpers.Field("Description", new Input
                {
                    Key = "pack-save-desc",
                    Class = "w-full min-w-0 overflow-hidden",
                    Value = _packDescription,
                    ValueChanged = v =>
                    {
                        _descEditedManually = true;
                        _packDescription = v;
                    },
                    Placeholder = "Short summary of views and rules in this pack"
                }),
                UiHelpers.Field("Tags (comma-separated, optional)", new Input
                {
                    Key = "pack-save-tags",
                    Class = "w-full min-w-0 overflow-hidden",
                    Value = _packTags,
                    ValueChanged = v =>
                    {
                        _tagsEditedManually = true;
                        _packTags = v;
                    },
                    Placeholder = "tweetdeck, labels, workflow"
                })
            };

            var baseRuleCount = host.State.BaseSpec.Rules.Count;
            var baseLensCount = host.State.BaseSpec.Lenses.Count;
            if (baseRuleCount > 0 || baseLensCount > 0 || activeOverlays.Count > 0)
            {
                formNodes.Add(UiHelpers.Box("mln-aw-row",
                    new Switch
                    {
                        Id = "aw-pack-save-rules",
                        Checked = _includeRulesAndLenses,
                        CheckedChanged = v =>
                        {
                            _includeRulesAndLenses = v;
                            if (!v) _includeOverlays = false;
                            Invalidate();
                        }
                    },
                    new Label
                    {
                        For = "aw-pack-save-rules",
                        Children = [new UIText($"Include rules & lenses ({baseRuleCount} rule{(baseRuleCount == 1 ? "" : "s")}, {baseLensCount} lens{(baseLensCount == 1 ? "" : "es")})")]
                    }));
            }

            if (_includeRulesAndLenses && activeOverlays.Count > 0)
            {
                formNodes.Add(UiHelpers.Box("mln-aw-row",
                    new Switch
                    {
                        Id = "aw-pack-save-overlays",
                        Checked = _includeOverlays,
                        CheckedChanged = v => { _includeOverlays = v; Invalidate(); }
                    },
                    new Label
                    {
                        For = "aw-pack-save-overlays",
                        Children = [new UIText($"Also bundle rules & lenses from {activeOverlays.Count} active add-on pack(s)")]
                    }));
            }

            if (!string.IsNullOrWhiteSpace(host.State.PackCatalog.UserPacksDirectory))
            {
                var previewSlug = string.IsNullOrWhiteSpace(_packSlug) ? "<slug>" : StarterPackCatalog.Slugify(_packSlug);
                formNodes.Add(UiHelpers.Label(
                    $"Saved to {System.IO.Path.Combine(host.State.PackCatalog.UserPacksDirectory!, $"{previewSlug}.mailien.yaml")}",
                    "mln-aw-muted"));
            }

            if (!string.IsNullOrWhiteSpace(_saveError))
                formNodes.Add(UiHelpers.Box("mln-aw-error-box", new UIText(_saveError)));

            formNodes.Add(UiHelpers.Box("mln-aw-row",
                UiHelpers.Btn("Save Pack", () => SaveCurrentPack(host), ButtonVariant.Default, ButtonSize.Sm),
                UiHelpers.Btn("Cancel", () => { _showSaveForm = false; _saveError = null; Invalidate(); }, ButtonVariant.Outline, ButtonSize.Sm)));

            dialogBody.Add(UiHelpers.Box("mln-aw-lens-card", formNodes));
        }

        var cards = new List<Node>();
        foreach (var pack in host.State.PackCatalog.Packs)
        {
            var isCurrentLayout = string.Equals(baseSlug, pack.Slug, StringComparison.OrdinalIgnoreCase);
            var isOverlayEnabled = host.State.IsOverlayPackEnabled(pack.Slug);
            var (viewCount, ruleCount, lensCount) = InspectPackCounts(pack.SpecYaml);
            var countsLabel = $"{viewCount} view{(viewCount == 1 ? "" : "s")} · {ruleCount} rule{(ruleCount == 1 ? "" : "s")} · {lensCount} lens{(lensCount == 1 ? "" : "es")}";

            var tagChips = new List<Node> { UiHelpers.Chip(countsLabel, BadgeVariant.Secondary) };
            foreach (var t in pack.Tags)
                tagChips.Add(UiHelpers.Chip(t, BadgeVariant.Outline));

            var capturedPack = pack;
            var controls = new List<Node>
            {
                UiHelpers.Btn(
                    isCurrentLayout ? "Active Layout" : "Use Layout",
                    () =>
                    {
                        host.State.SetSearchQuery(string.Empty);
                        host.State.SwitchStarterPack(capturedPack.Slug);
                        host.ShowToast("Layout pack applied", capturedPack.Name, ToastVariant.Success);
                    },
                    isCurrentLayout ? ButtonVariant.Outline : ButtonVariant.Default,
                    ButtonSize.Sm)
            };

            if (ruleCount > 0 || lensCount > 0)
            {
                var switchId = $"aw-pack-overlay-{capturedPack.Slug}";
                controls.Add(UiHelpers.Box("mln-aw-row",
                    new Switch
                    {
                        Id = switchId,
                        Checked = isOverlayEnabled,
                        CheckedChanged = enabled =>
                        {
                            host.State.SetOverlayPackEnabled(capturedPack.Slug, enabled);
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
                        Children =
                        [
                            UiHelpers.Box("mln-aw-thread-top",
                                new CardTitle { Children = [new UIText(pack.Name)] },
                                UiHelpers.Box("mln-aw-row", headerBadges)),
                            new CardDescription { Children = [new UIText(pack.Description)] }
                        ]
                    },
                    new CardContent
                    {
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
                        UiHelpers.Box("mln-aw-dialog-scroll", UiHelpers.Box("mln-aw-col", dialogBody))
                    ]
                }
            ]
        };
    }

    private static (int Views, int Rules, int Lenses) InspectPackCounts(string yaml)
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

public sealed class ComposeDialog : Component
{
    private string _to = string.Empty;
    private string _cc = string.Empty;
    private string _subject = string.Empty;
    private string _body = string.Empty;

    protected override Node Build()
    {
        var host = Use<MailienAwAuiHost>();
        return new Dialog
        {
            Open = true,
            OpenChanged = open => { if (!open) host.State.ToggleCompose(false); },
            Children =
            [
                new DialogContent
                {
                    Size = DialogSize.Default,
                    ShowCloseButton = true,
                    CloseOnEscape = true,
                    CloseOnOutsideClick = true,
                    Children =
                    [
                        new DialogHeader
                        {
                            Children = [new DialogTitle { Children = [new UIText("New Message")] }]
                        },
                        UiHelpers.Box("mln-aw-col",
                            UiHelpers.Field("To", new Input { Value = _to, ValueChanged = v => _to = v, Placeholder = "recipient@example.org" }),
                            UiHelpers.Field("Cc", new Input { Value = _cc, ValueChanged = v => _cc = v, Placeholder = "optional" }),
                            UiHelpers.Field("Subject", new Input { Value = _subject, ValueChanged = v => _subject = v, Placeholder = "Subject" }),
                            UiHelpers.Field("Message", new Textarea { Value = _body, ValueChanged = v => _body = v, Rows = 6, Placeholder = "Write your message..." })),
                        new DialogFooter
                        {
                            Children =
                            [
                                UiHelpers.Btn("Cancel", () => host.State.ToggleCompose(false), ButtonVariant.Outline),
                                UiHelpers.Btn("Send", () => _ = host.RunUiAsync(Root, async () =>
                                {
                                    await host.Data.SendMessageAsync(new UiComposeDraft(_to, _cc, string.Empty, _subject, _body)).ConfigureAwait(false);
                                    MailienAwAuiHost.PostToUi(Root, () =>
                                    {
                                        host.State.ToggleCompose(false);
                                        host.State.RaiseDataChanged();
                                        host.ShowToast("Message sent", _subject, ToastVariant.Success);
                                    });
                                }, Invalidate), ButtonVariant.Default)
                            ]
                        }
                    ]
                }
            ]
        };
    }
}

public sealed class LensInspectorDialog : Component
{
    private LensSpec? _loaded;
    private string _name = string.Empty;
    private string _ns = string.Empty;
    private string _query = string.Empty;
    private string _script = string.Empty;
    private string? _error;

    protected override Node Build()
    {
        var host = Use<MailienAwAuiHost>();
        var lens = host.State.InspectedLens;
        if (lens is null)
            return UiHelpers.Box();

        if (!ReferenceEquals(_loaded, lens))
        {
            _loaded = lens;
            _name = lens.Name;
            _ns = lens.AnnotationNamespace;
            _query = lens.MatchQuery;
            _script = lens.ExtractorScript ?? string.Empty;
            _error = null;
        }

        var body = new List<Node>
        {
            UiHelpers.Field("Name", new Input { Value = _name, ValueChanged = v => _name = v }),
            UiHelpers.Field("Annotation Namespace", new Input { Value = _ns, ValueChanged = v => _ns = v }),
            UiHelpers.Field("Match Query", new Input { Value = _query, ValueChanged = v => _query = v }),
            UiHelpers.Field("Extractor Script (optional Roslyn C#)", new Textarea { Value = _script, ValueChanged = v => _script = v, Rows = 5 })
        };
        if (!string.IsNullOrWhiteSpace(_error))
            body.Add(UiHelpers.Box("mln-aw-error-box", new UIText(_error)));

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
                                    var res = host.State.ForkLens(lens, _name);
                                    _error = res.IsValid ? null : string.Join("; ", res.Errors.Select(e => e.Message));
                                    if (res.IsValid) host.ShowToast("Lens forked", _name, ToastVariant.Success);
                                    Invalidate();
                                }, ButtonVariant.Default),
                                UiHelpers.Btn("Save to Spec", () =>
                                {
                                    var updated = new LensSpec
                                    {
                                        Id = lens.Id,
                                        Name = _name,
                                        Description = lens.Description,
                                        AnnotationNamespace = _ns,
                                        MatchQuery = _query,
                                        ExtractorScript = string.IsNullOrWhiteSpace(_script) ? null : _script,
                                        RegexExtractors = lens.RegexExtractors,
                                        ListChipTemplate = lens.ListChipTemplate,
                                        Card = lens.Card
                                    };
                                    var res = host.State.SaveLens(updated);
                                    _error = res.IsValid ? null : string.Join("; ", res.Errors.Select(e => e.Message));
                                    if (res.IsValid) host.ShowToast("Lens saved", _name, ToastVariant.Success);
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
    private static readonly string[] QuickLabels = ["VIP", "Work", "PaperTrail", "FollowUp"];
    private string _labelInput = string.Empty;

    public UiThreadSummary? Thread { get; set; }
    public Action? OnClose { get; set; }

    protected override bool PropsEqual(Component other) =>
        other is LabelPromptDialog o && Equals(Thread?.Id, o.Thread?.Id) && Equals(OnClose, o.OnClose);

    protected override void AdoptProps(Component other)
    {
        if (other is LabelPromptDialog o)
        {
            Thread = o.Thread;
            OnClose = o.OnClose;
        }
    }

    protected override Node Build()
    {
        var host = Use<MailienAwAuiHost>();
        var thread = Thread;
        if (thread is null)
            return UiHelpers.Box();

        var builtIns = new HashSet<string>(["Inbox", "Archive", "Trash", "Sent", "Drafts", "Starred", "Snoozed"], StringComparer.OrdinalIgnoreCase);
        var chips = thread.Labels
            .Where(l => !builtIns.Contains(l))
            .Concat(QuickLabels)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(8)
            .Select(lbl =>
            {
                var hasIt = thread.Labels.Contains(lbl, StringComparer.OrdinalIgnoreCase);
                return (Node)UiHelpers.Btn(
                    hasIt ? $"× {lbl}" : $"+ {lbl}",
                    () => _ = ApplyAsync(host, thread, hasIt ? "remove_label" : "label", lbl),
                    hasIt ? ButtonVariant.Default : ButtonVariant.Outline,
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
                                new DialogDescription { Children = [new UIText(thread.Subject)] }
                            ]
                        },
                        UiHelpers.Box("mln-aw-col",
                            UiHelpers.Box("mln-aw-row",
                                new Input { Class = "flex-1", Placeholder = "New label...", Value = _labelInput, ValueChanged = v => _labelInput = v },
                                UiHelpers.Btn("Add", () =>
                                {
                                    if (!string.IsNullOrWhiteSpace(_labelInput))
                                        _ = ApplyAsync(host, thread, "label", _labelInput.Trim());
                                }, ButtonVariant.Default)),
                            UiHelpers.Box("mln-aw-tag-row", chips))
                    ]
                }
            ]
        };
    }

    private async Task ApplyAsync(MailienAwAuiHost host, UiThreadSummary thread, string action, string label)
    {
        await host.Data.ApplyThreadActionAsync(thread.Id, action, label).ConfigureAwait(false);
        MailienAwAuiHost.PostToUi(Root, () =>
        {
            _labelInput = string.Empty;
            host.State.RaiseDataChanged();
            host.ShowToast(action == "label" ? $"Added '{label}'" : $"Removed '{label}'", thread.Subject, ToastVariant.Info);
            OnClose?.Invoke();
        });
    }
}
