using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Mailien.AI;
using Mailien.Data;
using Mailien.Desktop.Components;
using Mailien.Domain;
using Mailien.Domain.Contracts;
using Mailien.Intelligence;
using Mailien.Providers;
using Mailien.Query;
using Mailien.UI.Services;
using Xunit;

namespace Mailien.Desktop.Tests;

[Collection("DesktopClipboard")]
public sealed class DesktopNotificationTests
{
    sealed class FakeNotificationSink : IDesktopNotificationSink
    {
        public List<(string Summary, string Body, string? ThreadId)> NewMailCalls { get; } = [];
        public List<(string Sender, string Subject, string Code, string? ThreadId)> OtpCalls { get; } = [];

        public event Action<string, string?>? OtpCodeCopied;
        public event Action<string, string>? OtpCopyAndDeleteRequested;
        public event Action<string>? OpenThreadRequested;

        public Task<bool> NotifyNewMailAsync(string summary, string body, string? threadId = null, CancellationToken ct = default)
        {
            NewMailCalls.Add((summary, body, threadId));
            return Task.FromResult(true);
        }

        public Task<bool> NotifyOneTimeCodeAsync(string sender, string subject, string code, string? threadId = null, CancellationToken ct = default)
        {
            OtpCalls.Add((sender, subject, code, threadId));
            return Task.FromResult(true);
        }

        public void RaiseOtpCodeCopied(string code, string? threadId) => OtpCodeCopied?.Invoke(code, threadId);
        public void RaiseOtpCopyAndDelete(string code, string threadId) => OtpCopyAndDeleteRequested?.Invoke(code, threadId);
        public void RaiseOpenThread(string threadId) => OpenThreadRequested?.Invoke(threadId);
    }

    sealed class SequenceMailProvider(string kind, Func<AccountRecord, string?, CancellationToken, Task<ProviderSyncResult>> onSync) : IMailProvider
    {
        public string ProviderKind { get; } = kind;
        public Task<ProviderSyncResult> SyncAsync(AccountRecord account, string? cursor, CancellationToken ct = default) => onSync(account, cursor, ct);
        public Task<MessageRecord?> GetMessageAsync(AccountRecord account, string messageId, CancellationToken ct = default) => Task.FromResult<MessageRecord?>(null);
        public Task<byte[]?> DownloadAttachmentAsync(AccountRecord account, string messageId, string attachmentId, CancellationToken ct = default) => Task.FromResult<byte[]?>(null);
        public Task<string> SendMessageAsync(AccountRecord account, SendMessageRequest request, CancellationToken ct = default) => Task.FromResult(string.Empty);
        public Task ApplyMutationAsync(AccountRecord account, MailMutationRequest request, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> TestConnectionAsync(AccountRecord account, CancellationToken ct = default) => Task.FromResult(true);
    }

    static MessageRecord MakeMessage(
        string id,
        string threadId,
        string fromName = "1Password",
        string fromEmail = "no-reply@1password.com",
        string subject = "Your verification code",
        string bodyText = "Use code 482913 to sign in.",
        string? bodyHtml = null,
        bool isRead = false,
        IReadOnlyList<string>? labels = null,
        DateTimeOffset? date = null) =>
        new(
            Id: id,
            AccountId: "acct1",
            ThreadId: threadId,
            From: new EmailAddress(fromName, fromEmail),
            To: [new EmailAddress("Rob", "rob@example.org")],
            Cc: [],
            Subject: subject,
            Snippet: bodyText,
            BodyText: bodyText,
            Date: date ?? DateTimeOffset.UtcNow,
            IsRead: isRead,
            IsStarred: false,
            HasListUnsubscribe: false,
            AuthResults: string.Empty,
            Labels: labels ?? ["inbox"],
            Attachments: [],
            LinkHosts: [],
            BodyHtml: bodyHtml);

