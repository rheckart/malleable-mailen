using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mailien.Domain;
using Mailien.Domain.Contracts;
using MimeKit;

namespace Mailien.Providers;

public sealed record GoogleOAuthTokenResult(
    bool Ok,
    string AccessToken,
    string RefreshToken,
    int ExpiresInSeconds,
    string? Email = null,
    string? Name = null,
    string? Error = null);

public sealed record PkceChallenge(string CodeVerifier, string CodeChallenge, string State);

public static class GmailOAuthPkceHelper
{
    public const string DefaultAuthEndpoint = "https://accounts.google.com/o/oauth2/v2/auth";
    public const string DefaultTokenEndpoint = "https://oauth2.googleapis.com/token";
    public const string DefaultUserInfoEndpoint = "https://openidconnect.googleapis.com/v1/userinfo";

    public static string GenerateCodeVerifier(int randomByteLength = 48)
    {
        if (randomByteLength < 32)
            throw new ArgumentOutOfRangeException(nameof(randomByteLength), "PKCE verifier requires at least 32 random bytes.");
        var raw = RandomNumberGenerator.GetBytes(randomByteLength);
        return ProviderHttpHelpers.ToBase64Url(raw);
    }

    public static string ComputeCodeChallengeS256(string codeVerifier)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(codeVerifier);
        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier));
        return ProviderHttpHelpers.ToBase64Url(hash);
    }

    public static PkceChallenge CreateChallenge()
    {
        var verifier = GenerateCodeVerifier();
        var challenge = ComputeCodeChallengeS256(verifier);
        var state = ProviderHttpHelpers.ToBase64Url(RandomNumberGenerator.GetBytes(24));
        return new PkceChallenge(verifier, challenge, state);
    }

    public static (string ClientId, string ClientSecret) ParseClientJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        JsonElement inner = root;
        if (root.TryGetProperty("installed", out var inst) && inst.ValueKind == JsonValueKind.Object)
            inner = inst;
        else if (root.TryGetProperty("web", out var web) && web.ValueKind == JsonValueKind.Object)
            inner = web;

        var id = inner.TryGetProperty("client_id", out var idEl) ? idEl.GetString()?.Trim() ?? string.Empty : string.Empty;
        var secret = inner.TryGetProperty("client_secret", out var secEl) ? secEl.GetString()?.Trim() ?? string.Empty : string.Empty;
        if (string.IsNullOrEmpty(id))
            throw new FormatException("Google OAuth JSON is missing client_id.");

        return (id, secret);
    }

    public static Uri BuildAuthorizationUrl(
        string clientId,
        string redirectUri,
        string codeChallenge,
        string state,
        bool includeCalendarContacts = true,
        string authEndpoint = DefaultAuthEndpoint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(redirectUri);
        ArgumentException.ThrowIfNullOrWhiteSpace(codeChallenge);
        ArgumentException.ThrowIfNullOrWhiteSpace(state);

        var scopes = new List<string>
        {
            "https://www.googleapis.com/auth/gmail.modify",
            "https://www.googleapis.com/auth/gmail.send",
            "https://www.googleapis.com/auth/gmail.settings.basic",
            "openid",
            "email",
            "profile"
        };
        if (includeCalendarContacts)
        {
            scopes.Add("https://www.googleapis.com/auth/calendar");
            scopes.Add("https://www.googleapis.com/auth/contacts");
        }

        var query = string.Join('&',
            $"client_id={Uri.EscapeDataString(clientId.Trim())}",
            $"redirect_uri={Uri.EscapeDataString(redirectUri.Trim())}",
            "response_type=code",
            $"scope={Uri.EscapeDataString(string.Join(' ', scopes))}",
            "access_type=offline",
            "prompt=consent",
            $"code_challenge={Uri.EscapeDataString(codeChallenge)}",
            "code_challenge_method=S256",
            $"state={Uri.EscapeDataString(state)}");

        return new Uri($"{authEndpoint}?{query}", UriKind.Absolute);
    }

    public static async Task<GoogleOAuthTokenResult> ExchangeCodeAsync(
        HttpClient httpClient,
        string code,
        string redirectUri,
        string clientId,
        string? clientSecret,
        string codeVerifier,
        string tokenEndpoint = DefaultTokenEndpoint,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        var fields = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["code"] = code,
            ["client_id"] = clientId.Trim(),
            ["redirect_uri"] = redirectUri,
            ["grant_type"] = "authorization_code",
            ["code_verifier"] = codeVerifier
        };
        if (!string.IsNullOrWhiteSpace(clientSecret))
            fields["client_secret"] = clientSecret.Trim();

        using var resp = await httpClient.PostAsync(tokenEndpoint, new FormUrlEncodedContent(fields), ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
        var root = doc.RootElement;
        if (!resp.IsSuccessStatusCode || root.TryGetProperty("error", out _))
        {
            var err = root.TryGetProperty("error_description", out var desc) ? desc.GetString()
                : root.TryGetProperty("error", out var e) ? e.GetString()
                : resp.ReasonPhrase;
            return new GoogleOAuthTokenResult(false, string.Empty, string.Empty, 0, Error: err ?? "OAuth token exchange failed.");
        }

        var accessToken = root.TryGetProperty("access_token", out var at) ? at.GetString() ?? string.Empty : string.Empty;
        var refreshToken = root.TryGetProperty("refresh_token", out var rt) ? rt.GetString() ?? string.Empty : string.Empty;
        var expires = root.TryGetProperty("expires_in", out var ex) && ex.ValueKind == JsonValueKind.Number ? ex.GetInt32() : 3600;
        if (string.IsNullOrEmpty(accessToken))
            return new GoogleOAuthTokenResult(false, string.Empty, string.Empty, 0, Error: "Google did not return an access token.");

        return new GoogleOAuthTokenResult(true, accessToken, refreshToken, expires);
    }

    public static async Task<GoogleOAuthTokenResult> RefreshAccessTokenAsync(
        HttpClient httpClient,
        string clientId,
        string? clientSecret,
        string refreshToken,
        string tokenEndpoint = DefaultTokenEndpoint,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(refreshToken))
            return new GoogleOAuthTokenResult(false, string.Empty, string.Empty, 0, Error: "Missing OAuth client ID or refresh token.");

        var fields = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["client_id"] = clientId.Trim(),
            ["refresh_token"] = refreshToken.Trim(),
            ["grant_type"] = "refresh_token"
        };
        if (!string.IsNullOrWhiteSpace(clientSecret))
            fields["client_secret"] = clientSecret.Trim();

        using var resp = await httpClient.PostAsync(tokenEndpoint, new FormUrlEncodedContent(fields), ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
        var root = doc.RootElement;
        if (!resp.IsSuccessStatusCode || root.TryGetProperty("error", out _))
        {
            var err = root.TryGetProperty("error_description", out var desc) ? desc.GetString()
                : root.TryGetProperty("error", out var e) ? e.GetString()
                : resp.ReasonPhrase;
            return new GoogleOAuthTokenResult(false, string.Empty, string.Empty, 0, Error: err ?? "OAuth refresh failed.");
        }

        var accessToken = root.TryGetProperty("access_token", out var at) ? at.GetString() ?? string.Empty : string.Empty;
        var expires = root.TryGetProperty("expires_in", out var ex) && ex.ValueKind == JsonValueKind.Number ? ex.GetInt32() : 3600;
        return new GoogleOAuthTokenResult(true, accessToken, refreshToken, expires);
    }

    public static async Task<(string? Code, string? Error)> WaitForLoopbackCallbackAsync(
        TcpListener listener,
        string expectedState,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(listener);
        using var client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
        await using var stream = client.GetStream();
        var buffer = new byte[8192];
        var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
        var requestText = Encoding.ASCII.GetString(buffer, 0, read);
        var firstLine = requestText.Split('\n')[0].Trim();
        var parts = firstLine.Split(' ');
        var pathAndQuery = parts.Length >= 2 ? parts[1] : "/";
        var uri = new Uri($"http://127.0.0.1{pathAndQuery}");

        if (!uri.AbsolutePath.Equals("/callback", StringComparison.Ordinal))
        {
            var notFound = Encoding.UTF8.GetBytes("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(notFound, ct).ConfigureAwait(false);
            return (null, "Unexpected callback path.");
        }

        var query = ParseQueryString(uri.Query);
        var err = query.GetValueOrDefault("error");
        var code = query.GetValueOrDefault("code");
        var state = query.GetValueOrDefault("state");

        async Task SendHtmlAsync(string msg)
        {
            var html = $"<!doctype html><html><body style='font-family:sans-serif;padding:40px'><h2>Mailien</h2><p>{WebUtility.HtmlEncode(msg)}</p></body></html>";
            var htmlBytes = Encoding.UTF8.GetBytes(html);
            var header = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {htmlBytes.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(header, ct).ConfigureAwait(false);
            await stream.WriteAsync(htmlBytes, ct).ConfigureAwait(false);
        }

        if (!string.IsNullOrEmpty(err))
        {
            await SendHtmlAsync($"Authorization cancelled or denied: {err}").ConfigureAwait(false);
            return (null, err);
        }
        if (string.IsNullOrEmpty(code) || !string.Equals(state, expectedState, StringComparison.Ordinal))
        {
            await SendHtmlAsync("Invalid OAuth callback state.").ConfigureAwait(false);
            return (null, "OAuth state mismatch.");
        }

        await SendHtmlAsync("Signed in to Google. You can close this tab and return to Mailien.").ConfigureAwait(false);
        return (code, null);
    }

    private static Dictionary<string, string> ParseQueryString(string query)
    {
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq > 0)
                dict[Uri.UnescapeDataString(pair[..eq])] = Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
        }
        return dict;
    }
}

