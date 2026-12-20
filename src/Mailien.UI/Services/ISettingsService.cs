using Mailien.AI;

namespace Mailien.UI.Services;

public interface ISettingsService
{
    Task<AiClientConfig> GetAiConfigAsync(CancellationToken ct = default);
    Task<AiConnectionTestResult> TestAiConnectionAsync(AiClientConfig config, string? apiKeyOverride, CancellationToken ct = default);
    Task SaveAiConfigAsync(AiClientConfig config, string? apiKeyOverride, bool clearApiKey = false, CancellationToken ct = default);

    Task<IReadOnlyList<UiAccountSummary>> GetAccountsAsync(CancellationToken ct = default);
    Task<UiAccountSummary> AddAccountAsync(UiAddAccountRequest request, CancellationToken ct = default);
    Task RemoveAccountAsync(string accountId, CancellationToken ct = default);
    Task<string> SyncAccountAsync(string accountId, CancellationToken ct = default);
    Task<string> SyncAllAccountsAsync(CancellationToken ct = default) => Task.FromResult("Sync unavailable.");
    Task<(bool Ok, string Message)> TestAccountConnectionAsync(string accountId, CancellationToken ct = default) => Task.FromResult((false, "Connection test unavailable."));

    Task<UiCloudSettings> GetCloudSettingsAsync(CancellationToken ct = default);
    Task SaveCloudSettingsAsync(UiCloudSettings settings, CancellationToken ct = default);
    Task<UiCloudSyncStatus> GetCloudSyncStatusAsync(CancellationToken ct = default) => Task.FromResult(new UiCloudSyncStatus(false, UiCloudSettings.DefaultServerUrl, 0, null, 0, null));
    Task<UiCloudSyncStatus> SyncCloudNowAsync(string? passphrase = null, string? authToken = null, string? userId = null, CancellationToken ct = default) => Task.FromResult(new UiCloudSyncStatus(false, UiCloudSettings.DefaultServerUrl, 0, null, 0, null, "Cloud sync not configured.", false));

    Task<UiSecurityMcpSettings> GetSecurityMcpSettingsAsync(CancellationToken ct = default);
    Task SaveSecurityMcpSettingsAsync(UiSecurityMcpSettings settings, CancellationToken ct = default);
}

public sealed class InMemorySettingsService : ISettingsService
{
    private readonly ConfigurableChatClient _chatClient;
    private readonly object _gate = new();
    private AiClientConfig _aiConfig = new();
    private string? _apiKey;
    private readonly List<UiAccountSummary> _accounts = [];
    private UiCloudSettings _cloud = new();
    private string? _cloudPassphrase;
    private string? _cloudAuthToken;
    private string? _cloudUserId;
    private long _cloudLastSeq;
    private DateTimeOffset? _cloudLastSyncedAt;
    private UiSecurityMcpSettings _security = new();

    public InMemorySettingsService(ConfigurableChatClient chatClient)
    {
        _chatClient = chatClient ?? throw new ArgumentNullException(nameof(chatClient));
    }

    public Task<AiClientConfig> GetAiConfigAsync(CancellationToken ct = default)
    {
        lock (_gate)
            return Task.FromResult(_aiConfig);
    }

    public Task<AiConnectionTestResult> TestAiConnectionAsync(AiClientConfig config, string? apiKeyOverride, CancellationToken ct = default)
    {
        string? effectiveKey;
        lock (_gate)
            effectiveKey = !string.IsNullOrWhiteSpace(apiKeyOverride) ? apiKeyOverride : _apiKey;

        return _chatClient.TestConnectionAsync(config, effectiveKey, ct);
    }

    public Task SaveAiConfigAsync(AiClientConfig config, string? apiKeyOverride, bool clearApiKey = false, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        var provider = AiProviderKind.Normalize(config.Provider);
        string? effectiveKey;
        AiClientConfig stored;
        lock (_gate)
        {
            if (clearApiKey)
            {
                _apiKey = null;
            }
            else if (!string.IsNullOrWhiteSpace(apiKeyOverride))
            {
                _apiKey = apiKeyOverride.Trim();
            }

            effectiveKey = _apiKey;
            stored = new AiClientConfig(
                Provider: provider,
                Model: string.IsNullOrWhiteSpace(config.Model) ? AiProviderDefaults.DefaultModel(provider) : config.Model.Trim(),
                BaseUrl: string.IsNullOrWhiteSpace(config.BaseUrl) ? AiProviderDefaults.DefaultBaseUrl(provider) : config.BaseUrl.Trim(),
                Enabled: config.Enabled && provider != AiProviderKind.None,
                HasApiKey: !string.IsNullOrEmpty(effectiveKey));
            _aiConfig = stored;
        }

        _chatClient.Configure(stored, effectiveKey);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<UiAccountSummary>> GetAccountsAsync(CancellationToken ct = default)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyList<UiAccountSummary>>(_accounts.ToList());
    }