    [Fact]
    public void BuildOtpNotification_OmitsDuplicateCopyCodeOnOmarchyOnlyWhenDetectMatches()
    {
        var standard = LinuxDesktopBridge.BuildOtpNotification("1Password", "Sign-in code", "482913", omarchyAutoCopy: false);
        Assert.Equal("mailien", standard.AppIcon);
        Assert.Equal("email.arrived", standard.Hints["category"]);
        Assert.Equal("mailien", standard.Hints["desktop-entry"]);
        Assert.Equal(["default", "Open", "copy_code", "Copy code", "copy_and_delete", "Copy & delete email"], standard.Actions);

        var omarchy = LinuxDesktopBridge.BuildOtpNotification("1Password", "Sign-in code", "482913", omarchyAutoCopy: true);
        Assert.Equal(["default", "Open", "copy_and_delete", "Copy & delete email"], omarchy.Actions);
        Assert.True(LinuxDesktopBridge.OmarchyDetectMatches(omarchy.Summary, omarchy.Body, "482913"));

        // Non-matching code shape (e.g., year-like 2026) keeps explicit copy_code button even on Omarchy.
        var yearLike = LinuxDesktopBridge.BuildOtpNotification("Service", "Notice", "2026", omarchyAutoCopy: true);
        Assert.Contains("copy_code", yearLike.Actions);
    }

    [Fact]
    public async Task LinuxDesktopBridge_RoutesNotificationActionsAndDelaysCloseEviction()
    {
        await using var bridge = new LinuxDesktopBridge();
        var copiedTexts = new List<string>();
        var copyEvents = new List<(string Code, string? ThreadId)>();
        var copyDeleteEvents = new List<(string Code, string ThreadId)>();
        var openEvents = new List<string>();

        bridge.OtpCodeCopied += (c, t) => copyEvents.Add((c, t));
        bridge.OtpCopyAndDeleteRequested += (c, t) => copyDeleteEvents.Add((c, t));
        bridge.OpenThreadRequested += openEvents.Add;

        DesktopClipboard.CopyHandlerOverride = text =>
        {
            copiedTexts.Add(text);
            return (true, null);
        };
        try
        {
            bridge.TrackNotification(101, "482913", "th-otp-1");
            bridge.HandleNotificationAction(101, "copy_code");
            Assert.Equal(["482913"], copiedTexts);
            _ = Assert.Single(copyEvents);
            Assert.Empty(copyDeleteEvents);

            // Simulate NotificationClosed arriving immediately before ActionInvoked ("copy_and_delete").
            bridge.HandleNotificationClosed(101, 2);
            bridge.HandleNotificationAction(101, "copy_and_delete");
            Assert.Equal(["482913", "482913"], copiedTexts);
            Assert.Equal([("482913", "th-otp-1")], copyDeleteEvents);

            // Default action opens the thread and removes tracking.
            bridge.TrackNotification(102, null, "th-mail-2");
            bridge.HandleNotificationAction(102, "default");
            Assert.Equal(["th-mail-2"], openEvents);
            bridge.HandleNotificationAction(102, "default");
            _ = Assert.Single(openEvents);
        }
        finally
        {
            DesktopClipboard.CopyHandlerOverride = null;
        }
    }

