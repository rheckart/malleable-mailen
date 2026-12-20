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
        _baseUrl = (string.IsNullOrWhiteSpace(baseUrl)
            ? "https://generativelanguage.googleapis.com/v1beta"
            : baseUrl.Trim()).TrimEnd('/');
        _metadata = new ChatClientMetadata("gemini", new Uri(_baseUrl), _model);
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

        var payload = new Dictionary<string, object>
        {
            ["contents"] = contents,
            ["generationConfig"] = new Dictionary<string, object>
            {
                ["temperature"] = options?.Temperature ?? 0.1f,
                ["responseMimeType"] = "application/json",
                ["thinkingConfig"] = new Dictionary<string, int> { ["thinkingBudget"] = 0 }
            }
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
            throw new HttpRequestException($"Gemini returned HTTP {(int)resp.StatusCode}.");

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (!root.TryGetProperty("candidates", out var candidates) || candidates.GetArrayLength() == 0)
            throw new InvalidOperationException("Gemini returned empty candidates.");

        var parts = candidates[0].GetProperty("content").GetProperty("parts");
        if (parts.GetArrayLength() == 0)
            throw new InvalidOperationException("Gemini returned empty content parts.");

        var outText = parts[0].GetProperty("text").GetString() ?? string.Empty;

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
