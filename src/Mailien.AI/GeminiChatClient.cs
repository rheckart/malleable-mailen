using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Mailien.AI;

public sealed class AiUpstreamUnavailableException : Exception
{
    public AiUpstreamUnavailableException(string message, Exception? innerException = null)
        : base(message, innerException) { }
}

public sealed class GeminiChatClient : IChatClient
{
    private const int MaxUpstreamBytes = 1 << 20;

    private readonly HttpClient _httpClient;
    private readonly string _apiKey;
    private readonly string _model;
    private readonly string _baseUrl;
    private readonly ChatClientMetadata _metadata;

    public GeminiChatClient(HttpClient httpClient, string apiKey, string model, string baseUrl)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _apiKey = apiKey ?? throw new ArgumentNullException(nameof(apiKey));
        _model = string.IsNullOrWhiteSpace(model) ? "gemini-2.5-flash" : model.Trim();
        _baseUrl = NormalizeBaseUrl(baseUrl);
        _metadata = new ChatClientMetadata("gemini", new Uri(_baseUrl), _model);
    }

    public static string NormalizeBaseUrl(string? rawBaseUrl)
    {
        var fallback = "https://generativelanguage.googleapis.com/v1beta";
        if (string.IsNullOrWhiteSpace(rawBaseUrl))
            return fallback;

        var trimmed = rawBaseUrl.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return trimmed.TrimEnd('/');

        // Strip query string/fragment and accidental endpoint suffixes such as /interactions or /models/...
        var path = uri.AbsolutePath.TrimEnd('/');
        var modelsIdx = path.IndexOf("/models/", StringComparison.OrdinalIgnoreCase);
        if (modelsIdx >= 0)
            path = path[..modelsIdx];
        else if (path.EndsWith("/interactions", StringComparison.OrdinalIgnoreCase))
            path = path[..^"/interactions".Length];
        else if (path.EndsWith("/decisions", StringComparison.OrdinalIgnoreCase))
            path = path[..^"/decisions".Length];

        var builder = new UriBuilder(uri.Scheme, uri.Host, uri.IsDefaultPort ? -1 : uri.Port, path);
        return builder.Uri.ToString().TrimEnd('/');
    }

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var model = string.IsNullOrWhiteSpace(options?.ModelId) ? _model : options.ModelId!;
        var endpoint = $"{_baseUrl}/models/{model}:generateContent";

        var systemParts = new List<object>();
        var contents = new List<object>();

        foreach (var msg in messages)
        {
            var text = msg.Text ?? string.Empty;
            if (msg.Role == ChatRole.System)
            {
                systemParts.Add(new { text });
            }
            else
            {
                var role = msg.Role == ChatRole.Assistant ? "model" : "user";
                contents.Add(new
                {
                    role,
                    parts = new[] { new { text } }
                });
            }
        }

        var generationConfig = new Dictionary<string, object>
        {
            ["temperature"] = options?.Temperature ?? 0.1f,
            ["responseMimeType"] = "application/json"
        };

        // Gemini 2.5 models use numeric thinkingBudget; Gemini 3+ models reject thinkingBudget with HTTP 400
        // and default to minimal/low thinking or use thinkingLevel.
        if (model.StartsWith("gemini-2.5", StringComparison.OrdinalIgnoreCase))
        {
            generationConfig["thinkingConfig"] = new Dictionary<string, int> { ["thinkingBudget"] = 0 };
        }
        else if (model.StartsWith("gemini-3", StringComparison.OrdinalIgnoreCase) ||
                 model.StartsWith("gemini-4", StringComparison.OrdinalIgnoreCase))
        {
            var level = model.Contains("flash", StringComparison.OrdinalIgnoreCase) ? "minimal" : "low";
            generationConfig["thinkingConfig"] = new Dictionary<string, string> { ["thinkingLevel"] = level };
        }

        var payload = new Dictionary<string, object>
        {
            ["contents"] = contents,
            ["generationConfig"] = generationConfig
        };
        if (systemParts.Count > 0)
            payload["systemInstruction"] = new { parts = systemParts };

        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        req.Headers.TryAddWithoutValidation("x-goog-api-key", _apiKey);

        using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        var body = await HttpReadHelper.ReadStringLimitedAsync(resp.Content, MaxUpstreamBytes, cancellationToken);
        if (!resp.IsSuccessStatusCode)
        {
            var detail = ExtractSafeErrorMessage(body, _apiKey);
            throw new HttpRequestException(string.IsNullOrWhiteSpace(detail)
                ? $"Gemini returned HTTP {(int)resp.StatusCode}."
                : $"Gemini returned HTTP {(int)resp.StatusCode}: {detail}");
        }

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (!root.TryGetProperty("candidates", out var candidates) || candidates.GetArrayLength() == 0)
            throw new InvalidOperationException("Gemini returned empty candidates.");

        var parts = candidates[0].GetProperty("content").GetProperty("parts");
        if (parts.GetArrayLength() == 0)
            throw new InvalidOperationException("Gemini returned empty content parts.");

        string? outText = null;
        string? fallbackText = null;
        foreach (var part in parts.EnumerateArray())
        {
            if (!part.TryGetProperty("text", out var textEl) || textEl.ValueKind != JsonValueKind.String)
                continue;
            var txt = textEl.GetString() ?? string.Empty;
            fallbackText ??= txt;
            var isThought = part.TryGetProperty("thought", out var thoughtEl) && thoughtEl.ValueKind == JsonValueKind.True;
            if (!isThought)
            {
                outText = txt;
                break;
            }
        }
        outText ??= fallbackText ?? string.Empty;

        long inTok = 0;
        long outTok = 0;
        if (root.TryGetProperty("usageMetadata", out var usage))
        {
            if (usage.TryGetProperty("promptTokenCount", out var p))
                inTok = p.GetInt64();
            if (usage.TryGetProperty("candidatesTokenCount", out var c))
                outTok = c.GetInt64();
        }

        return new ChatResponse(new ChatMessage(ChatRole.Assistant, outText))
        {
            ModelId = model,
            Usage = new UsageDetails
            {
                InputTokenCount = inTok,
                OutputTokenCount = outTok,
                TotalTokenCount = inTok + outTok
            }
        };
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var response = await GetResponseAsync(messages, options, cancellationToken);
        yield return new ChatResponseUpdate(ChatRole.Assistant, response.Text) { ModelId = response.ModelId };
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType == typeof(ChatClientMetadata) ? _metadata : null;

    public void Dispose() { }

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
            // Ignore non-JSON error responses.
        }

        if (string.IsNullOrWhiteSpace(msg))
            return string.Empty;

        var sanitized = string.IsNullOrEmpty(apiKey)
            ? msg
            : msg.Replace(apiKey, "[redacted]", StringComparison.Ordinal);
        return sanitized.Length > 240 ? sanitized[..240] : sanitized;
    }
}

internal static class HttpReadHelper
{
    public static async Task<string> ReadStringLimitedAsync(
        HttpContent content,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (ms.Length + read > maxBytes)
                throw new InvalidOperationException($"Upstream AI response exceeded {maxBytes} bytes.");
            ms.Write(buffer, 0, read);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }
}
