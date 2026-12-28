using Mailien.AI;

namespace Mailien.UI.Services;

public interface ISettingsService
{
    Task<AiClientConfig> GetAiConfigAsync(CancellationToken ct = default);
    Task<AiConnectionTestResult> TestAiConnectionAsync(AiClientConfig config, string? apiKeyOverride, CancellationToken ct = default);
    Task SaveAiConfigAsync(AiClientConfig config, string? apiKeyOverride, bool clearApiKey = false, CancellationToken ct = default);
    Task<(bool HasDedicatedKey, bool HasEffectiveKey, string Source)> GetGeminiDecisionsKeyStatusAsync(CancellationToken ct = default) =>
        Task.FromResult((false, !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GOOGLE_GEMINI_API_KEY")), "env"));
    Task SaveGeminiDecisionsApiKeyAsync(string? apiKey, bool clear = false, CancellationToken ct = default) =>
        Task.CompletedTask;
    Task<RuleExecutionReport> RunWorkspaceRulesAsync(bool reprocessDeclined = false, CancellationToken ct = default) =>
        Task.FromResult(new RuleExecutionReport([], 0));

    Task<IReadOnlyList<UiAccountSummary>> GetAccountsAsync(CancellationToken ct = default);
    Task<UiAccountSummary> AddAccountAsync(UiAddAccountRequest request, CancellationToken ct = default);
    Task RemoveAccountAsync(string accountId, CancellationToken ct = default);
    Task<string> SyncAccountAsync(string accountId, CancellationToken ct = default);
    Task<string> SyncAllAccountsAsync(CancellationToken ct = default) => Task.FromResult("Sync unavailable.");
    async Task<UiSyncSummary> SyncAllAccountsDetailedAsync(CancellationToken ct = default)
    {
        string summary = await SyncAllAccountsAsync(ct).ConfigureAwait(false);
        var accounts = await GetAccountsAsync(ct).ConfigureAwait(false);
        int enabled = accounts.Count(a => a.Enabled);
        var failing = accounts.Where(a => a.Enabled && !string.IsNullOrWhiteSpace(a.LastError)).ToList();
        bool ok = failing.Count == 0 && !summary.StartsWith("Sync failed:", StringComparison.OrdinalIgnoreCase);
        return new UiSyncSummary(ok, enabled, failing.Count, summary, failing.FirstOrDefault()?.LastError);
    }
    Task<(bool Ok, string Message)> TestAccountConnectionAsync(string accountId, CancellationToken ct = default) => Task.FromResult((false, "Connection test unavailable."));
    Task<(bool Ok, string Message)> UpdateAccountCredentialsAsync(UiUpdateAccountCredentialsRequest request, CancellationToken ct = default) =>
        Task.FromResult((false, "Credential updates unavailable."));
    Task<IReadOnlyList<UiErrorLogItem>> GetErrorLogsAsync(int limit = 200, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<UiErrorLogItem>>([]);
    Task ClearErrorLogsAsync(CancellationToken ct = default) => Task.CompletedTask;
    Task<UiSecretStoreDiagnostics> GetSecretStoreDiagnosticsAsync(CancellationToken ct = default) =>
        Task.FromResult(new UiSecretStoreDiagnostics("unknown", true));

    Task<UiCloudSettings> GetCloudSettingsAsync(CancellationToken ct = default);
    Task SaveCloudSettingsAsync(UiCloudSettings settings, CancellationToken ct = default);
    Task<UiCloudSyncStatus> GetCloudSyncStatusAsync(CancellationToken ct = default) => Task.FromResult(new UiCloudSyncStatus(false, UiCloudSettings.DefaultServerUrl, 0, null, 0, null));
    Task<UiCloudAuthStartResult> StartCloudSignInAsync(string email, string? serverUrl = null, CancellationToken ct = default) => Task.FromResult(new UiCloudAuthStartResult(false, Message: "Cloud sign-in unavailable."));
    Task<UiCloudSyncStatus> VerifyCloudSignInAsync(string challengeId, string code, string? passphrase = null, string? serverUrl = null, CancellationToken ct = default) => Task.FromResult(new UiCloudSyncStatus(false, UiCloudSettings.DefaultServerUrl, 0, null, 0, null, "Cloud sign-in unavailable.", false));
    Task<UiCloudSyncStatus> SignOutCloudAsync(CancellationToken ct = default) => Task.FromResult(new UiCloudSyncStatus(false, UiCloudSettings.DefaultServerUrl, 0, null, 0, null, "Cloud sign-out unavailable.", false));
    Task<UiCloudSyncStatus> ResetCloudVaultAsync(CancellationToken ct = default) => Task.FromResult(new UiCloudSyncStatus(false, UiCloudSettings.DefaultServerUrl, 0, null, 0, null, "Cloud vault reset unavailable.", false));
    Task<UiCloudSyncStatus> SyncCloudNowAsync(string? passphrase = null, string? authToken = null, string? userId = null, CancellationToken ct = default) => Task.FromResult(new UiCloudSyncStatus(false, UiCloudSettings.DefaultServerUrl, 0, null, 0, null, "Cloud sync not configured.", false));

    Task<UiSecurityMcpSettings> GetSecurityMcpSettingsAsync(CancellationToken ct = default);
    Task SaveSecurityMcpSettingsAsync(UiSecurityMcpSettings settings, CancellationToken ct = default);
}

public sealed class InMemorySettingsService(ConfigurableChatClient chatClient) : ISettingsService
{
    readonly ConfigurableChatClient chatClient = chatClient ?? throw new ArgumentNullException(nameof(chatClient));
    readonly Lock gate = new();
    AiClientConfig aiConfig = new();
    string? apiKey;
    readonly List<UiAccountSummary> accounts = [];
    readonly List<UiErrorLogItem> errorLogs = [];
    long nextErrorLogId = 1;
    UiCloudSettings cloud = new();
    string? cloudPassphrase;
    string? cloudUserId;
    string? cloudEmail;
    long cloudLastSeq;
    DateTimeOffset? cloudLastSyncedAt;
    UiSecurityMcpSettings security = new();

    public Task<AiClientConfig> GetAiConfigAsync(CancellationToken ct = default)
    {
        lock (gate)
            return Task.FromResult(aiConfig);
    }

    public Task<AiConnectionTestResult> TestAiConnectionAsync(AiClientConfig config, string? apiKeyOverride, CancellationToken ct = default)
    {
        string? effectiveKey;
        lock (gate)
            effectiveKey = !string.IsNullOrWhiteSpace(apiKeyOverride) ? apiKeyOverride : apiKey;

        return this.chatClient.TestConnectionAsync(config, effectiveKey, ct);
    }

    public Task SaveAiConfigAsync(AiClientConfig config, string? apiKeyOverride, bool clearApiKey = false, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        string provider = AiProviderKind.Normalize(config.Provider);
        string? effectiveKey;
        AiClientConfig stored;
        lock (gate)
        {
            if (clearApiKey)
            {
                apiKey = null;
            }
            else if (!string.IsNullOrWhiteSpace(apiKeyOverride))
            {
                apiKey = apiKeyOverride.Trim();
            }

            effectiveKey = apiKey;
            stored = new AiClientConfig(
                Provider: provider,
                Model: string.IsNullOrWhiteSpace(config.Model) ? AiProviderDefaults.DefaultModel(provider) : config.Model.Trim(),
                BaseUrl: string.IsNullOrWhiteSpace(config.BaseUrl) ? AiProviderDefaults.DefaultBaseUrl(provider) : config.BaseUrl.Trim(),
                Enabled: config.Enabled && provider != AiProviderKind.None,
                HasApiKey: !string.IsNullOrEmpty(effectiveKey));
            aiConfig = stored;
        }

        this.chatClient.Configure(stored, effectiveKey);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<UiAccountSummary>> GetAccountsAsync(CancellationToken ct = default)
    {
        lock (gate)
            return Task.FromResult<IReadOnlyList<UiAccountSummary>>([.. accounts]);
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

        lock (gate)
            accounts.Add(summary);

        return Task.FromResult(summary);
    }

    public Task RemoveAccountAsync(string accountId, CancellationToken ct = default)
    {
        lock (gate)
            _ = accounts.RemoveAll(a => string.Equals(a.Id, accountId, StringComparison.Ordinal));

        return Task.CompletedTask;
    }

    public Task<string> SyncAccountAsync(string accountId, CancellationToken ct = default)
    {
        lock (gate)
        {
            int idx = accounts.FindIndex(a => string.Equals(a.Id, accountId, StringComparison.Ordinal));
            if (idx >= 0)
            {
                accounts[idx] = accounts[idx] with { LastSyncedAt = DateTimeOffset.UtcNow };
                return Task.FromResult($"Synced {accounts[idx].Email}.");
            }
        }
        return Task.FromResult("Account not found.");
    }

    public Task<string> SyncAllAccountsAsync(CancellationToken ct = default)
    {
        lock (gate)
        {
            if (accounts.Count == 0)
                return Task.FromResult("No accounts configured.");

            var now = DateTimeOffset.UtcNow;
            int synced = 0;
            for (int i = 0; i < accounts.Count; i++)
            {
                if (accounts[i].Enabled)
                {
                    accounts[i] = accounts[i] with { LastSyncedAt = now };
                    synced++;
                }
            }
            return Task.FromResult($"Synced {synced} account(s).");
        }
    }

    public Task<(bool Ok, string Message)> TestAccountConnectionAsync(string accountId, CancellationToken ct = default)
    {
        lock (gate)
        {
            var account = accounts.FirstOrDefault(a => string.Equals(a.Id, accountId, StringComparison.Ordinal));
            if (account is null)
                return Task.FromResult((false, "Account not found."));
            return Task.FromResult((true, $"Connected to {account.Email}."));
        }
    }

    public void AddErrorLog(UiErrorLogItem entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        lock (gate)
        {
            long id = entry.Id > 0 ? entry.Id : nextErrorLogId++;
            if (entry.Id >= nextErrorLogId)
                nextErrorLogId = entry.Id + 1;
            errorLogs.Add(entry with { Id = id });
        }
    }

    public Task<UiSyncSummary> SyncAllAccountsDetailedAsync(CancellationToken ct = default)
    {
        lock (gate)
        {
            if (accounts.Count == 0)
                return Task.FromResult(new UiSyncSummary(true, 0, 0, "No accounts configured."));

            var now = DateTimeOffset.UtcNow;
            int synced = 0;
            int failed = 0;
            string? firstError = null;
            for (int i = 0; i < accounts.Count; i++)
            {
                if (!accounts[i].Enabled)
                    continue;
                synced++;
                if (!string.IsNullOrWhiteSpace(accounts[i].LastError))
                {
                    failed++;
                    firstError ??= accounts[i].LastError;
                }
                else
                {
                    accounts[i] = accounts[i] with { LastSyncedAt = now };
                }
            }

            string summary = failed == 0
                ? $"Synced {synced} account(s)."
                : $"Synced {synced} account(s) ({failed} with errors).";
            return Task.FromResult(new UiSyncSummary(failed == 0, synced, failed, summary, firstError));
        }
    }

    public Task<(bool Ok, string Message)> UpdateAccountCredentialsAsync(UiUpdateAccountCredentialsRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        lock (gate)
        {
            int idx = accounts.FindIndex(a => string.Equals(a.Id, request.AccountId, StringComparison.Ordinal));
            if (idx < 0)
                return Task.FromResult((false, "Account not found."));

            accounts[idx] = accounts[idx] with { LastError = null };
            return Task.FromResult((true, $"Updated credentials for {accounts[idx].Email}."));
        }
    }

    public Task<IReadOnlyList<UiErrorLogItem>> GetErrorLogsAsync(int limit = 200, CancellationToken ct = default)
    {
        lock (gate)
        {
            var items = errorLogs
                .OrderByDescending(e => e.CreatedAt)
                .ThenByDescending(e => e.Id)
                .Take(Math.Max(0, limit))
                .ToList();
            return Task.FromResult<IReadOnlyList<UiErrorLogItem>>(items);
        }
    }

    public Task ClearErrorLogsAsync(CancellationToken ct = default)
    {
        lock (gate)
            errorLogs.Clear();
        return Task.CompletedTask;
    }

    public Task<UiSecretStoreDiagnostics> GetSecretStoreDiagnosticsAsync(CancellationToken ct = default) =>
        Task.FromResult(new UiSecretStoreDiagnostics("in-memory", true));

    public Task<UiCloudSettings> GetCloudSettingsAsync(CancellationToken ct = default)
    {
        lock (gate)
            return Task.FromResult(cloud);
    }

    public Task SaveCloudSettingsAsync(UiCloudSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (gate)
            cloud = settings with { ServerUrl = UiCloudSettings.NormalizeServerUrl(settings.ServerUrl) };
        return Task.CompletedTask;
    }

    public Task<UiCloudSyncStatus> GetCloudSyncStatusAsync(CancellationToken ct = default)
    {
        lock (gate)
        {
            bool hasPassphrase = !string.IsNullOrWhiteSpace(cloudPassphrase);
            bool signedIn = !string.IsNullOrWhiteSpace(cloudUserId);
            bool configured = hasPassphrase && signedIn;
            return Task.FromResult(new UiCloudSyncStatus(
                configured,
                cloud.ServerUrl,
                cloudLastSeq,
                cloudLastSyncedAt,
                0,
                null,
                SignedIn: signedIn,
                AccountEmail: cloudEmail,
                HasPassphrase: hasPassphrase));
        }
    }

    public Task<UiCloudAuthStartResult> StartCloudSignInAsync(string email, string? serverUrl = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(email))
            return Task.FromResult(new UiCloudAuthStartResult(false, Message: "Email address is required."));

        lock (gate)
        {
            if (!string.IsNullOrWhiteSpace(serverUrl))
                cloud = cloud with { ServerUrl = UiCloudSettings.NormalizeServerUrl(serverUrl) };
            cloudEmail = email.Trim();
            return Task.FromResult(new UiCloudAuthStartResult(true, "stub-challenge", 600, $"Verification code sent to {cloudEmail}."));
        }
    }

    public Task<UiCloudSyncStatus> VerifyCloudSignInAsync(string challengeId, string code, string? passphrase = null, string? serverUrl = null, CancellationToken ct = default)
    {
        lock (gate)
        {
            if (!string.IsNullOrWhiteSpace(serverUrl))
                cloud = cloud with { ServerUrl = UiCloudSettings.NormalizeServerUrl(serverUrl) };
            if (!string.IsNullOrWhiteSpace(passphrase))
                cloudPassphrase = passphrase.Trim();
            cloudUserId = "stub-user";
            bool hasPassphrase = !string.IsNullOrWhiteSpace(cloudPassphrase);
            return Task.FromResult(new UiCloudSyncStatus(
                hasPassphrase,
                cloud.ServerUrl,
                cloudLastSeq,
                cloudLastSyncedAt,
                0,
                null,
                "Signed in.",
                true,
                SignedIn: true,
                AccountEmail: cloudEmail,
                HasPassphrase: hasPassphrase));
        }
    }

    public Task<UiCloudSyncStatus> SignOutCloudAsync(CancellationToken ct = default)
    {
        lock (gate)
        {
            cloudPassphrase = null;
            cloudUserId = null;
            cloudEmail = null;
            cloudLastSeq = 0;
            cloudLastSyncedAt = null;
            return Task.FromResult(new UiCloudSyncStatus(false, cloud.ServerUrl, 0, null, 0, null, "Signed out.", true));
        }
    }

    public Task<UiCloudSyncStatus> ResetCloudVaultAsync(CancellationToken ct = default)
    {
        lock (gate)
        {
            cloudLastSeq = 0;
            cloudLastSyncedAt = null;
            bool hasPassphrase = !string.IsNullOrWhiteSpace(cloudPassphrase);
            bool signedIn = !string.IsNullOrWhiteSpace(cloudUserId);
            return Task.FromResult(new UiCloudSyncStatus(
                hasPassphrase && signedIn,
                cloud.ServerUrl,
                0,
                null,
                0,
                null,
                "Cloud vault reset.",
                true,
                SignedIn: signedIn,
                AccountEmail: cloudEmail,
                HasPassphrase: hasPassphrase));
        }
    }

    public Task<UiCloudSyncStatus> SyncCloudNowAsync(
        string? passphrase = null,
        string? authToken = null,
        string? userId = null,
        CancellationToken ct = default)
    {
        lock (gate)
        {
            if (!string.IsNullOrWhiteSpace(passphrase))
                cloudPassphrase = passphrase.Trim();
            if (!string.IsNullOrWhiteSpace(userId))
                cloudUserId = userId.Trim();

            bool hasPassphrase = !string.IsNullOrWhiteSpace(cloudPassphrase);
            bool signedIn = !string.IsNullOrWhiteSpace(cloudUserId);
            bool configured = hasPassphrase && signedIn;
            if (!configured)
            {
                return Task.FromResult(new UiCloudSyncStatus(
                    false,
                    cloud.ServerUrl,
                    cloudLastSeq,
                    cloudLastSyncedAt,
                    0,
                    null,
                    "Cloud sync requires both a user ID and passphrase.",
                    false,
                    SignedIn: signedIn,
                    AccountEmail: cloudEmail,
                    HasPassphrase: hasPassphrase));
            }

            cloudLastSeq++;
            cloudLastSyncedAt = DateTimeOffset.UtcNow;
            return Task.FromResult(new UiCloudSyncStatus(
                true,
                cloud.ServerUrl,
                cloudLastSeq,
                cloudLastSyncedAt,
                0,
                null,
                $"Synced (seq {cloudLastSeq}).",
                true,
                SignedIn: true,
                AccountEmail: cloudEmail,
                HasPassphrase: true));
        }
    }

    public Task<UiSecurityMcpSettings> GetSecurityMcpSettingsAsync(CancellationToken ct = default)
    {
        lock (gate)
            return Task.FromResult(security);
    }

    public Task SaveSecurityMcpSettingsAsync(UiSecurityMcpSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (gate)
            security = settings;
        return Task.CompletedTask;
    }
}