public sealed class GmailApiProvider : IMailProvider
{
    public const string DefaultBaseUrl = "https://gmail.googleapis.com/gmail/v1";

    private readonly HttpClient _http;
    private readonly ISecretStore _secrets;
    private readonly string _baseUrl;
    private readonly Dictionary<string, IReadOnlyList<MailboxRecord>> _labelCache = new(StringComparer.Ordinal);

    public string ProviderKind => "gmail_oauth";

    public GmailApiProvider(HttpClient httpClient, ISecretStore secrets, string baseUrl = DefaultBaseUrl)
    {
        _http = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
        _baseUrl = baseUrl.TrimEnd('/');
    }

    public static string? MapSystemLabelRole(string gmailLabelId)
    {
        if (string.IsNullOrWhiteSpace(gmailLabelId))
            return null;

        return gmailLabelId switch
        {
            "INBOX" => "inbox",
            "SENT" => "sent",
            "DRAFT" => "drafts",
            "TRASH" => "trash",
            "SPAM" => "junk",
            "STARRED" => "starred",
            "IMPORTANT" => "important",
            "UNREAD" => "unread",
            "CHAT" => "chat",
            _ when gmailLabelId.StartsWith("CATEGORY_", StringComparison.OrdinalIgnoreCase) => gmailLabelId.ToLowerInvariant(),
            _ => null
        };
    }

