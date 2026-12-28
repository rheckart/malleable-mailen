using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mailien.Domain;
using Mailien.Domain.Contracts;

namespace Mailien.Providers;

public sealed record JmapSseEvent(string? EventType, string Data, string? Id = null, int? RetryMs = null);

public sealed record JmapSessionInfo(
    string ApiUrl,
    string DownloadUrl,
    string UploadUrl,
    string EventSourceUrl,
    string PrimaryMailAccountId,
    IReadOnlySet<string> Capabilities);

/// <summary>
/// Incremental SSE EventSource line parser for JMAP state-change push streams.
/// </summary>
public sealed class JmapSseParser
{
    string? eventType;
    string? id;
    int? retryMs;
    readonly StringBuilder data = new();

    public JmapSseEvent? FeedLine(string? rawLine)
    {
        if (rawLine is null)
            return null;

        string line = rawLine.TrimEnd('\r');
        if (line.Length == 0)
        {
            if (data.Length == 0 && eventType is null && id is null)
                return null;

            string payload = data.ToString();
            if (payload.EndsWith('\n'))
                payload = payload[..^1];
            var evt = new JmapSseEvent(eventType, payload, id, retryMs);
            eventType = null;
            id = null;
            retryMs = null;
            _ = data.Clear();
            return evt;
        }

        if (line.StartsWith(':'))
            return null; // SSE comment / keepalive ping

        int colon = line.IndexOf(':');
        string field = colon >= 0 ? line[..colon] : line;
        string value = colon >= 0 ? line[(colon + 1)..] : string.Empty;
        if (value.StartsWith(' '))
            value = value[1..];

        switch (field)
        {
            case "event":
                eventType = value;
                break;
            case "data":
                _ = data.Append(value).Append('\n');
                break;
            case "id":
                if (!value.Contains('\0'))
                    id = value;
                break;
            case "retry":
                if (int.TryParse(value, out int ms) && ms >= 0)
                    retryMs = ms;
                break;
            default:
                break;
        }
        return null;
    }

    public static IReadOnlyList<JmapSseEvent> ParseStream(string text)
    {
        var parser = new JmapSseParser();
        var events = new List<JmapSseEvent>();
        foreach (string line in (text ?? string.Empty).Split('\n'))
        {
            var evt = parser.FeedLine(line);
            if (evt is not null)
                events.Add(evt);
        }
        var trailing = parser.FeedLine(string.Empty);
        if (trailing is not null)
            events.Add(trailing);
        return events;
    }

    public static bool IsStateChangeEvent(JmapSseEvent evt) =>
        evt.EventType is null or "state"
        && !string.IsNullOrWhiteSpace(evt.Data)
        && evt.Data.Contains("StateChange", StringComparison.OrdinalIgnoreCase);
}

public sealed class FastmailJmapProvider(HttpClient httpClient, ISecretStore secrets) : IMailProvider
{
    public const string DefaultSessionUrl = "https://api.fastmail.com/jmap/session";
    const string CoreCap = "urn:ietf:params:jmap:core";
    const string MailCap = "urn:ietf:params:jmap:mail";
    const string SubmissionCap = "urn:ietf:params:jmap:submission";

    readonly HttpClient http = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
    readonly ISecretStore secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
    readonly Dictionary<string, JmapSessionInfo> sessions = [with(StringComparer.Ordinal)];
    readonly Dictionary<string, IReadOnlyList<MailboxRecord>> mailboxCache = [with(StringComparer.Ordinal)];
    readonly Dictionary<string, IReadOnlyList<IdentityRecord>> identityCache = [with(StringComparer.Ordinal)];

    public string ProviderKind => "fastmail_jmap";

    public static string EscapePointerToken(string token) =>
        token.Replace("~", "~0", StringComparison.Ordinal)
             .Replace("/", "~1", StringComparison.Ordinal);

    /// <summary>
    /// Builds a JMAP Email/set patch supporting Labels-mode archive/label semantics.
    /// Archiving removes the Inbox mailboxId and adds Archive only if no other mailbox remains.
    /// </summary>
    public static JsonObject BuildEmailPatch(
        string mutationKind,
        IReadOnlyCollection<string> currentMailboxIds,
        string? inboxId,
        string? archiveId,
        string? trashId,
        string? targetMailboxOrLabelId = null)
    {
        var patch = new JsonObject();
        switch (mutationKind)
        {
            case MailMutationKind.MarkRead:
                patch["keywords/$seen"] = true;
                break;
            case MailMutationKind.MarkUnread:
                patch["keywords/$seen"] = null;
                break;
            case MailMutationKind.Star:
                patch["keywords/$flagged"] = true;
                break;
            case MailMutationKind.Unstar:
                patch["keywords/$flagged"] = null;
                break;
            case MailMutationKind.Trash:
                if (!string.IsNullOrWhiteSpace(trashId))
                    patch["mailboxIds"] = new JsonObject { [trashId] = true };
                break;
            case MailMutationKind.MoveToMailbox:
                if (!string.IsNullOrWhiteSpace(targetMailboxOrLabelId))
                    patch["mailboxIds"] = new JsonObject { [targetMailboxOrLabelId] = true };
                break;
            case MailMutationKind.Archive:
            {
                if (!string.IsNullOrWhiteSpace(inboxId))
                    patch[$"mailboxIds/{EscapePointerToken(inboxId)}"] = null;

                    bool hasRemaining = currentMailboxIds.Any(id =>
                    !string.IsNullOrWhiteSpace(id) && !string.Equals(id, inboxId, StringComparison.Ordinal));
                if (!hasRemaining && !string.IsNullOrWhiteSpace(archiveId))
                    patch[$"mailboxIds/{EscapePointerToken(archiveId)}"] = true;
                break;
            }
            case MailMutationKind.AddLabel:
                if (!string.IsNullOrWhiteSpace(targetMailboxOrLabelId))
                    patch[$"mailboxIds/{EscapePointerToken(targetMailboxOrLabelId)}"] = true;
                break;
            case MailMutationKind.RemoveLabel:
                if (!string.IsNullOrWhiteSpace(targetMailboxOrLabelId))
                {
                    patch[$"mailboxIds/{EscapePointerToken(targetMailboxOrLabelId)}"] = null;
                    bool hasRemaining = currentMailboxIds.Any(id =>
                        !string.IsNullOrWhiteSpace(id) && !string.Equals(id, targetMailboxOrLabelId, StringComparison.Ordinal));
                    if (!hasRemaining && !string.IsNullOrWhiteSpace(archiveId))
                        patch[$"mailboxIds/{EscapePointerToken(archiveId)}"] = true;
                }
                break;
            default:
                throw new ProviderRejectedException($"Unsupported JMAP mutation kind '{mutationKind}'.");
        }
        return patch;
    }

