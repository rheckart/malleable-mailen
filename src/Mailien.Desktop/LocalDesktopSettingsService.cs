using Mailien.AI;
using Mailien.Data;
using Mailien.Domain;
using Mailien.Domain.Contracts;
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

    public LocalDesktopSettingsService(
        LocalDbStore store,
        ISecretStore secrets,
        ConfigurableChatClient chatClient,
        ISyncEngine syncEngine)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
        _chatClient = chatClient ?? throw new ArgumentNullException(nameof(chatClient));
        _syncEngine = syncEngine ?? throw new ArgumentNullException(nameof(syncEngine));
    }

    public static string AiSecretKey(string provider) => $"ai_api_key:{AiProviderKind.Normalize(provider)}";
    public static string AccountJmapTokenKey(string accountId) => $"account_secret:{accountId}:jmap_token";
    public static string AccountAppPasswordKey(string accountId) => $"account_secret:{accountId}:app_password";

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
        var now = DateTimeOffset.UtcNow;
        var id = $"acct-{Guid.NewGuid():N}";

        var record = new AccountRecord(
            Id: id,
            Email: email,
            DisplayName: displayName,
            Provider: provider,
            ServerUrl: string.IsNullOrWhiteSpace(request.ServerUrl) ? null : request.ServerUrl.Trim(),
            Username: email,
            Enabled: true,
            CreatedAt: now,
            UpdatedAt: now,
            SupportsJmap: provider == "jmap",
            SupportsCalDav: provider == "jmap",
            SupportsCardDav: provider == "jmap");

        await _store.UpsertAccountAsync(record, ct).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(request.Secret))
        {
            var secretKey = provider == "jmap" ? AccountJmapTokenKey(id) : AccountAppPasswordKey(id);
            await _secrets.SetAsync(secretKey, request.Secret.Trim(), ct).ConfigureAwait(false);
        }

        return new UiAccountSummary(record.Id, record.Email, record.DisplayName, record.Provider, record.ServerUrl, record.Enabled);
    }

    public async Task RemoveAccountAsync(string accountId, CancellationToken ct = default)
    {
        await _store.InitializeAsync(ct).ConfigureAwait(false);
        await _store.DeleteAccountAsync(accountId, ct).ConfigureAwait(false);
        await _secrets.DeleteAsync(AccountJmapTokenKey(accountId), ct).ConfigureAwait(false);
        await _secrets.DeleteAsync(AccountAppPasswordKey(accountId), ct).ConfigureAwait(false);
    }

    public async Task<string> SyncAccountAsync(string accountId, CancellationToken ct = default)
    {
        await _store.InitializeAsync(ct).ConfigureAwait(false);
        try
        {
            var res = await _syncEngine.SyncAccountAsync(accountId, ct).ConfigureAwait(false);
            return $"Synced {res.Messages.Count} messages.";
        }
        catch (Exception ex)
        {
            return $"Sync unavailable: {ex.Message}";
        }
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