    [Fact]
    public async Task SyncEngine_NewMessagesArrived_SkipsInitialSyncAndReportsOnlyUnseenMessages()
    {
        await using var store = new LocalDbStore(":memory:");
        await store.InitializeAsync();
        var now = DateTimeOffset.UtcNow;
        var acct = new AccountRecord("acct1", "rob@example.org", "Rob", "fastmail_jmap", null, "rob@example.org", true, now, now);
        await store.UpsertAccountAsync(acct);

        var m1 = MakeMessage("m1", "t1", subject: "Existing", bodyText: "Already here");
        var m2 = MakeMessage("m2", "t2", subject: "New arrival", bodyText: "Brand new");
        int syncCall = 0;

        var provider = new SequenceMailProvider("fastmail_jmap", (_, cursor, _) =>
        {
            syncCall++;
            if (syncCall == 1)
                return Task.FromResult(new ProviderSyncResult("acct1", "c1", [], [], [m1], [], FullSync: cursor is null));
            return Task.FromResult(new ProviderSyncResult("acct1", "c2", [], [], [m1, m2], [], FullSync: false));
        });

        var engine = new SyncEngine(store, [provider]);
        var arrivals = new List<IReadOnlyList<MessageRecord>>();
        engine.NewMessagesArrived += (_, e) => arrivals.Add(e.NewMessages);

        _ = await engine.SyncAccountAsync("acct1", includeAuxiliary: false);
        Assert.Empty(arrivals);

        _ = await engine.SyncAccountAsync("acct1", includeAuxiliary: false);
        _ = Assert.Single(arrivals);
        Assert.Equal(["m2"], arrivals[0].Select(m => m.Id));
    }

