using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace Mailien.AI;

public sealed class OpenAiCompatibleChatClient : IChatClient
{
    const int MaxUpstreamBytes = 1 << 20;

    readonly HttpClient httpClient;
    readonly string apiKey;
    readonly string model;
    readonly string baseUrl;
    readonly bool selfHosted;
    readonly ChatClientMetadata metadata;

    public OpenAiCompatibleChatClient(
        HttpClient httpClient,
        string apiKey,
        string model,
        string baseUrl,
        bool selfHosted = false)
    {
        this.httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        this.apiKey = apiKey?.Trim() ?? string.Empty;
        this.model = string.IsNullOrWhiteSpace(model) ? "google/gemini-2.5-flash" : model.Trim();
        this.baseUrl = (string.IsNullOrWhiteSpace(baseUrl)
            ? "https://openrouter.ai/api/v1"
            : baseUrl.Trim()).TrimEnd('/');
        this.selfHosted = selfHosted;
        metadata = new ChatClientMetadata("openai-compatible", new Uri(this.baseUrl), this.model);
    }

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        string model = string.IsNullOrWhiteSpace(options?.ModelId) ? this.model : options.ModelId!;
        string endpoint = $"{baseUrl}/chat/completions";
        bool isOpenRouter = !selfHosted || baseUrl.Contains("openrouter.ai", StringComparison.OrdinalIgnoreCase);

        var formattedMessages = new JsonArray();
        foreach (var m in messages)
        {
            formattedMessages.Add((JsonNode)new JsonObject
            {
                ["role"] = m.Role == ChatRole.System ? "system"
                    : m.Role == ChatRole.Assistant ? "assistant"
                    : "user",
                ["content"] = m.Text ?? string.Empty
            });
        }

        var payload = new JsonObject
        {
            ["model"] = model,
            ["temperature"] = options?.Temperature ?? 0.1f,
            ["response_format"] = new JsonObject { ["type"] = "json_object" },
            ["messages"] = formattedMessages
        };

        if (isOpenRouter)
        {
            payload["provider"] = new JsonObject { ["data_collection"] = "deny" };
        }

        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrEmpty(apiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        if (isOpenRouter)
        {
            _ = req.Headers.TryAddWithoutValidation("HTTP-Referer", "https://mailien.caballus.tech");
            _ = req.Headers.TryAddWithoutValidation("X-Title", "Mailien");
        }

        using var resp = await httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        string body = await HttpReadHelper.ReadStringLimitedAsync(resp.Content, MaxUpstreamBytes, cancellationToken);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"OpenAI-compatible upstream returned HTTP {(int)resp.StatusCode}.");

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (!root.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
            throw new InvalidOperationException("OpenAI-compatible upstream returned empty choices.");

        string outText = choices[0].GetProperty("message").GetProperty("content").GetString() ?? string.Empty;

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
        serviceKey is null && serviceType == typeof(ChatClientMetadata) ? metadata : null;

    public void Dispose() { }
}
