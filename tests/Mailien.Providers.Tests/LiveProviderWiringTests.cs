using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mailien.Domain;
using Mailien.Domain.Contracts;
using Xunit;

namespace Mailien.Providers.Tests;

public sealed class LiveProviderWiringTests
{
    static AccountRecord MakeAccount(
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

    static MessageRecord MakeMessage(string id, string accountId, string threadId, string subject = "Hello") =>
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
            string host = req.RequestUri!.Host;
            if (host == "api.fastmail.com" && req.RequestUri.AbsolutePath == "/jmap/session")
            {
                return MockHttpMessageHandler.JsonResponse(/*lang=json,strict*/ """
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
                return MockHttpMessageHandler.JsonResponse(/*lang=json,strict*/ """{"items":[]}""");
            return host == "people.googleapis.com"
                ? MockHttpMessageHandler.JsonResponse(/*lang=json,strict*/ """{"connections":[]}""")
                : MockHttpMessageHandler.JsonResponse("{}", HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var fmAcc = MakeAccount("fm1", "fastmail", "maya@fastmail.com", "https://api.fastmail.com/jmap/session");
        var jmap = new FastmailJmapProvider(http, secrets);
        Assert.True(await jmap.TestConnectionAsync(fmAcc));
        Assert.Equal("Bearer desktop-jmap-secret", handler.Requests[0].AuthHeader);

        // Even with ServerUrl pointing to JMAP session, CalDAV/CardDAV derive Fastmail DAV URLs.
        var calDav = new CalDavProvider(http, secrets);
        _ = await calDav.SyncCalendarsAsync(fmAcc, null);
        Assert.Equal("caldav.fastmail.com", handler.Requests[1].Uri.Host);
        Assert.StartsWith("Basic ", handler.Requests[1].AuthHeader);

        var cardDav = new CardDavProvider(http, secrets);
        _ = await cardDav.SyncContactsAsync(fmAcc, null);
        Assert.Equal("carddav.fastmail.com", handler.Requests[2].Uri.Host);
        Assert.StartsWith("Basic ", handler.Requests[2].AuthHeader);

        var gmAcc = MakeAccount("gm1", "gmail_oauth", "maya@gmail.com");
        _ = await new GoogleCalendarProvider(http, secrets).SyncCalendarsAsync(gmAcc, null);
        Assert.Equal("Bearer desktop-google-tok", handler.Requests[3].AuthHeader);

        _ = await new GoogleContactsProvider(http, secrets).SyncContactsAsync(gmAcc, null);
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
            string host = req.RequestUri!.Host;
            if (host == "api.fastmail.com" && req.RequestUri.AbsolutePath == "/jmap/session")
            {
                return MockHttpMessageHandler.JsonResponse(/*lang=json,strict*/ """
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
                    string name = c[0].GetString()!;
                    string callId = c[2].GetString()!;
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
            return host is "caldav.fastmail.com" or "carddav.fastmail.com"
                ? MockHttpMessageHandler.XmlResponse("<error/>", HttpStatusCode.Unauthorized)
                : MockHttpMessageHandler.JsonResponse("{}", HttpStatusCode.NotFound);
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
        _ = Assert.Single(fmResult.Messages);
        Assert.Equal(["outbox_flushed", "mail_synced"], eventsOrder);
        Assert.Empty(await store.GetPendingOutboxOpsAsync(fmAcc.Id));
        _ = Assert.Single(await store.GetIdentitiesAsync(fmAcc.Id));
        _ = Assert.NotNull((await store.GetAccountAsync(fmAcc.Id))!.LastSyncedAt);
        Assert.Null((await store.GetAccountAsync(fmAcc.Id))!.LastError);
        Assert.Contains(store.Errors, e => e.AccountId == fmAcc.Id && e.Scope == "calendar_sync" && e.Severity == "warning");
        Assert.Contains(store.Errors, e => e.AccountId == fmAcc.Id && e.Scope == "contacts_sync" && e.Severity == "warning");

        // Gmail sync: persists mail + calendar + events + address book + contacts + cursors.
        _ = await engine.SyncAccountAsync(gmAcc.Id);
        Assert.NotNull(await store.GetMessageAsync("m_gm_1"));
        _ = Assert.Single(await store.GetCalendarsAsync(gmAcc.Id));
        _ = Assert.Single(await store.GetCalendarEventsAsync(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1), "cal_1"));
        Assert.Equal("cal_tok_1", await store.GetSyncCursorAsync(gmAcc.Id, "calendar"));
        _ = Assert.Single(await store.GetAddressBooksAsync(gmAcc.Id));
        _ = Assert.Single(await store.GetContactsAsync());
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

        int refreshCount = 0;
        var postBodies = new List<string>();
        var handler = new MockHttpMessageHandler((req, body) =>
        {
            if (req.RequestUri!.Host == "oauth2.googleapis.com")
            {
                refreshCount++;
                Assert.Contains("refresh_token=refresh-tok", body);
                Assert.Contains("client_id=client-id-1", body);
                string tok = refreshCount == 1 ? "fresh-tok-1" : "fresh-tok-2";
                return MockHttpMessageHandler.JsonResponse($$"""{"access_token":"{{tok}}","expires_in":3600}""");
            }

            if (req.RequestUri.AbsolutePath.EndsWith("/labels", StringComparison.Ordinal))
            {
                if (req.Headers.Authorization?.Parameter == "expired-tok")
                    return MockHttpMessageHandler.JsonResponse(/*lang=json,strict*/ """{"error":"invalid_token"}""", HttpStatusCode.Unauthorized);
                Assert.Equal("fresh-tok-1", req.Headers.Authorization?.Parameter);
                return MockHttpMessageHandler.JsonResponse(/*lang=json,strict*/ """{"labels":[{"id":"INBOX","name":"INBOX"}]}""");
            }

            if (req.RequestUri.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal) && req.Method == HttpMethod.Get)
                return MockHttpMessageHandler.JsonResponse(/*lang=json,strict*/ """{"messages":[],"historyId":"h9"}""");

            if (req.RequestUri.AbsolutePath.EndsWith("/modify", StringComparison.Ordinal))
            {
                postBodies.Add(body);
                if (req.Headers.Authorization?.Parameter == "fresh-tok-1")
                    return MockHttpMessageHandler.JsonResponse(/*lang=json,strict*/ """{"error":"expired"}""", HttpStatusCode.Unauthorized);
                Assert.Equal("fresh-tok-2", req.Headers.Authorization?.Parameter);
                return MockHttpMessageHandler.JsonResponse(/*lang=json,strict*/ """{"id":"m1"}""");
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

        string sentId = await engine.SendMessageAsync(fmAcc.Id, new SendMessageRequest(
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

    [Fact]
    public async Task GoogleCalendar_UsesPerCalendarSyncTokens_RecoversFrom410_Paginates_AndParsesMetadata()
    {
        var secrets = new InMemorySecretStore();
        await secrets.SetAsync("gm1:oauth_access_token", "expired-tok");
        await secrets.SetAsync("gm1:oauth_refresh_token", "refresh-tok");
        await secrets.SetAsync("gm1:oauth_client_id", "cid");

        int cal1Attempt = 0;
        var handler = new MockHttpMessageHandler((req, body) =>
        {
            var uri = req.RequestUri!;
            if (uri.Host == "oauth2.googleapis.com")
                return MockHttpMessageHandler.JsonResponse(/*lang=json,strict*/ """{"access_token":"fresh-tok","expires_in":3600}""");

            if (req.Headers.Authorization?.Parameter != "fresh-tok")
                return MockHttpMessageHandler.JsonResponse(/*lang=json,strict*/ """{"error":"unauthorized"}""", HttpStatusCode.Unauthorized);

            if (uri.AbsolutePath.EndsWith("/calendarList", StringComparison.Ordinal))
            {
                return !uri.Query.Contains("pageToken=p2")
                    ? MockHttpMessageHandler.JsonResponse(/*lang=json,strict*/ """{"items":[{"id":"cal1","summary":"Primary","primary":true,"backgroundColor":"#14a434","accessRole":"owner","selected":true}],"nextPageToken":"p2"}""")
                    : MockHttpMessageHandler.JsonResponse(/*lang=json,strict*/ """{"items":[{"id":"cal2","summaryOverride":"Team Cal","backgroundColor":"#60a5fa","accessRole":"reader","selected":false}]}""");
            }

            if (uri.AbsolutePath.Contains("/calendars/cal1/events"))
            {
                if (uri.Query.Contains("syncToken=stale-tok-1"))
                {
                    cal1Attempt++;
                    return MockHttpMessageHandler.JsonResponse(/*lang=json,strict*/ """{"error":{"code":410,"message":"Sync token is no longer valid."}}""", HttpStatusCode.Gone);
                }
                return MockHttpMessageHandler.JsonResponse(/*lang=json,strict*/ """
                {
                  "items": [{
                    "id": "e1",
                    "summary": "Weekly Sync",
                    "location": "Room A",
                    "description": "Agenda notes",
                    "start": {"dateTime": "2026-12-25T10:00:00Z"},
                    "end": {"dateTime": "2026-12-25T11:00:00Z"},
                    "recurrence": ["RRULE:FREQ=WEEKLY"]
                  }],
                  "nextSyncToken": "new-tok-1"
                }
                """);
            }

            if (uri.AbsolutePath.Contains("/calendars/cal2/events"))
            {
                Assert.Contains("syncToken=good-tok-2", uri.Query);
                Assert.DoesNotContain("stale-tok-1", uri.Query);
                return MockHttpMessageHandler.JsonResponse(/*lang=json,strict*/ """
                {
                  "items": [{
                    "id": "e2",
                    "summary": "Holiday",
                    "start": {"date": "2026-12-26"},
                    "end": {"date": "2026-12-27"}
                  }],
                  "nextSyncToken": "new-tok-2"
                }
                """);
            }

            return MockHttpMessageHandler.JsonResponse("{}", HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var provider = new GoogleCalendarProvider(http, secrets, "https://gcal.test/calendar/v3");
        var acc = MakeAccount("gm1", "gmail_oauth", "rob@gmail.com");

        // 1. Per-calendar cursor map handles 410 on cal1 while keeping incremental sync on cal2.
        string initialCursor = GoogleCalendarProvider.SerializeCursorMap(new Dictionary<string, string>
        {
            ["cal1"] = "stale-tok-1",
            ["cal2"] = "good-tok-2"
        });
        var res = await provider.SyncCalendarsAsync(acc, initialCursor);

        Assert.Equal(1, cal1Attempt);
        Assert.Equal(2, res.Calendars.Count);
        Assert.Equal("Team Cal", res.Calendars[1].Name);
        Assert.True(res.Calendars[1].IsReadOnly);
        Assert.False(res.Calendars[1].IsVisible);

        var e1 = Assert.Single(res.Events, e => e.Id == CalendarEventIdScope.Scope("cal1", "e1"));
        Assert.Equal("cal1", e1.CalendarId);
        Assert.Equal("Room A", e1.Location);
        Assert.Equal("Agenda notes", e1.Description);
        Assert.Equal("FREQ=WEEKLY", e1.RRule);

        var nextMap = GoogleCalendarProvider.ParseCursorMap(res.NextCursor);
        Assert.Equal("new-tok-1", nextMap["cal1"]);
        Assert.Equal("new-tok-2", nextMap["cal2"]);

        // 2. Legacy opaque single-token cursor resets cleanly to empty map.
        Assert.Empty(GoogleCalendarProvider.ParseCursorMap("CM-4lMWR4JYDEM-4lMWR4JYDGAUgp4OD8wMop4OD8wM="));
    }

    [Fact]
    public async Task GoogleContacts_RecoversFrom410_Paginates_AndRetriesOn401()
    {
        var secrets = new InMemorySecretStore();
        await secrets.SetAsync("gm1:oauth_access_token", "expired-tok");
        await secrets.SetAsync("gm1:oauth_refresh_token", "refresh-tok");
        await secrets.SetAsync("gm1:oauth_client_id", "cid");

        var handler = new MockHttpMessageHandler((req, _) =>
        {
            var uri = req.RequestUri!;
            if (uri.Host == "oauth2.googleapis.com")
                return MockHttpMessageHandler.JsonResponse(/*lang=json,strict*/ """{"access_token":"fresh-tok","expires_in":3600}""");
            if (req.Headers.Authorization?.Parameter != "fresh-tok")
                return MockHttpMessageHandler.JsonResponse(/*lang=json,strict*/ """{"error":"unauthorized"}""", HttpStatusCode.Unauthorized);

            if (uri.Query.Contains("syncToken=expired-sync"))
                return MockHttpMessageHandler.JsonResponse(/*lang=json,strict*/ """{"error":{"code":410}}""", HttpStatusCode.Gone);

            return !uri.Query.Contains("pageToken=p2")
                ? MockHttpMessageHandler.JsonResponse(/*lang=json,strict*/ """{"connections":[{"resourceName":"people/1","names":[{"displayName":"Ada"}],"emailAddresses":[{"value":"ada@example.org"}]}],"nextPageToken":"p2"}""")
                : MockHttpMessageHandler.JsonResponse(/*lang=json,strict*/ """{"connections":[{"resourceName":"people/2","names":[{"displayName":"Grace"}],"emailAddresses":[{"value":"grace@example.org"}]}],"nextSyncToken":"tok-contacts-2"}""");
        });

        using var http = new HttpClient(handler);
        var provider = new GoogleContactsProvider(http, secrets, "https://people.test/v1");
        var res = await provider.SyncContactsAsync(MakeAccount("gm1", "gmail_oauth", "rob@gmail.com"), "expired-sync");

        Assert.True(res.FullSync);
        Assert.Equal("tok-contacts-2", res.NextCursor);
        Assert.Equal(2, res.Contacts.Count);
    }

    [Fact]
    public async Task CalDav_And_CardDav_DiscoverWellKnown_PreserveAuthOnRedirect_FallbackUsername_AndFilterReadOnly()
    {
        var store = new FakeLocalStore();
        var acc = new AccountRecord(
            "fm1", "rob@fastmail.com", "Rob", "fastmail_jmap",
            "https://api.fastmail.com/jmap/session", "rob@fastmail.com",
            true, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
            SupportsJmap: true, SupportsCalDav: true, SupportsCardDav: true,
            CalDavUrl: "https://caldav.fastmail.com",
            CardDavUrl: "https://carddav.fastmail.com");
        await store.UpsertAccountAsync(acc);
        await store.UpsertIdentityAsync(new IdentityRecord("id1", "fm1", "rob@heckart.me", "Rob", null, "", IsDefault: true));
        await store.UpsertIdentityAsync(new IdentityRecord("id-wild", "fm1", "*@caballus.tech", "Wild", null, "", IsDefault: false));

        var secrets = new InMemorySecretStore();
        await secrets.SetAsync("fm1:fastmail_app_password", "app-pw");

        string expectedGoodAuth = "Basic " + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("rob@heckart.me:app-pw"));

        var handler = new MockHttpMessageHandler((req, _) =>
        {
            var uri = req.RequestUri!;
            if (req.Headers.Authorization?.ToString() != expectedGoodAuth)
                return MockHttpMessageHandler.XmlResponse("<err/>", HttpStatusCode.Unauthorized);

            if (uri.Host == "caldav.fastmail.com" && uri.AbsolutePath == "/.well-known/caldav")
            {
                var redir = new HttpResponseMessage(HttpStatusCode.MovedPermanently);
                redir.Headers.Location = new Uri("/dav/calendars/", UriKind.Relative);
                return redir;
            }
            if (uri.Host == "caldav.fastmail.com" && uri.AbsolutePath == "/dav/calendars/")
            {
                return MockHttpMessageHandler.XmlResponse("""
                    <d:multistatus xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav">
                      <d:response><d:href>/dav/calendars/</d:href><d:propstat><d:status>HTTP/1.1 200 OK</d:status><d:prop>
                        <d:current-user-principal><d:href>/dav/principals/user/rob%40heckart.me/</d:href></d:current-user-principal>
                      </d:prop></d:propstat></d:response>
                    </d:multistatus>
                    """);
            }
            if (uri.Host == "caldav.fastmail.com" && uri.AbsolutePath == "/dav/principals/user/rob%40heckart.me/")
            {
                return MockHttpMessageHandler.XmlResponse("""
                    <d:multistatus xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav">
                      <d:response><d:href>/dav/principals/user/rob%40heckart.me/</d:href><d:propstat><d:status>HTTP/1.1 200 OK</d:status><d:prop>
                        <c:calendar-home-set><d:href>/dav/calendars/user/rob%40heckart.me/</d:href></c:calendar-home-set>
                      </d:prop></d:propstat></d:response>
                    </d:multistatus>
                    """);
            }
            if (uri.Host == "caldav.fastmail.com" && uri.AbsolutePath == "/dav/calendars/user/rob%40heckart.me/")
            {
                return MockHttpMessageHandler.XmlResponse("""
                    <d:multistatus xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav" xmlns:ic="http://apple.com/ns/ical/">
                      <d:response><d:href>/dav/calendars/user/rob%40heckart.me/personal/</d:href><d:propstat><d:status>HTTP/1.1 200 OK</d:status><d:prop>
                        <d:displayname>Personal</d:displayname>
                        <ic:calendar-color>#14a434ff</ic:calendar-color>
                        <d:resourcetype><d:collection/><c:calendar/></d:resourcetype>
                        <c:supported-calendar-component-set><c:comp name="VEVENT"/></c:supported-calendar-component-set>
                        <d:current-user-privilege-set><d:privilege><d:read/></d:privilege><d:privilege><d:write/></d:privilege></d:current-user-privilege-set>
                      </d:prop></d:propstat></d:response>
                      <d:response><d:href>/dav/calendars/user/rob%40heckart.me/tasks/</d:href><d:propstat><d:status>HTTP/1.1 200 OK</d:status><d:prop>
                        <d:displayname>Tasks</d:displayname>
                        <d:resourcetype><d:collection/><c:calendar/></d:resourcetype>
                        <c:supported-calendar-component-set><c:comp name="VTODO"/></c:supported-calendar-component-set>
                      </d:prop></d:propstat></d:response>
                      <d:response><d:href>/dav/calendars/user/rob%40heckart.me/holidays/</d:href><d:propstat><d:status>HTTP/1.1 200 OK</d:status><d:prop>
                        <d:displayname>Holidays</d:displayname>
                        <d:resourcetype><d:collection/><c:calendar/></d:resourcetype>
                        <d:current-user-privilege-set><d:privilege><d:read/></d:privilege></d:current-user-privilege-set>
                      </d:prop></d:propstat></d:response>
                    </d:multistatus>
                    """);
            }
            if (uri.Host == "caldav.fastmail.com" && req.Method.Method == "REPORT")
                return MockHttpMessageHandler.XmlResponse("""<d:multistatus xmlns:d="DAV:"/>""");

            if (uri.Host == "carddav.fastmail.com" && uri.AbsolutePath == "/.well-known/carddav")
            {
                return MockHttpMessageHandler.XmlResponse("""
                    <d:multistatus xmlns:d="DAV:" xmlns:card="urn:ietf:params:xml:ns:carddav">
                      <d:response><d:href>/.well-known/carddav</d:href><d:propstat><d:status>HTTP/1.1 200 OK</d:status><d:prop>
                        <card:addressbook-home-set><d:href>/dav/addressbooks/user/rob%40heckart.me/</d:href></card:addressbook-home-set>
                      </d:prop></d:propstat></d:response>
                    </d:multistatus>
                    """);
            }
            if (uri.Host == "carddav.fastmail.com" && uri.AbsolutePath == "/dav/addressbooks/user/rob%40heckart.me/")
            {
                return MockHttpMessageHandler.XmlResponse("""
                    <d:multistatus xmlns:d="DAV:" xmlns:card="urn:ietf:params:xml:ns:carddav">
                      <d:response><d:href>/dav/addressbooks/user/rob%40heckart.me/default/</d:href><d:propstat><d:status>HTTP/1.1 200 OK</d:status><d:prop>
                        <d:displayname>Contacts</d:displayname>
                        <d:resourcetype><d:collection/><card:addressbook/></d:resourcetype>
                      </d:prop></d:propstat></d:response>
                    </d:multistatus>
                    """);
            }
            return uri.Host == "carddav.fastmail.com" && req.Method.Method == "REPORT"
                ? MockHttpMessageHandler.XmlResponse("""<d:multistatus xmlns:d="DAV:"/>""")
                : MockHttpMessageHandler.XmlResponse("<notfound/>", HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var calRes = await new CalDavProvider(http, secrets, store).SyncCalendarsAsync(acc, null);
        Assert.Equal(2, calRes.Calendars.Count);
        Assert.Equal("#14A434", calRes.Calendars[0].Color);
        Assert.False(calRes.Calendars[0].IsReadOnly);
        Assert.True(calRes.Calendars[1].IsReadOnly);

        var cardRes = await new CardDavProvider(http, secrets, store).SyncContactsAsync(acc, null);
        _ = Assert.Single(cardRes.AddressBooks);
        Assert.Equal("Contacts", cardRes.AddressBooks[0].Name);
    }

    [Fact]
    public async Task SyncEngine_PreservesLocalCalendarVisibilityAcrossSync()
    {
        var store = new FakeLocalStore();
        var acc = MakeAccount("gm1", "gmail_oauth", "rob@gmail.com");
        await store.UpsertAccountAsync(acc);
        await store.UpsertCalendarAsync(new CalendarRecord("cal-hidden", "gm1", "Hidden", "#fbe983", false, false, IsVisible: false));

        var fakeMail = new FakeMailProvider("gmail_oauth")
        {
            OnSync = (a, _, _) => Task.FromResult(new ProviderSyncResult(a.Id, "h1", [], [], [], []))
        };
        var fakeCal = new FakeCalendarProvider("google_calendar")
        {
            Result = new CalendarSyncResult(
                "gm1",
                "tok1",
                [new CalendarRecord("cal-hidden", "gm1", "Hidden Renamed", "#fbe983", false, false, IsVisible: true)],
                [],
                [])
        };

        var engine = new SyncEngine(store, [fakeMail], calendarProviders: [fakeCal]);
        _ = await engine.SyncAccountAsync("gm1");

        var saved = Assert.Single(await store.GetCalendarsAsync("gm1"));
        Assert.Equal("Hidden Renamed", saved.Name);
        Assert.False(saved.IsVisible);
    }

    [Fact]
    public async Task GoogleCalendar_And_CalDav_ScopeEventIdsPerCalendar_PreventingCrossCalendarOverwrite()
    {
        var secrets = new InMemorySecretStore();
        await secrets.SetAsync("gm1:oauth_access_token", "tok-g");
        await secrets.SetAsync("dav1:password", "pw-d");

        var googleRequests = new List<(string Method, string Path, string Body)>();
        var googleHandler = new MockHttpMessageHandler((req, body) =>
        {
            string path = req.RequestUri!.AbsolutePath;
            googleRequests.Add((req.Method.Method, path, body));

            if (path.EndsWith("/calendarList", StringComparison.Ordinal))
            {
                return MockHttpMessageHandler.JsonResponse(/*lang=json,strict*/ """
                {
                  "items": [
                    { "id": "rob@gmail.com", "summary": "rob@gmail.com", "primary": true, "accessRole": "owner", "selected": true },
                    { "id": "danielle@gmail.com", "summary": "danielle@gmail.com", "primary": false, "accessRole": "owner", "selected": true }
                  ]
                }
                """);
            }

            if (path.Contains("/calendars/rob%40gmail.com/events") && req.Method == HttpMethod.Get)
            {
                return MockHttpMessageHandler.JsonResponse(/*lang=json,strict*/ """
                {
                  "items": [{
                    "id": "shared_ev_1",
                    "summary": "Rob / Dr. Cirillo",
                    "start": { "dateTime": "2026-12-31T18:00:00Z" },
                    "end": { "dateTime": "2026-12-31T19:00:00Z" }
                  }],
                  "nextSyncToken": "tok-rob"
                }
                """);
            }

            if (path.Contains("/calendars/danielle%40gmail.com/events") && req.Method == HttpMethod.Get)
            {
                return MockHttpMessageHandler.JsonResponse(/*lang=json,strict*/ """
                {
                  "items": [
                    {
                      "id": "shared_ev_1",
                      "summary": "Rob / Dr. Cirillo",
                      "start": { "dateTime": "2026-12-31T18:00:00Z" },
                      "end": { "dateTime": "2026-12-31T19:00:00Z" }
                    },
                    {
                      "id": "cancelled_ev_1",
                      "status": "cancelled"
                    }
                  ],
                  "nextSyncToken": "tok-dan"
                }
                """);
            }

            if (req.Method == HttpMethod.Put)
            {
                return MockHttpMessageHandler.JsonResponse(/*lang=json,strict*/ """
                {
                  "id": "shared_ev_1",
                  "summary": "Updated Title",
                  "start": { "dateTime": "2026-12-31T18:00:00Z" },
                  "end": { "dateTime": "2026-12-31T19:00:00Z" }
                }
                """);
            }

            return req.Method == HttpMethod.Delete
                ? new HttpResponseMessage(HttpStatusCode.NoContent)
                : MockHttpMessageHandler.JsonResponse("{}", HttpStatusCode.NotFound);
        });

        using var googleHttp = new HttpClient(googleHandler);
        var googleProvider = new GoogleCalendarProvider(googleHttp, secrets, "https://gcal.test/calendar/v3");
        var gmAcc = MakeAccount("gm1", "gmail_oauth", "rob@gmail.com");

        var gRes = await googleProvider.SyncCalendarsAsync(gmAcc, null);
        Assert.Equal(2, gRes.Events.Count);
        Assert.Contains(gRes.DeletedEventIds, id => id == "danielle@gmail.com::ev::cancelled_ev_1");

        var gStore = new FakeLocalStore();
        foreach (var cal in gRes.Calendars)
            await gStore.UpsertCalendarAsync(cal);
        await gStore.UpsertCalendarEventsAsync(gRes.Events);

        var start = new DateTimeOffset(2026, 12, 30, 0, 0, 0, TimeSpan.Zero);
        var end = new DateTimeOffset(2027, 1, 2, 0, 0, 0, TimeSpan.Zero);
        var robStored = Assert.Single(await gStore.GetCalendarEventsAsync(start, end, "rob@gmail.com"));
        var danStored = Assert.Single(await gStore.GetCalendarEventsAsync(start, end, "danielle@gmail.com"));
        Assert.Equal("rob@gmail.com::ev::shared_ev_1", robStored.Id);
        Assert.Equal("danielle@gmail.com::ev::shared_ev_1", danStored.Id);

        var gUpdated = await googleProvider.UpsertEventAsync(gmAcc, robStored with { Title = "Updated Title" });
        Assert.Equal("rob@gmail.com::ev::shared_ev_1", gUpdated.Id);
        var gPut = Assert.Single(googleRequests, r => r.Method == "PUT");
        Assert.EndsWith("/calendars/rob%40gmail.com/events/shared_ev_1", gPut.Path);
        Assert.Contains("\"id\":\"shared_ev_1\"", gPut.Body);
        Assert.DoesNotContain("::ev::", gPut.Body);

        await googleProvider.DeleteEventAsync(gmAcc, "rob@gmail.com", robStored.Id);
        var gDel = Assert.Single(googleRequests, r => r.Method == "DELETE");
        Assert.EndsWith("/calendars/rob%40gmail.com/events/shared_ev_1", gDel.Path);

        // CalDAV scoping across two calendars with identical UID.
        var davRequests = new List<(string Method, string Path, string Body)>();
        string davXml = """
            <d:multistatus xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav">
              <d:response><d:href>/cal/cal1/</d:href><d:propstat><d:prop>
                <d:displayname>Cal 1</d:displayname>
                <d:resourcetype><d:collection/><c:calendar/></d:resourcetype>
              </d:prop></d:propstat></d:response>
              <d:response><d:href>/cal/cal2/</d:href><d:propstat><d:prop>
                <d:displayname>Cal 2</d:displayname>
                <d:resourcetype><d:collection/><c:calendar/></d:resourcetype>
              </d:prop></d:propstat></d:response>
            </d:multistatus>
            """;
        string davRpt = """
            <d:multistatus xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav">
              <d:response><d:propstat><d:prop><c:calendar-data>BEGIN:VCALENDAR
            VERSION:2.0
            BEGIN:VEVENT
            UID:shared-uid-1
            DTSTART:20261231T180000Z
            DTEND:20261231T190000Z
            SUMMARY:Shared DAV Event
            END:VEVENT
            END:VCALENDAR</c:calendar-data></d:prop></d:propstat></d:response>
            </d:multistatus>
            """;
        var davHandler = new MockHttpMessageHandler((req, body) =>
        {
            davRequests.Add((req.Method.Method, req.RequestUri!.AbsolutePath, body));
            if (req.Method.Method == "PROPFIND")
                return MockHttpMessageHandler.XmlResponse(davXml);
            if (req.Method.Method == "REPORT")
                return MockHttpMessageHandler.XmlResponse(davRpt);
            return req.Method == HttpMethod.Put || req.Method == HttpMethod.Delete
                ? new HttpResponseMessage(HttpStatusCode.NoContent)
                : MockHttpMessageHandler.XmlResponse("<err/>", HttpStatusCode.NotFound);
        });
        using var davHttp = new HttpClient(davHandler);
        var davProvider = new CalDavProvider(davHttp, secrets);
        var davAcc = MakeAccount("dav1", "caldav", serverUrl: "https://dav.example.org/cal");

        var dRes = await davProvider.SyncCalendarsAsync(davAcc, null);
        Assert.Equal(2, dRes.Calendars.Count);
        Assert.Equal(2, dRes.Events.Count);
        Assert.Contains(dRes.Events, e => e.Id == "https://dav.example.org/cal/cal1/::ev::shared-uid-1" && e.CalendarId == "https://dav.example.org/cal/cal1/");
        Assert.Contains(dRes.Events, e => e.Id == "https://dav.example.org/cal/cal2/::ev::shared-uid-1" && e.CalendarId == "https://dav.example.org/cal/cal2/");

        var dStore = new FakeLocalStore();
        await dStore.UpsertCalendarEventsAsync(dRes.Events);
        _ = Assert.Single(await dStore.GetCalendarEventsAsync(start, end, "https://dav.example.org/cal/cal1/"));
        _ = Assert.Single(await dStore.GetCalendarEventsAsync(start, end, "https://dav.example.org/cal/cal2/"));

        var cal1Ev = dRes.Events.First(e => e.CalendarId.EndsWith("/cal1/", StringComparison.Ordinal));
        var dUpdated = await davProvider.UpsertEventAsync(davAcc, cal1Ev);
        Assert.Equal("https://dav.example.org/cal/cal1/::ev::shared-uid-1", dUpdated.Id);
        var dPut = Assert.Single(davRequests, r => r.Method == "PUT");
        Assert.EndsWith("/cal/cal1/shared-uid-1.ics", dPut.Path);
        Assert.Contains("UID:shared-uid-1", dPut.Body);
        Assert.DoesNotContain("::ev::", dPut.Body);

        await davProvider.DeleteEventAsync(davAcc, cal1Ev.CalendarId, cal1Ev.Id);
        var dDel = Assert.Single(davRequests, r => r.Method == "DELETE");
        Assert.EndsWith("/cal/cal1/shared-uid-1.ics", dDel.Path);
    }

    sealed class FailingTestMailProvider(string kind) : IMailProvider
    {
        public string ProviderKind => kind;
        public Task<ProviderSyncResult> SyncAsync(AccountRecord account, string? cursor, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<MessageRecord?> GetMessageAsync(AccountRecord account, string messageId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<byte[]?> DownloadAttachmentAsync(AccountRecord account, string messageId, string attachmentId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<string> SendMessageAsync(AccountRecord account, SendMessageRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task ApplyMutationAsync(AccountRecord account, MailMutationRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> TestConnectionAsync(AccountRecord account, CancellationToken ct = default) => throw new ProviderAuthException("boom");
    }

    sealed class FakeCalendarProvider(string kind) : ICalendarProvider
    {
        public string ProviderKind => kind;
        public required CalendarSyncResult Result { get; init; }
        public Task<CalendarSyncResult> SyncCalendarsAsync(AccountRecord account, string? cursor, CancellationToken ct = default) => Task.FromResult(Result);
        public Task<CalendarEventRecord> UpsertEventAsync(AccountRecord account, CalendarEventRecord calendarEvent, CancellationToken ct = default) => Task.FromResult(calendarEvent);
        public Task DeleteEventAsync(AccountRecord account, string calendarId, string eventId, CancellationToken ct = default) => Task.CompletedTask;
    }

    sealed class FakeContactsProvider(string kind) : IContactsProvider
    {
        public string ProviderKind => kind;
        public required ContactsSyncResult Result { get; init; }
        public Task<ContactsSyncResult> SyncContactsAsync(AccountRecord account, string? cursor, CancellationToken ct = default) => Task.FromResult(Result);
        public Task<ContactRecord> UpsertContactAsync(AccountRecord account, string addressBookId, ContactRecord contact, CancellationToken ct = default) => Task.FromResult(contact);
        public Task DeleteContactAsync(AccountRecord account, string addressBookId, string contactId, CancellationToken ct = default) => Task.CompletedTask;
    }
}
