using System.Globalization;
using System.Text;
using System.Text.Json;
using Mailien.Domain;
using Microsoft.Extensions.AI;

namespace Mailien.AI;

public sealed record LabelClassificationOptions(
    string DecisionModel = GeminiDecisionsClient.DefaultModel,
    double ConfidenceThreshold = 0.7,
    bool FallbackToChatClient = true,
    int MaxInputChars = 2000,
    IReadOnlyDictionary<string, string>? LabelDescriptions = null);

public sealed record LabelCandidateScore(string Label, double Probability);

public sealed record EmailLabelClassificationResult(
    string? LabelName,
    string? LabelId,
    string Stage,
    double Confidence,
    IReadOnlyList<LabelCandidateScore> TopCandidates,
    string Model,
    string? Reason = null,
    string? Error = null)
{
    public bool HasLabel => !string.IsNullOrWhiteSpace(LabelName) && !string.IsNullOrWhiteSpace(LabelId);
}

public sealed record PreparedDecisionCriteria(
    IReadOnlyDictionary<string, string> Criteria,
    IReadOnlyDictionary<string, UserLabelOption> KeyToLabel,
    string CatchAllKey);

/// <summary>
/// Two-stage email classifier shared across Desktop and Server:
/// Stage 1: Google Gemini Decisions API (gemini-decision-2) over existing user-created labels.
/// Stage 2: Silent fallback to whatever IChatClient is configured in Mailien Settings whenever
/// Stage 1 returns catch-all, confidence &lt; threshold, is unconfigured, or errors.
/// Never invents or creates labels outside the account's existing user labels.
/// </summary>
public sealed class TwoStageEmailLabelClassifier
{
    private const int MaxDecisionOptions = 255;
    private const int MaxCriteriaKeyLength = 128;

    private const string DecisionInstructions =
        "Select the single best existing folder/label for this email, or other if no existing folder/label clearly fits.";

    private const string FallbackSystemPrompt =
        """You are an email classification assistant. Given an email summary, a list of existing user-created labels/folders, and optional probability candidates from a fast classifier, select the single best existing label/folder for the email—or "NONE" if it genuinely does not clearly belong in any existing label/folder. CRITICAL: You MUST ONLY choose an exact label name from the provided existing_labels list, or "NONE". Never invent a new label. Respond ONLY with a valid JSON object matching this exact schema: {"label": "<exact existing label or NONE>", "reason": "short 1-sentence explanation"}""";

    private readonly IGeminiDecisionsClient? _decisionsClient;
    private readonly IChatClient? _chatClient;

    public TwoStageEmailLabelClassifier(
        IGeminiDecisionsClient? decisionsClient = null,
        IChatClient? chatClient = null)
    {
        _decisionsClient = decisionsClient;
        _chatClient = chatClient;
    }

    public bool CanRunStage1 => _decisionsClient is { IsConfigured: true };

    public bool CanRunStage2 => _chatClient switch
    {
        ConfigurableChatClient cfg => cfg.IsConfigured,
        FallbackChatClient fb => fb.HasProvider,
        not null => true,
        null => false
    };

