using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.Imaging;
using AwAUI.UI;

namespace Mailien.Desktop.Components;

public sealed record EmailImageLoadResult(bool IsCompleted, bool Succeeded, ImageSource? Source, string? Error);

/// <summary>
/// Bounded, thread-safe async image fetcher for allowed remote email images.
/// AwAUI's <see cref="ImageSource.FromUri(string)"/> treats http(s) URLs as local paths,
/// so email images must be fetched via HttpClient, format-validated, and supplied as bytes.
/// </summary>
public sealed class EmailImageLoader : IDisposable
{
    public const int MaxImageBytes = 8 * 1024 * 1024;
    public const int MaxCacheEntries = 64;
    public const long MaxCacheTotalBytes = 32 * 1024 * 1024;

    private sealed record CacheEntry(EmailImageLoadResult Result, int ByteSize);

    private readonly HttpClient _httpClient;
    private readonly bool _ownsClient;
    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task<EmailImageLoadResult>> _inFlight = new(StringComparer.Ordinal);
    private readonly Queue<string> _evictionQueue = new();
    private readonly object _evictionLock = new();
    private long _totalCachedBytes;

    public EmailImageLoader()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        };
        _httpClient = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(10),
            MaxResponseContentBufferSize = MaxImageBytes
        };
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Mailien/1.0 (+https://mailien.local)");
        _ownsClient = true;
    }

    public EmailImageLoader(HttpClient httpClient, bool ownsClient = false)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _ownsClient = ownsClient;
    }

    public EmailImageLoadResult TryGet(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return new EmailImageLoadResult(true, false, null, "Empty image URL.");

        if (_cache.TryGetValue(url, out var entry))
            return entry.Result;

        return new EmailImageLoadResult(false, false, null, null);
    }

    public async Task<EmailImageLoadResult> LoadAsync(string url, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url)
            || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (!uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
                && !uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)))
        {
            var bad = new EmailImageLoadResult(true, false, null, "Only http and https image URLs are supported.");
            if (!string.IsNullOrWhiteSpace(url))
                StoreCache(url, bad, 0);
            return bad;
        }

        if (_cache.TryGetValue(url, out var cached))
            return cached.Result;

        var task = _inFlight.GetOrAdd(url, u => FetchAndCacheAsync(u, uri, ct));
        try
        {
            return await task.ConfigureAwait(false);
        }
        finally
        {
            _inFlight.TryRemove(new KeyValuePair<string, Task<EmailImageLoadResult>>(url, task));
        }
    }

    private async Task<EmailImageLoadResult> FetchAndCacheAsync(string keyUrl, Uri uri, CancellationToken ct)
    {
        try
        {
            using var response = await _httpClient.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var failed = new EmailImageLoadResult(true, false, null, $"HTTP {(int)response.StatusCode}");
                StoreCache(keyUrl, failed, 0);
                return failed;
            }

            var mediaType = response.Content.Headers.ContentType?.MediaType;
            if (!string.IsNullOrWhiteSpace(mediaType)
                && (mediaType.Contains("svg", StringComparison.OrdinalIgnoreCase)
                    || mediaType.Contains("html", StringComparison.OrdinalIgnoreCase)))
            {
                var failed = new EmailImageLoadResult(true, false, null, $"Rejected content type: {mediaType}");
                StoreCache(keyUrl, failed, 0);
                return failed;
            }

            if (response.Content.Headers.ContentLength is > MaxImageBytes)
            {
                var failed = new EmailImageLoadResult(true, false, null, "Image exceeds maximum allowed size.");
                StoreCache(keyUrl, failed, 0);
                return failed;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var bytes = await ReadBoundedAsync(stream, MaxImageBytes, ct).ConfigureAwait(false);
            if (bytes is null)
            {
                var failed = new EmailImageLoadResult(true, false, null, "Image exceeds maximum allowed size.");
                StoreCache(keyUrl, failed, 0);
                return failed;
            }

            if (bytes.Length == 0 || ImageDecoder.DetectFormat(bytes) == ImageFormat.Unknown)
            {
                var failed = new EmailImageLoadResult(true, false, null, "Unsupported or invalid image data.");
                StoreCache(keyUrl, failed, 0);
                return failed;
            }

            var hash = Convert.ToHexString(SHA256.HashData(bytes));
            var source = ImageSource.FromBytes(bytes, $"remote-img-{hash}");
            var result = new EmailImageLoadResult(true, true, source, null);
            StoreCache(keyUrl, result, bytes.Length);
            return result;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or InvalidOperationException)
        {
            var failed = new EmailImageLoadResult(true, false, null, ex.Message);
            StoreCache(keyUrl, failed, 0);
            return failed;
        }
    }

    private static async Task<byte[]?> ReadBoundedAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        var total = 0;

        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
            if (read == 0)
                break;

            total += read;
            if (total > maxBytes)
                return null;

            ms.Write(buffer, 0, read);
        }

        return ms.ToArray();
    }

    private void StoreCache(string url, EmailImageLoadResult result, int byteSize)
    {
        lock (_evictionLock)
        {
            if (_cache.TryGetValue(url, out var existing))
            {
                _totalCachedBytes -= existing.ByteSize;
                _cache[url] = new CacheEntry(result, byteSize);
                _totalCachedBytes += byteSize;
                return;
            }

            _cache[url] = new CacheEntry(result, byteSize);
            _evictionQueue.Enqueue(url);
            _totalCachedBytes += byteSize;

            while (_evictionQueue.Count > MaxCacheEntries || _totalCachedBytes > MaxCacheTotalBytes)
            {
                var oldestKey = _evictionQueue.Dequeue();
                if (_cache.TryRemove(oldestKey, out var removed))
                    _totalCachedBytes -= removed.ByteSize;
            }
        }
    }

    public void Dispose()
    {
        if (_ownsClient)
            _httpClient.Dispose();
    }
}
