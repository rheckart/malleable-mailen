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
public sealed class LocalDesktopSettingsService(
    LocalDbStore store,
    ISecretStore secrets,
    ConfigurableChatClient chatClient,
    ISyncEngine syncEngine,
    DesktopCloudSyncService? cloudSync = null,
    WorkspaceRuleExecutionEngine? ruleEngine = null,
    WorkspaceStateService? workspaceState = null,
    GeminiDecisionsKeyProvider? decisionsKeyProvider = null,
    DesktopLaunchOptions? launchOptions = null) : ISettingsService
{
    public const string KeyAiProvider = "ai.provider";
    public const string KeyAiModel = "ai.model";
    public const string KeyAiBaseUrl = "ai.base_url";
    public const string KeyAiEnabled = "ai.enabled";
    public const string KeyCloudServerUrl = "cloud.server_url";
    public const string KeyScamShieldEnabled = "security.scam_shield_enabled";
    public const string KeyScamAiEscalation = "security.scam_ai_escalation_enabled";
    public const string KeyMcpEnabled = "security.mcp_enabled";
    public const string KeyNotificationsEnabled = "notifications_enabled";

    readonly LocalDbStore store = store ?? throw new ArgumentNullException(nameof(store));
    readonly ISecretStore secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
    readonly ConfigurableChatClient chatClient = chatClient ?? throw new ArgumentNullException(nameof(chatClient));
    readonly ISyncEngine syncEngine = syncEngine ?? throw new ArgumentNullException(nameof(syncEngine));
    readonly DesktopCloudSyncService? cloudSync = cloudSync;
    readonly WorkspaceRuleExecutionEngine? ruleEngine = ruleEngine;
    readonly WorkspaceStateService? workspaceState = workspaceState;
    readonly GeminiDecisionsKeyProvider? decisionsKeyProvider = decisionsKeyProvider;
    readonly DesktopLaunchOptions? launchOptions = launchOptions;

    public static string AiSecretKey(string provider) => $"ai_api_key:{AiProviderKind.Normalize(provider)}";
    public static string GeminiDecisionsSecretKey => "ai_api_key:gemini_decisions";
    public static string AccountJmapTokenKey(string accountId) => $"account_secret:{accountId}:jmap_token";
    public static string AccountAppPasswordKey(string accountId) => $"account_secret:{accountId}:app_password";
    public static string AccountCalDavPasswordKey(string accountId) => $"account_secret:{accountId}:caldav_password";
    public static string AccountCardDavPasswordKey(string accountId) => $"account_secret:{accountId}:carddav_password";
    public static string AccountOAuthAccessTokenKey(string accountId) => $"account_secret:{accountId}:oauth_access_token";
    public static string AccountOAuthRefreshTokenKey(string accountId) => $"account_secret:{accountId}:oauth_refresh_token";

    public async Task LoadAndApplySavedAiConfigAsync(CancellationToken ct = default)
    {
        await this.store.InitializeAsync(ct).ConfigureAwait(false);
        var config = await GetAiConfigAsync(ct).ConfigureAwait(false);
        string? apiKey = config.Provider == AiProviderKind.None
            ? null
            : await this.secrets.GetAsync(AiSecretKey(config.Provider), ct).ConfigureAwait(false);

        this.chatClient.Configure(config, apiKey);

        if (this.decisionsKeyProvider is not null)
        {
            string? dedicatedKey = await this.secrets.GetAsync(GeminiDecisionsSecretKey, ct).ConfigureAwait(false);
            string? geminiKey = config.Provider == AiProviderKind.Gemini
                ? apiKey
                : await this.secrets.GetAsync(AiSecretKey(AiProviderKind.Gemini), ct).ConfigureAwait(false);
            this.decisionsKeyProvider.SetDedicatedKey(dedicatedKey);
            this.decisionsKeyProvider.SetGeminiAiKey(geminiKey);
        }
    }

    public async Task<(bool HasDedicatedKey, bool HasEffectiveKey, string Source)> GetGeminiDecisionsKeyStatusAsync(CancellationToken ct = default)
    {
        if (this.decisionsKeyProvider is not null)
        {
            string? dedicatedKey = await this.secrets.GetAsync(GeminiDecisionsSecretKey, ct).ConfigureAwait(false);
            string? geminiKey = await this.secrets.GetAsync(AiSecretKey(AiProviderKind.Gemini), ct).ConfigureAwait(false);
            this.decisionsKeyProvider.SetDedicatedKey(dedicatedKey);
            this.decisionsKeyProvider.SetGeminiAiKey(geminiKey);
            return this.decisionsKeyProvider.GetStatus();
        }

        string? storedDedicated = await this.secrets.GetAsync(GeminiDecisionsSecretKey, ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(storedDedicated))
            return (true, true, "dedicated");
        string? storedGemini = await this.secrets.GetAsync(AiSecretKey(AiProviderKind.Gemini), ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(storedGemini))
            return (false, true, "gemini_ai");
        string? env = Environment.GetEnvironmentVariable("GOOGLE_GEMINI_API_KEY") ?? Environment.GetEnvironmentVariable("GEMINI_API_KEY");
        return !string.IsNullOrWhiteSpace(env) ? (false, true, "env") : (false, false, "none");
    }

    public async Task SaveGeminiDecisionsApiKeyAsync(string? apiKey, bool clear = false, CancellationToken ct = default)
    {
        if (clear)
        {
            await this.secrets.DeleteAsync(GeminiDecisionsSecretKey, ct).ConfigureAwait(false);
            this.decisionsKeyProvider?.SetDedicatedKey(null);
            return;
        }

        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            string trimmed = apiKey.Trim();
            await this.secrets.SetAsync(GeminiDecisionsSecretKey, trimmed, ct).ConfigureAwait(false);
            this.decisionsKeyProvider?.SetDedicatedKey(trimmed);
        }
    }

    public async Task<RuleExecutionReport> RunWorkspaceRulesAsync(bool reprocessDeclined = false, CancellationToken ct = default)
    {
        await this.store.InitializeAsync(ct).ConfigureAwait(false);
        if (this.ruleEngine is null || this.workspaceState is null)
            return new RuleExecutionReport([], 0);

        bool isDemo = this.launchOptions?.Demo == true;
        return await this.ruleEngine.ExecuteAsync(
            this.workspaceState.ActiveSpec,
            new RuleExecutionOptions(
                Target: "desktop",
                FlushOutbox: !isDemo,
                ReprocessPreviouslyDeclined: reprocessDeclined),
            ct).ConfigureAwait(false);
    }

    public async Task<AiClientConfig> GetAiConfigAsync(CancellationToken ct = default)
    {
        await this.store.InitializeAsync(ct).ConfigureAwait(false);
        string provider = AiProviderKind.Normalize(await this.store.GetSettingAsync(KeyAiProvider, ct).ConfigureAwait(false));
        string? savedModel = await this.store.GetSettingAsync(KeyAiModel, ct).ConfigureAwait(false);
        string? savedBaseUrl = await this.store.GetSettingAsync(KeyAiBaseUrl, ct).ConfigureAwait(false);
        string? enabledRaw = await this.store.GetSettingAsync(KeyAiEnabled, ct).ConfigureAwait(false);
        bool enabled = bool.TryParse(enabledRaw, out bool parsed) && parsed && provider != AiProviderKind.None;

        string model = string.IsNullOrWhiteSpace(savedModel) ? AiProviderDefaults.DefaultModel(provider) : savedModel;
        string baseUrl = string.IsNullOrWhiteSpace(savedBaseUrl) ? AiProviderDefaults.DefaultBaseUrl(provider) : savedBaseUrl;

        bool hasApiKey = false;
        if (provider != AiProviderKind.None)
        {
            string? storedKey = await this.secrets.GetAsync(AiSecretKey(provider), ct).ConfigureAwait(false);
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
        string provider = AiProviderKind.Normalize(config.Provider);
        string? effectiveKey = !string.IsNullOrWhiteSpace(apiKeyOverride)
            ? apiKeyOverride.Trim()
            : provider == AiProviderKind.None
                ? null
                : await this.secrets.GetAsync(AiSecretKey(provider), ct).ConfigureAwait(false);

        return await this.chatClient.TestConnectionAsync(config, effectiveKey, ct).ConfigureAwait(false);
    }

    public async Task SaveAiConfigAsync(
        AiClientConfig config,
        string? apiKeyOverride,
        bool clearApiKey = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        await this.store.InitializeAsync(ct).ConfigureAwait(false);

        string provider = AiProviderKind.Normalize(config.Provider);
        string model = string.IsNullOrWhiteSpace(config.Model) ? AiProviderDefaults.DefaultModel(provider) : config.Model.Trim();
        string baseUrl = string.IsNullOrWhiteSpace(config.BaseUrl) ? AiProviderDefaults.DefaultBaseUrl(provider) : config.BaseUrl.Trim();
        bool enabled = config.Enabled && provider != AiProviderKind.None;

        // Non-secret config goes into SQLite settings only.
        await this.store.SetSettingAsync(KeyAiProvider, provider, ct).ConfigureAwait(false);
        await this.store.SetSettingAsync(KeyAiModel, model, ct).ConfigureAwait(false);
        await this.store.SetSettingAsync(KeyAiBaseUrl, baseUrl, ct).ConfigureAwait(false);
        await this.store.SetSettingAsync(KeyAiEnabled, enabled ? "true" : "false", ct).ConfigureAwait(false);

        string? effectiveKey = null;
        if (provider != AiProviderKind.None)
        {
            string secretKey = AiSecretKey(provider);
            if (clearApiKey)
            {
                await this.secrets.DeleteAsync(secretKey, ct).ConfigureAwait(false);
            }
            else if (!string.IsNullOrWhiteSpace(apiKeyOverride))
            {
                effectiveKey = apiKeyOverride.Trim();
                await this.secrets.SetAsync(secretKey, effectiveKey, ct).ConfigureAwait(false);
            }
            else
            {
                effectiveKey = await this.secrets.GetAsync(secretKey, ct).ConfigureAwait(false);
            }
        }

        var updated = new AiClientConfig(
            Provider: provider,
            Model: model,
            BaseUrl: baseUrl,
            Enabled: enabled,
            HasApiKey: !string.IsNullOrEmpty(effectiveKey));

        this.chatClient.Configure(updated, effectiveKey);

        if (this.decisionsKeyProvider is not null && provider == AiProviderKind.Gemini)
            this.decisionsKeyProvider.SetGeminiAiKey(effectiveKey);
    }

    public async Task<IReadOnlyList<UiAccountSummary>> GetAccountsAsync(CancellationToken ct = default)
    {
        await this.store.InitializeAsync(ct).ConfigureAwait(false);
        var accounts = await this.store.GetAccountsAsync(ct).ConfigureAwait(false);
        return [.. accounts.Select(a => new UiAccountSummary(a.Id, a.Email, a.DisplayName, a.Provider, a.ServerUrl, a.Enabled, a.LastSyncedAt, a.LastError))];
    }

    public async Task<UiAccountSummary> AddAccountAsync(UiAddAccountRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        await this.store.InitializeAsync(ct).ConfigureAwait(false);

        string email = request.Email.Trim();
        string displayName = string.IsNullOrWhiteSpace(request.DisplayName) ? email : request.DisplayName.Trim();
        string provider = request.Provider.Trim().ToLowerInvariant();
        bool isJmap = provider is "jmap" or "fastmail_jmap" or "fastmail";
        bool isGmailOAuth = provider is "gmail_oauth" or "gmail_api";
        string? serverUrl = string.IsNullOrWhiteSpace(request.ServerUrl) ? null : request.ServerUrl.Trim();
        string? calDavUrl = string.IsNullOrWhiteSpace(request.CalDavUrl) ? null : request.CalDavUrl.Trim();
        string? cardDavUrl = string.IsNullOrWhiteSpace(request.CardDavUrl) ? null : request.CardDavUrl.Trim();
        var now = DateTimeOffset.UtcNow;
        string id = $"acct-{Guid.NewGuid():N}";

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

        await this.store.UpsertAccountAsync(record, ct).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(request.Secret))
        {
            string secretKey = isJmap
                ? AccountJmapTokenKey(id)
                : isGmailOAuth
                    ? AccountOAuthAccessTokenKey(id)
                    : AccountAppPasswordKey(id);
            await this.secrets.SetAsync(secretKey, request.Secret.Trim(), ct).ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(request.DavSecret))
        {
            string davSecret = request.DavSecret.Trim();
            await this.secrets.SetAsync(AccountCalDavPasswordKey(id), davSecret, ct).ConfigureAwait(false);
            await this.secrets.SetAsync(AccountCardDavPasswordKey(id), davSecret, ct).ConfigureAwait(false);
        }

        return new UiAccountSummary(record.Id, record.Email, record.DisplayName, record.Provider, record.ServerUrl, record.Enabled);
    }

    public async Task RemoveAccountAsync(string accountId, CancellationToken ct = default)
    {
        await this.store.InitializeAsync(ct).ConfigureAwait(false);
        await this.store.DeleteAccountAsync(accountId, ct).ConfigureAwait(false);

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

        foreach (string key in keysToDelete)
            await this.secrets.DeleteAsync(key, ct).ConfigureAwait(false);
    }

    public async Task<string> SyncAccountAsync(string accountId, CancellationToken ct = default)
    {
        await this.store.InitializeAsync(ct).ConfigureAwait(false);
        try
        {
            var res = await this.syncEngine.SyncAccountAsync(accountId, ct).ConfigureAwait(false);
            var account = await this.store.GetAccountAsync(accountId, ct).ConfigureAwait(false);
            string label = account?.Email ?? accountId;
            string ruleSuffix = await TryRunRulesAfterSyncAsync(accountId, ct).ConfigureAwait(false);
            return $"Synced {res.Messages.Count} message(s) for {label}.{ruleSuffix}";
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
        await this.store.InitializeAsync(ct).ConfigureAwait(false);
        var accounts = await this.store.GetAccountsAsync(ct).ConfigureAwait(false);
        int enabledCount = accounts.Count(a => a.Enabled);

        bool ok = true;
        int failedCount = 0;
        string summary;
        string? firstError = null;

        if (enabledCount == 0)
        {
            summary = "No enabled accounts to sync.";
        }
        else
        {
            try
            {
                await this.syncEngine.SyncAllAccountsAsync(ct).ConfigureAwait(false);
                string ruleSuffix = await TryRunRulesAfterSyncAsync(accountId: null, ct).ConfigureAwait(false);
                var updated = await this.store.GetAccountsAsync(ct).ConfigureAwait(false);
                var failing = updated.Where(a => a.Enabled && !string.IsNullOrWhiteSpace(a.LastError)).ToList();
                ok = failing.Count == 0;
                failedCount = failing.Count;
                firstError = failing.FirstOrDefault()?.LastError;
                summary = failing.Count == 0
                    ? $"Synced {enabledCount} account(s).{ruleSuffix}"
                    : $"Synced {enabledCount} account(s) ({failing.Count} with errors).{ruleSuffix}";
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ok = false;
                failedCount = enabledCount;
                firstError = ex.Message;
                summary = $"Sync failed: {ex.Message}";
            }
        }

        if (this.cloudSync is not null && this.launchOptions?.Demo != true)
        {
            try
            {
                var status = await this.cloudSync.GetStatusAsync(ct).ConfigureAwait(false);
                if (status.Configured)
                {
                    var cloudResult = await this.cloudSync.SyncNowAsync(ct: ct).ConfigureAwait(false);
                    if (cloudResult.Ok)
                    {
                        string cloudNote = $"Vault synced (seq {cloudResult.LastSeq}).";
                        if (enabledCount == 0)
                        {
                            var syncedAccounts = await this.store.GetAccountsAsync(ct).ConfigureAwait(false);
                            int newlyEnabled = syncedAccounts.Count(a => a.Enabled);
                            if (newlyEnabled > 0)
                            {
                                enabledCount = newlyEnabled;
                                try
                                {
                                    await this.syncEngine.SyncAllAccountsAsync(ct).ConfigureAwait(false);
                                    string ruleSuffix = await TryRunRulesAfterSyncAsync(accountId: null, ct).ConfigureAwait(false);
                                    var refreshed = await this.store.GetAccountsAsync(ct).ConfigureAwait(false);
                                    var failing = refreshed.Where(a => a.Enabled && !string.IsNullOrWhiteSpace(a.LastError)).ToList();
                                    ok = failing.Count == 0;
                                    failedCount = failing.Count;
                                    firstError = failing.FirstOrDefault()?.LastError;
                                    string mailNote = failing.Count == 0
                                        ? $"Synced {newlyEnabled} account(s).{ruleSuffix}"
                                        : $"Synced {newlyEnabled} account(s) ({failing.Count} with errors).{ruleSuffix}";
                                    summary = $"{cloudNote} {mailNote}";
                                }
                                catch (Exception ex) when (ex is not OperationCanceledException)
                                {
                                    ok = false;
                                    failedCount = newlyEnabled;
                                    firstError = ex.Message;
                                    summary = $"{cloudNote} Mail sync failed: {ex.Message}";
                                }
                            }
                            else
                            {
                                summary = cloudNote;
                            }
                        }
                        else
                        {
                            summary = $"{summary} {cloudNote}";
                        }
                    }
                    else
                    {
                        string errMsg = cloudResult.Message ?? "Cloud sync failed.";
                        await TryLogCloudSyncErrorAsync(errMsg, detail: null, ct).ConfigureAwait(false);
                        ok = false;
                        firstError ??= $"Cloud sync: {errMsg}";
                        string cloudNote = $"Cloud sync error: {errMsg}";
                        summary = enabledCount == 0 ? cloudNote : $"{summary} {cloudNote}";
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                await TryLogCloudSyncErrorAsync(ex.Message, ex.GetType().Name, ct).ConfigureAwait(false);
                ok = false;
                firstError ??= $"Cloud sync: {ex.Message}";
                string cloudNote = $"Cloud sync error: {ex.Message}";
                summary = enabledCount == 0 ? cloudNote : $"{summary} {cloudNote}";
            }
        }

        return new UiSyncSummary(ok, enabledCount, failedCount, summary, firstError);
    }

    async Task TryLogCloudSyncErrorAsync(string message, string? detail, CancellationToken ct)
    {
        try
        {
            await this.store.AddErrorLogAsync(new ErrorLogEntry(
                Id: 0,
                Scope: "cloud_sync",
                Message: message,
                Detail: detail,
                CreatedAt: DateTimeOffset.UtcNow,
                AccountId: null,
                Severity: "error"), ct).ConfigureAwait(false);
        }
        catch
        {
            // Keep sync summary intact if secondary error logging fails.
        }
    }

    public async Task<(bool Ok, int NewMessageCount)> PollAccountsMailAsync(CancellationToken ct = default)
    {
        await this.store.InitializeAsync(ct).ConfigureAwait(false);
        var accounts = await this.store.GetAccountsAsync(ct).ConfigureAwait(false);
        var enabledAccounts = accounts.Where(a => a.Enabled).ToList();
        if (enabledAccounts.Count == 0)
            return (true, 0);

        int newMessageCount = 0;
        bool allOk = true;
        if (this.syncEngine is SyncEngine concrete)
        {
            var accountsWithNewMail = new HashSet<string>(StringComparer.Ordinal);
            void OnNewMessages(object? _, NewMessagesArrivedEventArgs e)
            {
                _ = Interlocked.Add(ref newMessageCount, e.NewMessages.Count);
                lock (accountsWithNewMail)
                    _ = accountsWithNewMail.Add(e.AccountId);
            }

            concrete.NewMessagesArrived += OnNewMessages;
            try
            {
                foreach (var account in enabledAccounts)
                {
                    if (!await concrete.HasProviderForAccountAsync(account, ct).ConfigureAwait(false))
                        continue;

                    try
                    {
                        _ = await concrete.SyncAccountAsync(account.Id, includeAuxiliary: false, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        allOk = false;
                    }
                }
            }
            finally
            {
                concrete.NewMessagesArrived -= OnNewMessages;
            }

            List<string> ruleAccounts;
            lock (accountsWithNewMail)
                ruleAccounts = [.. accountsWithNewMail];

            foreach (string accountId in ruleAccounts)
                _ = await TryRunRulesAfterSyncAsync(accountId, ct).ConfigureAwait(false);

            return (allOk, newMessageCount);
        }

        await this.syncEngine.SyncAllAccountsAsync(ct).ConfigureAwait(false);
        return (allOk, newMessageCount);
    }

    public async Task<string> SyncAccountMailOnlyAsync(string accountId, CancellationToken ct = default)
    {
        await this.store.InitializeAsync(ct).ConfigureAwait(false);
        if (this.syncEngine is SyncEngine concrete)
        {
            int newCount = 0;
            void OnNewMessages(object? _, NewMessagesArrivedEventArgs e)
            {
                if (string.Equals(e.AccountId, accountId, StringComparison.Ordinal))
                    _ = Interlocked.Add(ref newCount, e.NewMessages.Count);
            }

            concrete.NewMessagesArrived += OnNewMessages;
            try
            {
                var res = await concrete.SyncAccountAsync(accountId, includeAuxiliary: false, ct).ConfigureAwait(false);
                if (newCount > 0)
                    _ = await TryRunRulesAfterSyncAsync(accountId, ct).ConfigureAwait(false);
                return $"Synced {res.Messages.Count} message(s) ({newCount} new).";
            }
            finally
            {
                concrete.NewMessagesArrived -= OnNewMessages;
            }
        }

        return await SyncAccountAsync(accountId, ct).ConfigureAwait(false);
    }

    async Task<string> TryRunRulesAfterSyncAsync(string? accountId, CancellationToken ct)
    {
        if (this.ruleEngine is null || this.workspaceState is null || this.launchOptions?.Demo == true)
            return string.Empty;

        var spec = this.workspaceState.ActiveSpec;
        if (!spec.Rules.Any(r => r.Enabled && WorkspaceRuleExecutionEngine.MatchesTarget(r.RunOn, "desktop")))
            return string.Empty;

        try
        {
            var report = await this.ruleEngine.ExecuteAsync(
                spec,
                new RuleExecutionOptions(Target: "desktop", AccountId: accountId, FlushOutbox: true),
                ct).ConfigureAwait(false);
            return report.TotalLabeled > 0
                ? $" Rules labeled {report.TotalLabeled} message(s)."
                : string.Empty;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return string.Empty;
        }
    }

    public async Task<(bool Ok, string Message)> UpdateAccountCredentialsAsync(UiUpdateAccountCredentialsRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        await this.store.InitializeAsync(ct).ConfigureAwait(false);
        var account = await this.store.GetAccountAsync(request.AccountId, ct).ConfigureAwait(false);
        if (account is null)
            return (false, $"Account '{request.AccountId}' not found.");

        string provider = AccountSecretKeys.CanonicalizeMailProvider(account.Provider);
        bool isJmap = provider == AccountSecretKeys.FastmailJmap;
        bool isGmailOAuth = provider == AccountSecretKeys.GmailOAuth;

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

        bool updatedAny = false;
        if (!string.IsNullOrWhiteSpace(request.Secret))
        {
            string secret = request.Secret.Trim();
            if (isJmap)
            {
                await this.secrets.SetAsync(AccountJmapTokenKey(account.Id), secret, ct).ConfigureAwait(false);
                await this.secrets.SetAsync(AccountSecretKeys.JmapToken(account.Id), secret, ct).ConfigureAwait(false);
            }
            else if (isGmailOAuth)
            {
                await this.secrets.SetAsync(AccountOAuthAccessTokenKey(account.Id), secret, ct).ConfigureAwait(false);
                await this.secrets.SetAsync(AccountSecretKeys.OAuthAccessToken(account.Id), secret, ct).ConfigureAwait(false);
            }
            else
            {
                await this.secrets.SetAsync(AccountAppPasswordKey(account.Id), secret, ct).ConfigureAwait(false);
                await this.secrets.SetAsync(AccountSecretKeys.ImapPassword(account.Id), secret, ct).ConfigureAwait(false);
            }
            updatedAny = true;
        }

        if (!string.IsNullOrWhiteSpace(request.DavSecret))
        {
            string dav = request.DavSecret.Trim();
            await this.secrets.SetAsync(AccountCalDavPasswordKey(account.Id), dav, ct).ConfigureAwait(false);
            await this.secrets.SetAsync(AccountCardDavPasswordKey(account.Id), dav, ct).ConfigureAwait(false);
            await this.secrets.SetAsync(AccountSecretKeys.CalDavPassword(account.Id), dav, ct).ConfigureAwait(false);
            await this.secrets.SetAsync(AccountSecretKeys.CardDavPassword(account.Id), dav, ct).ConfigureAwait(false);
            updatedAny = true;
        }

        if (!string.IsNullOrWhiteSpace(request.RefreshToken))
        {
            string refresh = request.RefreshToken.Trim();
            await this.secrets.SetAsync(AccountOAuthRefreshTokenKey(account.Id), refresh, ct).ConfigureAwait(false);
            await this.secrets.SetAsync(AccountSecretKeys.OAuthRefreshToken(account.Id), refresh, ct).ConfigureAwait(false);
            updatedAny = true;
        }

        if (!string.IsNullOrWhiteSpace(parsedClientId))
        {
            await this.secrets.SetAsync(AccountSecretKeys.DesktopOAuthClientId(account.Id), parsedClientId, ct).ConfigureAwait(false);
            await this.secrets.SetAsync(AccountSecretKeys.OAuthClientId(account.Id), parsedClientId, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(parsedClientSecret))
            {
                await this.secrets.SetAsync(AccountSecretKeys.DesktopOAuthClientSecret(account.Id), parsedClientSecret, ct).ConfigureAwait(false);
                await this.secrets.SetAsync(AccountSecretKeys.OAuthClientSecret(account.Id), parsedClientSecret, ct).ConfigureAwait(false);
            }
            updatedAny = true;
        }

        if (!updatedAny)
            return (false, "Enter at least one credential field to update.");

        await this.store.UpsertAccountAsync(account with { LastError = null, UpdatedAt = DateTimeOffset.UtcNow }, ct).ConfigureAwait(false);
        string suffix = this.secrets is LinuxSecretServiceStore { IsAvailable: false }
            ? " (stored in memory — OS keyring unavailable)"
            : string.Empty;
        return (true, $"Updated credentials for {account.Email}.{suffix}");
    }

    public async Task<IReadOnlyList<UiErrorLogItem>> GetErrorLogsAsync(int limit = 200, CancellationToken ct = default)
    {
        await this.store.InitializeAsync(ct).ConfigureAwait(false);
        var entries = await this.store.ListErrorLogsAsync(limit, 0, ct).ConfigureAwait(false);
        return [.. entries.Select(e => new UiErrorLogItem(e.Id, e.Scope, e.Message, e.Detail, e.CreatedAt, e.AccountId, e.Severity))];
    }

    public async Task ClearErrorLogsAsync(CancellationToken ct = default)
    {
        await this.store.InitializeAsync(ct).ConfigureAwait(false);
        await this.store.ClearErrorLogsAsync(ct).ConfigureAwait(false);
    }

    public async Task<UiSecretStoreDiagnostics> GetSecretStoreDiagnosticsAsync(CancellationToken ct = default)
    {
        if (this.secrets is LinuxSecretServiceStore linux)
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

        return this.secrets is InMemorySecretStore
            ? new UiSecretStoreDiagnostics("In-memory (ephemeral)", true)
            : new UiSecretStoreDiagnostics(this.secrets.GetType().Name, true);
    }

    public async Task<(bool Ok, string Message)> TestAccountConnectionAsync(string accountId, CancellationToken ct = default)
    {
        await this.store.InitializeAsync(ct).ConfigureAwait(false);
        var account = await this.store.GetAccountAsync(accountId, ct).ConfigureAwait(false);
        if (account is null)
            return (false, $"Account '{accountId}' not found.");

        return this.syncEngine is SyncEngine concrete
            ? await concrete.TestAccountConnectionAsync(account, ct).ConfigureAwait(false)
            : ((bool Ok, string Message))(false, "Connection test unavailable for the configured sync engine.");
    }

    public async Task<UiCloudSettings> GetCloudSettingsAsync(CancellationToken ct = default)
    {
        await this.store.InitializeAsync(ct).ConfigureAwait(false);
        string? url = await this.store.GetSettingAsync(KeyCloudServerUrl, ct).ConfigureAwait(false);
        return new UiCloudSettings(UiCloudSettings.NormalizeServerUrl(url));
    }

    public async Task SaveCloudSettingsAsync(UiCloudSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        await this.store.InitializeAsync(ct).ConfigureAwait(false);
        string url = UiCloudSettings.NormalizeServerUrl(settings.ServerUrl);
        await this.store.SetSettingAsync(KeyCloudServerUrl, url, ct).ConfigureAwait(false);
    }

    public async Task<UiCloudSyncStatus> GetCloudSyncStatusAsync(CancellationToken ct = default)
    {
        if (this.cloudSync is not null)
            return await this.cloudSync.GetStatusAsync(ct).ConfigureAwait(false);

        var cloud = await GetCloudSettingsAsync(ct).ConfigureAwait(false);
        return new UiCloudSyncStatus(false, cloud.ServerUrl, 0, null, 0, null, "Cloud sync service unavailable.", false);
    }

    public async Task<UiCloudAuthStartResult> StartCloudSignInAsync(
        string email,
        string? serverUrl = null,
        CancellationToken ct = default)
    {
        if (this.cloudSync is not null)
            return await this.cloudSync.StartSignInAsync(email, serverUrl, ct: ct).ConfigureAwait(false);

        return new UiCloudAuthStartResult(false, Message: "Cloud sync service unavailable.");
    }

    public async Task<UiCloudSyncStatus> VerifyCloudSignInAsync(
        string challengeId,
        string code,
        string? passphrase = null,
        string? serverUrl = null,
        CancellationToken ct = default)
    {
        if (this.cloudSync is not null)
            return await this.cloudSync.VerifySignInAsync(challengeId, code, passphrase, serverUrl, ct: ct).ConfigureAwait(false);

        var cloud = await GetCloudSettingsAsync(ct).ConfigureAwait(false);
        return new UiCloudSyncStatus(false, cloud.ServerUrl, 0, null, 0, null, "Cloud sync service unavailable.", false);
    }

    public async Task<UiCloudSyncStatus> SignOutCloudAsync(CancellationToken ct = default)
    {
        if (this.cloudSync is not null)
            return await this.cloudSync.SignOutAsync(ct: ct).ConfigureAwait(false);

        var cloud = await GetCloudSettingsAsync(ct).ConfigureAwait(false);
        return new UiCloudSyncStatus(false, cloud.ServerUrl, 0, null, 0, null, "Cloud sync service unavailable.", false);
    }

    public async Task<UiCloudSyncStatus> ResetCloudVaultAsync(CancellationToken ct = default)
    {
        if (this.cloudSync is not null)
            return await this.cloudSync.ResetVaultAsync(ct: ct).ConfigureAwait(false);

        var cloud = await GetCloudSettingsAsync(ct).ConfigureAwait(false);
        return new UiCloudSyncStatus(false, cloud.ServerUrl, 0, null, 0, null, "Cloud sync service unavailable.", false);
    }

    public async Task<UiCloudSyncStatus> SyncCloudNowAsync(
        string? passphrase = null,
        string? authToken = null,
        string? userId = null,
        CancellationToken ct = default)
    {
        if (this.cloudSync is not null)
            return await this.cloudSync.SyncNowAsync(passphrase, authToken, userId, ct: ct).ConfigureAwait(false);

        var cloud = await GetCloudSettingsAsync(ct).ConfigureAwait(false);
        return new UiCloudSyncStatus(false, cloud.ServerUrl, 0, null, 0, null, "Cloud sync service unavailable.", false);
    }

    public async Task<UiSecurityMcpSettings> GetSecurityMcpSettingsAsync(CancellationToken ct = default)
    {
        await this.store.InitializeAsync(ct).ConfigureAwait(false);
        string? shieldRaw = await this.store.GetSettingAsync(KeyScamShieldEnabled, ct).ConfigureAwait(false);
        string? aiRaw = await this.store.GetSettingAsync(KeyScamAiEscalation, ct).ConfigureAwait(false);
        string? mcpRaw = await this.store.GetSettingAsync(KeyMcpEnabled, ct).ConfigureAwait(false);
        string? notifRaw = await this.store.GetSettingAsync(KeyNotificationsEnabled, ct).ConfigureAwait(false);
        bool notificationsEnabled = string.IsNullOrWhiteSpace(notifRaw)
            || (!string.Equals(notifRaw.Trim(), "0", StringComparison.Ordinal)
                && !string.Equals(notifRaw.Trim(), "false", StringComparison.OrdinalIgnoreCase));

        return new UiSecurityMcpSettings(
            ScamShieldEnabled: !bool.TryParse(shieldRaw, out bool shield) || shield,
            ScamShieldAiEscalationEnabled: !bool.TryParse(aiRaw, out bool ai) || ai,
            McpEnabled: !bool.TryParse(mcpRaw, out bool mcp) || mcp,
            NotificationsEnabled: notificationsEnabled);
    }

    public async Task SaveSecurityMcpSettingsAsync(UiSecurityMcpSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        await this.store.InitializeAsync(ct).ConfigureAwait(false);
        await this.store.SetSettingAsync(KeyScamShieldEnabled, settings.ScamShieldEnabled ? "true" : "false", ct).ConfigureAwait(false);
        await this.store.SetSettingAsync(KeyScamAiEscalation, settings.ScamShieldAiEscalationEnabled ? "true" : "false", ct).ConfigureAwait(false);
        await this.store.SetSettingAsync(KeyMcpEnabled, settings.McpEnabled ? "true" : "false", ct).ConfigureAwait(false);
        await this.store.SetSettingAsync(KeyNotificationsEnabled, settings.NotificationsEnabled ? "1" : "0", ct).ConfigureAwait(false);
    }
}
