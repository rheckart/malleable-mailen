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
    string? ServerUrl = null);

public sealed record UiCloudSettings(
    string ServerUrl = UiCloudSettings.DefaultServerUrl)
{
    public const string DefaultServerUrl = "https://mailien.caballus.tech";
}

public sealed record UiSecurityMcpSettings(
    bool ScamShieldEnabled = true,
    bool ScamShieldAiEscalationEnabled = true,
    bool McpEnabled = true);
