using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Mailien.AI;

public sealed class ConfigurableChatClient : IChatClient
{
    readonly Lock syncLock = new();
    readonly Func<HttpClient> httpClientFactory;
    readonly HttpClient? ownedDefaultClient;
    IChatClient? activeClient;
    bool disposed;

    public ConfigurableChatClient(Func<HttpClient>? httpClientFactory = null)
    {
        if (httpClientFactory is not null)
        {
            this.httpClientFactory = httpClientFactory;
        }
        else
        {
            ownedDefaultClient = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            this.httpClientFactory = () => ownedDefaultClient;
        }
    }

    public event Action? ConfigurationChanged;

    public AiClientConfig CurrentConfig
    {
        get
        {
            lock (syncLock)
                return field;
        }

        private set;
    } = new();

    public bool IsConfigured
    {
        get
        {
            lock (syncLock)
                return activeClient is not null;
        }
    }

    public void Configure(AiClientConfig config, string? apiKey)
    {
        ArgumentNullException.ThrowIfNull(config);
        string normalizedProvider = AiProviderKind.Normalize(config.Provider);
        string trimmedKey = apiKey?.Trim() ?? string.Empty;
        string effectiveModel = string.IsNullOrWhiteSpace(config.Model)
            ? AiProviderDefaults.DefaultModel(normalizedProvider)
            : config.Model.Trim();
        string effectiveBaseUrl = string.IsNullOrWhiteSpace(config.BaseUrl)
            ? AiProviderDefaults.DefaultBaseUrl(normalizedProvider)
            : config.BaseUrl.Trim();
        bool hasKey = !string.IsNullOrEmpty(trimmedKey) || (config.HasApiKey && !AiProviderDefaults.RequiresApiKey(normalizedProvider));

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
        lock (syncLock)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            previous = activeClient;
            activeClient = newClient;
            CurrentConfig = storedConfig;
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
        string provider = AiProviderKind.Normalize(config.Provider);
        if (provider == AiProviderKind.None)
            return new AiConnectionTestResult(false, "Select an AI provider before testing.", 0);

        string trimmedKey = apiKey?.Trim() ?? string.Empty;
        if (AiProviderDefaults.RequiresApiKey(provider) && string.IsNullOrEmpty(trimmedKey))
            return new AiConnectionTestResult(false, $"API key is required for {AiProviderKind.DisplayName(provider)}.", 0);

        string model = string.IsNullOrWhiteSpace(config.Model)
            ? AiProviderDefaults.DefaultModel(provider)
            : config.Model.Trim();
        string baseUrl = string.IsNullOrWhiteSpace(config.BaseUrl)
            ? AiProviderDefaults.DefaultBaseUrl(provider)
            : config.BaseUrl.Trim();

        var sw = Stopwatch.StartNew();
        try
        {
            using var testClient = BuildClient(provider, trimmedKey, model, baseUrl);
            var response = await testClient.GetResponseAsync(
                [
                    new ChatMessage(ChatRole.System, "Reply with valid JSON only."),
                    new ChatMessage(ChatRole.User, /*lang=json,strict*/ "{\"ping\":true}")
                ],
                new ChatOptions { ModelId = model, Temperature = 0f, MaxOutputTokens = 64 },
                cancellationToken);

            sw.Stop();
            string preview = string.IsNullOrWhiteSpace(response.Text) ? "empty response" : "response received";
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
        lock (syncLock)
            client = activeClient;

        return client is null ? throw new AiNotConfiguredException() : client.GetResponseAsync(messages, options, cancellationToken);
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        IChatClient? client;
        lock (syncLock)
            client = activeClient;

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
        lock (syncLock)
            client = activeClient;

        return client?.GetService(serviceType, serviceKey);
    }

    public void Dispose()
    {
        IChatClient? previous;
        lock (syncLock)
        {
            if (disposed)
                return;
            disposed = true;
            previous = activeClient;
            activeClient = null;
        }

        previous?.Dispose();
        ownedDefaultClient?.Dispose();
    }

    IChatClient BuildClient(string provider, string apiKey, string model, string baseUrl)
    {
        var httpClient = httpClientFactory();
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

    static string SanitizeMessage(string message, string secret) =>
        string.IsNullOrEmpty(secret) ? message : message.Replace(secret, "[redacted]", StringComparison.Ordinal);
}