    public static string ResolveUriTemplate(Uri baseUri, string rawTemplate)
    {
        if (string.IsNullOrWhiteSpace(rawTemplate))
            return string.Empty;

        const string openSentinel = "__JMAP_OPEN__";
        const string closeSentinel = "__JMAP_CLOSE__";
        string protectedTpl = rawTemplate.Trim().Replace("{", openSentinel, StringComparison.Ordinal).Replace("}", closeSentinel, StringComparison.Ordinal);
        var resolved = new Uri(baseUri, protectedTpl);
        return !ProviderHttpHelpers.IsSafeEndpointUrl(resolved)
            ? throw new ProviderRejectedException($"Unsafe JMAP endpoint URL: {resolved}")
            : resolved.ToString()
            .Replace(openSentinel, "{", StringComparison.Ordinal)
            .Replace(closeSentinel, "}", StringComparison.Ordinal);
    }

    public async Task<JmapSessionInfo> DiscoverSessionAsync(AccountRecord account, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        string sessionUrl = string.IsNullOrWhiteSpace(account.ServerUrl) ? DefaultSessionUrl : account.ServerUrl.Trim();
        var sessionUri = new Uri(sessionUrl, UriKind.Absolute);
        if (!ProviderHttpHelpers.IsSafeEndpointUrl(sessionUri))
            throw new ProviderRejectedException($"Unsafe JMAP session URL: {sessionUrl}");

        using var resp = await SendWithRedirectsAsync(
            sessionUri,
            uri => new HttpRequestMessage(HttpMethod.Get, uri),
            account,
            ct).ConfigureAwait(false);
        string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw ProviderHttpHelpers.ClassifyHttpError(resp.StatusCode, json, "Fastmail JMAP");

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        string apiUrl = ResolveUriTemplate(sessionUri, root.GetProperty("apiUrl").GetString() ?? string.Empty);
        string downloadUrl = root.TryGetProperty("downloadUrl", out var dl) ? ResolveUriTemplate(sessionUri, dl.GetString() ?? string.Empty) : string.Empty;
        string uploadUrl = root.TryGetProperty("uploadUrl", out var ul) ? ResolveUriTemplate(sessionUri, ul.GetString() ?? string.Empty) : string.Empty;
        string eventSourceUrl = root.TryGetProperty("eventSourceUrl", out var es) ? ResolveUriTemplate(sessionUri, es.GetString() ?? string.Empty) : string.Empty;

        string primaryMailAccountId = string.Empty;
        if (root.TryGetProperty("primaryAccounts", out var primaries) && primaries.TryGetProperty(MailCap, out var mailAcc))
            primaryMailAccountId = mailAcc.GetString() ?? string.Empty;

        var caps = new HashSet<string>(StringComparer.Ordinal);
        if (root.TryGetProperty("capabilities", out var capsObj) && capsObj.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in capsObj.EnumerateObject())
                _ = caps.Add(p.Name);
        }

