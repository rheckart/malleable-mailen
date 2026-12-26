using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Mailien.Domain;
using Mailien.Domain.Contracts;

namespace Mailien.Providers;

internal sealed record DavHttpResponse(
    HttpStatusCode StatusCode,
    Uri FinalUri,
    string Body)
{
    public bool IsSuccessStatusCode => (int)StatusCode is >= 200 and <= 299;
}

internal static class DavHttpHelper
{
    private const int MaxRedirects = 5;
    private static readonly ConcurrentDictionary<string, string> WorkingUsernames = new(StringComparer.Ordinal);

    public static async Task<IReadOnlyList<string>> BuildCandidateUsernamesAsync(
        AccountRecord account,
        ILocalStore? store,
        CancellationToken ct)
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? raw)
        {
            var trimmed = raw?.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.Contains('*', StringComparison.Ordinal))
                return;
            if (seen.Add(trimmed))
                list.Add(trimmed);
        }

        if (WorkingUsernames.TryGetValue(account.Id, out var cached))
            Add(cached);

        Add(account.Username);
        Add(account.Email);

        if (store is not null)
        {
            var identities = await store.GetIdentitiesAsync(account.Id, ct).ConfigureAwait(false);
            foreach (var id in identities.Where(i => i.IsDefault))
                Add(id.Email);
            foreach (var id in identities)
                Add(id.Email);
        }

        return list;
    }

    public static async Task<DavHttpResponse> SendWithRedirectsAndAuthRetryAsync(
        HttpClient http,
        ISecretStore secrets,
        ILocalStore? store,
        AccountRecord account,
        Uri initialUri,
        Func<Uri, HttpRequestMessage> requestFactory,
        string[] bearerTokenKeys,
        string[] basicPasswordKeys,
        string providerName,
        CancellationToken ct)
    {
        var bearerToken = await AccountSecretKeys.GetFirstSecretAsync(secrets, ct, bearerTokenKeys).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(bearerToken))
        {
            return await SendFollowingRedirectsAsync(
                http,
                initialUri,
                requestFactory,
                new AuthenticationHeaderValue("Bearer", bearerToken),
                providerName,
                ct).ConfigureAwait(false);
        }

        var password = await AccountSecretKeys.GetFirstSecretAsync(secrets, ct, basicPasswordKeys).ConfigureAwait(false)
                       ?? string.Empty;
        if (string.IsNullOrEmpty(password))
        {
            return await SendFollowingRedirectsAsync(
                http,
                initialUri,
                requestFactory,
                authHeader: null,
                providerName,
                ct).ConfigureAwait(false);
        }

        var candidates = await BuildCandidateUsernamesAsync(account, store, ct).ConfigureAwait(false);
        if (candidates.Count == 0)
            candidates = [account.Email];

        DavHttpResponse? lastResponse = null;
        for (var i = 0; i < candidates.Count; i++)
        {
            var username = candidates[i];
            var creds = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}"));
            var authHeader = new AuthenticationHeaderValue("Basic", creds);

            lastResponse = await SendFollowingRedirectsAsync(
                http,
                initialUri,
                requestFactory,
                authHeader,
                providerName,
                ct).ConfigureAwait(false);

            if (lastResponse.StatusCode != HttpStatusCode.Unauthorized)
            {
                if (lastResponse.IsSuccessStatusCode)
                    WorkingUsernames[account.Id] = username;
                return lastResponse;
            }
        }

        return lastResponse!;
    }

    private static async Task<DavHttpResponse> SendFollowingRedirectsAsync(
        HttpClient http,
        Uri startUri,
        Func<Uri, HttpRequestMessage> requestFactory,
        AuthenticationHeaderValue? authHeader,
        string providerName,
        CancellationToken ct)
    {
        var currentUri = startUri;
        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            if (!ProviderHttpHelpers.IsSafeEndpointUrl(currentUri))
                throw new ProviderRejectedException($"Unsafe {providerName} URL: {currentUri}");

            using var req = requestFactory(currentUri);
            if (authHeader is not null)
                req.Headers.Authorization = authHeader;

            HttpResponseMessage resp;
            try
            {
                resp = await http.SendAsync(req, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException ex)
            {
                throw new ProviderTransientException($"{providerName} network error: {ex.Message}", ex);
            }
            catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
            {
                throw new ProviderTransientException($"{providerName} request timed out.", ex);
            }

            using (resp)
            {
                var status = resp.StatusCode;
                if (IsRedirectStatus(status) && resp.Headers.Location is { } loc && hop < MaxRedirects)
                {
                    var nextUri = loc.IsAbsoluteUri ? loc : new Uri(currentUri, loc);
                    if (!ProviderHttpHelpers.IsSafeEndpointUrl(nextUri))
                        throw new ProviderRejectedException($"{providerName} redirected to an unsafe URL: {nextUri}");
                    currentUri = nextUri;
                    continue;
                }

                var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var finalUri = resp.RequestMessage?.RequestUri ?? currentUri;
                return new DavHttpResponse(status, finalUri, body);
            }
        }

        throw new ProviderRejectedException($"{providerName} exceeded maximum redirect count ({MaxRedirects}).");
    }

    private static bool IsRedirectStatus(HttpStatusCode status) =>
        status is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    public static string? NormalizeCalDavColor(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        var s = raw.Trim();
        if (s.StartsWith('#'))
            s = s[1..];
        if (!s.All(Uri.IsHexDigit))
            return raw.Trim();
        if (s.Length == 8)
            return "#" + s[..6].ToUpperInvariant();
        if (s.Length == 6)
            return "#" + s.ToUpperInvariant();
        if (s.Length == 3)
            return "#" + string.Concat(s[0], s[0], s[1], s[1], s[2], s[2]).ToUpperInvariant();
        return raw.Trim();
    }
}
