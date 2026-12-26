using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Mailien.AI;

public sealed class FallbackChatClient(IReadOnlyList<(string Name, IChatClient Client)> providers) : IChatClient
{
    readonly IReadOnlyList<(string Name, IChatClient Client)> providers = providers ?? throw new ArgumentNullException(nameof(providers));

    public bool HasProvider => this.providers.Count > 0;

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (this.providers.Count == 0)
            throw new AiUpstreamUnavailableException("No AI providers are configured.");

        var msgList = messages as IReadOnlyList<ChatMessage> ?? [.. messages];
        Exception? lastError = null;

        foreach (var (name, client) in this.providers)
        {
            try
            {
                return await client.GetResponseAsync(msgList, options, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = new InvalidOperationException($"Provider '{name}' failed: {ex.Message}", ex);
            }
        }

        throw new AiUpstreamUnavailableException("All AI verification upstreams are currently unavailable.", lastError);
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var resp = await GetResponseAsync(messages, options, cancellationToken);
        yield return new ChatResponseUpdate(ChatRole.Assistant, resp.Text) { ModelId = resp.ModelId };
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType == typeof(FallbackChatClient) ? this : null;

    public void Dispose()
    {
        foreach (var (_, client) in this.providers)
            client.Dispose();
    }
}
