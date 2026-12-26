using Mailien.Domain;
using Mailien.Domain.Contracts;

namespace Mailien.Providers;

/// <summary>
/// Centralizes secret-store key naming, desktop-prefixed fallback lookup,
/// mail provider alias canonicalization, and Fastmail DAV endpoint helpers.
/// </summary>
public static class AccountSecretKeys
{
    public const string FastmailJmap = "fastmail_jmap";
    public const string GmailOAuth = "gmail_oauth";
    public const string ImapSmtp = "imap_smtp";
    public const string GoogleCalendar = "google_calendar";
    public const string GoogleContacts = "google_contacts";
    public const string CalDav = "caldav";
    public const string CardDav = "carddav";

    // Canonical provider secret keys
    public static string JmapToken(string accountId) => $"{accountId}:jmap_token";
    public static string FastmailAppPassword(string accountId) => $"{accountId}:fastmail_app_password";
    public static string ImapPassword(string accountId) => $"{accountId}:imap_password";
    public static string OAuthAccessToken(string accountId) => $"{accountId}:oauth_access_token";
    public static string OAuthRefreshToken(string accountId) => $"{accountId}:oauth_refresh_token";
    public static string OAuthClientId(string accountId) => $"{accountId}:oauth_client_id";
    public static string OAuthClientSecret(string accountId) => $"{accountId}:oauth_client_secret";
    public static string CalDavToken(string accountId) => $"{accountId}:caldav_token";
    public static string CalDavPassword(string accountId) => $"{accountId}:caldav_password";
    public static string CardDavToken(string accountId) => $"{accountId}:carddav_token";
    public static string CardDavPassword(string accountId) => $"{accountId}:carddav_password";
    public static string Password(string accountId) => $"{accountId}:password";

    // Desktop-prefixed secret keys (LocalDesktopSettingsService compatibility)
    public static string DesktopJmapToken(string accountId) => $"account_secret:{accountId}:jmap_token";
    public static string DesktopAppPassword(string accountId) => $"account_secret:{accountId}:app_password";
    public static string DesktopCalDavPassword(string accountId) => $"account_secret:{accountId}:caldav_password";
    public static string DesktopCardDavPassword(string accountId) => $"account_secret:{accountId}:carddav_password";
    public static string DesktopOAuthAccessToken(string accountId) => $"account_secret:{accountId}:oauth_access_token";
    public static string DesktopOAuthRefreshToken(string accountId) => $"account_secret:{accountId}:oauth_refresh_token";
    public static string DesktopOAuthClientId(string accountId) => $"account_secret:{accountId}:oauth_client_id";
    public static string DesktopOAuthClientSecret(string accountId) => $"account_secret:{accountId}:oauth_client_secret";

    // Legacy C++ Mailien secret keys (dev.mailien.credentials schema compatibility)
    public static string LegacyGmailAccessToken(string accountId) => $"{accountId}:gmail_access_token";
    public static string LegacyGmailRefreshToken(string accountId) => $"{accountId}:gmail_refresh_token";
    public static string LegacyGmailOAuthClientJson(string accountId) => $"{accountId}:gmail_oauth_client";
    public static string LegacyGmailAppPassword(string accountId) => $"{accountId}:gmail_app_password";

    public static string[] JmapTokenKeys(string accountId) =>
        [JmapToken(accountId), DesktopJmapToken(accountId)];

    public static string[] FastmailAppPasswordKeys(string accountId) =>
        [FastmailAppPassword(accountId), DesktopAppPassword(accountId), Password(accountId)];

    public static string[] ImapPasswordKeys(string accountId) =>
        [ImapPassword(accountId), DesktopAppPassword(accountId), Password(accountId), FastmailAppPassword(accountId), LegacyGmailAppPassword(accountId)];

    public static string[] OAuthAccessTokenKeys(string accountId) =>
        [OAuthAccessToken(accountId), DesktopOAuthAccessToken(accountId), LegacyGmailAccessToken(accountId)];

    public static string[] OAuthRefreshTokenKeys(string accountId) =>
        [OAuthRefreshToken(accountId), DesktopOAuthRefreshToken(accountId), LegacyGmailRefreshToken(accountId)];

    public static string[] OAuthClientIdKeys(string accountId) =>
        [OAuthClientId(accountId), DesktopOAuthClientId(accountId)];

    public static string[] OAuthClientSecretKeys(string accountId) =>
        [OAuthClientSecret(accountId), DesktopOAuthClientSecret(accountId)];

    public static string[] CalDavTokenKeys(string accountId) =>
        [CalDavToken(accountId)];

    public static string[] CalDavPasswordKeys(string accountId) =>
        [CalDavPassword(accountId), DesktopCalDavPassword(accountId), FastmailAppPassword(accountId), DesktopAppPassword(accountId), Password(accountId)];

    public static string[] CardDavTokenKeys(string accountId) =>
        [CardDavToken(accountId)];

    public static string[] CardDavPasswordKeys(string accountId) =>
        [CardDavPassword(accountId), DesktopCardDavPassword(accountId), FastmailAppPassword(accountId), DesktopAppPassword(accountId), Password(accountId)];

