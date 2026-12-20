using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Mailien.AI;

public sealed class AnthropicChatClient : IChatClient
{
    private const int MaxUpstreamBytes = 1 << 20;
    private const string AnthropicVersion = "2023-06-01";
    private const int DefaultMaxTokens = 4096;

    private readonly HttpClient _httpClient;
    private readonly string _apiKey;
    private readonly string _model;
    private readonly string _baseUrl;
    private readonly ChatClientMetadata _metadata;

    public AnthropicChatClient(HttpClient httpClient, string apiKey, string model, string baseUrl)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _apiKey = apiKey?.Trim() ?? string.Empty;
        _model = string.IsNullOrWhiteSpace(model) ? AiProviderDefaults.DefaultModel(AiProviderKind.Anthropic) : model.Trim();
        _baseUrl = (string.IsNullOrWhiteSpace(baseUrl)
            ? AiProviderDefaults.DefaultBaseUrl(AiProviderKind.Anthropic)
            : baseUrl.Trim()).TrimEnd('/');
        _metadata = new ChatClientMetadata("anthropic", new Uri(_baseUrl), _model);
    }

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var model = string.IsNullOrWhiteSpace(options?.ModelId) ? _model : options.ModelId!;
        var endpoint = $"{_baseUrl}/v1/messages";

        var systemParts = new List<string>();
        var formattedMessages = new List<Dictionary<string, string>>();

        foreach (var msg in messages)
        {
            var text = msg.Text ?? string.Empty;
            if (msg.Role == ChatRole.System)
            {
                if (!string.IsNullOrWhiteSpace(text))
                    systemParts.Add(text);
            }
            else
            {
                var role = msg.Role == ChatRole.Assistant ? "assistant" : "user";
                formattedMessages.Add(new Dictionary<string, string>
                {
                    ["role"] = role,
                    ["content"] = text
                });
            }
        }

        var payload = new Dictionary<string, object>
        {
            ["model"] = model,
            ["max_tokens"] = options?.MaxOutputTokens ?? DefaultMaxTokens,
            ["temperature"] = options?.Temperature ?? 0.1f,
            ["messages"] = formattedMessages
        };

        if (systemParts.Count > 0)
            payload["system"] = string.Join("\n\n", systemParts);

        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        req.Headers.TryAddWithoutValidation("x-api-key", _apiKey);
        req.Headers.TryAddWithoutValidation("anthropic-version", AnthropicVersion);

        using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        var body = await HttpReadHelper.ReadStringLimitedAsync(resp.Content, MaxUpstreamBytes, cancellationToken);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"Anthropic returned HTTP {(int)resp.StatusCode}.");

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (!root.TryGetProperty("content", out var content) || content.GetArrayLength() == 0)
            throw new InvalidOperationException("Anthropic returned empty content.");

        var outText = content[0].GetProperty("text").GetString() ?? string.Empty;

        long inTok = 0;
        long outTok = 0;
        if (root.TryGetProperty("usage", out var usage))
        {
            if (usage.TryGetProperty("input_tokens", out var p))
                inTok = p.GetInt64();
            if (usage.TryGetProperty("output_tokens", out var c))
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
