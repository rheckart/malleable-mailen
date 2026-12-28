using System.Text.Json;
using Mailien.Domain;
using Mailien.Scripting;
using Mailien.Specs;
using Microsoft.Extensions.AI;

namespace Mailien.AI;

public sealed record SculptRequest(
    string CurrentSpecYaml,
    string Prompt,
    IReadOnlyList<string>? RoslynDiagnosticsHint = null,
    IReadOnlyList<string>? AvailableLabels = null,
    string? ActivePerspectiveId = null);

public sealed record SculptDiagnostic(string Code, string Message);

public sealed record SculptResult(
    bool Success,
    string? ProposedSpecYaml,
    string? DiffSummary,
    CapabilityManifest? Capabilities,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<SculptDiagnostic> Diagnostics,
    string Model,
    int Attempts,
    long InputTokens,
    long OutputTokens);

public sealed class WorkspaceSculptorService(IChatClient chatClient, IMailienScriptEngine? engine = null)
{
    public const int DefaultMaxAttempts = 3;

    readonly IChatClient chatClient = chatClient ?? throw new ArgumentNullException(nameof(chatClient));
    readonly IMailienScriptEngine compiler = engine ?? new LuaScriptEngine();

    public static string BuildSystemPrompt() => $$"""
        You are the Mailien Workspace Sculptor. You edit declarative Mailien WorkspaceSpec YAML files (specVersion: 1).
        Always return ONLY a valid JSON object matching this exact schema:
        {"spec_yaml": "<complete updated YAML>", "diff_summary": "<1-2 plain-English sentences describing the changes>"}

        Use ONLY the registered components, layout types, events, and rule actions below:
        {{ComponentRegistry.DescribeForPrompt()}}

        When writing optional sandboxed Lua scripts (rule.script or lens.extractorScript):
        - Allowed globals in rule.script: Message, Thread, Sender, Domain, Calendar, Me, Now, Actions, Regex.
        - Allowed globals in lens.extractorScript: Message, Thread, Sender, Domain, Now, Extract, Regex.
        - Use dot notation (NOT colon notation): e.g. Actions.AddLabel("X").MarkRead().Archive(), Extract.Set("k", v), Regex.MatchGroup(Message.BodyText, pattern, 1), Message.SubjectContains("text"), Message.HasAttachmentExt(".zip"), Calendar.HasMeetingWith(Sender.Email, 7).
        - Rule scripts may be either a single boolean Lua expression (e.g. Message.SubjectContains("Critical") and Now.Hour < 7) or statements calling Actions.*.
        - Allowed Lua stdlib globals: string (no string.dump), table, math, bit32, assert, error, ipairs, next, pairs, pcall, select, tonumber, tostring, type, xpcall.
        - FORBIDDEN: os, io, debug, package, require, load, dofile, loadfile, collectgarbage, coroutine, _G, _ENV, getmetatable, setmetatable, rawget, rawset, rawlen, print, string.dump, global assignments, global function declarations (use 'local function'), mutating host globals, dynamic indexing on Actions/Extract.
        - Keep scripts simple and side-effect-free except through Actions.* or Extract.Set(...).
        - Preserve existing valid parts of the spec unless the user asks to change or remove them.
        - Layout & UI sculpting guidelines:
          - For TweetDeck-like / multi-column / per-label swimlane requests, use `component: KanbanBoard` (either with `source: labels` so every user label automatically gets its own horizontal swimlane column, or with explicit `columns: [{ title: "...", query: "label:..." }]` using the user's available labels).
          - When pairing a swimlane/Kanban board with an email reader, place `KanbanBoard` (ratio: 3) and `ThreadReader` (ratio: 2) inside a `type: split, direction: horizontal` layout.
          - If the user asks to transform their workspace or give them a new layout/interface (e.g. TweetDeck swimlanes), either add a new dedicated perspective (e.g. id: `label-deck`, title: `Label Deck`) OR update the currently active perspective if they ask to replace the current view.
          - Container layout nodes (`children` non-empty) MUST specify `type` (`split`, `stack`, `tabs`, `grid`, `drawer`) and MUST NOT set `component`. Leaf nodes (`children` empty) MUST specify a registered `component`.
          - Always ensure `metadata.slug` matches `^[a-z0-9][a-z0-9-]{1,62}$` (lowercase letters, digits, hyphens only).
        """;