    public Task<UiAccountSummary> AddAccountAsync(UiAddAccountRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var summary = new UiAccountSummary(
            Id: $"acct-{Guid.NewGuid():N}",
            Email: request.Email.Trim(),
            DisplayName: string.IsNullOrWhiteSpace(request.DisplayName) ? request.Email.Trim() : request.DisplayName.Trim(),
            Provider: request.Provider.Trim().ToLowerInvariant(),
            ServerUrl: string.IsNullOrWhiteSpace(request.ServerUrl) ? null : request.ServerUrl.Trim(),
            Enabled: true);

        lock (_gate)
            _accounts.Add(summary);

        return Task.FromResult(summary);
    }

    public Task RemoveAccountAsync(string accountId, CancellationToken ct = default)
    {
        lock (_gate)
            _accounts.RemoveAll(a => string.Equals(a.Id, accountId, StringComparison.Ordinal));

        return Task.CompletedTask;
    }

    public Task<string> SyncAccountAsync(string accountId, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var idx = _accounts.FindIndex(a => string.Equals(a.Id, accountId, StringComparison.Ordinal));
            if (idx >= 0)
            {
                _accounts[idx] = _accounts[idx] with { LastSyncedAt = DateTimeOffset.UtcNow };
                return Task.FromResult($"Synced {_accounts[idx].Email}.");
            }
        }
        return Task.FromResult("Account not found.");
    }

    public Task<string> SyncAllAccountsAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (_accounts.Count == 0)
                return Task.FromResult("No accounts configured.");

            var now = DateTimeOffset.UtcNow;
            var synced = 0;
            for (var i = 0; i < _accounts.Count; i++)
            {
                if (_accounts[i].Enabled)
                {
                    _accounts[i] = _accounts[i] with { LastSyncedAt = now };
                    synced++;
                }
            }
            return Task.FromResult($"Synced {synced} account(s).");
        }
    }

    public Task<(bool Ok, string Message)> TestAccountConnectionAsync(string accountId, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var account = _accounts.FirstOrDefault(a => string.Equals(a.Id, accountId, StringComparison.Ordinal));
            if (account is null)
                return Task.FromResult((false, "Account not found."));
            return Task.FromResult((true, $"Connected to {account.Email}."));
        }
    }

    public Task<UiCloudSettings> GetCloudSettingsAsync(CancellationToken ct = default)
    {
        lock (_gate)
            return Task.FromResult(_cloud);
    }

    public Task SaveCloudSettingsAsync(UiCloudSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (_gate)
            _cloud = settings with { ServerUrl = string.IsNullOrWhiteSpace(settings.ServerUrl) ? UiCloudSettings.DefaultServerUrl : settings.ServerUrl.Trim() };
        return Task.CompletedTask;
    }

    public Task<UiCloudSyncStatus> GetCloudSyncStatusAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            var configured = !string.IsNullOrWhiteSpace(_cloudPassphrase) && !string.IsNullOrWhiteSpace(_cloudUserId);
            return Task.FromResult(new UiCloudSyncStatus(
                configured,
                _cloud.ServerUrl,
                _cloudLastSeq,
                _cloudLastSyncedAt,
                0,
                null));
        }
    }

    public Task<UiCloudSyncStatus> SyncCloudNowAsync(
        string? passphrase = null,
        string? authToken = null,
        string? userId = null,
        CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (!string.IsNullOrWhiteSpace(passphrase))
                _cloudPassphrase = passphrase.Trim();
            if (!string.IsNullOrWhiteSpace(authToken))
                _cloudAuthToken = authToken.Trim();
            if (!string.IsNullOrWhiteSpace(userId))
                _cloudUserId = userId.Trim();

            var configured = !string.IsNullOrWhiteSpace(_cloudPassphrase) && !string.IsNullOrWhiteSpace(_cloudUserId);
            if (!configured)
            {
                return Task.FromResult(new UiCloudSyncStatus(
                    false,
                    _cloud.ServerUrl,
                    _cloudLastSeq,
                    _cloudLastSyncedAt,
                    0,
                    null,
                    "Cloud sync requires both a user ID and passphrase.",
                    false));
            }

            _cloudLastSeq++;
            _cloudLastSyncedAt = DateTimeOffset.UtcNow;
            return Task.FromResult(new UiCloudSyncStatus(
                true,
                _cloud.ServerUrl,
                _cloudLastSeq,
                _cloudLastSyncedAt,
                0,
                null,
                $"Synced (seq {_cloudLastSeq}).",
                true));
        }
    }

    public Task<UiSecurityMcpSettings> GetSecurityMcpSettingsAsync(CancellationToken ct = default)
    {
        lock (_gate)
            return Task.FromResult(_security);
    }

    public Task SaveSecurityMcpSettingsAsync(UiSecurityMcpSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (_gate)
            _security = settings;
        return Task.CompletedTask;
    }
}