        var session = new JmapSessionInfo(apiUrl, downloadUrl, uploadUrl, eventSourceUrl, primaryMailAccountId, caps);
        sessions[account.Id] = session;
        return session;
    }

    public async Task<IReadOnlyList<IdentityRecord>> GetIdentitiesAsync(AccountRecord account, CancellationToken ct = default)
    {
        var session = await GetOrDiscoverSessionAsync(account, ct).ConfigureAwait(false);
        var payload = BuildMethodCall([CoreCap, MailCap, SubmissionCap],
            ("Identity/get", new JsonObject { ["accountId"] = session.PrimaryMailAccountId }, "id1"));
        using var doc = await PostJmapAsync(account, session.ApiUrl, payload, ct).ConfigureAwait(false);
        var resp = FindMethodResponse(doc.RootElement, "Identity/get");
        var list = new List<IdentityRecord>();
        if (resp.TryGetProperty("list", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            var raw = new List<(string Id, string Email, string Name, string? ReplyTo, string Signature)>();
            foreach (var item in arr.EnumerateArray())
            {
                string id = item.TryGetProperty("id", out var idp) ? idp.GetString() ?? string.Empty : string.Empty;
                string email = item.TryGetProperty("email", out var ep) ? ep.GetString() ?? string.Empty : string.Empty;
                string name = item.TryGetProperty("name", out var np) ? np.GetString() ?? string.Empty : string.Empty;
                string? replyTo = null;
                if (item.TryGetProperty("replyTo", out var rtp) && rtp.ValueKind == JsonValueKind.Array)
                {
                    foreach (var rItem in rtp.EnumerateArray())
                    {
                        string? rEmail = rItem.TryGetProperty("email", out var rep) ? rep.GetString()?.Trim() : null;
                        if (!string.IsNullOrWhiteSpace(rEmail))
                        {
                            replyTo = rEmail;
                            break;
                        }
                    }
                }
                string htmlSig = item.TryGetProperty("htmlSignature", out var sp) ? sp.GetString() ?? string.Empty : string.Empty;
                if (string.IsNullOrWhiteSpace(htmlSig)
                    && item.TryGetProperty("textSignature", out var tsp)
                    && tsp.GetString() is { Length: > 0 } textSig)
                {
                    htmlSig = System.Net.WebUtility.HtmlEncode(textSig)
                        .Replace("\r\n", "<br />", StringComparison.Ordinal)
                        .Replace("\n", "<br />", StringComparison.Ordinal);
                }
                raw.Add((id, email, name, replyTo, htmlSig));
            }

            bool hasAccountMatch = raw.Any(r => string.Equals(r.Email, account.Email, StringComparison.OrdinalIgnoreCase));
            for (int i = 0; i < raw.Count; i++)
            {
                var (id, email, name, replyTo, signature) = raw[i];
                bool isDefault = hasAccountMatch
                    ? string.Equals(email, account.Email, StringComparison.OrdinalIgnoreCase)
                    : i == 0;
                list.Add(new IdentityRecord(id, account.Id, email, name, replyTo, signature, isDefault, MaySend: true));
            }
        }
        identityCache[account.Id] = list;
        return list;
    }

    async Task<string> UploadBlobAsync(
        AccountRecord account,
        JmapSessionInfo session,
        byte[] content,
        string mimeType,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(session.UploadUrl))
            throw new ProviderRejectedException("JMAP session does not advertise an uploadUrl for attachments.");

        string uploadUrl = session.UploadUrl.Replace(
            "{accountId}",
            Uri.EscapeDataString(session.PrimaryMailAccountId),
            StringComparison.Ordinal);
        if (!Uri.TryCreate(uploadUrl, UriKind.Absolute, out var uploadUri) || !ProviderHttpHelpers.IsSafeEndpointUrl(uploadUri))
            throw new ProviderRejectedException($"Unsafe JMAP upload URL: {uploadUrl}");

        string sanitizedMime = string.IsNullOrWhiteSpace(mimeType) ? "application/octet-stream" : mimeType.Trim();
        using var req = new HttpRequestMessage(HttpMethod.Post, uploadUri)
        {
            Content = new ByteArrayContent(content)
        };
        if (!MediaTypeHeaderValue.TryParse(sanitizedMime, out var mediaType))
            mediaType = new MediaTypeHeaderValue("application/octet-stream");
        req.Content.Headers.ContentType = mediaType;
        await ApplyAuthHeaderAsync(req, account, ct).ConfigureAwait(false);

        using var resp = await SendHttpAsync(req, ct).ConfigureAwait(false);
        string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw ProviderHttpHelpers.ClassifyHttpError(resp.StatusCode, body, "Fastmail JMAP upload");

        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
        string? blobId = doc.RootElement.TryGetProperty("blobId", out var bid) ? bid.GetString() : null;
        return string.IsNullOrWhiteSpace(blobId)
            ? throw new ProviderRejectedException("JMAP blob upload response was missing 'blobId'.")
            : blobId;
    }

    public async Task<ProviderSyncResult> SyncAsync(AccountRecord account, string? cursor, CancellationToken ct = default)
    {
        var session = await GetOrDiscoverSessionAsync(account, ct).ConfigureAwait(false);
        string accId = session.PrimaryMailAccountId;

        var mbCall = BuildMethodCall([CoreCap, MailCap],
            ("Mailbox/get", new JsonObject { ["accountId"] = accId }, "mb"),
            ("Email/query", new JsonObject
            {
                ["accountId"] = accId,
                ["sort"] = new JsonArray(new JsonObject { ["property"] = "receivedAt", ["isAscending"] = false }),
                ["limit"] = 100
            }, "eq"),
            ("Email/get", new JsonObject
            {
                ["accountId"] = accId,
                ["#ids"] = new JsonObject { ["resultOf"] = "eq", ["name"] = "Email/query", ["path"] = "/ids" },
                ["properties"] = new JsonArray(
                    "id", "threadId", "mailboxIds", "keywords", "from", "to", "cc",
                    "subject", "receivedAt", "preview", "textBody", "htmlBody", "bodyValues",
                    "attachments", "header:Authentication-Results", "header:List-Unsubscribe"
                ),
                ["fetchTextBodyValues"] = true,
                ["fetchHTMLBodyValues"] = true
            }, "eg"));

        using var doc = await PostJmapAsync(account, session.ApiUrl, mbCall, ct).ConfigureAwait(false);
        var mailboxes = ParseMailboxes(FindMethodResponse(doc.RootElement, "Mailbox/get"), account.Id);
        mailboxCache[account.Id] = mailboxes;
        var mailboxById = mailboxes.ToDictionary(m => m.Id, m => m, StringComparer.Ordinal);

        var emailGetResp = FindMethodResponse(doc.RootElement, "Email/get");
        string? nextCursor = emailGetResp.TryGetProperty("state", out var stateEl) ? stateEl.GetString() : cursor;
        var messages = new List<MessageRecord>();
        var threadIds = new HashSet<string>(StringComparer.Ordinal);

        if (emailGetResp.TryGetProperty("list", out var emailList) && emailList.ValueKind == JsonValueKind.Array)
        {
            foreach (var em in emailList.EnumerateArray())
            {
                var msg = ParseMessage(em, account.Id, mailboxById);
                messages.Add(msg);
                if (!string.IsNullOrEmpty(msg.ThreadId))
                    _ = threadIds.Add(msg.ThreadId);
            }
        }

        // Fetch Thread/get so threads reflect server grouping
        var threads = new List<ThreadRecord>();
        if (threadIds.Count > 0)
        {
            var tIdsArr = new JsonArray();
            foreach (string tid in threadIds)
                tIdsArr.Add((JsonNode?)tid);

            var thPayload = BuildMethodCall([CoreCap, MailCap],
                ("Thread/get", new JsonObject { ["accountId"] = accId, ["ids"] = tIdsArr }, "tg"));
            using var thDoc = await PostJmapAsync(account, session.ApiUrl, thPayload, ct).ConfigureAwait(false);
            var thResp = FindMethodResponse(thDoc.RootElement, "Thread/get");
            if (thResp.TryGetProperty("list", out var thList) && thList.ValueKind == JsonValueKind.Array)
            {
                var msgById = messages.ToDictionary(m => m.Id, m => m, StringComparer.Ordinal);
                foreach (var th in thList.EnumerateArray())
                {
                    string tid = th.GetProperty("id").GetString() ?? string.Empty;
                    var thMsgs = new List<MessageRecord>();
                    if (th.TryGetProperty("emailIds", out var eids) && eids.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var eid in eids.EnumerateArray())
                        {
                            string? key = eid.GetString();
                            if (key is not null && msgById.TryGetValue(key, out var m))
                                thMsgs.Add(m);
                        }
                    }
                    if (thMsgs.Count == 0)
                        thMsgs = [.. messages.Where(m => m.ThreadId == tid)];
                    if (thMsgs.Count == 0)
                        continue;

                    var latest = thMsgs.OrderByDescending(m => m.Date).First();
                    var labels = thMsgs.SelectMany(m => m.Labels).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    threads.Add(new ThreadRecord(
                        Id: tid,
                        AccountId: account.Id,
                        Subject: latest.Subject,
                        Snippet: latest.Snippet,
                        MessageCount: thMsgs.Count,
                        UnreadCount: thMsgs.Count(m => !m.IsRead),
                        IsStarred: thMsgs.Any(m => m.IsStarred),
                        HasAttachments: thMsgs.Any(m => m.Attachments.Count > 0),
                        LastMessageAt: latest.Date,
                        Labels: labels));
                }
            }
        }

        return new ProviderSyncResult(
            AccountId: account.Id,
            NextCursor: nextCursor,
            Mailboxes: mailboxes,
            Threads: threads,
            Messages: messages,
            DeletedMessageIds: [],
            FullSync: string.IsNullOrWhiteSpace(cursor));
    }

    public async Task<MessageRecord?> GetMessageAsync(AccountRecord account, string messageId, CancellationToken ct = default)
    {
        var session = await GetOrDiscoverSessionAsync(account, ct).ConfigureAwait(false);
        var mailboxes = await GetMailboxesCachedAsync(account, session, ct).ConfigureAwait(false);
        var mailboxById = mailboxes.ToDictionary(m => m.Id, m => m, StringComparer.Ordinal);

        var payload = BuildMethodCall([CoreCap, MailCap],
            ("Email/get", new JsonObject
            {
                ["accountId"] = session.PrimaryMailAccountId,
                ["ids"] = new JsonArray(messageId),
                ["fetchTextBodyValues"] = true,
                ["fetchHTMLBodyValues"] = true
            }, "g1"));

        using var doc = await PostJmapAsync(account, session.ApiUrl, payload, ct).ConfigureAwait(false);
        var resp = FindMethodResponse(doc.RootElement, "Email/get");
        if (resp.TryGetProperty("list", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in list.EnumerateArray())
                return ParseMessage(item, account.Id, mailboxById);
        }
        return null;
    }

    public async Task<byte[]?> DownloadAttachmentAsync(AccountRecord account, string messageId, string attachmentId, CancellationToken ct = default)
    {
        var session = await GetOrDiscoverSessionAsync(account, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(session.DownloadUrl))
            return null;

        string url = session.DownloadUrl
            .Replace("{accountId}", Uri.EscapeDataString(session.PrimaryMailAccountId), StringComparison.Ordinal)
            .Replace("{blobId}", Uri.EscapeDataString(attachmentId), StringComparison.Ordinal)
            .Replace("{name}", Uri.EscapeDataString("attachment"), StringComparison.Ordinal)
            .Replace("{type}", Uri.EscapeDataString("application/octet-stream"), StringComparison.Ordinal);

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        await ApplyAuthHeaderAsync(req, account, ct).ConfigureAwait(false);
        using var resp = await SendHttpAsync(req, ct).ConfigureAwait(false);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            return null;
        return !resp.IsSuccessStatusCode
            ? throw ProviderHttpHelpers.ClassifyHttpError(resp.StatusCode, await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false), "Fastmail JMAP")
            : await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
    }

    public async Task<string> SendMessageAsync(AccountRecord account, SendMessageRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var session = await GetOrDiscoverSessionAsync(account, ct).ConfigureAwait(false);
        var mailboxes = await GetMailboxesCachedAsync(account, session, ct).ConfigureAwait(false);
        var sentBox = mailboxes.FirstOrDefault(m => string.Equals(m.Role, "sent", StringComparison.OrdinalIgnoreCase));

        var emailObj = new JsonObject
        {
            ["from"] = ToJmapAddresses([request.From]),
            ["to"] = ToJmapAddresses(request.To),
            ["cc"] = ToJmapAddresses(request.Cc),
            ["bcc"] = ToJmapAddresses(request.Bcc),
            ["subject"] = request.Subject,
            ["bodyValues"] = new JsonObject
            {
                ["text"] = new JsonObject { ["value"] = request.BodyText }
            },
            ["textBody"] = new JsonArray(
                new JsonObject { ["partId"] = "text", ["type"] = "text/plain" }
            )
        };

        if (!string.IsNullOrEmpty(request.BodyHtml))
        {
            emailObj["bodyValues"]!.AsObject()["html"] = new JsonObject { ["value"] = request.BodyHtml };
            emailObj["htmlBody"] = new JsonArray(
                new JsonObject { ["partId"] = "html", ["type"] = "text/html" }
            );
        }

        if (sentBox is not null)
            emailObj["mailboxIds"] = new JsonObject { [sentBox.Id] = true };
        emailObj["keywords"] = new JsonObject { ["$seen"] = true };
        if (request.ReplyTo is not null && !string.IsNullOrWhiteSpace(request.ReplyTo.Email))
            emailObj["replyTo"] = ToJmapAddresses([request.ReplyTo]);
        if (!string.IsNullOrWhiteSpace(request.InReplyTo))
            emailObj["inReplyTo"] = new JsonArray(request.InReplyTo);
        if (!string.IsNullOrWhiteSpace(request.References))
            emailObj["references"] = new JsonArray(request.References);

        if (request.Attachments is { Count: > 0 })
        {
            var attachmentsArr = new JsonArray();
            foreach (var att in request.Attachments)
            {
                string blobId = await UploadBlobAsync(account, session, att.Content, att.MimeType, ct).ConfigureAwait(false);
                var attObj = new JsonObject
                {
                    ["blobId"] = blobId,
                    ["type"] = string.IsNullOrWhiteSpace(att.MimeType) ? "application/octet-stream" : att.MimeType.Trim(),
                    ["name"] = string.IsNullOrWhiteSpace(att.Filename) ? "attachment" : att.Filename.Trim(),
                    ["disposition"] = att.IsInline ? "inline" : "attachment"
                };
                if (att.IsInline && !string.IsNullOrWhiteSpace(att.ContentId))
                    attObj["cid"] = att.ContentId.Trim();
                attachmentsArr.Add((JsonNode)attObj);
            }
            emailObj["attachments"] = attachmentsArr;
        }

        string? resolvedIdentityId = request.IdentityId?.Trim();
        if (string.IsNullOrWhiteSpace(resolvedIdentityId))
        {
            if (!identityCache.TryGetValue(account.Id, out var identities))
            {
                try
                {
                    identities = await GetIdentitiesAsync(account, ct).ConfigureAwait(false);
                }
                catch (ProviderException)
                {
                    identities = null;
                }
            }

            if (identities is { Count: > 0 })
            {
                var matched = identities.FirstOrDefault(i => string.Equals(i.Email, request.From.Email, StringComparison.OrdinalIgnoreCase))
                              ?? identities.FirstOrDefault(i => i.IsDefault)
                              ?? identities[0];
                resolvedIdentityId = matched.Id;
            }
        }

        var submissionObj = new JsonObject
        {
            ["identityId"] = string.IsNullOrWhiteSpace(resolvedIdentityId) ? "default" : resolvedIdentityId,
            ["emailId"] = "#draft1"
        };

        var payload = BuildMethodCall(
            [CoreCap, MailCap, SubmissionCap],
            ("Email/set", new JsonObject
            {
                ["accountId"] = session.PrimaryMailAccountId,
                ["create"] = new JsonObject { ["draft1"] = emailObj }
            }, "c1"),
            ("EmailSubmission/set", new JsonObject
            {
                ["accountId"] = session.PrimaryMailAccountId,
                ["create"] = new JsonObject { ["sub1"] = submissionObj }
            }, "s1"));

        using var doc = await PostJmapAsync(account, session.ApiUrl, payload, ct).ConfigureAwait(false);
        var setResp = FindMethodResponse(doc.RootElement, "Email/set");
        if (setResp.TryGetProperty("notCreated", out var notCreated) && notCreated.TryGetProperty("draft1", out var err))
            throw new ProviderRejectedException($"JMAP Email/set create failed: {err.GetRawText()}");

        var subResp = FindMethodResponse(doc.RootElement, "EmailSubmission/set");
        if (subResp.TryGetProperty("notCreated", out var subErrs) && subErrs.TryGetProperty("sub1", out var serr))
            throw new ProviderRejectedException($"JMAP EmailSubmission/set failed: {serr.GetRawText()}");

        return setResp.TryGetProperty("created", out var created)
            && created.TryGetProperty("draft1", out var draftObj)
            && draftObj.TryGetProperty("id", out var idEl)
            ? idEl.GetString() ?? string.Empty
            : string.Empty;
    }

    public async Task ApplyMutationAsync(AccountRecord account, MailMutationRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.MessageIds.Count == 0)
            return;

        var session = await GetOrDiscoverSessionAsync(account, ct).ConfigureAwait(false);
        if (request.Kind == MailMutationKind.PermanentDelete)
        {
            var destroyIds = new JsonArray();
            foreach (string id in request.MessageIds)
                destroyIds.Add((JsonNode?)id);

            var destroyPayload = BuildMethodCall([CoreCap, MailCap],
                ("Email/set", new JsonObject
                {
                    ["accountId"] = session.PrimaryMailAccountId,
                    ["destroy"] = destroyIds
                }, "d1"));

            using var destroyDoc = await PostJmapAsync(account, session.ApiUrl, destroyPayload, ct).ConfigureAwait(false);
            var destroyResp = FindMethodResponse(destroyDoc.RootElement, "Email/set");
            if (destroyResp.TryGetProperty("notDestroyed", out var notDestroyed) && notDestroyed.ValueKind == JsonValueKind.Object && notDestroyed.EnumerateObject().Any())
                throw new ProviderRejectedException($"JMAP destroy rejected: {notDestroyed.GetRawText()}");
            return;
        }

        var mailboxes = await GetMailboxesCachedAsync(account, session, ct).ConfigureAwait(false);
        string? inboxId = mailboxes.FirstOrDefault(m => string.Equals(m.Role, "inbox", StringComparison.OrdinalIgnoreCase))?.Id;
        string? archiveId = mailboxes.FirstOrDefault(m => string.Equals(m.Role, "archive", StringComparison.OrdinalIgnoreCase))?.Id;
        string? trashId = mailboxes.FirstOrDefault(m => string.Equals(m.Role, "trash", StringComparison.OrdinalIgnoreCase))?.Id;
        string? targetId = request.MailboxId;
        if (request.Kind is MailMutationKind.AddLabel or MailMutationKind.RemoveLabel or MailMutationKind.MoveToMailbox)
        {
            string? lookupKey = !string.IsNullOrWhiteSpace(targetId) ? targetId : request.Label;
            if (!string.IsNullOrWhiteSpace(lookupKey))
            {
                var matched = UserLabelResolver.FindMatchingLabel(mailboxes, lookupKey, userLabelsOnly: false);
                if (matched is null)
                {
                    // Refresh mailbox cache once in case the label/folder was recently added in Fastmail.
                    _ = mailboxCache.Remove(account.Id);
                    mailboxes = await GetMailboxesCachedAsync(account, session, ct).ConfigureAwait(false);
                    matched = UserLabelResolver.FindMatchingLabel(mailboxes, lookupKey, userLabelsOnly: false);
                }

                targetId = matched?.Id
                    ?? throw new ProviderRejectedException($"Fastmail mailbox/label '{lookupKey}' does not exist.");
            }
        }

        // Fetch current mailboxIds for accurate Labels-mode archive/remove_label behavior.
        var currentMailboxes = new Dictionary<string, IReadOnlyCollection<string>>(StringComparer.Ordinal);
        if (request.Kind is MailMutationKind.Archive or MailMutationKind.RemoveLabel)
        {
            var idArr = new JsonArray();
            foreach (string id in request.MessageIds)
                idArr.Add((JsonNode?)id);

            var fetchPayload = BuildMethodCall([CoreCap, MailCap],
                ("Email/get", new JsonObject
                {
                    ["accountId"] = session.PrimaryMailAccountId,
                    ["ids"] = idArr,
                    ["properties"] = new JsonArray("id", "mailboxIds")
                }, "f1"));

            using var fetchDoc = await PostJmapAsync(account, session.ApiUrl, fetchPayload, ct).ConfigureAwait(false);
            var fetchResp = FindMethodResponse(fetchDoc.RootElement, "Email/get");
            if (fetchResp.TryGetProperty("list", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in list.EnumerateArray())
                {
                    string mid = item.GetProperty("id").GetString() ?? string.Empty;
                    var boxes = new List<string>();
                    if (item.TryGetProperty("mailboxIds", out var mbs) && mbs.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var prop in mbs.EnumerateObject())
                        {
                            if (prop.Value.ValueKind == JsonValueKind.True)
                                boxes.Add(prop.Name);
                        }
                    }
                    currentMailboxes[mid] = boxes;
                }
            }
        }

        var updates = new JsonObject();
        foreach (string msgId in request.MessageIds)
        {
            var existing = currentMailboxes.GetValueOrDefault(msgId, []);
            updates[msgId] = BuildEmailPatch(request.Kind, existing, inboxId, archiveId, trashId, targetId);
        }

        var patchPayload = BuildMethodCall([CoreCap, MailCap],
            ("Email/set", new JsonObject
            {
                ["accountId"] = session.PrimaryMailAccountId,
                ["update"] = updates
            }, "u1"));

        using var doc = await PostJmapAsync(account, session.ApiUrl, patchPayload, ct).ConfigureAwait(false);
        var setResp = FindMethodResponse(doc.RootElement, "Email/set");
        if (setResp.TryGetProperty("notUpdated", out var notUpdated) && notUpdated.ValueKind == JsonValueKind.Object && notUpdated.EnumerateObject().Any())
            throw new ProviderRejectedException($"JMAP update rejected: {notUpdated.GetRawText()}");
    }

    public async Task<bool> TestConnectionAsync(AccountRecord account, CancellationToken ct = default)
    {
        try
        {
            var session = await DiscoverSessionAsync(account, ct).ConfigureAwait(false);
            return !string.IsNullOrWhiteSpace(session.PrimaryMailAccountId);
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

    public async Task WatchStateChangesAsync(
        AccountRecord account,
        Func<CancellationToken, Task> onStateChanged,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(onStateChanged);

        using var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            AllowAutoRedirect = false
        };
        using var sseClient = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        sseClient.DefaultRequestHeaders.UserAgent.ParseAdd("Mailien/1.0");

        var backoff = TimeSpan.FromSeconds(2);
        var maxBackoff = TimeSpan.FromSeconds(60);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var session = await GetOrDiscoverSessionAsync(account, ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(session.EventSourceUrl))
                    return;

                string sseUrl = session.EventSourceUrl
                    .Replace("{types}", "Email,Mailbox", StringComparison.Ordinal)
                    .Replace("{closeafter}", "no", StringComparison.Ordinal)
                    .Replace("{ping}", "60", StringComparison.Ordinal);

                if (!Uri.TryCreate(sseUrl, UriKind.Absolute, out var startUri) || !ProviderHttpHelpers.IsSafeEndpointUrl(startUri))
                    return;

                using var resp = await SendSseGetWithRedirectsAsync(sseClient, startUri, account, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    string errBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    throw ProviderHttpHelpers.ClassifyHttpError(resp.StatusCode, errBody, "Fastmail JMAP SSE");
                }

                backoff = TimeSpan.FromSeconds(2);
                await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                var parser = new JmapSseParser();

                while (!ct.IsCancellationRequested)
                {
                    string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                    if (line is null)
                        break;

                    var evt = parser.FeedLine(line);
                    if (evt is not null && JmapSseParser.IsStateChangeEvent(evt))
                        await onStateChanged(ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (ProviderAuthException)
            {
                return;
            }
            catch (Exception ex) when (ex is ProviderTransientException or HttpRequestException or IOException or TimeoutException or ProviderRejectedException)
            {
                // Transient disconnect or upstream interruption: back off and reconnect.
            }

            try
            {
                await Task.Delay(backoff, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            backoff = TimeSpan.FromSeconds(Math.Min(maxBackoff.TotalSeconds, backoff.TotalSeconds * 2));
        }
    }

    async Task<HttpResponseMessage> SendSseGetWithRedirectsAsync(
        HttpClient client,
        Uri startUri,
        AccountRecord account,
        CancellationToken ct)
    {
        var currentUri = startUri;
        for (int hop = 0; hop <= 5; hop++)
        {
            if (!ProviderHttpHelpers.IsSafeEndpointUrl(currentUri))
                throw new ProviderRejectedException($"Unsafe Fastmail JMAP SSE URL: {currentUri}");

            using var req = new HttpRequestMessage(HttpMethod.Get, currentUri);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            req.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
            await ApplyAuthHeaderAsync(req, account, ct).ConfigureAwait(false);

            var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (resp.StatusCode is System.Net.HttpStatusCode.MovedPermanently
                    or System.Net.HttpStatusCode.Found
                    or System.Net.HttpStatusCode.SeeOther
                    or System.Net.HttpStatusCode.TemporaryRedirect
                    or System.Net.HttpStatusCode.PermanentRedirect
                && resp.Headers.Location is { } loc
                && hop < 5)
            {
                var nextUri = loc.IsAbsoluteUri ? loc : new Uri(currentUri, loc);
                resp.Dispose();
                if (!ProviderHttpHelpers.IsSafeEndpointUrl(nextUri))
                    throw new ProviderRejectedException($"Fastmail JMAP SSE redirected to an unsafe URL: {nextUri}");
                currentUri = nextUri;
                continue;
            }
            return resp;
        }
        throw new ProviderRejectedException("Fastmail JMAP SSE exceeded maximum redirect count (5).");
    }

    async Task<JmapSessionInfo> GetOrDiscoverSessionAsync(AccountRecord account, CancellationToken ct) => sessions.TryGetValue(account.Id, out var cached) ? cached : await DiscoverSessionAsync(account, ct).ConfigureAwait(false);

    async Task<IReadOnlyList<MailboxRecord>> GetMailboxesCachedAsync(AccountRecord account, JmapSessionInfo session, CancellationToken ct)
    {
        if (mailboxCache.TryGetValue(account.Id, out var cached))
            return cached;

        var payload = BuildMethodCall([CoreCap, MailCap],
            ("Mailbox/get", new JsonObject { ["accountId"] = session.PrimaryMailAccountId }, "mb"));
        using var doc = await PostJmapAsync(account, session.ApiUrl, payload, ct).ConfigureAwait(false);
        var parsed = ParseMailboxes(FindMethodResponse(doc.RootElement, "Mailbox/get"), account.Id);
        mailboxCache[account.Id] = parsed;
        return parsed;
    }

    async Task<JsonDocument> PostJmapAsync(AccountRecord account, string apiUrl, JsonObject payload, CancellationToken ct)
    {
        string jsonPayload = payload.ToJsonString();
        using var resp = await SendWithRedirectsAsync(
            new Uri(apiUrl, UriKind.Absolute),
            uri => new HttpRequestMessage(HttpMethod.Post, uri)
            {
                Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json")
            },
            account,
            ct).ConfigureAwait(false);
        string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return !resp.IsSuccessStatusCode
            ? throw ProviderHttpHelpers.ClassifyHttpError(resp.StatusCode, body, "Fastmail JMAP")
            : JsonDocument.Parse(body);
    }

    async Task<HttpResponseMessage> SendWithRedirectsAsync(
        Uri startUri,
        Func<Uri, HttpRequestMessage> requestFactory,
        AccountRecord account,
        CancellationToken ct)
    {
        var currentUri = startUri;
        for (int hop = 0; hop <= 5; hop++)
        {
            if (!ProviderHttpHelpers.IsSafeEndpointUrl(currentUri))
                throw new ProviderRejectedException($"Unsafe Fastmail JMAP URL: {currentUri}");

            using var req = requestFactory(currentUri);
            await ApplyAuthHeaderAsync(req, account, ct).ConfigureAwait(false);
            var resp = await SendHttpAsync(req, ct).ConfigureAwait(false);
            if (resp.StatusCode is System.Net.HttpStatusCode.MovedPermanently
                    or System.Net.HttpStatusCode.Found
                    or System.Net.HttpStatusCode.SeeOther
                    or System.Net.HttpStatusCode.TemporaryRedirect
                    or System.Net.HttpStatusCode.PermanentRedirect
                && resp.Headers.Location is { } loc
                && hop < 5)
            {
                var nextUri = loc.IsAbsoluteUri ? loc : new Uri(currentUri, loc);
                resp.Dispose();
                if (!ProviderHttpHelpers.IsSafeEndpointUrl(nextUri))
                    throw new ProviderRejectedException($"Fastmail JMAP redirected to an unsafe URL: {nextUri}");
                currentUri = nextUri;
                continue;
            }
            return resp;
        }
        throw new ProviderRejectedException("Fastmail JMAP exceeded maximum redirect count (5).");
    }

    async Task<HttpResponseMessage> SendHttpAsync(HttpRequestMessage req, CancellationToken ct)
    {
        try
        {
            return await http.SendAsync(req, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new ProviderTransientException($"Fastmail JMAP network error: {ex.Message}", ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new ProviderTransientException("Fastmail JMAP request timed out.", ex);
        }
    }

    async Task ApplyAuthHeaderAsync(HttpRequestMessage req, AccountRecord account, CancellationToken ct)
    {
        string? token = await AccountSecretKeys.GetFirstSecretAsync(
            this.secrets, ct, AccountSecretKeys.JmapTokenKeys(account.Id)).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(token))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return;
        }
        string? appPw = await AccountSecretKeys.GetFirstSecretAsync(
            this.secrets, ct, AccountSecretKeys.FastmailAppPasswordKeys(account.Id)).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(appPw))
        {
            string creds = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{account.Email}:{appPw}"));
            req.Headers.Authorization = new AuthenticationHeaderValue("Basic", creds);
        }
    }

    static JsonObject BuildMethodCall(string[] capabilities, params (string Method, JsonObject Args, string CallId)[] calls)
    {
        var usingArr = new JsonArray();
        foreach (string cap in capabilities)
            usingArr.Add((JsonNode?)cap);

        var methodCalls = new JsonArray();
        foreach (var (method, args, callId) in calls)
            methodCalls.Add((JsonNode)new JsonArray(method, args, callId));

        return new JsonObject
        {
            ["using"] = usingArr,
            ["methodCalls"] = methodCalls
        };
    }

    static JsonElement FindMethodResponse(JsonElement root, string methodName)
    {
        if (root.TryGetProperty("methodResponses", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in arr.EnumerateArray())
            {
                if (entry.ValueKind == JsonValueKind.Array && entry.GetArrayLength() >= 2)
                {
                    string? name = entry[0].GetString();
                    if (string.Equals(name, "error", StringComparison.OrdinalIgnoreCase))
                        throw new ProviderRejectedException($"JMAP method error: {entry[1].GetRawText()}");
                    if (string.Equals(name, methodName, StringComparison.Ordinal))
                        return entry[1];
                }
            }
        }
        throw new ProviderRejectedException($"JMAP response missing '{methodName}'.");
    }

    static List<MailboxRecord> ParseMailboxes(JsonElement resp, string accountId)
    {
        var list = new List<MailboxRecord>();
        if (!resp.TryGetProperty("list", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return list;

        foreach (var mb in arr.EnumerateArray())
        {
            string id = mb.GetProperty("id").GetString() ?? string.Empty;
            string name = mb.TryGetProperty("name", out var np) ? np.GetString() ?? id : id;
            string? parentId = mb.TryGetProperty("parentId", out var pp) && pp.ValueKind == JsonValueKind.String ? pp.GetString() : null;
            string? role = mb.TryGetProperty("role", out var rp) && rp.ValueKind == JsonValueKind.String ? rp.GetString() : null;
            int total = mb.TryGetProperty("totalEmails", out var tp) && tp.ValueKind == JsonValueKind.Number ? tp.GetInt32() : 0;
            int unread = mb.TryGetProperty("unreadEmails", out var up) && up.ValueKind == JsonValueKind.Number ? up.GetInt32() : 0;
            uint order = mb.TryGetProperty("sortOrder", out var sp) && sp.ValueKind == JsonValueKind.Number ? sp.GetUInt32() : 0u;
            bool subscribed = !mb.TryGetProperty("isSubscribed", out var isSub) || isSub.ValueKind != JsonValueKind.False;
            list.Add(new MailboxRecord(id, accountId, name, parentId, role, total, unread, order, subscribed));
        }
        return list;
    }

    static MessageRecord ParseMessage(JsonElement em, string accountId, Dictionary<string, MailboxRecord> mailboxById)
    {
        string id = em.GetProperty("id").GetString() ?? string.Empty;
        string threadId = em.TryGetProperty("threadId", out var tid) ? tid.GetString() ?? id : id;
        string subject = em.TryGetProperty("subject", out var sub) ? sub.GetString() ?? string.Empty : string.Empty;
        string preview = em.TryGetProperty("preview", out var prv) ? prv.GetString() ?? string.Empty : string.Empty;
        var date = em.TryGetProperty("receivedAt", out var dt) && DateTimeOffset.TryParse(dt.GetString(), out var parsedDt)
            ? parsedDt
            : DateTimeOffset.UtcNow;

        var fromList = em.TryGetProperty("from", out var fr) ? ParseAddresses(fr) : [];
        var from = fromList.Count > 0 ? fromList[0] : new EmailAddress(string.Empty, string.Empty);
        var to = em.TryGetProperty("to", out var toEl) ? ParseAddresses(toEl) : [];
        var cc = em.TryGetProperty("cc", out var ccEl) ? ParseAddresses(ccEl) : [];

        bool isRead = false;
        bool isStarred = false;
        if (em.TryGetProperty("keywords", out var kw) && kw.ValueKind == JsonValueKind.Object)
        {
            isRead = kw.TryGetProperty("$seen", out var s) && s.ValueKind == JsonValueKind.True;
            isStarred = kw.TryGetProperty("$flagged", out var f) && f.ValueKind == JsonValueKind.True;
        }

        var labels = new List<string>();
        var seenLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (em.TryGetProperty("mailboxIds", out var mbs) && mbs.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in mbs.EnumerateObject())
            {
                if (p.Value.ValueKind != JsonValueKind.True)
                    continue;
                string labelValue = mailboxById.TryGetValue(p.Name, out var mb)
                    ? string.IsNullOrWhiteSpace(mb.Role)
                        ? UserLabelResolver.BuildMailboxPath(mb, mailboxById)
                        : mb.Role.ToLowerInvariant()
                    : p.Name;
                if (!string.IsNullOrWhiteSpace(labelValue) && seenLabels.Add(labelValue))
                    labels.Add(labelValue);
            }
        }

        string bodyText = ExtractBodyValue(em, "textBody");
        string bodyHtml = ExtractBodyValue(em, "htmlBody");
        if (string.IsNullOrEmpty(bodyText))
            bodyText = preview;

        string authResults = em.TryGetProperty("header:Authentication-Results", out var ar)
            ? ProviderHttpHelpers.UnfoldHeaderValue(ar.GetString())
            : string.Empty;
        string listUnsub = em.TryGetProperty("header:List-Unsubscribe", out var lu)
            ? ProviderHttpHelpers.UnfoldHeaderValue(lu.GetString())
            : string.Empty;

        var attachments = new List<AttachmentRecord>();
        if (em.TryGetProperty("attachments", out var atts) && atts.ValueKind == JsonValueKind.Array)
        {
            foreach (var att in atts.EnumerateArray())
            {
                string blobId = att.TryGetProperty("blobId", out var b) ? b.GetString() ?? Guid.NewGuid().ToString("N") : Guid.NewGuid().ToString("N");
                string fname = att.TryGetProperty("name", out var n) ? n.GetString() ?? "attachment" : "attachment";
                string mime = att.TryGetProperty("type", out var t) ? t.GetString() ?? "application/octet-stream" : "application/octet-stream";
                long size = att.TryGetProperty("size", out var sz) && sz.ValueKind == JsonValueKind.Number ? sz.GetInt64() : 0L;
                bool inline = att.TryGetProperty("disposition", out var dp) && string.Equals(dp.GetString(), "inline", StringComparison.OrdinalIgnoreCase);
                attachments.Add(new AttachmentRecord(blobId, fname, mime, size, inline));
            }
        }

        return new MessageRecord(
            Id: id,
            AccountId: accountId,
            ThreadId: threadId,
            From: from,
            To: to,
            Cc: cc,
            Subject: subject,
            Snippet: string.IsNullOrWhiteSpace(preview) ? ProviderHttpHelpers.BuildSnippet(bodyText) : preview,
            BodyText: bodyText,
            Date: date,
            IsRead: isRead,
            IsStarred: isStarred,
            HasListUnsubscribe: !string.IsNullOrWhiteSpace(listUnsub),
            AuthResults: authResults,
            Labels: labels,
            Attachments: attachments,
            LinkHosts: ProviderHttpHelpers.ExtractLinkHosts(bodyText, bodyHtml),
            BodyHtml: string.IsNullOrWhiteSpace(bodyHtml) ? null : bodyHtml);
    }

    static string ExtractBodyValue(JsonElement em, string partListProp)
    {
        if (!em.TryGetProperty("bodyValues", out var bv) || bv.ValueKind != JsonValueKind.Object)
            return string.Empty;
        if (!em.TryGetProperty(partListProp, out var parts) || parts.ValueKind != JsonValueKind.Array)
            return string.Empty;

        foreach (var part in parts.EnumerateArray())
        {
            if (part.TryGetProperty("partId", out var pidEl))
            {
                string? pid = pidEl.GetString();
                if (pid is not null && bv.TryGetProperty(pid, out var valObj) && valObj.TryGetProperty("value", out var val))
                    return val.GetString() ?? string.Empty;
            }
        }
        return string.Empty;
    }

    static List<EmailAddress> ParseAddresses(JsonElement arr)
    {
        var list = new List<EmailAddress>();
        if (arr.ValueKind != JsonValueKind.Array)
            return list;
        foreach (var item in arr.EnumerateArray())
        {
            string name = item.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? string.Empty : string.Empty;
            string email = item.TryGetProperty("email", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() ?? string.Empty : string.Empty;
            if (!string.IsNullOrWhiteSpace(email) || !string.IsNullOrWhiteSpace(name))
                list.Add(new EmailAddress(name.Trim(), email.Trim()));
        }
        return list;
    }

    static JsonArray ToJmapAddresses(IReadOnlyList<EmailAddress> addrs)
    {
        var arr = new JsonArray();
        foreach (var a in addrs)
        {
            var o = new JsonObject { ["email"] = a.Email.Trim() };
            if (!string.IsNullOrWhiteSpace(a.Name))
                o["name"] = a.Name.Trim();
            arr.Add((JsonNode)o);
        }
        return arr;
    }
}
