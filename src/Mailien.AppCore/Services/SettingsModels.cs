namespace Mailien.UI.Services;

public sealed record UiThreadContextMenuState(
    UiThreadSummary Thread,
    double ClientX,
    double ClientY,
    IReadOnlyList<UiThreadSummary>? TargetThreads = null);

public sealed record UiAccountSummary(
    string Id,
    string Email,
    string DisplayName,
    string Provider,
    string? ServerUrl,
    bool Enabled,
    DateTimeOffset? LastSyncedAt = null,
    string? LastError = null);

public sealed record UiAddAccountRequest(
    string Email,
    string DisplayName,
    string Provider,
    string Secret,
    string? ServerUrl = null,
    string? CalDavUrl = null,
    string? CardDavUrl = null,
    string? DavSecret = null);

public sealed record UiCloudSettings(
    string ServerUrl = UiCloudSettings.DefaultServerUrl)
{
    public const string DefaultServerUrl = "https://mailien-api.caballus.tech";
    const string LegacyWebServerUrl = "https://mailien.caballus.tech";

    public static string NormalizeServerUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return DefaultServerUrl;

        string trimmed = raw.Trim();
        return string.Equals(trimmed.TrimEnd('/'), LegacyWebServerUrl, StringComparison.OrdinalIgnoreCase)
            ? DefaultServerUrl
            : trimmed;
    }
}

public sealed record UiCloudAuthStartResult(
    bool Ok,
    string? ChallengeId = null,
    int ExpiresInSec = 0,
    string? Message = null);

public sealed record UiCloudSyncStatus(
    bool Configured,
    string ServerUrl,
    long LastSeq,
    DateTimeOffset? LastSyncedAt,
    int SpecRevisionCount,
    string? ActiveSpecName,
    string? Message = null,
    bool Ok = true,
    bool SignedIn = false,
    string? AccountEmail = null,
    bool HasPassphrase = false);

public sealed record UiSecurityMcpSettings(
    bool ScamShieldEnabled = true,
    bool ScamShieldAiEscalationEnabled = true,
    bool McpEnabled = true,
    bool NotificationsEnabled = true);

public sealed record UiErrorLogItem(
    long Id,
    string Scope,
    string Message,
    string? Detail,
    DateTimeOffset CreatedAt,
    string? AccountId = null,
    string Severity = "error");

public sealed record UiSecretStoreDiagnostics(
    string Backend,
    bool IsAvailable,
    string? LastError = null);

public sealed record UiSyncSummary(
    bool Ok,
    int EnabledAccounts,
    int FailedAccounts,
    string Summary,
    string? FirstError = null);

public sealed record UiUpdateAccountCredentialsRequest(
    string AccountId,
    string? Secret = null,
    string? DavSecret = null,
    string? RefreshToken = null,
    string? OAuthClientJson = null);
