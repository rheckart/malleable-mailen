using Mailien.AI;
using Mailien.Data;
using Mailien.Domain;
using Mailien.Domain.Contracts;
using Mailien.Providers;
using Mailien.UI.Services;

namespace Mailien.Desktop;

/// <summary>
/// Persistent desktop settings service backed by <see cref="LocalDbStore"/> for non-secret preferences
/// and <see cref="ISecretStore"/> exclusively for API keys, JMAP tokens, and app passwords.
/// </summary>
public sealed class LocalDesktopSettingsService : ISettingsService
{
    public const string KeyAiProvider = "ai.provider";
    public const string KeyAiModel = "ai.model";
    public const string KeyAiBaseUrl = "ai.base_url";
    public const string KeyAiEnabled = "ai.enabled";
    public const string KeyCloudServerUrl = "cloud.server_url";
    public const string KeyScamShieldEnabled = "security.scam_shield_enabled";
    public const string KeyScamAiEscalation = "security.scam_ai_escalation_enabled";
    public const string KeyMcpEnabled = "security.mcp_enabled";

    private readonly LocalDbStore _store;
    private readonly ISecretStore _secrets;
    private readonly ConfigurableChatClient _chatClient;
    private readonly ISyncEngine _syncEngine;
    private readonly DesktopCloudSyncService? _cloudSync;

    public LocalDesktopSettingsService(
        LocalDbStore store,
        ISecretStore secrets,
        ConfigurableChatClient chatClient,
        ISyncEngine syncEngine,
        DesktopCloudSyncService? cloudSync = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
        _chatClient = chatClient ?? throw new ArgumentNullException(nameof(chatClient));
        _syncEngine = syncEngine ?? throw new ArgumentNullException(nameof(syncEngine));
        _cloudSync = cloudSync;
    }

    public static string AiSecretKey(string provider) => $"ai_api_key:{AiProviderKind.Normalize(provider)}";
    public static string AccountJmapTokenKey(string accountId) => $"account_secret:{accountId}:jmap_token";
    public static string AccountAppPasswordKey(string accountId) => $"account_secret:{accountId}:app_password";
    public static string AccountCalDavPasswordKey(string accountId) => $"account_secret:{accountId}:caldav_password";
    public static string AccountCardDavPasswordKey(string accountId) => $"account_secret:{accountId}:carddav_password";
    public static string AccountOAuthAccessTokenKey(string accountId) => $"account_secret:{accountId}:oauth_access_token";
    public static string AccountOAuthRefreshTokenKey(string accountId) => $"account_secret:{accountId}:oauth_refresh_token";

    public async Task LoadAndApplySavedAiConfigAsync(CancellationToken ct = default)
    {
        await _store.InitializeAsync(ct).ConfigureAwait(false);
        var config = await GetAiConfigAsync(ct).ConfigureAwait(false);
        var apiKey = config.Provider == AiProviderKind.None
            ? null
            : await _secrets.GetAsync(AiSecretKey(config.Provider), ct).ConfigureAwait(false);

        _chatClient.Configure(config, apiKey);
    }

    public async Task<AiClientConfig> GetAiConfigAsync(CancellationToken ct = default)
    {
        await _store.InitializeAsync(ct).ConfigureAwait(false);
        var provider = AiProviderKind.Normalize(await _store.GetSettingAsync(KeyAiProvider, ct).ConfigureAwait(false));
        var savedModel = await _store.GetSettingAsync(KeyAiModel, ct).ConfigureAwait(false);
        var savedBaseUrl = await _store.GetSettingAsync(KeyAiBaseUrl, ct).ConfigureAwait(false);
        var enabledRaw = await _store.GetSettingAsync(KeyAiEnabled, ct).ConfigureAwait(false);
        var enabled = bool.TryParse(enabledRaw, out var parsed) && parsed && provider != AiProviderKind.None;

        var model = string.IsNullOrWhiteSpace(savedModel) ? AiProviderDefaults.DefaultModel(provider) : savedModel;
        var baseUrl = string.IsNullOrWhiteSpace(savedBaseUrl) ? AiProviderDefaults.DefaultBaseUrl(provider) : savedBaseUrl;

        bool hasApiKey = false;
        if (provider != AiProviderKind.None)
        {
            var storedKey = await _secrets.GetAsync(AiSecretKey(provider), ct).ConfigureAwait(false);
            hasApiKey = !string.IsNullOrEmpty(storedKey);
        }

        return new AiClientConfig(provider, model, baseUrl, enabled, hasApiKey);
    }

