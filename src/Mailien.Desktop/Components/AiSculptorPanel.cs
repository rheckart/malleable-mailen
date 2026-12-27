using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AwAUI.Shadcn;
using AwAUI.UI;
using Mailien.AI;
using Mailien.Scripting;
using Mailien.Specs;
using Microsoft.Extensions.AI;
using UIText = AwAUI.UI.Text;

namespace Mailien.Desktop.Components;

public sealed class AiSculptorPanel : Component
{
    MailienAwAuiHost? host;
    string prompt = string.Empty;
    int lastPromptRevision;
    bool running;
    bool showProposedYaml;
    string? error;
    SculptResult? result;
    SimulationReport? simulation;
    int matchedRuleCount;
    int annotationCount;
    ConfigurableChatClient? configurable;

    public bool ShowCloseButton { get; set; }
    public Action? OnClose { get; set; }

    protected override bool PropsEqual(Component other) =>
        other is AiSculptorPanel o && ShowCloseButton == o.ShowCloseButton && Equals(OnClose, o.OnClose);

    protected override void AdoptProps(Component other)
    {
        if (other is AiSculptorPanel o)
        {
            ShowCloseButton = o.ShowCloseButton;
            OnClose = o.OnClose;
        }
    }

    protected override void OnMount()
    {
        host = Use<MailienAwAuiHost>();
        host.State.Changed += OnChanged;
        configurable = host.ConfigurableAi;
        configurable?.ConfigurationChanged += OnChanged;

        lastPromptRevision = host.State.SculptorPromptRevision;
        if (!string.IsNullOrEmpty(host.State.SculptorDraftPrompt))
        {
            prompt = host.State.SculptorDraftPrompt!;
            Invalidate();
        }
    }

    protected override void OnUnmount()
    {
        host?.State.Changed -= OnChanged;
        configurable?.ConfigurationChanged -= OnChanged;
    }

    void OnChanged() => MailienAwAuiHost.PostToUi(Root, () =>
                             {
                                 if (host is not null && host.State.SculptorPromptRevision != lastPromptRevision)
                                 {
                                     lastPromptRevision = host.State.SculptorPromptRevision;
                                     prompt = host.State.SculptorDraftPrompt ?? string.Empty;
                                 }
                                 Invalidate();
                             });

    static bool IsAiReady(IChatClient? client) => client switch
    {
        ConfigurableChatClient cfg => cfg.IsConfigured,
        not null => true,
        null => false
    };

    static string ActiveAiLabel(IChatClient? client) => client switch
    {
        ConfigurableChatClient cfg when cfg.IsConfigured =>
            $"{AiProviderKind.DisplayName(cfg.CurrentConfig.Provider)} · {cfg.CurrentConfig.Model}",
        not null => "Custom AI",
        null => "Not configured"
    };

    void UpdatePrompt(MailienAwAuiHost host, string value)
    {
        prompt = value;
        host.State.SetSculptorDraftPrompt(value);
    }

