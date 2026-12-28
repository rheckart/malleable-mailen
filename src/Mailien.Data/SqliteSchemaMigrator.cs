using System.Text.Json;
using Mailien.Domain;
using Microsoft.Data.Sqlite;

namespace Mailien.Data;

static class SqliteSchemaMigrator
{
    public const int CurrentSchemaVersion = 7;

    const string CanonicalTablesSql = """
        CREATE TABLE IF NOT EXISTS schema_migrations (
            version INTEGER PRIMARY KEY,
            description TEXT NOT NULL,
            applied_at INTEGER NOT NULL
        );

        CREATE TABLE IF NOT EXISTS accounts (
            id TEXT PRIMARY KEY,
            email TEXT NOT NULL,
            display_name TEXT NOT NULL,
            provider TEXT NOT NULL,
            server_url TEXT,
            caldav_url TEXT,
            carddav_url TEXT,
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

        CREATE TABLE IF NOT EXISTS identities (
            id TEXT PRIMARY KEY,
            account_id TEXT NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
            email TEXT NOT NULL,
            name TEXT NOT NULL,
            reply_to TEXT,
            signature TEXT NOT NULL DEFAULT '',
            is_default INTEGER NOT NULL DEFAULT 0,
            may_send INTEGER NOT NULL DEFAULT 1
        );

        CREATE TABLE IF NOT EXISTS mailboxes (
            id TEXT PRIMARY KEY,
            account_id TEXT NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
            name TEXT NOT NULL,
            parent_id TEXT,
            role TEXT,
            total_count INTEGER NOT NULL DEFAULT 0,
            unread_count INTEGER NOT NULL DEFAULT 0,
            sort_order INTEGER NOT NULL DEFAULT 0,
            is_subscribed INTEGER NOT NULL DEFAULT 1
        );

        CREATE TABLE IF NOT EXISTS threads (
            id TEXT PRIMARY KEY,
            account_id TEXT NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
            subject TEXT NOT NULL DEFAULT '',
            snippet TEXT NOT NULL DEFAULT '',
            message_count INTEGER NOT NULL DEFAULT 0,
            unread_count INTEGER NOT NULL DEFAULT 0,
            is_starred INTEGER NOT NULL DEFAULT 0,
            has_attachments INTEGER NOT NULL DEFAULT 0,
            last_message_at INTEGER NOT NULL DEFAULT 0,
            labels_json TEXT NOT NULL DEFAULT '[]'
        );

        CREATE TABLE IF NOT EXISTS messages (
            id TEXT PRIMARY KEY,
            account_id TEXT NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
            thread_id TEXT NOT NULL REFERENCES threads(id) ON DELETE CASCADE,
            from_name TEXT NOT NULL DEFAULT '',
            from_email TEXT NOT NULL DEFAULT '',
            to_json TEXT NOT NULL DEFAULT '[]',
            cc_json TEXT NOT NULL DEFAULT '[]',
            subject TEXT NOT NULL DEFAULT '',
            snippet TEXT NOT NULL DEFAULT '',
            body_text TEXT NOT NULL DEFAULT '',
            body_html TEXT,
            date_ms INTEGER NOT NULL DEFAULT 0,
            is_read INTEGER NOT NULL DEFAULT 0,
            is_starred INTEGER NOT NULL DEFAULT 0,
            has_list_unsubscribe INTEGER NOT NULL DEFAULT 0,
            has_attachments INTEGER NOT NULL DEFAULT 0,
            auth_results TEXT NOT NULL DEFAULT '',
            labels_json TEXT NOT NULL DEFAULT '[]',
            attachments_json TEXT NOT NULL DEFAULT '[]',
            link_hosts_json TEXT NOT NULL DEFAULT '[]',
            local_scam_score INTEGER NOT NULL DEFAULT 0
        );

        CREATE VIRTUAL TABLE IF NOT EXISTS messages_fts USING fts5(
            message_id UNINDEXED,
            thread_id UNINDEXED,
            subject,
            from_text,
            snippet,
            body_text,
            tokenize='unicode61'
        );

        CREATE TABLE IF NOT EXISTS drafts (
            id TEXT PRIMARY KEY,
            account_id TEXT NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
            identity_id TEXT,
            reply_to_message_id TEXT,
            thread_id TEXT,
            to_json TEXT NOT NULL DEFAULT '[]',
            cc_json TEXT NOT NULL DEFAULT '[]',
            bcc_json TEXT NOT NULL DEFAULT '[]',
            subject TEXT NOT NULL DEFAULT '',
            body_text TEXT NOT NULL DEFAULT '',
            body_html TEXT,
            attachments_json TEXT NOT NULL DEFAULT '[]',
            updated_at INTEGER NOT NULL,
            scheduled_send_at INTEGER
        );

        CREATE TABLE IF NOT EXISTS outbox_ops (
            id TEXT PRIMARY KEY,
            account_id TEXT NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
            kind TEXT NOT NULL,
            payload_json TEXT NOT NULL,
            status TEXT NOT NULL,
            attempts INTEGER NOT NULL DEFAULT 0,
            last_error TEXT,
            created_at INTEGER NOT NULL,
            updated_at INTEGER NOT NULL,
            next_attempt_at INTEGER
        );

        CREATE TABLE IF NOT EXISTS calendars (
            id TEXT PRIMARY KEY,
            account_id TEXT NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
            name TEXT NOT NULL,
            color TEXT,
            is_default INTEGER NOT NULL DEFAULT 0,
            is_read_only INTEGER NOT NULL DEFAULT 0,
            is_visible INTEGER NOT NULL DEFAULT 1,
            description TEXT
        );

        CREATE TABLE IF NOT EXISTS events (
            id TEXT PRIMARY KEY,
            calendar_id TEXT NOT NULL REFERENCES calendars(id) ON DELETE CASCADE,
            title TEXT NOT NULL,
            start_ms INTEGER NOT NULL,
            end_ms INTEGER NOT NULL,
            attendee_emails_json TEXT NOT NULL DEFAULT '[]',
            is_all_day INTEGER NOT NULL DEFAULT 0,
            location TEXT,
            description TEXT,
            rrule TEXT
        );

        CREATE TABLE IF NOT EXISTS address_books (
            id TEXT PRIMARY KEY,
            account_id TEXT NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
            name TEXT NOT NULL,
            is_default INTEGER NOT NULL DEFAULT 0,
            is_read_only INTEGER NOT NULL DEFAULT 0,
            description TEXT
        );

        CREATE TABLE IF NOT EXISTS contacts (
            id TEXT PRIMARY KEY,
            address_book_id TEXT REFERENCES address_books(id) ON DELETE CASCADE,
            display_name TEXT NOT NULL DEFAULT '',
            emails_json TEXT NOT NULL DEFAULT '[]',
            groups_json TEXT NOT NULL DEFAULT '[]'
        );

        CREATE TABLE IF NOT EXISTS scam_assessments (
            message_id TEXT PRIMARY KEY,
            thread_id TEXT NOT NULL,
            account_id TEXT NOT NULL,
            local_score INTEGER NOT NULL DEFAULT 0,
            local_flags_json TEXT NOT NULL DEFAULT '[]',
            ai_verdict_json TEXT,
            user_verdict TEXT,
            checked_at INTEGER NOT NULL,
            domain_intel_json TEXT,
            user_verdict_at INTEGER
        );

        CREATE TABLE IF NOT EXISTS domain_intel (
            domain TEXT PRIMARY KEY,
            age_days INTEGER NOT NULL,
            registrar TEXT NOT NULL DEFAULT '',
            has_mx_record INTEGER NOT NULL DEFAULT 0,
            has_web_record INTEGER NOT NULL DEFAULT 0,
            esp_hint TEXT NOT NULL DEFAULT '',
            updated_at INTEGER NOT NULL
        );

        CREATE TABLE IF NOT EXISTS blocklist (
            kind TEXT NOT NULL,
            value TEXT NOT NULL,
            reason TEXT NOT NULL DEFAULT '',
            created_at INTEGER NOT NULL,
            remote_rule_id TEXT,
            PRIMARY KEY (kind, value)
        );

        CREATE TABLE IF NOT EXISTS scam_trusted_senders (
            sender_email TEXT PRIMARY KEY,
            created_at INTEGER NOT NULL
        );

        CREATE TABLE IF NOT EXISTS remote_image_allowlist (
            kind TEXT NOT NULL,
            value TEXT NOT NULL,
            created_at INTEGER NOT NULL,
            PRIMARY KEY (kind, value)
        );

        CREATE TABLE IF NOT EXISTS sync_cursors (
            account_id TEXT NOT NULL,
            scope TEXT NOT NULL,
            cursor TEXT NOT NULL,
            PRIMARY KEY (account_id, scope)
        );

        CREATE TABLE IF NOT EXISTS settings (
            key TEXT PRIMARY KEY,
            value TEXT NOT NULL,
            updated_at INTEGER NOT NULL DEFAULT 0
        );

        CREATE TABLE IF NOT EXISTS annotations (
            entity_type TEXT NOT NULL,
            entity_id TEXT NOT NULL,
            namespace TEXT NOT NULL,
            json_payload TEXT NOT NULL CHECK (json_valid(json_payload)),
            updated_at INTEGER NOT NULL,
            PRIMARY KEY (entity_type, entity_id, namespace)
        );

        CREATE TABLE IF NOT EXISTS spec_revisions (
            id TEXT PRIMARY KEY,
            spec_yaml TEXT NOT NULL,
            sha256 TEXT NOT NULL,
            source TEXT NOT NULL,
            summary TEXT,
            created_at INTEGER NOT NULL,
            is_active INTEGER NOT NULL DEFAULT 0
        );

        CREATE TABLE IF NOT EXISTS installed_packs (
            slug TEXT PRIMARY KEY,
            version TEXT NOT NULL,
            sha256 TEXT NOT NULL,
            enabled INTEGER NOT NULL DEFAULT 1,
            updated_at INTEGER NOT NULL,
            spec_yaml TEXT,
            is_custom INTEGER NOT NULL DEFAULT 0,
            deleted INTEGER NOT NULL DEFAULT 0
        );

        CREATE TABLE IF NOT EXISTS keymaps (
            action_id TEXT PRIMARY KEY,
            chord TEXT NOT NULL,
            updated_at INTEGER NOT NULL
        );

        CREATE TABLE IF NOT EXISTS error_logs (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            scope TEXT NOT NULL,
            message TEXT NOT NULL,
            detail TEXT,
            created_at INTEGER NOT NULL,
            account_id TEXT,
            severity TEXT NOT NULL DEFAULT 'error'
        );
        """;

