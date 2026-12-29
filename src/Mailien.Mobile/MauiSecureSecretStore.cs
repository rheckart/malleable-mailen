using System.Collections.Concurrent;
using Mailien.Domain.Contracts;

namespace Mailien.Mobile;

/// <summary>
/// Mobile <see cref="ISecretStore"/> backed by .NET MAUI <see cref="SecureStorage"/> (Android Keystore / iOS Keychain)
/// with an in-memory cache and graceful fallback if platform secure storage is unavailable.
/// </summary>
public sealed class MauiSecureSecretStore : ISecretStore
{
    const string KeyPrefix = "mailien:";
    readonly ConcurrentDictionary<string, string> cache = new(StringComparer.Ordinal);
    readonly Lock statusGate = new();

    public bool IsSecureStorageAvailable { get; private set; } = true;
    public string? LastError { get; private set; }

    public async Task<string?> GetAsync(string key, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ct.ThrowIfCancellationRequested();

        if (cache.TryGetValue(key, out string? cached))
            return cached;

        try
        {
            string? value = await SecureStorage.Default.GetAsync(StorageKey(key)).ConfigureAwait(false);
            MarkAvailable();
            if (value is not null)
                cache[key] = value;
            return value;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            MarkUnavailable(ex.Message);
            return cache.TryGetValue(key, out string? fallback) ? fallback : null;
        }
    }

    public async Task SetAsync(string key, string value, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(value);
        ct.ThrowIfCancellationRequested();

        cache[key] = value;
        try
        {
            await SecureStorage.Default.SetAsync(StorageKey(key), value).ConfigureAwait(false);
            MarkAvailable();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            MarkUnavailable(ex.Message);
        }
    }

    public Task DeleteAsync(string key, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ct.ThrowIfCancellationRequested();

        _ = cache.TryRemove(key, out _);
        try
        {
            _ = SecureStorage.Default.Remove(StorageKey(key));
            MarkAvailable();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            MarkUnavailable(ex.Message);
        }

        return Task.CompletedTask;
    }

    static string StorageKey(string key) => $"{KeyPrefix}{key}";

    void MarkAvailable()
    {
        lock (statusGate)
        {
            IsSecureStorageAvailable = true;
            LastError = null;
        }
    }

    void MarkUnavailable(string message)
    {
        lock (statusGate)
        {
            IsSecureStorageAvailable = false;
            LastError = message;
        }
    }
}