    protected override Node Build()
    {
        var host = this.host ??= Use<MailienAwAuiHost>();
        var client = host.ChatClient;
        bool aiReady = IsAiReady(client);
        string aiLabel = ActiveAiLabel(client);
        var closeAction = OnClose ?? (ShowCloseButton ? () => host.State.ToggleSculptor(false) : null);

        var headerNodes = new List<Node>
        {
            UiHelpers.Label("AI Workspace Sculptor", "mln-aw-sculpt-title")
        };
        if (closeAction is not null)
        {
            headerNodes.Add(UiHelpers.Btn("× Close", closeAction, ButtonVariant.Outline, ButtonSize.Xs, className: "mln-aw-sculpt-close"));
        }

        var body = new List<Node>
        {
            UiHelpers.Box("mln-aw-sculpt-status-row",
                UiHelpers.Chip(aiLabel, aiReady ? BadgeVariant.Secondary : BadgeVariant.Outline, "mln-aw-sculpt-model-chip"),
                UiHelpers.Label($"Spec {host.State.HistoryIndex + 1}/{host.State.History.Count}", "mln-aw-muted"))
        };

        if (!aiReady)
        {
            body.Add(UiHelpers.Box("mln-aw-banner-warn",
                UiHelpers.Label("Configure an AI provider (Gemini, OpenAI, OpenRouter, Anthropic, or Ollama) to sculpt your workspace."),
                UiHelpers.Btn("Configure AI Client ->", () => host.State.OpenSettings("ai"), ButtonVariant.Default, ButtonSize.Xs)));
        }

        body.Add(UiHelpers.Field("Describe the change you want", new Textarea
        {
            Key = "sculptor-prompt-textarea",
            Value = prompt,
            ValueChanged = v => UpdatePrompt(host, v),
            Placeholder = "e.g. Give me a TweetDeck-like view where each label has its own swim lane next to the email reader...",
            Rows = 4
        }));

        body.Add(UiHelpers.Box("mln-aw-tag-row",
            UiHelpers.Btn("TweetDeck label lanes", () =>
            {
                UpdatePrompt(host, "Create a TweetDeck-style perspective where each of my labels has its own scrollable swim lane column next to the email reader.");
                Invalidate();
            }, ButtonVariant.Ghost, ButtonSize.Xs),
            UiHelpers.Btn("Compact density", () =>
            {
                UpdatePrompt(host, "Switch workspace density to compact.");
                Invalidate();
            }, ButtonVariant.Ghost, ButtonSize.Xs)));

        var actionButtons = new List<Node>
        {
            UiHelpers.Btn(running ? "Sculpting..." : "Preview Change", () => _ = ProposeAsync(host), ButtonVariant.Default, ButtonSize.Sm, disabled: running),
            UiHelpers.Btn("Save as Pack", host.State.OpenPackPickerForSave, ButtonVariant.Outline, ButtonSize.Sm),
            UiHelpers.Btn("Undo Spec", () => host.State.Undo(), ButtonVariant.Outline, ButtonSize.Sm, disabled: !host.State.CanUndo)
        };
        if (closeAction is not null)
        {
            actionButtons.Add(UiHelpers.Btn("Undo & Close", () =>
            {
                _ = host.State.Undo();
                closeAction();
            }, ButtonVariant.Outline, ButtonSize.Sm, disabled: !host.State.CanUndo));
            actionButtons.Add(UiHelpers.Btn("Close", closeAction, ButtonVariant.Ghost, ButtonSize.Sm));
        }

        body.Add(UiHelpers.Box("mln-aw-row", actionButtons));

        if (!string.IsNullOrWhiteSpace(error))
            body.Add(UiHelpers.Box("mln-aw-error-box", new UIText(error)));

        if (result is { Success: true })
        {
            var previewNodes = new List<Node>
            {
                UiHelpers.Label("Proposed Diff", "mln-aw-section-label"),
                UiHelpers.Label(result.DiffSummary ?? "Workspace spec updated.")
            };

            if (simulation is not null)
            {
                previewNodes.Add(UiHelpers.Label(
                    $"Dry-run: {simulation.Results.Count} emails in {simulation.ElapsedMs:0.0} ms — {matchedRuleCount} rule matches, {annotationCount} annotations.",
                    "mln-aw-muted"));
            }

            if (result.Capabilities is { } caps)
            {
                var chips = new List<Node>();
                foreach (string? c in caps.Reads.Concat(caps.Writes).Concat(caps.Actions))
                    chips.Add(UiHelpers.Chip(c, BadgeVariant.Outline));
                if (caps.IsAotMobileSafe)
                    chips.Add(UiHelpers.Chip("AOT-safe", BadgeVariant.Secondary));
                if (chips.Count > 0)
                    previewNodes.Add(UiHelpers.Box("mln-aw-tag-row", chips));
            }

            if (showProposedYaml && !string.IsNullOrWhiteSpace(result.ProposedSpecYaml))
            {
                previewNodes.Add(UiHelpers.Box("mln-aw-code", new UIText(result.ProposedSpecYaml)));
            }

            previewNodes.Add(UiHelpers.Box("mln-aw-row",
                UiHelpers.Btn("Apply Change", () => ApplyProposal(host), ButtonVariant.Default, ButtonSize.Sm),
                UiHelpers.Btn(showProposedYaml ? "Hide YAML" : "Inspect YAML", () =>
                {
                    showProposedYaml = !showProposedYaml;
                    Invalidate();
                }, ButtonVariant.Ghost, ButtonSize.Sm),
                UiHelpers.Btn("Discard", Discard, ButtonVariant.Outline, ButtonSize.Sm)));

            body.Add(UiHelpers.Box("mln-aw-lens-card", previewNodes));
        }

        return UiHelpers.Box("mln-aw-pane",
            UiHelpers.Box("mln-aw-pane-header", headerNodes),
            UiHelpers.ScrollBox("mln-aw-pane-body", body));
    }