    const string CanonicalIndexesAndTriggersSql = """
        CREATE INDEX IF NOT EXISTS idx_identities_account ON identities(account_id);
        CREATE INDEX IF NOT EXISTS idx_mailboxes_account ON mailboxes(account_id);
        CREATE INDEX IF NOT EXISTS idx_threads_account_date ON threads(account_id, last_message_at DESC);
        CREATE INDEX IF NOT EXISTS idx_threads_date ON threads(last_message_at DESC);
        CREATE INDEX IF NOT EXISTS idx_messages_thread_date ON messages(thread_id, date_ms ASC);
        CREATE INDEX IF NOT EXISTS idx_messages_account_date ON messages(account_id, date_ms DESC);
        CREATE INDEX IF NOT EXISTS idx_messages_from_email ON messages(from_email);
        CREATE INDEX IF NOT EXISTS idx_drafts_account ON drafts(account_id, updated_at DESC);
        CREATE INDEX IF NOT EXISTS idx_outbox_status ON outbox_ops(status, next_attempt_at, created_at);
        CREATE INDEX IF NOT EXISTS idx_calendars_account ON calendars(account_id);
        CREATE INDEX IF NOT EXISTS idx_events_range ON events(start_ms, end_ms);
        CREATE INDEX IF NOT EXISTS idx_events_calendar ON events(calendar_id);
        CREATE INDEX IF NOT EXISTS idx_address_books_account ON address_books(account_id);
        CREATE INDEX IF NOT EXISTS idx_contacts_book ON contacts(address_book_id);
        CREATE INDEX IF NOT EXISTS idx_scam_assessments_checked ON scam_assessments(checked_at DESC);
        CREATE INDEX IF NOT EXISTS idx_annotations_ns ON annotations(namespace, updated_at DESC);
        CREATE INDEX IF NOT EXISTS idx_spec_revisions_created ON spec_revisions(created_at DESC);
        CREATE INDEX IF NOT EXISTS idx_error_logs_created ON error_logs(created_at DESC);

        CREATE TRIGGER IF NOT EXISTS trg_spec_revisions_immutable_update
        BEFORE UPDATE ON spec_revisions
        WHEN NEW.id != OLD.id
          OR NEW.spec_yaml != OLD.spec_yaml
          OR NEW.sha256 != OLD.sha256
          OR NEW.source != OLD.source
          OR COALESCE(NEW.summary, '') != COALESCE(OLD.summary, '')
          OR NEW.created_at != OLD.created_at
        BEGIN
            SELECT RAISE(ABORT, 'spec_revisions rows are immutable');
        END;

        CREATE TRIGGER IF NOT EXISTS trg_spec_revisions_immutable_delete
        BEFORE DELETE ON spec_revisions
        BEGIN
            SELECT RAISE(ABORT, 'spec_revisions rows are immutable');
        END;
        """;

    public static async Task MigrateAsync(
        SqliteConnection conn,
        bool isMemory,
        string dbPath,
        CancellationToken ct)
    {
        long userVersion = await GetUserVersionAsync(conn, ct).ConfigureAwait(false);
        var tables = await GetExistingTablesAsync(conn, null, ct).ConfigureAwait(false);
        if (userVersion >= CurrentSchemaVersion &&
            tables.Contains("schema_migrations") &&
            await HasRecordedMigrationVersionAsync(conn, CurrentSchemaVersion, ct).ConfigureAwait(false))
        {
            return;
        }

        bool hasExistingTables = tables.Count > 0;
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        if (!tables.Contains("accounts"))
        {
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            await ExecAsync(conn, tx, CanonicalTablesSql, ct).ConfigureAwait(false);
            await ExecAsync(conn, tx, CanonicalIndexesAndTriggersSql, ct).ConfigureAwait(false);
            await RecordMigrationAsync(conn, tx, "Initial canonical schema v7", nowMs, ct).ConfigureAwait(false);
            await SetUserVersionAsync(conn, tx, CurrentSchemaVersion, ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return;
        }

        if (!isMemory && hasExistingTables && !tables.Contains("schema_migrations"))
            await CreateOneTimeBackupAsync(conn, dbPath, ct).ConfigureAwait(false);

        bool isLegacyV0 = await IsLegacyV0Async(conn, tables, ct).ConfigureAwait(false);
        if (isLegacyV0)
        {
            await MigrateLegacyV0Async(conn, tables, nowMs, ct).ConfigureAwait(false);
            return;
        }

        // Older canonical schema upgrade (v1/v2/v3/v4 -> v5): add any missing columns BEFORE creating indexes.
        await using (var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false))
        {
            await ExecAsync(conn, tx, CanonicalTablesSql, ct).ConfigureAwait(false);
            await EnsureCanonicalColumnsAsync(conn, tx, ct).ConfigureAwait(false);
            if (!isMemory)
                await BackfillBodyHtmlFromV0BackupAsync(conn, tx, dbPath, ct).ConfigureAwait(false);
            await BackfillEventMetadataFromLegacyTableAsync(conn, tx, tables, ct).ConfigureAwait(false);
            await ReconcileLegacyCalendarIdsAsync(conn, tx, ct).ConfigureAwait(false);
            if (userVersion < 5)
                await ResetUnscopedSyncedCalendarEventsAsync(conn, tx, ct).ConfigureAwait(false);
            if (userVersion < 6)
                await RebuildAlignedMessagesFtsAsync(conn, tx, ct).ConfigureAwait(false);
            await ExecAsync(conn, tx, CanonicalIndexesAndTriggersSql, ct).ConfigureAwait(false);
            await RecordMigrationAsync(conn, tx, "Upgrade canonical schema to v7", nowMs, ct).ConfigureAwait(false);
            await SetUserVersionAsync(conn, tx, CurrentSchemaVersion, ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
    }

    static Task RebuildAlignedMessagesFtsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CancellationToken ct) =>
        ExecAsync(conn, tx, """
            DELETE FROM messages_fts;
            INSERT INTO messages_fts(rowid, message_id, thread_id, subject, from_text, snippet, body_text)
            SELECT rowid, id, thread_id, subject, trim(from_name || ' ' || from_email), snippet, body_text
            FROM messages;
            """, ct);

    static async Task CreateOneTimeBackupAsync(
        SqliteConnection conn,
        string dbPath,
        CancellationToken ct)
    {
        string backupPath = $"{dbPath}.pre-migration-v0.bak";
        if (File.Exists(backupPath))
            return;

        string tmpPath = $"{backupPath}.{Guid.NewGuid():N}.tmp";
        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = tmpPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        };

        try
        {
            await using (var backupConn = new SqliteConnection(csb.ToString()))
            {
                await backupConn.OpenAsync(ct).ConfigureAwait(false);
                conn.BackupDatabase(backupConn);
            }

            if (!File.Exists(backupPath))
                File.Move(tmpPath, backupPath, overwrite: false);
            else
                File.Delete(tmpPath);
        }
        catch
        {
            TryDeleteFile(tmpPath);
            throw;
        }
    }

    static async Task<bool> IsLegacyV0Async(
        SqliteConnection conn,
        HashSet<string> tables,
        CancellationToken ct)
    {
        if (tables.Contains("schema_migrations") &&
            await HasRecordedMigrationVersionAsync(conn, 2, ct).ConfigureAwait(false))
        {
            return false;
        }

        if (tables.Contains("calendar_events") ||
            tables.Contains("domain_intel_cache") ||
            tables.Contains("scam_blocked_entries") ||
            tables.Contains("sync_state"))
        {
            return true;
        }

        if (tables.Contains("accounts"))
        {
            var cols = await GetTableColumnsAsync(conn, null, "accounts", ct).ConfigureAwait(false);
            if (cols.Contains("last_sync_at"))
                return true;
        }

        if (tables.Contains("outbox_ops"))
        {
            var cols = await GetTableColumnsAsync(conn, null, "outbox_ops", ct).ConfigureAwait(false);
            if (cols.Contains("op_type"))
                return true;
        }

        if (tables.Contains("threads"))
        {
            var cols = await GetTableColumnsAsync(conn, null, "threads", ct).ConfigureAwait(false);
            if (cols.Contains("remote_thread_id"))
                return true;
        }

        if (tables.Contains("messages"))
        {
            var cols = await GetTableColumnsAsync(conn, null, "messages", ct).ConfigureAwait(false);
            if (cols.Contains("remote_id"))
                return true;
        }

        if (tables.Contains("messages_fts"))
        {
            var cols = await GetTableColumnsAsync(conn, null, "messages_fts", ct).ConfigureAwait(false);
            if (!cols.Contains("message_id"))
                return true;
        }

        return false;
    }

    static async Task MigrateLegacyV0Async(
        SqliteConnection conn,
        HashSet<string> tables,
        long nowMs,
        CancellationToken ct)
    {
        // PRAGMA foreign_keys = OFF is ignored inside a transaction.
        await ExecAsync(conn, null, "PRAGMA foreign_keys = OFF;", ct).ConfigureAwait(false);
        try
        {
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            // Drop legacy triggers and FTS table before touching messages.
            await ExecAsync(conn, tx, """
                DROP TRIGGER IF EXISTS messages_ai;
                DROP TRIGGER IF EXISTS messages_ad;
                DROP TRIGGER IF EXISTS messages_au;
                DROP TABLE IF EXISTS messages_fts;
                """, ct).ConfigureAwait(false);

            // Preload label and attachment mappings before rebuilding mailboxes/threads/messages.
            var (messageLabels, threadLabels) = await LoadLegacyMailboxLabelsAsync(conn, tx, tables, ct).ConfigureAwait(false);
            var attachmentsByMessage = await LoadLegacyAttachmentsAsync(conn, tx, tables, ct).ConfigureAwait(false);

            if (tables.Contains("accounts"))
                await RebuildAccountsAsync(conn, tx, nowMs, ct).ConfigureAwait(false);
            if (tables.Contains("identities"))
                await RebuildIdentitiesAsync(conn, tx, ct).ConfigureAwait(false);
            if (tables.Contains("mailboxes"))
                await RebuildMailboxesAsync(conn, tx, ct).ConfigureAwait(false);
            if (tables.Contains("threads"))
                await RebuildThreadsAsync(conn, tx, tables.Contains("message_mailboxes"), threadLabels, ct).ConfigureAwait(false);
            if (tables.Contains("messages"))
                await RebuildMessagesAsync(conn, tx, tables.Contains("message_mailboxes"), messageLabels, attachmentsByMessage, ct).ConfigureAwait(false);
            if (tables.Contains("drafts"))
                await RebuildDraftsAsync(conn, tx, nowMs, ct).ConfigureAwait(false);
            if (tables.Contains("outbox_ops"))
                await RebuildOutboxOpsAsync(conn, tx, nowMs, ct).ConfigureAwait(false);
            if (tables.Contains("calendars"))
                await RebuildCalendarsAsync(conn, tx, ct).ConfigureAwait(false);
            if (tables.Contains("address_books"))
                await RebuildAddressBooksAsync(conn, tx, ct).ConfigureAwait(false);
            if (tables.Contains("contacts"))
                await RebuildContactsAsync(conn, tx, ct).ConfigureAwait(false);
            if (tables.Contains("scam_assessments"))
                await RebuildScamAssessmentsAsync(conn, tx, nowMs, ct).ConfigureAwait(false);
            if (tables.Contains("settings"))
                await RebuildSettingsAsync(conn, tx, ct).ConfigureAwait(false);

            // Ensure all remaining canonical tables exist (including events, domain_intel, blocklist, sync_cursors, messages_fts).
            await ExecAsync(conn, tx, CanonicalTablesSql, ct).ConfigureAwait(false);
            await EnsureCanonicalColumnsAsync(conn, tx, ct).ConfigureAwait(false);

            await MigrateLegacyEventsAsync(conn, tx, tables, ct).ConfigureAwait(false);
            await BackfillEventMetadataFromLegacyTableAsync(conn, tx, tables, ct).ConfigureAwait(false);
            await ReconcileLegacyCalendarIdsAsync(conn, tx, ct).ConfigureAwait(false);
            await MigrateLegacyDomainIntelAsync(conn, tx, tables, nowMs, ct).ConfigureAwait(false);
            await MigrateLegacyBlocklistAsync(conn, tx, tables, nowMs, ct).ConfigureAwait(false);
            await MigrateLegacySyncCursorsAsync(conn, tx, tables, ct).ConfigureAwait(false);

            // Bulk-populate canonical messages_fts aligned with messages.rowid for O(log N) deletes.
            await RebuildAlignedMessagesFtsAsync(conn, tx, ct).ConfigureAwait(false);

            await ExecAsync(conn, tx, CanonicalIndexesAndTriggersSql, ct).ConfigureAwait(false);
            await RecordMigrationAsync(conn, tx, "Migrate legacy v0 schema to canonical v7", nowMs, ct).ConfigureAwait(false);
            await SetUserVersionAsync(conn, tx, CurrentSchemaVersion, ct).ConfigureAwait(false);

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            await ExecAsync(conn, null, "PRAGMA foreign_keys = ON;", ct).ConfigureAwait(false);
        }
    }