    public async Task<AiConnectionTestResult> TestAiConnectionAsync(
        AiClientConfig config,
        string? apiKeyOverride,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        var provider = AiProviderKind.Normalize(config.Provider);
        string? effectiveKey = !string.IsNullOrWhiteSpace(apiKeyOverride)
            ? apiKeyOverride.Trim()
            : provider == AiProviderKind.None
                ? null
                : await _secrets.GetAsync(AiSecretKey(provider), ct).ConfigureAwait(false);

        return await _chatClient.TestConnectionAsync(config, effectiveKey, ct).ConfigureAwait(false);
    }

    public async Task SaveAiConfigAsync(
        AiClientConfig config,
        string? apiKeyOverride,
        bool clearApiKey = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        await _store.InitializeAsync(ct).ConfigureAwait(false);

        var provider = AiProviderKind.Normalize(config.Provider);
        var model = string.IsNullOrWhiteSpace(config.Model) ? AiProviderDefaults.DefaultModel(provider) : config.Model.Trim();
        var baseUrl = string.IsNullOrWhiteSpace(config.BaseUrl) ? AiProviderDefaults.DefaultBaseUrl(provider) : config.BaseUrl.Trim();
        var enabled = config.Enabled && provider != AiProviderKind.None;

        // Non-secret config goes into SQLite settings only.
        await _store.SetSettingAsync(KeyAiProvider, provider, ct).ConfigureAwait(false);
        await _store.SetSettingAsync(KeyAiModel, model, ct).ConfigureAwait(false);
        await _store.SetSettingAsync(KeyAiBaseUrl, baseUrl, ct).ConfigureAwait(false);
        await _store.SetSettingAsync(KeyAiEnabled, enabled ? "true" : "false", ct).ConfigureAwait(false);

        string? effectiveKey = null;
        if (provider != AiProviderKind.None)
        {
            var secretKey = AiSecretKey(provider);
            if (clearApiKey)
            {
                await _secrets.DeleteAsync(secretKey, ct).ConfigureAwait(false);
            }
            else if (!string.IsNullOrWhiteSpace(apiKeyOverride))
            {
                effectiveKey = apiKeyOverride.Trim();
                await _secrets.SetAsync(secretKey, effectiveKey, ct).ConfigureAwait(false);
            }
            else
            {
                effectiveKey = await _secrets.GetAsync(secretKey, ct).ConfigureAwait(false);
            }
        }

        var updated = new AiClientConfig(
            Provider: provider,
            Model: model,
            BaseUrl: baseUrl,
            Enabled: enabled,
            HasApiKey: !string.IsNullOrEmpty(effectiveKey));

        _chatClient.Configure(updated, effectiveKey);
    }

    public async Task<IReadOnlyList<UiAccountSummary>> GetAccountsAsync(CancellationToken ct = default)
    {
        await _store.InitializeAsync(ct).ConfigureAwait(false);
        var accounts = await _store.GetAccountsAsync(ct).ConfigureAwait(false);
        return accounts
            .Select(a => new UiAccountSummary(a.Id, a.Email, a.DisplayName, a.Provider, a.ServerUrl, a.Enabled, a.LastSyncedAt, a.LastError))
            .ToList();
    }

