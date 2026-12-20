using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mailien.Domain;
using Mailien.Domain.Contracts;
using Xunit;

namespace Mailien.Providers.Tests;

public sealed class LiveProviderWiringTests
{
    private static AccountRecord MakeAccount(
        string id,
        string provider,
        string email = "maya@example.com",
        string? serverUrl = null,
        string? username = null,
        bool supportsCalDav = false,
        bool supportsCardDav = false) =>
        new(
            id,
            email,
            "Maya",
            provider,
            serverUrl,
            username ?? email,
            Enabled: true,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            SupportsCalDav: supportsCalDav,
            SupportsCardDav: supportsCardDav);

    private static MessageRecord MakeMessage(string id, string accountId, string threadId, string subject = "Hello") =>
        new(
            id,
            accountId,
            threadId,
            new EmailAddress("Alice", "alice@example.org"),
            [new EmailAddress("Maya", "maya@example.com")],
            [],
            subject,
            "Snippet",
            "Body",
            DateTimeOffset.UtcNow,
            IsRead: false,
            IsStarred: false,
            HasListUnsubscribe: false,
            AuthResults: string.Empty,
            Labels: ["inbox"],
            Attachments: [],
            LinkHosts: []);

    [Fact]
    public async Task AccountSecretKeys_Fallback_And_EndpointHelpers_Work()
    {
        var secrets = new InMemorySecretStore();
        await secrets.SetAsync("a1:jmap_token", "   ");
        await secrets.SetAsync("account_secret:a1:jmap_token", "  desktop-jmap-tok  ");
        await secrets.SetAsync("account_secret:a1:app_password", "desktop-app-pw");

        Assert.Equal("desktop-jmap-tok", await AccountSecretKeys.GetFirstSecretAsync(secrets, default, AccountSecretKeys.JmapTokenKeys("a1")));
        Assert.Equal("desktop-app-pw", await AccountSecretKeys.GetFirstSecretAsync(secrets, default, AccountSecretKeys.FastmailAppPasswordKeys("a1")));
        Assert.Equal("desktop-app-pw", await AccountSecretKeys.GetFirstSecretAsync(secrets, default, AccountSecretKeys.ImapPasswordKeys("a1")));
        Assert.Equal("desktop-app-pw", await AccountSecretKeys.GetFirstSecretAsync(secrets, default, AccountSecretKeys.CalDavPasswordKeys("a1")));
        Assert.Equal("desktop-app-pw", await AccountSecretKeys.GetFirstSecretAsync(secrets, default, AccountSecretKeys.CardDavPasswordKeys("a1")));

        // Canonical key wins over desktop-prefixed key when present.
        await secrets.SetAsync("a1:jmap_token", "canonical-jmap-tok");
        Assert.Equal("canonical-jmap-tok", await AccountSecretKeys.GetFirstSecretAsync(secrets, default, AccountSecretKeys.JmapTokenKeys("a1")));

        Assert.Equal("fastmail_jmap", AccountSecretKeys.CanonicalizeMailProvider("jmap"));
        Assert.Equal("fastmail_jmap", AccountSecretKeys.CanonicalizeMailProvider("fastmail"));
        Assert.Equal("gmail_oauth", AccountSecretKeys.CanonicalizeMailProvider("gmail_api"));
        Assert.Equal("imap_smtp", AccountSecretKeys.CanonicalizeMailProvider("imap"));
        Assert.Equal("imap_smtp", AccountSecretKeys.CanonicalizeMailProvider("gmail_imap"));
        Assert.Equal("imap_smtp", AccountSecretKeys.CanonicalizeMailProvider("gmail"));

        Assert.True(AccountSecretKeys.IsJmapEndpointUrl("https://api.fastmail.com/jmap/session"));
        Assert.True(AccountSecretKeys.IsJmapEndpointUrl("https://mail.example.org/jmap"));
        Assert.False(AccountSecretKeys.IsJmapEndpointUrl("https://caldav.fastmail.com/dav/calendars/user/maya%40fastmail.com/"));

        var fm = MakeAccount("fm1", "jmap", "maya@fastmail.com", "https://api.fastmail.com/jmap/session");
        Assert.Equal(
            "https://caldav.fastmail.com/dav/calendars/user/maya%40fastmail.com/",
            CalDavProvider.ResolveEndpointUrl(fm));
        Assert.Equal(
            "https://carddav.fastmail.com/dav/addressbooks/user/maya%40fastmail.com/",
            CardDavProvider.ResolveEndpointUrl(fm));
        Assert.Equal(
            "https://override.example.org/cal/",
            CalDavProvider.ResolveEndpointUrl(fm, "https://override.example.org/cal/"));

        var selfHostedJmap = MakeAccount("sh1", "jmap", "maya@selfhosted.org", "https://mail.selfhosted.org/jmap/session");
        Assert.Null(CalDavProvider.ResolveEndpointUrl(selfHostedJmap));
        Assert.Null(CardDavProvider.ResolveEndpointUrl(selfHostedJmap));

        var customDav = MakeAccount("d1", "caldav", "maya@example.org", "https://dav.example.org/cal");
        Assert.Equal("https://dav.example.org/cal", CalDavProvider.ResolveEndpointUrl(customDav));
    }

