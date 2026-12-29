using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mailien.Crypto;
using Mailien.Data;
using Mailien.Domain;
using Mailien.Domain.Contracts;
using Mailien.Providers;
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
    KdfParams? kdfParams = null,
    HttpMessageHandler? httpHandlerOverride = null)
{
    public const string SecretPassphrase = "cloud_sync:passphrase";
    public const string SecretAuthToken = "cloud_sync:auth_token";
    public const string SecretRefreshToken = "cloud_sync:refresh_token";
    public const string SecretUserId = "cloud_sync:user_id";
    public const string SecretUserEmail = "cloud_sync:user_email";
    public const string SecretKdfSalt = "cloud_sync:kdf_salt";

    public const string KeyServerUrl = "cloud.server_url";
    public const string KeyDeviceId = "cloud.device_id";
    public const string KeyLastSeq = "cloud.last_seq";
    public const string KeyLastSyncedAt = "cloud.last_synced_at";
    public const string KeyLastPushedHash = "cloud.last_pushed_hash";

    const string KeyLegacyDeviceId = "mailien_cloud_device_id";
    static readonly TimeSpan JwtRefreshSkew = TimeSpan.FromSeconds(60);

    readonly LocalDbStore store = store ?? throw new ArgumentNullException(nameof(store));
    readonly ISecretStore secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
    readonly WorkspaceStateService workspaceState = workspaceState ?? throw new ArgumentNullException(nameof(workspaceState));
    readonly KdfParams kdfParams = kdfParams ?? KdfParams.Default;
    readonly HttpMessageHandler? httpHandlerOverride = httpHandlerOverride;

    readonly Lock syncGate = new();
    Task syncChain = Task.CompletedTask;

    public async Task<UiCloudSyncStatus> GetStatusAsync(CancellationToken ct = default)
    {
        await this.store.InitializeAsync(ct).ConfigureAwait(false);
        var (serverUrl, lastSeq, lastSyncedAt) = await ReadMetadataAsync(ct).ConfigureAwait(false);
        string? passphrase = await this.secrets.GetAsync(SecretPassphrase, ct).ConfigureAwait(false);
        string? userId = await this.secrets.GetAsync(SecretUserId, ct).ConfigureAwait(false);
        string? authToken = await this.secrets.GetAsync(SecretAuthToken, ct).ConfigureAwait(false);
        string? refreshToken = await this.secrets.GetAsync(SecretRefreshToken, ct).ConfigureAwait(false);
        string? email = await this.secrets.GetAsync(SecretUserEmail, ct).ConfigureAwait(false);

        bool hasPassphrase = !string.IsNullOrWhiteSpace(passphrase);
        bool signedIn = !string.IsNullOrWhiteSpace(userId) && (!string.IsNullOrWhiteSpace(authToken) || !string.IsNullOrWhiteSpace(refreshToken));
        bool configured = hasPassphrase && !string.IsNullOrWhiteSpace(userId);

        return await BuildStatusAsync(
            configured,
            serverUrl,
            lastSeq,
            lastSyncedAt,
            message: null,
            ok: true,
            signedIn: signedIn,
            accountEmail: NullIfBlank(email),
            hasPassphrase: hasPassphrase,
            ct).ConfigureAwait(false);
    }

    public Task<UiCloudAuthStartResult> StartSignInAsync(
        string email,
        string? serverUrl = null,
        HttpClient? httpClientOverride = null,
        CancellationToken ct = default) =>
        RunSerializedAsync(async () =>
        {
            await this.store.InitializeAsync(ct).ConfigureAwait(false);
            string trimmedEmail = (email ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(trimmedEmail) || !trimmedEmail.Contains('@', StringComparison.Ordinal))
                return new UiCloudAuthStartResult(false, Message: "Please enter a valid email address.");

            if (!string.IsNullOrWhiteSpace(serverUrl))
                await this.store.SetSettingAsync(KeyServerUrl, UiCloudSettings.NormalizeServerUrl(serverUrl), ct).ConfigureAwait(false);

            var (effectiveUrl, _, _) = await ReadMetadataAsync(ct).ConfigureAwait(false);
            if (!Uri.TryCreate(effectiveUrl, UriKind.Absolute, out var serverUri))
                return new UiCloudAuthStartResult(false, Message: $"Invalid cloud sync server URL: '{effectiveUrl}'.");

            var (http, ownedHttp) = CreateHttpClient(serverUri, authToken: null, httpClientOverride);
            try
            {
                using var content = JsonContent.Create(
                    new AuthStartRequest(trimmedEmail),
                    CloudAuthJsonContext.Default.AuthStartRequest);
                using var response = await http.PostAsync("/v1/auth/start", content, ct).ConfigureAwait(false);
                string rawBody = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    return new UiCloudAuthStartResult(false, Message: ParseServerError(rawBody, (int)response.StatusCode));

                var dto = JsonSerializer.Deserialize(rawBody, CloudAuthJsonContext.Default.AuthStartResponse);
                if (dto is null || string.IsNullOrWhiteSpace(dto.ChallengeId))
                    return new UiCloudAuthStartResult(false, Message: "Invalid response from sign-in server.");

                return new UiCloudAuthStartResult(
                    Ok: true,
                    ChallengeId: dto.ChallengeId,
                    ExpiresInSec: dto.ExpiresInSec,
                    Message: $"Verification code sent to {trimmedEmail}.");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new UiCloudAuthStartResult(false, Message: $"Failed to request sign-in code: {ex.Message}");
            }
            finally
            {
                ownedHttp?.Dispose();
            }
        }, ct);

    public Task<UiCloudSyncStatus> VerifySignInAsync(
        string challengeId,
        string code,
        string? passphrase = null,
        string? serverUrl = null,
        HttpClient? httpClientOverride = null,
        CancellationToken ct = default) =>
        RunSerializedAsync(async () =>
        {
            await this.store.InitializeAsync(ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(serverUrl))
                await this.store.SetSettingAsync(KeyServerUrl, UiCloudSettings.NormalizeServerUrl(serverUrl), ct).ConfigureAwait(false);

            var (effectiveUrl, lastSeq, lastSyncedAt) = await ReadMetadataAsync(ct).ConfigureAwait(false);
            string trimmedChallenge = (challengeId ?? string.Empty).Trim();
            string trimmedCode = (code ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(trimmedChallenge) || string.IsNullOrWhiteSpace(trimmedCode))
            {
                return await BuildStatusFromSecretsAsync(effectiveUrl, lastSeq, lastSyncedAt,
                    "Challenge ID and 6-digit verification code are required.", ok: false, ct).ConfigureAwait(false);
            }

            if (!Uri.TryCreate(effectiveUrl, UriKind.Absolute, out var serverUri))
            {
                return await BuildStatusFromSecretsAsync(effectiveUrl, lastSeq, lastSyncedAt,
                    $"Invalid cloud sync server URL: '{effectiveUrl}'.", ok: false, ct).ConfigureAwait(false);
            }

            var deviceId = await EnsureDeviceIdAsync(ct).ConfigureAwait(false);
            string deviceName = string.IsNullOrWhiteSpace(Environment.MachineName) ? "mailien-desktop" : Environment.MachineName;

            var (http, ownedHttp) = CreateHttpClient(serverUri, authToken: null, httpClientOverride);
            try
            {
                using var content = JsonContent.Create(
                    new AuthVerifyRequest(trimmedChallenge, trimmedCode, deviceId.ToString("D"), deviceName),
                    CloudAuthJsonContext.Default.AuthVerifyRequest);
                using var response = await http.PostAsync("/v1/auth/verify", content, ct).ConfigureAwait(false);
                string rawBody = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    return await BuildStatusFromSecretsAsync(effectiveUrl, lastSeq, lastSyncedAt,
                        ParseServerError(rawBody, (int)response.StatusCode), ok: false, ct).ConfigureAwait(false);
                }

                var session = JsonSerializer.Deserialize(rawBody, CloudAuthJsonContext.Default.AuthSessionResponse);
                if (session is null || string.IsNullOrWhiteSpace(session.AccessToken) || string.IsNullOrWhiteSpace(session.User?.Id))
                {
                    return await BuildStatusFromSecretsAsync(effectiveUrl, lastSeq, lastSyncedAt,
                        "Invalid sign-in session response from server.", ok: false, ct).ConfigureAwait(false);
                }

                await this.secrets.SetAsync(SecretAuthToken, session.AccessToken.Trim(), ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(session.RefreshToken))
                    await this.secrets.SetAsync(SecretRefreshToken, session.RefreshToken.Trim(), ct).ConfigureAwait(false);
                await this.secrets.SetAsync(SecretUserId, session.User.Id.Trim(), ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(session.User.Email))
                    await this.secrets.SetAsync(SecretUserEmail, session.User.Email.Trim(), ct).ConfigureAwait(false);

                if (!string.IsNullOrWhiteSpace(passphrase))
                    await this.secrets.SetAsync(SecretPassphrase, passphrase.Trim(), ct).ConfigureAwait(false);

                string? effectivePassphrase = await this.secrets.GetAsync(SecretPassphrase, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(effectivePassphrase))
                {
                    return await SyncNowCoreAsync(
                        passphrase: null,
                        authToken: null,
                        userId: null,
                        httpClientOverride: httpClientOverride,
                        ct: ct).ConfigureAwait(false);
                }

                return await BuildStatusFromSecretsAsync(effectiveUrl, lastSeq, lastSyncedAt,
                    $"Signed in as {session.User.Email}. Enter your E2EE vault passphrase to start syncing.",
                    ok: true,
                    ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return await BuildStatusFromSecretsAsync(effectiveUrl, lastSeq, lastSyncedAt,
                    $"Cloud sign-in failed: {ex.Message}", ok: false, ct).ConfigureAwait(false);
            }
            finally
            {
                ownedHttp?.Dispose();
            }
        }, ct);

    public Task<UiCloudSyncStatus> SignOutAsync(HttpClient? httpClientOverride = null, CancellationToken ct = default) =>
        RunSerializedAsync(async () =>
        {
            await this.store.InitializeAsync(ct).ConfigureAwait(false);
            var (serverUrl, _, _) = await ReadMetadataAsync(ct).ConfigureAwait(false);
            string? authToken = await this.secrets.GetAsync(SecretAuthToken, ct).ConfigureAwait(false);
            string? refreshToken = await this.secrets.GetAsync(SecretRefreshToken, ct).ConfigureAwait(false);

            if (Uri.TryCreate(serverUrl, UriKind.Absolute, out var serverUri) && !string.IsNullOrWhiteSpace(authToken))
            {
                var (http, ownedHttp) = CreateHttpClient(serverUri, authToken, httpClientOverride);
                try
                {
                    using var content = JsonContent.Create(
                        new AuthLogoutRequest(NullIfBlank(refreshToken), AllDevices: false),
                        CloudAuthJsonContext.Default.AuthLogoutRequest);
                    using var _ = await http.PostAsync("/v1/auth/logout", content, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    // Best-effort remote logout; always clear local credentials below.
                }
                finally
                {
                    ownedHttp?.Dispose();
                }
            }

            await this.secrets.DeleteAsync(SecretAuthToken, ct).ConfigureAwait(false);
            await this.secrets.DeleteAsync(SecretRefreshToken, ct).ConfigureAwait(false);
            await this.secrets.DeleteAsync(SecretUserId, ct).ConfigureAwait(false);
            await this.secrets.DeleteAsync(SecretUserEmail, ct).ConfigureAwait(false);
            await this.secrets.DeleteAsync(SecretPassphrase, ct).ConfigureAwait(false);
            await this.secrets.DeleteAsync(SecretKdfSalt, ct).ConfigureAwait(false);

            await this.store.SetSettingAsync(KeyLastSeq, "0", ct).ConfigureAwait(false);
            await this.store.SetSettingAsync(KeyLastSyncedAt, string.Empty, ct).ConfigureAwait(false);
            await this.store.SetSettingAsync(KeyLastPushedHash, string.Empty, ct).ConfigureAwait(false);

            return await BuildStatusAsync(
                configured: false,
                serverUrl,
                lastSeq: 0,
                lastSyncedAt: null,
                message: "Signed out of cloud sync.",
                ok: true,
                signedIn: false,
                accountEmail: null,
                hasPassphrase: false,
                ct).ConfigureAwait(false);
        }, ct);

    public Task<UiCloudSyncStatus> ResetVaultAsync(HttpClient? httpClientOverride = null, CancellationToken ct = default) =>
        RunSerializedAsync(async () =>
        {
            await this.store.InitializeAsync(ct).ConfigureAwait(false);
            var (serverUrl, lastSeq, lastSyncedAt) = await ReadMetadataAsync(ct).ConfigureAwait(false);
            string? authToken = await this.secrets.GetAsync(SecretAuthToken, ct).ConfigureAwait(false);
            string? refreshToken = await this.secrets.GetAsync(SecretRefreshToken, ct).ConfigureAwait(false);

            if (!Uri.TryCreate(serverUrl, UriKind.Absolute, out var serverUri))
            {
                return await BuildStatusFromSecretsAsync(serverUrl, lastSeq, lastSyncedAt,
                    $"Invalid cloud sync server URL: '{serverUrl}'.", ok: false, ct).ConfigureAwait(false);
            }

            if (string.IsNullOrWhiteSpace(authToken) && string.IsNullOrWhiteSpace(refreshToken))
            {
                return await BuildStatusFromSecretsAsync(serverUrl, lastSeq, lastSyncedAt,
                    "Sign in before resetting the cloud vault.", ok: false, ct).ConfigureAwait(false);
            }

            var deviceId = await EnsureDeviceIdAsync(ct).ConfigureAwait(false);
            var (http, ownedHttp) = CreateHttpClient(serverUri, authToken, httpClientOverride);
            try
            {
                bool refreshedThisRun = false;
                if (!string.IsNullOrWhiteSpace(refreshToken) &&
                    (string.IsNullOrWhiteSpace(authToken) || IsJwtExpiringSoon(authToken, JwtRefreshSkew)))
                {
                    var (refreshedOk, newToken, refreshErr) = await TryRefreshAccessTokenAsync(http, refreshToken, deviceId, ct).ConfigureAwait(false);
                    if (!refreshedOk || string.IsNullOrWhiteSpace(newToken))
                    {
                        return await BuildStatusFromSecretsAsync(serverUrl, lastSeq, lastSyncedAt,
                            refreshErr ?? "Session expired. Please sign in again.", ok: false, ct).ConfigureAwait(false);
                    }

                    authToken = newToken;
                    refreshedThisRun = true;
                    http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", authToken);
                }

                using var response = await http.DeleteAsync("/v1/sync", ct).ConfigureAwait(false);
                var activeResponse = response;
                HttpResponseMessage? retryResponse = null;
                try
                {
                    if (activeResponse.StatusCode == HttpStatusCode.Unauthorized &&
                        !refreshedThisRun &&
                        !string.IsNullOrWhiteSpace(refreshToken))
                    {
                        var (refreshedOk, newToken, refreshErr) = await TryRefreshAccessTokenAsync(http, refreshToken, deviceId, ct).ConfigureAwait(false);
                        if (!refreshedOk || string.IsNullOrWhiteSpace(newToken))
                        {
                            return await BuildStatusFromSecretsAsync(serverUrl, lastSeq, lastSyncedAt,
                                refreshErr ?? "Session expired. Please sign in again.", ok: false, ct).ConfigureAwait(false);
                        }

                        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", newToken);
                        retryResponse = await http.DeleteAsync("/v1/sync", ct).ConfigureAwait(false);
                        activeResponse = retryResponse;
                    }

                    if (!activeResponse.IsSuccessStatusCode && activeResponse.StatusCode != HttpStatusCode.NotFound)
                    {
                        string rawErr = await activeResponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                        return await BuildStatusFromSecretsAsync(serverUrl, lastSeq, lastSyncedAt,
                            ParseServerError(rawErr, (int)activeResponse.StatusCode), ok: false, ct).ConfigureAwait(false);
                    }
                }
                finally
                {
                    retryResponse?.Dispose();
                }

                await this.secrets.DeleteAsync(SecretKdfSalt, ct).ConfigureAwait(false);
                await this.store.SetSettingAsync(KeyLastSeq, "0", ct).ConfigureAwait(false);
                await this.store.SetSettingAsync(KeyLastSyncedAt, string.Empty, ct).ConfigureAwait(false);
                await this.store.SetSettingAsync(KeyLastPushedHash, string.Empty, ct).ConfigureAwait(false);

                return await BuildStatusFromSecretsAsync(serverUrl, lastSeq: 0, lastSyncedAt: null,
                    "Cloud vault cleared. Your next sync will upload a fresh encrypted snapshot.",
                    ok: true, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return await BuildStatusFromSecretsAsync(serverUrl, lastSeq, lastSyncedAt,
                    $"Cloud vault reset failed: {ex.Message}", ok: false, ct).ConfigureAwait(false);
            }
            finally
            {
                ownedHttp?.Dispose();
            }
        }, ct);

    public Task<UiCloudSyncStatus> SyncNowAsync(
        string? passphrase = null,
        string? authToken = null,
        string? userId = null,
        HttpClient? httpClientOverride = null,
        CancellationToken ct = default) =>
        RunSerializedAsync(
            () => SyncNowCoreAsync(passphrase, authToken, userId, httpClientOverride, ct),
            ct);

    async Task<UiCloudSyncStatus> SyncNowCoreAsync(
        string? passphrase,
        string? authToken,
        string? userId,
        HttpClient? httpClientOverride,
        CancellationToken ct)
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
        string? effectiveRefreshToken = await this.secrets.GetAsync(SecretRefreshToken, ct).ConfigureAwait(false);
        string? effectiveUserId = await this.secrets.GetAsync(SecretUserId, ct).ConfigureAwait(false);
        string? accountEmail = NullIfBlank(await this.secrets.GetAsync(SecretUserEmail, ct).ConfigureAwait(false));
        bool hasPassphrase = !string.IsNullOrWhiteSpace(effectivePassphrase);
        bool signedIn = !string.IsNullOrWhiteSpace(effectiveUserId) &&
                        (!string.IsNullOrWhiteSpace(effectiveAuthToken) || !string.IsNullOrWhiteSpace(effectiveRefreshToken));

        if (string.IsNullOrWhiteSpace(effectivePassphrase) || string.IsNullOrWhiteSpace(effectiveUserId))
        {
            return await BuildStatusAsync(
                configured: false,
                serverUrl,
                lastSeq,
                lastSyncedAt,
                message: "Cloud sync requires both a user ID and passphrase.",
                ok: false,
                signedIn: signedIn,
                accountEmail: accountEmail,
                hasPassphrase: hasPassphrase,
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
                signedIn: signedIn,
                accountEmail: accountEmail,
                hasPassphrase: true,
                ct).ConfigureAwait(false);
        }

        var deviceId = await EnsureDeviceIdAsync(ct).ConfigureAwait(false);
        byte[]? storedSalt = await TryReadKdfSaltAsync(ct).ConfigureAwait(false);
        byte[] candidateSalt = storedSalt ?? CloudCrypto.GenerateSalt();
        byte[] masterKey = CloudCrypto.DeriveMasterKey(effectivePassphrase, candidateSalt, this.kdfParams);

        var (http, ownedHttp) = CreateHttpClient(serverUri, effectiveAuthToken, httpClientOverride);
        CloudSyncClient? client = null;
        try
        {
            bool refreshedThisRun = false;
            if (!string.IsNullOrWhiteSpace(effectiveRefreshToken) &&
                (string.IsNullOrWhiteSpace(effectiveAuthToken) || IsJwtExpiringSoon(effectiveAuthToken, JwtRefreshSkew)))
            {
                var (refreshedOk, newToken, refreshErr) = await TryRefreshAccessTokenAsync(
                    http, effectiveRefreshToken, deviceId, ct).ConfigureAwait(false);
                if (!refreshedOk || string.IsNullOrWhiteSpace(newToken))
                {
                    return await BuildStatusAsync(
                        configured: true,
                        serverUrl,
                        lastSeq,
                        lastSyncedAt,
                        message: refreshErr ?? "Session expired. Please sign in again.",
                        ok: false,
                        signedIn: signedIn,
                        accountEmail: accountEmail,
                        hasPassphrase: true,
                        ct).ConfigureAwait(false);
                }

                effectiveAuthToken = newToken;
                effectiveRefreshToken = await this.secrets.GetAsync(SecretRefreshToken, ct).ConfigureAwait(false);
                effectiveUserId = await this.secrets.GetAsync(SecretUserId, ct).ConfigureAwait(false) ?? effectiveUserId;
                accountEmail = NullIfBlank(await this.secrets.GetAsync(SecretUserEmail, ct).ConfigureAwait(false)) ?? accountEmail;
                refreshedThisRun = true;
                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", effectiveAuthToken);
            }

            client = new CloudSyncClient(
                http,
                new CloudSyncOptions(
                    effectiveUserId,
                    deviceId,
                    masterKey,
                    candidateSalt,
                    DeriveMasterKeyForSalt: serverSalt => CloudCrypto.DeriveMasterKey(effectivePassphrase, serverSalt, this.kdfParams)));

            var pull = await client.PullAsync(sinceSeq: lastSeq, includeSnapshot: lastSeq == 0, ct).ConfigureAwait(false);
            if (!pull.Ok &&
                IsUnauthorizedError(pull.Error) &&
                !refreshedThisRun &&
                !string.IsNullOrWhiteSpace(effectiveRefreshToken))
            {
                var (refreshedOk, newToken, refreshErr) = await TryRefreshAccessTokenAsync(
                    http, effectiveRefreshToken, deviceId, ct).ConfigureAwait(false);
                if (!refreshedOk || string.IsNullOrWhiteSpace(newToken))
                {
                    return await BuildStatusAsync(
                        configured: true,
                        serverUrl,
                        lastSeq,
                        lastSyncedAt,
                        message: refreshErr ?? "Session expired. Please sign in again.",
                        ok: false,
                        signedIn: signedIn,
                        accountEmail: accountEmail,
                        hasPassphrase: true,
                        ct).ConfigureAwait(false);
                }

                effectiveAuthToken = newToken;
                effectiveRefreshToken = await this.secrets.GetAsync(SecretRefreshToken, ct).ConfigureAwait(false);
                refreshedThisRun = true;
                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", effectiveAuthToken);
                pull = await client.PullAsync(sinceSeq: lastSeq, includeSnapshot: lastSeq == 0, ct).ConfigureAwait(false);
            }

            if (!pull.Ok)
            {
                return await BuildStatusAsync(
                    configured: true,
                    serverUrl,
                    lastSeq,
                    lastSyncedAt,
                    message: pull.Error ?? "Cloud sync pull failed.",
                    ok: false,
                    signedIn: signedIn,
                    accountEmail: accountEmail,
                    hasPassphrase: true,
                    ct).ConfigureAwait(false);
            }

            if (pull.LatestSeq > 0)
            {
                await this.secrets.SetAsync(
                    SecretKdfSalt,
                    Convert.ToBase64String(client.GetActiveKdfSalt()),
                    ct).ConfigureAwait(false);
            }

            string? pulledHash = pull.MergedSnapshot is not null
                ? CloudCrypto.ComputeCanonicalContentHash(pull.MergedSnapshot)
                : null;

            long latestSeq = Math.Max(lastSeq, pull.LatestSeq);
            if (pull.MergedSnapshot is not null)
            {
                await this.store.MergeSyncableStateAsync(pull.MergedSnapshot, ct).ConfigureAwait(false);
                await ApplySyncedAccountSecretsAsync(pull.MergedSnapshot.Accounts, ct).ConfigureAwait(false);
                await this.workspaceState.LoadPersistedRevisionsAsync(ct).ConfigureAwait(false);
            }

            if (latestSeq > lastSeq)
                await this.store.SetSettingAsync(KeyLastSeq, latestSeq.ToString(CultureInfo.InvariantCulture), ct).ConfigureAwait(false);

            await this.workspaceState.EnsureLocalCustomPacksPersistedAsync(ct).ConfigureAwait(false);
            var localSnapshot = await this.store.ExportSyncableStateAsync(ct: ct).ConfigureAwait(false);
            localSnapshot = await EnrichAccountsWithSecretsAsync(localSnapshot, ct).ConfigureAwait(false);
            string localHash = CloudCrypto.ComputeCanonicalContentHash(localSnapshot);
            string? lastPushedHash = await this.store.GetSettingAsync(KeyLastPushedHash, ct).ConfigureAwait(false);

            if (latestSeq > 0 &&
                (string.Equals(localHash, lastPushedHash, StringComparison.Ordinal) ||
                 string.Equals(localHash, pulledHash, StringComparison.Ordinal)))
            {
                var skippedAt = DateTimeOffset.UtcNow;
                await this.store.SetSettingAsync(KeyLastSeq, latestSeq.ToString(CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
                await this.store.SetSettingAsync(KeyLastPushedHash, localHash, ct).ConfigureAwait(false);
                await this.store.SetSettingAsync(KeyLastSyncedAt, skippedAt.ToString("O", CultureInfo.InvariantCulture), ct).ConfigureAwait(false);

                return await BuildStatusAsync(
                    configured: true,
                    serverUrl,
                    latestSeq,
                    skippedAt,
                    message: $"Synced (seq {latestSeq}).",
                    ok: true,
                    signedIn: signedIn,
                    accountEmail: accountEmail,
                    hasPassphrase: true,
                    ct).ConfigureAwait(false);
            }

            var push = await client.PushAsync(localSnapshot, baseSeq: latestSeq, ct: ct).ConfigureAwait(false);
            if (!push.Ok &&
                IsUnauthorizedError(push.Error) &&
                !refreshedThisRun &&
                !string.IsNullOrWhiteSpace(effectiveRefreshToken))
            {
                var (refreshedOk, newToken, refreshErr) = await TryRefreshAccessTokenAsync(
                    http, effectiveRefreshToken, deviceId, ct).ConfigureAwait(false);
                if (!refreshedOk || string.IsNullOrWhiteSpace(newToken))
                {
                    return await BuildStatusAsync(
                        configured: true,
                        serverUrl,
                        latestSeq,
                        lastSyncedAt,
                        message: refreshErr ?? "Session expired. Please sign in again.",
                        ok: false,
                        signedIn: signedIn,
                        accountEmail: accountEmail,
                        hasPassphrase: true,
                        ct).ConfigureAwait(false);
                }

                effectiveAuthToken = newToken;
                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", effectiveAuthToken);
                push = await client.PushAsync(localSnapshot, baseSeq: latestSeq, ct: ct).ConfigureAwait(false);
            }

            if (!push.Ok)
            {
                if (push.Conflict && push.MergedSnapshot is not null)
                {
                    await this.store.MergeSyncableStateAsync(push.MergedSnapshot, ct).ConfigureAwait(false);
                    await ApplySyncedAccountSecretsAsync(push.MergedSnapshot.Accounts, ct).ConfigureAwait(false);
                    await this.workspaceState.LoadPersistedRevisionsAsync(ct).ConfigureAwait(false);
                }

                return await BuildStatusAsync(
                    configured: true,
                    serverUrl,
                    latestSeq,
                    lastSyncedAt,
                    message: push.Error ?? "Cloud sync push failed.",
                    ok: false,
                    signedIn: signedIn,
                    accountEmail: accountEmail,
                    hasPassphrase: true,
                    ct).ConfigureAwait(false);
            }

            await this.secrets.SetAsync(
                SecretKdfSalt,
                Convert.ToBase64String(client.GetActiveKdfSalt()),
                ct).ConfigureAwait(false);

            string finalHash = localHash;
            if (push.MergedSnapshot is not null)
            {
                string mergedHash = CloudCrypto.ComputeCanonicalContentHash(push.MergedSnapshot);
                if (!string.Equals(mergedHash, localHash, StringComparison.Ordinal))
                {
                    await this.store.MergeSyncableStateAsync(push.MergedSnapshot, ct).ConfigureAwait(false);
                    await ApplySyncedAccountSecretsAsync(push.MergedSnapshot.Accounts, ct).ConfigureAwait(false);
                    await this.workspaceState.LoadPersistedRevisionsAsync(ct).ConfigureAwait(false);
                    var postMergeSnapshot = await this.store.ExportSyncableStateAsync(ct: ct).ConfigureAwait(false);
                    postMergeSnapshot = await EnrichAccountsWithSecretsAsync(postMergeSnapshot, ct).ConfigureAwait(false);
                    finalHash = CloudCrypto.ComputeCanonicalContentHash(postMergeSnapshot);
                }
            }

            latestSeq = Math.Max(latestSeq, push.LatestSeq);
            var syncedAt = DateTimeOffset.UtcNow;
            await this.store.SetSettingAsync(KeyLastSeq, latestSeq.ToString(CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
            await this.store.SetSettingAsync(KeyLastPushedHash, finalHash, ct).ConfigureAwait(false);
            await this.store.SetSettingAsync(KeyLastSyncedAt, syncedAt.ToString("O", CultureInfo.InvariantCulture), ct).ConfigureAwait(false);

            return await BuildStatusAsync(
                configured: true,
                serverUrl,
                latestSeq,
                syncedAt,
                message: $"Synced (seq {latestSeq}).",
                ok: true,
                signedIn: signedIn,
                accountEmail: accountEmail,
                hasPassphrase: true,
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
                signedIn: signedIn,
                accountEmail: accountEmail,
                hasPassphrase: true,
                ct).ConfigureAwait(false);
        }
        finally
        {
            client?.ZeroKeys();
            CryptographicOperations.ZeroMemory(masterKey);
            ownedHttp?.Dispose();
        }
    }

    async Task<T> RunSerializedAsync<T>(Func<Task<T>> work, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task predecessor;
        lock (syncGate)
        {
            predecessor = syncChain;
            syncChain = tcs.Task;
        }

        try
        {
            await predecessor.WaitAsync(ct).ConfigureAwait(false);
            return await work().ConfigureAwait(false);
        }
        finally
        {
            if (!predecessor.IsCompleted)
            {
                _ = predecessor.ContinueWith(
                    static (_, state) => ((TaskCompletionSource<bool>)state!).TrySetResult(true),
                    tcs,
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            else
            {
                _ = tcs.TrySetResult(true);
            }
        }
    }

    (HttpClient Http, HttpClient? Owned) CreateHttpClient(Uri serverUri, string? authToken, HttpClient? httpClientOverride)
    {
        if (httpClientOverride is not null)
        {
            httpClientOverride.BaseAddress ??= serverUri;
            if (httpClientOverride.DefaultRequestHeaders.Authorization is null && !string.IsNullOrWhiteSpace(authToken))
                httpClientOverride.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", authToken);
            return (httpClientOverride, null);
        }

        var owned = this.httpHandlerOverride is not null
            ? new HttpClient(this.httpHandlerOverride, disposeHandler: false) { BaseAddress = serverUri }
            : new HttpClient { BaseAddress = serverUri };
        if (!string.IsNullOrWhiteSpace(authToken))
            owned.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", authToken);
        return (owned, owned);
    }

    async Task<(bool Ok, string? AccessToken, string? Error)> TryRefreshAccessTokenAsync(
        HttpClient http,
        string refreshToken,
        Guid deviceId,
        CancellationToken ct)
    {
        using var content = JsonContent.Create(
            new AuthRefreshRequest(refreshToken, deviceId.ToString("D")),
            CloudAuthJsonContext.Default.AuthRefreshRequest);
        using var response = await http.PostAsync("/v1/auth/refresh", content, ct).ConfigureAwait(false);
        string rawBody = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            return (false, null, ParseServerError(rawBody, (int)response.StatusCode));

        var session = JsonSerializer.Deserialize(rawBody, CloudAuthJsonContext.Default.AuthSessionResponse);
        if (session is null || string.IsNullOrWhiteSpace(session.AccessToken))
            return (false, null, "Invalid refresh token response from server.");

        await this.secrets.SetAsync(SecretAuthToken, session.AccessToken.Trim(), ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(session.RefreshToken))
            await this.secrets.SetAsync(SecretRefreshToken, session.RefreshToken.Trim(), ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(session.User?.Id))
            await this.secrets.SetAsync(SecretUserId, session.User.Id.Trim(), ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(session.User?.Email))
            await this.secrets.SetAsync(SecretUserEmail, session.User.Email.Trim(), ct).ConfigureAwait(false);

        return (true, session.AccessToken.Trim(), null);
    }

    async Task<(string ServerUrl, long LastSeq, DateTimeOffset? LastSyncedAt)> ReadMetadataAsync(CancellationToken ct)
    {
        string? serverUrl = await this.store.GetSettingAsync(KeyServerUrl, ct).ConfigureAwait(false);
        serverUrl = UiCloudSettings.NormalizeServerUrl(serverUrl);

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

        string? legacyRaw = await this.store.GetSettingAsync(KeyLegacyDeviceId, ct).ConfigureAwait(false);
        if (Guid.TryParse(legacyRaw, out var legacy) && legacy != Guid.Empty)
        {
            await this.store.SetSettingAsync(KeyDeviceId, legacy.ToString("D"), ct).ConfigureAwait(false);
            return legacy;
        }

        var created = Guid.NewGuid();
        await this.store.SetSettingAsync(KeyDeviceId, created.ToString("D"), ct).ConfigureAwait(false);
        return created;
    }

    async Task<byte[]?> TryReadKdfSaltAsync(CancellationToken ct)
    {
        string? raw = await this.secrets.GetAsync(SecretKdfSalt, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        try
        {
            byte[] decoded = Convert.FromBase64String(raw.Trim());
            return decoded.Length == CloudCrypto.SaltBytes ? decoded : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    async Task<UiCloudSyncStatus> BuildStatusFromSecretsAsync(
        string serverUrl,
        long lastSeq,
        DateTimeOffset? lastSyncedAt,
        string? message,
        bool ok,
        CancellationToken ct)
    {
        string? passphrase = await this.secrets.GetAsync(SecretPassphrase, ct).ConfigureAwait(false);
        string? userId = await this.secrets.GetAsync(SecretUserId, ct).ConfigureAwait(false);
        string? authToken = await this.secrets.GetAsync(SecretAuthToken, ct).ConfigureAwait(false);
        string? refreshToken = await this.secrets.GetAsync(SecretRefreshToken, ct).ConfigureAwait(false);
        string? email = await this.secrets.GetAsync(SecretUserEmail, ct).ConfigureAwait(false);

        bool hasPassphrase = !string.IsNullOrWhiteSpace(passphrase);
        bool signedIn = !string.IsNullOrWhiteSpace(userId) &&
                        (!string.IsNullOrWhiteSpace(authToken) || !string.IsNullOrWhiteSpace(refreshToken));
        bool configured = hasPassphrase && !string.IsNullOrWhiteSpace(userId);

        return await BuildStatusAsync(
            configured,
            serverUrl,
            lastSeq,
            lastSyncedAt,
            message,
            ok,
            signedIn,
            NullIfBlank(email),
            hasPassphrase,
            ct).ConfigureAwait(false);
    }

    async Task<UiCloudSyncStatus> BuildStatusAsync(
        bool configured,
        string serverUrl,
        long lastSeq,
        DateTimeOffset? lastSyncedAt,
        string? message,
        bool ok,
        bool signedIn,
        string? accountEmail,
        bool hasPassphrase,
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
            Ok: ok,
            SignedIn: signedIn,
            AccountEmail: accountEmail,
            HasPassphrase: hasPassphrase);
    }

    async Task<SyncableStateSnapshot> EnrichAccountsWithSecretsAsync(SyncableStateSnapshot snapshot, CancellationToken ct)
    {
        if (snapshot.Accounts.Count == 0)
            return snapshot;

        var enriched = new List<SyncedAccountEntry>(snapshot.Accounts.Count);
        foreach (var acc in snapshot.Accounts)
        {
            if (acc.Deleted || string.IsNullOrWhiteSpace(acc.Id))
            {
                enriched.Add(acc with { Secrets = null });
                continue;
            }

            string id = acc.Id;
            var secretMap = new SortedDictionary<string, string>(StringComparer.Ordinal);

            static void AddIfPresent(IDictionary<string, string> map, string slot, string? value)
            {
                if (!string.IsNullOrWhiteSpace(value))
                    map[slot] = value.Trim();
            }

            AddIfPresent(secretMap, "jmap_token",
                await AccountSecretKeys.GetFirstSecretAsync(this.secrets, ct, AccountSecretKeys.JmapTokenKeys(id)).ConfigureAwait(false));
            AddIfPresent(secretMap, "fastmail_app_password",
                await AccountSecretKeys.GetFirstSecretAsync(this.secrets, ct, AccountSecretKeys.FastmailAppPasswordKeys(id)).ConfigureAwait(false));
            AddIfPresent(secretMap, "imap_password",
                await AccountSecretKeys.GetFirstSecretAsync(this.secrets, ct, AccountSecretKeys.ImapPasswordKeys(id)).ConfigureAwait(false));
            AddIfPresent(secretMap, "caldav_password",
                await AccountSecretKeys.GetFirstSecretAsync(this.secrets, ct, AccountSecretKeys.CalDavPasswordKeys(id)).ConfigureAwait(false));
            AddIfPresent(secretMap, "carddav_password",
                await AccountSecretKeys.GetFirstSecretAsync(this.secrets, ct, AccountSecretKeys.CardDavPasswordKeys(id)).ConfigureAwait(false));
            AddIfPresent(secretMap, "oauth_access_token",
                await AccountSecretKeys.GetFirstSecretAsync(this.secrets, ct, AccountSecretKeys.OAuthAccessTokenKeys(id)).ConfigureAwait(false));
            AddIfPresent(secretMap, "oauth_refresh_token",
                await AccountSecretKeys.GetFirstSecretAsync(this.secrets, ct, AccountSecretKeys.OAuthRefreshTokenKeys(id)).ConfigureAwait(false));

            var (clientId, clientSecret) = await AccountSecretKeys.GetOAuthClientCredentialsAsync(this.secrets, id, ct).ConfigureAwait(false);
            AddIfPresent(secretMap, "oauth_client_id", clientId);
            AddIfPresent(secretMap, "oauth_client_secret", clientSecret);

            enriched.Add(acc with { Secrets = secretMap.Count > 0 ? secretMap : null });
        }

        return snapshot with { Accounts = enriched };
    }

    async Task ApplySyncedAccountSecretsAsync(IReadOnlyList<SyncedAccountEntry> syncedAccounts, CancellationToken ct)
    {
        if (syncedAccounts.Count == 0)
            return;

        var localAccounts = await this.store.GetAccountsAsync(ct).ConfigureAwait(false);
        foreach (var entry in syncedAccounts)
        {
            if (entry.Deleted || entry.Secrets is null || entry.Secrets.Count == 0)
                continue;

            var local = localAccounts.FirstOrDefault(a => string.Equals(a.Id, entry.Id, StringComparison.Ordinal))
                ?? localAccounts.FirstOrDefault(a =>
                    string.Equals(a.Email, entry.Email, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(a.Provider, entry.Provider, StringComparison.OrdinalIgnoreCase));
            string targetId = local?.Id ?? entry.Id;
            if (string.IsNullOrWhiteSpace(targetId))
                continue;

            async Task SetPairAsync(string slot, string canonicalKey, string desktopKey)
            {
                if (entry.Secrets.TryGetValue(slot, out string? value) && !string.IsNullOrWhiteSpace(value))
                {
                    string trimmed = value.Trim();
                    await this.secrets.SetAsync(canonicalKey, trimmed, ct).ConfigureAwait(false);
                    await this.secrets.SetAsync(desktopKey, trimmed, ct).ConfigureAwait(false);
                }
            }

            await SetPairAsync("jmap_token", AccountSecretKeys.JmapToken(targetId), AccountSecretKeys.DesktopJmapToken(targetId)).ConfigureAwait(false);
            await SetPairAsync("fastmail_app_password", AccountSecretKeys.FastmailAppPassword(targetId), AccountSecretKeys.DesktopAppPassword(targetId)).ConfigureAwait(false);
            await SetPairAsync("imap_password", AccountSecretKeys.ImapPassword(targetId), AccountSecretKeys.DesktopAppPassword(targetId)).ConfigureAwait(false);
            await SetPairAsync("caldav_password", AccountSecretKeys.CalDavPassword(targetId), AccountSecretKeys.DesktopCalDavPassword(targetId)).ConfigureAwait(false);
            await SetPairAsync("carddav_password", AccountSecretKeys.CardDavPassword(targetId), AccountSecretKeys.DesktopCardDavPassword(targetId)).ConfigureAwait(false);
            await SetPairAsync("oauth_access_token", AccountSecretKeys.OAuthAccessToken(targetId), AccountSecretKeys.DesktopOAuthAccessToken(targetId)).ConfigureAwait(false);
            await SetPairAsync("oauth_refresh_token", AccountSecretKeys.OAuthRefreshToken(targetId), AccountSecretKeys.DesktopOAuthRefreshToken(targetId)).ConfigureAwait(false);
            await SetPairAsync("oauth_client_id", AccountSecretKeys.OAuthClientId(targetId), AccountSecretKeys.DesktopOAuthClientId(targetId)).ConfigureAwait(false);
            await SetPairAsync("oauth_client_secret", AccountSecretKeys.OAuthClientSecret(targetId), AccountSecretKeys.DesktopOAuthClientSecret(targetId)).ConfigureAwait(false);
        }
    }

    static bool IsUnauthorizedError(string? error) =>
        !string.IsNullOrWhiteSpace(error) && error.Contains("(401)", StringComparison.Ordinal);

    static bool IsJwtExpiringSoon(string? token, TimeSpan skew)
    {
        if (string.IsNullOrWhiteSpace(token))
            return false;

        string[] parts = token.Split('.');
        if (parts.Length != 3)
            return false;

        try
        {
            string padded = parts[1].Replace('-', '+').Replace('_', '/');
            switch (padded.Length % 4)
            {
                case 2: padded += "=="; break;
                case 3: padded += "="; break;
                case 1: return false;
                default: break;
            }

            byte[] jsonBytes = Convert.FromBase64String(padded);
            using var doc = JsonDocument.Parse(jsonBytes);
            if (!doc.RootElement.TryGetProperty("exp", out var expProp) || expProp.ValueKind != JsonValueKind.Number)
                return false;

            var exp = DateTimeOffset.FromUnixTimeSeconds(expProp.GetInt64());
            return exp <= DateTimeOffset.UtcNow + skew;
        }
        catch
        {
            return false;
        }
    }

    static string ParseServerError(string rawBody, int statusCode)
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
                        return msg;
                }
            }
            catch (JsonException)
            {
                // Fall back to trimmed raw body below.
            }

            string trimmed = rawBody.Trim();
            if (trimmed.Length <= 240)
                return $"Request failed ({statusCode}): {trimmed}";
        }

        return $"Request failed ({statusCode}).";
    }

    static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    internal sealed record AuthStartRequest(
        [property: JsonPropertyName("email")] string Email);

    internal sealed record AuthStartResponse(
        [property: JsonPropertyName("challenge_id")] string ChallengeId,
        [property: JsonPropertyName("expires_in_sec")] int ExpiresInSec);

    internal sealed record AuthVerifyRequest(
        [property: JsonPropertyName("challenge_id")] string ChallengeId,
        [property: JsonPropertyName("code")] string Code,
        [property: JsonPropertyName("device_id")] string DeviceId,
        [property: JsonPropertyName("device_name")] string DeviceName);

    internal sealed record AuthRefreshRequest(
        [property: JsonPropertyName("refresh_token")] string RefreshToken,
        [property: JsonPropertyName("device_id")] string DeviceId);

    internal sealed record AuthLogoutRequest(
        [property: JsonPropertyName("refresh_token")] string? RefreshToken,
        [property: JsonPropertyName("all_devices")] bool AllDevices);

    internal sealed record AuthSessionUser(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("email")] string Email,
        [property: JsonPropertyName("plan")] string? Plan = null,
        [property: JsonPropertyName("status")] string? Status = null);

    internal sealed record AuthSessionResponse(
        [property: JsonPropertyName("access_token")] string AccessToken,
        [property: JsonPropertyName("expires_in_sec")] int ExpiresInSec,
        [property: JsonPropertyName("refresh_token")] string RefreshToken,
        [property: JsonPropertyName("user")] AuthSessionUser User);
}

[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(DesktopCloudSyncService.AuthStartRequest))]
[JsonSerializable(typeof(DesktopCloudSyncService.AuthStartResponse))]
[JsonSerializable(typeof(DesktopCloudSyncService.AuthVerifyRequest))]
[JsonSerializable(typeof(DesktopCloudSyncService.AuthRefreshRequest))]
[JsonSerializable(typeof(DesktopCloudSyncService.AuthLogoutRequest))]
[JsonSerializable(typeof(DesktopCloudSyncService.AuthSessionUser))]
[JsonSerializable(typeof(DesktopCloudSyncService.AuthSessionResponse))]
sealed partial class CloudAuthJsonContext : JsonSerializerContext
{
}