    public async Task<EmailLabelClassificationResult> ClassifyAsync(
        MessageRecord message,
        IReadOnlyList<UserLabelOption> existingUserLabels,
        LabelClassificationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(existingUserLabels);

        if (existingUserLabels.Count == 0)
            return new EmailLabelClassificationResult(null, null, "none", 0.0, [], "none", "Account has no existing user labels.");

        var opts = options ?? new LabelClassificationOptions();
        var threshold = Math.Clamp(opts.ConfidenceThreshold, 0.0, 1.0);
        var emailSummary = BuildEmailInputSummary(message, Math.Max(200, opts.MaxInputChars));
        var prepared = PrepareCriteria(existingUserLabels, opts.LabelDescriptions);

        IReadOnlyList<LabelCandidateScore> topCandidates = [];
        double stage1Confidence = 0.0;
        string? stage1Error = null;
        string stage1Model = string.IsNullOrWhiteSpace(opts.DecisionModel)
            ? GeminiDecisionsClient.DefaultModel
            : opts.DecisionModel.Trim();

        // Stage 1: Gemini Decisions API (gemini-decision-2)
        if (CanRunStage1 && _decisionsClient is not null)
        {
            try
            {
                var decision = await _decisionsClient.EvaluateChoiceAsync(
                    emailSummary,
                    DecisionInstructions,
                    prepared.Criteria,
                    stage1Model,
                    cancellationToken).ConfigureAwait(false);

                stage1Model = decision.Model;
                stage1Confidence = decision.Confidence;
                topCandidates = decision.Probabilities
                    .OrderByDescending(kv => kv.Value)
                    .Take(3)
                    .Select(kv => new LabelCandidateScore(
                        prepared.KeyToLabel.TryGetValue(kv.Key, out var lbl) ? lbl.Name : kv.Key,
                        kv.Value))
                    .ToList();

                if (!string.Equals(decision.Choice, prepared.CatchAllKey, StringComparison.Ordinal) &&
                    decision.Confidence >= threshold &&
                    prepared.KeyToLabel.TryGetValue(decision.Choice, out var chosen))
                {
                    return new EmailLabelClassificationResult(
                        LabelName: chosen.Name,
                        LabelId: chosen.Id,
                        Stage: "decision",
                        Confidence: decision.Confidence,
                        TopCandidates: topCandidates,
                        Model: decision.Model,
                        Reason: $"Gemini Decisions selected '{chosen.Name}' ({decision.Confidence:P0}).");
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                stage1Error = ex.Message;
            }
        }

        // Stage 2: Configured Mailien AI Client fallback
        if (opts.FallbackToChatClient && CanRunStage2 && _chatClient is not null)
        {
            try
            {
                return await RunChatFallbackAsync(
                    emailSummary,
                    existingUserLabels,
                    topCandidates,
                    stage1Confidence,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                var combinedErr = string.IsNullOrWhiteSpace(stage1Error)
                    ? ex.Message
                    : $"Stage 1: {stage1Error}; Stage 2: {ex.Message}";
                return new EmailLabelClassificationResult(
                    null, null, "error", stage1Confidence, topCandidates, stage1Model,
                    Reason: "Classification fallback failed.", Error: combinedErr);
            }
        }

        if (!string.IsNullOrWhiteSpace(stage1Error))
        {
            return new EmailLabelClassificationResult(
                null, null, "error", stage1Confidence, topCandidates, stage1Model,
                Reason: "Stage 1 failed and no fallback AI client is configured.", Error: stage1Error);
        }

        return new EmailLabelClassificationResult(
            null, null, "none", stage1Confidence, topCandidates,
            CanRunStage1 ? stage1Model : "unconfigured",
            Reason: CanRunStage1
                ? "Below confidence threshold or catch-all; fallback disabled or unconfigured."
                : "Neither Gemini Decisions API nor a fallback AI client is configured.");
    }

    public static PreparedDecisionCriteria PrepareCriteria(
        IReadOnlyList<UserLabelOption> labels,
        IReadOnlyDictionary<string, string>? descriptions = null)
    {
        ArgumentNullException.ThrowIfNull(labels);

        var criteria = new Dictionary<string, string>(StringComparer.Ordinal);
        var keyToLabel = new Dictionary<string, UserLabelOption>(StringComparer.Ordinal);
        var maxLabels = MaxDecisionOptions - 1; // Reserve 1 slot for catch-all.

        foreach (var label in labels)
        {
            if (criteria.Count >= maxLabels)
                break;

            var baseKey = SanitizeCriteriaKey(label.Name);
            if (string.IsNullOrEmpty(baseKey))
                continue;

            var key = baseKey;
            var suffix = 2;
            while (criteria.ContainsKey(key))
            {
                var tag = $" #{suffix++}";
                var maxPrefix = Math.Max(1, MaxCriteriaKeyLength - tag.Length);
                key = (baseKey.Length > maxPrefix ? baseKey[..maxPrefix].TrimEnd() : baseKey) + tag;
            }

            string desc = descriptions is not null &&
                          descriptions.TryGetValue(label.Name, out var customDesc) &&
                          !string.IsNullOrWhiteSpace(customDesc)
                ? customDesc.Trim()
                : $"Email belongs in the existing folder/label: {label.Name}";

            criteria[key] = desc;
            keyToLabel[key] = label;
        }

        var catchAll = "other";
        if (criteria.Keys.Any(k => string.Equals(k, catchAll, StringComparison.OrdinalIgnoreCase)))
        {
            catchAll = "__other__";
            var n = 2;
            while (criteria.Keys.Any(k => string.Equals(k, catchAll, StringComparison.OrdinalIgnoreCase)))
                catchAll = $"__other_{n++}__";
        }

        criteria[catchAll] = "No existing folder/label clearly fits this email.";
        return new PreparedDecisionCriteria(criteria, keyToLabel, catchAll);
    }

    public static string SanitizeCriteriaKey(string? rawLabel)
    {
        if (string.IsNullOrWhiteSpace(rawLabel))
            return string.Empty;

        var sb = new StringBuilder(Math.Min(rawLabel.Length, MaxCriteriaKeyLength));
        bool lastWasSpace = false;
        foreach (var ch in rawLabel)
        {
            if (char.IsControl(ch))
                continue;

            if (char.IsWhiteSpace(ch))
            {
                if (!lastWasSpace && sb.Length > 0)
                {
                    sb.Append(' ');
                    lastWasSpace = true;
                }
                continue;
            }

            sb.Append(ch);
            lastWasSpace = false;
            if (sb.Length >= MaxCriteriaKeyLength)
                break;
        }

        return sb.ToString().Trim();
    }

    public static string BuildEmailInputSummary(MessageRecord message, int maxChars = 2000)
    {
        ArgumentNullException.ThrowIfNull(message);

        var from = string.IsNullOrWhiteSpace(message.From.Name)
            ? message.From.Email
            : $"{message.From.Name} <{message.From.Email}>";
        var to = string.Join(", ", message.To.Select(t => string.IsNullOrWhiteSpace(t.Name) ? t.Email : $"{t.Name} <{t.Email}>"));
        var bodySource = !string.IsNullOrWhiteSpace(message.BodyText) ? message.BodyText : message.Snippet;

        var sb = new StringBuilder();
        sb.Append("From: ").AppendLine(from);
        if (!string.IsNullOrWhiteSpace(to))
            sb.Append("To: ").AppendLine(to);
        sb.Append("Subject: ").AppendLine(message.Subject);
        sb.Append("Date: ").AppendLine(message.Date.ToString("O", CultureInfo.InvariantCulture));
        if (!string.IsNullOrWhiteSpace(message.Snippet))
            sb.Append("Snippet: ").AppendLine(message.Snippet);
        if (!string.IsNullOrWhiteSpace(bodySource) && !string.Equals(bodySource.Trim(), message.Snippet?.Trim(), StringComparison.Ordinal))
        {
            sb.AppendLine("Body:");
            sb.Append(bodySource);
        }

        return ScamShieldAiAnalyzer.TruncateRunes(sb.ToString().Trim(), maxChars);
    }

    private async Task<EmailLabelClassificationResult> RunChatFallbackAsync(
        string emailSummary,
        IReadOnlyList<UserLabelOption> existingUserLabels,
        IReadOnlyList<LabelCandidateScore> topCandidates,
        double stage1Confidence,
        CancellationToken cancellationToken)
    {
        var userPayload = JsonSerializer.Serialize(new
        {
            email = emailSummary,
            existing_labels = existingUserLabels.Select(l => l.Name).ToList(),
            decision_top_candidates = topCandidates.Select(c => new { label = c.Label, probability = Math.Round(c.Probability, 4) }).ToList()
        });

        var response = await _chatClient!.GetResponseAsync(
            [
                new ChatMessage(ChatRole.System, FallbackSystemPrompt),
                new ChatMessage(ChatRole.User, userPayload)
            ],
            new ChatOptions { Temperature = 0.1f },
            cancellationToken).ConfigureAwait(false);

        var model = string.IsNullOrWhiteSpace(response.ModelId) ? "configured-ai" : response.ModelId!;
        var (chosenLabel, reason) = ParseFallbackResponse(response.Text);

        if (string.IsNullOrWhiteSpace(chosenLabel) ||
            string.Equals(chosenLabel, "NONE", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(chosenLabel, "other", StringComparison.OrdinalIgnoreCase))
        {
            return new EmailLabelClassificationResult(
                null, null, "none", stage1Confidence, topCandidates, model,
                Reason: string.IsNullOrWhiteSpace(reason) ? "Fallback model chose NONE." : reason);
        }

        // Strict guard: ONLY allow an existing user label from this account.
        var matched = existingUserLabels.FirstOrDefault(l =>
            string.Equals(l.Name, chosenLabel, StringComparison.OrdinalIgnoreCase));
        if (matched is null)
        {
            return new EmailLabelClassificationResult(
                null, null, "none", stage1Confidence, topCandidates, model,
                Reason: $"Ignored non-existent label '{chosenLabel}' returned by fallback model.");
        }

        return new EmailLabelClassificationResult(
            LabelName: matched.Name,
            LabelId: matched.Id,
            Stage: "fallback",
            Confidence: stage1Confidence,
            TopCandidates: topCandidates,
            Model: model,
            Reason: reason);
    }

    public static (string? Label, string? Reason) ParseFallbackResponse(string? rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
            return (null, null);

        var cleaned = JsonExtractionHelper.ExtractJsonObject(rawText);
        using var doc = JsonDocument.Parse(cleaned);
        var root = doc.RootElement;

        var label = root.TryGetProperty("label", out var lp) && lp.ValueKind == JsonValueKind.String
            ? lp.GetString()?.Trim()
            : null;
        var reason = root.TryGetProperty("reason", out var rp) && rp.ValueKind == JsonValueKind.String
            ? rp.GetString()?.Trim()
            : null;

        return (label, reason);
    }
}
