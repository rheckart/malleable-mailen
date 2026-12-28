using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Mailien.Crypto;
using Mailien.Data;
using Mailien.Domain.Contracts;
using Mailien.UI.Services;

namespace Mailien.Desktop;

/// <summary>
/// Bridges <see cref="LocalDbStore"/>, <see cref="ISecretStore"/>, <see cref="WorkspaceStateService"/>,
/// and <see cref="CloudSyncClient"/> for end-to-end encrypted workspace and preference sync.
/// </summary>
public sealed class DesktopCloudSyncService(
    LocalDbStore store,
    ISecretStore secrets,
    WorkspaceStateService workspaceState,
    KdfParams? kdfParams = null)
{
    public const string SecretPassphrase = "cloud_sync:passphrase";
    public const string SecretAuthToken = "cloud_sync:auth_token";
    public const string SecretUserId = "cloud_sync:user_id";
    public const string SecretKdfSalt = "cloud_sync:kdf_salt";

    public const string KeyServerUrl = "cloud.server_url";
    public const string KeyDeviceId = "cloud.device_id";
    public const string KeyLastSeq = "cloud.last_seq";
    public const string KeyLastSyncedAt = "cloud.last_synced_at";

    readonly LocalDbStore store = store ?? throw new ArgumentNullException(nameof(store));
    readonly ISecretStore secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
    readonly WorkspaceStateService workspaceState = workspaceState ?? throw new ArgumentNullException(nameof(workspaceState));
    readonly KdfParams kdfParams = kdfParams ?? KdfParams.Default;

    public async Task<UiCloudSyncStatus> GetStatusAsync(CancellationToken ct = default)
    {
        await this.store.InitializeAsync(ct).ConfigureAwait(false);
        var (serverUrl, lastSeq, lastSyncedAt) = await ReadMetadataAsync(ct).ConfigureAwait(false);
        string? passphrase = await this.secrets.GetAsync(SecretPassphrase, ct).ConfigureAwait(false);
        string? userId = await this.secrets.GetAsync(SecretUserId, ct).ConfigureAwait(false);
        bool configured = !string.IsNullOrWhiteSpace(passphrase) && !string.IsNullOrWhiteSpace(userId);
        return await BuildStatusAsync(configured, serverUrl, lastSeq, lastSyncedAt, message: null, ok: true, ct)
            .ConfigureAwait(false);
    }

    public async Task<UiCloudSyncStatus> SyncNowAsync(
        string? passphrase = null,
        string? authToken = null,
        string? userId = null,
        HttpClient? httpClientOverride = null,
        CancellationToken ct = default)
    {
        await this.store.InitializeAsync(ct).ConfigureAwait(false);
        await this.workspaceState.FlushPersistenceAsync(ct).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(passphrase))
            await this.secrets.SetAsync(SecretPassphrase, passphrase.Trim(), ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(authToken))
            await this.secrets.SetAsync(SecretAuthToken, authToken.Trim(), ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(userId))
            await this.secrets.SetAsync(SecretUserId, userId.Trim(), ct).ConfigureAwait(false);

        var (serverUrl, lastSeq, lastSyncedAt) = await ReadMetadataAsync(ct).ConfigureAwait(false);
        string? effectivePassphrase = await this.secrets.GetAsync(SecretPassphrase, ct).ConfigureAwait(false);
        string? effectiveAuthToken = await this.secrets.GetAsync(SecretAuthToken, ct).ConfigureAwait(false);
        string? effectiveUserId = await this.secrets.GetAsync(SecretUserId, ct).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(effectivePassphrase) || string.IsNullOrWhiteSpace(effectiveUserId))
        {
            return await BuildStatusAsync(
                configured: false,
                serverUrl,
                lastSeq,
                lastSyncedAt,
                message: "Cloud sync requires both a user ID and passphrase.",
                ok: false,
                ct).ConfigureAwait(false);
        }

        if (!Uri.TryCreate(serverUrl, UriKind.Absolute, out var serverUri))
        {
            return await BuildStatusAsync(
                configured: true,
                serverUrl,
                lastSeq,
                lastSyncedAt,
                message: $"Invalid cloud sync server URL: '{serverUrl}'.",
                ok: false,
                ct).ConfigureAwait(false);
        }

        var deviceId = await EnsureDeviceIdAsync(ct).ConfigureAwait(false);
        byte[] kdfSalt = await EnsureKdfSaltAsync(ct).ConfigureAwait(false);
        byte[] masterKey = CloudCrypto.DeriveMasterKey(effectivePassphrase, kdfSalt, this.kdfParams);

        HttpClient? ownedHttp = null;
        try
        {
            HttpClient http;
            if (httpClientOverride is not null)
            {
                http = httpClientOverride;
            }
            else
            {
                ownedHttp = new HttpClient { BaseAddress = serverUri };
                if (!string.IsNullOrWhiteSpace(effectiveAuthToken))
                {
                    ownedHttp.DefaultRequestHeaders.Authorization =
                        new AuthenticationHeaderValue("Bearer", effectiveAuthToken);
                }
                http = ownedHttp;
            }

            if (httpClientOverride is not null)
            {
                http.BaseAddress ??= serverUri;
                if (http.DefaultRequestHeaders.Authorization is null && !string.IsNullOrWhiteSpace(effectiveAuthToken))
                {
                    http.DefaultRequestHeaders.Authorization =
                        new AuthenticationHeaderValue("Bearer", effectiveAuthToken);
                }
            }

            var client = new CloudSyncClient(
                http,
                new CloudSyncOptions(effectiveUserId, deviceId, masterKey, kdfSalt));

            var pull = await client.PullAsync(sinceSeq: lastSeq, includeSnapshot: lastSeq == 0, ct).ConfigureAwait(false);
            if (!pull.Ok)
            {
                return await BuildStatusAsync(
                    configured: true,
                    serverUrl,
                    lastSeq,
                    lastSyncedAt,
                    message: pull.Error ?? "Cloud sync pull failed.",
                    ok: false,
                    ct).ConfigureAwait(false);
            }

            long latestSeq = Math.Max(lastSeq, pull.LatestSeq);
            if (pull.MergedSnapshot is not null)
            {
                await this.store.MergeSyncableStateAsync(pull.MergedSnapshot, ct).ConfigureAwait(false);
                await this.workspaceState.LoadPersistedRevisionsAsync(ct).ConfigureAwait(false);
            }

            if (latestSeq > lastSeq)
                await this.store.SetSettingAsync(KeyLastSeq, latestSeq.ToString(CultureInfo.InvariantCulture), ct).ConfigureAwait(false);

            await this.workspaceState.EnsureLocalCustomPacksPersistedAsync(ct).ConfigureAwait(false);
            var localSnapshot = await this.store.ExportSyncableStateAsync(ct: ct).ConfigureAwait(false);
            var push = await client.PushAsync(localSnapshot, baseSeq: latestSeq, ct: ct).ConfigureAwait(false);
            if (!push.Ok)
            {
                if (push.Conflict && push.MergedSnapshot is not null)
                {
                    await this.store.MergeSyncableStateAsync(push.MergedSnapshot, ct).ConfigureAwait(false);
                    await this.workspaceState.LoadPersistedRevisionsAsync(ct).ConfigureAwait(false);
                }

                return await BuildStatusAsync(
                    configured: true,
                    serverUrl,
                    latestSeq,
                    lastSyncedAt,
                    message: push.Error ?? "Cloud sync push failed.",
                    ok: false,
                    ct).ConfigureAwait(false);
            }

            if (push.MergedSnapshot is not null)
            {
                await this.store.MergeSyncableStateAsync(push.MergedSnapshot, ct).ConfigureAwait(false);
                await this.workspaceState.LoadPersistedRevisionsAsync(ct).ConfigureAwait(false);
            }

            latestSeq = Math.Max(latestSeq, push.LatestSeq);
            var syncedAt = DateTimeOffset.UtcNow;
            await this.store.SetSettingAsync(KeyLastSeq, latestSeq.ToString(CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
            await this.store.SetSettingAsync(KeyLastSyncedAt, syncedAt.ToString("O", CultureInfo.InvariantCulture), ct).ConfigureAwait(false);

            return await BuildStatusAsync(
                configured: true,
                serverUrl,
                latestSeq,
                syncedAt,
                message: $"Synced (seq {latestSeq}).",
                ok: true,
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return await BuildStatusAsync(
                configured: true,
                serverUrl,
                lastSeq,
                lastSyncedAt,
                message: $"Cloud sync failed: {ex.Message}",
                ok: false,
                ct).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(masterKey);
            ownedHttp?.Dispose();
        }
    }

    async Task<(string ServerUrl, long LastSeq, DateTimeOffset? LastSyncedAt)> ReadMetadataAsync(CancellationToken ct)
    {
        string? serverUrl = await this.store.GetSettingAsync(KeyServerUrl, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(serverUrl))
            serverUrl = UiCloudSettings.DefaultServerUrl;

        string? lastSeqRaw = await this.store.GetSettingAsync(KeyLastSeq, ct).ConfigureAwait(false);
        long lastSeq = long.TryParse(lastSeqRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedSeq) && parsedSeq >= 0
            ? parsedSeq
            : 0L;

        string? lastSyncedRaw = await this.store.GetSettingAsync(KeyLastSyncedAt, ct).ConfigureAwait(false);
        DateTimeOffset? lastSyncedAt = DateTimeOffset.TryParse(
            lastSyncedRaw,
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind,
            out var parsedTs)
            ? parsedTs
            : null;

        return (serverUrl.Trim(), lastSeq, lastSyncedAt);
    }

    async Task<Guid> EnsureDeviceIdAsync(CancellationToken ct)
    {
        string? raw = await this.store.GetSettingAsync(KeyDeviceId, ct).ConfigureAwait(false);
        if (Guid.TryParse(raw, out var existing) && existing != Guid.Empty)
            return existing;

        var created = Guid.NewGuid();
        await this.store.SetSettingAsync(KeyDeviceId, created.ToString("D"), ct).ConfigureAwait(false);
        return created;
    }

    async Task<byte[]> EnsureKdfSaltAsync(CancellationToken ct)
    {
        string? raw = await this.secrets.GetAsync(SecretKdfSalt, ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(raw))
        {
            try
            {
                byte[] decoded = Convert.FromBase64String(raw);
                if (decoded.Length == CloudCrypto.SaltBytes)
                    return decoded;
            }
            catch (FormatException)
            {
                // Regenerate below if corrupted.
            }
        }

        byte[] generated = CloudCrypto.GenerateSalt();
        await this.secrets.SetAsync(SecretKdfSalt, Convert.ToBase64String(generated), ct).ConfigureAwait(false);
        return generated;
    }

    async Task<UiCloudSyncStatus> BuildStatusAsync(
        bool configured,
        string serverUrl,
        long lastSeq,
        DateTimeOffset? lastSyncedAt,
        string? message,
        bool ok,
        CancellationToken ct)
    {
        var revisions = await this.store.ListSpecRevisionsAsync(limit: 1000, ct).ConfigureAwait(false);
        return new UiCloudSyncStatus(
            Configured: configured,
            ServerUrl: serverUrl,
            LastSeq: lastSeq,
            LastSyncedAt: lastSyncedAt,
            SpecRevisionCount: revisions.Count,
            ActiveSpecName: this.workspaceState.ActiveSpec.Metadata.Name,
            Message: message,
            Ok: ok);
    }
}