    public async Task<UiAccountSummary> AddAccountAsync(UiAddAccountRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        await _store.InitializeAsync(ct).ConfigureAwait(false);

        var email = request.Email.Trim();
        var displayName = string.IsNullOrWhiteSpace(request.DisplayName) ? email : request.DisplayName.Trim();
        var provider = request.Provider.Trim().ToLowerInvariant();
        var isJmap = provider is "jmap" or "fastmail_jmap" or "fastmail";
        var isGmailOAuth = provider is "gmail_oauth" or "gmail_api";
        var serverUrl = string.IsNullOrWhiteSpace(request.ServerUrl) ? null : request.ServerUrl.Trim();
        var calDavUrl = string.IsNullOrWhiteSpace(request.CalDavUrl) ? null : request.CalDavUrl.Trim();
        var cardDavUrl = string.IsNullOrWhiteSpace(request.CardDavUrl) ? null : request.CardDavUrl.Trim();
        var now = DateTimeOffset.UtcNow;
        var id = $"acct-{Guid.NewGuid():N}";

        var record = new AccountRecord(
            Id: id,
            Email: email,
            DisplayName: displayName,
            Provider: provider,
            ServerUrl: serverUrl,
            Username: email,
            Enabled: true,
            CreatedAt: now,
            UpdatedAt: now,
            SupportsJmap: isJmap,
            SupportsCalDav: isJmap || isGmailOAuth || calDavUrl is not null,
            SupportsCardDav: isJmap || isGmailOAuth || cardDavUrl is not null,
            CalDavUrl: calDavUrl,
            CardDavUrl: cardDavUrl);

        await _store.UpsertAccountAsync(record, ct).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(request.Secret))
        {
            var secretKey = isJmap
                ? AccountJmapTokenKey(id)
                : isGmailOAuth
                    ? AccountOAuthAccessTokenKey(id)
                    : AccountAppPasswordKey(id);
            await _secrets.SetAsync(secretKey, request.Secret.Trim(), ct).ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(request.DavSecret))
        {
            var davSecret = request.DavSecret.Trim();
            await _secrets.SetAsync(AccountCalDavPasswordKey(id), davSecret, ct).ConfigureAwait(false);
            await _secrets.SetAsync(AccountCardDavPasswordKey(id), davSecret, ct).ConfigureAwait(false);
        }

