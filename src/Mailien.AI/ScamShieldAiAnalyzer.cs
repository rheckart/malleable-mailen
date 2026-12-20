using System.Text.Json;
using Mailien.Domain;
using Microsoft.Extensions.AI;

namespace Mailien.AI;

public sealed record ScamAnalysisResult(
    AiVerdict Verdict,
    long InputTokens,
    long OutputTokens);

public sealed class ScamShieldAiAnalyzer
{
    public const string SystemPrompt =
        """You are Mailien Scam Shield, an email security analyst. Analyze the email metadata, local contact-match context, and message text for phishing, impersonation, gift-card/wire fraud, or account-takeover scams. Distinguish true scams (e.g., lookalike sender impersonating a known contact asking for gift cards/money/credentials) from normal friendly or business emails. Respond ONLY with a valid JSON object matching this exact schema: {"verdict": "safe" | "suspicious" | "likely_scam", "confidence": 0.0-1.0, "red_flags": ["short bullet"], "summary": "1-2 plain-English sentences explaining why."}""";

    private readonly IChatClient _chatClient;

    public ScamShieldAiAnalyzer(IChatClient chatClient)
    {
        _chatClient = chatClient ?? throw new ArgumentNullException(nameof(chatClient));
    }

    public async Task<ScamAnalysisResult> AnalyzeAsync(ScamContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var normalized = context with
        {
            BodyText = TruncateRunes(context.BodyText, 3500),
            LocalHeuristicFlags = context.LocalHeuristicFlags ?? [],
            LinkHosts = context.LinkHosts ?? []
        };

        var userJson = JsonSerializer.Serialize(normalized);
        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, SystemPrompt),
            new(ChatRole.User, userJson)
        };

        var response = await _chatClient.GetResponseAsync(
            messages,
            new ChatOptions { Temperature = 0.1f },
            cancellationToken);

        var model = string.IsNullOrWhiteSpace(response.ModelId) ? "unknown" : response.ModelId!;
        var verdict = ParseVerdictJson(response.Text, model);
        var inTok = response.Usage?.InputTokenCount ?? 0;
        var outTok = response.Usage?.OutputTokenCount ?? 0;
        return new ScamAnalysisResult(verdict, inTok, outTok);
    }

    public static AiVerdict ParseVerdictJson(string rawText, string model)
    {
        var cleaned = JsonExtractionHelper.ExtractJsonObject(rawText);
        using var doc = JsonDocument.Parse(cleaned);
        var root = doc.RootElement;

        var rawVerdict = root.TryGetProperty("verdict", out var vp) ? vp.GetString() : null;
        var normVerdict = NormalizeVerdict(rawVerdict)
            ?? throw new FormatException($"Unrecognized verdict '{rawVerdict}'.");

        double confidence = 0;
        if (root.TryGetProperty("confidence", out var cp) && cp.ValueKind == JsonValueKind.Number)
            confidence = Math.Clamp(cp.GetDouble(), 0.0, 1.0);

        var flags = new List<string>();
        if (root.TryGetProperty("red_flags", out var rfp) && rfp.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in rfp.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var s = item.GetString()?.Trim();
                    if (!string.IsNullOrEmpty(s))
                        flags.Add(s);
                }
            }
        }

        var summary = root.TryGetProperty("summary", out var sp) && sp.ValueKind == JsonValueKind.String
            ? sp.GetString()?.Trim() ?? string.Empty
            : string.Empty;

        return new AiVerdict(normVerdict, confidence, flags, summary, model);
    }

    private static string? NormalizeVerdict(string? raw) =>
        raw?.Trim().ToLowerInvariant() switch
        {
            "likely_scam" or "scam" or "high" => "likely_scam",
            "suspicious" or "medium" or "caution" => "suspicious",
            "safe" or "low" => "safe",
            _ => null
        };

    public static string TruncateRunes(string s, int maxRunes)
    {
        if (string.IsNullOrEmpty(s))
            return string.Empty;

        var enumerator = s.EnumerateRunes();
        int count = 0;
        while (enumerator.MoveNext())
        {
            count++;
            if (count > maxRunes)
                break;
        }
        if (count <= maxRunes)
            return s;

        const string suffix = "\n...[truncated]";
        int keep = Math.Max(0, maxRunes - suffix.EnumerateRunes().Count());
        var sb = new System.Text.StringBuilder(s.Length);
        int taken = 0;
        foreach (var rune in s.EnumerateRunes())
        {
            if (taken >= keep)
                break;
            sb.Append(rune);
            taken++;
        }
        sb.Append(suffix);
        return sb.ToString();
    }
}

internal static class JsonExtractionHelper
{
    public static string ExtractJsonObject(string raw)
    {
        var trimmed = (raw ?? string.Empty).Trim();
        if (trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            var nl = trimmed.IndexOf('\n');
            if (nl > 0)
                trimmed = trimmed[(nl + 1)..];
            var endFence = trimmed.LastIndexOf("```", StringComparison.Ordinal);
            if (endFence >= 0)
                trimmed = trimmed[..endFence];
            trimmed = trimmed.Trim();
        }

        var start = trimmed.IndexOf('{');
        var end = trimmed.LastIndexOf('}');
        if (start >= 0 && end > start)
            return trimmed[start..(end + 1)];

        return trimmed;
    }
}
