using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Mailien.Domain;
using Mailien.Domain.Contracts;

namespace Mailien.Providers;

internal static class GoogleOAuthHttpHelper
{
    public static async Task<HttpResponseMessage> SendWithAuthRetryAsync(
        HttpClient http,
        ISecretStore secrets,
        AccountRecord account,
        Func<HttpRequestMessage> requestFactory,
        string providerName,
        CancellationToken ct)
    {
        using var req = requestFactory();
        await ApplyBearerAsync(req, secrets, account, ct).ConfigureAwait(false);
        var resp = await SendHttpAsync(http, req, providerName, ct).ConfigureAwait(false);
        if (resp.StatusCode != HttpStatusCode.Unauthorized)
            return resp;

        var refreshedToken = await TryRefreshAccessTokenAsync(http, secrets, account, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(refreshedToken))
            return resp;

        resp.Dispose();
        using var retryReq = requestFactory();
        retryReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", refreshedToken);
        return await SendHttpAsync(http, retryReq, providerName, ct).ConfigureAwait(false);
    }

    private static async Task<HttpResponseMessage> SendHttpAsync(
        HttpClient http,
        HttpRequestMessage req,
        string providerName,
        CancellationToken ct)
    {
        try
        {
            return await http.SendAsync(req, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new ProviderTransientException($"{providerName} network error: {ex.Message}", ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new ProviderTransientException($"{providerName} request timed out.", ex);
        }
    }

    private static async Task ApplyBearerAsync(
        HttpRequestMessage req,
        ISecretStore secrets,
        AccountRecord account,
        CancellationToken ct)
    {
        var token = await AccountSecretKeys.GetFirstSecretAsync(
            secrets, ct, AccountSecretKeys.OAuthAccessTokenKeys(account.Id)).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(token))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    private static async Task<string?> TryRefreshAccessTokenAsync(
        HttpClient http,
        ISecretStore secrets,
        AccountRecord account,
        CancellationToken ct)
    {
        var refreshToken = await AccountSecretKeys.GetFirstSecretAsync(
            secrets, ct, AccountSecretKeys.OAuthRefreshTokenKeys(account.Id)).ConfigureAwait(false);
        if (string.IsNullOrEmpty(refreshToken))
            return null;

        var (clientId, clientSecret) = await AccountSecretKeys.GetOAuthClientCredentialsAsync(
            secrets, account.Id, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(clientId))
            return null;

        GoogleOAuthTokenResult refreshed;
        try
        {
            refreshed = await GmailOAuthPkceHelper.RefreshAccessTokenAsync(
                http, clientId, clientSecret, refreshToken, ct: ct).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            return null;
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }

        if (!refreshed.Ok || string.IsNullOrWhiteSpace(refreshed.AccessToken))
            return null;

        var newAccessToken = refreshed.AccessToken.Trim();
        await secrets.SetAsync(AccountSecretKeys.OAuthAccessToken(account.Id), newAccessToken, ct).ConfigureAwait(false);

        var desktopKey = AccountSecretKeys.DesktopOAuthAccessToken(account.Id);
        if (await secrets.GetAsync(desktopKey, ct).ConfigureAwait(false) is not null)
            await secrets.SetAsync(desktopKey, newAccessToken, ct).ConfigureAwait(false);

        return newAccessToken;
    }
}
