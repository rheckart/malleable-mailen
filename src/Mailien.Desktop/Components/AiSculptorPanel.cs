using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AwAUI.Shadcn;
using AwAUI.UI;
using Mailien.AI;
using Mailien.Scripting;
using Mailien.Specs;
using Mailien.UI.Services;
using Microsoft.Extensions.AI;
using UIText = AwAUI.UI.Text;

namespace Mailien.Desktop.Components;

public sealed class AiSculptorPanel : Component
{
    private MailienAwAuiHost? _host;
    private string _prompt = string.Empty;
    private bool _running;
    private string? _error;
    private SculptResult? _result;
    private SimulationReport? _simulation;
    private int _matchedRuleCount;
    private int _annotationCount;
    private ConfigurableChatClient? _configurable;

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
        _host = Use<MailienAwAuiHost>();
        _host.State.Changed += OnChanged;
        _configurable = _host.ConfigurableAi;
        if (_configurable is not null)
            _configurable.ConfigurationChanged += OnChanged;
        var draft = _host.State.ConsumeSculptorDraftPrompt();
        if (draft is not null)
        {
            _prompt = draft;
            Invalidate();
        }
    }

    protected override void OnUnmount()
    {
        if (_host is not null)
            _host.State.Changed -= OnChanged;
        if (_configurable is not null)
            _configurable.ConfigurationChanged -= OnChanged;
    }

    private void OnChanged()
    {
        MailienAwAuiHost.PostToUi(Root, () =>
        {
            if (_host is not null)
            {
                var draft = _host.State.ConsumeSculptorDraftPrompt();
                if (draft is not null)
                    _prompt = draft;
            }
            Invalidate();
        });
    }

    private IChatClient? ResolvedClient => _host?.ChatClient;

    private bool IsAiReady => ResolvedClient switch
    {
        ConfigurableChatClient cfg => cfg.IsConfigured,
        not null => true,
        null => false
    };

    private string ActiveAiLabel => ResolvedClient switch
    {
        ConfigurableChatClient cfg when cfg.IsConfigured =>
            $"{AiProviderKind.DisplayName(cfg.CurrentConfig.Provider)} · {cfg.CurrentConfig.Model}",
        not null => "Custom AI",
        null => "Not configured"
    };

    protected override Node Build()
    {
        var host = _host ?? Use<MailienAwAuiHost>();
        var headerRight = new List<Node>
        {
            UiHelpers.Chip(ActiveAiLabel, IsAiReady ? BadgeVariant.Secondary : BadgeVariant.Outline)
        };
        if (ShowCloseButton && OnClose is not null)
            headerRight.Add(UiHelpers.Btn("Close", OnClose, ButtonVariant.Ghost, ButtonSize.Xs));

        var body = new List<Node>();
        if (!IsAiReady)
        {
            body.Add(UiHelpers.Box("mln-aw-banner-warn",
                UiHelpers.Label("Configure an AI provider (Gemini, OpenAI, OpenRouter, Anthropic, or Ollama) to sculpt your workspace."),
                UiHelpers.Btn("Configure AI Client ->", () => host.State.OpenSettings("ai"), ButtonVariant.Default, ButtonSize.Xs)));
        }

        body.Add(UiHelpers.Field("Describe the change you want", new Textarea
        {
            Value = _prompt,
            ValueChanged = v => _prompt = v,
            Placeholder = "e.g. Add a Kanban perspective for urgent tickets, or highlight receipts over $100...",
            Rows = 4
        }));

        body.Add(UiHelpers.Box("mln-aw-row",
            UiHelpers.Btn(_running ? "Sculpting..." : "Preview Change", () => _ = ProposeAsync(host), ButtonVariant.Default, ButtonSize.Sm, disabled: _running),
            UiHelpers.Btn("Undo Spec", () => host.State.Undo(), ButtonVariant.Outline, ButtonSize.Sm, disabled: !host.State.CanUndo)));

        if (!string.IsNullOrWhiteSpace(_error))
            body.Add(UiHelpers.Box("mln-aw-error-box", new UIText(_error)));

        if (_result is { Success: true })
        {
            var previewNodes = new List<Node>
            {
                UiHelpers.Label("Proposed Diff", "mln-aw-section-label"),
                UiHelpers.Label(_result.DiffSummary ?? "Workspace spec updated.")
            };

            if (_simulation is not null)
            {
                previewNodes.Add(UiHelpers.Label(
                    $"Dry-run: {_simulation.Results.Count} emails in {_simulation.ElapsedMs:0.0} ms — {_matchedRuleCount} rule matches, {_annotationCount} annotations.",
                    "mln-aw-muted"));
            }

            if (_result.Capabilities is { } caps)
            {
                var chips = new List<Node>();
                foreach (var c in caps.Reads.Concat(caps.Writes).Concat(caps.Actions))
                    chips.Add(UiHelpers.Chip(c, BadgeVariant.Outline));
                if (caps.IsAotMobileSafe)
                    chips.Add(UiHelpers.Chip("AOT-safe", BadgeVariant.Secondary));
                if (chips.Count > 0)
                    previewNodes.Add(UiHelpers.Box("mln-aw-tag-row", chips));
            }

            previewNodes.Add(UiHelpers.Box("mln-aw-row",
                UiHelpers.Btn("Apply Change", () => ApplyProposal(host), ButtonVariant.Default, ButtonSize.Sm),
                UiHelpers.Btn("Discard", Discard, ButtonVariant.Outline, ButtonSize.Sm)));

            body.Add(UiHelpers.Box("mln-aw-lens-card", previewNodes));
        }

        return UiHelpers.Box("mln-aw-pane",
            UiHelpers.Box("mln-aw-pane-header",
                UiHelpers.Label("AI Workspace Sculptor"),
                UiHelpers.Box("mln-aw-row", headerRight)),
            UiHelpers.Box("mln-aw-pane-body", body));
    }

    private async Task ProposeAsync(MailienAwAuiHost host)
    {
        if (string.IsNullOrWhiteSpace(_prompt))
        {
            _error = "Enter a workspace sculpting request first.";
            Invalidate();
            return;
        }

        var client = ResolvedClient;
        if (client is null || (client is ConfigurableChatClient cfg && !cfg.IsConfigured))
        {
            _error = "AI client is not configured. Open Settings -> AI Client to choose a provider.";
            Invalidate();
            return;
        }

        _error = null;
        _result = null;
        _simulation = null;
        _running = true;
        Invalidate();

        try
        {
            var sculptor = new WorkspaceSculptorService(client);
            var res = await sculptor.SculptAsync(new SculptRequest(host.State.ActiveSpecYaml, _prompt)).ConfigureAwait(false);
            _result = res;

            if (!res.Success || string.IsNullOrWhiteSpace(res.ProposedSpecYaml))
            {
                _error = res.Diagnostics.Count > 0
                    ? string.Join("; ", res.Diagnostics.Select(d => $"{d.Code}: {d.Message}"))
                    : "Sculptor failed to produce a valid WorkspaceSpec.";
                return;
            }

            var candidate = WorkspaceSpecCodec.DeserializeYaml(res.ProposedSpecYaml);
            var sample = await host.Data.GetSimulationSampleAsync().ConfigureAwait(false);
            var sim = new InboxSimulator().Simulate(candidate, sample, DateTimeOffset.UtcNow);
            _simulation = sim;
            _matchedRuleCount = sim.Results.Sum(r => r.MatchedRules.Count);
            _annotationCount = sim.Results.Sum(r => r.ExtractedAnnotations.Count);
        }
        catch (Exception ex)
        {
            _error = ex.Message;
        }
        finally
        {
            _running = false;
            MailienAwAuiHost.PostToUi(Root, Invalidate);
        }
    }

    private void ApplyProposal(MailienAwAuiHost host)
    {
        if (_result?.ProposedSpecYaml is null)
            return;

        var summary = string.IsNullOrWhiteSpace(_result.DiffSummary) ? "Applied AI sculpted change" : _result.DiffSummary!;
        var validation = host.State.ApplySpecYaml(_result.ProposedSpecYaml, summary, source: "ai-sculptor");
        if (!validation.IsValid)
        {
            _error = string.Join("; ", validation.Errors.Select(e => e.Message));
            Invalidate();
            return;
        }

        _result = null;
        _simulation = null;
        _prompt = string.Empty;
        host.ShowToast("Workspace updated", summary, ToastVariant.Success);
        Invalidate();
    }

    private void Discard()
    {
        _result = null;
        _simulation = null;
        _error = null;
        Invalidate();
    }
}