    [Fact]
    public async Task Providers_Read_DesktopPrefixed_Secrets_And_Resolve_Fastmail_Dav_Urls()
    {
        var secrets = new InMemorySecretStore();
        await secrets.SetAsync("account_secret:fm1:jmap_token", "desktop-jmap-secret");
        await secrets.SetAsync("account_secret:fm1:app_password", "desktop-dav-pw");
        await secrets.SetAsync("account_secret:gm1:oauth_access_token", "desktop-google-tok");

        var handler = new MockHttpMessageHandler((req, _) =>
        {
            var host = req.RequestUri!.Host;
            if (host == "api.fastmail.com" && req.RequestUri.AbsolutePath == "/jmap/session")
            {
                return MockHttpMessageHandler.JsonResponse("""
                {
                  "apiUrl": "https://api.fastmail.com/jmap/api/",
                  "primaryAccounts": { "urn:ietf:params:jmap:mail": "u1" },
                  "capabilities": { "urn:ietf:params:jmap:core": {}, "urn:ietf:params:jmap:mail": {} }
                }
                """);
            }
            if (host == "caldav.fastmail.com" && req.Method.Method == "PROPFIND")
                return MockHttpMessageHandler.XmlResponse("""<d:multistatus xmlns:d="DAV:"/>""");
            if (host == "carddav.fastmail.com" && req.Method.Method == "PROPFIND")
                return MockHttpMessageHandler.XmlResponse("""<d:multistatus xmlns:d="DAV:"/>""");
            if (host == "www.googleapis.com")
                return MockHttpMessageHandler.JsonResponse("""{"items":[]}""");
            if (host == "people.googleapis.com")
                return MockHttpMessageHandler.JsonResponse("""{"connections":[]}""");
            return MockHttpMessageHandler.JsonResponse("{}", HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var fmAcc = MakeAccount("fm1", "fastmail", "maya@fastmail.com", "https://api.fastmail.com/jmap/session");
        var jmap = new FastmailJmapProvider(http, secrets);
        Assert.True(await jmap.TestConnectionAsync(fmAcc));
        Assert.Equal("Bearer desktop-jmap-secret", handler.Requests[0].AuthHeader);

        // Even with ServerUrl pointing to JMAP session, CalDAV/CardDAV derive Fastmail DAV URLs.
        var calDav = new CalDavProvider(http, secrets);
        await calDav.SyncCalendarsAsync(fmAcc, null);
        Assert.Equal("caldav.fastmail.com", handler.Requests[1].Uri.Host);
        Assert.StartsWith("Basic ", handler.Requests[1].AuthHeader);

        var cardDav = new CardDavProvider(http, secrets);
        await cardDav.SyncContactsAsync(fmAcc, null);
        Assert.Equal("carddav.fastmail.com", handler.Requests[2].Uri.Host);
        Assert.StartsWith("Basic ", handler.Requests[2].AuthHeader);

        var gmAcc = MakeAccount("gm1", "gmail_oauth", "maya@gmail.com");
        await new GoogleCalendarProvider(http, secrets).SyncCalendarsAsync(gmAcc, null);
        Assert.Equal("Bearer desktop-google-tok", handler.Requests[3].AuthHeader);

        await new GoogleContactsProvider(http, secrets).SyncContactsAsync(gmAcc, null);
        Assert.Equal("Bearer desktop-google-tok", handler.Requests[4].AuthHeader);
    }

    [Fact]
    public async Task SyncEngine_Routes_Provider_Aliases_And_Dynamic_Gmail_OAuth()
    {
        var store = new FakeLocalStore();
        var secrets = new InMemorySecretStore();
        await secrets.SetAsync("account_secret:acc_gmail_oauth:oauth_access_token", "tok-123");

        var syncedBy = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        FakeMailProvider MakeFake(string kind)
        {
            syncedBy[kind] = [];
            return new FakeMailProvider(kind)
            {
                OnSync = (acc, _, _) =>
                {
                    syncedBy[kind].Add(acc.Id);
                    return Task.FromResult(new ProviderSyncResult(acc.Id, "c1", [], [], [], []));
                }
            };
        }

        var fastmail = MakeFake("fastmail_jmap");
        var imap = MakeFake("imap_smtp");
        var gmailOAuth = MakeFake("gmail_oauth");

        var accounts = new[]
        {
            MakeAccount("acc_jmap", "jmap"),
            MakeAccount("acc_fm", "fastmail"),
            MakeAccount("acc_imap", "imap"),
            MakeAccount("acc_gm_imap", "gmail_imap"),
            MakeAccount("acc_gm_plain", "gmail"),
            MakeAccount("acc_gmail_oauth", "gmail"),
            MakeAccount("acc_gm_api", "gmail_api"),
            MakeAccount("acc_unknown", "carrier_pigeon")
        };
        foreach (var acc in accounts)
            await store.UpsertAccountAsync(acc);

        var engine = new SyncEngine(store, [fastmail, imap, gmailOAuth], secrets: secrets);
        Assert.True(await engine.HasProviderForAccountAsync(accounts[0]));
        Assert.False(await engine.HasProviderForAccountAsync(accounts[^1]));

        await engine.SyncAllAccountsAsync();

        Assert.Equal(["acc_jmap", "acc_fm"], syncedBy["fastmail_jmap"]);
        Assert.Equal(["acc_imap", "acc_gm_imap", "acc_gm_plain"], syncedBy["imap_smtp"]);
        Assert.Equal(["acc_gmail_oauth", "acc_gm_api"], syncedBy["gmail_oauth"]);
    }

    [Fact]
    public async Task SyncEngine_MultiProviderSync_FlushesOutbox_And_WarnsWithoutFailingOnOptionalDav401()
    {
        var store = new FakeLocalStore();
        var secrets = new InMemorySecretStore();
        await secrets.SetAsync("fm1:jmap_token", "fm-tok");

        var fmAcc = MakeAccount("fm1", "jmap", "maya@fastmail.com", "https://api.fastmail.com/jmap/session", supportsCalDav: true, supportsCardDav: true);
        var gmAcc = MakeAccount("gm1", "gmail_oauth", "maya@gmail.com");
        await store.UpsertAccountAsync(fmAcc);
        await store.UpsertAccountAsync(gmAcc);

        var preMsg = MakeMessage("m_existing", fmAcc.Id, "t_existing", "Before sync");
        await store.UpsertMessagesAsync([preMsg]);
        await store.UpsertThreadsAsync([new ThreadRecord("t_existing", fmAcc.Id, "Before sync", "Snippet", 1, 1, false, false, preMsg.Date, ["inbox"])]);

        var eventsOrder = new List<string>();
        var handler = new MockHttpMessageHandler((req, body) =>
        {
            var host = req.RequestUri!.Host;
            if (host == "api.fastmail.com" && req.RequestUri.AbsolutePath == "/jmap/session")
            {
                return MockHttpMessageHandler.JsonResponse("""
                {
                  "apiUrl": "https://api.fastmail.com/jmap/api/",
                  "primaryAccounts": { "urn:ietf:params:jmap:mail": "u1" },
                  "capabilities": { "urn:ietf:params:jmap:core": {}, "urn:ietf:params:jmap:mail": {}, "urn:ietf:params:jmap:submission": {} }
                }
                """);
            }
            if (host == "api.fastmail.com" && req.Method == HttpMethod.Post)
            {
                using var doc = JsonDocument.Parse(body);
                var calls = doc.RootElement.GetProperty("methodCalls");
                var responses = new JsonArray();
                foreach (var c in calls.EnumerateArray())
                {
                    var name = c[0].GetString()!;
                    var callId = c[2].GetString()!;
                    if (name == "Email/set")
                    {
                        eventsOrder.Add("outbox_flushed");
                        responses.Add(new JsonArray(name, JsonNode.Parse("""{ "updated": { "m_existing": null } }"""), callId));
                    }
                    else if (name == "Mailbox/get")
                    {
                        responses.Add(new JsonArray(name, JsonNode.Parse("""{ "list": [{ "id": "mb1", "name": "Inbox", "role": "inbox" }] }"""), callId));
                    }
                    else if (name == "Email/query")
                    {
                        eventsOrder.Add("mail_synced");
                        responses.Add(new JsonArray(name, JsonNode.Parse("""{ "ids": ["m_jmap_1"] }"""), callId));
                    }
                    else if (name == "Email/get")
                    {
                        responses.Add(new JsonArray(name, JsonNode.Parse("""
                        { "state": "s1", "list": [{
                            "id": "m_jmap_1", "threadId": "t_jmap_1",
                            "mailboxIds": { "mb1": true }, "keywords": {},
                            "from": [{ "name": "Bob", "email": "bob@example.org" }],
                            "to": [{ "name": "Maya", "email": "maya@fastmail.com" }],
                            "subject": "From JMAP", "receivedAt": "2026-12-20T12:00:00Z", "preview": "Hi"
                        }]}
                        """), callId));
                    }
                    else if (name == "Thread/get")
                    {
                        responses.Add(new JsonArray(name, JsonNode.Parse("""{ "list": [{ "id": "t_jmap_1", "emailIds": ["m_jmap_1"] }] }"""), callId));
                    }
                    else if (name == "Identity/get")
                    {
                        responses.Add(new JsonArray(name, JsonNode.Parse("""{ "list": [{ "id": "id_fm_1", "email": "maya@fastmail.com", "name": "Maya Fastmail", "htmlSignature": "<b>Maya</b>" }] }"""), callId));
                    }
                }
                return MockHttpMessageHandler.JsonResponse(new JsonObject { ["methodResponses"] = responses }.ToJsonString());
            }
            if (host is "caldav.fastmail.com" or "carddav.fastmail.com")
                return MockHttpMessageHandler.XmlResponse("<error/>", HttpStatusCode.Unauthorized);
            return MockHttpMessageHandler.JsonResponse("{}", HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var jmapProvider = new FastmailJmapProvider(http, secrets);
        var calDavProvider = new CalDavProvider(http, secrets);
        var cardDavProvider = new CardDavProvider(http, secrets);

        var gmailMail = new FakeMailProvider("gmail_oauth")
        {
            OnSync = (acc, _, _) => Task.FromResult(new ProviderSyncResult(acc.Id, "gh1", [], [], [MakeMessage("m_gm_1", acc.Id, "t_gm_1", "Gmail msg")], []))
        };
        var fakeGoogleCal = new FakeCalendarProvider("google_calendar")
        {
            Result = new CalendarSyncResult(
                gmAcc.Id,
                "cal_tok_1",
                [new CalendarRecord("cal_1", gmAcc.Id, "Primary", "#4285F4", true, false)],
                [new CalendarEventRecord("ev_1", "cal_1", "Standup", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(1), [], false)],
                [])
        };
        var fakeGoogleContacts = new FakeContactsProvider("google_contacts")
        {
            Result = new ContactsSyncResult(
                gmAcc.Id,
                "con_tok_1",
                [new AddressBookRecord("ab_1", gmAcc.Id, "Google Contacts", true, false)],
                [new ContactRecord("c_1", "Ada Lovelace", ["ada@example.org"], [])],
                [])
        };

        var engine = new SyncEngine(
            store,
            [jmapProvider, gmailMail],
            calendarProviders: [calDavProvider, fakeGoogleCal],
            contactsProviders: [cardDavProvider, fakeGoogleContacts],
            secrets: secrets);

        // Enqueue optimistic mark_read op before syncing Fastmail.
        await engine.EnqueueMutationAsync(new MailMutationRequest(fmAcc.Id, MailMutationKind.MarkRead, [preMsg.Id]));

        // Fastmail sync: pre-flushes outbox, syncs mail + identity, logs warnings (not errors) for 401 DAV.
        var fmResult = await engine.SyncAccountAsync(fmAcc.Id);
        Assert.Single(fmResult.Messages);
        Assert.Equal(["outbox_flushed", "mail_synced"], eventsOrder);
        Assert.Empty(await store.GetPendingOutboxOpsAsync(fmAcc.Id));
        Assert.Single(await store.GetIdentitiesAsync(fmAcc.Id));
        Assert.NotNull((await store.GetAccountAsync(fmAcc.Id))!.LastSyncedAt);
        Assert.Null((await store.GetAccountAsync(fmAcc.Id))!.LastError);
        Assert.Contains(store.Errors, e => e.AccountId == fmAcc.Id && e.Scope == "calendar_sync" && e.Severity == "warning");
        Assert.Contains(store.Errors, e => e.AccountId == fmAcc.Id && e.Scope == "contacts_sync" && e.Severity == "warning");

        // Gmail sync: persists mail + calendar + events + address book + contacts + cursors.
        await engine.SyncAccountAsync(gmAcc.Id);
        Assert.NotNull(await store.GetMessageAsync("m_gm_1"));
        Assert.Single(await store.GetCalendarsAsync(gmAcc.Id));
        Assert.Single(await store.GetCalendarEventsAsync(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1), "cal_1"));
        Assert.Equal("cal_tok_1", await store.GetSyncCursorAsync(gmAcc.Id, "calendar"));
        Assert.Single(await store.GetAddressBooksAsync(gmAcc.Id));
        Assert.Single(await store.GetContactsAsync());
        Assert.Equal("con_tok_1", await store.GetSyncCursorAsync(gmAcc.Id, "contacts"));
    }

    [Fact]
    public async Task GmailApiProvider_Refreshes_Token_On_401_And_Retries_Get_And_Post()
    {
        var secrets = new InMemorySecretStore();
        await secrets.SetAsync("gm1:oauth_access_token", "expired-tok");
        await secrets.SetAsync("account_secret:gm1:oauth_access_token", "expired-tok");
        await secrets.SetAsync("account_secret:gm1:oauth_refresh_token", "refresh-tok");
        await secrets.SetAsync("account_secret:gm1:oauth_client_id", "client-id-1");
        await secrets.SetAsync("account_secret:gm1:oauth_client_secret", "client-sec-1");

        var refreshCount = 0;
        var postBodies = new List<string>();
        var handler = new MockHttpMessageHandler((req, body) =>
        {
            if (req.RequestUri!.Host == "oauth2.googleapis.com")
            {
                refreshCount++;
                Assert.Contains("refresh_token=refresh-tok", body);
                Assert.Contains("client_id=client-id-1", body);
                var tok = refreshCount == 1 ? "fresh-tok-1" : "fresh-tok-2";
                return MockHttpMessageHandler.JsonResponse($$"""{"access_token":"{{tok}}","expires_in":3600}""");
            }

            if (req.RequestUri.AbsolutePath.EndsWith("/labels"))
            {
                if (req.Headers.Authorization?.Parameter == "expired-tok")
                    return MockHttpMessageHandler.JsonResponse("""{"error":"invalid_token"}""", HttpStatusCode.Unauthorized);
                Assert.Equal("fresh-tok-1", req.Headers.Authorization?.Parameter);
                return MockHttpMessageHandler.JsonResponse("""{"labels":[{"id":"INBOX","name":"INBOX"}]}""");
            }

            if (req.RequestUri.AbsolutePath.EndsWith("/messages") && req.Method == HttpMethod.Get)
                return MockHttpMessageHandler.JsonResponse("""{"messages":[],"historyId":"h9"}""");

            if (req.RequestUri.AbsolutePath.EndsWith("/modify"))
            {
                postBodies.Add(body);
                if (req.Headers.Authorization?.Parameter == "fresh-tok-1")
                    return MockHttpMessageHandler.JsonResponse("""{"error":"expired"}""", HttpStatusCode.Unauthorized);
                Assert.Equal("fresh-tok-2", req.Headers.Authorization?.Parameter);
                return MockHttpMessageHandler.JsonResponse("""{"id":"m1"}""");
            }

            return MockHttpMessageHandler.JsonResponse("{}", HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var provider = new GmailApiProvider(http, secrets, "https://gmail.test/gmail/v1");
        var acc = MakeAccount("gm1", "gmail_oauth", "maya@gmail.com");

        var sync = await provider.SyncAsync(acc, null);
        Assert.Equal("h9", sync.NextCursor);
        Assert.Equal("fresh-tok-1", await secrets.GetAsync("gm1:oauth_access_token"));
        Assert.Equal("fresh-tok-1", await secrets.GetAsync("account_secret:gm1:oauth_access_token"));

        // Verify POST body is cloned cleanly on 401 retry.
        await provider.ApplyMutationAsync(acc, new MailMutationRequest(acc.Id, MailMutationKind.Archive, ["m1"]));
        Assert.Equal(2, postBodies.Count);
        Assert.Equal(postBodies[0], postBodies[1]);
        Assert.Contains("INBOX", postBodies[1]);
        Assert.Equal("fresh-tok-2", await secrets.GetAsync("gm1:oauth_access_token"));
        Assert.Equal("fresh-tok-2", await secrets.GetAsync("account_secret:gm1:oauth_access_token"));
        Assert.Equal(2, refreshCount);
    }

    [Fact]
    public async Task SyncEngine_SendMessageAsync_And_TestAccountConnectionAsync_Work()
    {
        var store = new FakeLocalStore();
        var fmAcc = MakeAccount("fm1", "jmap", "maya@fastmail.com");
        var failAcc = MakeAccount("im1", "imap", "fail@example.com");
        var unknownAcc = MakeAccount("u1", "unknown_proto", "u@example.com");
        await store.UpsertAccountAsync(fmAcc);

        var okProvider = new FakeMailProvider("fastmail_jmap");
        var engine = new SyncEngine(store, [okProvider, new FailingTestMailProvider("imap_smtp")]);

        var events = new List<SyncEngineEventArgs>();
        engine.DataChanged += (_, e) => events.Add(e);

        var sentId = await engine.SendMessageAsync(fmAcc.Id, new SendMessageRequest(
            fmAcc.Id, null,
            new EmailAddress("Maya", fmAcc.Email),
            [new EmailAddress("Bob", "bob@example.org")], [], [],
            "Hi", "Body"));
        Assert.Equal("sent_1", sentId);
        Assert.Contains(events, e => e.AccountId == fmAcc.Id && e.Kind == "sent" && e.Detail == "sent_1");

        var (ok, okMsg) = await engine.TestAccountConnectionAsync(fmAcc);
        Assert.True(ok);
        Assert.Contains("fastmail_jmap", okMsg);

        var (fail, failMsg) = await engine.TestAccountConnectionAsync(failAcc);
        Assert.False(fail);
        Assert.Contains("boom", failMsg);

        var (missing, missingMsg) = await engine.TestAccountConnectionAsync(unknownAcc);
        Assert.False(missing);
        Assert.Contains("unknown_proto", missingMsg);
    }

    private sealed class FailingTestMailProvider(string kind) : IMailProvider
    {
        public string ProviderKind => kind;
        public Task<ProviderSyncResult> SyncAsync(AccountRecord account, string? cursor, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<MessageRecord?> GetMessageAsync(AccountRecord account, string messageId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<byte[]?> DownloadAttachmentAsync(AccountRecord account, string messageId, string attachmentId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<string> SendMessageAsync(AccountRecord account, SendMessageRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task ApplyMutationAsync(AccountRecord account, MailMutationRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> TestConnectionAsync(AccountRecord account, CancellationToken ct = default) => throw new ProviderAuthException("boom");
    }

    private sealed class FakeCalendarProvider(string kind) : ICalendarProvider
    {
        public string ProviderKind => kind;
        public required CalendarSyncResult Result { get; init; }
        public Task<CalendarSyncResult> SyncCalendarsAsync(AccountRecord account, string? cursor, CancellationToken ct = default) => Task.FromResult(Result);
        public Task<CalendarEventRecord> UpsertEventAsync(AccountRecord account, CalendarEventRecord calendarEvent, CancellationToken ct = default) => Task.FromResult(calendarEvent);
        public Task DeleteEventAsync(AccountRecord account, string calendarId, string eventId, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class FakeContactsProvider(string kind) : IContactsProvider
    {
        public string ProviderKind => kind;
        public required ContactsSyncResult Result { get; init; }
        public Task<ContactsSyncResult> SyncContactsAsync(AccountRecord account, string? cursor, CancellationToken ct = default) => Task.FromResult(Result);
        public Task<ContactRecord> UpsertContactAsync(AccountRecord account, string addressBookId, ContactRecord contact, CancellationToken ct = default) => Task.FromResult(contact);
        public Task DeleteContactAsync(AccountRecord account, string addressBookId, string contactId, CancellationToken ct = default) => Task.CompletedTask;
    }
}