        return new UiAccountSummary(record.Id, record.Email, record.DisplayName, record.Provider, record.ServerUrl, record.Enabled);
    }

    public async Task RemoveAccountAsync(string accountId, CancellationToken ct = default)
    {
        await _store.InitializeAsync(ct).ConfigureAwait(false);
        await _store.DeleteAccountAsync(accountId, ct).ConfigureAwait(false);

        string[] keysToDelete =
        [
            AccountJmapTokenKey(accountId),
            AccountAppPasswordKey(accountId),
            AccountCalDavPasswordKey(accountId),
            AccountCardDavPasswordKey(accountId),
            AccountOAuthAccessTokenKey(accountId),
            AccountOAuthRefreshTokenKey(accountId),
            AccountSecretKeys.DesktopOAuthClientId(accountId),
            AccountSecretKeys.DesktopOAuthClientSecret(accountId),
            AccountSecretKeys.JmapToken(accountId),
            AccountSecretKeys.FastmailAppPassword(accountId),
            AccountSecretKeys.ImapPassword(accountId),
            AccountSecretKeys.CalDavToken(accountId),
            AccountSecretKeys.CalDavPassword(accountId),
            AccountSecretKeys.CardDavToken(accountId),
            AccountSecretKeys.CardDavPassword(accountId),
            AccountSecretKeys.OAuthAccessToken(accountId),
            AccountSecretKeys.OAuthRefreshToken(accountId),
            AccountSecretKeys.OAuthClientId(accountId),
            AccountSecretKeys.OAuthClientSecret(accountId),
            AccountSecretKeys.Password(accountId)
        ];

        foreach (var key in keysToDelete)
            await _secrets.DeleteAsync(key, ct).ConfigureAwait(false);
    }

    public async Task<string> SyncAccountAsync(string accountId, CancellationToken ct = default)
    {
        await _store.InitializeAsync(ct).ConfigureAwait(false);
        try
        {
            var res = await _syncEngine.SyncAccountAsync(accountId, ct).ConfigureAwait(false);
            var account = await _store.GetAccountAsync(accountId, ct).ConfigureAwait(false);
            var label = account?.Email ?? accountId;
            return $"Synced {res.Messages.Count} message(s) for {label}.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return $"Sync failed: {ex.Message}";
        }
    }

    public async Task<string> SyncAllAccountsAsync(CancellationToken ct = default) =>
        (await SyncAllAccountsDetailedAsync(ct).ConfigureAwait(false)).Summary;

    public async Task<UiSyncSummary> SyncAllAccountsDetailedAsync(CancellationToken ct = default)
    {
        await _store.InitializeAsync(ct).ConfigureAwait(false);
        var accounts = await _store.GetAccountsAsync(ct).ConfigureAwait(false);
        var enabledCount = accounts.Count(a => a.Enabled);
        if (enabledCount == 0)
            return new UiSyncSummary(true, 0, 0, "No enabled accounts to sync.");

        try
        {
            await _syncEngine.SyncAllAccountsAsync(ct).ConfigureAwait(false);
            var updated = await _store.GetAccountsAsync(ct).ConfigureAwait(false);
            var failing = updated.Where(a => a.Enabled && !string.IsNullOrWhiteSpace(a.LastError)).ToList();
            var summary = failing.Count == 0
                ? $"Synced {enabledCount} account(s)."
                : $"Synced {enabledCount} account(s) ({failing.Count} with errors).";
            return new UiSyncSummary(failing.Count == 0, enabledCount, failing.Count, summary, failing.FirstOrDefault()?.LastError);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new UiSyncSummary(false, enabledCount, enabledCount, $"Sync failed: {ex.Message}", ex.Message);
        }
    }

    public async Task<(bool Ok, string Message)> UpdateAccountCredentialsAsync(UiUpdateAccountCredentialsRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        await _store.InitializeAsync(ct).ConfigureAwait(false);
        var account = await _store.GetAccountAsync(request.AccountId, ct).ConfigureAwait(false);
        if (account is null)
            return (false, $"Account '{request.AccountId}' not found.");

        var provider = AccountSecretKeys.CanonicalizeMailProvider(account.Provider);
        var isJmap = provider == AccountSecretKeys.FastmailJmap;
        var isGmailOAuth = provider == AccountSecretKeys.GmailOAuth;

        string? parsedClientId = null;
        string? parsedClientSecret = null;
        if (!string.IsNullOrWhiteSpace(request.OAuthClientJson))
        {
            try
            {
                (parsedClientId, parsedClientSecret) = GmailOAuthPkceHelper.ParseClientJson(request.OAuthClientJson.Trim());
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or FormatException)
            {
                return (false, $"Invalid OAuth client JSON: {ex.Message}");
            }
        }

        var updatedAny = false;
        if (!string.IsNullOrWhiteSpace(request.Secret))
        {
            var secret = request.Secret.Trim();
            if (isJmap)
            {
                await _secrets.SetAsync(AccountJmapTokenKey(account.Id), secret, ct).ConfigureAwait(false);
                await _secrets.SetAsync(AccountSecretKeys.JmapToken(account.Id), secret, ct).ConfigureAwait(false);
            }
            else if (isGmailOAuth)
            {
                await _secrets.SetAsync(AccountOAuthAccessTokenKey(account.Id), secret, ct).ConfigureAwait(false);
                await _secrets.SetAsync(AccountSecretKeys.OAuthAccessToken(account.Id), secret, ct).ConfigureAwait(false);
            }
            else
            {
                await _secrets.SetAsync(AccountAppPasswordKey(account.Id), secret, ct).ConfigureAwait(false);
                await _secrets.SetAsync(AccountSecretKeys.ImapPassword(account.Id), secret, ct).ConfigureAwait(false);
            }
            updatedAny = true;
        }

        if (!string.IsNullOrWhiteSpace(request.DavSecret))
        {
            var dav = request.DavSecret.Trim();
            await _secrets.SetAsync(AccountCalDavPasswordKey(account.Id), dav, ct).ConfigureAwait(false);
            await _secrets.SetAsync(AccountCardDavPasswordKey(account.Id), dav, ct).ConfigureAwait(false);
            await _secrets.SetAsync(AccountSecretKeys.CalDavPassword(account.Id), dav, ct).ConfigureAwait(false);
            await _secrets.SetAsync(AccountSecretKeys.CardDavPassword(account.Id), dav, ct).ConfigureAwait(false);
            updatedAny = true;
        }

        if (!string.IsNullOrWhiteSpace(request.RefreshToken))
        {
            var refresh = request.RefreshToken.Trim();
            await _secrets.SetAsync(AccountOAuthRefreshTokenKey(account.Id), refresh, ct).ConfigureAwait(false);
            await _secrets.SetAsync(AccountSecretKeys.OAuthRefreshToken(account.Id), refresh, ct).ConfigureAwait(false);
            updatedAny = true;
        }

        if (!string.IsNullOrWhiteSpace(parsedClientId))
        {
            await _secrets.SetAsync(AccountSecretKeys.DesktopOAuthClientId(account.Id), parsedClientId, ct).ConfigureAwait(false);
            await _secrets.SetAsync(AccountSecretKeys.OAuthClientId(account.Id), parsedClientId, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(parsedClientSecret))
            {
                await _secrets.SetAsync(AccountSecretKeys.DesktopOAuthClientSecret(account.Id), parsedClientSecret, ct).ConfigureAwait(false);
                await _secrets.SetAsync(AccountSecretKeys.OAuthClientSecret(account.Id), parsedClientSecret, ct).ConfigureAwait(false);
            }
            updatedAny = true;
        }

        if (!updatedAny)
            return (false, "Enter at least one credential field to update.");

        await _store.UpsertAccountAsync(account with { LastError = null, UpdatedAt = DateTimeOffset.UtcNow }, ct).ConfigureAwait(false);
        var suffix = _secrets is LinuxSecretServiceStore { IsAvailable: false }
            ? " (stored in memory — OS keyring unavailable)"
            : string.Empty;
        return (true, $"Updated credentials for {account.Email}.{suffix}");
    }

    public async Task<IReadOnlyList<UiErrorLogItem>> GetErrorLogsAsync(int limit = 200, CancellationToken ct = default)
    {
        await _store.InitializeAsync(ct).ConfigureAwait(false);
        var entries = await _store.ListErrorLogsAsync(limit, 0, ct).ConfigureAwait(false);
        return entries
            .Select(e => new UiErrorLogItem(e.Id, e.Scope, e.Message, e.Detail, e.CreatedAt, e.AccountId, e.Severity))
            .ToList();
    }

    public async Task ClearErrorLogsAsync(CancellationToken ct = default)
    {
        await _store.InitializeAsync(ct).ConfigureAwait(false);
        await _store.ClearErrorLogsAsync(ct).ConfigureAwait(false);
    }

    public async Task<UiSecretStoreDiagnostics> GetSecretStoreDiagnosticsAsync(CancellationToken ct = default)
    {
        if (_secrets is LinuxSecretServiceStore linux)
        {
            try
            {
                _ = await linux.GetAsync("_mailien_keyring_probe", ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return new UiSecretStoreDiagnostics("Linux Secret Service (libsecret)", false, ex.Message);
            }
            return new UiSecretStoreDiagnostics("Linux Secret Service (libsecret)", linux.IsAvailable, linux.LastError);
        }

        if (_secrets is InMemorySecretStore)
            return new UiSecretStoreDiagnostics("In-memory (ephemeral)", true);

        return new UiSecretStoreDiagnostics(_secrets.GetType().Name, true);
    }

    public async Task<(bool Ok, string Message)> TestAccountConnectionAsync(string accountId, CancellationToken ct = default)
    {
        await _store.InitializeAsync(ct).ConfigureAwait(false);
        var account = await _store.GetAccountAsync(accountId, ct).ConfigureAwait(false);
        if (account is null)
            return (false, $"Account '{accountId}' not found.");

        if (_syncEngine is SyncEngine concrete)
            return await concrete.TestAccountConnectionAsync(account, ct).ConfigureAwait(false);

        return (false, "Connection test unavailable for the configured sync engine.");
    }

    public async Task<UiCloudSettings> GetCloudSettingsAsync(CancellationToken ct = default)
    {
        await _store.InitializeAsync(ct).ConfigureAwait(false);
        var url = await _store.GetSettingAsync(KeyCloudServerUrl, ct).ConfigureAwait(false);
        return new UiCloudSettings(string.IsNullOrWhiteSpace(url) ? UiCloudSettings.DefaultServerUrl : url);
    }

    public async Task SaveCloudSettingsAsync(UiCloudSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        await _store.InitializeAsync(ct).ConfigureAwait(false);
        var url = string.IsNullOrWhiteSpace(settings.ServerUrl) ? UiCloudSettings.DefaultServerUrl : settings.ServerUrl.Trim();
        await _store.SetSettingAsync(KeyCloudServerUrl, url, ct).ConfigureAwait(false);
    }

    public async Task<UiCloudSyncStatus> GetCloudSyncStatusAsync(CancellationToken ct = default)
    {
        if (_cloudSync is not null)
            return await _cloudSync.GetStatusAsync(ct).ConfigureAwait(false);

        var cloud = await GetCloudSettingsAsync(ct).ConfigureAwait(false);
        return new UiCloudSyncStatus(false, cloud.ServerUrl, 0, null, 0, null, "Cloud sync service unavailable.", false);
    }

    public async Task<UiCloudSyncStatus> SyncCloudNowAsync(
        string? passphrase = null,
        string? authToken = null,
        string? userId = null,
        CancellationToken ct = default)
    {
        if (_cloudSync is not null)
            return await _cloudSync.SyncNowAsync(passphrase, authToken, userId, ct: ct).ConfigureAwait(false);

        var cloud = await GetCloudSettingsAsync(ct).ConfigureAwait(false);
        return new UiCloudSyncStatus(false, cloud.ServerUrl, 0, null, 0, null, "Cloud sync service unavailable.", false);
    }

    public async Task<UiSecurityMcpSettings> GetSecurityMcpSettingsAsync(CancellationToken ct = default)
    {
        await _store.InitializeAsync(ct).ConfigureAwait(false);
        var shieldRaw = await _store.GetSettingAsync(KeyScamShieldEnabled, ct).ConfigureAwait(false);
        var aiRaw = await _store.GetSettingAsync(KeyScamAiEscalation, ct).ConfigureAwait(false);
        var mcpRaw = await _store.GetSettingAsync(KeyMcpEnabled, ct).ConfigureAwait(false);

        return new UiSecurityMcpSettings(
            ScamShieldEnabled: !bool.TryParse(shieldRaw, out var shield) || shield,
            ScamShieldAiEscalationEnabled: !bool.TryParse(aiRaw, out var ai) || ai,
            McpEnabled: !bool.TryParse(mcpRaw, out var mcp) || mcp);
    }

    public async Task SaveSecurityMcpSettingsAsync(UiSecurityMcpSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        await _store.InitializeAsync(ct).ConfigureAwait(false);
        await _store.SetSettingAsync(KeyScamShieldEnabled, settings.ScamShieldEnabled ? "true" : "false", ct).ConfigureAwait(false);
        await _store.SetSettingAsync(KeyScamAiEscalation, settings.ScamShieldAiEscalationEnabled ? "true" : "false", ct).ConfigureAwait(false);
        await _store.SetSettingAsync(KeyMcpEnabled, settings.McpEnabled ? "true" : "false", ct).ConfigureAwait(false);
    }
}
