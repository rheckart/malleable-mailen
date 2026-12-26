using System;
using System.Buffers.Binary;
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

    sealed record CacheEntry(EmailImageLoadResult Result, int ByteSize);

    readonly HttpClient httpClient;
    readonly bool ownsClient;
    readonly ConcurrentDictionary<string, CacheEntry> cache = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, Task<EmailImageLoadResult>> inFlight = new(StringComparer.Ordinal);
    readonly Queue<string> evictionQueue = new();
    readonly Lock evictionLock = new();
    long totalCachedBytes;

    public EmailImageLoader()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        };
        httpClient = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(10),
            MaxResponseContentBufferSize = MaxImageBytes
        };
        httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Mailien/1.0 (+https://mailien.local)");
        ownsClient = true;
    }

    public EmailImageLoader(HttpClient httpClient, bool ownsClient = false)
    {
        this.httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        this.ownsClient = ownsClient;
    }

    public EmailImageLoadResult TryGet(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return new EmailImageLoadResult(true, false, null, "Empty image URL.");

        return cache.TryGetValue(url, out var entry) ? entry.Result : new EmailImageLoadResult(false, false, null, null);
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

        if (cache.TryGetValue(url, out var cached))
            return cached.Result;

        var task = inFlight.GetOrAdd(url, u => FetchAndCacheAsync(u, uri, ct));
        try
        {
            return await task.ConfigureAwait(false);
        }
        finally
        {
            _ = inFlight.TryRemove(new KeyValuePair<string, Task<EmailImageLoadResult>>(url, task));
        }
    }

    async Task<EmailImageLoadResult> FetchAndCacheAsync(string keyUrl, Uri uri, CancellationToken ct)
    {
        try
        {
            using var response = await httpClient.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var failed = new EmailImageLoadResult(true, false, null, $"HTTP {(int)response.StatusCode}");
                StoreCache(keyUrl, failed, 0);
                return failed;
            }

            string? mediaType = response.Content.Headers.ContentType?.MediaType;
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
            byte[]? bytes = await ReadBoundedAsync(stream, MaxImageBytes, ct).ConfigureAwait(false);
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

            string hash = Convert.ToHexString(SHA256.HashData(bytes));
            var source = ImageSource.FromBytes(bytes, $"remote-img-{hash}");
            _ = TryReadImageDimensions(bytes, out int naturalWidth, out int naturalHeight);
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

    static async Task<byte[]?> ReadBoundedAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        byte[] buffer = new byte[16 * 1024];
        int total = 0;

        while (true)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
            if (read == 0)
                break;

            total += read;
            if (total > maxBytes)
                return null;

            ms.Write(buffer, 0, read);
        }

        return ms.ToArray();
    }

    void StoreCache(string url, EmailImageLoadResult result, int byteSize)
    {
        lock (evictionLock)
        {
            if (cache.TryGetValue(url, out var existing))
            {
                totalCachedBytes -= existing.ByteSize;
                cache[url] = new CacheEntry(result, byteSize);
                totalCachedBytes += byteSize;
                return;
            }

            cache[url] = new CacheEntry(result, byteSize);
            evictionQueue.Enqueue(url);
            totalCachedBytes += byteSize;

            while (evictionQueue.Count > MaxCacheEntries || totalCachedBytes > MaxCacheTotalBytes)
            {
                string oldestKey = evictionQueue.Dequeue();
                if (cache.TryRemove(oldestKey, out var removed))
                    totalCachedBytes -= removed.ByteSize;
            }
        }
    }

    public void Dispose()
    {
        if (ownsClient)
            httpClient.Dispose();
    }

    internal static bool TryReadImageDimensions(ReadOnlySpan<byte> data, out int width, out int height)
    {
        (width, height) = data switch
        {
            [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, ..] when data.Length >= 24 => ReadPngDimensions(data),
            [(byte)'G', (byte)'I', (byte)'F', ..] when data.Length >= 10 => ReadGifDimensions(data),
            [(byte)'B', (byte)'M', ..] when data.Length >= 26 => ReadBmpDimensions(data),
            [(byte)'R', (byte)'I', (byte)'F', (byte)'F', _, _, _, _, (byte)'W', (byte)'E', (byte)'B', (byte)'P', ..] when data.Length >= 30 => ReadWebpDimensions(data),
            [0xFF, 0xD8, ..] when data.Length >= 10 => ReadJpegDimensions(data),
            _ => (0, 0)
        };

        return width > 0 && height > 0;
    }

    static (int Width, int Height) ReadPngDimensions(ReadOnlySpan<byte> data) =>
        (BinaryPrimitives.ReadInt32BigEndian(data[16..20]), BinaryPrimitives.ReadInt32BigEndian(data[20..24]));

    static (int Width, int Height) ReadGifDimensions(ReadOnlySpan<byte> data) =>
        (BinaryPrimitives.ReadUInt16LittleEndian(data[6..8]), BinaryPrimitives.ReadUInt16LittleEndian(data[8..10]));

    static (int Width, int Height) ReadBmpDimensions(ReadOnlySpan<byte> data)
    {
        int w = BinaryPrimitives.ReadInt32LittleEndian(data[18..22]);
        int rawHeight = BinaryPrimitives.ReadInt32LittleEndian(data[22..26]);
        return rawHeight == int.MinValue ? (0, 0) : (w, Math.Abs(rawHeight));
    }

    static (int Width, int Height) ReadWebpDimensions(ReadOnlySpan<byte> data) =>
        data[12..16] switch
        {
            [(byte)'V', (byte)'P', (byte)'8', (byte)'X'] =>
                (1 + (data[24] | (data[25] << 8) | (data[26] << 16)),
                 1 + (data[27] | (data[28] << 8) | (data[29] << 16))),
            [(byte)'V', (byte)'P', (byte)'8', (byte)'L'] when data[20] == 0x2F =>
                DecodeVp8lDimensions(BinaryPrimitives.ReadUInt32LittleEndian(data[21..25])),
            [(byte)'V', (byte)'P', (byte)'8', (byte)' '] when data[23..26] is [0x9D, 0x01, 0x2A] =>
                (BinaryPrimitives.ReadUInt16LittleEndian(data[26..28]) & 0x3FFF,
                 BinaryPrimitives.ReadUInt16LittleEndian(data[28..30]) & 0x3FFF),
            _ => (0, 0)
        };

    static (int Width, int Height) DecodeVp8lDimensions(uint bits) =>
        ((int)(bits & 0x3FFF) + 1, (int)((bits >> 14) & 0x3FFF) + 1);

    static (int Width, int Height) ReadJpegDimensions(ReadOnlySpan<byte> data)
    {
        int pos = 2;
        while (pos + 4 < data.Length && TryAdvanceToNextJpegMarker(data, ref pos, out byte marker))
        {
            if (marker is 0xD9 or 0xDA) // EOI / SOS
                break;
            if (IsJpegStandaloneMarker(marker))
                continue;
            if (pos + 2 > data.Length)
                break;

            int segmentLen = BinaryPrimitives.ReadUInt16BigEndian(data[pos..(pos + 2)]);
            if (segmentLen < 2 || pos + segmentLen > data.Length)
                break;

            if (IsJpegSofMarker(marker) && segmentLen >= 7)
            {
                int h = BinaryPrimitives.ReadUInt16BigEndian(data[(pos + 3)..(pos + 5)]);
                int w = BinaryPrimitives.ReadUInt16BigEndian(data[(pos + 5)..(pos + 7)]);
                return (w, h);
            }

            pos += segmentLen;
        }

        return (0, 0);
    }

    static bool TryAdvanceToNextJpegMarker(ReadOnlySpan<byte> data, ref int pos, out byte marker)
    {
        marker = 0;
        while (pos < data.Length && data[pos] != 0xFF)
            pos++;
        while (pos < data.Length && data[pos] == 0xFF)
            pos++;
        if (pos >= data.Length)
            return false;
        marker = data[pos++];
        return true;
    }

    static bool IsJpegStandaloneMarker(byte marker) => marker is 0x01 or (>= 0xD0 and <= 0xD7);

    static bool IsJpegSofMarker(byte marker) =>
        marker is (>= 0xC0 and <= 0xC3) or (>= 0xC5 and <= 0xC7) or (>= 0xC9 and <= 0xCB) or (>= 0xCD and <= 0xCF);
}
