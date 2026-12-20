using System;
using System.Collections.Generic;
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
    private AiConnectionTestResult? _testResult;

    private IReadOnlyList<UiAccountSummary> _accounts = [];
    private string _fmEmail = string.Empty;
    private string _fmName = string.Empty;
    private string _fmToken = string.Empty;
    private string _gmEmail = string.Empty;
    private string _gmName = string.Empty;
    private string _gmAppPassword = string.Empty;

    private string _cloudServerUrl = UiCloudSettings.DefaultServerUrl;
    private bool _scamShieldEnabled = true;
    private bool _scamAiEscalation = true;
    private bool _mcpEnabled = true;

    protected override void OnMount()
    {
        _host = Use<MailienAwAuiHost>();
        _tab = _host.State.ActiveSettingsTab;
        if (!_loaded)
        {
            _loaded = true;
            _ = LoadAsync(_host);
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
        _accounts = await host.Settings.GetAccountsAsync().ConfigureAwait(false);
        var cloud = await host.Settings.GetCloudSettingsAsync().ConfigureAwait(false);
        _cloudServerUrl = cloud.ServerUrl;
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
                                new DialogDescription { Children = [new UIText("Configure AI providers, mail accounts, encrypted cloud sync, and MCP.")] }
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
                                        new TabsTrigger { Value = "security", Children = [new UIText("Scam & MCP")] }
                                    ]
                                },
                                new TabsContent { Value = "ai", Children = [BuildAiTab(host)] },
                                new TabsContent { Value = "accounts", Children = [BuildAccountsTab(host)] },
                                new TabsContent { Value = "cloud", Children = [BuildCloudTab(host)] },
                                new TabsContent { Value = "security", Children = [BuildSecurityTab(host)] }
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
                        : UiHelpers.Chip("Secret Store", BadgeVariant.Secondary)))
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
            nodes.Add(UiHelpers.Box("mln-aw-empty", new UIText("No mail accounts configured yet. Add Fastmail or Gmail below.")));
        }
        else
        {
            foreach (var acct in _accounts)
            {
                nodes.Add(UiHelpers.Box("mln-aw-message-card",
                    UiHelpers.Box("mln-aw-thread-top",
                        UiHelpers.Box("mln-aw-col",
                            UiHelpers.Label(acct.DisplayName, "mln-aw-thread-sender"),
                            UiHelpers.Label($"{acct.Email} · {acct.Provider}", "mln-aw-muted")),
                        UiHelpers.Box("mln-aw-row",
                            UiHelpers.Btn("Sync", () => _ = SyncAccountAsync(host, acct.Id)),
                            UiHelpers.Btn("Remove", () => _ = RemoveAccountAsync(host, acct.Id), ButtonVariant.Destructive)))));
            }
        }

        nodes.Add(UiHelpers.Label("Add Fastmail (JMAP)", "mln-aw-section-label"));
        nodes.Add(UiHelpers.Box("mln-aw-grid-2",
            new Input { Placeholder = "you@fastmail.com", Value = _fmEmail, ValueChanged = v => _fmEmail = v },
            new Input { Placeholder = "Display name", Value = _fmName, ValueChanged = v => _fmName = v },
            new Input { IsSensitive = true, Placeholder = "JMAP API token", Value = _fmToken, ValueChanged = v => _fmToken = v },
            UiHelpers.Btn("Add Fastmail", () => _ = AddFastmailAsync(host), ButtonVariant.Default)));

        nodes.Add(UiHelpers.Label("Add Gmail (IMAP + App Password)", "mln-aw-section-label"));
        nodes.Add(UiHelpers.Box("mln-aw-grid-2",
            new Input { Placeholder = "you@gmail.com", Value = _gmEmail, ValueChanged = v => _gmEmail = v },
            new Input { Placeholder = "Display name", Value = _gmName, ValueChanged = v => _gmName = v },
            new Input { IsSensitive = true, Placeholder = "16-char App Password", Value = _gmAppPassword, ValueChanged = v => _gmAppPassword = v },
            UiHelpers.Btn("Add Gmail", () => _ = AddGmailAsync(host), ButtonVariant.Default)));

        if (!string.IsNullOrWhiteSpace(_feedback))
            nodes.Add(UiHelpers.Box("mln-aw-ok-box", new UIText(_feedback)));
        if (!string.IsNullOrWhiteSpace(_error))
            nodes.Add(UiHelpers.Box("mln-aw-error-box", new UIText(_error)));

        return UiHelpers.Box("mln-aw-col", nodes);
    }

    private Node BuildCloudTab(MailienAwAuiHost host)
    {
        var nodes = new List<Node>
        {
            UiHelpers.Field("Cloud Sync Server URL", UiHelpers.Box("mln-aw-row",
                new Input { Class = "flex-1", Value = _cloudServerUrl, ValueChanged = v => _cloudServerUrl = v },
                UiHelpers.Btn("Reset Default", () => { _cloudServerUrl = UiCloudSettings.DefaultServerUrl; Invalidate(); }))),
            UiHelpers.Label("Point to Mailien Cloud or your own self-hosted Mailien.Server. Sync blobs stay end-to-end encrypted.", "mln-aw-muted"),
            UiHelpers.Btn("Save Cloud Settings", () => _ = host.RunUiAsync(Root, async () =>
            {
                await host.Settings.SaveCloudSettingsAsync(new UiCloudSettings(_cloudServerUrl)).ConfigureAwait(false);
                _feedback = "Cloud sync URL saved.";
            }, Invalidate), ButtonVariant.Default)
        };
        if (!string.IsNullOrWhiteSpace(_feedback))
            nodes.Add(UiHelpers.Box("mln-aw-ok-box", new UIText(_feedback)));
        return UiHelpers.Box("mln-aw-col", nodes);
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
            var reloaded = await host.Settings.GetAiConfigAsync().ConfigureAwait(false);
            _aiProvider = AiProviderKind.Normalize(reloaded.Provider);
            _aiModel = reloaded.Model;
            _aiBaseUrl = reloaded.BaseUrl;
            _aiEnabled = reloaded.Enabled;
            _aiHasSavedKey = reloaded.HasApiKey;
            _aiApiKeyInput = string.Empty;
            _clearApiKey = false;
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
        var acct = await host.Settings.AddAccountAsync(new UiAddAccountRequest(_fmEmail, _fmName, "jmap", _fmToken, "https://api.fastmail.com/jmap/session")).ConfigureAwait(false);
        _fmEmail = string.Empty;
        _fmName = string.Empty;
        _fmToken = string.Empty;
        _accounts = await host.Settings.GetAccountsAsync().ConfigureAwait(false);
        _feedback = $"Added Fastmail account {acct.Email}.";
        MailienAwAuiHost.PostToUi(Root, Invalidate);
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
        var acct = await host.Settings.AddAccountAsync(new UiAddAccountRequest(_gmEmail, _gmName, "imap", _gmAppPassword, "imap.gmail.com")).ConfigureAwait(false);
        _gmEmail = string.Empty;
        _gmName = string.Empty;
        _gmAppPassword = string.Empty;
        _accounts = await host.Settings.GetAccountsAsync().ConfigureAwait(false);
        _feedback = $"Added Gmail account {acct.Email}.";
        MailienAwAuiHost.PostToUi(Root, Invalidate);
    }

    private async Task SyncAccountAsync(MailienAwAuiHost host, string id)
    {
        _feedback = await host.Settings.SyncAccountAsync(id).ConfigureAwait(false);
        _accounts = await host.Settings.GetAccountsAsync().ConfigureAwait(false);
        MailienAwAuiHost.PostToUi(Root, Invalidate);
    }

    private async Task RemoveAccountAsync(MailienAwAuiHost host, string id)
    {
        await host.Settings.RemoveAccountAsync(id).ConfigureAwait(false);
        _accounts = await host.Settings.GetAccountsAsync().ConfigureAwait(false);
        _feedback = "Account removed.";
        MailienAwAuiHost.PostToUi(Root, Invalidate);
    }
}