    public static async Task<string?> GetFirstSecretAsync(
        ISecretStore secrets,
        CancellationToken ct = default,
        params string[] keys)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        foreach (string key in keys)
        {
            if (string.IsNullOrWhiteSpace(key))
                continue;

            string? value = await secrets.GetAsync(key, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(value))
                return value.Trim();
        }
        return null;
    }

    public static async Task<bool> HasOAuthTokenAsync(
        ISecretStore secrets,
        string accountId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);

        string? access = await GetFirstSecretAsync(secrets, ct, OAuthAccessTokenKeys(accountId)).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(access))
            return true;

        string? refresh = await GetFirstSecretAsync(secrets, ct, OAuthRefreshTokenKeys(accountId)).ConfigureAwait(false);
        return !string.IsNullOrEmpty(refresh);
    }

    public static async Task<(string? ClientId, string? ClientSecret)> GetOAuthClientCredentialsAsync(
        ISecretStore secrets,
        string accountId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);

        string? clientId = await GetFirstSecretAsync(secrets, ct, OAuthClientIdKeys(accountId)).ConfigureAwait(false);
        string? clientSecret = await GetFirstSecretAsync(secrets, ct, OAuthClientSecretKeys(accountId)).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(clientId))
            return (clientId, clientSecret);

        string? legacyJson = await GetFirstSecretAsync(secrets, ct, LegacyGmailOAuthClientJson(accountId)).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(legacyJson))
            return (null, null);

        try
        {
            var (parsedId, parsedSecret) = GmailOAuthPkceHelper.ParseClientJson(legacyJson);
            return (parsedId, string.IsNullOrEmpty(parsedSecret) ? null : parsedSecret);
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or FormatException)
        {
            return (null, null);
        }
    }

    public static string CanonicalizeMailProvider(string? provider)
    {
        string normalized = provider?.Trim().ToLowerInvariant() ?? string.Empty;
        return normalized switch
        {
            "fastmail_jmap" or "fastmail" or "jmap" => FastmailJmap,
            "gmail_oauth" or "gmail_api" => GmailOAuth,
            "imap_smtp" or "imap" or "gmail_imap" or "gmail" => ImapSmtp,
            _ => normalized
        };
    }

    public static async Task<string> ResolveMailProviderKindAsync(
        string? provider,
        string accountId,
        ISecretStore? secrets,
        IReadOnlyCollection<string>? registeredKinds = null,
        CancellationToken ct = default)
    {
        string normalized = provider?.Trim().ToLowerInvariant() ?? string.Empty;
        if (normalized == "gmail" && secrets is not null)
        {
            bool oauthRegistered = registeredKinds is null
                || registeredKinds.Any(k => string.Equals(k, GmailOAuth, StringComparison.OrdinalIgnoreCase));
            if (oauthRegistered && await HasOAuthTokenAsync(secrets, accountId, ct).ConfigureAwait(false))
                return GmailOAuth;
        }

        return CanonicalizeMailProvider(normalized);
    }

    public static bool IsFastmailAccount(AccountRecord account)
    {
        ArgumentNullException.ThrowIfNull(account);
        string normalized = account.Provider?.Trim().ToLowerInvariant() ?? string.Empty;
        if (normalized is "fastmail_jmap" or "fastmail")
            return true;
        if (!string.IsNullOrWhiteSpace(account.ServerUrl)
            && account.ServerUrl.Contains("fastmail.com", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(account.Email)
            && (account.Email.EndsWith("@fastmail.com", StringComparison.OrdinalIgnoreCase)
                || account.Email.EndsWith("@fastmail.fm", StringComparison.OrdinalIgnoreCase)
                || account.Email.EndsWith("@messagingengine.com", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }
        // Mailien's desktop UI stores Fastmail accounts with provider="jmap" and blank ServerUrl.
        return normalized == "jmap" && string.IsNullOrWhiteSpace(account.ServerUrl);
    }

    public static bool IsJmapEndpointUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;

        string path = Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
            ? uri.AbsolutePath
            : url.Trim();

        return path.EndsWith("/jmap", StringComparison.OrdinalIgnoreCase)
               || path.Contains("/jmap/", StringComparison.OrdinalIgnoreCase);
    }

    public static string BuildFastmailCalDavUrl(AccountRecord account)
    {
        ArgumentNullException.ThrowIfNull(account);
        string user = string.IsNullOrWhiteSpace(account.Username) ? account.Email.Trim() : account.Username.Trim();
        return $"https://caldav.fastmail.com/dav/calendars/user/{Uri.EscapeDataString(user)}/";
    }

    public static string BuildFastmailCardDavUrl(AccountRecord account)
    {
        ArgumentNullException.ThrowIfNull(account);
        string user = string.IsNullOrWhiteSpace(account.Username) ? account.Email.Trim() : account.Username.Trim();
        return $"https://carddav.fastmail.com/dav/addressbooks/user/{Uri.EscapeDataString(user)}/";
    }
}
