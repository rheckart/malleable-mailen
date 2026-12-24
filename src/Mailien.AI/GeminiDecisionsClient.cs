using System.Text;
using System.Text.Json;

namespace Mailien.AI;

public sealed record GeminiChoiceDecisionResult(
    string Choice,
    double Confidence,
    IReadOnlyDictionary<string, double> Probabilities,
    string Model,
    long InputTokens);

public interface IGeminiDecisionsClient
{
    bool IsConfigured { get; }

    Task<GeminiChoiceDecisionResult> EvaluateChoiceAsync(
        string input,
        string instructions,
        IReadOnlyDictionary<string, string> criteria,
        string? model = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Client for Google's Gemini Decisions API (POST /v1beta/decisions, model gemini-decision-2).
/// Evaluates a single-select choice question with zero output tokens and calibrated probabilities.
/// </summary>
public sealed class GeminiDecisionsClient : IGeminiDecisionsClient
{
    public const string DefaultModel = "gemini-decision-2";
    public const string DefaultBaseUrl = "https://generativelanguage.googleapis.com/v1beta";
    private const int MaxUpstreamBytes = 1 << 20;

    private readonly HttpClient _httpClient;
    private readonly Func<string?> _apiKeyProvider;
    private readonly string _baseUrl;

    public GeminiDecisionsClient(
        HttpClient httpClient,
        Func<string?> apiKeyProvider,
        string? baseUrl = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _apiKeyProvider = apiKeyProvider ?? throw new ArgumentNullException(nameof(apiKeyProvider));
        _baseUrl = (string.IsNullOrWhiteSpace(baseUrl) ? DefaultBaseUrl : baseUrl.Trim()).TrimEnd('/');
    }

    public GeminiDecisionsClient(HttpClient httpClient, string apiKey, string? baseUrl = null)
        : this(httpClient, () => apiKey, baseUrl)
    {
    }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(_apiKeyProvider());

    public async Task<GeminiChoiceDecisionResult> EvaluateChoiceAsync(
        string input,
        string instructions,
        IReadOnlyDictionary<string, string> criteria,
        string? model = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(criteria);
        if (criteria.Count < 2)
            throw new ArgumentException("Gemini Decisions choice questions require at least 2 criteria options.", nameof(criteria));
        if (criteria.Count > 255)
            throw new ArgumentException("Gemini Decisions choice questions support at most 255 criteria options.", nameof(criteria));

        var apiKey = _apiKeyProvider()?.Trim();
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new AiNotConfiguredException("Gemini API key is not configured for Gemini Decisions API.");

        var effectiveModel = string.IsNullOrWhiteSpace(model) ? DefaultModel : model.Trim();
        var endpoint = $"{_baseUrl}/decisions";

        var payload = new Dictionary<string, object>
        {
            ["model"] = effectiveModel,
            ["input"] = input ?? string.Empty,
            ["questions"] = new Dictionary<string, object>
            {
                ["label"] = new Dictionary<string, object>
                {
                    ["type"] = "choice",
                    ["instructions"] = instructions,
                    ["criteria"] = criteria
                }
            }
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        req.Headers.TryAddWithoutValidation("x-goog-api-key", apiKey);

        using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        var body = await HttpReadHelper.ReadStringLimitedAsync(resp.Content, MaxUpstreamBytes, cancellationToken).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            var detail = ExtractSafeErrorMessage(body, apiKey);
            throw new HttpRequestException(string.IsNullOrWhiteSpace(detail)
                ? $"Gemini Decisions API returned HTTP {(int)resp.StatusCode}."
                : $"Gemini Decisions API returned HTTP {(int)resp.StatusCode}: {detail}");
        }

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (!root.TryGetProperty("answers", out var answers) ||
            !answers.TryGetProperty("label", out var labelAns) ||
            labelAns.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("Gemini Decisions API response is missing answers.label.");
        }

        var choice = labelAns.TryGetProperty("choice", out var chEl) ? chEl.GetString() ?? string.Empty : string.Empty;
        var confidence = labelAns.TryGetProperty("confidence", out var confEl) && confEl.ValueKind == JsonValueKind.Number
            ? Math.Clamp(confEl.GetDouble(), 0.0, 1.0)
            : 0.0;

        var probabilities = new Dictionary<string, double>(StringComparer.Ordinal);
        if (labelAns.TryGetProperty("probabilities", out var probEl) && probEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in probEl.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Number)
                    probabilities[prop.Name] = prop.Value.GetDouble();
            }
        }

        long inputTokens = 0;
        if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
        {
            if (usage.TryGetProperty("total_input_tokens", out var inEl) && inEl.ValueKind == JsonValueKind.Number)
                inputTokens = inEl.GetInt64();
            else if (usage.TryGetProperty("total_tokens", out var totEl) && totEl.ValueKind == JsonValueKind.Number)
                inputTokens = totEl.GetInt64();
        }

        return new GeminiChoiceDecisionResult(choice, confidence, probabilities, effectiveModel, inputTokens);
    }

    private static string ExtractSafeErrorMessage(string body, string apiKey)
    {
        if (string.IsNullOrWhiteSpace(body))
            return string.Empty;

        string? msg = null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var err) &&
                err.TryGetProperty("message", out var msgEl))
            {
                msg = msgEl.GetString();
            }
        }
        catch (JsonException)
        {
            // Ignore unparseable error bodies.
        }

        if (string.IsNullOrWhiteSpace(msg))
            return string.Empty;

        var sanitized = string.IsNullOrEmpty(apiKey)
            ? msg
            : msg.Replace(apiKey, "[redacted]", StringComparison.Ordinal);
        return sanitized.Length > 240 ? sanitized[..240] : sanitized;
    }
}
