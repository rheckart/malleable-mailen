using Mailien.Domain;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Mailien.Data.Tests;

public sealed class LocalDbStoreTests
{
    static readonly DateTimeOffset T0 = DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000);

    static AccountRecord MakeAccount(string id = "acc-1") => new(
        id, "alice@example.com", "Alice", "jmap", "https://jmap.example.com", "alice",
        true, T0, T0, T0, null, SupportsJmap: true, SupportsCalDav: true, SupportsCardDav: true);

    static MessageRecord MakeMessage(
        string id,
        string threadId = "thr-1",
        string accountId = "acc-1",
        string subject = "Hello",
        string body = "Body text",
        DateTimeOffset? date = null,
        bool isRead = false,
        bool isStarred = false,
        bool hasUnsubscribe = false,
        IReadOnlyList<string>? labels = null,
        IReadOnlyList<AttachmentRecord>? attachments = null,
        EmailAddress? from = null,
        int localScamScore = 0) => new(
        id,
        accountId,
        threadId,
        from ?? new EmailAddress("Bob", "bob@example.com"),
        [new EmailAddress("Alice", "alice@example.com")],
        [],
        subject,
        body.Length > 40 ? body[..40] : body,
        body,
        date ?? T0,
        isRead,
        isStarred,
        hasUnsubscribe,
        "spf=pass; dkim=pass",
        labels ?? ["inbox"],
        attachments ?? [],
        ["example.com"],
        localScamScore);

    [Fact]
    public async Task FileDb_EnablesWalAndForeignKeys()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"mailien-test-{Guid.NewGuid():N}");
        string dbPath = Path.Combine(dir, "mail.db");
        try
        {
            await using var store = new LocalDbStore(dbPath);
            await store.InitializeAsync();

            string? journalMode = await store.ExecuteReadAsync(async (conn, ct) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "PRAGMA journal_mode;";
                return (string?)await cmd.ExecuteScalarAsync(ct);
            });
            Assert.Equal("wal", journalMode, ignoreCase: true);

            long? fkEnabled = await store.ExecuteReadAsync(async (conn, ct) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "PRAGMA foreign_keys;";
                return (long?)await cmd.ExecuteScalarAsync(ct);
            });
            Assert.Equal(1L, fkEnabled);

            // Foreign key violation must throw for nonexistent account.
            _ = await Assert.ThrowsAsync<SqliteException>(() =>
                store.UpsertIdentityAsync(new IdentityRecord("id-1", "missing-acc", "a@b.com", "A", null, "", true)));
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task MemoryDb_PersistsAcrossCallsAndSupportsFts5Sync()
    {
        await using var store = new LocalDbStore(":memory:");
        await store.UpsertAccountAsync(MakeAccount());
        await store.UpsertMessagesAsync([
            MakeMessage("m1", "t1", subject: "Quarterly Invoice", body: "Please pay the acme widget balance."),
            MakeMessage("m2", "t2", subject: "Lunch", body: "Tacos at noon")
        ]);

        var matchIds = await store.ExecuteReadAsync(async (conn, ct) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT message_id FROM messages_fts WHERE messages_fts MATCH @q;";
            _ = cmd.Parameters.AddWithValue("@q", LocalDbStore.BuildFtsPrefixQuery("widget invoice"));
            using var r = await cmd.ExecuteReaderAsync(ct);
            var ids = new List<string>();
            while (await r.ReadAsync(ct)) ids.Add(r.GetString(0));
            return ids;
        });
        Assert.Equal(["m1"], matchIds);

        // Update message body -> FTS5 updates in place.
        await store.UpsertMessagesAsync([
            MakeMessage("m1", "t1", subject: "Quarterly Receipt", body: "Paid in full with gratitude.")
        ]);
        long oldCount = await store.ExecuteReadAsync(async (conn, ct) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM messages_fts WHERE messages_fts MATCH @q;";
            _ = cmd.Parameters.AddWithValue("@q", LocalDbStore.BuildFtsPrefixQuery("widget"));
            return (long)(await cmd.ExecuteScalarAsync(ct) ?? 0L);
        });
        Assert.Equal(0L, oldCount);

        // Delete message -> FTS5 removes row.
        await store.DeleteMessageAsync("m1");
        long remainingFts = await store.ExecuteReadAsync(async (conn, ct) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM messages_fts;";
            return (long)(await cmd.ExecuteScalarAsync(ct) ?? 0L);
        });
        Assert.Equal(1L, remainingFts);
    }

    [Fact]
    public async Task ThreadRollup_RecalculatesOnUpsertAndDelete()
    {
        await using var store = new LocalDbStore();
        await store.UpsertAccountAsync(MakeAccount());
        await store.UpsertMessagesAsync([
            MakeMessage("m1", "t1", subject: "Subj 1", body: "First", date: T0,
                isRead: false, isStarred: true, labels: ["inbox", "finance"],
                attachments: [new AttachmentRecord("a1", "inv.pdf", "application/pdf", 1234)]),
            MakeMessage("m2", "t1", subject: "Re: Subj 1", body: "Second", date: T0.AddMinutes(5),
                isRead: true, isStarred: false, labels: ["inbox", "followup"],
                attachments: [new AttachmentRecord("a2", "logo.png", "image/png", 500, IsInline: true)])
        ]);

        var thread = await store.GetThreadAsync("t1");
        Assert.NotNull(thread);
        Assert.Equal(2, thread.MessageCount);
        Assert.Equal(1, thread.UnreadCount);
        Assert.True(thread.IsStarred);
        Assert.True(thread.HasAttachments);
        Assert.Equal("Re: Subj 1", thread.Subject);
        Assert.Equal(T0.AddMinutes(5), thread.LastMessageAt);
        Assert.Equal(["finance", "followup", "inbox"], thread.Labels);

        // Delete the unread/starred/attachment message -> rollup updates cleanly.
        await store.DeleteMessageAsync("m1");
        thread = await store.GetThreadAsync("t1");
        Assert.NotNull(thread);
        Assert.Equal(1, thread.MessageCount);
        Assert.Equal(0, thread.UnreadCount);
        Assert.False(thread.IsStarred);
        Assert.False(thread.HasAttachments);
        Assert.Equal(["followup", "inbox"], thread.Labels);
    }

    [Fact]
    public async Task Annotations_Json1AndLwwEnforcement()
    {
        await using var store = new LocalDbStore();
        await store.UpsertAnnotationAsync(new AnnotationRecord(
            "message", "m1", "finance.receipt", /*lang=json,strict*/ """{"amount": 125.50, "vendor": "Acme"}""", T0.AddMinutes(10)));

        // Older write must NOT overwrite newer annotation.
        await store.UpsertAnnotationAsync(new AnnotationRecord(
            "message", "m1", "finance.receipt", /*lang=json,strict*/ """{"amount": 9.99, "vendor": "Old"}""", T0));

        var ann = await store.GetAnnotationAsync("message", "m1", "finance.receipt");
        Assert.NotNull(ann);
        Assert.Contains("Acme", ann.JsonPayload);

        // JSON1 json_extract works natively.
        double amount = await store.ExecuteReadAsync(async (conn, ct) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT json_extract(json_payload, '$.amount') FROM annotations WHERE entity_id = @id;";
            _ = cmd.Parameters.AddWithValue("@id", "m1");
            return Convert.ToDouble(await cmd.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture);
        });
        Assert.Equal(125.50, amount);

        // Invalid JSON rejected.
        _ = await Assert.ThrowsAsync<ArgumentException>(() =>
            store.UpsertAnnotationAsync(new AnnotationRecord("message", "m2", "bad", "{not json", T0)));
    }

    [Fact]
    public async Task SpecRevisions_AreImmutableExceptActiveFlag()
    {
        await using var store = new LocalDbStore();
        var r1 = new SpecRevisionRecord("rev-1", "name: v1", "sha1", "user", "initial", T0, IsActive: true);
        var r2 = new SpecRevisionRecord("rev-2", "name: v2", "sha2", "ai", "sculpted", T0.AddMinutes(1), IsActive: true);

        await store.AddSpecRevisionAsync(r1);
        await store.AddSpecRevisionAsync(r2);

        var active = await store.GetActiveSpecRevisionAsync();
        Assert.Equal("rev-2", active?.Id);

        // Switching active revision is allowed.
        await store.SetActiveSpecRevisionAsync("rev-1");
        Assert.Equal("rev-1", (await store.GetActiveSpecRevisionAsync())?.Id);

        // Modifying spec_yaml must be aborted by SQLite trigger.
        _ = await Assert.ThrowsAsync<SqliteException>(async () =>
            await store.ExecuteReadAsync(async (conn, ct) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE spec_revisions SET spec_yaml = 'tampered' WHERE id = 'rev-1';";
                _ = await cmd.ExecuteNonQueryAsync(ct);
                return 0;
            }));

        // Deleting a revision must be aborted by SQLite trigger.
        _ = await Assert.ThrowsAsync<SqliteException>(async () =>
            await store.ExecuteReadAsync(async (conn, ct) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "DELETE FROM spec_revisions WHERE id = 'rev-1';";
                _ = await cmd.ExecuteNonQueryAsync(ct);
                return 0;
            }));
    }

    [Fact]
    public async Task OutboxAndCrudTables_WorkEndToEnd()
    {
        await using var store = new LocalDbStore();
        await store.UpsertAccountAsync(MakeAccount());
        await store.UpsertIdentityAsync(new IdentityRecord("id-1", "acc-1", "alice@example.com", "Alice", null, "<p>sig</p>", true));
        await store.UpsertMailboxesAsync([new MailboxRecord("mb-1", "acc-1", "Inbox", null, "inbox", 10, 2)]);
        await store.UpsertDraftAsync(new DraftRecord("d-1", "acc-1", "id-1", null, null,
            [new EmailAddress("Bob", "bob@example.com")], [], [], "Draft", "hi", null, [], T0));

        await store.EnqueueOutboxOpAsync(new OutboxOpRecord("op-1", "acc-1", "mark_read", "{}", "pending", 0, null, T0, T0));
        await store.EnqueueOutboxOpAsync(new OutboxOpRecord("op-future", "acc-1", "send", "{}", "pending", 0, null, T0, T0,
            NextAttemptAt: DateTimeOffset.UtcNow.AddHours(1)));

        var pending = await store.GetPendingOutboxOpsAsync("acc-1");
        _ = Assert.Single(pending);
        Assert.Equal("op-1", pending[0].Id);

        await store.UpsertCalendarAsync(new CalendarRecord("cal-1", "acc-1", "Work", "#00ff00", true, false));
        await store.UpsertCalendarEventsAsync([
            new CalendarEventRecord("ev-1", "cal-1", "Standup", T0, T0.AddMinutes(30), ["bob@example.com"])
        ]);
        _ = Assert.Single(await store.GetCalendarEventsAsync(T0.AddMinutes(-10), T0.AddMinutes(10)));

        await store.UpsertAddressBookAsync(new AddressBookRecord("ab-1", "acc-1", "People", true, false));
        await store.UpsertContactsAsync("ab-1", [
            new ContactRecord("c-1", "Bob Smith", ["bob@example.com"], ["work"])
        ]);
        _ = Assert.Single(await store.SearchContactsAsync("bob@"));
        Assert.Empty(await store.SearchContactsAsync("100%"));

        await store.UpsertDomainIntelAsync(new DomainIntelRecord("example.com", 3650, "IANA", true, true, "none"));
        Assert.Equal(3650, (await store.GetDomainIntelAsync("EXAMPLE.COM"))?.AgeDays);

        await store.SetSyncCursorAsync("acc-1", "mail", "state-42");
        Assert.Equal("state-42", await store.GetSyncCursorAsync("acc-1", "mail"));

        await store.AddErrorLogAsync(new ErrorLogEntry(0, "sync", "Transient timeout", "504", T0, "acc-1"));
        _ = Assert.Single(await store.ListErrorLogsAsync());
        await store.ClearErrorLogsAsync();
        Assert.Empty(await store.ListErrorLogsAsync());
    }

    [Fact]
    public async Task SyncExportAndMerge_EnforcesStrict14KeyAllowlistAndNeverSyncsSecrets()
    {
        Assert.Equal(14, SyncableStateSnapshot.SafePreferenceKeys.Count);

        await using var storeA = new LocalDbStore();
        foreach (string safeKey in SyncableStateSnapshot.SafePreferenceKeys)
            await storeA.SetSettingAsync(safeKey, $"val-{safeKey}");

        string[] forbiddenKeys =
        [
            "openai_api_key",
            "anthropic_api_key",
            "gemini_api_key",
            "imap_password",
            "smtp_password",
            "oauth_access_token",
            "oauth_refresh_token",
            "cloud_sync_token",
            "scam_shield_ai_api_key",
            "scam_shield_ai_base_url",
            "unknown_custom_secret"
        ];
        foreach (string bad in forbiddenKeys)
            await storeA.SetSettingAsync(bad, "SUPER_SECRET_VALUE");

        await storeA.UpsertBlockedEntryAsync(new ScamBlockedEntry("domain", "@Spam.Test", "phish", T0, RemoteRuleId: "local-jmap-rule-99"));
        await storeA.UpsertTrustedSenderAsync(new ScamTrustedSender("Friend@Example.COM", T0));
        await storeA.UpsertRemoteImageAllowEntryAsync(new RemoteImageAllowEntry("sender", "News@Good.COM", T0));
        await storeA.UpsertScamAssessmentAsync(new ScamAssessmentRecord("m-1", "t-1", "acc-1", 40, ["flag"], null, "safe", T0));
        await storeA.AddSpecRevisionAsync(new SpecRevisionRecord("rev-1", "name: test", "abc", "user", "init", T0, IsActive: true));
        await storeA.UpsertInstalledPackAsync(new SyncedPackRef("dev-triage", "1.0.0", "sha", true, T0));
        await storeA.SetKeymapAsync("archive", "e", T0);
        await storeA.UpsertAnnotationAsync(new AnnotationRecord("message", "m-1", "receipt", /*lang=json,strict*/ """{"total":42}""", T0));

        var exported = await storeA.ExportSyncableStateAsync();
        Assert.Equal(14, exported.Preferences.Count);
        foreach (string bad in forbiddenKeys)
            Assert.False(exported.Preferences.ContainsKey(bad));
        Assert.All(exported.ScamBlockedEntries, b => Assert.Null(b.RemoteRuleId));

        // Attempt to inject secret keys during merge into storeB.
        var poisonedPrefs = new Dictionary<string, string>(exported.Preferences)
        {
            ["openai_api_key"] = "sk-injected",
            ["oauth_refresh_token"] = "rt-injected",
            ["unknown_key"] = "nope"
        };
        var poisonedSnapshot = exported with
        {
            ExportedAtMs = T0.AddMinutes(5).ToUnixTimeMilliseconds(),
            Preferences = poisonedPrefs
        };

        await using var storeB = new LocalDbStore();
        // Pre-seed a local secret & remote_rule_id to ensure merge does not touch them.
        await storeB.SetSettingAsync("openai_api_key", "local-key");
        await storeB.UpsertBlockedEntryAsync(new ScamBlockedEntry("domain", "spam.test", "old", T0.AddSeconds(-10), RemoteRuleId: "keep-me"));

        await storeB.MergeSyncableStateAsync(poisonedSnapshot);
        Assert.Equal("local-key", await storeB.GetSettingAsync("openai_api_key"));
        Assert.Null(await storeB.GetSettingAsync("oauth_refresh_token"));
        Assert.Null(await storeB.GetSettingAsync("unknown_key"));
        Assert.Equal("val-theme_mode", await storeB.GetSettingAsync("theme_mode"));

        var blockedB = Assert.Single(await storeB.GetBlockedEntriesAsync());
        Assert.Equal("keep-me", blockedB.RemoteRuleId);
        Assert.Equal("phish", blockedB.Reason);
        Assert.Equal("dev-triage", Assert.Single(await storeB.GetInstalledPacksAsync()).Slug);
        Assert.Equal("e", (await storeB.GetKeymapsAsync())["archive"]);
        Assert.NotNull(await storeB.GetAnnotationAsync("message", "m-1", "receipt"));
        Assert.Equal("rev-1", (await storeB.GetActiveSpecRevisionAsync())?.Id);
    }

    [Fact]
    public async Task SyncMerge_IsIdempotentAndEnforcesLww()
    {
        await using var store = new LocalDbStore();
        var newer = new SyncableStateSnapshot
        {
            SchemaVersion = SyncableStateSnapshot.SchemaVersionV2,
            ExportedAtMs = T0.AddMinutes(10).ToUnixTimeMilliseconds(),
            Preferences = new Dictionary<string, string> { ["theme_mode"] = "dark" },
            ScamUserVerdicts = [new ScamUserVerdictEntry("m1", "t1", "acc-1", "scam", T0.AddMinutes(10))],
            InstalledPacks = [new SyncedPackRef("pack-a", "2.0.0", "sha2", true, T0.AddMinutes(10))],
            Keymaps = new Dictionary<string, string> { ["archive"] = "y" },
            Annotations = [new AnnotationRecord("message", "m1", "ns", /*lang=json,strict*/ """{"v":2}""", T0.AddMinutes(10))]
        };
        var older = new SyncableStateSnapshot
        {
            SchemaVersion = SyncableStateSnapshot.SchemaVersionV2,
            ExportedAtMs = T0.ToUnixTimeMilliseconds(),
            Preferences = new Dictionary<string, string> { ["theme_mode"] = "light" },
            ScamUserVerdicts = [new ScamUserVerdictEntry("m1", "t1", "acc-1", "safe", T0)],
            InstalledPacks = [new SyncedPackRef("pack-a", "1.0.0", "sha1", false, T0)],
            Keymaps = new Dictionary<string, string> { ["archive"] = "e" },
            Annotations = [new AnnotationRecord("message", "m1", "ns", /*lang=json,strict*/ """{"v":1}""", T0)]
        };

        await store.MergeSyncableStateAsync(newer);
        await store.MergeSyncableStateAsync(older);
        await store.MergeSyncableStateAsync(newer); // idempotent repeat

        Assert.Equal("dark", await store.GetSettingAsync("theme_mode"));
        Assert.Equal("scam", (await store.GetScamAssessmentAsync("m1"))?.UserVerdict);
        Assert.Equal("2.0.0", Assert.Single(await store.GetInstalledPacksAsync()).Version);
        Assert.Equal("y", (await store.GetKeymapsAsync())["archive"]);
        Assert.Equal(/*lang=json,strict*/ """{"v":2}""", (await store.GetAnnotationAsync("message", "m1", "ns"))?.JsonPayload);

        // Unsupported schema version rejected.
        _ = await Assert.ThrowsAsync<InvalidDataException>(() =>
            store.MergeSyncableStateAsync(newer with { SchemaVersion = 99 }));
    }

    [Fact]
    public async Task SyncMerge_InstalledPacks_PreservesCustomYamlAndPropagatesTombstone()
    {
        await using var store = new LocalDbStore();
        const string customYaml = "specVersion: 1\nmetadata:\n  name: TweetDeck\n  slug: tweetdeck-labels\n";

        // Initial custom pack with YAML.
        await store.MergeSyncableStateAsync(new SyncableStateSnapshot
        {
            SchemaVersion = SyncableStateSnapshot.SchemaVersionV2,
            ExportedAtMs = T0.ToUnixTimeMilliseconds(),
            InstalledPacks = [new SyncedPackRef("tweetdeck-labels", "1.0.0", "sha1", true, T0, customYaml, IsCustom: true, Deleted: false)]
        });

        // Newer non-deleted toggle omitting SpecYaml must NOT wipe existing SpecYaml or IsCustom.
        await store.MergeSyncableStateAsync(new SyncableStateSnapshot
        {
            SchemaVersion = SyncableStateSnapshot.SchemaVersionV2,
            ExportedAtMs = T0.AddMinutes(2).ToUnixTimeMilliseconds(),
            InstalledPacks = [new SyncedPackRef("tweetdeck-labels", "1.0.0", "sha1", false, T0.AddMinutes(2))]
        });

        var afterToggle = Assert.Single(await store.GetInstalledPacksAsync());
        Assert.False(afterToggle.Enabled);
        Assert.True(afterToggle.IsCustom);
        Assert.False(afterToggle.Deleted);
        Assert.Equal(customYaml, afterToggle.SpecYaml);

        // Newer tombstone clears Enabled and SpecYaml.
        await store.MergeSyncableStateAsync(new SyncableStateSnapshot
        {
            SchemaVersion = SyncableStateSnapshot.SchemaVersionV2,
            ExportedAtMs = T0.AddMinutes(5).ToUnixTimeMilliseconds(),
            InstalledPacks = [new SyncedPackRef("tweetdeck-labels", "1.0.0", "sha1", false, T0.AddMinutes(5), SpecYaml: null, IsCustom: true, Deleted: true)]
        });

        // Older non-deleted update must not resurrect a deleted pack.
        await store.MergeSyncableStateAsync(new SyncableStateSnapshot
        {
            SchemaVersion = SyncableStateSnapshot.SchemaVersionV2,
            ExportedAtMs = T0.AddMinutes(1).ToUnixTimeMilliseconds(),
            InstalledPacks = [new SyncedPackRef("tweetdeck-labels", "1.0.0", "sha1", true, T0.AddMinutes(1), customYaml, IsCustom: true, Deleted: false)]
        });

        var exported = await store.ExportSyncableStateAsync();
        var tomb = Assert.Single(exported.InstalledPacks);
        Assert.True(tomb.Deleted);
        Assert.False(tomb.Enabled);
        Assert.True(tomb.IsCustom);
        Assert.Null(tomb.SpecYaml);
    }

    [Fact]
    public async Task UpdateMessagesMetadataAsync_UpdatesRollupWithoutCorruptingBodyOrFts()
    {
        await using var store = new LocalDbStore(":memory:");
        await store.UpsertAccountAsync(MakeAccount());
        await store.UpsertMessagesAsync([
            MakeMessage("m1", "t1", subject: "Huge Email", body: "UniqueTokenAlpha body content", isRead: false, isStarred: false, labels: ["inbox"]) with
            {
                BodyHtml = "<p>Rich HTML payload</p>"
            }
        ]);

        var meta = Assert.Single(await store.GetMessageMetadataAsync(["m1"]));
        Assert.False(meta.IsRead);
        Assert.False(meta.IsStarred);
        Assert.Equal(["inbox"], meta.Labels);

        await store.UpdateMessagesMetadataAsync([
            meta with { IsRead = true, IsStarred = true, Labels = ["trash"] }
        ]);

        var updatedMsg = await store.GetMessageAsync("m1");
        Assert.NotNull(updatedMsg);
        Assert.True(updatedMsg.IsRead);
        Assert.True(updatedMsg.IsStarred);
        Assert.Equal(["trash"], updatedMsg.Labels);
        Assert.Equal("UniqueTokenAlpha body content", updatedMsg.BodyText);
        Assert.Equal("<p>Rich HTML payload</p>", updatedMsg.BodyHtml);

        var updatedThread = await store.GetThreadAsync("t1");
        Assert.NotNull(updatedThread);
        Assert.Equal(0, updatedThread.UnreadCount);
        Assert.True(updatedThread.IsStarred);
        Assert.Equal(["trash"], updatedThread.Labels);

        long ftsMatches = await store.ExecuteReadAsync(async (conn, ct) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM messages_fts WHERE messages_fts MATCH '\"UniqueTokenAlpha\"*';";
            return (long)(await cmd.ExecuteScalarAsync(ct) ?? 0L);
        });
        Assert.Equal(1L, ftsMatches);
    }

    [Fact]
    public async Task DeleteMessageAndThread_RemoveAlignedFtsRowsCleanly()
    {
        await using var store = new LocalDbStore(":memory:");
        await store.UpsertAccountAsync(MakeAccount());
        await store.UpsertMessagesAsync([
            MakeMessage("m1", "t1", subject: "One", body: "Body one"),
            MakeMessage("m2", "t2", subject: "Two", body: "Body two"),
            MakeMessage("m3", "t2", subject: "Three", body: "Body three")
        ]);

        await store.DeleteMessageAsync("m1");
        long afterMsgDelete = await store.ExecuteReadAsync(async (conn, ct) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM messages_fts;";
            return (long)(await cmd.ExecuteScalarAsync(ct) ?? 0L);
        });
        Assert.Equal(2L, afterMsgDelete);

        await store.DeleteThreadAsync("t2");
        long afterThreadDelete = await store.ExecuteReadAsync(async (conn, ct) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM messages_fts;";
            return (long)(await cmd.ExecuteScalarAsync(ct) ?? 0L);
        });
        Assert.Equal(0L, afterThreadDelete);
    }

    [Fact]
    public async Task CountHighRiskThreads_And_GetThreadMessageBriefs_LoadOnlyNeededPrefixes()
    {
        await using var store = new LocalDbStore(":memory:");
        await store.UpsertAccountAsync(MakeAccount());
        await store.UpsertMessagesAsync([
            MakeMessage("m-text", "t-text", subject: "Plain text", body: "Hello plain world") with
            {
                BodyHtml = "<p>Should not be loaded for text message</p>",
                LocalScamScore = 40
            },
            MakeMessage("m-html-only", "t-html-only", subject: "Verification code", body: "   ") with
            {
                BodyHtml = "<p>Your verification code is 654321</p>",
                LocalScamScore = 10
            }
        ]);

        Assert.Equal(1, await store.CountHighRiskThreadsAsync(25));
        Assert.Equal(2, await store.CountHighRiskThreadsAsync(10));

        var briefs = await store.GetThreadMessageBriefsAsync(["t-text", "t-html-only"]);
        Assert.Equal(2, briefs.Count);

        var textBrief = Assert.Single(briefs["t-text"]);
        Assert.Equal("Hello plain world", textBrief.BodyTextPrefix);
        Assert.Null(textBrief.BodyHtmlPrefix);

        var htmlBrief = Assert.Single(briefs["t-html-only"]);
        Assert.Equal("<p>Your verification code is 654321</p>", htmlBrief.BodyHtmlPrefix);
    }
}