    [Fact]
    public async Task DesktopNotificationCoordinator_HandlesOtpHtmlRegularBatchSuppressionAndCopyDelete()
    {
        await using var store = new LocalDbStore(":memory:");
        await store.InitializeAsync();
        var now = DateTimeOffset.UtcNow;
        await store.UpsertAccountAsync(new AccountRecord("acct1", "rob@example.org", "Rob", "fastmail_jmap", null, "rob@example.org", true, now, now));
        await store.UpsertBlockedEntryAsync(new ScamBlockedEntry("domain", "spam.example", "blocked", now));

        var syncEngine = new SyncEngine(store, []);
        var query = new ReactiveQueryService(store);
        using var chat = new ConfigurableChatClient();
        using var http = new HttpClient();
        var scam = new ScamShieldEngine(store, new DomainIntelChecker(store, http), new ScamShieldAiAnalyzer(chat));
        var adapter = new LocalCoreUiDataAdapter(
            store, query, syncEngine, scam, new HtmlEmailSanitizer(), new LensRuntime(),
            new DesktopLaunchOptions(Demo: true, Mcp: false, Background: false));
        var sink = new FakeNotificationSink();
        using var coordinator = new DesktopNotificationCoordinator(store, syncEngine, sink, adapter);
        coordinator.Attach();

        // HTML-only 1Password verification email triggers OTP notification.
        var otpMsg = MakeMessage(
            "m-otp",
            "t-otp",
            fromName: "1Password",
            fromEmail: "no-reply@1password.com",
            subject: "1Password sign-in",
            bodyText: string.Empty,
            bodyHtml: "<p>Your verification code is <b>918-273</b></p>");
        await store.UpsertMessagesAsync([otpMsg]);
        await coordinator.HandleNewMessagesAsync([otpMsg]);
        _ = Assert.Single(sink.OtpCalls);
        Assert.Equal("918273", sink.OtpCalls[0].Code);
        Assert.Equal("t-otp", sink.OtpCalls[0].ThreadId);

        // Regular single email triggers NotifyNewMailAsync.
        var reg1 = MakeMessage("m-reg1", "t-reg1", fromName: "Alice", fromEmail: "alice@example.org", subject: "Lunch?", bodyText: "Free at noon?");
        await coordinator.HandleNewMessagesAsync([reg1]);
        _ = Assert.Single(sink.NewMailCalls);
        Assert.Equal("Alice", sink.NewMailCalls[0].Summary);
        Assert.Equal("Lunch?", sink.NewMailCalls[0].Body);

        // Batch of unread Inbox emails triggers counted summary.
        var reg2 = MakeMessage("m-reg2", "t-reg2", fromName: "Bob", fromEmail: "bob@example.org", subject: "Standup notes", bodyText: "Notes", date: now.AddMinutes(-2));
        var reg3 = MakeMessage("m-reg3", "t-reg3", fromName: "Carol", fromEmail: "carol@example.org", subject: "Deploy ready", bodyText: "Ready", date: now);
        await coordinator.HandleNewMessagesAsync([reg2, reg3]);
        Assert.Equal(2, sink.NewMailCalls.Count);
        Assert.Equal("2 new emails", sink.NewMailCalls[1].Summary);
        Assert.Equal("Deploy ready", sink.NewMailCalls[1].Body);

        // Suppressed cases: read, non-inbox, draft, blocked domain, duplicate id.
        await coordinator.HandleNewMessagesAsync([
            MakeMessage("m-read", "t-r", isRead: true),
            MakeMessage("m-sent", "t-s", labels: ["sent"]),
            MakeMessage("m-draft", "t-d", labels: ["inbox", "drafts"]),
            MakeMessage("m-blocked", "t-b", fromEmail: "evil@spam.example"),
            reg1 // duplicate
        ]);
        _ = Assert.Single(sink.OtpCalls);
        Assert.Equal(2, sink.NewMailCalls.Count);

        // Setting notifications_enabled=0 suppresses notifications.
        await store.SetSettingAsync(LocalDesktopSettingsService.KeyNotificationsEnabled, "0");
        await coordinator.HandleNewMessagesAsync([MakeMessage("m-muted", "t-m", subject: "Muted")]);
        Assert.Equal(2, sink.NewMailCalls.Count);

        // Raising OtpCopyAndDelete moves inbox thread to Trash and does NOT purge if already in Trash.
        await coordinator.HandleOtpCopyAndDeleteAsync("918273", "t-otp");
        var afterFirst = await store.GetMessageAsync("m-otp");
        Assert.NotNull(afterFirst);
        Assert.Contains("trash", afterFirst!.Labels, StringComparer.OrdinalIgnoreCase);

        await coordinator.HandleOtpCopyAndDeleteAsync("918273", "t-otp");
        var afterSecond = await store.GetMessageAsync("m-otp");
        Assert.NotNull(afterSecond);
        Assert.Contains("trash", afterSecond!.Labels, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task LocalCoreUiDataAdapter_CopyAndTrash_TrashesPurgesAndRefusesEmptyCode()
    {
        await using var store = new LocalDbStore(":memory:");
        await store.InitializeAsync();
        var now = DateTimeOffset.UtcNow;
        await store.UpsertAccountAsync(new AccountRecord("acct1", "rob@example.org", "Rob", "fastmail_jmap", null, "rob@example.org", true, now, now));

        var msg = MakeMessage("m-otp-act", "t-otp-act");
        await store.UpsertMessagesAsync([msg]);

        var syncEngine = new SyncEngine(store, []);
        var query = new ReactiveQueryService(store);
        using var chat = new ConfigurableChatClient();
        using var http = new HttpClient();
        var scam = new ScamShieldEngine(store, new DomainIntelChecker(store, http), new ScamShieldAiAnalyzer(chat));
        var adapter = new LocalCoreUiDataAdapter(
            store, query, syncEngine, scam, new HtmlEmailSanitizer(), new LensRuntime(),
            new DesktopLaunchOptions(Demo: true, Mcp: false, Background: false));

        var emptyCard = new UiLensCardView(
            OtpLens.LensId, "otp", "t-otp-act", "m-otp-act", "Verification code", "1Password", "OTP", "info",
            new Dictionary<string, string>(), []);
        var emptyRes = await adapter.ExecuteLensCardActionAsync(emptyCard, "copy_and_trash");
        Assert.False(emptyRes.Ok);
        Assert.Contains("inbox", (await store.GetMessageAsync("m-otp-act"))!.Labels, StringComparer.OrdinalIgnoreCase);

        var otpCard = emptyCard with
        {
            Fields = new Dictionary<string, string> { ["code"] = "482913" }
        };
        var parameters = new Dictionary<string, object?> { ["value"] = "{{code}}" };

        var trashRes = await adapter.ExecuteLensCardActionAsync(otpCard, "copy_and_trash", parameters);
        Assert.True(trashRes.Ok);
        Assert.Equal("482913", trashRes.ClipboardText);
        Assert.Contains("trash", (await store.GetMessageAsync("m-otp-act"))!.Labels, StringComparer.OrdinalIgnoreCase);

        var purgeRes = await adapter.ExecuteLensCardActionAsync(otpCard, "copy_and_trash", parameters);
        Assert.True(purgeRes.Ok);
        Assert.Equal("482913", purgeRes.ClipboardText);
        Assert.Null(await store.GetMessageAsync("m-otp-act"));
    }

    [Fact]
    public async Task LocalDesktopSettingsService_PersistsNotificationsEnabledSetting()
    {
        await using var store = new LocalDbStore(":memory:");
        await store.InitializeAsync();
        var secrets = new InMemorySecretStore();
        using var chat = new ConfigurableChatClient();
        var syncEngine = new SyncEngine(store, []);
        var settings = new LocalDesktopSettingsService(store, secrets, chat, syncEngine);

        var initial = await settings.GetSecurityMcpSettingsAsync();
        Assert.True(initial.NotificationsEnabled);

        await settings.SaveSecurityMcpSettingsAsync(initial with { NotificationsEnabled = false });
        Assert.Equal("0", await store.GetSettingAsync(LocalDesktopSettingsService.KeyNotificationsEnabled));
        Assert.False((await settings.GetSecurityMcpSettingsAsync()).NotificationsEnabled);

        await settings.SaveSecurityMcpSettingsAsync(initial with { NotificationsEnabled = true });
        Assert.Equal("1", await store.GetSettingAsync(LocalDesktopSettingsService.KeyNotificationsEnabled));
        Assert.True((await settings.GetSecurityMcpSettingsAsync()).NotificationsEnabled);
    }

    [Fact]
    public void ShouldPreferSoftwareRendererOnLinux_DetectsNvidiaAndHonorsExplicitOverride()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"mailien-drm-{Guid.NewGuid():N}");
        try
        {
            string drmDir = Path.Combine(tempRoot, "drm");
            string modDir = Path.Combine(tempRoot, "module");
            _ = Directory.CreateDirectory(Path.Combine(drmDir, "card0", "device"));
            _ = Directory.CreateDirectory(modDir);

            // AMD GPU -> keep GPU acceleration
            File.WriteAllText(Path.Combine(drmDir, "card0", "device", "vendor"), "0x1002\n");
            Assert.False(DesktopCoreServices.ShouldPreferSoftwareRendererOnLinux(null, drmDir, modDir));

            // NVIDIA GPU -> default to software renderer
            File.WriteAllText(Path.Combine(drmDir, "card0", "device", "vendor"), "0x10de\n");
            Assert.True(DesktopCoreServices.ShouldPreferSoftwareRendererOnLinux(null, drmDir, modDir));

            // Explicit AWAUI_RENDERER override bypasses automatic software fallback
            Assert.False(DesktopCoreServices.ShouldPreferSoftwareRendererOnLinux("vulkan", drmDir, modDir));
            Assert.False(DesktopCoreServices.ShouldPreferSoftwareRendererOnLinux("gles", drmDir, modDir));

            // NVIDIA kernel module fallback when DRM sysfs lacks vendor file
            File.Delete(Path.Combine(drmDir, "card0", "device", "vendor"));
            Assert.False(DesktopCoreServices.ShouldPreferSoftwareRendererOnLinux(null, drmDir, modDir));
            _ = Directory.CreateDirectory(Path.Combine(modDir, "nvidia"));
            Assert.True(DesktopCoreServices.ShouldPreferSoftwareRendererOnLinux(null, drmDir, modDir));

            // --gpu flag is filtered out of AwAUI args
            Assert.Equal(["--devtools"], DesktopLaunchOptions.FilterOutMailienFlags(["--demo", "--gpu", "--devtools"]));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }
}