    public async Task<ProviderSyncResult> SyncAsync(AccountRecord account, string? cursor, CancellationToken ct = default)
    {
        var labels = await ListLabelsAsync(account, ct).ConfigureAwait(false);
        _labelCache[account.Id] = labels;
        var labelsById = labels.ToDictionary(l => l.Id, l => l, StringComparer.Ordinal);
        var messages = new List<MessageRecord>();
        var deletedIds = new List<string>();
        var nextCursor = cursor;

        if (!string.IsNullOrWhiteSpace(cursor))
        {
            // Incremental sync via Gmail history API
            using var histDoc = await SendGetJsonAsync(account, $"{_baseUrl}/users/me/history?startHistoryId={Uri.EscapeDataString(cursor)}&historyTypes=messageAdded&historyTypes=messageDeleted&historyTypes=labelAdded&historyTypes=labelRemoved", ct).ConfigureAwait(false);
            if (histDoc.RootElement.TryGetProperty("historyId", out var hid))
                nextCursor = hid.GetString();

            var toFetch = new HashSet<string>(StringComparer.Ordinal);
            if (histDoc.RootElement.TryGetProperty("history", out var histArr) && histArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in histArr.EnumerateArray())
                {
                    CollectHistoryMessageIds(entry, "messagesAdded", toFetch);
                    CollectHistoryMessageIds(entry, "labelsAdded", toFetch);
                    CollectHistoryMessageIds(entry, "labelsRemoved", toFetch);
                    if (entry.TryGetProperty("messagesDeleted", out var del) && del.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var d in del.EnumerateArray())
                        {
                            if (d.TryGetProperty("message", out var m) && m.TryGetProperty("id", out var idEl) && idEl.GetString() is { } mid)
                            {
                                deletedIds.Add(mid);
                                toFetch.Remove(mid);
                            }
                        }
                    }
                }
            }