    async Task ProposeAsync(MailienAwAuiHost host)
    {
        if (string.IsNullOrWhiteSpace(prompt))
        {
            error = "Enter a workspace sculpting request first.";
            Invalidate();
            return;
        }

        var client = host.ChatClient;
        if (client is null || (client is ConfigurableChatClient cfg && !cfg.IsConfigured))
        {
            error = "AI client is not configured. Open Settings -> AI Client to choose a provider.";
            Invalidate();
            return;
        }

        error = null;
        result = null;
        simulation = null;
        showProposedYaml = false;
        running = true;
        Invalidate();

        try
        {
            IReadOnlyList<string>? availableLabels = null;
            try
            {
                var scopes = await host.Data.GetScopesAsync().ConfigureAwait(false);
                availableLabels = [.. scopes
                    .Where(s => string.Equals(s.Group, "Labels", StringComparison.OrdinalIgnoreCase))
                    .Select(s => s.Label)];
            }
            catch
            {
                // Best-effort mailbox label discovery.
            }

            var sculptor = new WorkspaceSculptorService(client);
            var res = await sculptor.SculptAsync(new SculptRequest(
                host.State.ActiveSpecYaml,
                prompt,
                AvailableLabels: availableLabels,
                ActivePerspectiveId: host.State.ActivePerspectiveId)).ConfigureAwait(false);
            result = res;

            if (!res.Success || string.IsNullOrWhiteSpace(res.ProposedSpecYaml))
            {
                error = res.Diagnostics.Count > 0
                    ? string.Join("; ", res.Diagnostics.Select(d => $"{d.Code}: {d.Message}"))
                    : "Sculptor failed to produce a valid WorkspaceSpec.";
                return;
            }

            var candidate = WorkspaceSpecCodec.DeserializeYaml(res.ProposedSpecYaml);
            var sample = await host.Data.GetSimulationSampleAsync().ConfigureAwait(false);
            var sim = new InboxSimulator().Simulate(candidate, sample, DateTimeOffset.UtcNow);
            simulation = sim;
            matchedRuleCount = sim.Results.Sum(r => r.MatchedRules.Count);
            annotationCount = sim.Results.Sum(r => r.ExtractedAnnotations.Count);
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        finally
        {
            running = false;
            MailienAwAuiHost.PostToUi(Root, Invalidate);
        }
    }

    void ApplyProposal(MailienAwAuiHost host)
    {
        if (result?.ProposedSpecYaml is null)
            return;

        string summary = string.IsNullOrWhiteSpace(result.DiffSummary) ? "Applied AI sculpted change" : result.DiffSummary;
        var validation = host.State.ApplySpecYaml(result.ProposedSpecYaml, summary, source: "ai-sculptor");
        if (!validation.IsValid)
        {
            error = string.Join("; ", validation.Errors.Select(e => e.Message));
            Invalidate();
            return;
        }

        result = null;
        simulation = null;
        showProposedYaml = false;
        prompt = string.Empty;
        host.State.SetSculptorDraftPrompt(null);
        host.ShowToast("Workspace updated", summary, ToastVariant.Success);
        Invalidate();
    }

    void Discard()
    {
        result = null;
        simulation = null;
        showProposedYaml = false;
        error = null;
        Invalidate();
    }
}