    public async Task<SculptResult> SculptAsync(
        SculptRequest request,
        int maxAttempts = DefaultMaxAttempts,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (maxAttempts < 1)
            maxAttempts = 1;

        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, BuildSystemPrompt()),
            new(ChatRole.User, BuildInitialUserMessage(request))
        };

        long totalIn = 0;
        long totalOut = 0;
        string lastModel = "unknown";
        IReadOnlyList<SculptDiagnostic> lastDiagnostics = [];

        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            var response = await this.chatClient.GetResponseAsync(
                messages,
                new ChatOptions { Temperature = 0.1f },
                cancellationToken);

            lastModel = string.IsNullOrWhiteSpace(response.ModelId) ? "unknown" : response.ModelId!;
            totalIn += response.Usage?.InputTokenCount ?? 0;
            totalOut += response.Usage?.OutputTokenCount ?? 0;

            string rawText = response.Text ?? string.Empty;
            messages.Add(new ChatMessage(ChatRole.Assistant, rawText));

            string specYaml;
            string diffSummary;
            try
            {
                (specYaml, diffSummary) = ParseSculptPayload(rawText);
            }
            catch (Exception ex)
            {
                lastDiagnostics = [new("MLNSCULPT001", $"Response was not valid JSON with 'spec_yaml': {ex.Message}")];
                if (attempt < maxAttempts)
                {
                    messages.Add(new(ChatRole.User, FormatRepairPrompt(lastDiagnostics)));
                    continue;
                }
                break;
            }

            WorkspaceSpec spec;
            try
            {
                spec = WorkspaceSpecCodec.DeserializeYaml(specYaml);
            }
            catch (Exception ex)
            {
                lastDiagnostics = [new("MLNSCULPT002", $"YAML deserialization failed: {ex.Message}")];
                if (attempt < maxAttempts)
                {
                    messages.Add(new(ChatRole.User, FormatRepairPrompt(lastDiagnostics)));
                    continue;
                }
                break;
            }

            var validation = WorkspaceSpecValidator.Validate(spec);
            var security = this.compiler.AnalyzeWorkspaceSpec(spec);

            var combinedErrors = new List<SculptDiagnostic>();
            combinedErrors.AddRange(validation.Errors.Select(e => new SculptDiagnostic(e.Code, $"{e.Path}: {e.Message}")));
            combinedErrors.AddRange(security.Diagnostics.Select(d => new SculptDiagnostic(d.Code, d.Message)));

            if (combinedErrors.Count == 0)
            {
                string canonicalYaml = WorkspaceSpecCodec.SerializeYaml(spec);
                var warnings = validation.Warnings.Select(w => $"{w.Code} ({w.Path}): {w.Message}").ToList();
                return new SculptResult(
                    Success: true,
                    ProposedSpecYaml: canonicalYaml,
                    DiffSummary: diffSummary,
                    Capabilities: security.Capabilities,
                    Warnings: warnings,
                    Diagnostics: [],
                    Model: lastModel,
                    Attempts: attempt,
                    InputTokens: totalIn,
                    OutputTokens: totalOut);
            }

            lastDiagnostics = combinedErrors;
            if (attempt < maxAttempts)
            {
                messages.Add(new(ChatRole.User, FormatRepairPrompt(lastDiagnostics)));
            }
        }

        return new SculptResult(
            Success: false,
            ProposedSpecYaml: null,
            DiffSummary: null,
            Capabilities: null,
            Warnings: [],
            Diagnostics: lastDiagnostics,
            Model: lastModel,
            Attempts: maxAttempts,
            InputTokens: totalIn,
            OutputTokens: totalOut);
    }

    static string BuildInitialUserMessage(SculptRequest request)
    {
        var sb = new System.Text.StringBuilder();
        _ = sb.AppendLine("Current spec YAML:");
        _ = sb.AppendLine(string.IsNullOrWhiteSpace(request.CurrentSpecYaml) ? "(empty)" : request.CurrentSpecYaml);
        if (!string.IsNullOrWhiteSpace(request.ActivePerspectiveId))
        {
            _ = sb.AppendLine();
            _ = sb.Append("Currently active perspective id: ").AppendLine(request.ActivePerspectiveId);
        }
        if (request.AvailableLabels is { Count: > 0 })
        {
            _ = sb.AppendLine();
            _ = sb.Append("User's existing mailbox labels: ").AppendLine(string.Join(", ", request.AvailableLabels));
        }
        _ = sb.AppendLine();
        _ = sb.Append("User request: ").AppendLine(request.Prompt);

        if (request.RoslynDiagnosticsHint is { Count: > 0 })
        {
            _ = sb.AppendLine();
            _ = sb.AppendLine("Previous diagnostics to fix:");
            foreach (string h in request.RoslynDiagnosticsHint)
                _ = sb.Append("- ").AppendLine(h);
        }
        return sb.ToString();
    }

    static string FormatRepairPrompt(IReadOnlyList<SculptDiagnostic> diagnostics)
    {
        var sb = new System.Text.StringBuilder();
        _ = sb.AppendLine("The proposed spec failed validation or Lua sandbox security checks. Fix ALL issues below and return the complete updated JSON {\"spec_yaml\": ..., \"diff_summary\": ...}:");
        foreach (var d in diagnostics)
            _ = sb.Append("- ").Append(d.Code).Append(": ").AppendLine(d.Message);
        return sb.ToString();
    }

    static (string SpecYaml, string DiffSummary) ParseSculptPayload(string rawText)
    {
        string cleaned = JsonExtractionHelper.ExtractJsonObject(rawText);
        using var doc = JsonDocument.Parse(cleaned);
        var root = doc.RootElement;

        if (!root.TryGetProperty("spec_yaml", out var yamlProp) || yamlProp.ValueKind != JsonValueKind.String)
            throw new FormatException("Missing string property 'spec_yaml'.");

        string? specYaml = yamlProp.GetString();
        if (string.IsNullOrWhiteSpace(specYaml))
            throw new FormatException("'spec_yaml' is empty.");

        string diffSummary = root.TryGetProperty("diff_summary", out var diffProp) && diffProp.ValueKind == JsonValueKind.String
            ? diffProp.GetString()?.Trim() ?? string.Empty
            : string.Empty;

        return (specYaml, diffSummary);
    }
}