            foreach (var mid in toFetch)
            {
                var msg = await GetMessageInternalAsync(account, mid, labelsById, ct).ConfigureAwait(false);
                if (msg is not null)
                    messages.Add(msg);
            }
        }
        else
        {
            using var listDoc = await SendGetJsonAsync(account, $"{_baseUrl}/users/me/messages?maxResults=50", ct).ConfigureAwait(false);
            if (listDoc.RootElement.TryGetProperty("messages", out var msgArr) && msgArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in msgArr.EnumerateArray())
                {
                    var mid = item.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                    if (string.IsNullOrEmpty(mid))
                        continue;
                    var msg = await GetMessageInternalAsync(account, mid, labelsById, ct).ConfigureAwait(false);
                    if (msg is not null)
                    {
                        messages.Add(msg);
                    }
                }
            }
            if (listDoc.RootElement.TryGetProperty("historyId", out var hid))
                nextCursor = hid.GetString();
            else if (messages.Count > 0)
            {
                using var prof = await SendGetJsonAsync(account, $"{_baseUrl}/users/me/profile", ct).ConfigureAwait(false);
                if (prof.RootElement.TryGetProperty("historyId", out var phid))
                    nextCursor = phid.GetString();
            }
        }

        var threads = BuildThreadRollups(account.Id, messages);
        return new ProviderSyncResult(account.Id, nextCursor, labels, threads, messages, deletedIds, FullSync: string.IsNullOrWhiteSpace(cursor));
    }

    public async Task<MessageRecord?> GetMessageAsync(AccountRecord account, string messageId, CancellationToken ct = default)
    {
        var labels = await GetLabelsCachedAsync(account, forceRefresh: false, ct).ConfigureAwait(false);
        var labelsById = labels.ToDictionary(l => l.Id, l => l, StringComparer.Ordinal);
        return await GetMessageInternalAsync(account, messageId, labelsById, ct).ConfigureAwait(false);
    }

    private async Task<MessageRecord?> GetMessageInternalAsync(
        AccountRecord account,
        string messageId,
        IReadOnlyDictionary<string, MailboxRecord> labelsById,
        CancellationToken ct)
    {
        var url = $"{_baseUrl}/users/me/messages/{Uri.EscapeDataString(messageId)}?format=full";
        using var resp = await SendWithAuthRetryAsync(account, () => new HttpRequestMessage(HttpMethod.Get, url), ct).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.NotFound)
            return null;
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw ProviderHttpHelpers.ClassifyHttpError(resp.StatusCode, body, "Gmail API");

        using var doc = JsonDocument.Parse(body);
        return ParseGmailMessage(doc.RootElement, account.Id, labelsById);
    }

    private static void CollectHistoryMessageIds(JsonElement entry, string propertyName, HashSet<string> target)
    {
        if (entry.TryGetProperty(propertyName, out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                if (item.TryGetProperty("message", out var m) && m.TryGetProperty("id", out var idEl) && idEl.GetString() is { } mid)
                    target.Add(mid);
            }
        }
    }

    public async Task<byte[]?> DownloadAttachmentAsync(AccountRecord account, string messageId, string attachmentId, CancellationToken ct = default)
    {
        using var doc = await SendGetJsonAsync(account, $"{_baseUrl}/users/me/messages/{Uri.EscapeDataString(messageId)}/attachments/{Uri.EscapeDataString(attachmentId)}", ct).ConfigureAwait(false);
        if (doc.RootElement.TryGetProperty("data", out var dataEl) && dataEl.GetString() is { } b64)
            return ProviderHttpHelpers.FromBase64Url(b64);
        return null;
    }

    public async Task<IReadOnlyList<IdentityRecord>> GetSendAsIdentitiesAsync(AccountRecord account, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        using var doc = await SendGetJsonAsync(account, $"{_baseUrl}/users/me/settings/sendAs", ct).ConfigureAwait(false);
        var list = new List<IdentityRecord>();
        if (!doc.RootElement.TryGetProperty("sendAs", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return list;

        foreach (var item in arr.EnumerateArray())
        {
            var email = item.TryGetProperty("sendAsEmail", out var ep) ? ep.GetString()?.Trim() ?? string.Empty : string.Empty;
            if (string.IsNullOrWhiteSpace(email))
                continue;

            var isPrimary = item.TryGetProperty("isPrimary", out var pp) && pp.ValueKind == JsonValueKind.True;
            var isDefault = item.TryGetProperty("isDefault", out var dp) && dp.ValueKind == JsonValueKind.True;
            var verificationStatus = item.TryGetProperty("verificationStatus", out var vp) ? vp.GetString() : null;
            if (!isPrimary && !string.IsNullOrWhiteSpace(verificationStatus)
                && !string.Equals(verificationStatus, "accepted", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var displayName = item.TryGetProperty("displayName", out var np) ? np.GetString()?.Trim() ?? string.Empty : string.Empty;
            if (string.IsNullOrWhiteSpace(displayName))
                displayName = account.DisplayName;
            var replyTo = item.TryGetProperty("replyToAddress", out var rtp) ? rtp.GetString()?.Trim() : null;
            if (string.IsNullOrWhiteSpace(replyTo))
                replyTo = null;
            var sig = item.TryGetProperty("signature", out var sp) ? sp.GetString() ?? string.Empty : string.Empty;

            list.Add(new IdentityRecord(
                Id: $"gmail-sendas:{account.Id}:{email.ToLowerInvariant()}",
                AccountId: account.Id,
                Email: email,
                Name: displayName,
                ReplyTo: replyTo,
                Signature: sig,
                IsDefault: isDefault || isPrimary,
                MaySend: true));
        }

        return list;
    }

    public async Task<string> SendMessageAsync(AccountRecord account, SendMessageRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var mime = ImapSmtpProvider.BuildMimeMessage(request);
        using var ms = new MemoryStream();
        await mime.WriteToAsync(ms, ct).ConfigureAwait(false);
        var raw = ProviderHttpHelpers.ToBase64Url(ms.ToArray());

        var payloadObj = new JsonObject { ["raw"] = raw };
        if (!string.IsNullOrWhiteSpace(request.ThreadId)
            && !request.ThreadId.StartsWith("th-local-", StringComparison.OrdinalIgnoreCase)
            && !request.ThreadId.StartsWith("th-sent-", StringComparison.OrdinalIgnoreCase)
            && !request.ThreadId.StartsWith("demo_", StringComparison.OrdinalIgnoreCase))
        {
            payloadObj["threadId"] = request.ThreadId.Trim();
        }
        var payloadJson = payloadObj.ToJsonString();
        var url = $"{_baseUrl}/users/me/messages/send";
        using var resp = await SendWithAuthRetryAsync(
            account,
            () => new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
            },
            ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw ProviderHttpHelpers.ClassifyHttpError(resp.StatusCode, body, "Gmail API");

        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? string.Empty : string.Empty;
    }

    public async Task ApplyMutationAsync(AccountRecord account, MailMutationRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        foreach (var messageId in request.MessageIds)
        {
            if (request.Kind == MailMutationKind.PermanentDelete)
            {
                var delUrl = $"{_baseUrl}/users/me/messages/{Uri.EscapeDataString(messageId)}";
                using var delResp = await SendWithAuthRetryAsync(account, () => new HttpRequestMessage(HttpMethod.Delete, delUrl), ct).ConfigureAwait(false);
                if (!delResp.IsSuccessStatusCode)
                    throw ProviderHttpHelpers.ClassifyHttpError(delResp.StatusCode, await delResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false), "Gmail API");
                continue;
            }

            if (request.Kind == MailMutationKind.Trash)
            {
                var trashUrl = $"{_baseUrl}/users/me/messages/{Uri.EscapeDataString(messageId)}/trash";
                using var trashResp = await SendWithAuthRetryAsync(account, () => new HttpRequestMessage(HttpMethod.Post, trashUrl), ct).ConfigureAwait(false);
                if (!trashResp.IsSuccessStatusCode)
                    throw ProviderHttpHelpers.ClassifyHttpError(trashResp.StatusCode, await trashResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false), "Gmail API");
                continue;
            }

            var addLabels = new JsonArray();
            var removeLabels = new JsonArray();
            switch (request.Kind)
            {
                case MailMutationKind.MarkRead:
                    removeLabels.Add("UNREAD");
                    break;
                case MailMutationKind.MarkUnread:
                    addLabels.Add("UNREAD");
                    break;
                case MailMutationKind.Star:
                    addLabels.Add("STARRED");
                    break;
                case MailMutationKind.Unstar:
                    removeLabels.Add("STARRED");
                    break;
                case MailMutationKind.Archive:
                    removeLabels.Add("INBOX");
                    break;
                case MailMutationKind.AddLabel:
                {
                    var labelId = await ResolveGmailLabelIdAsync(account, request.MailboxId, request.Label, ct).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(labelId))
                        throw new ProviderRejectedException($"Gmail label '{request.Label ?? request.MailboxId}' does not exist.");
                    addLabels.Add(labelId);
                    break;
                }
                case MailMutationKind.RemoveLabel:
                {
                    var labelId = await ResolveGmailLabelIdAsync(account, request.MailboxId, request.Label, ct).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(labelId))
                        throw new ProviderRejectedException($"Gmail label '{request.Label ?? request.MailboxId}' does not exist.");
                    removeLabels.Add(labelId);
                    break;
                }
                case MailMutationKind.MoveToMailbox:
                {
                    removeLabels.Add("INBOX");
                    var targetId = await ResolveGmailLabelIdAsync(account, request.MailboxId, request.Label, ct).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(targetId))
                        addLabels.Add(targetId);
                    break;
                }
                default:
                    throw new ProviderRejectedException($"Unsupported Gmail mutation kind '{request.Kind}'.");
            }

            var payloadJson = new JsonObject
            {
                ["addLabelIds"] = addLabels,
                ["removeLabelIds"] = removeLabels
            }.ToJsonString();
            var modifyUrl = $"{_baseUrl}/users/me/messages/{Uri.EscapeDataString(messageId)}/modify";
            using var resp = await SendWithAuthRetryAsync(
                account,
                () => new HttpRequestMessage(HttpMethod.Post, modifyUrl)
                {
                    Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
                },
                ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                throw ProviderHttpHelpers.ClassifyHttpError(resp.StatusCode, await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false), "Gmail API");
        }
    }

    public async Task<bool> TestConnectionAsync(AccountRecord account, CancellationToken ct = default)
    {
        try
        {
            using var doc = await SendGetJsonAsync(account, $"{_baseUrl}/users/me/profile", ct).ConfigureAwait(false);
            return doc.RootElement.TryGetProperty("emailAddress", out _);
        }
        catch (ProviderException)
        {
            return false;
        }
        catch (HttpRequestException)
        {
            return false;
        }
    }

    private async Task<IReadOnlyList<MailboxRecord>> GetLabelsCachedAsync(AccountRecord account, bool forceRefresh, CancellationToken ct)
    {
        if (!forceRefresh && _labelCache.TryGetValue(account.Id, out var cached))
            return cached;

        var fetched = await ListLabelsAsync(account, ct).ConfigureAwait(false);
        _labelCache[account.Id] = fetched;
        return fetched;
    }

    private async Task<string?> ResolveGmailLabelIdAsync(
        AccountRecord account,
        string? mailboxId,
        string? labelName,
        CancellationToken ct)
    {
        var candidate = !string.IsNullOrWhiteSpace(mailboxId) ? mailboxId.Trim() : labelName?.Trim();
        if (string.IsNullOrWhiteSpace(candidate))
            return null;

        // Well-known system label roles map straight to Gmail system label IDs.
        var systemId = candidate.ToLowerInvariant() switch
        {
            "inbox" => "INBOX",
            "sent" => "SENT",
            "drafts" or "draft" => "DRAFT",
            "trash" => "TRASH",
            "junk" or "spam" => "SPAM",
            "starred" => "STARRED",
            "important" => "IMPORTANT",
            "unread" => "UNREAD",
            _ => null
        };
        if (systemId is not null)
            return systemId;

        var labels = await GetLabelsCachedAsync(account, forceRefresh: false, ct).ConfigureAwait(false);
        var match = UserLabelResolver.FindMatchingLabel(labels, candidate, userLabelsOnly: false);
        if (match is not null)
            return match.Id;

        // Refresh once in case the user recently created the label in Gmail.
        labels = await GetLabelsCachedAsync(account, forceRefresh: true, ct).ConfigureAwait(false);
        match = UserLabelResolver.FindMatchingLabel(labels, candidate, userLabelsOnly: false);
        return match?.Id;
    }

    private async Task<List<MailboxRecord>> ListLabelsAsync(AccountRecord account, CancellationToken ct)
    {
        using var doc = await SendGetJsonAsync(account, $"{_baseUrl}/users/me/labels", ct).ConfigureAwait(false);
        var list = new List<MailboxRecord>();
        if (!doc.RootElement.TryGetProperty("labels", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return list;

        foreach (var lbl in arr.EnumerateArray())
        {
            var id = lbl.GetProperty("id").GetString() ?? string.Empty;
            var name = lbl.TryGetProperty("name", out var n) ? n.GetString() ?? id : id;
            var type = lbl.TryGetProperty("type", out var t) ? t.GetString() : null;
            var role = MapSystemLabelRole(id);
            if (role is null && string.Equals(type, "system", StringComparison.OrdinalIgnoreCase))
                role = id.ToLowerInvariant();
            var total = lbl.TryGetProperty("messagesTotal", out var mt) && mt.ValueKind == JsonValueKind.Number ? mt.GetInt32() : 0;
            var unread = lbl.TryGetProperty("messagesUnread", out var mu) && mu.ValueKind == JsonValueKind.Number ? mu.GetInt32() : 0;
            list.Add(new MailboxRecord(id, account.Id, name, null, role, total, unread));
        }
        return list;
    }

    private async Task<JsonDocument> SendGetJsonAsync(AccountRecord account, string url, CancellationToken ct)
    {
        using var resp = await SendWithAuthRetryAsync(account, () => new HttpRequestMessage(HttpMethod.Get, url), ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw ProviderHttpHelpers.ClassifyHttpError(resp.StatusCode, body, "Gmail API");
        return JsonDocument.Parse(body);
    }

    private async Task<HttpResponseMessage> SendWithAuthRetryAsync(
        AccountRecord account,
        Func<HttpRequestMessage> requestFactory,
        CancellationToken ct)
    {
        using var req = requestFactory();
        await ApplyBearerAsync(req, account, ct).ConfigureAwait(false);
        var resp = await SendHttpAsync(req, ct).ConfigureAwait(false);
        if (resp.StatusCode != HttpStatusCode.Unauthorized)
            return resp;

        var refreshedToken = await TryRefreshAccessTokenAsync(account, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(refreshedToken))
            return resp;

        resp.Dispose();
        using var retryReq = requestFactory();
        retryReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", refreshedToken);
        return await SendHttpAsync(retryReq, ct).ConfigureAwait(false);
    }

    private async Task<string?> TryRefreshAccessTokenAsync(AccountRecord account, CancellationToken ct)
    {
        var refreshToken = await AccountSecretKeys.GetFirstSecretAsync(
            _secrets, ct, AccountSecretKeys.OAuthRefreshTokenKeys(account.Id)).ConfigureAwait(false);
        if (string.IsNullOrEmpty(refreshToken))
            return null;

        var (clientId, clientSecret) = await AccountSecretKeys.GetOAuthClientCredentialsAsync(
            _secrets, account.Id, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(clientId))
            return null;

        GoogleOAuthTokenResult refreshed;
        try
        {
            refreshed = await GmailOAuthPkceHelper.RefreshAccessTokenAsync(
                _http, clientId, clientSecret, refreshToken, ct: ct).ConfigureAwait(false);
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
        await _secrets.SetAsync(AccountSecretKeys.OAuthAccessToken(account.Id), newAccessToken, ct).ConfigureAwait(false);

        var desktopKey = AccountSecretKeys.DesktopOAuthAccessToken(account.Id);
        if (await _secrets.GetAsync(desktopKey, ct).ConfigureAwait(false) is not null)
            await _secrets.SetAsync(desktopKey, newAccessToken, ct).ConfigureAwait(false);

        return newAccessToken;
    }

    private async Task<HttpResponseMessage> SendHttpAsync(HttpRequestMessage req, CancellationToken ct)
    {
        try
        {
            return await _http.SendAsync(req, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new ProviderTransientException($"Gmail API network error: {ex.Message}", ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new ProviderTransientException("Gmail API request timed out.", ex);
        }
    }

    private async Task ApplyBearerAsync(HttpRequestMessage req, AccountRecord account, CancellationToken ct)
    {
        var token = await AccountSecretKeys.GetFirstSecretAsync(
            _secrets, ct, AccountSecretKeys.OAuthAccessTokenKeys(account.Id)).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(token))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    private static MessageRecord ParseGmailMessage(
        JsonElement root,
        string accountId,
        IReadOnlyDictionary<string, MailboxRecord>? labelsById = null)
    {
        var id = root.GetProperty("id").GetString() ?? string.Empty;
        var threadId = root.TryGetProperty("threadId", out var tid) ? tid.GetString() ?? id : id;
        var snippet = root.TryGetProperty("snippet", out var sn) ? WebUtility.HtmlDecode(sn.GetString() ?? string.Empty) : string.Empty;
        var internalMs = root.TryGetProperty("internalDate", out var idt) && long.TryParse(idt.GetString(), out var ms)
            ? DateTimeOffset.FromUnixTimeMilliseconds(ms)
            : DateTimeOffset.UtcNow;

        var labelIds = new List<string>();
        if (root.TryGetProperty("labelIds", out var larr) && larr.ValueKind == JsonValueKind.Array)
        {
            foreach (var l in larr.EnumerateArray())
            {
                if (l.GetString() is { } s)
                    labelIds.Add(s);
            }
        }

        var isRead = !labelIds.Contains("UNREAD", StringComparer.OrdinalIgnoreCase);
        var isStarred = labelIds.Contains("STARRED", StringComparer.OrdinalIgnoreCase);

        var plainText = string.Empty;
        var htmlText = string.Empty;
        var attachments = new List<AttachmentRecord>();
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (root.TryGetProperty("payload", out var payload))
        {
            if (payload.TryGetProperty("headers", out var hdrArr) && hdrArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var h in hdrArr.EnumerateArray())
                {
                    var name = h.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty;
                    var val = h.TryGetProperty("value", out var v) ? v.GetString() ?? string.Empty : string.Empty;
                    if (!string.IsNullOrEmpty(name))
                        headers[name] = val;
                }
            }
            WalkPayload(payload, ref plainText, ref htmlText, attachments);
        }

        var from = ProviderHttpHelpers.ParseSingleEmailAddress(headers.GetValueOrDefault("From"));
        var to = ProviderHttpHelpers.ParseEmailAddressList(headers.GetValueOrDefault("To"));
        var cc = ProviderHttpHelpers.ParseEmailAddressList(headers.GetValueOrDefault("Cc"));
        var subject = headers.GetValueOrDefault("Subject", string.Empty);
        var authResults = ProviderHttpHelpers.UnfoldHeaderValue(headers.GetValueOrDefault("Authentication-Results"));
        var hasUnsub = !string.IsNullOrWhiteSpace(headers.GetValueOrDefault("List-Unsubscribe"));
        if (string.IsNullOrEmpty(plainText))
            plainText = snippet;

        var mappedLabels = new List<string>();
        var seenLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawId in labelIds)
        {
            if (string.IsNullOrWhiteSpace(rawId)
                || string.Equals(rawId, "UNREAD", StringComparison.OrdinalIgnoreCase)
                || string.Equals(rawId, "STARRED", StringComparison.OrdinalIgnoreCase)
                || string.Equals(rawId, "CHAT", StringComparison.OrdinalIgnoreCase)
                || rawId.StartsWith("CATEGORY_", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var mapped = MapSystemLabelRole(rawId);
            if (mapped is null && labelsById is not null && labelsById.TryGetValue(rawId, out var mb))
            {
                if (!string.IsNullOrWhiteSpace(mb.Role))
                    continue;
                mapped = mb.Name;
            }

            mapped ??= rawId;
            if (!string.IsNullOrWhiteSpace(mapped) && seenLabels.Add(mapped))
                mappedLabels.Add(mapped);
        }

        return new MessageRecord(
            Id: id,
            AccountId: accountId,
            ThreadId: threadId,
            From: from,
            To: to,
            Cc: cc,
            Subject: subject,
            Snippet: string.IsNullOrWhiteSpace(snippet) ? ProviderHttpHelpers.BuildSnippet(plainText) : snippet,
            BodyText: plainText,
            Date: internalMs,
            IsRead: isRead,
            IsStarred: isStarred,
            HasListUnsubscribe: hasUnsub,
            AuthResults: authResults,
            Labels: mappedLabels,
            Attachments: attachments,
            LinkHosts: ProviderHttpHelpers.ExtractLinkHosts(plainText, htmlText),
            BodyHtml: string.IsNullOrWhiteSpace(htmlText) ? null : htmlText);
    }

    private static void WalkPayload(JsonElement part, ref string plainText, ref string htmlText, List<AttachmentRecord> attachments)
    {
        var mimeType = part.TryGetProperty("mimeType", out var mt) ? mt.GetString()?.ToLowerInvariant() ?? string.Empty : string.Empty;
        var filename = part.TryGetProperty("filename", out var fn) ? fn.GetString() ?? string.Empty : string.Empty;

        if (mimeType.StartsWith("multipart/", StringComparison.Ordinal))
        {
            if (part.TryGetProperty("parts", out var subParts) && subParts.ValueKind == JsonValueKind.Array)
            {
                foreach (var sub in subParts.EnumerateArray())
                    WalkPayload(sub, ref plainText, ref htmlText, attachments);
            }
            return;
        }

        if (!part.TryGetProperty("body", out var body))
            return;

        if (!string.IsNullOrEmpty(filename) || body.TryGetProperty("attachmentId", out _))
        {
            var attId = body.TryGetProperty("attachmentId", out var ai) ? ai.GetString() ?? Guid.NewGuid().ToString("N") : Guid.NewGuid().ToString("N");
            var size = body.TryGetProperty("size", out var sz) && sz.ValueKind == JsonValueKind.Number ? sz.GetInt64() : 0L;
            attachments.Add(new AttachmentRecord(attId, string.IsNullOrEmpty(filename) ? $"attachment-{attachments.Count + 1}" : filename, mimeType, size));
            return;
        }

        var dataStr = body.TryGetProperty("data", out var d) ? d.GetString() : null;
        if (string.IsNullOrEmpty(dataStr))
            return;
        var text = Encoding.UTF8.GetString(ProviderHttpHelpers.FromBase64Url(dataStr));
        if (mimeType == "text/plain" && string.IsNullOrEmpty(plainText))
            plainText = text;
        else if (mimeType == "text/html" && string.IsNullOrEmpty(htmlText))
            htmlText = text;
    }

    private static List<ThreadRecord> BuildThreadRollups(string accountId, IReadOnlyList<MessageRecord> messages)
    {
        return messages
            .GroupBy(m => m.ThreadId, StringComparer.Ordinal)
            .Select(g =>
            {
                var ordered = g.OrderByDescending(m => m.Date).ToList();
                var latest = ordered[0];
                return new ThreadRecord(
                    Id: g.Key,
                    AccountId: accountId,
                    Subject: latest.Subject,
                    Snippet: latest.Snippet,
                    MessageCount: ordered.Count,
                    UnreadCount: ordered.Count(m => !m.IsRead),
                    IsStarred: ordered.Any(m => m.IsStarred),
                    HasAttachments: ordered.Any(m => m.Attachments.Count > 0),
                    LastMessageAt: latest.Date,
                    Labels: ordered.SelectMany(m => m.Labels).Distinct(StringComparer.OrdinalIgnoreCase).ToList());
            })
            .ToList();
    }
}