    static async Task<(
        Dictionary<string, SortedSet<string>> MessageLabels,
        Dictionary<string, SortedSet<string>> ThreadLabels)> LoadLegacyMailboxLabelsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        HashSet<string> tables,
        CancellationToken ct)
    {
        var messageLabels = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        var threadLabels = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);

        if (!tables.Contains("message_mailboxes") || !tables.Contains("mailboxes"))
            return (messageLabels, threadLabels);

        var mmCols = await GetTableColumnsAsync(conn, tx, "message_mailboxes", ct).ConfigureAwait(false);
        var mbCols = await GetTableColumnsAsync(conn, tx, "mailboxes", ct).ConfigureAwait(false);
        if (!mmCols.Contains("message_id") || !mmCols.Contains("mailbox_id") || !mbCols.Contains("id"))
            return (messageLabels, threadLabels);

        var mailboxLabelById = new Dictionary<string, string>(StringComparer.Ordinal);
        string roleExpr = mbCols.Contains("role") ? "role" : "NULL";
        string nameExpr = mbCols.Contains("name") ? "name" : "id";
        using (var mbCmd = CreateCmd(conn, tx, $"SELECT id, {roleExpr}, {nameExpr} FROM mailboxes;"))
        using (var r = await mbCmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                string? id = r.IsDBNull(0) ? null : r.GetString(0);
                if (string.IsNullOrEmpty(id)) continue;
                string? role = r.IsDBNull(1) ? null : r.GetString(1);
                string? name = r.IsDBNull(2) ? null : r.GetString(2);
                string? label = (!string.IsNullOrWhiteSpace(role) ? role : name)?.Trim().ToLowerInvariant();
                if (!string.IsNullOrEmpty(label))
                    mailboxLabelById[id] = label;
            }
        }

        var messageToThread = new Dictionary<string, string>(StringComparer.Ordinal);
        if (tables.Contains("messages"))
        {
            var msgCols = await GetTableColumnsAsync(conn, tx, "messages", ct).ConfigureAwait(false);
            if (msgCols.Contains("id") && msgCols.Contains("thread_id"))
            {
                using var mCmd = CreateCmd(conn, tx, "SELECT id, thread_id FROM messages;");
                using var r = await mCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await r.ReadAsync(ct).ConfigureAwait(false))
                {
                    if (r.IsDBNull(0) || r.IsDBNull(1)) continue;
                    messageToThread[r.GetString(0)] = r.GetString(1);
                }
            }
        }

        using (var mmCmd = CreateCmd(conn, tx, "SELECT message_id, mailbox_id FROM message_mailboxes;"))
        using (var r = await mmCmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                if (r.IsDBNull(0) || r.IsDBNull(1)) continue;
                string msgId = r.GetString(0);
                string mbId = r.GetString(1);
                if (!mailboxLabelById.TryGetValue(mbId, out string? label))
                    continue;

                if (!messageLabels.TryGetValue(msgId, out var mSet))
                {
                    mSet = [with(StringComparer.Ordinal)];
                    messageLabels[msgId] = mSet;
                }
                _ = mSet.Add(label);

                if (messageToThread.TryGetValue(msgId, out string? threadId))
                {
                    if (!threadLabels.TryGetValue(threadId, out var tSet))
                    {
                        tSet = [with(StringComparer.Ordinal)];
                        threadLabels[threadId] = tSet;
                    }
                    _ = tSet.Add(label);
                }
            }
        }

        return (messageLabels, threadLabels);
    }

    static async Task<Dictionary<string, List<AttachmentRecord>>> LoadLegacyAttachmentsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        HashSet<string> tables,
        CancellationToken ct)
    {
        var result = new Dictionary<string, List<AttachmentRecord>>(StringComparer.Ordinal);
        if (!tables.Contains("attachments"))
            return result;

        var cols = await GetTableColumnsAsync(conn, tx, "attachments", ct).ConfigureAwait(false);
        if (!cols.Contains("message_id"))
            return result;

        string idExpr = cols.Contains("id") ? "COALESCE(id, '')" : "''";
        string filenameExpr = cols.Contains("filename")
            ? "COALESCE(filename, '')"
            : cols.Contains("name") ? "COALESCE(name, '')" : "''";
        string mimeExpr = cols.Contains("mime_type")
            ? "COALESCE(NULLIF(mime_type, ''), 'application/octet-stream')"
            : cols.Contains("content_type")
                ? "COALESCE(NULLIF(content_type, ''), 'application/octet-stream')"
                : "'application/octet-stream'";
        string sizeExpr = cols.Contains("size_bytes")
            ? "COALESCE(size_bytes, 0)"
            : cols.Contains("size") ? "COALESCE(size, 0)" : "0";
        string inlineExpr = cols.Contains("is_inline")
            ? "COALESCE(is_inline, 0)"
            : cols.Contains("disposition")
                ? "CASE WHEN lower(COALESCE(disposition, '')) = 'inline' THEN 1 ELSE 0 END"
                : "0";

        string sql = $"SELECT message_id, {idExpr}, {filenameExpr}, {mimeExpr}, {sizeExpr}, {inlineExpr} FROM attachments;";
        using var cmd = CreateCmd(conn, tx, sql);
        using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        int idx = 0;
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            if (r.IsDBNull(0)) continue;
            string messageId = r.GetString(0);
            string id = r.GetString(1);
            if (string.IsNullOrEmpty(id))
                id = $"att-{idx}";
            idx++;

            var record = new AttachmentRecord(
                id,
                r.GetString(2),
                r.GetString(3),
                r.GetInt64(4),
                r.GetInt64(5) != 0);

            if (!result.TryGetValue(messageId, out var list))
            {
                list = [];
                result[messageId] = list;
            }
            list.Add(record);
        }

        return result;
    }

    static async Task RebuildAccountsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        long nowMs,
        CancellationToken ct)
    {
        var cols = await GetTableColumnsAsync(conn, tx, "accounts", ct).ConfigureAwait(false);
        string emailExpr = cols.Contains("email") ? "COALESCE(email, '')" : "''";
        string displayNameExpr = cols.Contains("display_name")
            ? $"COALESCE(NULLIF(display_name, ''), {emailExpr})"
            : emailExpr;
        string providerExpr = cols.Contains("provider") ? "COALESCE(provider, '')" : "''";
        string serverUrlExpr = ColOr(cols, "server_url", "NULL");
        string caldavUrlExpr = ColOr(cols, "caldav_url", "NULL");
        string carddavUrlExpr = ColOr(cols, "carddav_url", "NULL");
        string usernameExpr = cols.Contains("username")
            ? $"COALESCE(NULLIF(username, ''), {emailExpr})"
            : emailExpr;
        string enabledExpr = cols.Contains("enabled")
            ? "COALESCE(enabled, 1)"
            : cols.Contains("status")
                ? "CASE WHEN lower(COALESCE(status, 'ok')) = 'disabled' THEN 0 ELSE 1 END"
                : "1";
        string createdAtExpr = cols.Contains("created_at")
            ? "CASE WHEN COALESCE(created_at, 0) > 0 THEN created_at ELSE @now END"
            : cols.Contains("last_sync_at")
                ? "CASE WHEN COALESCE(last_sync_at, 0) > 0 THEN last_sync_at ELSE @now END"
                : "@now";
        string updatedAtExpr = cols.Contains("updated_at")
            ? "CASE WHEN COALESCE(updated_at, 0) > 0 THEN updated_at ELSE @now END"
            : cols.Contains("last_sync_at")
                ? "CASE WHEN COALESCE(last_sync_at, 0) > 0 THEN last_sync_at ELSE @now END"
                : "@now";
        string lastSyncedAtExpr = cols.Contains("last_synced_at")
            ? "last_synced_at"
            : cols.Contains("last_sync_at")
                ? "NULLIF(last_sync_at, 0)"
                : "NULL";
        string lastErrorExpr = ColOr(cols, "last_error", "NULL");
        string supportsJmapExpr = cols.Contains("supports_jmap")
            ? "COALESCE(supports_jmap, 0)"
            : $"CASE WHEN lower({providerExpr}) IN ('fastmail', 'jmap', 'fastmail_jmap') THEN 1 ELSE 0 END";
        string supportsCalDavExpr = cols.Contains("supports_caldav")
            ? "COALESCE(supports_caldav, 0)"
            : $"CASE WHEN COALESCE({caldavUrlExpr}, '') != '' OR lower({providerExpr}) IN ('fastmail', 'jmap', 'fastmail_jmap') THEN 1 ELSE 0 END";
        string supportsCardDavExpr = cols.Contains("supports_carddav")
            ? "COALESCE(supports_carddav, 0)"
            : $"CASE WHEN COALESCE({carddavUrlExpr}, '') != '' OR lower({providerExpr}) IN ('fastmail', 'jmap', 'fastmail_jmap') THEN 1 ELSE 0 END";

        await ExecAsync(conn, tx, """
            DROP TABLE IF EXISTS accounts__new;
            CREATE TABLE accounts__new (
                id TEXT PRIMARY KEY,
                email TEXT NOT NULL,
                display_name TEXT NOT NULL,
                provider TEXT NOT NULL,
                server_url TEXT,
                caldav_url TEXT,
                carddav_url TEXT,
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
            """, ct).ConfigureAwait(false);

        using (var cmd = CreateCmd(conn, tx, $"""
            INSERT INTO accounts__new(
                id, email, display_name, provider, server_url, caldav_url, carddav_url,
                username, enabled, created_at, updated_at, last_synced_at, last_error,
                supports_jmap, supports_caldav, supports_carddav)
            SELECT
                id, {emailExpr}, {displayNameExpr}, {providerExpr}, {serverUrlExpr}, {caldavUrlExpr}, {carddavUrlExpr},
                {usernameExpr}, {enabledExpr}, {createdAtExpr}, {updatedAtExpr}, {lastSyncedAtExpr}, {lastErrorExpr},
                {supportsJmapExpr}, {supportsCalDavExpr}, {supportsCardDavExpr}
            FROM accounts;
            """))
        {
            _ = cmd.Parameters.AddWithValue("@now", nowMs);
            _ = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await ReplaceTableAsync(conn, tx, "accounts", ct).ConfigureAwait(false);
    }

    static async Task RebuildIdentitiesAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CancellationToken ct)
    {
        var cols = await GetTableColumnsAsync(conn, tx, "identities", ct).ConfigureAwait(false);
        string emailExpr = cols.Contains("email") ? "COALESCE(email, '')" : "''";
        string nameExpr = cols.Contains("name")
            ? $"COALESCE(NULLIF(name, ''), {emailExpr})"
            : emailExpr;
        string replyToExpr = ColOr(cols, "reply_to", "NULL");
        string signatureExpr = cols.Contains("signature")
            ? "COALESCE(signature, '')"
            : cols.Contains("signature_html")
                ? "COALESCE(signature_html, '')"
                : "''";
        string isDefaultExpr = cols.Contains("is_default") ? "COALESCE(is_default, 0)" : "0";
        string maySendExpr = cols.Contains("may_send") ? "COALESCE(may_send, 1)" : "1";

        await ExecAsync(conn, tx, $"""
            DROP TABLE IF EXISTS identities__new;
            CREATE TABLE identities__new (
                id TEXT PRIMARY KEY,
                account_id TEXT NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
                email TEXT NOT NULL,
                name TEXT NOT NULL,
                reply_to TEXT,
                signature TEXT NOT NULL DEFAULT '',
                is_default INTEGER NOT NULL DEFAULT 0,
                may_send INTEGER NOT NULL DEFAULT 1
            );
            INSERT INTO identities__new(id, account_id, email, name, reply_to, signature, is_default, may_send)
            SELECT id, account_id, {emailExpr}, {nameExpr}, {replyToExpr}, {signatureExpr}, {isDefaultExpr}, {maySendExpr}
            FROM identities;
            """, ct).ConfigureAwait(false);

        await ReplaceTableAsync(conn, tx, "identities", ct).ConfigureAwait(false);
    }

    static async Task RebuildMailboxesAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CancellationToken ct)
    {
        var cols = await GetTableColumnsAsync(conn, tx, "mailboxes", ct).ConfigureAwait(false);
        string nameExpr = cols.Contains("name") ? "COALESCE(name, '')" : "''";
        string parentIdExpr = cols.Contains("parent_id")
            ? "parent_id"
            : cols.Contains("parent_remote_id")
                ? "parent_remote_id"
                : "NULL";
        string roleExpr = ColOr(cols, "role", "NULL");
        string totalExpr = cols.Contains("total_count") ? "COALESCE(total_count, 0)" : "0";
        string unreadExpr = cols.Contains("unread_count") ? "COALESCE(unread_count, 0)" : "0";
        string sortExpr = cols.Contains("sort_order") ? "COALESCE(sort_order, 0)" : "0";
        string subExpr = cols.Contains("is_subscribed") ? "COALESCE(is_subscribed, 1)" : "1";

        await ExecAsync(conn, tx, $"""
            DROP TABLE IF EXISTS mailboxes__new;
            CREATE TABLE mailboxes__new (
                id TEXT PRIMARY KEY,
                account_id TEXT NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
                name TEXT NOT NULL,
                parent_id TEXT,
                role TEXT,
                total_count INTEGER NOT NULL DEFAULT 0,
                unread_count INTEGER NOT NULL DEFAULT 0,
                sort_order INTEGER NOT NULL DEFAULT 0,
                is_subscribed INTEGER NOT NULL DEFAULT 1
            );
            INSERT INTO mailboxes__new(
                id, account_id, name, parent_id, role, total_count, unread_count, sort_order, is_subscribed)
            SELECT
                id, account_id, {nameExpr}, {parentIdExpr}, {roleExpr}, {totalExpr}, {unreadExpr}, {sortExpr}, {subExpr}
            FROM mailboxes;
            """, ct).ConfigureAwait(false);

        await ReplaceTableAsync(conn, tx, "mailboxes", ct).ConfigureAwait(false);
    }

    static async Task RebuildThreadsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        bool hasMessageMailboxes,
        Dictionary<string, SortedSet<string>> threadLabels,
        CancellationToken ct)
    {
        var cols = await GetTableColumnsAsync(conn, tx, "threads", ct).ConfigureAwait(false);
        string subjectExpr = cols.Contains("subject") ? "COALESCE(subject, '')" : "''";
        string snippetExpr = cols.Contains("snippet") ? "COALESCE(snippet, '')" : "''";
        string msgCountExpr = cols.Contains("message_count") ? "COALESCE(message_count, 0)" : "0";
        string unreadExpr = cols.Contains("unread_count") ? "COALESCE(unread_count, 0)" : "0";
        string starredExpr = cols.Contains("is_starred") ? "COALESCE(is_starred, 0)" : "0";
        string hasAttExpr = cols.Contains("has_attachments") ? "COALESCE(has_attachments, 0)" : "0";
        string lastAtExpr = cols.Contains("last_message_at") ? "COALESCE(last_message_at, 0)" : "0";
        string labelsExpr = cols.Contains("labels_json") ? "COALESCE(NULLIF(labels_json, ''), '[\"inbox\"]')" : "'[\"inbox\"]'";

        await ExecAsync(conn, tx, """
            DROP TABLE IF EXISTS threads__new;
            CREATE TABLE threads__new (
                id TEXT PRIMARY KEY,
                account_id TEXT NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
                subject TEXT NOT NULL DEFAULT '',
                snippet TEXT NOT NULL DEFAULT '',
                message_count INTEGER NOT NULL DEFAULT 0,
                unread_count INTEGER NOT NULL DEFAULT 0,
                is_starred INTEGER NOT NULL DEFAULT 0,
                has_attachments INTEGER NOT NULL DEFAULT 0,
                last_message_at INTEGER NOT NULL DEFAULT 0,
                labels_json TEXT NOT NULL DEFAULT '[]'
            );
            """, ct).ConfigureAwait(false);

        var rows = new List<(string Id, string AccountId, string Subject, string Snippet, long MsgCount, long Unread, long Starred, long HasAtt, long LastAt, string LabelsJson)>();
        using (var sel = CreateCmd(conn, tx, $"""
            SELECT id, account_id, {subjectExpr}, {snippetExpr}, {msgCountExpr}, {unreadExpr},
                   {starredExpr}, {hasAttExpr}, {lastAtExpr}, {labelsExpr}
            FROM threads;
            """))
        using (var r = await sel.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                string id = r.GetString(0);
                string labelsJson = hasMessageMailboxes
                    ? threadLabels.TryGetValue(id, out var set) && set.Count > 0
                        ? SerializeStrings([.. set])
                        : "[\"inbox\"]"
                    : r.GetString(9);
                rows.Add((id, r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt64(4),
                    r.GetInt64(5), r.GetInt64(6), r.GetInt64(7), r.GetInt64(8), labelsJson));
            }
        }

        using (var ins = CreateCmd(conn, tx, """
            INSERT INTO threads__new(
                id, account_id, subject, snippet, message_count, unread_count,
                is_starred, has_attachments, last_message_at, labels_json)
            VALUES (
                @id, @account_id, @subject, @snippet, @message_count, @unread_count,
                @is_starred, @has_attachments, @last_message_at, @labels_json);
            """))
        {
            foreach (var (id, accountId, subject, snippet, msgCount, unread, starred, hasAtt, lastAt, labelsJson) in rows)
            {
                ins.Parameters.Clear();
                _ = ins.Parameters.AddWithValue("@id", id);
                _ = ins.Parameters.AddWithValue("@account_id", accountId);
                _ = ins.Parameters.AddWithValue("@subject", subject);
                _ = ins.Parameters.AddWithValue("@snippet", snippet);
                _ = ins.Parameters.AddWithValue("@message_count", msgCount);
                _ = ins.Parameters.AddWithValue("@unread_count", unread);
                _ = ins.Parameters.AddWithValue("@is_starred", starred);
                _ = ins.Parameters.AddWithValue("@has_attachments", hasAtt);
                _ = ins.Parameters.AddWithValue("@last_message_at", lastAt);
                _ = ins.Parameters.AddWithValue("@labels_json", labelsJson);
                _ = await ins.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }

        await ReplaceTableAsync(conn, tx, "threads", ct).ConfigureAwait(false);
    }

    static async Task RebuildMessagesAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        bool hasMessageMailboxes,
        Dictionary<string, SortedSet<string>> messageLabels,
        Dictionary<string, List<AttachmentRecord>> attachmentsByMessage,
        CancellationToken ct)
    {
        var cols = await GetTableColumnsAsync(conn, tx, "messages", ct).ConfigureAwait(false);
        string fromNameExpr = cols.Contains("from_name") ? "COALESCE(from_name, '')" : "''";
        string fromEmailExpr = cols.Contains("from_email") ? "COALESCE(from_email, '')" : "''";
        string toJsonExpr = cols.Contains("to_json") ? "COALESCE(NULLIF(to_json, ''), '[]')" : "'[]'";
        string ccJsonExpr = cols.Contains("cc_json") ? "COALESCE(NULLIF(cc_json, ''), '[]')" : "'[]'";
        string subjectExpr = cols.Contains("subject") ? "COALESCE(subject, '')" : "''";
        string snippetExpr = cols.Contains("snippet") ? "COALESCE(snippet, '')" : "''";
        string bodyTextExpr = cols.Contains("body_text") && cols.Contains("body_html")
            ? "COALESCE(NULLIF(body_text, ''), body_html, '')"
            : cols.Contains("body_text")
                ? "COALESCE(body_text, '')"
                : cols.Contains("body_html")
                    ? "COALESCE(body_html, '')"
                    : "''";
        string bodyHtmlExpr = cols.Contains("body_html") ? "NULLIF(body_html, '')" : "NULL";
        string dateMsExpr = cols.Contains("date_ms") ? "COALESCE(date_ms, 0)" : "0";
        string isReadExpr = cols.Contains("is_read") ? "COALESCE(is_read, 0)" : "0";
        string isStarredExpr = cols.Contains("is_starred") ? "COALESCE(is_starred, 0)" : "0";
        string hasUnsubExpr = cols.Contains("has_list_unsubscribe")
            ? "COALESCE(has_list_unsubscribe, 0)"
            : cols.Contains("list_unsubscribe")
                ? "CASE WHEN COALESCE(list_unsubscribe, '') != '' THEN 1 ELSE 0 END"
                : "0";
        string hasAttExpr = cols.Contains("has_attachments") ? "COALESCE(has_attachments, 0)" : "0";
        string authExpr = cols.Contains("auth_results") ? "COALESCE(auth_results, '')" : "''";
        string labelsExpr = cols.Contains("labels_json") ? "COALESCE(NULLIF(labels_json, ''), '[]')" : "'[]'";
        string attJsonExpr = cols.Contains("attachments_json") ? "COALESCE(NULLIF(attachments_json, ''), '[]')" : "'[]'";
        string linkHostsExpr = cols.Contains("link_hosts_json") ? "COALESCE(NULLIF(link_hosts_json, ''), '[]')" : "'[]'";
        string scamScoreExpr = cols.Contains("local_scam_score") ? "COALESCE(local_scam_score, 0)" : "0";

        await ExecAsync(conn, tx, """
            DROP TABLE IF EXISTS messages__new;
            CREATE TABLE messages__new (
                id TEXT PRIMARY KEY,
                account_id TEXT NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
                thread_id TEXT NOT NULL REFERENCES threads(id) ON DELETE CASCADE,
                from_name TEXT NOT NULL DEFAULT '',
                from_email TEXT NOT NULL DEFAULT '',
                to_json TEXT NOT NULL DEFAULT '[]',
                cc_json TEXT NOT NULL DEFAULT '[]',
                subject TEXT NOT NULL DEFAULT '',
                snippet TEXT NOT NULL DEFAULT '',
                body_text TEXT NOT NULL DEFAULT '',
                body_html TEXT,
                date_ms INTEGER NOT NULL DEFAULT 0,
                is_read INTEGER NOT NULL DEFAULT 0,
                is_starred INTEGER NOT NULL DEFAULT 0,
                has_list_unsubscribe INTEGER NOT NULL DEFAULT 0,
                has_attachments INTEGER NOT NULL DEFAULT 0,
                auth_results TEXT NOT NULL DEFAULT '',
                labels_json TEXT NOT NULL DEFAULT '[]',
                attachments_json TEXT NOT NULL DEFAULT '[]',
                link_hosts_json TEXT NOT NULL DEFAULT '[]',
                local_scam_score INTEGER NOT NULL DEFAULT 0
            );
            """, ct).ConfigureAwait(false);

        var rows = new List<(
            string Id, string AccountId, string ThreadId, string FromName, string FromEmail,
            string ToJson, string CcJson, string Subject, string Snippet, string BodyText,
            long DateMs, long IsRead, long IsStarred, long HasUnsub, long HasAtt,
            string AuthResults, string LabelsJson, string AttachmentsJson, string LinkHostsJson, long ScamScore,
            string? BodyHtml)>();

        using (var sel = CreateCmd(conn, tx, $"""
            SELECT id, account_id, thread_id, {fromNameExpr}, {fromEmailExpr},
                   {toJsonExpr}, {ccJsonExpr}, {subjectExpr}, {snippetExpr}, {bodyTextExpr},
                   {dateMsExpr}, {isReadExpr}, {isStarredExpr}, {hasUnsubExpr}, {hasAttExpr},
                   {authExpr}, {labelsExpr}, {attJsonExpr}, {linkHostsExpr}, {scamScoreExpr},
                   {bodyHtmlExpr}
            FROM messages;
            """))
        using (var r = await sel.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                string id = r.GetString(0);
                string labelsJson = hasMessageMailboxes && messageLabels.TryGetValue(id, out var lSet) && lSet.Count > 0
                    ? SerializeStrings([.. lSet])
                    : r.GetString(16);

                string attachmentsJson;
                long hasAtt = r.GetInt64(14);
                if (attachmentsByMessage.TryGetValue(id, out var atts) && atts.Count > 0)
                {
                    attachmentsJson = JsonSerializer.Serialize(
                        atts, DataJsonContext.Default.IReadOnlyListAttachmentRecord);
                    if (atts.Any(a => !a.IsInline))
                        hasAtt = 1;
                }
                else
                {
                    attachmentsJson = r.GetString(17);
                }

                rows.Add((
                    id, r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
                    r.GetString(5), r.GetString(6), r.GetString(7), r.GetString(8), r.GetString(9),
                    r.GetInt64(10), r.GetInt64(11), r.GetInt64(12), r.GetInt64(13), hasAtt,
                    r.GetString(15), labelsJson, attachmentsJson, r.GetString(18), r.GetInt64(19),
                    r.IsDBNull(20) ? null : r.GetString(20)));
            }
        }

        using (var ins = CreateCmd(conn, tx, """
            INSERT INTO messages__new(
                id, account_id, thread_id, from_name, from_email, to_json, cc_json,
                subject, snippet, body_text, body_html, date_ms, is_read, is_starred,
                has_list_unsubscribe, has_attachments, auth_results, labels_json,
                attachments_json, link_hosts_json, local_scam_score)
            VALUES (
                @id, @account_id, @thread_id, @from_name, @from_email, @to_json, @cc_json,
                @subject, @snippet, @body_text, @body_html, @date_ms, @is_read, @is_starred,
                @has_list_unsubscribe, @has_attachments, @auth_results, @labels_json,
                @attachments_json, @link_hosts_json, @local_scam_score);
            """))
        {
            foreach (var (id, accountId, threadId, fromName, fromEmail, toJson, ccJson, subject, snippet, bodyText, dateMs, isRead, isStarred, hasUnsub, hasAtt, authResults, labelsJson, attachmentsJson, linkHostsJson, scamScore, bodyHtml) in rows)
            {
                ins.Parameters.Clear();
                _ = ins.Parameters.AddWithValue("@id", id);
                _ = ins.Parameters.AddWithValue("@account_id", accountId);
                _ = ins.Parameters.AddWithValue("@thread_id", threadId);
                _ = ins.Parameters.AddWithValue("@from_name", fromName);
                _ = ins.Parameters.AddWithValue("@from_email", fromEmail);
                _ = ins.Parameters.AddWithValue("@to_json", toJson);
                _ = ins.Parameters.AddWithValue("@cc_json", ccJson);
                _ = ins.Parameters.AddWithValue("@subject", subject);
                _ = ins.Parameters.AddWithValue("@snippet", snippet);
                _ = ins.Parameters.AddWithValue("@body_text", bodyText);
                _ = ins.Parameters.AddWithValue("@body_html", (object?)bodyHtml ?? DBNull.Value);
                _ = ins.Parameters.AddWithValue("@date_ms", dateMs);
                _ = ins.Parameters.AddWithValue("@is_read", isRead);
                _ = ins.Parameters.AddWithValue("@is_starred", isStarred);
                _ = ins.Parameters.AddWithValue("@has_list_unsubscribe", hasUnsub);
                _ = ins.Parameters.AddWithValue("@has_attachments", hasAtt);
                _ = ins.Parameters.AddWithValue("@auth_results", authResults);
                _ = ins.Parameters.AddWithValue("@labels_json", labelsJson);
                _ = ins.Parameters.AddWithValue("@attachments_json", attachmentsJson);
                _ = ins.Parameters.AddWithValue("@link_hosts_json", linkHostsJson);
                _ = ins.Parameters.AddWithValue("@local_scam_score", scamScore);
                _ = await ins.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }

        await ReplaceTableAsync(conn, tx, "messages", ct).ConfigureAwait(false);
    }

    static async Task RebuildDraftsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        long nowMs,
        CancellationToken ct)
    {
        var cols = await GetTableColumnsAsync(conn, tx, "drafts", ct).ConfigureAwait(false);
        string identityIdExpr = ColOr(cols, "identity_id", "NULL");
        string replyToExpr = ColOr(cols, "reply_to_message_id", "NULL");
        string threadIdExpr = cols.Contains("thread_id")
            ? "thread_id"
            : cols.Contains("thread_remote_id")
                ? "thread_remote_id"
                : "NULL";
        string toJsonExpr = cols.Contains("to_json") ? "COALESCE(NULLIF(to_json, ''), '[]')" : "'[]'";
        string ccJsonExpr = cols.Contains("cc_json") ? "COALESCE(NULLIF(cc_json, ''), '[]')" : "'[]'";
        string bccJsonExpr = cols.Contains("bcc_json") ? "COALESCE(NULLIF(bcc_json, ''), '[]')" : "'[]'";
        string subjectExpr = cols.Contains("subject") ? "COALESCE(subject, '')" : "''";
        string bodyTextExpr = cols.Contains("body_text") ? "COALESCE(body_text, '')" : "''";
        string bodyHtmlExpr = ColOr(cols, "body_html", "NULL");
        string attJsonExpr = cols.Contains("attachments_json") ? "COALESCE(NULLIF(attachments_json, ''), '[]')" : "'[]'";
        string updatedAtExpr = cols.Contains("updated_at") ? "COALESCE(updated_at, @now)" : "@now";
        string scheduledExpr = ColOr(cols, "scheduled_send_at", "NULL");

        await ExecAsync(conn, tx, """
            DROP TABLE IF EXISTS drafts__new;
            CREATE TABLE drafts__new (
                id TEXT PRIMARY KEY,
                account_id TEXT NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
                identity_id TEXT,
                reply_to_message_id TEXT,
                thread_id TEXT,
                to_json TEXT NOT NULL DEFAULT '[]',
                cc_json TEXT NOT NULL DEFAULT '[]',
                bcc_json TEXT NOT NULL DEFAULT '[]',
                subject TEXT NOT NULL DEFAULT '',
                body_text TEXT NOT NULL DEFAULT '',
                body_html TEXT,
                attachments_json TEXT NOT NULL DEFAULT '[]',
                updated_at INTEGER NOT NULL,
                scheduled_send_at INTEGER
            );
            """, ct).ConfigureAwait(false);

        using (var cmd = CreateCmd(conn, tx, $"""
            INSERT INTO drafts__new(
                id, account_id, identity_id, reply_to_message_id, thread_id,
                to_json, cc_json, bcc_json, subject, body_text, body_html,
                attachments_json, updated_at, scheduled_send_at)
            SELECT
                id, account_id, {identityIdExpr}, {replyToExpr}, {threadIdExpr},
                {toJsonExpr}, {ccJsonExpr}, {bccJsonExpr}, {subjectExpr}, {bodyTextExpr}, {bodyHtmlExpr},
                {attJsonExpr}, {updatedAtExpr}, {scheduledExpr}
            FROM drafts;
            """))
        {
            _ = cmd.Parameters.AddWithValue("@now", nowMs);
            _ = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await ReplaceTableAsync(conn, tx, "drafts", ct).ConfigureAwait(false);
    }

    static async Task RebuildOutboxOpsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        long nowMs,
        CancellationToken ct)
    {
        var cols = await GetTableColumnsAsync(conn, tx, "outbox_ops", ct).ConfigureAwait(false);
        string kindExpr = cols.Contains("kind")
            ? "COALESCE(kind, 'unknown')"
            : cols.Contains("op_type")
                ? "COALESCE(op_type, 'unknown')"
                : "'unknown'";
        string payloadExpr = cols.Contains("payload_json") ? "COALESCE(payload_json, '{}')" : "'{}'";
        string statusExpr = cols.Contains("status") ? "COALESCE(status, 'pending')" : "'pending'";
        string attemptsExpr = cols.Contains("attempts") ? "COALESCE(attempts, 0)" : "0";
        string lastErrorExpr = cols.Contains("last_error")
            ? "last_error"
            : cols.Contains("error_text")
                ? "error_text"
                : "NULL";
        string createdExpr = cols.Contains("created_at") ? "COALESCE(created_at, @now)" : "@now";
        string updatedExpr = cols.Contains("updated_at") ? "COALESCE(updated_at, @now)" : "@now";
        string nextAttemptExpr = ColOr(cols, "next_attempt_at", "NULL");

        await ExecAsync(conn, tx, """
            DROP TABLE IF EXISTS outbox_ops__new;
            CREATE TABLE outbox_ops__new (
                id TEXT PRIMARY KEY,
                account_id TEXT NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
                kind TEXT NOT NULL,
                payload_json TEXT NOT NULL,
                status TEXT NOT NULL,
                attempts INTEGER NOT NULL DEFAULT 0,
                last_error TEXT,
                created_at INTEGER NOT NULL,
                updated_at INTEGER NOT NULL,
                next_attempt_at INTEGER
            );
            """, ct).ConfigureAwait(false);

        using (var cmd = CreateCmd(conn, tx, $"""
            INSERT INTO outbox_ops__new(
                id, account_id, kind, payload_json, status, attempts,
                last_error, created_at, updated_at, next_attempt_at)
            SELECT
                id, account_id, {kindExpr}, {payloadExpr}, {statusExpr}, {attemptsExpr},
                {lastErrorExpr}, {createdExpr}, {updatedExpr}, {nextAttemptExpr}
            FROM outbox_ops;
            """))
        {
            _ = cmd.Parameters.AddWithValue("@now", nowMs);
            _ = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await ReplaceTableAsync(conn, tx, "outbox_ops", ct).ConfigureAwait(false);
    }

    static async Task RebuildCalendarsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CancellationToken ct)
    {
        var cols = await GetTableColumnsAsync(conn, tx, "calendars", ct).ConfigureAwait(false);
        string nameExpr = cols.Contains("name") ? "COALESCE(name, '')" : "''";
        string colorExpr = ColOr(cols, "color", "NULL");
        string isDefaultExpr = cols.Contains("is_default") ? "COALESCE(is_default, 0)" : "0";
        string isReadOnlyExpr = cols.Contains("is_read_only")
            ? "COALESCE(is_read_only, 0)"
            : cols.Contains("read_only")
                ? "COALESCE(read_only, 0)"
                : "0";
        string isVisibleExpr = cols.Contains("is_visible")
            ? "COALESCE(is_visible, 1)"
            : cols.Contains("visible")
                ? "COALESCE(visible, 1)"
                : "1";
        string descExpr = ColOr(cols, "description", "NULL");

        await ExecAsync(conn, tx, $"""
            DROP TABLE IF EXISTS calendars__new;
            CREATE TABLE calendars__new (
                id TEXT PRIMARY KEY,
                account_id TEXT NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
                name TEXT NOT NULL,
                color TEXT,
                is_default INTEGER NOT NULL DEFAULT 0,
                is_read_only INTEGER NOT NULL DEFAULT 0,
                is_visible INTEGER NOT NULL DEFAULT 1,
                description TEXT
            );
            INSERT INTO calendars__new(
                id, account_id, name, color, is_default, is_read_only, is_visible, description)
            SELECT
                id, account_id, {nameExpr}, {colorExpr}, {isDefaultExpr}, {isReadOnlyExpr}, {isVisibleExpr}, {descExpr}
            FROM calendars;
            """, ct).ConfigureAwait(false);

        await ReplaceTableAsync(conn, tx, "calendars", ct).ConfigureAwait(false);
    }

    static async Task RebuildAddressBooksAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CancellationToken ct)
    {
        var cols = await GetTableColumnsAsync(conn, tx, "address_books", ct).ConfigureAwait(false);
        string nameExpr = cols.Contains("name") ? "COALESCE(name, '')" : "''";
        string isDefaultExpr = cols.Contains("is_default") ? "COALESCE(is_default, 0)" : "0";
        string isReadOnlyExpr = cols.Contains("is_read_only")
            ? "COALESCE(is_read_only, 0)"
            : cols.Contains("read_only")
                ? "COALESCE(read_only, 0)"
                : "0";
        string descExpr = ColOr(cols, "description", "NULL");

        await ExecAsync(conn, tx, $"""
            DROP TABLE IF EXISTS address_books__new;
            CREATE TABLE address_books__new (
                id TEXT PRIMARY KEY,
                account_id TEXT NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
                name TEXT NOT NULL,
                is_default INTEGER NOT NULL DEFAULT 0,
                is_read_only INTEGER NOT NULL DEFAULT 0,
                description TEXT
            );
            INSERT INTO address_books__new(id, account_id, name, is_default, is_read_only, description)
            SELECT id, account_id, {nameExpr}, {isDefaultExpr}, {isReadOnlyExpr}, {descExpr}
            FROM address_books;
            """, ct).ConfigureAwait(false);

        await ReplaceTableAsync(conn, tx, "address_books", ct).ConfigureAwait(false);
    }

    static async Task RebuildContactsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CancellationToken ct)
    {
        var cols = await GetTableColumnsAsync(conn, tx, "contacts", ct).ConfigureAwait(false);
        string abIdExpr = ColOr(cols, "address_book_id", "NULL");
        string primaryEmailExpr = cols.Contains("primary_email") ? "NULLIF(primary_email, '')" : "NULL";
        string displayNameExpr = cols.Contains("display_name")
            ? $"COALESCE(NULLIF(display_name, ''), {primaryEmailExpr}, '')"
            : $"COALESCE({primaryEmailExpr}, '')";
        string emailsJsonExpr = cols.Contains("emails_json") ? "emails_json" : "NULL";
        string groupsJsonExpr = cols.Contains("groups_json") ? "groups_json" : "NULL";

        await ExecAsync(conn, tx, """
            DROP TABLE IF EXISTS contacts__new;
            CREATE TABLE contacts__new (
                id TEXT PRIMARY KEY,
                address_book_id TEXT REFERENCES address_books(id) ON DELETE CASCADE,
                display_name TEXT NOT NULL DEFAULT '',
                emails_json TEXT NOT NULL DEFAULT '[]',
                groups_json TEXT NOT NULL DEFAULT '[]'
            );
            """, ct).ConfigureAwait(false);

        var rows = new List<(string Id, string? AddressBookId, string DisplayName, string EmailsJson, string GroupsJson)>();
        using (var sel = CreateCmd(conn, tx, $"""
            SELECT id, {abIdExpr}, {displayNameExpr}, {emailsJsonExpr}, {primaryEmailExpr}, {groupsJsonExpr}
            FROM contacts;
            """))
        using (var r = await sel.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                string id = r.GetString(0);
                string? abId = r.IsDBNull(1) ? null : r.GetString(1);
                string displayName = r.GetString(2);
                string? rawEmails = r.IsDBNull(3) ? null : r.GetString(3);
                string? primaryEmail = r.IsDBNull(4) ? null : r.GetString(4);
                string? rawGroups = r.IsDBNull(5) ? null : r.GetString(5);

                var emails = ParseLegacyStringList(rawEmails, "value", "email");
                if (emails.Count == 0 && !string.IsNullOrWhiteSpace(primaryEmail))
                    emails.Add(primaryEmail.Trim());

                var groups = ParseLegacyStringList(rawGroups, "name", "value");
                rows.Add((id, abId, displayName, SerializeStrings(emails), SerializeStrings(groups)));
            }
        }

        using (var ins = CreateCmd(conn, tx, """
            INSERT INTO contacts__new(id, address_book_id, display_name, emails_json, groups_json)
            VALUES (@id, @address_book_id, @display_name, @emails_json, @groups_json);
            """))
        {
            foreach (var (id, addressBookId, displayName, emailsJson, groupsJson) in rows)
            {
                ins.Parameters.Clear();
                _ = ins.Parameters.AddWithValue("@id", id);
                _ = ins.Parameters.AddWithValue("@address_book_id", addressBookId is null ? DBNull.Value : addressBookId);
                _ = ins.Parameters.AddWithValue("@display_name", displayName);
                _ = ins.Parameters.AddWithValue("@emails_json", emailsJson);
                _ = ins.Parameters.AddWithValue("@groups_json", groupsJson);
                _ = await ins.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }

        await ReplaceTableAsync(conn, tx, "contacts", ct).ConfigureAwait(false);
    }

    static async Task RebuildScamAssessmentsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        long nowMs,
        CancellationToken ct)
    {
        var cols = await GetTableColumnsAsync(conn, tx, "scam_assessments", ct).ConfigureAwait(false);
        string scoreExpr = cols.Contains("local_score")
            ? "COALESCE(local_score, 0)"
            : cols.Contains("score")
                ? "COALESCE(score, 0)"
                : "0";
        string flagsExpr = cols.Contains("local_flags_json")
            ? "COALESCE(NULLIF(local_flags_json, ''), '[]')"
            : cols.Contains("reasons_json")
                ? "COALESCE(NULLIF(reasons_json, ''), '[]')"
                : "'[]'";
        // Never copy legacy plain-text ai_verdict into JSON ai_verdict_json.
        string aiVerdictJsonExpr = cols.Contains("ai_verdict_json") ? "ai_verdict_json" : "NULL";
        string userVerdictExpr = cols.Contains("user_verdict")
            ? "CASE WHEN lower(COALESCE(user_verdict, '')) IN ('safe', 'scam') THEN lower(user_verdict) ELSE NULL END"
            : "NULL";
        string checkedAtExpr = cols.Contains("checked_at") ? "COALESCE(checked_at, @now)" : "@now";
        string domainIntelExpr = cols.Contains("domain_intel_json") ? "domain_intel_json" : "NULL";
        string userVerdictAtExpr = cols.Contains("user_verdict_at")
            ? "user_verdict_at"
            : cols.Contains("user_verdict")
                ? $"CASE WHEN lower(COALESCE(user_verdict, '')) IN ('safe', 'scam') THEN {checkedAtExpr} ELSE NULL END"
                : "NULL";

        await ExecAsync(conn, tx, """
            DROP TABLE IF EXISTS scam_assessments__new;
            CREATE TABLE scam_assessments__new (
                message_id TEXT PRIMARY KEY,
                thread_id TEXT NOT NULL,
                account_id TEXT NOT NULL,
                local_score INTEGER NOT NULL DEFAULT 0,
                local_flags_json TEXT NOT NULL DEFAULT '[]',
                ai_verdict_json TEXT,
                user_verdict TEXT,
                checked_at INTEGER NOT NULL,
                domain_intel_json TEXT,
                user_verdict_at INTEGER
            );
            """, ct).ConfigureAwait(false);

        using (var cmd = CreateCmd(conn, tx, $"""
            INSERT INTO scam_assessments__new(
                message_id, thread_id, account_id, local_score, local_flags_json,
                ai_verdict_json, user_verdict, checked_at, domain_intel_json, user_verdict_at)
            SELECT
                message_id, thread_id, account_id, {scoreExpr}, {flagsExpr},
                {aiVerdictJsonExpr}, {userVerdictExpr}, {checkedAtExpr}, {domainIntelExpr}, {userVerdictAtExpr}
            FROM scam_assessments;
            """))
        {
            _ = cmd.Parameters.AddWithValue("@now", nowMs);
            _ = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await ReplaceTableAsync(conn, tx, "scam_assessments", ct).ConfigureAwait(false);
    }

    static async Task RebuildSettingsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CancellationToken ct)
    {
        var cols = await GetTableColumnsAsync(conn, tx, "settings", ct).ConfigureAwait(false);
        string valueExpr = cols.Contains("value") ? "COALESCE(value, '')" : "''";
        string updatedAtExpr = cols.Contains("updated_at") ? "COALESCE(updated_at, 0)" : "0";

        await ExecAsync(conn, tx, $"""
            DROP TABLE IF EXISTS settings__new;
            CREATE TABLE settings__new (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL,
                updated_at INTEGER NOT NULL DEFAULT 0
            );
            INSERT INTO settings__new(key, value, updated_at)
            SELECT key, {valueExpr}, {updatedAtExpr}
            FROM settings;
            """, ct).ConfigureAwait(false);

        await ReplaceTableAsync(conn, tx, "settings", ct).ConfigureAwait(false);
    }

    static async Task MigrateLegacyEventsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        HashSet<string> tables,
        CancellationToken ct)
    {
        if (!tables.Contains("calendar_events"))
            return;

        using (var countCmd = CreateCmd(conn, tx, "SELECT COUNT(*) FROM events;"))
        {
            long existingCount = (long)(await countCmd.ExecuteScalarAsync(ct).ConfigureAwait(false) ?? 0L);
            if (existingCount > 0)
                return;
        }

        var cols = await GetTableColumnsAsync(conn, tx, "calendar_events", ct).ConfigureAwait(false);
        if (!cols.Contains("id") || !cols.Contains("calendar_id"))
            return;

        string titleExpr = cols.Contains("title") ? "COALESCE(title, '')" : "''";
        string startExpr = cols.Contains("start_ms") ? "COALESCE(start_ms, 0)" : "0";
        string endExpr = cols.Contains("end_ms") ? $"COALESCE(end_ms, {startExpr})" : startExpr;
        string attendeesExpr = cols.Contains("attendees_json")
            ? "attendees_json"
            : cols.Contains("attendee_emails_json")
                ? "attendee_emails_json"
                : "NULL";
        string allDayExpr = cols.Contains("is_all_day")
            ? "COALESCE(is_all_day, 0)"
            : cols.Contains("all_day")
                ? "COALESCE(all_day, 0)"
                : "0";
        string locationExpr = ColOr(cols, "location", "NULL");
        string descriptionExpr = ColOr(cols, "description", "NULL");
        string rruleExpr = ColOr(cols, "rrule", "NULL");

        var rows = new List<(string Id, string CalendarId, string Title, long StartMs, long EndMs, string AttendeesJson, long IsAllDay, string? Location, string? Description, string? RRule)>();
        using (var sel = CreateCmd(conn, tx, $"""
            SELECT id, calendar_id, {titleExpr}, {startExpr}, {endExpr}, {attendeesExpr}, {allDayExpr},
                   {locationExpr}, {descriptionExpr}, {rruleExpr}
            FROM calendar_events;
            """))
        using (var r = await sel.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                string? rawAttendees = r.IsDBNull(5) ? null : r.GetString(5);
                var emails = ParseLegacyStringList(rawAttendees, "email");
                rows.Add((
                    r.GetString(0),
                    r.GetString(1),
                    r.GetString(2),
                    r.GetInt64(3),
                    r.GetInt64(4),
                    SerializeStrings(emails),
                    r.GetInt64(6),
                    r.IsDBNull(7) ? null : r.GetString(7),
                    r.IsDBNull(8) ? null : r.GetString(8),
                    r.IsDBNull(9) ? null : r.GetString(9)));
            }
        }

        using var ins = CreateCmd(conn, tx, """
            INSERT OR IGNORE INTO events(id, calendar_id, title, start_ms, end_ms, attendee_emails_json, is_all_day, location, description, rrule)
            VALUES (@id, @calendar_id, @title, @start_ms, @end_ms, @attendee_emails_json, @is_all_day, @location, @description, @rrule);
            """);
        foreach (var (id, calendarId, title, startMs, endMs, attendeesJson, isAllDay, location, description, rrule) in rows)
        {
            ins.Parameters.Clear();
            _ = ins.Parameters.AddWithValue("@id", id);
            _ = ins.Parameters.AddWithValue("@calendar_id", calendarId);
            _ = ins.Parameters.AddWithValue("@title", title);
            _ = ins.Parameters.AddWithValue("@start_ms", startMs);
            _ = ins.Parameters.AddWithValue("@end_ms", endMs);
            _ = ins.Parameters.AddWithValue("@attendee_emails_json", attendeesJson);
            _ = ins.Parameters.AddWithValue("@is_all_day", isAllDay);
            _ = ins.Parameters.AddWithValue("@location", string.IsNullOrWhiteSpace(location) ? DBNull.Value : location);
            _ = ins.Parameters.AddWithValue("@description", string.IsNullOrWhiteSpace(description) ? DBNull.Value : description);
            _ = ins.Parameters.AddWithValue("@rrule", string.IsNullOrWhiteSpace(rrule) ? DBNull.Value : rrule);
            _ = await ins.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    static async Task BackfillEventMetadataFromLegacyTableAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        HashSet<string> tables,
        CancellationToken ct)
    {
        if (!tables.Contains("calendar_events"))
            return;

        var cols = await GetTableColumnsAsync(conn, tx, "calendar_events", ct).ConfigureAwait(false);
        if (!cols.Contains("id"))
            return;

        bool hasLocation = cols.Contains("location");
        bool hasDescription = cols.Contains("description");
        bool hasRRule = cols.Contains("rrule");
        if (!hasLocation && !hasDescription && !hasRRule)
            return;

        string locExpr = hasLocation ? "NULLIF(location, '')" : "NULL";
        string descExpr = hasDescription ? "NULLIF(description, '')" : "NULL";
        string rruleExpr = hasRRule ? "NULLIF(rrule, '')" : "NULL";

        var legacyRows = new List<(string Id, string? Location, string? Description, string? RRule)>();
        using (var sel = CreateCmd(conn, tx, $"SELECT id, {locExpr}, {descExpr}, {rruleExpr} FROM calendar_events;"))
        using (var r = await sel.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                string? loc = r.IsDBNull(1) ? null : r.GetString(1);
                string? desc = r.IsDBNull(2) ? null : r.GetString(2);
                string? rrule = r.IsDBNull(3) ? null : r.GetString(3);
                if (loc is null && desc is null && rrule is null)
                    continue;
                legacyRows.Add((r.GetString(0), loc, desc, rrule));
            }
        }

        if (legacyRows.Count == 0)
            return;

        using var upd = CreateCmd(conn, tx, """
            UPDATE events
            SET location = CASE WHEN location IS NULL OR location = '' THEN @location ELSE location END,
                description = CASE WHEN description IS NULL OR description = '' THEN @description ELSE description END,
                rrule = CASE WHEN rrule IS NULL OR rrule = '' THEN @rrule ELSE rrule END
            WHERE id = @id;
            """);
        foreach (var (id, location, description, rrule) in legacyRows)
        {
            upd.Parameters.Clear();
            _ = upd.Parameters.AddWithValue("@id", id);
            _ = upd.Parameters.AddWithValue("@location", location is null ? DBNull.Value : location);
            _ = upd.Parameters.AddWithValue("@description", description is null ? DBNull.Value : description);
            _ = upd.Parameters.AddWithValue("@rrule", rrule is null ? DBNull.Value : rrule);
            _ = await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    static async Task ReconcileLegacyCalendarIdsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CancellationToken ct)
    {
        var calCols = await GetTableColumnsAsync(conn, tx, "calendars", ct).ConfigureAwait(false);
        if (!calCols.Contains("id") || !calCols.Contains("account_id"))
            return;

        var legacyCals = new List<(string LegacyId, string AccountId, string CanonicalId, long IsVisible)>();
        var existingByAccount = new HashSet<(string AccountId, string Id)>();

        using (var sel = CreateCmd(conn, tx, "SELECT id, account_id, COALESCE(is_visible, 1) FROM calendars;"))
        using (var r = await sel.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                string id = r.GetString(0);
                string accountId = r.GetString(1);
                long isVisible = r.GetInt64(2);
                _ = existingByAccount.Add((accountId, id));

                string prefix = $"{accountId}::cal::";
                if (id.StartsWith(prefix, StringComparison.Ordinal) && id.Length > prefix.Length)
                {
                    string canonicalId = id[prefix.Length..];
                    legacyCals.Add((id, accountId, canonicalId, isVisible));
                }
            }
        }

        if (legacyCals.Count == 0)
            return;

        foreach (var (legacyId, accountId, canonicalId, isVisible) in legacyCals)
        {
            if (existingByAccount.Contains((accountId, canonicalId)))
            {
                if (isVisible == 0)
                {
                    using var visCmd = CreateCmd(conn, tx, "UPDATE calendars SET is_visible = 0 WHERE id = @canonicalId AND account_id = @accountId;");
                    _ = visCmd.Parameters.AddWithValue("@canonicalId", canonicalId);
                    _ = visCmd.Parameters.AddWithValue("@accountId", accountId);
                    _ = await visCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                using var delCmd = CreateCmd(conn, tx, "DELETE FROM calendars WHERE id = @legacyId;");
                _ = delCmd.Parameters.AddWithValue("@legacyId", legacyId);
                _ = await delCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            else
            {
                // Ensure the canonical ID doesn't collide with another account's calendar ID.
                bool takenGlobally;
                using (var chkCmd = CreateCmd(conn, tx, "SELECT 1 FROM calendars WHERE id = @canonicalId LIMIT 1;"))
                {
                    _ = chkCmd.Parameters.AddWithValue("@canonicalId", canonicalId);
                    takenGlobally = await chkCmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null;
                }
                if (takenGlobally)
                    continue;

                using (var insCmd = CreateCmd(conn, tx, """
                    INSERT INTO calendars(id, account_id, name, color, is_default, is_read_only, is_visible, description)
                    SELECT @canonicalId, account_id, name, color, is_default, is_read_only, is_visible, description
                    FROM calendars WHERE id = @legacyId;
                    """))
                {
                    _ = insCmd.Parameters.AddWithValue("@canonicalId", canonicalId);
                    _ = insCmd.Parameters.AddWithValue("@legacyId", legacyId);
                    _ = await insCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                using (var mvCmd = CreateCmd(conn, tx, "UPDATE events SET calendar_id = @canonicalId WHERE calendar_id = @legacyId;"))
                {
                    _ = mvCmd.Parameters.AddWithValue("@canonicalId", canonicalId);
                    _ = mvCmd.Parameters.AddWithValue("@legacyId", legacyId);
                    _ = await mvCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                using (var delCmd = CreateCmd(conn, tx, "DELETE FROM calendars WHERE id = @legacyId;"))
                {
                    _ = delCmd.Parameters.AddWithValue("@legacyId", legacyId);
                    _ = await delCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                _ = existingByAccount.Add((accountId, canonicalId));
            }
        }
    }

    static async Task ResetUnscopedSyncedCalendarEventsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CancellationToken ct)
    {
        var syncedAccountIds = new List<string>();
        using (var sel = CreateCmd(conn, tx, "SELECT DISTINCT account_id FROM sync_cursors WHERE scope = 'calendar';"))
        using (var r = await sel.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                if (!r.IsDBNull(0))
                    syncedAccountIds.Add(r.GetString(0));
            }
        }

        if (syncedAccountIds.Count == 0)
            return;

        foreach (string accountId in syncedAccountIds)
        {
            using (var delEvents = CreateCmd(conn, tx, """
                DELETE FROM events
                WHERE calendar_id IN (SELECT id FROM calendars WHERE account_id = @accountId)
                  AND id NOT LIKE 'ev-%'
                  AND substr(id, 1, length(calendar_id) + 6) != (calendar_id || '::ev::');
                """))
            {
                _ = delEvents.Parameters.AddWithValue("@accountId", accountId);
                _ = await delEvents.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            using var delCursor = CreateCmd(conn, tx, "DELETE FROM sync_cursors WHERE account_id = @accountId AND scope = 'calendar';");
            _ = delCursor.Parameters.AddWithValue("@accountId", accountId);
            _ = await delCursor.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    static async Task MigrateLegacyDomainIntelAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        HashSet<string> tables,
        long nowMs,
        CancellationToken ct)
    {
        if (!tables.Contains("domain_intel_cache"))
            return;

        var cols = await GetTableColumnsAsync(conn, tx, "domain_intel_cache", ct).ConfigureAwait(false);
        if (!cols.Contains("domain"))
            return;

        string ageExpr = cols.Contains("age_days") ? "COALESCE(age_days, 0)" : "0";
        string regExpr = cols.Contains("registrar") ? "COALESCE(registrar, '')" : "''";
        string mxExpr = cols.Contains("has_mx_record") ? "COALESCE(has_mx_record, 0)" : "0";
        string webExpr = cols.Contains("has_web_record") ? "COALESCE(has_web_record, 0)" : "0";
        string espExpr = cols.Contains("esp_hint") ? "COALESCE(esp_hint, '')" : "''";
        string updatedExpr = cols.Contains("updated_at")
            ? "COALESCE(updated_at, @now)"
            : cols.Contains("checked_at")
                ? "COALESCE(checked_at, @now)"
                : "@now";

        using var cmd = CreateCmd(conn, tx, $"""
            INSERT OR IGNORE INTO domain_intel(
                domain, age_days, registrar, has_mx_record, has_web_record, esp_hint, updated_at)
            SELECT
                domain, {ageExpr}, {regExpr}, {mxExpr}, {webExpr}, {espExpr}, {updatedExpr}
            FROM domain_intel_cache;
            """);
        _ = cmd.Parameters.AddWithValue("@now", nowMs);
        _ = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    static async Task MigrateLegacyBlocklistAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        HashSet<string> tables,
        long nowMs,
        CancellationToken ct)
    {
        if (!tables.Contains("scam_blocked_entries"))
            return;

        var cols = await GetTableColumnsAsync(conn, tx, "scam_blocked_entries", ct).ConfigureAwait(false);
        if (!cols.Contains("kind") || !cols.Contains("value"))
            return;

        string reasonExpr = cols.Contains("reason") ? "COALESCE(reason, '')" : "''";
        string createdExpr = cols.Contains("created_at") ? "COALESCE(created_at, @now)" : "@now";
        string remoteRuleExpr = cols.Contains("remote_rule_id") ? "NULLIF(remote_rule_id, '')" : "NULL";

        using var cmd = CreateCmd(conn, tx, $"""
            INSERT OR IGNORE INTO blocklist(kind, value, reason, created_at, remote_rule_id)
            SELECT kind, value, {reasonExpr}, {createdExpr}, {remoteRuleExpr}
            FROM scam_blocked_entries;
            """);
        _ = cmd.Parameters.AddWithValue("@now", nowMs);
        _ = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    static async Task MigrateLegacySyncCursorsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        HashSet<string> tables,
        CancellationToken ct)
    {
        if (!tables.Contains("sync_state"))
            return;

        var cols = await GetTableColumnsAsync(conn, tx, "sync_state", ct).ConfigureAwait(false);
        if (!cols.Contains("account_id") || !cols.Contains("scope"))
            return;

        string cursorExpr = cols.Contains("cursor") ? "COALESCE(cursor, '')" : "''";
        await ExecAsync(conn, tx, $"""
            INSERT OR IGNORE INTO sync_cursors(account_id, scope, cursor)
            SELECT account_id, scope, {cursorExpr}
            FROM sync_state;
            """, ct).ConfigureAwait(false);
    }

    static async Task EnsureCanonicalColumnsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CancellationToken ct)
    {
        await EnsureColumnAsync(conn, tx, "accounts", "caldav_url", "TEXT", ct).ConfigureAwait(false);
        await EnsureColumnAsync(conn, tx, "accounts", "carddav_url", "TEXT", ct).ConfigureAwait(false);
        await EnsureColumnAsync(conn, tx, "accounts", "username", "TEXT", ct).ConfigureAwait(false);
        await EnsureColumnAsync(conn, tx, "accounts", "enabled", "INTEGER NOT NULL DEFAULT 1", ct).ConfigureAwait(false);
        await EnsureColumnAsync(conn, tx, "accounts", "created_at", "INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);
        await EnsureColumnAsync(conn, tx, "accounts", "updated_at", "INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);
        await EnsureColumnAsync(conn, tx, "accounts", "last_synced_at", "INTEGER", ct).ConfigureAwait(false);
        await EnsureColumnAsync(conn, tx, "accounts", "last_error", "TEXT", ct).ConfigureAwait(false);
        await EnsureColumnAsync(conn, tx, "accounts", "supports_jmap", "INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);
        await EnsureColumnAsync(conn, tx, "accounts", "supports_caldav", "INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);
        await EnsureColumnAsync(conn, tx, "accounts", "supports_carddav", "INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);

        await EnsureColumnAsync(conn, tx, "identities", "signature", "TEXT NOT NULL DEFAULT ''", ct).ConfigureAwait(false);
        await EnsureColumnAsync(conn, tx, "identities", "may_send", "INTEGER NOT NULL DEFAULT 1", ct).ConfigureAwait(false);

        await EnsureColumnAsync(conn, tx, "mailboxes", "parent_id", "TEXT", ct).ConfigureAwait(false);
        await EnsureColumnAsync(conn, tx, "mailboxes", "is_subscribed", "INTEGER NOT NULL DEFAULT 1", ct).ConfigureAwait(false);

        await EnsureColumnAsync(conn, tx, "threads", "labels_json", "TEXT NOT NULL DEFAULT '[]'", ct).ConfigureAwait(false);

        await EnsureColumnAsync(conn, tx, "messages", "body_html", "TEXT", ct).ConfigureAwait(false);
        await EnsureColumnAsync(conn, tx, "messages", "has_list_unsubscribe", "INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);
        await EnsureColumnAsync(conn, tx, "messages", "has_attachments", "INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);
        await EnsureColumnAsync(conn, tx, "messages", "auth_results", "TEXT NOT NULL DEFAULT ''", ct).ConfigureAwait(false);
        await EnsureColumnAsync(conn, tx, "messages", "labels_json", "TEXT NOT NULL DEFAULT '[]'", ct).ConfigureAwait(false);
        await EnsureColumnAsync(conn, tx, "messages", "attachments_json", "TEXT NOT NULL DEFAULT '[]'", ct).ConfigureAwait(false);
        await EnsureColumnAsync(conn, tx, "messages", "link_hosts_json", "TEXT NOT NULL DEFAULT '[]'", ct).ConfigureAwait(false);
        await EnsureColumnAsync(conn, tx, "messages", "local_scam_score", "INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);

        await EnsureColumnAsync(conn, tx, "drafts", "thread_id", "TEXT", ct).ConfigureAwait(false);
        await EnsureColumnAsync(conn, tx, "drafts", "scheduled_send_at", "INTEGER", ct).ConfigureAwait(false);

        await EnsureColumnAsync(conn, tx, "outbox_ops", "next_attempt_at", "INTEGER", ct).ConfigureAwait(false);
        await EnsureColumnAsync(conn, tx, "outbox_ops", "last_error", "TEXT", ct).ConfigureAwait(false);

        await EnsureColumnAsync(conn, tx, "calendars", "is_visible", "INTEGER NOT NULL DEFAULT 1", ct).ConfigureAwait(false);
        await EnsureColumnAsync(conn, tx, "calendars", "description", "TEXT", ct).ConfigureAwait(false);

        await EnsureColumnAsync(conn, tx, "events", "location", "TEXT", ct).ConfigureAwait(false);
        await EnsureColumnAsync(conn, tx, "events", "description", "TEXT", ct).ConfigureAwait(false);
        await EnsureColumnAsync(conn, tx, "events", "rrule", "TEXT", ct).ConfigureAwait(false);

        await EnsureColumnAsync(conn, tx, "address_books", "description", "TEXT", ct).ConfigureAwait(false);

        await EnsureColumnAsync(conn, tx, "contacts", "groups_json", "TEXT NOT NULL DEFAULT '[]'", ct).ConfigureAwait(false);

        await EnsureColumnAsync(conn, tx, "scam_assessments", "domain_intel_json", "TEXT", ct).ConfigureAwait(false);
        await EnsureColumnAsync(conn, tx, "scam_assessments", "user_verdict_at", "INTEGER", ct).ConfigureAwait(false);

        await EnsureColumnAsync(conn, tx, "settings", "updated_at", "INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);

        await EnsureColumnAsync(conn, tx, "installed_packs", "spec_yaml", "TEXT", ct).ConfigureAwait(false);
        await EnsureColumnAsync(conn, tx, "installed_packs", "is_custom", "INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);
        await EnsureColumnAsync(conn, tx, "installed_packs", "deleted", "INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);

        await EnsureColumnAsync(conn, tx, "error_logs", "account_id", "TEXT", ct).ConfigureAwait(false);
        await EnsureColumnAsync(conn, tx, "error_logs", "severity", "TEXT NOT NULL DEFAULT 'error'", ct).ConfigureAwait(false);
    }

    static async Task BackfillBodyHtmlFromV0BackupAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string dbPath,
        CancellationToken ct)
    {
        string backupPath = $"{dbPath}.pre-migration-v0.bak";
        if (!File.Exists(backupPath))
            return;

        using (var countCmd = CreateCmd(conn, tx, "SELECT COUNT(*) FROM messages WHERE body_html IS NOT NULL AND body_html != '';"))
        {
            object? existing = await countCmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
            if (existing is long l && l > 0)
                return;
        }

        var backfillRows = new List<(string Id, string BodyHtml)>();
        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = backupPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        };

        try
        {
            await using var bakConn = new SqliteConnection(csb.ToString());
            await bakConn.OpenAsync(ct).ConfigureAwait(false);

            var bakCols = await GetTableColumnsAsync(bakConn, null, "messages", ct).ConfigureAwait(false);
            if (!bakCols.Contains("id") || !bakCols.Contains("body_html"))
                return;

            using var sel = CreateCmd(bakConn, null, "SELECT id, body_html FROM messages WHERE body_html IS NOT NULL AND body_html != '';");
            using var r = await sel.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                if (!r.IsDBNull(0) && !r.IsDBNull(1))
                    backfillRows.Add((r.GetString(0), r.GetString(1)));
            }
        }
        catch (SqliteException)
        {
            return;
        }

        if (backfillRows.Count == 0)
            return;

        using var upd = CreateCmd(conn, tx, "UPDATE messages SET body_html = @body_html WHERE id = @id AND (body_html IS NULL OR body_html = '');");
        foreach (var (id, bodyHtml) in backfillRows)
        {
            upd.Parameters.Clear();
            _ = upd.Parameters.AddWithValue("@id", id);
            _ = upd.Parameters.AddWithValue("@body_html", bodyHtml);
            _ = await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    static async Task EnsureColumnAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string table,
        string column,
        string definition,
        CancellationToken ct)
    {
        var cols = await GetTableColumnsAsync(conn, tx, table, ct).ConfigureAwait(false);
        if (cols.Count == 0 || cols.Contains(column))
            return;

        await ExecAsync(conn, tx, $"ALTER TABLE \"{table}\" ADD COLUMN \"{column}\" {definition};", ct).ConfigureAwait(false);
    }

    static async Task ReplaceTableAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string table,
        CancellationToken ct) => await ExecAsync(conn, tx, $"DROP TABLE \"{table}\"; ALTER TABLE \"{table}__new\" RENAME TO \"{table}\";", ct)
            .ConfigureAwait(false);

    static async Task RecordMigrationAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string description,
        long appliedAtMs,
        CancellationToken ct)
    {
        using var cmd = CreateCmd(conn, tx, """
            INSERT OR REPLACE INTO schema_migrations(version, description, applied_at)
            VALUES (@version, @description, @applied_at);
            """);
        _ = cmd.Parameters.AddWithValue("@version", CurrentSchemaVersion);
        _ = cmd.Parameters.AddWithValue("@description", description);
        _ = cmd.Parameters.AddWithValue("@applied_at", appliedAtMs);
        _ = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    static async Task<bool> HasRecordedMigrationVersionAsync(
        SqliteConnection conn,
        int version,
        CancellationToken ct)
    {
        using var cmd = CreateCmd(conn, null, "SELECT 1 FROM schema_migrations WHERE version >= @v LIMIT 1;");
        _ = cmd.Parameters.AddWithValue("@v", version);
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null;
    }

    static async Task<long> GetUserVersionAsync(SqliteConnection conn, CancellationToken ct)
    {
        using var cmd = CreateCmd(conn, null, "PRAGMA user_version;");
        object? result = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return result is long l ? l : 0L;
    }

    static Task SetUserVersionAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        int version,
        CancellationToken ct)
        => ExecAsync(conn, tx, $"PRAGMA user_version = {version};", ct);

    static async Task<HashSet<string>> GetExistingTablesAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        CancellationToken ct)
    {
        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var cmd = CreateCmd(conn, tx, "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%';");
        using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
            _ = tables.Add(r.GetString(0));
        return tables;
    }

    static async Task<HashSet<string>> GetTableColumnsAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        string tableName,
        CancellationToken ct)
    {
        var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var cmd = CreateCmd(conn, tx, $"PRAGMA table_info(\"{tableName}\");");
        using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
            _ = cols.Add(r.GetString(1));
        return cols;
    }

    static List<string> ParseLegacyStringList(string? rawJson, params string[] objectKeys)
    {
        var items = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(rawJson))
            return items;

        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return items;

            foreach (var elem in doc.RootElement.EnumerateArray())
            {
                string? extracted = null;
                if (elem.ValueKind == JsonValueKind.String)
                {
                    extracted = elem.GetString();
                }
                else if (elem.ValueKind == JsonValueKind.Object)
                {
                    foreach (string key in objectKeys)
                    {
                        foreach (var prop in elem.EnumerateObject())
                        {
                            if (!string.Equals(prop.Name, key, StringComparison.OrdinalIgnoreCase))
                                continue;
                            if (prop.Value.ValueKind == JsonValueKind.String)
                            {
                                extracted = prop.Value.GetString();
                                break;
                            }
                        }
                        if (!string.IsNullOrWhiteSpace(extracted))
                            break;
                    }
                }

                string? trimmed = extracted?.Trim();
                if (!string.IsNullOrEmpty(trimmed) && seen.Add(trimmed))
                    items.Add(trimmed);
            }
        }
        catch (JsonException)
        {
            // Ignore malformed legacy JSON blobs and fall back cleanly.
        }

        return items;
    }

    static string ColOr(HashSet<string> cols, string colName, string fallbackSql)
        => cols.Contains(colName) ? colName : fallbackSql;

    static string SerializeStrings(IReadOnlyList<string> values)
        => JsonSerializer.Serialize(values, DataJsonContext.Default.IReadOnlyListString);

    static SqliteCommand CreateCmd(SqliteConnection conn, SqliteTransaction? tx, string sql)
    {
        var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        return cmd;
    }

    static async Task ExecAsync(SqliteConnection conn, SqliteTransaction? tx, string sql, CancellationToken ct)
    {
        using var cmd = CreateCmd(conn, tx, sql);
        _ = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Best-effort cleanup of temp backup file.
        }
    }
}
