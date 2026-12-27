using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mailien.Domain;
using Mailien.Domain.Contracts;
using Xunit;

namespace Mailien.Providers.Tests;

public sealed class ProvidersTests
{
    static AccountRecord MakeAccount(string id, string provider, string email = "maya@example.com", string? serverUrl = null) =>
        new(id, email, "Maya", provider, serverUrl, email, true, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    [Fact]
    public async Task InMemorySecretStore_And_LinuxSecretServiceFallback_RoundTrip()
    {
        var mem = new InMemorySecretStore();
        await mem.SetAsync("acc1:token", "secret-123");
        Assert.Equal("secret-123", await mem.GetAsync("acc1:token"));
        await mem.DeleteAsync("acc1:token");
        Assert.Null(await mem.GetAsync("acc1:token"));

        var fallback = new InMemorySecretStore();
        await using var linux = new LinuxSecretServiceStore(fallback);
        // Should never throw even when Secret Service / D-Bus is absent or headless.
        await linux.SetAsync("k1", "v1");
        Assert.Equal("v1", await linux.GetAsync("k1"));
        await linux.DeleteAsync("k1");
        Assert.Null(await linux.GetAsync("k1"));
    }

    [Fact]
    public void FastmailJmap_BuildEmailPatch_LabelsModeArchiveAndPointerEscaping()
    {
        // Only in Inbox -> removes Inbox AND adds Archive.
        var inboxOnly = FastmailJmapProvider.BuildEmailPatch(
            MailMutationKind.Archive, ["mb/inbox"], "mb/inbox", "mb~archive", "mb/trash");
        Assert.True(inboxOnly["mailboxIds/mb~1inbox"] is null);
        Assert.True(inboxOnly["mailboxIds/mb~0archive"]!.GetValue<bool>());

        // In Inbox + Work label -> removes Inbox, preserves Work, does NOT add Archive.
        var withLabel = FastmailJmapProvider.BuildEmailPatch(
            MailMutationKind.Archive, ["mb/inbox", "mb/work"], "mb/inbox", "mb~archive", "mb/trash");
        Assert.True(withLabel["mailboxIds/mb~1inbox"] is null);
        Assert.False(withLabel.ContainsKey("mailboxIds/mb~0archive"));
    }

    [Fact]
    public async Task FastmailJmap_Sync_Send_And_Archive_WorkAgainstMockHttp()
    {
        var secrets = new InMemorySecretStore();
        await secrets.SetAsync("fm1:jmap_token", "fm-tok");

        var handler = new MockHttpMessageHandler((req, body) =>
        {
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/jmap/session")
            {
                return MockHttpMessageHandler.JsonResponse(/*lang=json,strict*/ """
                {
                  "apiUrl": "https://api.fastmail.com/jmap/api/",
                  "downloadUrl": "https://api.fastmail.com/jmap/download/{accountId}/{blobId}/{name}?type={type}",
                  "uploadUrl": "https://api.fastmail.com/jmap/upload/{accountId}/",
                  "eventSourceUrl": "https://api.fastmail.com/jmap/eventsource/",
                  "primaryAccounts": { "urn:ietf:params:jmap:mail": "u123" },
                  "capabilities": { "urn:ietf:params:jmap:core": {}, "urn:ietf:params:jmap:mail": {}, "urn:ietf:params:jmap:submission": {} }
                }
                """);
            }

            using var doc = JsonDocument.Parse(body);
            var calls = doc.RootElement.GetProperty("methodCalls");
            var responses = new JsonArray();
            foreach (var c in calls.EnumerateArray())
            {
                string name = c[0].GetString()!;
                string callId = c[2].GetString()!;
                if (name == "Mailbox/get")
                {
                    responses.Add(new JsonArray(name, JsonNode.Parse("""
                    { "list": [
                        { "id": "mb_inbox", "name": "Inbox", "role": "inbox", "totalEmails": 1, "unreadEmails": 1 },
                        { "id": "mb_archive", "name": "Archive", "role": "archive", "totalEmails": 0, "unreadEmails": 0 },
                        { "id": "mb_sent", "name": "Sent", "role": "sent", "totalEmails": 0, "unreadEmails": 0 },
                        { "id": "mb_work", "name": "Work", "totalEmails": 1, "unreadEmails": 1 }
                    ]}
                    """), callId));
                }
                else if (name == "Email/query")
                {
                    responses.Add(new JsonArray(name, JsonNode.Parse("""{ "ids": ["e1"] }"""), callId));
                }
                else if (name == "Email/get")
                {
                    responses.Add(new JsonArray(name, JsonNode.Parse("""
                    { "state": "s42", "list": [{
                        "id": "e1", "threadId": "t1",
                        "mailboxIds": { "mb_inbox": true, "mb_work": true },
                        "keywords": {},
                        "from": [{ "name": "Alice", "email": "alice@example.org" }],
                        "to": [{ "name": "Maya", "email": "maya@fastmail.example" }],
                        "subject": "Hello JMAP",
                        "receivedAt": "2026-12-20T12:00:00Z",
                        "preview": "Body preview",
                        "textBody": [{ "partId": "p1" }],
                        "bodyValues": { "p1": { "value": "Body text https://example.org/docs" } },
                        "header:Authentication-Results": "spf=pass dkim=pass dmarc=pass",
                        "header:List-Unsubscribe": "<mailto:unsub@example.org>"
                    }]}
                    """), callId));
                }
                else if (name == "Thread/get")
                {
                    responses.Add(new JsonArray(name, JsonNode.Parse("""{ "list": [{ "id": "t1", "emailIds": ["e1"] }] }"""), callId));
                }
                else if (name == "Email/set")
                {
                    if (c[1].TryGetProperty("create", out _))
                        responses.Add(new JsonArray(name, JsonNode.Parse("""{ "created": { "draft1": { "id": "sent_e2" } } }"""), callId));
                    else
                        responses.Add(new JsonArray(name, JsonNode.Parse("""{ "updated": { "e1": null } }"""), callId));
                }
                else if (name == "EmailSubmission/set")
                {
                    responses.Add(new JsonArray(name, JsonNode.Parse("""{ "created": { "sub1": { "id": "sub_1" } } }"""), callId));
                }
            }
            return MockHttpMessageHandler.JsonResponse(new JsonObject { ["methodResponses"] = responses }.ToJsonString());
        });

        using var http = new HttpClient(handler);
        var provider = new FastmailJmapProvider(http, secrets);
        var acc = MakeAccount("fm1", "fastmail_jmap", "maya@fastmail.example", "https://api.fastmail.com/jmap/session");

        var sync = await provider.SyncAsync(acc, null);
        Assert.Equal("s42", sync.NextCursor);
        _ = Assert.Single(sync.Messages);
        _ = Assert.Single(sync.Threads);
        Assert.True(sync.Messages[0].HasListUnsubscribe);
        Assert.Contains("example.org", sync.Messages[0].LinkHosts);

        string sentId = await provider.SendMessageAsync(acc, new SendMessageRequest(
            acc.Id, "id1", new EmailAddress("Maya", acc.Email),
            [new EmailAddress("Bob", "bob@example.org")], [], [],
            "Test subject", "Hi Bob"));
        Assert.Equal("sent_e2", sentId);

        await provider.ApplyMutationAsync(acc, new MailMutationRequest(acc.Id, MailMutationKind.Archive, ["e1"]));
        string archiveCall = handler.Requests.Last().Body;
        Assert.Contains("mailboxIds/mb_inbox", archiveCall);
        Assert.DoesNotContain("mb_archive", archiveCall); // Labels-mode: kept in Work label!
    }

    [Fact]
    public void JmapSseParser_ParsesCommentsMultiLineDataAndStateEvent()
    {
        const string stream = ": keepalive\n\nevent: state\nid: 99\nretry: 5000\ndata: {\"@type\":\"StateChange\",\ndata: \"changed\":{\"u1\":{\"Email\":\"s9\"}}}\n\n";
        var events = JmapSseParser.ParseStream(stream);
        _ = Assert.Single(events);
        Assert.Equal("state", events[0].EventType);
        Assert.Equal("99", events[0].Id);
        Assert.Equal(5000, events[0].RetryMs);
        Assert.True(JmapSseParser.IsStateChangeEvent(events[0]));
        Assert.Contains("\"Email\":\"s9\"", events[0].Data);
    }

    [Fact]
    public async Task GmailOAuthPkce_And_GmailApiProvider_WorkEndToEnd()
    {
        var pkce = GmailOAuthPkceHelper.CreateChallenge();
        Assert.Equal(pkce.CodeChallenge, GmailOAuthPkceHelper.ComputeCodeChallengeS256(pkce.CodeVerifier));
        Assert.DoesNotContain('=', pkce.CodeChallenge);

        var url = GmailOAuthPkceHelper.BuildAuthorizationUrl("cid123", "http://127.0.0.1:1234/callback", pkce.CodeChallenge, pkce.State);
        Assert.Contains("code_challenge_method=S256", url.Query);
        Assert.Contains($"code_challenge={Uri.EscapeDataString(pkce.CodeChallenge)}", url.Query);

        var (cid, csec) = GmailOAuthPkceHelper.ParseClientJson(/*lang=json,strict*/ """{"installed":{"client_id":"abc","client_secret":"xyz"}}""");
        Assert.Equal("abc", cid);
        Assert.Equal("xyz", csec);

        var secrets = new InMemorySecretStore();
        await secrets.SetAsync("gm1:oauth_access_token", "gm-token");
        string bodyB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("Hello from Gmail https://mailien.dev")).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var handler = new MockHttpMessageHandler((req, _) =>
        {
            string path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/labels", StringComparison.Ordinal))
                return MockHttpMessageHandler.JsonResponse(/*lang=json,strict*/ """{"labels":[{"id":"INBOX","name":"INBOX","messagesTotal":1,"messagesUnread":1}]}""");
            if (path.EndsWith("/messages", StringComparison.Ordinal) && req.Method == HttpMethod.Get)
                return MockHttpMessageHandler.JsonResponse(/*lang=json,strict*/ """{"messages":[{"id":"m1","threadId":"th1"}],"historyId":"100"}""");
            if (path.EndsWith("/messages/m1", StringComparison.Ordinal))
            {
                return MockHttpMessageHandler.JsonResponse($$"""
                {
                  "id":"m1","threadId":"th1","snippet":"Hello from Gmail","internalDate":"1734700000000",
                  "labelIds":["INBOX","UNREAD","STARRED"],
                  "payload":{
                    "headers":[
                      {"name":"From","value":"Alice <alice@example.org>"},
                      {"name":"Subject","value":"Gmail test"},
                      {"name":"Authentication-Results","value":"spf=pass dkim=pass dmarc=pass"}
                    ],
                    "mimeType":"text/plain",
                    "body":{"data":"{{bodyB64}}"}
                  }
                }
                """);
            }

            if (path.EndsWith("/messages/send", StringComparison.Ordinal))
                return MockHttpMessageHandler.JsonResponse(/*lang=json,strict*/ """{"id":"sent_gm_1"}""");
            return path.EndsWith("/messages/m1/modify", StringComparison.Ordinal)
                ? MockHttpMessageHandler.JsonResponse(/*lang=json,strict*/ """{"id":"m1"}""")
                : MockHttpMessageHandler.JsonResponse("{}", HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var provider = new GmailApiProvider(http, secrets, "https://gmail.test/gmail/v1");
        var acc = MakeAccount("gm1", "gmail_oauth", "maya@gmail.example");

        var sync = await provider.SyncAsync(acc, null);
        Assert.Equal("100", sync.NextCursor);
        _ = Assert.Single(sync.Messages);
        Assert.False(sync.Messages[0].IsRead);
        Assert.True(sync.Messages[0].IsStarred);
        Assert.Contains("mailien.dev", sync.Messages[0].LinkHosts);

        string sentId = await provider.SendMessageAsync(acc, new SendMessageRequest(
            acc.Id, null, new EmailAddress("Maya", acc.Email),
            [new EmailAddress("Bob", "bob@example.org")], [], [],
            "Subj", "Body"));
        Assert.Equal("sent_gm_1", sentId);

        await provider.ApplyMutationAsync(acc, new MailMutationRequest(acc.Id, MailMutationKind.Archive, ["m1"]));
        Assert.Contains("INBOX", handler.Requests.Last().Body);
    }

    [Fact]
    public void LinuxSecretServiceStore_TryParseLegacyAccountKey_ParsesCanonicalAndDesktopKeys()
    {
        Assert.True(LinuxSecretServiceStore.TryParseLegacyAccountKey("acct-1:jmap_token", out string? id1, out string? k1));
        Assert.Equal("acct-1", id1);
        Assert.Equal("jmap_token", k1);

        Assert.True(LinuxSecretServiceStore.TryParseLegacyAccountKey("account_secret:acct-2:oauth_access_token", out string? id2, out string? k2));
        Assert.Equal("acct-2", id2);
        Assert.Equal("oauth_access_token", k2);

        Assert.True(LinuxSecretServiceStore.TryParseLegacyAccountKey("ns:acct-3:gmail_oauth_client", out string? id3, out string? k3));
        Assert.Equal("ns:acct-3", id3);
        Assert.Equal("gmail_oauth_client", k3);

        Assert.False(LinuxSecretServiceStore.TryParseLegacyAccountKey("_mailien_keyring_probe", out _, out _));
        Assert.False(LinuxSecretServiceStore.TryParseLegacyAccountKey("account_secret:", out _, out _));
        Assert.False(LinuxSecretServiceStore.TryParseLegacyAccountKey(":jmap_token", out _, out _));
        Assert.False(LinuxSecretServiceStore.TryParseLegacyAccountKey("acct-1:", out _, out _));
    }

    [Fact]
    public async Task AccountSecretKeys_LegacyGmailKeys_And_OAuthClientJsonFallback()
    {
        var secrets = new InMemorySecretStore();
        await secrets.SetAsync("gm-legacy:gmail_access_token", "legacy-access");
        await secrets.SetAsync("gm-legacy:gmail_refresh_token", "legacy-refresh");
        await secrets.SetAsync("gm-legacy:gmail_app_password", "legacy-app-pw");
        await secrets.SetAsync("gm-legacy:gmail_oauth_client", /*lang=json,strict*/ """{"installed":{"client_id":"legacy-cid","client_secret":"legacy-csec"}}""");

        Assert.Contains("gm-legacy:gmail_access_token", AccountSecretKeys.OAuthAccessTokenKeys("gm-legacy"));
        Assert.Contains("gm-legacy:gmail_refresh_token", AccountSecretKeys.OAuthRefreshTokenKeys("gm-legacy"));
        Assert.Contains("gm-legacy:gmail_app_password", AccountSecretKeys.ImapPasswordKeys("gm-legacy"));

        Assert.Equal("legacy-access", await AccountSecretKeys.GetFirstSecretAsync(secrets, default, AccountSecretKeys.OAuthAccessTokenKeys("gm-legacy")));
        Assert.Equal("legacy-refresh", await AccountSecretKeys.GetFirstSecretAsync(secrets, default, AccountSecretKeys.OAuthRefreshTokenKeys("gm-legacy")));
        Assert.Equal("legacy-app-pw", await AccountSecretKeys.GetFirstSecretAsync(secrets, default, AccountSecretKeys.ImapPasswordKeys("gm-legacy")));

        var (cid, csec) = await AccountSecretKeys.GetOAuthClientCredentialsAsync(secrets, "gm-legacy");
        Assert.Equal("legacy-cid", cid);
        Assert.Equal("legacy-csec", csec);

        // Invalid JSON degrades cleanly to nulls.
        await secrets.SetAsync("gm-bad:gmail_oauth_client", "{not-json");
        var (badId, badSec) = await AccountSecretKeys.GetOAuthClientCredentialsAsync(secrets, "gm-bad");
        Assert.Null(badId);
        Assert.Null(badSec);
    }

    [Fact]
    public async Task GmailApiProvider_Refreshes401_UsingLegacyRefreshTokenAndOAuthClientJson()
    {
        var secrets = new InMemorySecretStore();
        await secrets.SetAsync("gm-leg:gmail_access_token", "expired-token");
        await secrets.SetAsync("gm-leg:gmail_refresh_token", "legacy-refresh-tok");
        await secrets.SetAsync("gm-leg:gmail_oauth_client", /*lang=json,strict*/ """{"installed":{"client_id":"cid-leg","client_secret":"csec-leg"}}""");

        var handler = new MockHttpMessageHandler((req, body) =>
        {
            if (req.RequestUri!.Host == "oauth2.googleapis.com" && req.RequestUri.AbsolutePath == "/token")
            {
                Assert.Contains("refresh_token=legacy-refresh-tok", body);
                Assert.Contains("client_id=cid-leg", body);
                Assert.Contains("client_secret=csec-leg", body);
                return MockHttpMessageHandler.JsonResponse(/*lang=json,strict*/ """{"access_token":"fresh-token","expires_in":3600}""");
            }

            if (req.RequestUri.AbsolutePath.EndsWith("/labels", StringComparison.Ordinal))
            {
                return req.Headers.Authorization?.Parameter != "fresh-token"
                    ? MockHttpMessageHandler.JsonResponse(/*lang=json,strict*/ """{"error":{"message":"invalid credentials"}}""", HttpStatusCode.Unauthorized)
                    : MockHttpMessageHandler.JsonResponse(/*lang=json,strict*/ """{"labels":[{"id":"INBOX","name":"INBOX","messagesTotal":0,"messagesUnread":0}]}""");
            }

            return req.RequestUri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal)
                ? MockHttpMessageHandler.JsonResponse(/*lang=json,strict*/ """{"messages":[],"historyId":"200"}""")
                : MockHttpMessageHandler.JsonResponse("{}", HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var provider = new GmailApiProvider(http, secrets, "https://gmail.test/gmail/v1");
        var acc = MakeAccount("gm-leg", "gmail_oauth", "maya@gmail.example");

        var sync = await provider.SyncAsync(acc, null);
        Assert.Equal("200", sync.NextCursor);
        Assert.Equal("fresh-token", await secrets.GetAsync(AccountSecretKeys.OAuthAccessToken("gm-leg")));
        Assert.Equal("expired-token", await secrets.GetAsync(AccountSecretKeys.LegacyGmailAccessToken("gm-leg")));
    }

    [Fact]
    public void ImapSmtpProvider_ResolvesGmailAndBuildsMimeMessage()
    {
        var gm = MakeAccount("g1", "gmail_imap", "maya@gmail.com");
        var ep = ImapSmtpProvider.ResolveEndpoint(gm);
        Assert.True(ep.IsGmail);
        Assert.Equal("imap.gmail.com", ep.ImapHost);
        Assert.Equal("smtp.gmail.com", ep.SmtpHost);

        var mime = ImapSmtpProvider.BuildMimeMessage(new SendMessageRequest(
            gm.Id, null, new EmailAddress("Maya", gm.Email),
            [new EmailAddress("Bob", "bob@example.org")], [], [],
            "With attachment", "Plain text", "<p>HTML</p><img src=\"cid:logo1@mailien\" />",
            InReplyTo: "<orig@example.org>",
            Attachments:
            [
                new OutgoingAttachment("note.txt", "text/plain", Encoding.UTF8.GetBytes("hi")),
                new OutgoingAttachment("logo.png", "image/png", [137, 80, 78, 71], IsInline: true, ContentId: "logo1@mailien")
            ],
            ReplyTo: new EmailAddress("Maya Reply", "reply@example.org")));

        Assert.Equal("With attachment", mime.Subject);
        Assert.Equal("orig@example.org", mime.InReplyTo);
        Assert.Equal("reply@example.org", mime.ReplyTo.Mailboxes.Single().Address);
        _ = Assert.Single(mime.Attachments);
        Assert.Contains(mime.BodyParts.OfType<MimeKit.MimePart>(), p => p.ContentId == "logo1@mailien");
    }

    [Fact]
    public async Task FastmailJmap_GetIdentities_And_SendWithHtmlReplyToAndAttachments()
    {
        var secrets = new InMemorySecretStore();
        await secrets.SetAsync("fm2:jmap_token", "fm-tok");

        int uploadedCount = 0;
        string? lastSendBody = null;

        var handler = new MockHttpMessageHandler((req, body) =>
        {
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/jmap/session")
            {
                return MockHttpMessageHandler.JsonResponse(/*lang=json,strict*/ """
                {
                  "apiUrl": "https://api.fastmail.com/jmap/api/",
                  "uploadUrl": "https://api.fastmail.com/jmap/upload/{accountId}/",
                  "primaryAccounts": { "urn:ietf:params:jmap:mail": "u123" },
                  "capabilities": { "urn:ietf:params:jmap:core": {}, "urn:ietf:params:jmap:mail": {}, "urn:ietf:params:jmap:submission": {} }
                }
                """);
            }

            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/jmap/upload/u123/")
            {
                uploadedCount++;
                return MockHttpMessageHandler.JsonResponse($$"""{ "blobId": "blob-{{uploadedCount}}" }""");
            }

            using var doc = JsonDocument.Parse(body);
            var calls = doc.RootElement.GetProperty("methodCalls");
            var responses = new JsonArray();
            foreach (var c in calls.EnumerateArray())
            {
                string name = c[0].GetString()!;
                string callId = c[2].GetString()!;
                if (name == "Identity/get")
                {
                    responses.Add(new JsonArray(name, JsonNode.Parse("""
                    { "list": [
                        { "id": "id_alias", "name": "Alias", "email": "alias@example.com", "textSignature": "Cheers\nAlias" },
                        { "id": "id_primary", "name": "Maya", "email": "maya@fastmail.example", "replyTo": [{"email": "reply@fastmail.example"}], "htmlSignature": "<p>Best, Maya</p>" }
                    ]}
                    """), callId));
                }
                else if (name == "Mailbox/get")
                {
                    responses.Add(new JsonArray(name, JsonNode.Parse("""{ "list": [{ "id": "mb_sent", "name": "Sent", "role": "sent" }] }"""), callId));
                }
                else if (name == "Email/set")
                {
                    lastSendBody = body;
                    responses.Add(new JsonArray(name, JsonNode.Parse("""{ "created": { "draft1": { "id": "sent_html_1" } } }"""), callId));
                }
                else if (name == "EmailSubmission/set")
                {
                    responses.Add(new JsonArray(name, JsonNode.Parse("""{ "created": { "sub1": { "id": "sub_1" } } }"""), callId));
                }
            }
            return MockHttpMessageHandler.JsonResponse(new JsonObject { ["methodResponses"] = responses }.ToJsonString());
        });

        using var http = new HttpClient(handler);
        var provider = new FastmailJmapProvider(http, secrets);
        var acc = MakeAccount("fm2", "fastmail_jmap", "maya@fastmail.example", "https://api.fastmail.com/jmap/session");

        var identities = await provider.GetIdentitiesAsync(acc);
        Assert.Equal(2, identities.Count);
        var primary = Assert.Single(identities, i => i.IsDefault);
        Assert.Equal("id_primary", primary.Id);
        Assert.Equal("reply@fastmail.example", primary.ReplyTo);
        var alias = Assert.Single(identities, i => !i.IsDefault);
        Assert.Contains("Cheers<br />Alias", alias.Signature, StringComparison.Ordinal);

        string sentId = await provider.SendMessageAsync(acc, new SendMessageRequest(
            AccountId: acc.Id,
            IdentityId: null,
            From: new EmailAddress("Alias", "alias@example.com"),
            To: [new EmailAddress("Bob", "bob@example.org")],
            Cc: [],
            Bcc: [],
            Subject: "Rich HTML",
            BodyText: "Hello",
            BodyHtml: "<h1>Hello</h1><img src=\"cid:pic1\" />",
            Attachments:
            [
                new OutgoingAttachment("report.pdf", "application/pdf", [1, 2, 3]),
                new OutgoingAttachment("pic.png", "image/png", [137, 80, 78, 71], IsInline: true, ContentId: "pic1")
            ],
            ReplyTo: new EmailAddress("Support", "support@example.com")));

        Assert.Equal("sent_html_1", sentId);
        Assert.Equal(2, uploadedCount);
        Assert.NotNull(lastSendBody);
        Assert.Contains("\"identityId\":\"id_alias\"", lastSendBody!, StringComparison.Ordinal);
        Assert.Contains("\"blobId\":\"blob-1\"", lastSendBody!, StringComparison.Ordinal);
        Assert.Contains("\"blobId\":\"blob-2\"", lastSendBody!, StringComparison.Ordinal);
        Assert.Contains("\"disposition\":\"inline\"", lastSendBody!, StringComparison.Ordinal);
        Assert.Contains("\"cid\":\"pic1\"", lastSendBody!, StringComparison.Ordinal);
        Assert.Contains("\"support@example.com\"", lastSendBody!, StringComparison.Ordinal);
        Assert.Contains("\"$seen\":true", lastSendBody!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GmailApiProvider_GetSendAsIdentities_And_SendIncludesThreadId()
    {
        var secrets = new InMemorySecretStore();
        await secrets.SetAsync("gm-sa:oauth_access_token", "gm-token");
        string? sendPayload = null;

        var handler = new MockHttpMessageHandler((req, body) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/settings/sendAs", StringComparison.Ordinal))
            {
                return MockHttpMessageHandler.JsonResponse(/*lang=json,strict*/ """
                { "sendAs": [
                    { "sendAsEmail": "maya@gmail.example", "displayName": "Maya", "isPrimary": true, "isDefault": true, "signature": "<p>Maya</p>" },
                    { "sendAsEmail": "team@example.org", "displayName": "Team", "replyToAddress": "reply@example.org", "verificationStatus": "accepted", "signature": "<p>Team</p>" },
                    { "sendAsEmail": "unverified@example.org", "verificationStatus": "pending" }
                ]}
                """);
            }
            if (req.RequestUri.AbsolutePath.EndsWith("/messages/send", StringComparison.Ordinal))
            {
                sendPayload = body;
                return MockHttpMessageHandler.JsonResponse(/*lang=json,strict*/ """{ "id": "gm_sent_2" }""");
            }
            return MockHttpMessageHandler.JsonResponse("{}", HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var provider = new GmailApiProvider(http, secrets, "https://gmail.test/gmail/v1");
        var acc = MakeAccount("gm-sa", "gmail_oauth", "maya@gmail.example");

        var identities = await provider.GetSendAsIdentitiesAsync(acc);
        Assert.Equal(2, identities.Count);
        Assert.Contains(identities, i => i.Email == "maya@gmail.example" && i.IsDefault);
        Assert.Contains(identities, i => i.Email == "team@example.org" && i.ReplyTo == "reply@example.org");

        string sentId = await provider.SendMessageAsync(acc, new SendMessageRequest(
            AccountId: acc.Id,
            IdentityId: null,
            From: new EmailAddress("Team", "team@example.org"),
            To: [new EmailAddress("Bob", "bob@example.org")],
            Cc: [],
            Bcc: [],
            Subject: "Threaded HTML",
            BodyText: "Hi",
            BodyHtml: "<p><strong>Hi</strong></p>",
            ReplyTo: new EmailAddress("Reply", "reply@example.org"),
            ThreadId: "18c1234567890"));

        Assert.Equal("gm_sent_2", sentId);
        Assert.NotNull(sendPayload);
        Assert.Contains("\"threadId\":\"18c1234567890\"", sendPayload!, StringComparison.Ordinal);
        Assert.Contains("\"raw\":", sendPayload!, StringComparison.Ordinal);
    }

    [Fact]
    public void IcalCodec_RoundTrip_RRuleExpansion_And_RsvpReply()
    {
        var start = new DateTimeOffset(2026, 1, 5, 10, 0, 0, TimeSpan.Zero); // Monday
        var ev = new IcalEventData(
            Uid: "ev-1",
            CalendarId: "cal-1",
            Title: "Weekly Standup, Team; A\\B",
            Start: start,
            End: start.AddMinutes(30),
            Description: "Line 1\nLine 2",
            Location: "Room 4",
            RRule: "FREQ=WEEKLY;BYDAY=MO,WE;COUNT=4",
            ExDates: [start.AddDays(2)], // exclude Wednesday Jan 7
            OrganizerEmail: "boss@example.org",
            OrganizerName: "Boss",
            Attendees: [new IcalAttendee("maya@example.org", "Maya", "NEEDS-ACTION", Rsvp: true)],
            Method: "REQUEST");

        string ics = IcalCodec.SerializeEvent(ev);
        var parsed = IcalCodec.ParseEvents(ics, "cal-1");
        _ = Assert.Single(parsed);
        Assert.Equal(ev.Title, parsed[0].Title);
        Assert.Equal(ev.Description, parsed[0].Description);
        Assert.Equal("boss@example.org", parsed[0].OrganizerEmail);

        // Weekly expansion with EXDATE (4 total occurrences emitted, 1 excluded => 3 returned)
        var weekly = IcalCodec.ExpandRecurrence(parsed[0], start.AddDays(-1), start.AddDays(30));
        Assert.Equal(3, weekly.Count);

        // Daily expansion
        var daily = IcalCodec.ExpandRecurrence(ev with { RRule = "FREQ=DAILY;INTERVAL=2;COUNT=3", ExDates = [] }, start, start.AddDays(10));
        Assert.Equal(3, daily.Count);

        // Monthly expansion (last day of month)
        var monthly = IcalCodec.ExpandRecurrence(
            ev with { Start = new DateTimeOffset(2026, 1, 31, 9, 0, 0, TimeSpan.Zero), End = new DateTimeOffset(2026, 1, 31, 10, 0, 0, TimeSpan.Zero), RRule = "FREQ=MONTHLY;BYMONTHDAY=-1;COUNT=3", ExDates = [] },
            new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero));
        Assert.Equal([31, 28, 31], [.. monthly.Select(e => e.Start.Day)]);

        // Yearly expansion
        var yearly = IcalCodec.ExpandRecurrence(
            ev with { RRule = "FREQ=YEARLY;BYMONTH=1;BYMONTHDAY=5;COUNT=2", ExDates = [] },
            start, start.AddYears(3));
        Assert.Equal([2026, 2027], [.. yearly.Select(e => e.Start.Year)]);

        // RSVP reply
        string replyIcs = IcalCodec.BuildRsvpReply(parsed[0], "maya@example.org", "Maya", "ACCEPTED");
        Assert.Contains("METHOD:REPLY", replyIcs);
        Assert.Contains("PARTSTAT=ACCEPTED", replyIcs);
        Assert.Contains("UID:ev-1", replyIcs);
    }

    [Fact]
    public void VCardCodec_3_0_And_4_0_RoundTrip()
    {
        var card = new VCardData(
            Uid: "c-1",
            DisplayName: "Clara Vance",
            GivenName: "Clara",
            FamilyName: "Vance",
            Emails: [new VCardTypedValue("clara@designworks.example", "work", true), new VCardTypedValue("clara.home@example.org", "home")],
            Phones: [new VCardTypedValue("+1-555-0100", "cell", true)],
            Organization: "DesignWorks",
            Title: "Principal Designer",
            Note: "Line1\nLine2, semi;colon",
            Birthday: "1990-05-14",
            Groups: ["Work", "Design"]);

        string v3 = VCardCodec.Serialize(card, "3.0");
        Assert.Contains("VERSION:3.0", v3);
        var p3 = Assert.Single(VCardCodec.Parse(v3));
        Assert.Equal("Clara Vance", p3.DisplayName);
        Assert.Equal("Line1\nLine2, semi;colon", p3.Note);
        Assert.True(p3.Emails![0].IsPrimary);
        Assert.Equal(["Work", "Design"], p3.Groups);

        string v4 = VCardCodec.Serialize(card, "4.0");
        Assert.Contains("VERSION:4.0", v4);
        Assert.Contains("PREF=1", v4);
        var p4 = Assert.Single(VCardCodec.Parse(v4));
        Assert.Equal("Clara Vance", p4.DisplayName);
        Assert.Equal("1990-05-14", p4.Birthday);
        Assert.Equal(2, p4.Emails!.Count);

        // Quoted-printable vCard 3.0 decoding
        const string qpCard = "BEGIN:VCARD\r\nVERSION:3.0\r\nUID:qp1\r\nFN;CHARSET=UTF-8;ENCODING=QUOTED-PRINTABLE:S=C3=B8ren Lindqvist\r\nEMAIL:soren@nordic.example\r\nEND:VCARD\r\n";
        var parsedQp = Assert.Single(VCardCodec.Parse(qpCard));
        Assert.Equal("Søren Lindqvist", parsedQp.DisplayName);
    }

    [Fact]
    public async Task CalDav_And_CardDav_Sync_ParseXmlSafely()
    {
        var secrets = new InMemorySecretStore();
        await secrets.SetAsync("dav1:password", "pw");
        string calXml = """
            <d:multistatus xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav">
              <d:response><d:href>/cal/personal/</d:href><d:propstat><d:prop>
                <d:displayname>Personal</d:displayname>
                <d:resourcetype><d:collection/><c:calendar/></d:resourcetype>
                <d:sync-token>tok1</d:sync-token>
              </d:prop></d:propstat></d:response>
            </d:multistatus>
            """;
        string calRpt = """
            <d:multistatus xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav">
              <d:response><d:propstat><d:prop><c:calendar-data>BEGIN:VCALENDAR
            VERSION:2.0
            BEGIN:VEVENT
            UID:dav-ev-1
            DTSTART:20261221T100000Z
            DTEND:20261221T110000Z
            SUMMARY:DAV Sync Test
            END:VEVENT
            END:VCALENDAR</c:calendar-data></d:prop></d:propstat></d:response>
            </d:multistatus>
            """;
        string cardXml = """
            <d:multistatus xmlns:d="DAV:" xmlns:card="urn:ietf:params:xml:ns:carddav">
              <d:response><d:href>/ab/main/</d:href><d:propstat><d:prop>
                <d:displayname>Main</d:displayname>
                <d:resourcetype><d:collection/><card:addressbook/></d:resourcetype>
              </d:prop></d:propstat></d:response>
            </d:multistatus>
            """;
        string cardRpt = """
            <d:multistatus xmlns:d="DAV:" xmlns:card="urn:ietf:params:xml:ns:carddav">
              <d:response><d:propstat><d:prop><card:address-data>BEGIN:VCARD
            VERSION:4.0
            UID:dav-c-1
            FN:Ada Lovelace
            EMAIL:ada@example.org
            END:VCARD</card:address-data></d:prop></d:propstat></d:response>
            </d:multistatus>
            """;

        var handler = new MockHttpMessageHandler((req, _) =>
        {
            if (req.Method.Method == "PROPFIND" && req.RequestUri!.AbsolutePath.StartsWith("/cal", StringComparison.Ordinal))
                return MockHttpMessageHandler.XmlResponse(calXml);
            if (req.Method.Method == "REPORT" && req.RequestUri!.AbsolutePath.StartsWith("/cal", StringComparison.Ordinal))
                return MockHttpMessageHandler.XmlResponse(calRpt);
            return req.Method.Method == "PROPFIND" ? MockHttpMessageHandler.XmlResponse(cardXml) : MockHttpMessageHandler.XmlResponse(cardRpt);
        });
        using var http = new HttpClient(handler);

        var calProv = new CalDavProvider(http, secrets);
        var calRes = await calProv.SyncCalendarsAsync(MakeAccount("dav1", "caldav", serverUrl: "https://dav.example.org/cal"), null);
        _ = Assert.Single(calRes.Calendars);
        Assert.Equal("DAV Sync Test", Assert.Single(calRes.Events).Title);

        var cardProv = new CardDavProvider(http, secrets);
        var cardRes = await cardProv.SyncContactsAsync(MakeAccount("dav1", "carddav", serverUrl: "https://dav.example.org/ab"), null);
        _ = Assert.Single(cardRes.AddressBooks);
        Assert.Equal("Ada Lovelace", Assert.Single(cardRes.Contacts).DisplayName);
    }

    [Fact]
    public async Task DemoSeedProvider_SeedsRichRealisticFixtures()
    {
        var store = new FakeLocalStore();
        var result = await DemoSeedProvider.SeedAsync(store);

        Assert.Equal(2, result.AccountsSeeded);
        Assert.True(result.MessagesSeeded >= 7);
        Assert.True(result.EventsSeeded >= 3);
        Assert.True(result.ContactsSeeded >= 4);
        Assert.True(result.DomainIntelSeeded >= 5);

        Assert.NotNull(await store.GetMessageAsync("demo_m_otp"));
        Assert.NotNull(await store.GetMessageAsync("demo_m_invite"));
        Assert.NotNull(await store.GetMessageAsync("demo_m_github_pr"));
        Assert.NotNull(await store.GetMessageAsync("demo_m_stripe"));
        Assert.NotNull(await store.GetMessageAsync("demo_m_phish"));
        Assert.NotNull(await store.GetMessageAsync("demo_m_newsletter"));
        Assert.NotNull(await store.GetDomainIntelAsync("designw0rks-billing.test"));
    }

    [Fact]
    public async Task SyncEngine_HandlesTransientRetry_And_RollsBackOnServerRejection()
    {
        var store = new FakeLocalStore();
        var acc = MakeAccount("a1", "fake_mail");
        await store.UpsertAccountAsync(acc);

        var msg = new MessageRecord(
            "m1", acc.Id, "t1",
            new EmailAddress("Alice", "alice@example.org"), [], [],
            "Hello", "Snippet", "Body", DateTimeOffset.UtcNow,
            IsRead: false, IsStarred: false, HasListUnsubscribe: false,
            AuthResults: string.Empty, Labels: ["inbox"], Attachments: [], LinkHosts: []);
        var thread = new ThreadRecord("t1", acc.Id, "Hello", "Snippet", 1, 1, false, false, msg.Date, ["inbox"]);
        await store.UpsertMessagesAsync([msg]);
        await store.UpsertThreadsAsync([thread]);

        int attempts = 0;
        var provider = new FakeMailProvider("fake_mail")
        {
            OnMutate = (_, req, _) =>
            {
                if (req.Kind == MailMutationKind.MarkRead)
                {
                    attempts++;
                    return attempts == 1 ? throw new ProviderTransientException("503 temporary outage") : Task.CompletedTask;
                }
                return req.Kind == MailMutationKind.Archive
                    ? throw new ProviderRejectedException("403 forbidden by server policy")
                    : Task.CompletedTask;
            }
        };

        var time = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var engine = new SyncEngine(store, [provider], time, maxAttempts: 3, baseRetryDelay: TimeSpan.FromSeconds(10));
        var events = new List<string>();
        engine.DataChanged += (_, e) => events.Add(e.Kind);

        // 1. Transient error -> retry succeeds after backoff window.
        await engine.EnqueueMutationAsync(new MailMutationRequest(acc.Id, MailMutationKind.MarkRead, ["m1"]));
        Assert.True((await store.GetMessageAsync("m1"))!.IsRead); // optimistic!

        var flush1 = await engine.FlushOutboxAsync();
        Assert.Equal(0, flush1.Succeeded);
        Assert.Equal(1, flush1.Remaining);
        Assert.True((await store.GetMessageAsync("m1"))!.IsRead); // still optimistic while retrying

        time.Advance(TimeSpan.FromSeconds(11));
        var flush2 = await engine.FlushOutboxAsync();
        Assert.Equal(1, flush2.Succeeded);
        Assert.Equal(0, flush2.Remaining);
        Assert.Empty(await store.GetPendingOutboxOpsAsync());

        // 2. Permanent server rejection -> rolls back local message & thread AND logs error!
        await engine.EnqueueMutationAsync(new MailMutationRequest(acc.Id, MailMutationKind.Archive, ["m1"], ThreadId: "t1"));
        Assert.DoesNotContain("inbox", (await store.GetMessageAsync("m1"))!.Labels);

        var flush3 = await engine.FlushOutboxAsync();
        Assert.Equal(0, flush3.Succeeded);
        Assert.Equal(1, flush3.Failed);

        var rolledBackMsg = await store.GetMessageAsync("m1");
        var rolledBackThread = await store.GetThreadAsync("t1");
        Assert.Contains("inbox", rolledBackMsg!.Labels);
        Assert.Contains("inbox", rolledBackThread!.Labels);
        Assert.Contains("rollback", events);
        Assert.Contains(store.Errors, e => e.Scope == "outbox_rejected");
    }

    [Fact]
    public async Task GmailApiProvider_ResolvesUserLabelNames_FiltersCategories_AndMapsAddLabelNameToId()
    {
        var secrets = new InMemorySecretStore();
        await secrets.SetAsync("gm_lbl:oauth_access_token", "gm-token");
        string bodyB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("Invoice attached")).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var handler = new MockHttpMessageHandler((req, _) =>
        {
            string path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/labels", StringComparison.Ordinal))
            {
                return MockHttpMessageHandler.JsonResponse(/*lang=json,strict*/ """
                {
                  "labels": [
                    { "id": "INBOX", "name": "INBOX", "type": "system" },
                    { "id": "CATEGORY_PROMOTIONS", "name": "CATEGORY_PROMOTIONS", "type": "system" },
                    { "id": "CHAT", "name": "CHAT", "type": "system" },
                    { "id": "Label_42", "name": "Finance/Receipts", "type": "user" }
                  ]
                }
                """);
            }
            if (path.EndsWith("/messages", StringComparison.Ordinal) && req.Method == HttpMethod.Get)
                return MockHttpMessageHandler.JsonResponse(/*lang=json,strict*/ """{"messages":[{"id":"m1","threadId":"th1"}],"historyId":"500"}""");
            if (path.EndsWith("/history", StringComparison.Ordinal))
                return MockHttpMessageHandler.JsonResponse(/*lang=json,strict*/ """{"historyId":"501","history":[{"labelsAdded":[{"message":{"id":"m1"}}]}]}""");
            if (path.EndsWith("/messages/m1", StringComparison.Ordinal))
            {
                return MockHttpMessageHandler.JsonResponse($$"""
                {
                  "id":"m1","threadId":"th1","snippet":"Invoice attached","internalDate":"1734700000000",
                  "labelIds":["INBOX","CATEGORY_PROMOTIONS","CHAT","Label_42"],
                  "payload":{
                    "headers":[{"name":"From","value":"Billing <billing@vendor.test>"},{"name":"Subject","value":"Invoice #1"}],
                    "mimeType":"text/plain","body":{"data":"{{bodyB64}}"}
                  }
                }
                """);
            }
            return path.EndsWith("/messages/m1/modify", StringComparison.Ordinal)
                ? MockHttpMessageHandler.JsonResponse(/*lang=json,strict*/ """{"id":"m1"}""")
                : MockHttpMessageHandler.JsonResponse("{}", HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var provider = new GmailApiProvider(http, secrets, "https://gmail.test/gmail/v1");
        var acc = MakeAccount("gm_lbl", "gmail_oauth", "rob@gmail.com");

        var sync = await provider.SyncAsync(acc, null);
        var msg = Assert.Single(sync.Messages);
        Assert.Contains("inbox", msg.Labels);
        Assert.Contains("Finance/Receipts", msg.Labels);
        Assert.DoesNotContain("Label_42", msg.Labels);
        Assert.DoesNotContain("CATEGORY_PROMOTIONS", msg.Labels);
        Assert.DoesNotContain("CHAT", msg.Labels);

        var userLabels = UserLabelResolver.ResolveUserLabels(sync.Mailboxes);
        var onlyUser = Assert.Single(userLabels);
        Assert.Equal("Label_42", onlyUser.Id);
        Assert.Equal("Finance/Receipts", onlyUser.Name);

        // Incremental history sync picks up labelsAdded
        var inc = await provider.SyncAsync(acc, "500");
        Assert.Equal("501", inc.NextCursor);
        _ = Assert.Single(inc.Messages);

        // AddLabel by human name resolves to Label_42 and preserves INBOX
        await provider.ApplyMutationAsync(acc, new MailMutationRequest(acc.Id, MailMutationKind.AddLabel, ["m1"], Label: "Finance/Receipts"));
        string modifyBody = handler.Requests.Last().Body;
        Assert.Contains("\"Label_42\"", modifyBody);
        Assert.DoesNotContain("Finance/Receipts", modifyBody);
        Assert.DoesNotContain("INBOX", modifyBody);

        // Non-existent label throws ProviderRejectedException instead of sending a bogus label ID
        _ = await Assert.ThrowsAsync<ProviderRejectedException>(() =>
            provider.ApplyMutationAsync(acc, new MailMutationRequest(acc.Id, MailMutationKind.AddLabel, ["m1"], Label: "NonExistent")));
    }

    [Fact]
    public async Task FastmailJmap_ResolvesHierarchicalParentChildPaths_AndRejectsUnknownLabels()
    {
        var secrets = new InMemorySecretStore();
        await secrets.SetAsync("fm_hier:jmap_token", "fm-tok");

        var handler = new MockHttpMessageHandler((req, body) =>
        {
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/jmap/session")
            {
                return MockHttpMessageHandler.JsonResponse(/*lang=json,strict*/ """
                {
                  "apiUrl": "https://api.fastmail.com/jmap/api/",
                  "primaryAccounts": { "urn:ietf:params:jmap:mail": "u123" },
                  "capabilities": { "urn:ietf:params:jmap:core": {}, "urn:ietf:params:jmap:mail": {} }
                }
                """);
            }

            using var doc = JsonDocument.Parse(body);
            var calls = doc.RootElement.GetProperty("methodCalls");
            var responses = new JsonArray();
            foreach (var c in calls.EnumerateArray())
            {
                string name = c[0].GetString()!;
                string callId = c[2].GetString()!;
                if (name == "Mailbox/get")
                {
                    responses.Add(new JsonArray(name, JsonNode.Parse("""
                    { "list": [
                        { "id": "mb_inbox", "name": "Inbox", "role": "inbox" },
                        { "id": "mb_finance", "name": "Finance", "parentId": null, "role": null },
                        { "id": "mb_receipts", "name": "Receipts", "parentId": "mb_finance", "role": null }
                    ]}
                    """), callId));
                }
                else if (name == "Email/query")
                {
                    responses.Add(new JsonArray(name, JsonNode.Parse("""{ "ids": ["e1"] }"""), callId));
                }
                else if (name == "Email/get")
                {
                    responses.Add(new JsonArray(name, JsonNode.Parse("""
                    { "state": "s1", "list": [{
                        "id": "e1", "threadId": "t1",
                        "mailboxIds": { "mb_inbox": true, "mb_receipts": true },
                        "keywords": {},
                        "from": [{ "name": "Stripe", "email": "receipts@stripe.com" }],
                        "to": [{ "name": "Rob", "email": "rob@fastmail.com" }],
                        "subject": "Your receipt",
                        "receivedAt": "2026-12-20T12:00:00Z",
                        "preview": "Receipt $20"
                    }]}
                    """), callId));
                }
                else if (name == "Thread/get")
                {
                    responses.Add(new JsonArray(name, JsonNode.Parse("""{ "list": [{ "id": "t1", "emailIds": ["e1"] }] }"""), callId));
                }
                else if (name == "Email/set")
                {
                    responses.Add(new JsonArray(name, JsonNode.Parse("""{ "updated": { "e1": null } }"""), callId));
                }
            }
            return MockHttpMessageHandler.JsonResponse(new JsonObject { ["methodResponses"] = responses }.ToJsonString());
        });

        using var http = new HttpClient(handler);
        var provider = new FastmailJmapProvider(http, secrets);
        var acc = MakeAccount("fm_hier", "fastmail_jmap", "rob@fastmail.com", "https://api.fastmail.com/jmap/session");

        var sync = await provider.SyncAsync(acc, null);
        var msg = Assert.Single(sync.Messages);
        Assert.Contains("inbox", msg.Labels);
        Assert.Contains("Finance/Receipts", msg.Labels);

        var userLabels = UserLabelResolver.ResolveUserLabels(sync.Mailboxes);
        Assert.Contains(userLabels, l => l.Id == "mb_receipts" && l.Name == "Finance/Receipts");

        // AddLabel by hierarchical path resolves to mb_receipts and keeps Inbox intact
        await provider.ApplyMutationAsync(acc, new MailMutationRequest(acc.Id, MailMutationKind.AddLabel, ["e1"], Label: "Finance/Receipts"));
        string updateBody = handler.Requests.Last().Body;
        Assert.Contains("mailboxIds/mb_receipts", updateBody);
        Assert.DoesNotContain("mb_inbox", updateBody);

        // Non-existent label throws ProviderRejectedException
        _ = await Assert.ThrowsAsync<ProviderRejectedException>(() =>
            provider.ApplyMutationAsync(acc, new MailMutationRequest(acc.Id, MailMutationKind.AddLabel, ["e1"], Label: "Does/Not/Exist")));
    }

    [Fact]
    public void IcalCodec_ParseEvents_IgnoresNestedValarmProperties()
    {
        const string ics = """
            BEGIN:VCALENDAR
            VERSION:2.0
            PRODID:-//Test//Calendar//EN
            BEGIN:VEVENT
            UID:cirillo-1
            DTSTART:20261231T180000Z
            DTEND:20261231T190000Z
            SUMMARY:Rob / Dr. Cirillo
            DESCRIPTION:Post Op appointment
            ATTENDEE:mailto:rob@example.org
            BEGIN:VALARM
            ACTION:DISPLAY
            TRIGGER:-PT60M
            SUMMARY:Alarm Summary
            DESCRIPTION:'Rob / Dr. Cirillo' starts in 60 minutes
            DURATION:PT15M
            ATTENDEE:mailto:alarm@example.org
            END:VALARM
            END:VEVENT
            END:VCALENDAR
            """;

        var ev = Assert.Single(IcalCodec.ParseEvents(ics, "cal-1"));
        Assert.Equal("cirillo-1", ev.Uid);
        Assert.Equal("Rob / Dr. Cirillo", ev.Title);
        Assert.Equal("Post Op appointment", ev.Description);
        Assert.Equal(new DateTimeOffset(2026, 12, 31, 18, 0, 0, TimeSpan.Zero), ev.Start);
        Assert.Equal(new DateTimeOffset(2026, 12, 31, 19, 0, 0, TimeSpan.Zero), ev.End);
        _ = Assert.Single(ev.Attendees!);
        Assert.Equal("rob@example.org", ev.Attendees![0].Email);
        Assert.DoesNotContain(ev.Attendees!, a => a.Email == "alarm@example.org");
    }

    [Fact]
    public void IcalCodec_ByDayInMonth_IsoDuration_And_TimeZoneResolution()
    {
        // Positive, negative, and unindexed BYDAY monthly expansion
        var start = new DateTimeOffset(2026, 1, 1, 9, 0, 0, TimeSpan.Zero);
        var byDayEv = new IcalEventData(
            Uid: "byday-1",
            CalendarId: "cal-1",
            Title: "Monthly Sync",
            Start: start,
            End: start.AddHours(1),
            RRule: "FREQ=MONTHLY;BYDAY=2MO,-1FR;COUNT=4");
        var byDayDates = IcalCodec.ExpandRecurrence(byDayEv, start, start.AddMonths(3));
        Assert.Equal([new DateOnly(2026, 1, 12), new DateOnly(2026, 1, 30), new DateOnly(2026, 2, 9), new DateOnly(2026, 2, 27)],
            [.. byDayDates.Select(e => DateOnly.FromDateTime(e.Start.UtcDateTime))]);

        var unindexed = IcalCodec.ExpandRecurrence(
            byDayEv with { RRule = "FREQ=MONTHLY;BYDAY=MO;COUNT=4" },
            start, start.AddMonths(2));
        Assert.All(unindexed, e => Assert.Equal(DayOfWeek.Monday, e.Start.DayOfWeek));
        Assert.Equal(4, unindexed.Count);

        // ISO durations (weeks, days, hours/minutes/seconds, negative) and timezone IDs (UTC, IANA, unknown)
        const string ics = """
            BEGIN:VCALENDAR
            VERSION:2.0
            BEGIN:VEVENT
            UID:dur-1
            DTSTART;TZID=UTC:20260601T100000
            DURATION:P1W2DT3H4M5S
            SUMMARY:Long Event
            END:VEVENT
            BEGIN:VEVENT
            UID:dur-2
            DTSTART;TZID=America/New_York:20260601T100000
            DURATION:-PT30M
            SUMMARY:Negative Duration
            END:VEVENT
            BEGIN:VEVENT
            UID:dur-3
            DTSTART;TZID=Not/A_Real_Zone:20260601T100000
            DURATION:PT
            SUMMARY:Invalid Duration And Zone
            END:VEVENT
            END:VCALENDAR
            """;

        var parsed = IcalCodec.ParseEvents(ics, "cal-1");
        Assert.Equal(3, parsed.Count);

        var e1 = parsed[0];
        Assert.Equal(new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero), e1.Start);
        Assert.Equal(TimeSpan.FromDays(9) + new TimeSpan(3, 4, 5), e1.End - e1.Start);

        // Negative duration clamped to fallback (+1h)
        var e2 = parsed[1];
        Assert.Equal(TimeSpan.FromHours(1), e2.End - e2.Start);
        Assert.Equal(TimeSpan.FromHours(-4), e2.Start.Offset); // EDT in June

        // Invalid duration falls back to +1h; unknown zone falls back cleanly
        var e3 = parsed[2];
        Assert.Equal(TimeSpan.FromHours(1), e3.End - e3.Start);
    }

    [Fact]
    public async Task SyncEngine_MetadataMutation_UsesLightweightOutboxPayload_AndRollsBackCleanly()
    {
        var store = new FakeLocalStore();
        var acc = new AccountRecord("acc-light", "rob@example.org", "Rob", "fake_mail", null, "rob@example.org", true, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        await store.UpsertAccountAsync(acc);

        string hugeBodyHtml = "<div>" + new string('X', 50_000) + "</div>";
        var msg = new MessageRecord(
            "m-huge", acc.Id, "t-huge",
            new EmailAddress("Alice", "alice@example.org"), [], [],
            "Big HTML", "Snippet", "Plain text", DateTimeOffset.UtcNow,
            IsRead: false, IsStarred: false, HasListUnsubscribe: false,
            AuthResults: string.Empty, Labels: ["inbox"], Attachments: [], LinkHosts: [],
            BodyHtml: hugeBodyHtml);
        await store.UpsertMessagesAsync([msg]);
        await store.UpsertThreadsAsync([new ThreadRecord("t-huge", acc.Id, "Big HTML", "Snippet", 1, 1, false, false, msg.Date, ["inbox"])]);

        var provider = new FakeMailProvider("fake_mail")
        {
            OnMutate = (_, req, _) => throw new ProviderRejectedException($"403 rejected {req.Kind}")
        };
        var engine = new SyncEngine(store, [provider], new ManualTimeProvider(DateTimeOffset.UtcNow));

        await engine.EnqueueMutationAsync(new MailMutationRequest(acc.Id, MailMutationKind.Trash, ["m-huge"], ThreadId: "t-huge"));
        var trashOp = Assert.Single(await store.GetPendingOutboxOpsAsync(acc.Id));
        Assert.DoesNotContain(new string('X', 100), trashOp.PayloadJson, StringComparison.Ordinal);
        Assert.Contains("previousMessageMetadata", trashOp.PayloadJson, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(["trash"], (await store.GetMessageAsync("m-huge"))!.Labels);

        var flushTrash = await engine.FlushOutboxAsync(acc.Id);
        Assert.Equal(1, flushTrash.Failed);
        Assert.Equal(["inbox"], (await store.GetMessageAsync("m-huge"))!.Labels);
        Assert.Equal(["inbox"], (await store.GetThreadAsync("t-huge"))!.Labels);
        Assert.Equal(hugeBodyHtml, (await store.GetMessageAsync("m-huge"))!.BodyHtml);

        // PermanentDelete must still snapshot full PreviousMessages and roll back completely.
        await engine.EnqueueMutationAsync(new MailMutationRequest(acc.Id, MailMutationKind.PermanentDelete, ["m-huge"], ThreadId: "t-huge"));
        var purgeOp = Assert.Single(await store.GetPendingOutboxOpsAsync(acc.Id));
        Assert.Contains(new string('X', 100), purgeOp.PayloadJson, StringComparison.Ordinal);
        Assert.Null(await store.GetMessageAsync("m-huge"));

        var flushPurge = await engine.FlushOutboxAsync(acc.Id);
        Assert.Equal(1, flushPurge.Failed);
        Assert.NotNull(await store.GetMessageAsync("m-huge"));
        Assert.Equal(hugeBodyHtml, (await store.GetMessageAsync("m-huge"))!.BodyHtml);
    }

    sealed class ManualTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        DateTimeOffset now = initial;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan by) => now += by;
    }
}
