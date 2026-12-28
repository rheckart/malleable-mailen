using System.Net;
using System.Security.Cryptography;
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
    int MaxDecompressedBytes = CloudCrypto.DefaultMaxDecompressedBytes,
    Func<byte[], byte[]>? DeriveMasterKeyForSalt = null);

public sealed class CloudSyncClient : ICloudSyncClient
{
    const int MaxDeltaCipherBytes = 256 * 1024;
    const string DecryptFailureMessage =
        "Failed to decrypt cloud vault — verify that your E2EE vault passphrase matches the one originally used for this account.";

    readonly HttpClient http;
    readonly CloudSyncOptions options;
    readonly string syncPath;
    byte[] currentMasterKey;
    byte[] currentKdfSalt;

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

        http = httpClient;
        this.options = options;
        this.syncPath = string.IsNullOrWhiteSpace(syncPath) ? "/v1/sync" : syncPath.TrimEnd('/');
        currentMasterKey = (byte[])options.MasterKey.Clone();
        currentKdfSalt = (byte[])options.KdfSalt.Clone();
    }

    public byte[] GetActiveKdfSalt() => (byte[])currentKdfSalt.Clone();

    public void ZeroKeys() => CryptographicOperations.ZeroMemory(currentMasterKey);

    public async Task<CloudSyncResult> PullAsync(
        long sinceSeq = 0,
        bool includeSnapshot = false,
        CancellationToken ct = default)
    {
        if (sinceSeq < 0)
            throw new ArgumentOutOfRangeException(nameof(sinceSeq), "sinceSeq must be non-negative.");

        string url = $"{syncPath}?since_seq={sinceSeq}&include_snapshot={(includeSnapshot ? "true" : "false")}";
        using var response = await http.GetAsync(url, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            string err = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return new CloudSyncResult(false, false, 0, false, null, FormatHttpError("GET", syncPath, (int)response.StatusCode, err));
        }

        byte[] body = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        var wire = JsonSerializer.Deserialize(body, CryptoJsonContext.Default.GetSyncWireResponse);
        if (wire is null)
            return new CloudSyncResult(false, false, 0, false, null, "Invalid JSON response from sync server.");

        TryAdoptServerSalt(wire.KdfSaltB64);

        SyncableStateSnapshot? merged;
        try
        {
            merged = DecryptAndMerge(wire.Snapshot, wire.Deltas, initial: null);
        }
        catch (CryptographicException)
        {
            return new CloudSyncResult(false, false, wire.LatestSeq, false, null, DecryptFailureMessage);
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
            ScamBlockedEntries = [.. snapshot.ScamBlockedEntries.Select(b => b with { RemoteRuleId = null })]
        };

        long currentBaseSeq = baseSeq;
        string currentKind = (forceSnapshot || baseSeq == 0) ? "snapshot" : "delta";
        int maxAttempts = Math.Max(0, options.MaxConflictRetries) + 1;

        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            var (nonce, ctBytes) = CloudCrypto.EncryptSyncPayload(
                currentMasterKey,
                working,
                options.UserId,
                options.SchemaVersion,
                options.KeyVersion,
                currentKind);

            if (currentKind == "delta" && ctBytes.Length > MaxDeltaCipherBytes)
            {
                currentKind = "snapshot";
                (nonce, ctBytes) = CloudCrypto.EncryptSyncPayload(
                    currentMasterKey,
                    working,
                    options.UserId,
                    options.SchemaVersion,
                    options.KeyVersion,
                    currentKind);
            }

            var reqDto = new PushSyncWireRequest(
                currentKind,
                currentBaseSeq,
                options.SchemaVersion,
                options.KeyVersion,
                Convert.ToBase64String(currentKdfSalt),
                CloudCrypto.SyncAlgorithm,
                Convert.ToBase64String(nonce),
                Convert.ToBase64String(ctBytes),
                options.DeviceId.ToString());

            using var content = JsonContent.Create(reqDto, CryptoJsonContext.Default.PushSyncWireRequest);
            using var response = await http.PostAsync(syncPath, content, ct).ConfigureAwait(false);

            if (response.IsSuccessStatusCode)
            {
                byte[] okBytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                var okDto = JsonSerializer.Deserialize(okBytes, CryptoJsonContext.Default.PushSyncWireResponse);
                if (okDto is null)
                    return new CloudSyncResult(false, false, currentBaseSeq, false, null, "Invalid JSON response from sync push.");

                return okDto.NeedsCompaction && currentKind == "delta"
                    ? await PushAsync(working, okDto.NewSeq, forceSnapshot: true, ct).ConfigureAwait(false)
                    : new CloudSyncResult(true, false, okDto.NewSeq, okDto.NeedsCompaction, working);
            }

            if (response.StatusCode == HttpStatusCode.Conflict)
            {
                byte[] conflictBytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                var conflictDto = JsonSerializer.Deserialize(conflictBytes, CryptoJsonContext.Default.SyncConflictWireResponse);
                if (conflictDto is null)
                    return new CloudSyncResult(false, true, currentBaseSeq, false, working, "Invalid 409 conflict payload.");

                TryAdoptServerSalt(conflictDto.KdfSaltB64);

                try
                {
                    working = DecryptAndMerge(conflictDto.Snapshot, conflictDto.Deltas, working) ?? working;
                }
                catch (CryptographicException)
                {
                    return new CloudSyncResult(false, true, conflictDto.LatestSeq, false, working, DecryptFailureMessage);
                }
                catch (Exception ex)
                {
                    return new CloudSyncResult(false, true, conflictDto.LatestSeq, false, working, ex.Message);
                }

                currentBaseSeq = conflictDto.LatestSeq;
                continue;
            }

            string err = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return new CloudSyncResult(false, false, currentBaseSeq, false, null, FormatHttpError("POST", syncPath, (int)response.StatusCode, err));
        }

        return new CloudSyncResult(false, true, currentBaseSeq, false, working, "Sync conflict retry limit exceeded.");
    }

    public async Task DeleteVaultAsync(CancellationToken ct = default)
    {
        using var response = await http.DeleteAsync(syncPath, ct).ConfigureAwait(false);
        _ = response.EnsureSuccessStatusCode();
    }

    static string FormatHttpError(string method, string path, int statusCode, string rawBody)
    {
        if (!string.IsNullOrWhiteSpace(rawBody))
        {
            try
            {
                using var doc = JsonDocument.Parse(rawBody);
                if (doc.RootElement.TryGetProperty("error", out var errObj) &&
                    errObj.ValueKind == JsonValueKind.Object &&
                    errObj.TryGetProperty("message", out var msgProp) &&
                    msgProp.ValueKind == JsonValueKind.String)
                {
                    string? msg = msgProp.GetString();
                    if (!string.IsNullOrWhiteSpace(msg))
                        return $"{method} {path} failed ({statusCode}): {msg}";
                }
            }
            catch (JsonException)
            {
                // Fall back to trimmed raw body below.
            }

            return $"{method} {path} failed ({statusCode}): {rawBody.Trim()}";
        }

        return $"{method} {path} failed ({statusCode}).";
    }

    void TryAdoptServerSalt(string? kdfSaltB64)
    {
        if (options.DeriveMasterKeyForSalt is null || string.IsNullOrWhiteSpace(kdfSaltB64))
            return;

        byte[] serverSalt;
        try
        {
            serverSalt = Convert.FromBase64String(kdfSaltB64.Trim());
        }
        catch (FormatException)
        {
            return;
        }

        if (serverSalt.Length != CloudCrypto.SaltBytes || serverSalt.AsSpan().SequenceEqual(currentKdfSalt))
            return;

        byte[] derived = options.DeriveMasterKeyForSalt(serverSalt);
        if (derived.Length != CloudCrypto.MasterKeyBytes)
        {
            CryptographicOperations.ZeroMemory(derived);
            throw new CryptographicException($"Derived master key must be {CloudCrypto.MasterKeyBytes} bytes.");
        }

        CryptographicOperations.ZeroMemory(currentMasterKey);
        currentMasterKey = derived;
        currentKdfSalt = serverSalt;
    }

    SyncableStateSnapshot? DecryptAndMerge(
        SyncSnapshotWireDto? snapshotDto,
        IReadOnlyList<SyncDeltaWireDto>? deltas,
        SyncableStateSnapshot? initial)
    {
        var merged = initial;

        if (snapshotDto is not null)
        {
            byte[] nonce = Convert.FromBase64String(snapshotDto.NonceB64);
            byte[] ciphertext = Convert.FromBase64String(snapshotDto.CiphertextB64);
            var decSnap = CloudCrypto.DecryptSyncPayload(
                currentMasterKey,
                nonce,
                ciphertext,
                options.UserId,
                snapshotDto.SchemaVersion,
                snapshotDto.KeyVersion,
                "snapshot",
                options.MaxDecompressedBytes);
            merged = merged is null ? decSnap : CloudSyncMerger.Merge(merged, decSnap);
        }

        if (deltas is { Count: > 0 })
        {
            foreach (var delta in deltas.OrderBy(d => d.Seq))
            {
                byte[] nonce = Convert.FromBase64String(delta.NonceB64);
                byte[] ciphertext = Convert.FromBase64String(delta.CiphertextB64);
                var decDelta = CloudCrypto.DecryptSyncPayload(
                    currentMasterKey,
                    nonce,
                    ciphertext,
                    options.UserId,
                    delta.SchemaVersion,
                    delta.KeyVersion,
                    "delta",
                    options.MaxDecompressedBytes);
                merged = merged is null ? decDelta : CloudSyncMerger.Merge(merged, decDelta);
            }
        }

        return merged;
    }
}
