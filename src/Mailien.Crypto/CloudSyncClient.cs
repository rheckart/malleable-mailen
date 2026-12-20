using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Mailien.Domain;
using Mailien.Domain.Contracts;

namespace Mailien.Crypto;

public sealed record CloudSyncOptions(
    string UserId,
    Guid DeviceId,
    byte[] MasterKey,
    byte[] KdfSalt,
    short KeyVersion = 1,
    short SchemaVersion = SyncableStateSnapshot.SchemaVersionV2,
    int MaxConflictRetries = 3,
    int MaxDecompressedBytes = CloudCrypto.DefaultMaxDecompressedBytes);

public sealed class CloudSyncClient : ICloudSyncClient
{
    private readonly HttpClient _http;
    private readonly CloudSyncOptions _options;
    private readonly string _syncPath;

    public CloudSyncClient(HttpClient httpClient, CloudSyncOptions options, string syncPath = "/v1/sync")
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.UserId))
            throw new ArgumentException("UserId cannot be empty.", nameof(options));
        if (options.MasterKey.Length != CloudCrypto.MasterKeyBytes)
            throw new ArgumentException($"MasterKey must be {CloudCrypto.MasterKeyBytes} bytes.", nameof(options));
        if (options.KdfSalt.Length != CloudCrypto.SaltBytes)
            throw new ArgumentException($"KdfSalt must be {CloudCrypto.SaltBytes} bytes.", nameof(options));

        _http = httpClient;
        _options = options;
        _syncPath = string.IsNullOrWhiteSpace(syncPath) ? "/v1/sync" : syncPath.TrimEnd('/');
    }

    public async Task<CloudSyncResult> PullAsync(
        long sinceSeq = 0,
        bool includeSnapshot = false,
        CancellationToken ct = default)
    {
        if (sinceSeq < 0)
            throw new ArgumentOutOfRangeException(nameof(sinceSeq), "sinceSeq must be non-negative.");

        var url = $"{_syncPath}?since_seq={sinceSeq}&include_snapshot={(includeSnapshot ? "true" : "false")}";
        using var response = await _http.GetAsync(url, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var err = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return new CloudSyncResult(false, false, 0, false, null, $"GET {_syncPath} failed ({(int)response.StatusCode}): {err}");
        }

        var body = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        var wire = JsonSerializer.Deserialize(body, CryptoJsonContext.Default.GetSyncWireResponse);
        if (wire is null)
            return new CloudSyncResult(false, false, 0, false, null, "Invalid JSON response from sync server.");

        SyncableStateSnapshot? merged;
        try
        {
            merged = DecryptAndMerge(wire.Snapshot, wire.Deltas, initial: null);
        }
        catch (Exception ex)
        {
            return new CloudSyncResult(false, false, wire.LatestSeq, false, null, ex.Message);
        }

        return new CloudSyncResult(true, false, wire.LatestSeq, false, merged);
    }

    public async Task<CloudSyncResult> PushAsync(
        SyncableStateSnapshot snapshot,
        long baseSeq,
        bool forceSnapshot = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (baseSeq < 0)
            throw new ArgumentOutOfRangeException(nameof(baseSeq), "baseSeq must be non-negative.");

        var working = snapshot with
        {
            Preferences = SyncableStateSnapshot.FilterSafePreferences(snapshot.Preferences),
            ScamBlockedEntries = snapshot.ScamBlockedEntries.Select(b => b with { RemoteRuleId = null }).ToArray()
        };

        var currentBaseSeq = baseSeq;
        var currentKind = (forceSnapshot || baseSeq == 0) ? "snapshot" : "delta";
        var maxAttempts = Math.Max(0, _options.MaxConflictRetries) + 1;

        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            var (nonce, ctBytes) = CloudCrypto.EncryptSyncPayload(
                _options.MasterKey,
                working,
                _options.UserId,
                _options.SchemaVersion,
                _options.KeyVersion,
                currentKind);

            var reqDto = new PushSyncWireRequest(
                currentKind,
                currentBaseSeq,
                _options.SchemaVersion,
                _options.KeyVersion,
                Convert.ToBase64String(_options.KdfSalt),
                CloudCrypto.SyncAlgorithm,
                Convert.ToBase64String(nonce),
                Convert.ToBase64String(ctBytes),
                _options.DeviceId.ToString());

            using var content = JsonContent.Create(reqDto, CryptoJsonContext.Default.PushSyncWireRequest);
            using var response = await _http.PostAsync(_syncPath, content, ct).ConfigureAwait(false);

            if (response.IsSuccessStatusCode)
            {
                var okBytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                var okDto = JsonSerializer.Deserialize(okBytes, CryptoJsonContext.Default.PushSyncWireResponse);
                if (okDto is null)
                    return new CloudSyncResult(false, false, currentBaseSeq, false, null, "Invalid JSON response from sync push.");

                if (okDto.NeedsCompaction && currentKind == "delta")
                {
                    return await PushAsync(working, okDto.NewSeq, forceSnapshot: true, ct).ConfigureAwait(false);
                }

                return new CloudSyncResult(true, false, okDto.NewSeq, okDto.NeedsCompaction, working);
            }

            if (response.StatusCode == HttpStatusCode.Conflict)
            {
                var conflictBytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                var conflictDto = JsonSerializer.Deserialize(conflictBytes, CryptoJsonContext.Default.SyncConflictWireResponse);
                if (conflictDto is null)
                    return new CloudSyncResult(false, true, currentBaseSeq, false, working, "Invalid 409 conflict payload.");

                try
                {
                    working = DecryptAndMerge(conflictDto.Snapshot, conflictDto.Deltas, working) ?? working;
                }
                catch (Exception ex)
                {
                    return new CloudSyncResult(false, true, conflictDto.LatestSeq, false, working, ex.Message);
                }

                currentBaseSeq = conflictDto.LatestSeq;
                continue;
            }

            var err = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return new CloudSyncResult(false, false, currentBaseSeq, false, null, $"POST {_syncPath} failed ({(int)response.StatusCode}): {err}");
        }

        return new CloudSyncResult(false, true, currentBaseSeq, false, working, "Sync conflict retry limit exceeded.");
    }

    public async Task DeleteVaultAsync(CancellationToken ct = default)
    {
        using var response = await _http.DeleteAsync(_syncPath, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    private SyncableStateSnapshot? DecryptAndMerge(
        SyncSnapshotWireDto? snapshotDto,
        IReadOnlyList<SyncDeltaWireDto>? deltas,
        SyncableStateSnapshot? initial)
    {
        var merged = initial;

        if (snapshotDto is not null)
        {
            var nonce = Convert.FromBase64String(snapshotDto.NonceB64);
            var ciphertext = Convert.FromBase64String(snapshotDto.CiphertextB64);
            var decSnap = CloudCrypto.DecryptSyncPayload(
                _options.MasterKey,
                nonce,
                ciphertext,
                _options.UserId,
                snapshotDto.SchemaVersion,
                snapshotDto.KeyVersion,
                "snapshot",
                _options.MaxDecompressedBytes);
            merged = merged is null ? decSnap : CloudSyncMerger.Merge(merged, decSnap);
        }

        if (deltas is { Count: > 0 })
        {
            foreach (var delta in deltas.OrderBy(d => d.Seq))
            {
                var nonce = Convert.FromBase64String(delta.NonceB64);
                var ciphertext = Convert.FromBase64String(delta.CiphertextB64);
                var decDelta = CloudCrypto.DecryptSyncPayload(
                    _options.MasterKey,
                    nonce,
                    ciphertext,
                    _options.UserId,
                    delta.SchemaVersion,
                    delta.KeyVersion,
                    "delta",
                    _options.MaxDecompressedBytes);
                merged = merged is null ? decDelta : CloudSyncMerger.Merge(merged, decDelta);
            }
        }

        return merged;
    }
}
