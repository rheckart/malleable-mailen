using System.Text.Json;
using Mailien.Domain;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Mailien.Data.Tests;

public sealed class SchemaMigrationTests
{
    static readonly DateTimeOffset T0 = DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000);

    static string CreateTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"mailien-migration-test-{Guid.NewGuid():N}");
        _ = Directory.CreateDirectory(dir);
        return dir;
    }

    static void TryDeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch
        {
            // Ignore cleanup issues in temp directory.
        }
    }

    static async Task ExecAsync(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        _ = await cmd.ExecuteNonQueryAsync();
    }

    static async Task<long> QueryLongAsync(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    static async Task<string?> QueryStringAsync(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        object? val = await cmd.ExecuteScalarAsync();
        return val is null or DBNull ? null : Convert.ToString(val, System.Globalization.CultureInfo.InvariantCulture);
    }

    [Fact]
    public async Task FreshDb_SetsUserVersion2_RecordsMigration_AndPersistsDavUrls()
    {
        string dir = CreateTempDir();
        string dbPath = Path.Combine(dir, "fresh.db");
        try
        {
            await using var store = new LocalDbStore(dbPath);
            await store.InitializeAsync();

            long userVersion = await store.ExecuteReadAsync((conn, _) => QueryLongAsync(conn, "PRAGMA user_version;"));
            Assert.Equal(7L, userVersion);

            long migrationCount = await store.ExecuteReadAsync((conn, _) =>
                QueryLongAsync(conn, "SELECT COUNT(*) FROM schema_migrations WHERE version = 7;"));
            Assert.Equal(1L, migrationCount);

            Assert.False(File.Exists($"{dbPath}.pre-migration-v0.bak"));

            var account = new AccountRecord(
                "acc-1",
                "alice@example.com",
                "Alice",
                "fastmail",
                "https://api.fastmail.com/jmap/session",
                "alice@example.com",
                true,
                T0,
                T0,
                T0,
                null,
                SupportsJmap: true,
                SupportsCalDav: true,
                SupportsCardDav: true,
                CalDavUrl: "https://caldav.fastmail.com/dav/calendars/user/alice@example.com/",
                CardDavUrl: "https://carddav.fastmail.com/dav/addressbooks/user/alice@example.com/");
            await store.UpsertAccountAsync(account);

            var loaded = await store.GetAccountAsync("acc-1");
            Assert.NotNull(loaded);
            Assert.Equal(account.CalDavUrl, loaded.CalDavUrl);
            Assert.Equal(account.CardDavUrl, loaded.CardDavUrl);

            var all = await store.GetAccountsAsync();
            _ = Assert.Single(all);
            Assert.Equal(account.CalDavUrl, all[0].CalDavUrl);
            Assert.Equal(account.CardDavUrl, all[0].CardDavUrl);

            // Updating an account with null DAV URLs clears them cleanly.
            var cleared = account with { CalDavUrl = null, CardDavUrl = null, UpdatedAt = T0.AddMinutes(1) };
            await store.UpsertAccountAsync(cleared);
            var reloaded = await store.GetAccountAsync("acc-1");
            Assert.NotNull(reloaded);
            Assert.Null(reloaded.CalDavUrl);
            Assert.Null(reloaded.CardDavUrl);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task OlderV1CanonicalDb_AddsMissingColumnsBeforeIndexes_AndPreservesRows()
    {
        string dir = CreateTempDir();
        string dbPath = Path.Combine(dir, "v1.db");
        try
        {
            // Seed an older v1 canonical DB missing caldav_url, carddav_url, next_attempt_at,
            // settings.updated_at, and scam_assessments.user_verdict_at.
            var csb = new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false
            };
            await using (var raw = new SqliteConnection(csb.ToString()))
            {
                await raw.OpenAsync();
                await ExecAsync(raw, """
                    CREATE TABLE accounts (
                        id TEXT PRIMARY KEY,
                        email TEXT NOT NULL,
                        display_name TEXT NOT NULL,
                        provider TEXT NOT NULL,
                        server_url TEXT,
                        username TEXT,
                        enabled INTEGER NOT NULL DEFAULT 1,
                        created_at INTEGER NOT NULL,
                        updated_at INTEGER NOT NULL,
                        last_synced_at INTEGER,
                        last_error TEXT,
                        supports_jmap INTEGER NOT NULL DEFAULT 0,
                        supports_caldav INTEGER NOT NULL DEFAULT 0,
                        supports_carddav INTEGER NOT NULL DEFAULT 0
                    );
                    INSERT INTO accounts(id, email, display_name, provider, server_url, username, enabled, created_at, updated_at, supports_jmap)
                    VALUES ('acc-v1', 'bob@example.com', 'Bob', 'jmap', 'https://jmap.example.com', 'bob', 1, 1700000000000, 1700000000000, 1);

                    CREATE TABLE outbox_ops (
                        id TEXT PRIMARY KEY,
                        account_id TEXT NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
                        kind TEXT NOT NULL,
                        payload_json TEXT NOT NULL,
                        status TEXT NOT NULL,
                        attempts INTEGER NOT NULL DEFAULT 0,
                        last_error TEXT,
                        created_at INTEGER NOT NULL,
                        updated_at INTEGER NOT NULL
                    );
                    INSERT INTO outbox_ops(id, account_id, kind, payload_json, status, attempts, created_at, updated_at)
                    VALUES ('op-1', 'acc-v1', 'mark_read', '{"ids":["m1"]}', 'pending', 0, 1700000000000, 1700000000000);

                    CREATE TABLE scam_assessments (
                        message_id TEXT PRIMARY KEY,
                        thread_id TEXT NOT NULL,
                        account_id TEXT NOT NULL,
                        local_score INTEGER NOT NULL DEFAULT 0,
                        local_flags_json TEXT NOT NULL DEFAULT '[]',
                        ai_verdict_json TEXT,
                        user_verdict TEXT,
                        checked_at INTEGER NOT NULL
                    );
                    INSERT INTO scam_assessments(message_id, thread_id, account_id, local_score, local_flags_json, user_verdict, checked_at)
                    VALUES ('m1', 't1', 'acc-v1', 42, '["flag1"]', 'safe', 1700000000000);

                    CREATE TABLE settings (
                        key TEXT PRIMARY KEY,
                        value TEXT NOT NULL
                    );
                    INSERT INTO settings(key, value) VALUES ('theme_mode', 'dark');

                    PRAGMA user_version = 1;
                    """);
            }

            await using var store = new LocalDbStore(dbPath);
            await store.InitializeAsync();

            long userVersion = await store.ExecuteReadAsync((conn, _) => QueryLongAsync(conn, "PRAGMA user_version;"));
            Assert.Equal(7L, userVersion);

            var acc = await store.GetAccountAsync("acc-v1");
            Assert.NotNull(acc);
            Assert.Equal("bob@example.com", acc.Email);
            Assert.Null(acc.CalDavUrl);
            Assert.Null(acc.CardDavUrl);

            // idx_outbox_status must exist and reference next_attempt_at.
            string? indexSql = await store.ExecuteReadAsync((conn, _) =>
                QueryStringAsync(conn, "SELECT sql FROM sqlite_master WHERE type = 'index' AND name = 'idx_outbox_status';"));
            Assert.NotNull(indexSql);
            Assert.Contains("next_attempt_at", indexSql, StringComparison.OrdinalIgnoreCase);

            var ops = await store.GetPendingOutboxOpsAsync();
            _ = Assert.Single(ops);
            Assert.Equal("op-1", ops[0].Id);
            Assert.Null(ops[0].NextAttemptAt);

            string? theme = await store.GetSettingAsync("theme_mode");
            Assert.Equal("dark", theme);

            long settingUpdatedAt = await store.ExecuteReadAsync((conn, _) =>
                QueryLongAsync(conn, "SELECT updated_at FROM settings WHERE key = 'theme_mode';"));
            Assert.Equal(0L, settingUpdatedAt);

            var assessment = await store.GetScamAssessmentAsync("m1");
            Assert.NotNull(assessment);
            Assert.Equal(42, assessment.LocalScore);
            Assert.Equal("safe", assessment.UserVerdict);
            Assert.Null(assessment.UserVerdictAt);
            Assert.Null(assessment.DomainIntel);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task LegacyV0OmamailDb_MigratesAllTables_CreatesBackup_SupportsFtsAndWrites_AndIsIdempotent()
    {
        string dir = CreateTempDir();
        string dbPath = Path.Combine(dir, "legacy-v0.db");
        string backupPath = $"{dbPath}.pre-migration-v0.bak";
        try
        {
            // Seed a full synthetic legacy v0 Omamail/Tauri database.
            var csb = new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false
            };
            await using (var raw = new SqliteConnection(csb.ToString()))
            {
                await raw.OpenAsync();
                await ExecAsync(raw, """
                    PRAGMA foreign_keys = ON;

                    CREATE TABLE accounts (
                        id TEXT PRIMARY KEY,
                        email TEXT NOT NULL,
                        display_name TEXT,
                        provider TEXT NOT NULL,
                        server_url TEXT,
                        caldav_url TEXT,
                        carddav_url TEXT,
                        status TEXT NOT NULL DEFAULT 'ok',
                        last_sync_at INTEGER,
                        last_error TEXT
                    );

                    CREATE TABLE identities (
                        id TEXT PRIMARY KEY,
                        account_id TEXT NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
                        remote_id TEXT NOT NULL,
                        email TEXT NOT NULL,
                        name TEXT,
                        reply_to TEXT,
                        signature_html TEXT,
                        is_default INTEGER NOT NULL DEFAULT 0
                    );

                    CREATE TABLE mailboxes (
                        id TEXT PRIMARY KEY,
                        account_id TEXT NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
                        remote_id TEXT NOT NULL,
                        name TEXT NOT NULL,
                        parent_remote_id TEXT,
                        role TEXT,
                        total_count INTEGER NOT NULL DEFAULT 0,
                        unread_count INTEGER NOT NULL DEFAULT 0,
                        sort_order INTEGER NOT NULL DEFAULT 0
                    );

                    CREATE TABLE threads (
                        id TEXT PRIMARY KEY,
                        account_id TEXT NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
                        remote_thread_id TEXT NOT NULL,
                        subject TEXT,
                        snippet TEXT,
                        message_count INTEGER NOT NULL DEFAULT 0,
                        unread_count INTEGER NOT NULL DEFAULT 0,
                        is_starred INTEGER NOT NULL DEFAULT 0,
                        has_attachments INTEGER NOT NULL DEFAULT 0,
                        last_message_at INTEGER NOT NULL DEFAULT 0
                    );

                    CREATE TABLE messages (
                        id TEXT PRIMARY KEY,
                        account_id TEXT NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
                        thread_id TEXT NOT NULL REFERENCES threads(id) ON DELETE CASCADE,
                        remote_id TEXT NOT NULL,
                        remote_thread_id TEXT NOT NULL,
                        from_name TEXT,
                        from_email TEXT,
                        to_json TEXT,
                        cc_json TEXT,
                        subject TEXT,
                        snippet TEXT,
                        body_text TEXT,
                        date_ms INTEGER NOT NULL DEFAULT 0,
                        is_read INTEGER NOT NULL DEFAULT 0,
                        is_starred INTEGER NOT NULL DEFAULT 0,
                        list_unsubscribe TEXT,
                        has_attachments INTEGER NOT NULL DEFAULT 0
                    );

                    CREATE TABLE message_mailboxes (
                        message_id TEXT NOT NULL REFERENCES messages(id) ON DELETE CASCADE,
                        mailbox_id TEXT NOT NULL REFERENCES mailboxes(id) ON DELETE CASCADE,
                        PRIMARY KEY (message_id, mailbox_id)
                    );

                    CREATE TABLE attachments (
                        id TEXT PRIMARY KEY,
                        message_id TEXT NOT NULL REFERENCES messages(id) ON DELETE CASCADE,
                        filename TEXT NOT NULL,
                        mime_type TEXT NOT NULL,
                        size_bytes INTEGER NOT NULL,
                        is_inline INTEGER NOT NULL DEFAULT 0
                    );

                    CREATE VIRTUAL TABLE messages_fts USING fts5(
                        subject,
                        from_text,
                        body_text,
                        content='messages',
                        content_rowid='rowid'
                    );

                    CREATE TRIGGER messages_ai AFTER INSERT ON messages BEGIN
                        INSERT INTO messages_fts(rowid, subject, from_text, body_text)
                        VALUES (new.rowid, COALESCE(new.subject,''), COALESCE(new.from_name,'') || ' ' || COALESCE(new.from_email,''), COALESCE(new.body_text,''));
                    END;
                    CREATE TRIGGER messages_ad AFTER DELETE ON messages BEGIN
                        INSERT INTO messages_fts(messages_fts, rowid, subject, from_text, body_text)
                        VALUES ('delete', old.rowid, COALESCE(old.subject,''), COALESCE(old.from_name,'') || ' ' || COALESCE(old.from_email,''), COALESCE(old.body_text,''));
                    END;
                    CREATE TRIGGER messages_au AFTER UPDATE ON messages BEGIN
                        INSERT INTO messages_fts(messages_fts, rowid, subject, from_text, body_text)
                        VALUES ('delete', old.rowid, COALESCE(old.subject,''), COALESCE(old.from_name,'') || ' ' || COALESCE(old.from_email,''), COALESCE(old.body_text,''));
                        INSERT INTO messages_fts(rowid, subject, from_text, body_text)
                        VALUES (new.rowid, COALESCE(new.subject,''), COALESCE(new.from_name,'') || ' ' || COALESCE(new.from_email,''), COALESCE(new.body_text,''));
                    END;

                    CREATE TABLE drafts (
                        id TEXT PRIMARY KEY,
                        account_id TEXT NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
                        identity_id TEXT,
                        reply_to_message_id TEXT,
                        thread_remote_id TEXT,
                        to_json TEXT,
                        cc_json TEXT,
                        bcc_json TEXT,
                        subject TEXT,
                        body_text TEXT,
                        body_html TEXT,
                        attachments_json TEXT,
                        updated_at INTEGER NOT NULL
                    );

                    CREATE TABLE outbox_ops (
                        id TEXT PRIMARY KEY,
                        account_id TEXT NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
                        op_type TEXT NOT NULL,
                        target_ids_json TEXT NOT NULL,
                        payload_json TEXT,
                        status TEXT NOT NULL,
                        attempts INTEGER NOT NULL DEFAULT 0,
                        error_text TEXT,
                        created_at INTEGER NOT NULL,
                        updated_at INTEGER NOT NULL
                    );

                    CREATE TABLE sync_state (
                        account_id TEXT NOT NULL,
                        scope TEXT NOT NULL,
                        cursor TEXT,
                        PRIMARY KEY (account_id, scope)
                    );

                    CREATE TABLE settings (
                        key TEXT PRIMARY KEY,
                        value TEXT
                    );

                    CREATE TABLE calendars (
                        id TEXT PRIMARY KEY,
                        account_id TEXT NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
                        remote_id TEXT NOT NULL,
                        name TEXT NOT NULL,
                        color TEXT,
                        is_default INTEGER NOT NULL DEFAULT 0,
                        read_only INTEGER NOT NULL DEFAULT 0,
                        visible INTEGER NOT NULL DEFAULT 1
                    );

                    CREATE TABLE calendar_events (
                        id TEXT PRIMARY KEY,
                        calendar_id TEXT NOT NULL REFERENCES calendars(id) ON DELETE CASCADE,
                        remote_id TEXT NOT NULL,
                        title TEXT NOT NULL,
                        start_ms INTEGER NOT NULL,
                        end_ms INTEGER NOT NULL,
                        attendees_json TEXT,
                        all_day INTEGER NOT NULL DEFAULT 0
                    );

                    CREATE TABLE address_books (
                        id TEXT PRIMARY KEY,
                        account_id TEXT NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
                        remote_id TEXT NOT NULL,
                        name TEXT NOT NULL,
                        is_default INTEGER NOT NULL DEFAULT 0,
                        read_only INTEGER NOT NULL DEFAULT 0
                    );

                    CREATE TABLE contacts (
                        id TEXT PRIMARY KEY,
                        account_id TEXT NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
                        address_book_id TEXT REFERENCES address_books(id) ON DELETE CASCADE,
                        uid TEXT NOT NULL,
                        display_name TEXT,
                        primary_email TEXT,
                        emails_json TEXT
                    );

                    CREATE TABLE scam_assessments (
                        message_id TEXT PRIMARY KEY,
                        thread_id TEXT NOT NULL,
                        account_id TEXT NOT NULL,
                        score INTEGER NOT NULL,
                        reasons_json TEXT,
                        ai_verdict TEXT,
                        user_verdict TEXT,
                        checked_at INTEGER NOT NULL
                    );

                    CREATE TABLE domain_intel_cache (
                        domain TEXT PRIMARY KEY,
                        age_days INTEGER NOT NULL,
                        registrar TEXT,
                        has_mx_record INTEGER NOT NULL DEFAULT 0,
                        has_web_record INTEGER NOT NULL DEFAULT 0,
                        esp_hint TEXT,
                        updated_at INTEGER NOT NULL
                    );

                    CREATE TABLE scam_blocked_entries (
                        kind TEXT NOT NULL,
                        value TEXT NOT NULL,
                        reason TEXT,
                        created_at INTEGER NOT NULL,
                        remote_rule_id TEXT,
                        PRIMARY KEY (kind, value)
                    );

                    CREATE TABLE scam_trusted_senders (
                        sender_email TEXT PRIMARY KEY,
                        created_at INTEGER NOT NULL
                    );

                    CREATE TABLE remote_image_allowlist (
                        kind TEXT NOT NULL,
                        value TEXT NOT NULL,
                        created_at INTEGER NOT NULL,
                        PRIMARY KEY (kind, value)
                    );

                    -- Seed rows
                    INSERT INTO accounts(id, email, display_name, provider, server_url, caldav_url, carddav_url, status, last_sync_at, last_error) VALUES
                        ('acc-1', 'maya@fastmail.com', '', 'fastmail_jmap', 'https://api.fastmail.com/jmap/session', 'https://caldav.fastmail.com', 'https://carddav.fastmail.com', 'ok', 1700000000000, NULL),
                        ('acc-2', 'old@imap.example', 'Old IMAP', 'imap', 'imap.example.com', NULL, NULL, 'disabled', 0, 'auth expired');

                    INSERT INTO identities(id, account_id, remote_id, email, name, reply_to, signature_html, is_default) VALUES
                        ('id-1', 'acc-1', 'rid-1', 'maya@fastmail.com', '', 'reply@fastmail.com', '<p>Maya</p>', 1);

                    INSERT INTO mailboxes(id, account_id, remote_id, name, parent_remote_id, role, total_count, unread_count, sort_order) VALUES
                        ('mb-inbox', 'acc-1', 'rmb-1', 'Inbox', NULL, 'inbox', 2, 1, 1),
                        ('mb-work', 'acc-1', 'rmb-2', 'Work', 'rmb-1', NULL, 1, 0, 2);

                    INSERT INTO threads(id, account_id, remote_thread_id, subject, snippet, message_count, unread_count, is_starred, has_attachments, last_message_at) VALUES
                        ('thr-1', 'acc-1', 'rthr-1', 'Q4 Budget', 'Please review', 1, 1, 1, 0, 1700000001000),
                        ('thr-2', 'acc-1', 'rthr-2', NULL, NULL, 1, 0, 0, 0, 1700000002000);

                    INSERT INTO messages(id, account_id, thread_id, remote_id, remote_thread_id, from_name, from_email, to_json, cc_json, subject, snippet, body_text, date_ms, is_read, is_starred, list_unsubscribe, has_attachments) VALUES
                        ('msg-1', 'acc-1', 'thr-1', 'rmsg-1', 'rthr-1', 'CFO', 'cfo@company.test', NULL, NULL, 'Q4 Budget', 'Please review', 'Attached is the zephyr forecast spreadsheet.', 1700000001000, 0, 1, '<mailto:unsub@company.test>', 0),
                        ('msg-2', 'acc-1', 'thr-2', 'rmsg-2', 'rthr-2', NULL, 'noreply@news.test', '[]', NULL, NULL, NULL, 'Newsletter body', 1700000002000, 1, 0, '', 0);

                    INSERT INTO message_mailboxes(message_id, mailbox_id) VALUES
                        ('msg-1', 'mb-inbox'),
                        ('msg-1', 'mb-work');

                    INSERT INTO attachments(id, message_id, filename, mime_type, size_bytes, is_inline) VALUES
                        ('att-1', 'msg-1', 'forecast.xlsx', 'application/vnd.ms-excel', 4096, 0),
                        ('att-2', 'msg-1', 'logo.png', 'image/png', 512, 1);

                    INSERT INTO drafts(id, account_id, identity_id, reply_to_message_id, thread_remote_id, to_json, cc_json, bcc_json, subject, body_text, body_html, attachments_json, updated_at) VALUES
                        ('drf-1', 'acc-1', 'id-1', 'msg-1', 'rthr-1', NULL, NULL, NULL, NULL, 'Working on it', NULL, NULL, 1700000003000);

                    INSERT INTO outbox_ops(id, account_id, op_type, target_ids_json, payload_json, status, attempts, error_text, created_at, updated_at) VALUES
                        ('op-1', 'acc-1', 'archive', '["msg-1"]', NULL, 'pending', 2, 'temporary timeout', 1700000004000, 1700000005000);

                    INSERT INTO sync_state(account_id, scope, cursor) VALUES
                        ('acc-1', 'mail', 'state-42'),
                        ('acc-2', 'mail', NULL);

                    INSERT INTO settings(key, value) VALUES
                        ('theme_mode', 'light'),
                        ('nullable_setting', NULL);

                    INSERT INTO calendars(id, account_id, remote_id, name, color, is_default, read_only, visible) VALUES
                        ('cal-1', 'acc-1', 'rcal-1', 'Primary', '#00aa88', 1, 0, 1),
                        ('cal-2', 'acc-1', 'rcal-2', 'Holidays', '#999999', 0, 1, 0);

                    INSERT INTO calendar_events(id, calendar_id, remote_id, title, start_ms, end_ms, attendees_json, all_day) VALUES
                        ('ev-1', 'cal-1', 'rev-1', 'Board Meeting', 1700001000000, 1700004600000, '[{"email":"a@example.com","name":"A"},{"email":"b@example.com"}]', 0),
                        ('ev-2', 'cal-2', 'rev-2', 'Launch Day', 1700010000000, 1700096400000, '["team@example.com","A@example.com"]', 1);

                    INSERT INTO address_books(id, account_id, remote_id, name, is_default, read_only) VALUES
                        ('ab-1', 'acc-1', 'rab-1', 'Personal', 1, 0),
                        ('ab-2', 'acc-1', 'rab-2', 'Directory', 0, 1);

                    INSERT INTO contacts(id, account_id, address_book_id, uid, display_name, primary_email, emails_json) VALUES
                        ('c-1', 'acc-1', 'ab-1', 'uid-1', 'Dana', 'dana@example.com', '[{"value":"dana@example.com"},{"email":"dana.work@example.com"}]'),
                        ('c-2', 'acc-1', 'ab-2', 'uid-2', NULL, 'fallback@example.com', '[]'),
                        ('c-3', 'acc-1', 'ab-1', 'uid-3', 'Sam', NULL, '["sam@example.com"]');

                    INSERT INTO scam_assessments(message_id, thread_id, account_id, score, reasons_json, ai_verdict, user_verdict, checked_at) VALUES
                        ('msg-1', 'thr-1', 'acc-1', 75, '["suspicious_link"]', 'Looks risky (legacy plain text)', 'SAFE', 1700000006000),
                        ('msg-2', 'thr-2', 'acc-1', 10, NULL, 'legacy text', 'invalid_value', 1700000007000);

                    INSERT INTO domain_intel_cache(domain, age_days, registrar, has_mx_record, has_web_record, esp_hint, updated_at) VALUES
                        ('company.test', 1200, 'Namecheap', 1, 1, 'fastmail', 1700000008000);

                    INSERT INTO scam_blocked_entries(kind, value, reason, created_at, remote_rule_id) VALUES
                        ('domain', 'phish.test', 'spoofing', 1700000009000, ''),
                        ('sender', 'bad@phish.test', 'spam', 1700000010000, 'rule-99');

                    INSERT INTO scam_trusted_senders(sender_email, created_at) VALUES
                        ('friend@example.com', 1700000011000);

                    INSERT INTO remote_image_allowlist(kind, value, created_at) VALUES
                        ('domain', 'cdn.example.com', 1700000012000);
                    """);
            }

            // First open triggers backup + migration.
            long backupSizeBefore;
            DateTime backupWriteBefore;
            await using (var store = new LocalDbStore(dbPath))
            {
                await store.InitializeAsync();

                Assert.True(File.Exists(backupPath));
                backupSizeBefore = new FileInfo(backupPath).Length;
                backupWriteBefore = File.GetLastWriteTimeUtc(backupPath);

                // Backup must still be the original v0 DB.
                var bakCsb = new SqliteConnectionStringBuilder { DataSource = backupPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false };
                await using (var bakConn = new SqliteConnection(bakCsb.ToString()))
                {
                    await bakConn.OpenAsync();
                    Assert.Equal(0L, await QueryLongAsync(bakConn, "PRAGMA user_version;"));
                    Assert.Equal(2L, await QueryLongAsync(bakConn, "SELECT COUNT(*) FROM accounts;"));
                }

                // Migrated DB must be v7 with foreign_keys ON and zero FK violations.
                Assert.Equal(7L, await store.ExecuteReadAsync((conn, _) => QueryLongAsync(conn, "PRAGMA user_version;")));
                Assert.Equal(1L, await store.ExecuteReadAsync((conn, _) => QueryLongAsync(conn, "PRAGMA foreign_keys;")));
                int fkErrors = await store.ExecuteReadAsync(async (conn, ct) =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "PRAGMA foreign_key_check;";
                    using var r = await cmd.ExecuteReaderAsync(ct);
                    int count = 0;
                    while (await r.ReadAsync(ct)) count++;
                    return count;
                });
                Assert.Equal(0, fkErrors);

                // Accounts
                var acc1 = await store.GetAccountAsync("acc-1");
                Assert.NotNull(acc1);
                Assert.Equal("maya@fastmail.com", acc1.DisplayName);
                Assert.Equal("maya@fastmail.com", acc1.Username);
                Assert.True(acc1.Enabled);
                Assert.Equal(T0, acc1.CreatedAt);
                Assert.Equal(T0, acc1.LastSyncedAt);
                Assert.True(acc1.SupportsJmap);
                Assert.True(acc1.SupportsCalDav);
                Assert.True(acc1.SupportsCardDav);
                Assert.Equal("https://caldav.fastmail.com", acc1.CalDavUrl);
                Assert.Equal("https://carddav.fastmail.com", acc1.CardDavUrl);

                var acc2 = await store.GetAccountAsync("acc-2");
                Assert.NotNull(acc2);
                Assert.False(acc2.Enabled);
                Assert.Null(acc2.LastSyncedAt);
                Assert.Equal("auth expired", acc2.LastError);
                Assert.False(acc2.SupportsJmap);
                Assert.False(acc2.SupportsCalDav);
                Assert.False(acc2.SupportsCardDav);

                // Identities
                var ids = await store.GetIdentitiesAsync("acc-1");
                _ = Assert.Single(ids);
                Assert.Equal("maya@fastmail.com", ids[0].Name);
                Assert.Equal("<p>Maya</p>", ids[0].Signature);
                Assert.True(ids[0].MaySend);

                // Mailboxes
                var mbs = await store.GetMailboxesAsync("acc-1");
                Assert.Equal(2, mbs.Count);
                var workMb = mbs.Single(m => m.Id == "mb-work");
                Assert.Equal("rmb-1", workMb.ParentId);
                Assert.True(workMb.IsSubscribed);

                // Threads
                var thr1 = await store.GetThreadAsync("thr-1");
                Assert.NotNull(thr1);
                Assert.Equal(["inbox", "work"], thr1.Labels);
                var thr2 = await store.GetThreadAsync("thr-2");
                Assert.NotNull(thr2);
                Assert.Equal("", thr2.Subject);
                Assert.Equal(["inbox"], thr2.Labels);

                // Messages + camelCase attachments_json
                var msg1 = await store.GetMessageAsync("msg-1");
                Assert.NotNull(msg1);
                Assert.True(msg1.HasListUnsubscribe);
                Assert.Equal(["inbox", "work"], msg1.Labels);
                Assert.Equal(2, msg1.Attachments.Count);
                Assert.Contains(msg1.Attachments, a => a.Id == "att-1" && a.Filename == "forecast.xlsx" && a.SizeBytes == 4096 && !a.IsInline);
                Assert.Contains(msg1.Attachments, a => a.Id == "att-2" && a.IsInline);

                string? rawAttJson = await store.ExecuteReadAsync((conn, _) =>
                    QueryStringAsync(conn, "SELECT attachments_json FROM messages WHERE id = 'msg-1';"));
                Assert.NotNull(rawAttJson);
                Assert.Contains("\"mimeType\"", rawAttJson);
                Assert.Contains("\"sizeBytes\"", rawAttJson);
                Assert.Contains("\"isInline\"", rawAttJson);

                var msg2 = await store.GetMessageAsync("msg-2");
                Assert.NotNull(msg2);
                Assert.False(msg2.HasListUnsubscribe);
                Assert.Equal("", msg2.Subject);
                Assert.Equal("", msg2.From.Name);

                // Drafts
                var drafts = await store.ListDraftsAsync("acc-1");
                _ = Assert.Single(drafts);
                Assert.Equal("rthr-1", drafts[0].ThreadId);
                Assert.Equal("", drafts[0].Subject);
                Assert.Null(drafts[0].ScheduledSendAt);

                // Outbox ops
                var ops = await store.GetPendingOutboxOpsAsync();
                _ = Assert.Single(ops);
                Assert.Equal("archive", ops[0].Kind);
                Assert.Equal("{}", ops[0].PayloadJson);
                Assert.Equal("temporary timeout", ops[0].LastError);
                Assert.Null(ops[0].NextAttemptAt);

                // Sync cursors
                Assert.Equal("state-42", await store.GetSyncCursorAsync("acc-1", "mail"));
                Assert.Equal("", await store.GetSyncCursorAsync("acc-2", "mail"));

                // Settings
                Assert.Equal("light", await store.GetSettingAsync("theme_mode"));
                Assert.Equal("", await store.GetSettingAsync("nullable_setting"));

                // Calendars & events
                var cals = await store.GetCalendarsAsync("acc-1");
                Assert.Equal(2, cals.Count);
                Assert.True(cals.Single(c => c.Id == "cal-1").IsVisible);
                Assert.False(cals.Single(c => c.Id == "cal-2").IsVisible);
                Assert.True(cals.Single(c => c.Id == "cal-2").IsReadOnly);

                var events = await store.GetCalendarEventsAsync(
                    DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000),
                    DateTimeOffset.FromUnixTimeMilliseconds(1_700_200_000_000));
                Assert.Equal(2, events.Count);
                var ev1 = events.Single(e => e.Id == "ev-1");
                Assert.Equal(["a@example.com", "b@example.com"], ev1.AttendeeEmails);
                Assert.False(ev1.IsAllDay);
                var ev2 = events.Single(e => e.Id == "ev-2");
                Assert.Equal(["team@example.com", "A@example.com"], ev2.AttendeeEmails);
                Assert.True(ev2.IsAllDay);

                // Address books & contacts
                var books = await store.GetAddressBooksAsync("acc-1");
                Assert.Equal(2, books.Count);
                Assert.True(books.Single(b => b.Id == "ab-2").IsReadOnly);

                var contacts = await store.GetContactsAsync();
                Assert.Equal(3, contacts.Count);
                Assert.Equal(["dana@example.com", "dana.work@example.com"], contacts.Single(c => c.Id == "c-1").Emails);
                var c2 = contacts.Single(c => c.Id == "c-2");
                Assert.Equal("fallback@example.com", c2.DisplayName);
                Assert.Equal(["fallback@example.com"], c2.Emails);
                Assert.Equal(["sam@example.com"], contacts.Single(c => c.Id == "c-3").Emails);

                // Scam assessments (ai_verdict plain text must NOT leak into ai_verdict_json)
                var sa1 = await store.GetScamAssessmentAsync("msg-1");
                Assert.NotNull(sa1);
                Assert.Equal(75, sa1.LocalScore);
                Assert.Equal(["suspicious_link"], sa1.LocalFlags);
                Assert.Null(sa1.AiVerdict);
                Assert.Equal("safe", sa1.UserVerdict);
                Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_006_000), sa1.UserVerdictAt);
                Assert.Null(sa1.DomainIntel);

                var sa2 = await store.GetScamAssessmentAsync("msg-2");
                Assert.NotNull(sa2);
                Assert.Null(sa2.AiVerdict);
                Assert.Null(sa2.UserVerdict);
                Assert.Null(sa2.UserVerdictAt);

                // Domain intel, blocklist, trusted senders, remote image allowlist
                var intel = await store.GetDomainIntelAsync("company.test");
                Assert.NotNull(intel);
                Assert.Equal(1200, intel.AgeDays);
                Assert.Equal("fastmail", intel.EspHint);

                var blocked = await store.GetBlockedEntriesAsync();
                Assert.Equal(2, blocked.Count);
                Assert.Null(blocked.Single(b => b.Value == "phish.test").RemoteRuleId);
                Assert.Equal("rule-99", blocked.Single(b => b.Value == "bad@phish.test").RemoteRuleId);

                _ = Assert.Single(await store.GetTrustedSendersAsync());
                _ = Assert.Single(await store.GetRemoteImageAllowlistAsync());

                // FTS5 search works on migrated messages.
                var ftsHits = await store.ExecuteReadAsync(async (conn, ct) =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "SELECT message_id FROM messages_fts WHERE messages_fts MATCH @q;";
                    _ = cmd.Parameters.AddWithValue("@q", LocalDbStore.BuildFtsPrefixQuery("zephyr forecast"));
                    using var r = await cmd.ExecuteReaderAsync(ct);
                    var list = new List<string>();
                    while (await r.ReadAsync(ct)) list.Add(r.GetString(0));
                    return list;
                });
                Assert.Equal(["msg-1"], ftsHits);

                // Subsequent canonical writes must succeed without NOT NULL errors.
                await store.UpsertIdentityAsync(new IdentityRecord("id-2", "acc-1", "alias@fastmail.com", "Alias", null, "Sig", false));
                await store.UpsertMailboxesAsync([new MailboxRecord("mb-archive", "acc-1", "Archive", null, "archive", 0, 0)]);
                await store.UpsertMessagesAsync([
                    new MessageRecord(
                        "msg-3", "acc-1", "thr-3",
                        new EmailAddress("Carol", "carol@example.com"),
                        [new EmailAddress("Maya", "maya@fastmail.com")],
                        [], "New post-migration", "snip", "post migration body text",
                        T0.AddHours(1), false, false, false, "", ["inbox"], [], [])
                ]);
                await store.UpsertDraftAsync(new DraftRecord(
                    "drf-2", "acc-1", "id-1", null, "thr-3",
                    [new EmailAddress("Carol", "carol@example.com")], [], [],
                    "Re: New", "Body", null, [], T0.AddHours(2)));
                await store.EnqueueOutboxOpAsync(new OutboxOpRecord(
                    "op-2", "acc-1", "send", "{}", "pending", 0, null, T0, T0));
                await store.UpsertCalendarAsync(new CalendarRecord("cal-3", "acc-1", "Work", "#112233", false, false));
                await store.UpsertCalendarEventsAsync([new CalendarEventRecord("ev-3", "cal-3", "Standup", T0, T0.AddMinutes(30), [])]);
                await store.UpsertAddressBookAsync(new AddressBookRecord("ab-3", "acc-1", "Team", false, false));
                await store.UpsertContactsAsync("ab-3", [new ContactRecord("c-4", "Pat", ["pat@example.com"], ["eng"])]);
                await store.AddSpecRevisionAsync(new SpecRevisionRecord("rev-1", "name: test\n", "abc123", "user", "init", T0, IsActive: true));
            }

            // Re-opening a second time is idempotent and leaves backup untouched.
            await using var reopened = new LocalDbStore(dbPath);
            await reopened.InitializeAsync();
            Assert.Equal(7L, await reopened.ExecuteReadAsync((conn, _) => QueryLongAsync(conn, "PRAGMA user_version;")));
            Assert.Equal(backupSizeBefore, new FileInfo(backupPath).Length);
            Assert.Equal(backupWriteBefore, File.GetLastWriteTimeUtc(backupPath));
            Assert.Equal(2, (await reopened.GetAccountsAsync()).Count);
            Assert.Equal(3, (await reopened.GetMessagesByThreadAsync("thr-1")).Count + (await reopened.GetMessagesByThreadAsync("thr-2")).Count + (await reopened.GetMessagesByThreadAsync("thr-3")).Count);
            _ = Assert.Single(await reopened.ListSpecRevisionsAsync());
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task LegacyV0PartialSchema_WithoutOptionalTablesOrColumns_MigratesCleanly()
    {
        await using var store = new LocalDbStore(":memory:");
        await store.InitializeAsync();

        // Test null display_name fallback in ReadAccount as well.
        string dir = CreateTempDir();
        string dbPath = Path.Combine(dir, "partial-v0.db");
        try
        {
            var csb = new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false };
            await using (var raw = new SqliteConnection(csb.ToString()))
            {
                await raw.OpenAsync();
                await ExecAsync(raw, """
                    CREATE TABLE accounts (
                        id TEXT PRIMARY KEY,
                        email TEXT NOT NULL,
                        provider TEXT NOT NULL,
                        last_sync_at INTEGER
                    );
                    INSERT INTO accounts(id, email, provider, last_sync_at)
                    VALUES ('acc-p', 'partial@example.com', 'fastmail', NULL);

                    CREATE TABLE messages (
                        id TEXT PRIMARY KEY,
                        account_id TEXT NOT NULL,
                        thread_id TEXT NOT NULL,
                        remote_id TEXT NOT NULL,
                        subject TEXT
                    );
                    INSERT INTO messages(id, account_id, thread_id, remote_id, subject)
                    VALUES ('m-p', 'acc-p', 't-p', 'rm-p', 'Hello');
                    """);
            }

            await using var migrated = new LocalDbStore(dbPath);
            await migrated.InitializeAsync();

            var acc = await migrated.GetAccountAsync("acc-p");
            Assert.NotNull(acc);
            Assert.Equal("partial@example.com", acc.DisplayName);
            Assert.True(acc.SupportsJmap);
            Assert.True(acc.SupportsCalDav);
            Assert.True(acc.SupportsCardDav);

            var msg = await migrated.GetMessageAsync("m-p");
            Assert.NotNull(msg);
            Assert.Equal("Hello", msg.Subject);
            Assert.Empty(msg.Attachments);
            Assert.Empty(msg.Labels);

            var validJson = JsonDocument.Parse(await migrated.ExecuteReadAsync((conn, _) =>
                QueryStringAsync(conn, "SELECT attachments_json FROM messages WHERE id = 'm-p';")) ?? "[]");
            validJson.Dispose();
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task LegacyV0Schema_WithPreExistingUserVersion2_StillBacksUpAndMigratesCleanly()
    {
        string dir = CreateTempDir();
        string dbPath = Path.Combine(dir, "legacy-uv2.db");
        string backupPath = $"{dbPath}.pre-migration-v0.bak";
        try
        {
            var csb = new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false };
            await using (var raw = new SqliteConnection(csb.ToString()))
            {
                await raw.OpenAsync();
                await ExecAsync(raw, """
                    CREATE TABLE accounts (
                        id TEXT PRIMARY KEY,
                        provider TEXT NOT NULL,
                        display_name TEXT,
                        email TEXT NOT NULL,
                        server_url TEXT,
                        last_sync_at INTEGER NOT NULL DEFAULT 0
                    );
                    INSERT INTO accounts(id, provider, display_name, email, server_url, last_sync_at)
                    VALUES ('acc-uv2', 'fastmail_jmap', 'Alice', 'alice@example.com', 'https://api.fastmail.com/jmap/session', 1700000000000);

                    CREATE TABLE threads (
                        id TEXT PRIMARY KEY,
                        account_id TEXT NOT NULL,
                        remote_thread_id TEXT NOT NULL,
                        subject TEXT,
                        snippet TEXT,
                        last_message_at INTEGER NOT NULL DEFAULT 0,
                        message_count INTEGER NOT NULL DEFAULT 0,
                        unread_count INTEGER NOT NULL DEFAULT 0,
                        is_starred INTEGER NOT NULL DEFAULT 0,
                        has_attachments INTEGER NOT NULL DEFAULT 0
                    );
                    INSERT INTO threads(id, account_id, remote_thread_id, subject, snippet, last_message_at, message_count, unread_count)
                    VALUES ('t-html', 'acc-uv2', 'rt-html', 'HTML Only', 'Preview', 1700000000000, 1, 1);

                    CREATE TABLE messages (
                        id TEXT PRIMARY KEY,
                        account_id TEXT NOT NULL,
                        thread_id TEXT NOT NULL,
                        remote_id TEXT NOT NULL,
                        remote_thread_id TEXT NOT NULL,
                        from_name TEXT,
                        from_email TEXT,
                        subject TEXT,
                        snippet TEXT,
                        body_text TEXT,
                        body_html TEXT,
                        date_ms INTEGER NOT NULL DEFAULT 0
                    );
                    INSERT INTO messages(id, account_id, thread_id, remote_id, remote_thread_id, from_name, from_email, subject, snippet, body_text, body_html, date_ms)
                    VALUES ('m-html', 'acc-uv2', 't-html', 'rm-html', 'rt-html', 'Bob', 'bob@example.com', 'HTML Only', 'Preview', '', '<p>HTML body</p>', 1700000000000);

                    CREATE TABLE domain_intel_cache (
                        domain TEXT PRIMARY KEY,
                        age_days INTEGER NOT NULL DEFAULT -1,
                        registrar TEXT,
                        has_mx_record INTEGER NOT NULL DEFAULT 0,
                        has_web_record INTEGER NOT NULL DEFAULT 0,
                        esp_hint TEXT,
                        checked_at INTEGER NOT NULL DEFAULT 0
                    );
                    INSERT INTO domain_intel_cache(domain, age_days, registrar, has_mx_record, has_web_record, esp_hint, checked_at)
                    VALUES ('example.com', 365, 'TestReg', 1, 1, 'none', 1699999999000);

                    PRAGMA user_version = 2;
                    """);
            }

            await using (var store = new LocalDbStore(dbPath))
            {
                await store.InitializeAsync();

                Assert.True(File.Exists(backupPath));

                long userVersion = await store.ExecuteReadAsync((conn, _) => QueryLongAsync(conn, "PRAGMA user_version;"));
                Assert.Equal(7L, userVersion);

                long migrationCount = await store.ExecuteReadAsync((conn, _) =>
                    QueryLongAsync(conn, "SELECT COUNT(*) FROM schema_migrations WHERE version = 7;"));
                Assert.Equal(1L, migrationCount);

                // spec_revisions table exists and is queryable.
                Assert.Empty(await store.ListSpecRevisionsAsync());

                // HTML-only message preserved body_html in BodyText.
                var msg = await store.GetMessageAsync("m-html");
                Assert.NotNull(msg);
                Assert.Equal("<p>HTML body</p>", msg.BodyText);

                // domain_intel_cache.checked_at carried over to domain_intel.updated_at.
                long domainUpdatedAt = await store.ExecuteReadAsync((conn, _) =>
                    QueryLongAsync(conn, "SELECT updated_at FROM domain_intel WHERE domain = 'example.com';"));
                Assert.Equal(1699999999000L, domainUpdatedAt);
            }

            // Re-opening a second time is idempotent and succeeds cleanly.
            await using var reopened = new LocalDbStore(dbPath);
            await reopened.InitializeAsync();
            Assert.Equal(1L, await reopened.ExecuteReadAsync((conn, _) =>
                QueryLongAsync(conn, "SELECT COUNT(*) FROM schema_migrations WHERE version = 7;")));
            Assert.Empty(await reopened.ListSpecRevisionsAsync());
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task SchemaV2ToV3_AddsBodyHtmlColumn_AndBackfillsFromPreMigrationV0Backup()
    {
        string dir = CreateTempDir();
        string dbPath = Path.Combine(dir, "mailien.db");
        string backupPath = $"{dbPath}.pre-migration-v0.bak";
        try
        {
            // Seed a legacy v0 backup DB containing body_html.
            await using (var bak = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = backupPath, Pooling = false }.ToString()))
            {
                await bak.OpenAsync();
                await ExecAsync(bak, """
                    CREATE TABLE messages (
                        id TEXT PRIMARY KEY,
                        body_html TEXT
                    );
                    INSERT INTO messages(id, body_html) VALUES
                        ('m-rich', '<h1>Hello</h1><p>Rich HTML</p>'),
                        ('m-plain', '');
                    """);
            }

            // Seed a canonical v2 DB without body_html column.
            await using (var v2Store = new LocalDbStore(dbPath))
            {
                await v2Store.InitializeAsync();
            }

            await using (var raw = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
            {
                await raw.OpenAsync();
                await ExecAsync(raw, """
                    INSERT INTO accounts(id, email, display_name, provider, enabled, created_at, updated_at)
                    VALUES ('acc-1', 'maya@example.com', 'Maya', 'fastmail_jmap', 1, 1700000000000, 1700000000000);
                    INSERT INTO threads(id, account_id, subject, snippet, message_count, unread_count, is_starred, has_attachments, last_message_at, labels_json)
                    VALUES ('thr-1', 'acc-1', 'Rich', 'Hello', 2, 0, 0, 0, 1700000000000, '["inbox"]');
                    INSERT INTO messages(id, account_id, thread_id, from_name, from_email, subject, snippet, body_text, date_ms)
                    VALUES
                        ('m-rich', 'acc-1', 'thr-1', 'Alice', 'alice@example.com', 'Rich', 'Hello', 'Hello Rich HTML', 1700000000000),
                        ('m-plain', 'acc-1', 'thr-1', 'Bob', 'bob@example.com', 'Plain', 'Hi', 'Plain only', 1700000001000);
                    UPDATE messages SET body_html = NULL;
                    DELETE FROM schema_migrations WHERE version >= 3;
                    INSERT OR REPLACE INTO schema_migrations(version, description, applied_at) VALUES (2, 'Canonical v2', 1700000000000);
                    PRAGMA user_version = 2;
                    """);
            }

            await using var store = new LocalDbStore(dbPath);
            await store.InitializeAsync();
            Assert.Equal(7L, await store.ExecuteReadAsync((conn, _) => QueryLongAsync(conn, "PRAGMA user_version;")));

            var rich = await store.GetMessageAsync("m-rich");
            Assert.NotNull(rich);
            Assert.Equal("<h1>Hello</h1><p>Rich HTML</p>", rich.BodyHtml);

            var plain = await store.GetMessageAsync("m-plain");
            Assert.NotNull(plain);
            Assert.Null(plain.BodyHtml);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task LegacyV0MigratedToV2_WithLeftoverLegacyTables_UpgradesToV3ViaCanonicalPathAndBackfillsBodyHtml()
    {
        string dir = CreateTempDir();
        string dbPath = Path.Combine(dir, "mailien.db");
        string backupPath = $"{dbPath}.pre-migration-v0.bak";
        try
        {
            await using (var bak = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = backupPath, Pooling = false }.ToString()))
            {
                await bak.OpenAsync();
                await ExecAsync(bak, """
                    CREATE TABLE messages (
                        id TEXT PRIMARY KEY,
                        body_html TEXT
                    );
                    INSERT INTO messages(id, body_html) VALUES
                        ('m-html-1', '<h1>Newsletter</h1><p>Body</p>');
                    """);
            }

            await using (var seed = new LocalDbStore(dbPath))
            {
                await seed.InitializeAsync();
                await seed.UpsertAccountAsync(new AccountRecord(
                    "acc-1", "maya@example.com", "Maya", "fastmail_jmap",
                    "https://api.fastmail.com/jmap/session", "maya@example.com",
                    true, T0, T0, SupportsJmap: true));
                await seed.UpsertMessagesAsync([
                    new MessageRecord(
                        "m-html-1", "acc-1", "thr-1",
                        new EmailAddress("News", "news@example.com"),
                        [new EmailAddress("Maya", "maya@example.com")],
                        [], "Newsletter", "Preview", "Plain fallback",
                        T0, false, false, false, "", ["inbox"], [], [], BodyHtml: null)
                ]);
                await seed.UpsertCalendarAsync(new CalendarRecord("cal-1", "acc-1", "Work", "#112233", true, false));
                await seed.UpsertCalendarEventsAsync([
                    new CalendarEventRecord("ev-canonical", "cal-1", "Post-v2 canonical event", T0, T0.AddHours(1), [])
                ]);
            }

            // Simulate a v0 DB previously migrated to canonical v2 that still has leftover legacy tables.
            await using (var raw = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
            {
                await raw.OpenAsync();
                await ExecAsync(raw, """
                    CREATE TABLE calendar_events (
                        id TEXT PRIMARY KEY,
                        calendar_id TEXT NOT NULL,
                        title TEXT NOT NULL,
                        start_ms INTEGER NOT NULL,
                        end_ms INTEGER NOT NULL
                    );
                    INSERT INTO calendar_events(id, calendar_id, title, start_ms, end_ms)
                    VALUES ('ev-stale-v0', 'cal-1', 'Stale v0 event', 1600000000000, 1600000003600);

                    CREATE TABLE domain_intel_cache (
                        domain TEXT PRIMARY KEY,
                        age_days INTEGER NOT NULL DEFAULT -1
                    );
                    CREATE TABLE sync_state (
                        account_id TEXT NOT NULL,
                        scope TEXT NOT NULL,
                        cursor TEXT
                    );

                    DELETE FROM schema_migrations WHERE version >= 3;
                    INSERT OR REPLACE INTO schema_migrations(version, description, applied_at)
                    VALUES (2, 'Migrate legacy v0 schema to canonical v2', 1700000000000);
                    PRAGMA user_version = 2;
                    """);
            }

            await using var store = new LocalDbStore(dbPath);
            await store.InitializeAsync();
            Assert.Equal(7L, await store.ExecuteReadAsync((conn, _) => QueryLongAsync(conn, "PRAGMA user_version;")));

            string? v7Desc = await store.ExecuteReadAsync((conn, _) =>
                QueryStringAsync(conn, "SELECT description FROM schema_migrations WHERE version = 7;"));
            Assert.Equal("Upgrade canonical schema to v7", v7Desc);

            var msg = await store.GetMessageAsync("m-html-1");
            Assert.NotNull(msg);
            Assert.Equal("<h1>Newsletter</h1><p>Body</p>", msg.BodyHtml);

            string? evTitle = await store.ExecuteReadAsync((conn, _) =>
                QueryStringAsync(conn, "SELECT title FROM events WHERE id = 'ev-canonical';"));
            Assert.Equal("Post-v2 canonical event", evTitle);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task SchemaV3ToV4_BackfillsEventMetadata_ReturnsRecurringEvents_AndReconcilesLegacyCalendarIds()
    {
        string dir = CreateTempDir();
        string dbPath = Path.Combine(dir, "mailien.db");
        try
        {
            await using (var seed = new LocalDbStore(dbPath))
            {
                await seed.InitializeAsync();
                await seed.UpsertAccountAsync(new AccountRecord(
                    "gm_1", "rob@gmail.com", "Rob", "gmail_oauth", null, "rob@gmail.com", true, T0, T0));
                await seed.UpsertCalendarAsync(new CalendarRecord("cal_dup", "gm_1", "School", "#fbe983", false, true, IsVisible: true));
                await seed.UpsertCalendarAsync(new CalendarRecord("gm_1::cal::cal_dup", "gm_1", "School", "#fbe983", false, true, IsVisible: false));
                await seed.UpsertCalendarAsync(new CalendarRecord("gm_1::cal::cal_only_legacy", "gm_1", "Legacy Only", "#14a434", true, false, IsVisible: true));
                await seed.UpsertCalendarEventsAsync([
                    new CalendarEventRecord("ev_dup_canonical", "cal_dup", "School Event", T0, T0.AddHours(1), []),
                    new CalendarEventRecord("ev_dup_legacy", "gm_1::cal::cal_dup", "School Event", T0, T0.AddHours(1), []),
                    new CalendarEventRecord("ev_recurring", "gm_1::cal::cal_only_legacy", "Weekly Standup", new DateTimeOffset(2024, 1, 2, 10, 0, 0, TimeSpan.Zero), new DateTimeOffset(2024, 1, 2, 11, 0, 0, TimeSpan.Zero), [])
                ]);
            }

            await using (var raw = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
            {
                await raw.OpenAsync();
                await ExecAsync(raw, """
                    CREATE TABLE calendar_events (
                        id TEXT PRIMARY KEY,
                        calendar_id TEXT NOT NULL,
                        title TEXT NOT NULL,
                        start_ms INTEGER NOT NULL,
                        end_ms INTEGER NOT NULL,
                        location TEXT,
                        description TEXT,
                        rrule TEXT
                    );
                    INSERT INTO calendar_events(id, calendar_id, title, start_ms, end_ms, location, description, rrule)
                    VALUES ('ev_recurring', 'gm_1::cal::cal_only_legacy', 'Weekly Standup', 1704189600000, 1704193200000, 'Room 101', 'Weekly sync', 'FREQ=WEEKLY');
                    DELETE FROM schema_migrations WHERE version >= 4;
                    INSERT OR REPLACE INTO schema_migrations(version, description, applied_at) VALUES (3, 'Canonical v3', 1700000000000);
                    PRAGMA user_version = 3;
                    """);
            }

            await using var store = new LocalDbStore(dbPath);
            await store.InitializeAsync();
            Assert.Equal(7L, await store.ExecuteReadAsync((conn, _) => QueryLongAsync(conn, "PRAGMA user_version;")));

            var calendars = await store.GetCalendarsAsync("gm_1");
            Assert.Equal(2, calendars.Count);

            // Duplicate legacy calendar removed while preserving hidden IsVisible = false on canonical ID.
            var dupCal = Assert.Single(calendars, c => c.Id == "cal_dup");
            Assert.False(dupCal.IsVisible);

            // Legacy-only calendar migrated cleanly to canonical ID and carried its events over.
            var movedCal = Assert.Single(calendars, c => c.Id == "cal_only_legacy");
            Assert.True(movedCal.IsVisible);

            // Recurring event from 2024 is returned when querying 2026 because rrule was backfilled.
            var events2026 = await store.GetCalendarEventsAsync(
                new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero),
                new DateTimeOffset(2026, 12, 31, 0, 0, 0, TimeSpan.Zero),
                "cal_only_legacy");
            var rec = Assert.Single(events2026);
            Assert.Equal("ev_recurring", rec.Id);
            Assert.Equal("Room 101", rec.Location);
            Assert.Equal("Weekly sync", rec.Description);
            Assert.Equal("FREQ=WEEKLY", rec.RRule);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task SchemaV4ToV5_ResetsUnscopedSyncedCalendarEventsAndCursor_WhilePreservingLocalEventsAndVisibility()
    {
        string dir = CreateTempDir();
        string dbPath = Path.Combine(dir, "mailien-v4.db");
        try
        {
            await using (var seed = new LocalDbStore(dbPath))
            {
                await seed.InitializeAsync();
                await seed.UpsertAccountAsync(new AccountRecord(
                    "gm_1", "rob@gmail.com", "Rob", "gmail_oauth", null, "rob@gmail.com", true, T0, T0));
                await seed.UpsertAccountAsync(new AccountRecord(
                    "local_1", "local@example.com", "Local", "demo", null, "local@example.com", true, T0, T0));

                await seed.UpsertCalendarAsync(new CalendarRecord("rob@gmail.com", "gm_1", "rob@gmail.com", "#92e1c0", true, false, IsVisible: true));
                await seed.UpsertCalendarAsync(new CalendarRecord("danielle@gmail.com", "gm_1", "danielle@gmail.com", "#cd74e6", false, false, IsVisible: true));
                await seed.UpsertCalendarAsync(new CalendarRecord("school_cal", "gm_1", "School", "#fbe983", false, true, IsVisible: false));
                await seed.UpsertCalendarAsync(new CalendarRecord("local_cal", "local_1", "Local Cal", "#112233", true, false, IsVisible: true));

                await seed.SetSyncCursorAsync("gm_1", "calendar", /*lang=json,strict*/ """{"v":1,"tokens":{"rob@gmail.com":"tok-r"}}""");
                await seed.SetSyncCursorAsync("gm_1", "mail", "mail-hist-1");

                await seed.UpsertCalendarEventsAsync([
                    new CalendarEventRecord("c4pm_raw", "danielle@gmail.com", "Rob / Dr. Cirillo", T0, T0.AddHours(1), []),
                    new CalendarEventRecord("gm_1::cal::rob@gmail.com::ev::old", "rob@gmail.com", "Legacy Prefixed", T0, T0.AddHours(1), []),
                    new CalendarEventRecord("rob@gmail.com::ev::already", "rob@gmail.com", "Scoped Keep", T0, T0.AddHours(1), []),
                    new CalendarEventRecord("school_cal::ev::keep", "school_cal", "School Scoped Keep", T0, T0.AddHours(1), []),
                    new CalendarEventRecord("schoolXcal::ev::drop", "school_cal", "Wildcard Mismatch", T0, T0.AddHours(1), []),
                    new CalendarEventRecord("ev-local-1", "rob@gmail.com", "Local User Event", T0, T0.AddHours(1), []),
                    new CalendarEventRecord("raw-local-1", "local_cal", "Unsynced Account Event", T0, T0.AddHours(1), [])
                ]);
            }

            await using (var raw = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
            {
                await raw.OpenAsync();
                await ExecAsync(raw, """
                    DELETE FROM schema_migrations WHERE version >= 5;
                    INSERT OR REPLACE INTO schema_migrations(version, description, applied_at) VALUES (4, 'Canonical v4', 1700000000000);
                    PRAGMA user_version = 4;
                    """);
            }

            await using var store = new LocalDbStore(dbPath);
            await store.InitializeAsync();
            Assert.Equal(7L, await store.ExecuteReadAsync((conn, _) => QueryLongAsync(conn, "PRAGMA user_version;")));

            Assert.Null(await store.GetSyncCursorAsync("gm_1", "calendar"));
            Assert.Equal("mail-hist-1", await store.GetSyncCursorAsync("gm_1", "mail"));

            var cals = await store.GetCalendarsAsync("gm_1");
            Assert.False(Assert.Single(cals, c => c.Id == "school_cal").IsVisible);

            var remaining = await store.GetCalendarEventsAsync(T0.AddDays(-1), T0.AddDays(1));
            var ids = remaining.Select(e => e.Id).OrderBy(id => id, StringComparer.Ordinal).ToList();
            Assert.Equal(
                ["ev-local-1", "raw-local-1", "rob@gmail.com::ev::already", "school_cal::ev::keep"],
                ids);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task CanonicalV5_UpgradesToV6_AlignsFtsRowIdsWithMessages()
    {
        string dir = CreateTempDir();
        string dbPath = Path.Combine(dir, "mailien-v5.db");
        try
        {
            await using (var seed = new LocalDbStore(dbPath))
            {
                await seed.InitializeAsync();
                await seed.UpsertAccountAsync(new AccountRecord(
                    "acc-1", "alice@example.com", "Alice", "fastmail",
                    null, "alice@example.com", true, T0, T0));
                await seed.UpsertMessagesAsync([
                    new MessageRecord(
                        "m1", "acc-1", "t1",
                        new EmailAddress("Bob", "bob@example.com"), [], [],
                        "Quarterly Plan", "Q1 roadmap", "Alpha roadmap details",
                        T0, false, false, false, "", ["inbox"], [], []),
                    new MessageRecord(
                        "m2", "acc-1", "t2",
                        new EmailAddress("Carol", "carol@example.com"), [], [],
                        "Lunch", "Tacos", "Meet at noon for tacos",
                        T0.AddMinutes(5), false, false, false, "", ["inbox"], [], [])
                ]);
            }

            // Simulate canonical v5 DB with misaligned messages_fts.rowid values.
            await using (var raw = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
            {
                await raw.OpenAsync();
                await ExecAsync(raw, """
                    DELETE FROM messages_fts;
                    INSERT INTO messages_fts(rowid, message_id, thread_id, subject, from_text, snippet, body_text)
                    SELECT rowid + 500, id, thread_id, subject, trim(from_name || ' ' || from_email), snippet, body_text
                    FROM messages;
                    DELETE FROM schema_migrations WHERE version >= 6;
                    INSERT OR REPLACE INTO schema_migrations(version, description, applied_at) VALUES (5, 'Canonical v5', 1700000000000);
                    PRAGMA user_version = 5;
                    """);
            }

            await using var store = new LocalDbStore(dbPath);
            await store.InitializeAsync();

            Assert.Equal(7L, await store.ExecuteReadAsync((conn, _) => QueryLongAsync(conn, "PRAGMA user_version;")));
            Assert.Equal(1L, await store.ExecuteReadAsync((conn, _) =>
                QueryLongAsync(conn, "SELECT COUNT(*) FROM schema_migrations WHERE version = 7;")));

            long misaligned = await store.ExecuteReadAsync((conn, _) =>
                QueryLongAsync(conn, """
                    SELECT COUNT(*)
                    FROM messages m
                    LEFT JOIN messages_fts f ON f.rowid = m.rowid AND f.message_id = m.id
                    WHERE f.message_id IS NULL;
                    """));
            Assert.Equal(0L, misaligned);

            long matchCount = await store.ExecuteReadAsync((conn, _) =>
                QueryLongAsync(conn, "SELECT COUNT(*) FROM messages_fts WHERE messages_fts MATCH '\"roadmap\"*';"));
            Assert.Equal(1L, matchCount);

            await store.DeleteMessageAsync("m1");
            long remainingFts = await store.ExecuteReadAsync((conn, _) =>
                QueryLongAsync(conn, "SELECT COUNT(*) FROM messages_fts;"));
            Assert.Equal(1L, remainingFts);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    [Fact]
    public async Task MigrateAsync_UpgradesCanonicalV6ToV7_AddsCustomPackSyncColumns()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"mailien-mig-v6v7-{Guid.NewGuid():N}");
        _ = Directory.CreateDirectory(dir);
        string dbPath = Path.Combine(dir, "mailien.db");

        try
        {
            await using (var raw = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
            {
                await raw.OpenAsync();
                await ExecAsync(raw, """
                    CREATE TABLE schema_migrations (
                        version INTEGER PRIMARY KEY,
                        description TEXT NOT NULL,
                        applied_at INTEGER NOT NULL
                    );
                    CREATE TABLE accounts (id TEXT PRIMARY KEY);
                    CREATE TABLE installed_packs (
                        slug TEXT PRIMARY KEY,
                        version TEXT NOT NULL,
                        sha256 TEXT NOT NULL,
                        enabled INTEGER NOT NULL DEFAULT 1,
                        updated_at INTEGER NOT NULL
                    );
                    INSERT INTO installed_packs(slug, version, sha256, enabled, updated_at)
                    VALUES ('dev-triage', '1.0.0', 'abc123', 1, 1700000000000);
                    INSERT INTO schema_migrations(version, description, applied_at)
                    VALUES (6, 'Canonical v6', 1700000000000);
                    PRAGMA user_version = 6;
                    """);
            }

            await using var store = new LocalDbStore(dbPath);
            await store.InitializeAsync();

            Assert.Equal(7L, await store.ExecuteReadAsync((conn, _) => QueryLongAsync(conn, "PRAGMA user_version;")));
            Assert.Equal(1L, await store.ExecuteReadAsync((conn, _) =>
                QueryLongAsync(conn, "SELECT COUNT(*) FROM schema_migrations WHERE version = 7;")));

            var pack = Assert.Single(await store.GetInstalledPacksAsync());
            Assert.Equal("dev-triage", pack.Slug);
            Assert.Equal("1.0.0", pack.Version);
            Assert.Equal("abc123", pack.Sha256);
            Assert.True(pack.Enabled);
            Assert.Null(pack.SpecYaml);
            Assert.False(pack.IsCustom);
            Assert.False(pack.Deleted);
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }
}
