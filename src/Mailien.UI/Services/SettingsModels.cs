namespace Mailien.UI.Services;

public sealed record UiThreadContextMenuState(
    UiThreadSummary Thread,
    double ClientX,
    double ClientY);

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
    public const string DefaultServerUrl = "https://mailien.caballus.tech";
}

public sealed record UiCloudSyncStatus(
    bool Configured,
    string ServerUrl,
    long LastSeq,
    DateTimeOffset? LastSyncedAt,
    int SpecRevisionCount,
    string? ActiveSpecName,
    string? Message = null,
    bool Ok = true);

public sealed record UiSecurityMcpSettings(
    bool ScamShieldEnabled = true,
    bool ScamShieldAiEscalationEnabled = true,
    bool McpEnabled = true);
