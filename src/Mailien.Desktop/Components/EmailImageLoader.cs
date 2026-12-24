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

public sealed record EmailImageLoadResult(
    bool IsCompleted,
    bool Succeeded,
    ImageSource? Source,
    string? Error,
    int NaturalWidth = 0,
    int NaturalHeight = 0);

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
            TryReadImageDimensions(bytes, out var naturalWidth, out var naturalHeight);
            var result = new EmailImageLoadResult(true, true, source, null, naturalWidth, naturalHeight);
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

    internal static bool TryReadImageDimensions(ReadOnlySpan<byte> data, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (data.Length < 10)
            return false;

        // PNG: 8-byte signature + IHDR chunk (width at 16..20, height at 20..24 big-endian)
        if (data.Length >= 24
            && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47
            && data[4] == 0x0D && data[5] == 0x0A && data[6] == 0x1A && data[7] == 0x0A)
        {
            width = (data[16] << 24) | (data[17] << 16) | (data[18] << 8) | data[19];
            height = (data[20] << 24) | (data[21] << 16) | (data[22] << 8) | data[23];
            return width > 0 && height > 0;
        }

        // GIF: "GIF87a" / "GIF89a" (width at 6..8, height at 8..10 little-endian)
        if (data[0] == (byte)'G' && data[1] == (byte)'I' && data[2] == (byte)'F')
        {
            width = data[6] | (data[7] << 8);
            height = data[8] | (data[9] << 8);
            return width > 0 && height > 0;
        }

        // BMP: "BM" (width at 18..22, height at 22..26 little-endian)
        if (data.Length >= 26 && data[0] == (byte)'B' && data[1] == (byte)'M')
        {
            width = data[18] | (data[19] << 8) | (data[20] << 16) | (data[21] << 24);
            var h = data[22] | (data[23] << 8) | (data[24] << 16) | (data[25] << 24);
            height = Math.Abs(h);
            return width > 0 && height > 0;
        }

        // WebP: "RIFF"...."WEBP"
        if (data.Length >= 30
            && data[0] == (byte)'R' && data[1] == (byte)'I' && data[2] == (byte)'F' && data[3] == (byte)'F'
            && data[8] == (byte)'W' && data[9] == (byte)'E' && data[10] == (byte)'B' && data[11] == (byte)'P')
        {
            // VP8X extended header
            if (data[12] == (byte)'V' && data[13] == (byte)'P' && data[14] == (byte)'8' && data[15] == (byte)'X')
            {
                width = 1 + (data[24] | (data[25] << 8) | (data[26] << 16));
                height = 1 + (data[27] | (data[28] << 8) | (data[29] << 16));
                return width > 0 && height > 0;
            }
            // VP8L lossless
            if (data[12] == (byte)'V' && data[13] == (byte)'P' && data[14] == (byte)'8' && data[15] == (byte)'L' && data[20] == 0x2F)
            {
                uint bits = (uint)(data[21] | (data[22] << 8) | (data[23] << 16) | (data[24] << 24));
                width = (int)(bits & 0x3FFF) + 1;
                height = (int)((bits >> 14) & 0x3FFF) + 1;
                return width > 0 && height > 0;
            }
            // VP8 lossy
            if (data[12] == (byte)'V' && data[13] == (byte)'P' && data[14] == (byte)'8' && data[15] == (byte)' '
                && data[23] == 0x9D && data[24] == 0x01 && data[25] == 0x2A)
            {
                width = (data[26] | (data[27] << 8)) & 0x3FFF;
                height = (data[28] | (data[29] << 8)) & 0x3FFF;
                return width > 0 && height > 0;
            }
        }

        // JPEG: SOI (FF D8) followed by marker segments until SOF0..SOF3/SOF5..SOF7/SOF9..SOF11/SOF13..SOF15
        if (data[0] == 0xFF && data[1] == 0xD8)
        {
            int pos = 2;
            while (pos + 4 < data.Length)
            {
                while (pos < data.Length && data[pos] != 0xFF)
                    pos++;
                while (pos < data.Length && data[pos] == 0xFF)
                    pos++;
                if (pos >= data.Length)
                    break;

                byte marker = data[pos++];
                if (marker == 0xD9 || marker == 0xDA) // EOI / SOS
                    break;
                if (marker is 0x01 or (>= 0xD0 and <= 0xD7)) // standalone markers
                    continue;
                if (pos + 2 > data.Length)
                    break;

                int segmentLen = (data[pos] << 8) | data[pos + 1];
                if (segmentLen < 2 || pos + segmentLen > data.Length)
                    break;

                bool isSof = marker is (>= 0xC0 and <= 0xC3) or (>= 0xC5 and <= 0xC7)
                    or (>= 0xC9 and <= 0xCB) or (>= 0xCD and <= 0xCF);
                if (isSof && segmentLen >= 7)
                {
                    height = (data[pos + 3] << 8) | data[pos + 4];
                    width = (data[pos + 5] << 8) | data[pos + 6];
                    return width > 0 && height > 0;
                }

                pos += segmentLen;
            }
        }

        return false;
    }
}
