using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Mailien.AI;
using Mailien.Crypto;
using Mailien.Data;
using Mailien.Domain;
using Mailien.Domain.Contracts;
using Mailien.Intelligence;
using Mailien.Providers;
using Mailien.Query;
using Mailien.UI.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Mailien.Desktop.Tests;

public sealed class DesktopSyncWiringTests
{
    sealed class StubHttpHandler(Func<HttpRequestMessage, string, HttpResponseMessage> handler) : HttpMessageHandler
    {
        readonly Func<HttpRequestMessage, string, HttpResponseMessage> sendHandler = handler;

        public List<(string Method, Uri Uri, string? AuthHeader, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.Method.Method, request.RequestUri!, request.Headers.Authorization?.ToString(), body));
            return sendHandler(request, body);
        }
    }

    sealed class RecordingMailProvider(string kind) : IMailProvider
    {
        public string ProviderKind { get; } = kind;
        public Func<AccountRecord, SendMessageRequest, CancellationToken, Task<string>>? OnSend { get; set; }
        public Func<AccountRecord, MailMutationRequest, CancellationToken, Task>? OnMutate { get; set; }
        public List<SendMessageRequest> SentRequests { get; } = [];
        public List<MailMutationRequest> Mutations { get; } = [];

        public Task<ProviderSyncResult> SyncAsync(AccountRecord account, string? cursor, CancellationToken ct = default) =>
            Task.FromResult(new ProviderSyncResult(account.Id, cursor ?? "c1", [], [], [], []));

        public Task<MessageRecord?> GetMessageAsync(AccountRecord account, string messageId, CancellationToken ct = default) =>
            Task.FromResult<MessageRecord?>(null);

        public Task<byte[]?> DownloadAttachmentAsync(AccountRecord account, string messageId, string attachmentId, CancellationToken ct = default) =>
            Task.FromResult<byte[]?>(null);

        public Task<string> SendMessageAsync(AccountRecord account, SendMessageRequest request, CancellationToken ct = default)
        {
            SentRequests.Add(request);
            return OnSend is not null
                ? OnSend(account, request, ct)
                : Task.FromResult("remote-sent-id-1");
        }

        public Task ApplyMutationAsync(AccountRecord account, MailMutationRequest request, CancellationToken ct = default)
        {
            Mutations.Add(request);
            return OnMutate is not null
                ? OnMutate(account, request, ct)
                : Task.CompletedTask;
        }

        public Task<bool> TestConnectionAsync(AccountRecord account, CancellationToken ct = default) =>
            Task.FromResult(true);
    }

    static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    static HttpResponseMessage XmlResponse(string xml, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status)
        {
            Content = new StringContent(xml, Encoding.UTF8, "application/xml")
        };

    static AccountRecord MakeAccount(
        string id,
        string provider,
        string email = "maya@example.com",
        string? serverUrl = null,
        string? calDavUrl = null,
        string? cardDavUrl = null) =>
        new(
            Id: id,
            Email: email,
            DisplayName: "Maya",
            Provider: provider,
            ServerUrl: serverUrl,
            Username: email,
            Enabled: true,
            CreatedAt: DateTimeOffset.UtcNow,
            UpdatedAt: DateTimeOffset.UtcNow,
            CalDavUrl: calDavUrl,
            CardDavUrl: cardDavUrl);

    [Fact]
    public async Task RegisterCoreServices_WiresLiveProviders_SyncEngine_CloudSync_AndWorkspaceState_WithScopeValidation()
    {
        var services = new ServiceCollection();
        var options = new DesktopLaunchOptions(Demo: true, Mcp: false, Background: false);
        DesktopCoreServices.RegisterCoreServices(services, options);
        // Calling RegisterCoreServices twice should remain idempotent (no duplicate provider registrations).
        DesktopCoreServices.RegisterCoreServices(services, options);

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });

        var mailKinds = provider.GetServices<IMailProvider>().Select(p => p.ProviderKind).ToList();
        Assert.Equal(["fastmail_jmap", "gmail_oauth", "imap_smtp"], mailKinds);

        var calKinds = provider.GetServices<ICalendarProvider>().Select(p => p.ProviderKind).ToList();
        Assert.Equal(["caldav", "google_calendar"], calKinds);

        var contactKinds = provider.GetServices<IContactsProvider>().Select(p => p.ProviderKind).ToList();
        Assert.Equal(["carddav", "google_contacts"], contactKinds);

        var http = provider.GetRequiredService<HttpClient>();
        Assert.Equal(TimeSpan.FromSeconds(30), http.Timeout);
        Assert.Equal("Mailien/1.0", http.DefaultRequestHeaders.UserAgent.ToString());

        var syncEngine = provider.GetRequiredService<SyncEngine>();
        var iSyncEngine = provider.GetRequiredService<ISyncEngine>();
        Assert.Same(syncEngine, iSyncEngine);

        // WorkspaceStateService and DesktopCloudSyncService resolve from root without scope errors.
        var ws1 = provider.GetRequiredService<WorkspaceStateService>();
        var ws2 = provider.GetRequiredService<WorkspaceStateService>();
        Assert.Same(ws1, ws2);
        Assert.NotNull(provider.GetRequiredService<DesktopCloudSyncService>());

        await ws1.LoadPersistedRevisionsAsync();
        await ws1.FlushPersistenceAsync();
        var store = provider.GetRequiredService<LocalDbStore>();
        Assert.NotEmpty(await store.ListSpecRevisionsAsync());

        // LocalDesktopSettingsService delegates cloud sync status & sync to DesktopCloudSyncService.
        var settings = provider.GetRequiredService<LocalDesktopSettingsService>();
        var status = await settings.GetCloudSyncStatusAsync();
        Assert.False(status.Configured);
        Assert.True(status.Ok);
        Assert.True(status.SpecRevisionCount >= 1);

        var unconfiguredSync = await settings.SyncCloudNowAsync();
        Assert.False(unconfiguredSync.Ok);
        Assert.Contains("user ID and passphrase", unconfiguredSync.Message ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task LocalDesktopSettingsService_AddsProviders_StoresSecretsAndDavUrls_AndCleansUpOnRemove()
    {
        await using var store = new LocalDbStore(":memory:");
        await store.InitializeAsync();
        var secrets = new InMemorySecretStore();
        using var http = new HttpClient();
        using var chat = new ConfigurableChatClient();

        var syncEngine = new SyncEngine(
            store,
            [new FastmailJmapProvider(http, secrets), new GmailApiProvider(http, secrets), new ImapSmtpProvider(secrets)],
            calendarProviders: [new CalDavProvider(http, secrets), new GoogleCalendarProvider(http, secrets)],
            contactsProviders: [new CardDavProvider(http, secrets), new GoogleContactsProvider(http, secrets)],
            secrets: secrets);

        var settings = new LocalDesktopSettingsService(store, secrets, chat, syncEngine);

        var fastmail = await settings.AddAccountAsync(new UiAddAccountRequest(
            Email: "maya@fastmail.com",
            DisplayName: "Maya FM",
            Provider: "jmap",
            Secret: "fmu1-jmap-tok",
            ServerUrl: "https://api.fastmail.com/jmap/session",
            CalDavUrl: "https://cal.custom.example/maya/",
            CardDavUrl: "https://card.custom.example/maya/",
            DavSecret: "fm-dav-pw"));

        var imap = await settings.AddAccountAsync(new UiAddAccountRequest(
            Email: "maya@gmail.com",
            DisplayName: "Maya IMAP",
            Provider: "imap",
            Secret: "gmail-app-pw"));

        var oauth = await settings.AddAccountAsync(new UiAddAccountRequest(
            Email: "maya.oauth@gmail.com",
            DisplayName: "Maya OAuth",
            Provider: "gmail_oauth",
            Secret: "ya29-access-tok"));

        var fmRecord = await store.GetAccountAsync(fastmail.Id);
        Assert.NotNull(fmRecord);
        Assert.True(fmRecord.SupportsJmap);
        Assert.True(fmRecord.SupportsCalDav);
        Assert.True(fmRecord.SupportsCardDav);
        Assert.Equal("https://cal.custom.example/maya/", fmRecord.CalDavUrl);
        Assert.Equal("https://card.custom.example/maya/", fmRecord.CardDavUrl);
        Assert.True(await syncEngine.HasProviderForAccountAsync(fmRecord));

        var imapRecord = await store.GetAccountAsync(imap.Id);
        Assert.NotNull(imapRecord);
        Assert.False(imapRecord.SupportsJmap);
        Assert.False(imapRecord.SupportsCalDav);
        Assert.False(imapRecord.SupportsCardDav);
        Assert.True(await syncEngine.HasProviderForAccountAsync(imapRecord));

        var oauthRecord = await store.GetAccountAsync(oauth.Id);
        Assert.NotNull(oauthRecord);
        Assert.False(oauthRecord.SupportsJmap);
        Assert.True(oauthRecord.SupportsCalDav);
        Assert.True(oauthRecord.SupportsCardDav);
        Assert.True(await syncEngine.HasProviderForAccountAsync(oauthRecord));

        Assert.Equal("fmu1-jmap-tok", await secrets.GetAsync(LocalDesktopSettingsService.AccountJmapTokenKey(fastmail.Id)));
        Assert.Equal("fm-dav-pw", await secrets.GetAsync(LocalDesktopSettingsService.AccountCalDavPasswordKey(fastmail.Id)));
        Assert.Equal("fm-dav-pw", await secrets.GetAsync(LocalDesktopSettingsService.AccountCardDavPasswordKey(fastmail.Id)));
        Assert.Equal("gmail-app-pw", await secrets.GetAsync(LocalDesktopSettingsService.AccountAppPasswordKey(imap.Id)));
        Assert.Equal("ya29-access-tok", await secrets.GetAsync(LocalDesktopSettingsService.AccountOAuthAccessTokenKey(oauth.Id)));

        // Simulate refreshed canonical secret keys too, and ensure RemoveAccountAsync deletes everything.
        await secrets.SetAsync(AccountSecretKeys.OAuthAccessToken(oauth.Id), "refreshed-ya29");
        await secrets.SetAsync(LocalDesktopSettingsService.AccountOAuthRefreshTokenKey(oauth.Id), "1//refresh");
        await secrets.SetAsync(AccountSecretKeys.OAuthRefreshToken(oauth.Id), "1//refresh-canonical");

        await settings.RemoveAccountAsync(fastmail.Id);
        Assert.Null(await secrets.GetAsync(LocalDesktopSettingsService.AccountJmapTokenKey(fastmail.Id)));
        Assert.Null(await secrets.GetAsync(LocalDesktopSettingsService.AccountCalDavPasswordKey(fastmail.Id)));
        Assert.Null(await secrets.GetAsync(LocalDesktopSettingsService.AccountCardDavPasswordKey(fastmail.Id)));

        await settings.RemoveAccountAsync(imap.Id);
        Assert.Null(await secrets.GetAsync(LocalDesktopSettingsService.AccountAppPasswordKey(imap.Id)));

        await settings.RemoveAccountAsync(oauth.Id);
        Assert.Null(await secrets.GetAsync(LocalDesktopSettingsService.AccountOAuthAccessTokenKey(oauth.Id)));
        Assert.Null(await secrets.GetAsync(LocalDesktopSettingsService.AccountOAuthRefreshTokenKey(oauth.Id)));
        Assert.Null(await secrets.GetAsync(AccountSecretKeys.OAuthAccessToken(oauth.Id)));
        Assert.Null(await secrets.GetAsync(AccountSecretKeys.OAuthRefreshToken(oauth.Id)));
    }

    [Fact]
    public async Task SyncEngine_ExecutesAgainstFastmailJmap_UsingSecretsSavedByLocalDesktopSettingsService()
    {
        await using var store = new LocalDbStore(":memory:");
        await store.InitializeAsync();
        var secrets = new InMemorySecretStore();
        using var chat = new ConfigurableChatClient();

        using var handler = new StubHttpHandler((req, body) =>
        {
            string host = req.RequestUri!.Host;
            if (host == "api.fastmail.com" && req.RequestUri.AbsolutePath == "/jmap/session")
            {
                return JsonResponse(/*lang=json,strict*/ """
                {
                  "apiUrl": "https://api.fastmail.com/jmap/api/",
                  "primaryAccounts": { "urn:ietf:params:jmap:mail": "u1" },
                  "capabilities": { "urn:ietf:params:jmap:core": {}, "urn:ietf:params:jmap:mail": {} }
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
                    if (name == "Mailbox/get")
                    {
                        responses.Add(new JsonArray(name, JsonNode.Parse("""{ "list": [{ "id": "mb1", "name": "Inbox", "role": "inbox" }] }"""), callId));
                    }
                    else if (name == "Email/query")
                    {
                        responses.Add(new JsonArray(name, JsonNode.Parse("""{ "ids": ["m-live-1"] }"""), callId));
                    }
                    else if (name == "Email/get")
                    {
                        responses.Add(new JsonArray(name, JsonNode.Parse("""
                        { "state": "s1", "list": [{
                            "id": "m-live-1", "threadId": "t-live-1",
                            "mailboxIds": { "mb1": true }, "keywords": {},
                            "from": [{ "name": "Alice", "email": "alice@example.org" }],
                            "to": [{ "name": "Maya", "email": "maya@fastmail.com" }],
                            "subject": "Live Fastmail Sync", "receivedAt": "2026-12-20T12:00:00Z", "preview": "It works!"
                        }]}
                        """), callId));
                    }
                    else if (name == "Thread/get")
                    {
                        responses.Add(new JsonArray(name, JsonNode.Parse("""{ "list": [{ "id": "t-live-1", "emailIds": ["m-live-1"] }] }"""), callId));
                    }
                    else if (name == "Identity/get")
                    {
                        responses.Add(new JsonArray(name, JsonNode.Parse("""{ "list": [] }"""), callId));
                    }
                }
                return JsonResponse(new JsonObject { ["methodResponses"] = responses }.ToJsonString());
            }
            return host is "caldav.custom.example" or "carddav.custom.example"
                ? XmlResponse("""<d:multistatus xmlns:d="DAV:"/>""")
                : JsonResponse("{}", HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var syncEngine = new SyncEngine(
            store,
            [new FastmailJmapProvider(http, secrets)],
            calendarProviders: [new CalDavProvider(http, secrets)],
            contactsProviders: [new CardDavProvider(http, secrets)],
            secrets: secrets);
        var settings = new LocalDesktopSettingsService(store, secrets, chat, syncEngine);

        var acct = await settings.AddAccountAsync(new UiAddAccountRequest(
            Email: "maya@fastmail.com",
            DisplayName: "Maya",
            Provider: "jmap",
            Secret: "fmu1-saved-token",
            ServerUrl: "https://api.fastmail.com/jmap/session",
            CalDavUrl: "https://caldav.custom.example/maya/",
            CardDavUrl: "https://carddav.custom.example/maya/",
            DavSecret: "dav-saved-pw"));

        var (ok, testMsg) = await settings.TestAccountConnectionAsync(acct.Id);
        Assert.True(ok);
        Assert.Contains("fastmail_jmap", testMsg, StringComparison.Ordinal);

        string syncMsg = await settings.SyncAccountAsync(acct.Id);
        Assert.Contains("1 message(s)", syncMsg, StringComparison.Ordinal);
        Assert.Contains("maya@fastmail.com", syncMsg, StringComparison.Ordinal);

        string allMsg = await settings.SyncAllAccountsAsync();
        Assert.Contains("1 account(s)", allMsg, StringComparison.Ordinal);

        Assert.NotNull(await store.GetMessageAsync("m-live-1"));
        Assert.All(
            handler.Requests.Where(r => r.Uri.Host == "api.fastmail.com"),
            r => Assert.Equal("Bearer fmu1-saved-token", r.AuthHeader));

        string expectedBasic = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("maya@fastmail.com:dav-saved-pw"));
        Assert.Contains(handler.Requests, r => r.Uri.Host == "caldav.custom.example" && r.AuthHeader == expectedBasic);
        Assert.Contains(handler.Requests, r => r.Uri.Host == "carddav.custom.example" && r.AuthHeader == expectedBasic);
    }

    [Fact]
    public void CalDavAndCardDav_ResolveEndpointUrl_PrefersOverrideThenAccountDavUrlThenFastmailThenServerUrl()
    {
        var withDavUrls = MakeAccount(
            "a1",
            "jmap",
            "maya@fastmail.com",
            serverUrl: "https://api.fastmail.com/jmap/session",
            calDavUrl: "https://cal.example.org/dav/u/",
            cardDavUrl: "https://card.example.org/dav/u/");

        Assert.Equal("https://override.example.org/cal/", CalDavProvider.ResolveEndpointUrl(withDavUrls, "https://override.example.org/cal/"));
        Assert.Equal("https://cal.example.org/dav/u/", CalDavProvider.ResolveEndpointUrl(withDavUrls));
        Assert.Equal("https://override.example.org/card/", CardDavProvider.ResolveEndpointUrl(withDavUrls, "https://override.example.org/card/"));
        Assert.Equal("https://card.example.org/dav/u/", CardDavProvider.ResolveEndpointUrl(withDavUrls));

        var fastmailNoDav = MakeAccount("a2", "jmap", "maya@fastmail.com", serverUrl: "https://api.fastmail.com/jmap/session");
        Assert.Equal("https://caldav.fastmail.com/dav/calendars/user/maya%40fastmail.com/", CalDavProvider.ResolveEndpointUrl(fastmailNoDav));
        Assert.Equal("https://carddav.fastmail.com/dav/addressbooks/user/maya%40fastmail.com/", CardDavProvider.ResolveEndpointUrl(fastmailNoDav));

        var customNoDav = MakeAccount("a3", "caldav", "maya@selfhosted.org", serverUrl: "https://dav.selfhosted.org/root/");
        Assert.Equal("https://dav.selfhosted.org/root/", CalDavProvider.ResolveEndpointUrl(customNoDav));
        Assert.Equal("https://dav.selfhosted.org/root/", CardDavProvider.ResolveEndpointUrl(customNoDav));

        var nonFastmailJmap = MakeAccount("a4", "jmap", "maya@selfhosted.org", serverUrl: "https://mail.selfhosted.org/jmap/session");
        Assert.Null(CalDavProvider.ResolveEndpointUrl(nonFastmailJmap));
        Assert.Null(CardDavProvider.ResolveEndpointUrl(nonFastmailJmap));
    }

    [Fact]
    public async Task LocalCoreUiDataAdapter_SendMessageAsync_InvokesLiveProviderInNonDemoMode_AndFlushesActions()
    {
        await using var store = new LocalDbStore(":memory:");
        await store.InitializeAsync();
        var acct = MakeAccount("fm-1", "jmap", "maya@fastmail.com");
        await store.UpsertAccountAsync(acct);

        var msg = new MessageRecord(
            Id: "m-1",
            AccountId: acct.Id,
            ThreadId: "th-1",
            From: new EmailAddress("Alice", "alice@example.org"),
            To: [new EmailAddress("Maya", acct.Email)],
            Cc: [],
            Subject: "Hello",
            Snippet: "Hi",
            BodyText: "Hi Maya",
            Date: DateTimeOffset.UtcNow,
            IsRead: false,
            IsStarred: false,
            HasListUnsubscribe: false,
            AuthResults: string.Empty,
            Labels: ["Inbox"],
            Attachments: [],
            LinkHosts: []);
        await store.UpsertMessagesAsync([msg]);
        await store.UpsertThreadsAsync([new ThreadRecord("th-1", acct.Id, "Hello", "Hi", 1, 1, false, false, msg.Date, ["Inbox"])]);

        var flushedTcs = new TaskCompletionSource<MailMutationRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new RecordingMailProvider("fastmail_jmap")
        {
            OnMutate = (_, req, _) =>
            {
                _ = flushedTcs.TrySetResult(req);
                return Task.CompletedTask;
            }
        };
        var syncEngine = new SyncEngine(store, [provider]);
        var query = new ReactiveQueryService(store);
        using var chat = new ConfigurableChatClient();
        var scam = new ScamShieldEngine(store, new DomainIntelChecker(store, new HttpClient()), new ScamShieldAiAnalyzer(chat));
        var sanitizer = new HtmlEmailSanitizer();
        var lensRuntime = new LensRuntime();

        // Non-demo adapter invokes live provider on SendMessageAsync and flushes thread mutations.
        var liveAdapter = new LocalCoreUiDataAdapter(store, query, syncEngine, scam, sanitizer, lensRuntime, new DesktopLaunchOptions(Demo: false, Mcp: false, Background: false));
        await liveAdapter.SendMessageAsync(new UiComposeDraft(
            To: "bob@example.org",
            Cc: "carol@example.org",
            Bcc: "audit@example.org",
            Subject: "Live test",
            BodyText: "Hello from Mailien",
            ReplyToThreadId: "th-1",
            ReplyToMessageId: "m-1"));

        var sentReq = Assert.Single(provider.SentRequests);
        Assert.Equal("Live test", sentReq.Subject);
        Assert.Equal("m-1", sentReq.InReplyTo);
        Assert.Equal("bob@example.org", sentReq.To.Single().Email);
        Assert.Equal("carol@example.org", sentReq.Cc.Single().Email);
        Assert.Equal("audit@example.org", sentReq.Bcc.Single().Email);
        Assert.NotNull(await store.GetMessageAsync("remote-sent-id-1"));

        // Failure on live send prevents persisting a phantom sent copy locally.
        provider.OnSend = (_, _, _) => throw new ProviderRejectedException("quota exceeded");
        _ = await Assert.ThrowsAsync<ProviderRejectedException>(() => liveAdapter.SendMessageAsync(new UiComposeDraft(
            To: "fail@example.org",
            Cc: "",
            Bcc: "",
            Subject: "Should not save",
            BodyText: "Nope")));
        var thMessages = await store.ListThreadsAsync();
        Assert.DoesNotContain(thMessages, t => t.Subject == "Should not save");

        // Thread action flushes outbox in background in non-demo mode.
        await liveAdapter.ApplyThreadActionAsync("th-1", "archive");
        var flushed = await flushedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(MailMutationKind.Archive, flushed.Kind);

        // Demo mode skips live provider send.
        provider.SentRequests.Clear();
        provider.OnSend = null;
        var demoAdapter = new LocalCoreUiDataAdapter(store, query, syncEngine, scam, sanitizer, lensRuntime, new DesktopLaunchOptions(Demo: true, Mcp: false, Background: false));
        await demoAdapter.SendMessageAsync(new UiComposeDraft(
            To: "demo@example.org",
            Cc: "",
            Bcc: "",
            Subject: "Demo only",
            BodyText: "Local only"));
        Assert.Empty(provider.SentRequests);
    }

    [Fact]
    public void ResolveLinuxDisplayFallback_HandlesExistingEnvWaylandLockPreferenceX11AndEmptyDirs()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"mailien-display-test-{Guid.NewGuid():N}");
        string runtimeDir = Path.Combine(tempRoot, "runtime");
        string x11Dir = Path.Combine(tempRoot, "x11");
        _ = Directory.CreateDirectory(runtimeDir);
        _ = Directory.CreateDirectory(x11Dir);

        try
        {
            // Leaves environment untouched when WAYLAND_DISPLAY or DISPLAY is already set.
            Assert.Equal((null, null), DesktopCoreServices.ResolveLinuxDisplayFallback("wayland-0", null, runtimeDir, x11Dir));
            Assert.Equal((null, null), DesktopCoreServices.ResolveLinuxDisplayFallback(null, ":1", runtimeDir, x11Dir));

            // Empty dirs return (null, null).
            Assert.Equal((null, null), DesktopCoreServices.ResolveLinuxDisplayFallback(null, null, runtimeDir, x11Dir));

            // X11 fallback picks numeric X0 and ignores X0_.
            File.WriteAllText(Path.Combine(x11Dir, "X0_"), string.Empty);
            File.WriteAllText(Path.Combine(x11Dir, "X2"), string.Empty);
            File.WriteAllText(Path.Combine(x11Dir, "X0"), string.Empty);
            Assert.Equal(("DISPLAY", ":0"), DesktopCoreServices.ResolveLinuxDisplayFallback(null, null, runtimeDir, x11Dir));

            // Wayland socket ignores .lock files and prefers a socket with a matching .lock file over a stale one.
            File.WriteAllText(Path.Combine(runtimeDir, "wayland-0"), string.Empty);
            File.WriteAllText(Path.Combine(runtimeDir, "wayland-1"), string.Empty);
            File.WriteAllText(Path.Combine(runtimeDir, "wayland-1.lock"), string.Empty);
            Assert.Equal(("WAYLAND_DISPLAY", "wayland-1"), DesktopCoreServices.ResolveLinuxDisplayFallback(null, null, runtimeDir, x11Dir));
            Assert.Equal(("wayland-1", ":0"), DesktopCoreServices.ResolveLinuxDisplayFallbacks(null, null, runtimeDir, x11Dir));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ServiceProvider_AsyncDisposal_DisposesAsyncOnlyServicesCleanly()
    {
        var services = new ServiceCollection();
        DesktopCoreServices.RegisterCoreServices(services, new DesktopLaunchOptions(Demo: true, Mcp: false, Background: false));
        await using var provider = services.BuildServiceProvider();

        _ = provider.GetRequiredService<LinuxDesktopBridge>();
        _ = provider.GetRequiredService<ISecretStore>();
    }

    [Fact]
    public async Task LocalCoreUiDataAdapter_IdentitiesRoutingHtmlAttachmentsAndDraftCrud_WorkEndToEnd()
    {
        await using var store = new LocalDbStore(":memory:");
        await store.InitializeAsync();
        var acct1 = MakeAccount("fm-1", "jmap", "maya@fastmail.com");
        var acct2 = MakeAccount("gm-2", "gmail_oauth", "maya@gmail.com");
        await store.UpsertAccountAsync(acct1);
        await store.UpsertAccountAsync(acct2);
        await store.UpsertIdentityAsync(new IdentityRecord("id-fm-alias", acct1.Id, "team@fastmail.com", "Maya Team", "reply@fastmail.com", "<p>Team sig</p>", IsDefault: false, MaySend: true));
        await store.UpsertIdentityAsync(new IdentityRecord("id-gm-main", acct2.Id, "maya@gmail.com", "Maya Gmail", null, string.Empty, IsDefault: true, MaySend: true));

        var fmProvider = new RecordingMailProvider("fastmail_jmap");
        var gmProvider = new RecordingMailProvider("gmail_oauth");
        var syncEngine = new SyncEngine(store, [fmProvider, gmProvider]);
        var query = new ReactiveQueryService(store);
        using var chat = new ConfigurableChatClient();
        var scam = new ScamShieldEngine(store, new DomainIntelChecker(store, new HttpClient()), new ScamShieldAiAnalyzer(chat));
        var adapter = new LocalCoreUiDataAdapter(store, query, syncEngine, scam, new HtmlEmailSanitizer(), new LensRuntime(),
            new DesktopLaunchOptions(Demo: false, Mcp: false, Background: false));

        var identities = await adapter.GetSendIdentitiesAsync();
        Assert.Equal(3, identities.Count);
        Assert.Contains(identities, i => i.AccountId == acct1.Id && i.Email == "team@fastmail.com" && i.IdentityId == "id-fm-alias");
        Assert.Contains(identities, i => i.AccountId == acct1.Id && i.Email == "maya@fastmail.com" && i.IdentityId is null);
        Assert.Contains(identities, i => i.AccountId == acct2.Id && i.Email == "maya@gmail.com" && i.IdentityId == "id-gm-main");

        // Save, list, reload draft
        string draftId = await adapter.SaveDraftAsync(new UiComposeDraft(
            To: "\"Doe, Jane\" <jane@example.org>",
            Cc: "bob@example.org",
            Bcc: "secret@example.org",
            Subject: "Draft HTML",
            BodyText: "Hello Jane",
            AccountId: acct2.Id,
            IdentityId: "id-gm-main",
            FromEmail: "maya@gmail.com",
            BodyHtml: "<h1>Hello Jane</h1>"));

        var drafts = await adapter.GetDraftsAsync();
        _ = Assert.Single(drafts);
        var loaded = await adapter.GetDraftAsync(draftId);
        Assert.NotNull(loaded);
        Assert.Equal("Draft HTML", loaded!.Subject);
        Assert.Equal("<h1>Hello Jane</h1>", loaded.BodyHtml);
        Assert.Equal("secret@example.org", loaded.Bcc);

        // Sending routes to second account/identity, persists BodyHtml & Attachments, and deletes draft.
        await adapter.SendMessageAsync(loaded with
        {
            ReplyTo = "custom-reply@example.org",
            Attachments = [new UiComposeAttachment("spec.txt", "text/plain", Encoding.UTF8.GetBytes("spec"))],
            DraftId = draftId
        });

        Assert.Empty(fmProvider.SentRequests);
        var sentReq = Assert.Single(gmProvider.SentRequests);
        Assert.Equal("id-gm-main", sentReq.IdentityId);
        Assert.Equal("maya@gmail.com", sentReq.From.Email);
        Assert.Equal("custom-reply@example.org", sentReq.ReplyTo?.Email);
        Assert.Equal("jane@example.org", sentReq.To.Single().Email);
        Assert.Equal("Doe, Jane", sentReq.To.Single().Name);
        Assert.Equal("<h1>Hello Jane</h1>", sentReq.BodyHtml);
        _ = Assert.Single(sentReq.Attachments!);

        var savedMsg = await store.GetMessageAsync("remote-sent-id-1");
        Assert.NotNull(savedMsg);
        Assert.Equal("<h1>Hello Jane</h1>", savedMsg!.BodyHtml);
        _ = Assert.Single(savedMsg.Attachments);
        Assert.Empty(await adapter.GetDraftsAsync());
    }

    [Fact]
    public async Task LocalDesktopSettingsService_SyncAllAccountsDetailedAsync_RunsConfiguredCloudSyncAndSkipsUnconfigured()
    {
        int cloudRequests = 0;
        long latestSeq = 0;
        string kdfSaltB64 = string.Empty;
        object? snapshot = null;

        using var cloudHandler = new StubHttpHandler((req, body) =>
        {
            if (req.RequestUri?.AbsolutePath == "/v1/sync")
            {
                _ = Interlocked.Increment(ref cloudRequests);
                if (req.Method == HttpMethod.Get)
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = JsonContent.Create(new
                        {
                            latest_seq = latestSeq,
                            key_version = 1,
                            kdf_salt_b64 = kdfSaltB64,
                            snapshot,
                            deltas = Array.Empty<object>()
                        })
                    };
                }

                if (req.Method == HttpMethod.Post)
                {
                    using var doc = JsonDocument.Parse(body);
                    var root = doc.RootElement;
                    latestSeq++;
                    kdfSaltB64 = root.GetProperty("kdf_salt_b64").GetString()!;
                    snapshot = new
                    {
                        seq = latestSeq,
                        schema_version = root.GetProperty("schema_version").GetInt16(),
                        key_version = root.GetProperty("key_version").GetInt16(),
                        alg = root.GetProperty("alg").GetString()!,
                        nonce_b64 = root.GetProperty("nonce_b64").GetString()!,
                        ciphertext_b64 = root.GetProperty("ciphertext_b64").GetString()!,
                        updated_at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                    };
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = JsonContent.Create(new { new_seq = latestSeq, needs_compaction = false })
                    };
                }
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        await using var store = new LocalDbStore(":memory:");
        await store.InitializeAsync();
        await store.SetSettingAsync(DesktopCloudSyncService.KeyServerUrl, "https://sync.test.local");
        var secrets = new InMemorySecretStore();
        var workspaceState = new WorkspaceStateService(localStore: store);
        await workspaceState.LoadPersistedRevisionsAsync();

        var cloudSync = new DesktopCloudSyncService(store, secrets, workspaceState, KdfParams.FastForTests, cloudHandler);
        var syncEngine = new SyncEngine(store, []);
        using var chat = new ConfigurableChatClient();
        var settings = new LocalDesktopSettingsService(store, secrets, chat, syncEngine, cloudSync, workspaceState: workspaceState);

        // Unconfigured cloud sync is skipped cleanly.
        var skipped = await settings.SyncAllAccountsDetailedAsync();
        Assert.True(skipped.Ok);
        Assert.Equal(0, cloudRequests);

        // Once configured in ISecretStore, SyncAllAccountsDetailedAsync runs cloud sync automatically.
        await secrets.SetAsync(DesktopCloudSyncService.SecretUserId, "11111111-2222-3333-4444-555555555555");
        await secrets.SetAsync(DesktopCloudSyncService.SecretAuthToken, "bearer-token");
        await secrets.SetAsync(DesktopCloudSyncService.SecretPassphrase, "vault-pass");

        var synced = await settings.SyncAllAccountsDetailedAsync();
        Assert.True(synced.Ok, synced.Summary);
        Assert.Contains("Vault synced (seq 1)", synced.Summary, StringComparison.Ordinal);
        Assert.True(cloudRequests >= 2);
    }

    [Fact]
    public async Task DesktopCloudSyncService_SyncsAccountsAndEncryptedCredentialsAcrossDevices()
    {
        long latestSeq = 0;
        string kdfSaltB64 = string.Empty;
        object? snapshot = null;

        using var cloudHandler = new StubHttpHandler((req, body) =>
        {
            if (req.RequestUri?.AbsolutePath == "/v1/sync")
            {
                if (req.Method == HttpMethod.Get)
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = JsonContent.Create(new
                        {
                            latest_seq = latestSeq,
                            key_version = 1,
                            kdf_salt_b64 = kdfSaltB64,
                            snapshot,
                            deltas = Array.Empty<object>()
                        })
                    };
                }

                if (req.Method == HttpMethod.Post)
                {
                    using var doc = JsonDocument.Parse(body);
                    var root = doc.RootElement;
                    latestSeq++;
                    kdfSaltB64 = root.GetProperty("kdf_salt_b64").GetString()!;
                    snapshot = new
                    {
                        seq = latestSeq,
                        schema_version = root.GetProperty("schema_version").GetInt16(),
                        key_version = root.GetProperty("key_version").GetInt16(),
                        alg = root.GetProperty("alg").GetString()!,
                        nonce_b64 = root.GetProperty("nonce_b64").GetString()!,
                        ciphertext_b64 = root.GetProperty("ciphertext_b64").GetString()!,
                        updated_at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                    };
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = JsonContent.Create(new { new_seq = latestSeq, needs_compaction = false })
                    };
                }
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        const string userId = "11111111-2222-3333-4444-555555555555";
        const string passphrase = "correct-horse-battery-staple";

        // Device A (Desktop): add Fastmail JMAP + Gmail OAuth accounts with credentials and sync to vault.
        await using var storeA = new LocalDbStore(":memory:");
        await storeA.InitializeAsync();
        await storeA.SetSettingAsync(DesktopCloudSyncService.KeyServerUrl, "https://sync.test.local");
        var secretsA = new InMemorySecretStore();
        var workspaceA = new WorkspaceStateService(localStore: storeA);
        await workspaceA.LoadPersistedRevisionsAsync();
        var cloudA = new DesktopCloudSyncService(storeA, secretsA, workspaceA, KdfParams.FastForTests, cloudHandler);
        var syncEngineA = new SyncEngine(storeA, []);
        using var chatA = new ConfigurableChatClient();
        var settingsA = new LocalDesktopSettingsService(storeA, secretsA, chatA, syncEngineA, cloudA, workspaceState: workspaceA);

        var fmAcct = await settingsA.AddAccountAsync(new UiAddAccountRequest(
            "rob@fastmail.com", "Rob", "jmap", "fmu1-secret-jmap-token", "https://api.fastmail.com/jmap/session", DavSecret: "fm-dav-pass"));
        var gmAcct = await settingsA.AddAccountAsync(new UiAddAccountRequest(
            "rob@gmail.com", "Rob Gmail", "gmail_oauth", "gm-access-token"));
        _ = await settingsA.UpdateAccountCredentialsAsync(new UiUpdateAccountCredentialsRequest(
            gmAcct.Id,
            RefreshToken: "gm-refresh-token",
            OAuthClientJson: """{"installed":{"client_id":"cid-123","client_secret":"csec-456"}}"""));

        var pushRes = await cloudA.SyncNowAsync(passphrase, "bearer-a", userId);
        Assert.True(pushRes.Ok, pushRes.Message);
        Assert.Equal(1, pushRes.LastSeq);

        // Device B (Android): fresh empty DB & empty secret store pulls from the same E2EE vault.
        await using var storeB = new LocalDbStore(":memory:");
        await storeB.InitializeAsync();
        await storeB.SetSettingAsync(DesktopCloudSyncService.KeyServerUrl, "https://sync.test.local");
        var secretsB = new InMemorySecretStore();
        var workspaceB = new WorkspaceStateService(localStore: storeB);
        await workspaceB.LoadPersistedRevisionsAsync();
        var cloudB = new DesktopCloudSyncService(storeB, secretsB, workspaceB, KdfParams.FastForTests, cloudHandler);

        var pullRes = await cloudB.SyncNowAsync(passphrase, "bearer-b", userId);
        Assert.True(pullRes.Ok, pullRes.Message);
        Assert.True(pullRes.LastSeq >= 1);

        var accountsB = await storeB.GetAccountsAsync();
        Assert.Equal(2, accountsB.Count);
        Assert.Contains(accountsB, a => a.Id == fmAcct.Id && a.Email == "rob@fastmail.com" && a.Provider == "jmap");
        Assert.Contains(accountsB, a => a.Id == gmAcct.Id && a.Email == "rob@gmail.com" && a.Provider == "gmail_oauth");

        Assert.Equal("fmu1-secret-jmap-token", await AccountSecretKeys.GetFirstSecretAsync(secretsB, default, AccountSecretKeys.JmapTokenKeys(fmAcct.Id)));
        Assert.Equal("fm-dav-pass", await AccountSecretKeys.GetFirstSecretAsync(secretsB, default, AccountSecretKeys.CalDavPasswordKeys(fmAcct.Id)));
        Assert.Equal("gm-access-token", await AccountSecretKeys.GetFirstSecretAsync(secretsB, default, AccountSecretKeys.OAuthAccessTokenKeys(gmAcct.Id)));
        Assert.Equal("gm-refresh-token", await AccountSecretKeys.GetFirstSecretAsync(secretsB, default, AccountSecretKeys.OAuthRefreshTokenKeys(gmAcct.Id)));
        var (cidB, csecB) = await AccountSecretKeys.GetOAuthClientCredentialsAsync(secretsB, gmAcct.Id);
        Assert.Equal("cid-123", cidB);
        Assert.Equal("csec-456", csecB);
    }

    [Fact]
    public void UiCloudSettings_NormalizeServerUrl_MigratesLegacyWebHostToApiHost()
    {
        Assert.Equal("https://mailien-api.caballus.tech", UiCloudSettings.DefaultServerUrl);
        Assert.Equal("https://mailien-api.caballus.tech", UiCloudSettings.NormalizeServerUrl(null));
        Assert.Equal("https://mailien-api.caballus.tech", UiCloudSettings.NormalizeServerUrl("   "));
        Assert.Equal("https://mailien-api.caballus.tech", UiCloudSettings.NormalizeServerUrl("https://mailien.caballus.tech"));
        Assert.Equal("https://mailien-api.caballus.tech", UiCloudSettings.NormalizeServerUrl("https://mailien.caballus.tech/"));
        Assert.Equal("https://mailien-api.caballus.tech", UiCloudSettings.NormalizeServerUrl("https://MAILIEN.CABALLUS.TECH/"));
        Assert.Equal("https://sync.selfhost.example:8443", UiCloudSettings.NormalizeServerUrl("  https://sync.selfhost.example:8443  "));
    }
}
