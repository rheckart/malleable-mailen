using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Mailien.AI;

public sealed class ConfigurableChatClient : IChatClient
{
    private readonly Lock _lock = new();
    private readonly Func<HttpClient> _httpClientFactory;
    private readonly HttpClient? _ownedDefaultClient;
    private IChatClient? _activeClient;
    private AiClientConfig _currentConfig = new();
    private bool _disposed;

    public ConfigurableChatClient(Func<HttpClient>? httpClientFactory = null)
    {
        if (httpClientFactory is not null)
        {
            _httpClientFactory = httpClientFactory;
        }
        else
        {
            _ownedDefaultClient = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            _httpClientFactory = () => _ownedDefaultClient;
        }
    }

    public event Action? ConfigurationChanged;

    public AiClientConfig CurrentConfig
    {
        get
        {
            lock (_lock)
                return _currentConfig;
        }
    }

    public bool IsConfigured
    {
        get
        {
            lock (_lock)
                return _activeClient is not null;
        }
    }

    public void Configure(AiClientConfig config, string? apiKey)
    {
        ArgumentNullException.ThrowIfNull(config);
        var normalizedProvider = AiProviderKind.Normalize(config.Provider);
        var trimmedKey = apiKey?.Trim() ?? string.Empty;
        var effectiveModel = string.IsNullOrWhiteSpace(config.Model)
            ? AiProviderDefaults.DefaultModel(normalizedProvider)
            : config.Model.Trim();
        var effectiveBaseUrl = string.IsNullOrWhiteSpace(config.BaseUrl)
            ? AiProviderDefaults.DefaultBaseUrl(normalizedProvider)
            : config.BaseUrl.Trim();
        var hasKey = !string.IsNullOrEmpty(trimmedKey) || (config.HasApiKey && !AiProviderDefaults.RequiresApiKey(normalizedProvider));

        IChatClient? newClient = null;
        if (config.Enabled && normalizedProvider != AiProviderKind.None)
        {
            if (!AiProviderDefaults.RequiresApiKey(normalizedProvider) || !string.IsNullOrEmpty(trimmedKey))
            {
                newClient = BuildClient(normalizedProvider, trimmedKey, effectiveModel, effectiveBaseUrl);
            }
        }

        var storedConfig = new AiClientConfig(
            Provider: normalizedProvider,
            Model: effectiveModel,
            BaseUrl: effectiveBaseUrl,
            Enabled: config.Enabled && normalizedProvider != AiProviderKind.None,
            HasApiKey: !string.IsNullOrEmpty(trimmedKey) || config.HasApiKey);

        IChatClient? previous;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            previous = _activeClient;
            _activeClient = newClient;
            _currentConfig = storedConfig;
        }

        previous?.Dispose();
        ConfigurationChanged?.Invoke();
    }

    public async Task<AiConnectionTestResult> TestConnectionAsync(
        AiClientConfig config,
        string? apiKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        var provider = AiProviderKind.Normalize(config.Provider);
        if (provider == AiProviderKind.None)
            return new AiConnectionTestResult(false, "Select an AI provider before testing.", 0);

        var trimmedKey = apiKey?.Trim() ?? string.Empty;
        if (AiProviderDefaults.RequiresApiKey(provider) && string.IsNullOrEmpty(trimmedKey))
            return new AiConnectionTestResult(false, $"API key is required for {AiProviderKind.DisplayName(provider)}.", 0);

        var model = string.IsNullOrWhiteSpace(config.Model)
            ? AiProviderDefaults.DefaultModel(provider)
            : config.Model.Trim();
        var baseUrl = string.IsNullOrWhiteSpace(config.BaseUrl)
            ? AiProviderDefaults.DefaultBaseUrl(provider)
            : config.BaseUrl.Trim();

        var sw = Stopwatch.StartNew();
        try
        {
            using var testClient = BuildClient(provider, trimmedKey, model, baseUrl);
            var response = await testClient.GetResponseAsync(
                [
                    new ChatMessage(ChatRole.System, "Reply with valid JSON only."),
                    new ChatMessage(ChatRole.User, "{\"ping\":true}")
                ],
                new ChatOptions { ModelId = model, Temperature = 0f, MaxOutputTokens = 64 },
                cancellationToken);

            sw.Stop();
            var preview = string.IsNullOrWhiteSpace(response.Text) ? "empty response" : "response received";
            return new AiConnectionTestResult(
                Ok: true,
                Message: $"Connected to {AiProviderKind.DisplayName(provider)} ({model}) \u2014 {preview} in {sw.ElapsedMilliseconds} ms.",
                LatencyMs: sw.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new AiConnectionTestResult(
                Ok: false,
                Message: $"Connection failed ({ex.GetType().Name}): {SanitizeMessage(ex.Message, trimmedKey)}",
                LatencyMs: sw.ElapsedMilliseconds);
        }
    }

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        IChatClient? client;
        lock (_lock)
            client = _activeClient;

        if (client is null)
            throw new AiNotConfiguredException();

        return client.GetResponseAsync(messages, options, cancellationToken);
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        IChatClient? client;
        lock (_lock)
            client = _activeClient;

        if (client is null)
            throw new AiNotConfiguredException();

        await foreach (var update in client.GetStreamingResponseAsync(messages, options, cancellationToken))
        {
            yield return update;
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        IChatClient? client;
        lock (_lock)
            client = _activeClient;

        return client?.GetService(serviceType, serviceKey);
    }

    public void Dispose()
    {
        IChatClient? previous;
        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;
            previous = _activeClient;
            _activeClient = null;
        }

        previous?.Dispose();
        _ownedDefaultClient?.Dispose();
    }

    private IChatClient BuildClient(string provider, string apiKey, string model, string baseUrl)
    {
        var httpClient = _httpClientFactory();
        return provider switch
        {
            AiProviderKind.Gemini => new GeminiChatClient(httpClient, apiKey, model, baseUrl),
            AiProviderKind.Anthropic => new AnthropicChatClient(httpClient, apiKey, model, baseUrl),
            AiProviderKind.OpenAi => new OpenAiCompatibleChatClient(httpClient, apiKey, model, baseUrl, selfHosted: true),
            AiProviderKind.Ollama => new OpenAiCompatibleChatClient(httpClient, apiKey, model, baseUrl, selfHosted: true),
            AiProviderKind.OpenRouter => new OpenAiCompatibleChatClient(httpClient, apiKey, model, baseUrl, selfHosted: false),
            AiProviderKind.MailienCloud => new OpenAiCompatibleChatClient(httpClient, apiKey, model, baseUrl, selfHosted: true),
            _ => throw new AiNotConfiguredException()
        };
    }

    private static string SanitizeMessage(string message, string secret)
    {
        if (string.IsNullOrEmpty(secret))
            return message;
        return message.Replace(secret, "[redacted]", StringComparison.Ordinal);
    }
}
