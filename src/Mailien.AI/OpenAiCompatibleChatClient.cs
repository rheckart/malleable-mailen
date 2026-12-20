using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Mailien.AI;

public sealed class OpenAiCompatibleChatClient : IChatClient
{
    private const int MaxUpstreamBytes = 1 << 20;

    private readonly HttpClient _httpClient;
    private readonly string _apiKey;
    private readonly string _model;
    private readonly string _baseUrl;
    private readonly bool _selfHosted;
    private readonly ChatClientMetadata _metadata;

    public OpenAiCompatibleChatClient(
        HttpClient httpClient,
        string apiKey,
        string model,
        string baseUrl,
        bool selfHosted = false)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _apiKey = apiKey?.Trim() ?? string.Empty;
        _model = string.IsNullOrWhiteSpace(model) ? "google/gemini-2.5-flash" : model.Trim();
        _baseUrl = (string.IsNullOrWhiteSpace(baseUrl)
            ? "https://openrouter.ai/api/v1"
            : baseUrl.Trim()).TrimEnd('/');
        _selfHosted = selfHosted;
        _metadata = new ChatClientMetadata("openai-compatible", new Uri(_baseUrl), _model);
    }

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var model = string.IsNullOrWhiteSpace(options?.ModelId) ? _model : options.ModelId!;
        var endpoint = $"{_baseUrl}/chat/completions";
        var isOpenRouter = !_selfHosted || _baseUrl.Contains("openrouter.ai", StringComparison.OrdinalIgnoreCase);

        var formattedMessages = messages.Select(m => new Dictionary<string, string>
        {
            ["role"] = m.Role == ChatRole.System ? "system"
                : m.Role == ChatRole.Assistant ? "assistant"
                : "user",
            ["content"] = m.Text ?? string.Empty
        }).ToList();

        var payload = new Dictionary<string, object>
        {
            ["model"] = model,
            ["temperature"] = options?.Temperature ?? 0.1f,
            ["response_format"] = new Dictionary<string, string> { ["type"] = "json_object" },
            ["messages"] = formattedMessages
        };

        if (isOpenRouter)
        {
            payload["provider"] = new Dictionary<string, string> { ["data_collection"] = "deny" };
        }

        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrEmpty(_apiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);

        if (isOpenRouter)
        {
            req.Headers.TryAddWithoutValidation("HTTP-Referer", "https://mailien.caballus.tech");
            req.Headers.TryAddWithoutValidation("X-Title", "Mailien");
        }

        using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        var body = await HttpReadHelper.ReadStringLimitedAsync(resp.Content, MaxUpstreamBytes, cancellationToken);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"OpenAI-compatible upstream returned HTTP {(int)resp.StatusCode}.");

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (!root.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
            throw new InvalidOperationException("OpenAI-compatible upstream returned empty choices.");

        var outText = choices[0].GetProperty("message").GetProperty("content").GetString() ?? string.Empty;

        long inTok = 0;
        long outTok = 0;
        if (root.TryGetProperty("usage", out var usage))
        {
            if (usage.TryGetProperty("prompt_tokens", out var p))
                inTok = p.GetInt64();
            if (usage.TryGetProperty("completion_tokens", out var c))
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