public sealed class PackPickerDialog : Component
{
    protected override Node Build()
    {
        var host = Use<MailienAwAuiHost>();
        var cards = new List<Node>();
        foreach (var pack in host.State.PackCatalog.Packs)
        {
            var isCurrent = string.Equals(host.State.ActiveSpec.Metadata.Slug, pack.Slug, StringComparison.OrdinalIgnoreCase);
            var tagChips = pack.Tags.Select(t => (Node)UiHelpers.Chip(t, BadgeVariant.Outline)).ToList();
            cards.Add(new Card
            {
                Children =
                [
                    new CardHeader
                    {
                        Children =
                        [
                            UiHelpers.Box("mln-aw-thread-top",
                                new CardTitle { Children = [new UIText(pack.Name)] },
                                UiHelpers.Chip($"v{pack.Version}", isCurrent ? BadgeVariant.Default : BadgeVariant.Secondary)),
                            new CardDescription { Children = [new UIText(pack.Description)] }
                        ]
                    },
                    new CardContent
                    {
                        Class = "mln-aw-col",
                        Children =
                        [
                            UiHelpers.Box("mln-aw-tag-row", tagChips),
                            UiHelpers.Btn(
                                isCurrent ? "Reload Pack" : "Apply Pack",
                                () =>
                                {
                                    host.State.SetSearchQuery(string.Empty);
                                    host.State.SwitchStarterPack(pack.Slug);
                                    host.ShowToast("Starter pack loaded", pack.Name, ToastVariant.Success);
                                },
                                isCurrent ? ButtonVariant.Outline : ButtonVariant.Default)
                        ]
                    }
                ]
            });
        }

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
                                new DialogTitle { Children = [new UIText("Starter Packs")] },
                                new DialogDescription { Children = [new UIText("Swap the entire layout, keymaps, rules, and Lenses live.")] }
                            ]
                        },
                        UiHelpers.Box("mln-aw-grid-2", cards)
                    ]
                }
            ]
        };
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
