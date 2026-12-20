using System.Globalization;
using System.Text;
using System.Text.Json;
using Mailien.Domain;
using Mailien.Domain.Contracts;
using Microsoft.Data.Sqlite;

namespace Mailien.Data;

public sealed class LocalDbStore : ILocalStore, IDisposable, IAsyncDisposable
{
    private const int MaxErrorLogs = 500;

    private readonly string _dbPath;
    private readonly bool _isMemory;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private SqliteConnection? _connection;
    private bool _initialized;
    private bool _disposed;

    public event Action? DataChanged;

    public string DbPath => _dbPath;

    public LocalDbStore(string? dbPath = null)
    {
        if (string.IsNullOrWhiteSpace(dbPath) ||
            string.Equals(dbPath.Trim(), ":memory:", StringComparison.OrdinalIgnoreCase))
        {
            _dbPath = ":memory:";
            _isMemory = true;
        }
        else
        {
            _dbPath = Path.GetFullPath(dbPath);
            _isMemory = false;
        }
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureOpenLockedAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<T> ExecuteReadAsync<T>(
        Func<SqliteConnection, CancellationToken, Task<T>> reader,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var conn = await EnsureOpenLockedAsync(ct).ConfigureAwait(false);
            return await reader(conn, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public static string BuildFtsPrefixQuery(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        var parts = raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var tokens = new List<string>(parts.Length);
        foreach (var part in parts)
        {
            var sanitized = part.Replace("\0", string.Empty, StringComparison.Ordinal)
                .Replace("\"", "\"\"", StringComparison.Ordinal);
            if (sanitized.Length == 0)
                continue;
            // Skip tokens that contain no letter or digit (pure punctuation like "!" or "--").
            if (!sanitized.Any(char.IsLetterOrDigit))
                continue;
            tokens.Add($"\"{sanitized}\"*");
        }
        return string.Join(" AND ", tokens);
    }

    public static string EscapeLikePattern(string value) =>
        value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);

    private async Task<SqliteConnection> EnsureOpenLockedAsync(CancellationToken ct)
    {
        if (_initialized && _connection is not null)
            return _connection;

        if (!_isMemory)
        {
            var dir = Path.GetDirectoryName(_dbPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
        }

        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = _isMemory ? SqliteOpenMode.Memory : SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Default,
            Pooling = false
        };

        var conn = new SqliteConnection(csb.ToString());
        await conn.OpenAsync(ct).ConfigureAwait(false);

        await ExecAsync(conn, null, "PRAGMA foreign_keys = ON;", ct).ConfigureAwait(false);
        await ExecAsync(conn, null, "PRAGMA busy_timeout = 5000;", ct).ConfigureAwait(false);
        if (!_isMemory)
        {
            await ExecAsync(conn, null, "PRAGMA journal_mode = WAL;", ct).ConfigureAwait(false);
            await ExecAsync(conn, null, "PRAGMA synchronous = NORMAL;", ct).ConfigureAwait(false);
        }

        await InitSchemaAsync(conn, ct).ConfigureAwait(false);

        _connection = conn;
        _initialized = true;
        return conn;
    }

    private static async Task InitSchemaAsync(SqliteConnection conn, CancellationToken ct)
    {
        const string schema = """
            CREATE TABLE IF NOT EXISTS accounts (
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
            CREATE INDEX IF NOT EXISTS idx_identities_account ON identities(account_id);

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
            CREATE INDEX IF NOT EXISTS idx_mailboxes_account ON mailboxes(account_id);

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
            CREATE INDEX IF NOT EXISTS idx_threads_account_date ON threads(account_id, last_message_at DESC);
            CREATE INDEX IF NOT EXISTS idx_threads_date ON threads(last_message_at DESC);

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
            CREATE INDEX IF NOT EXISTS idx_messages_thread_date ON messages(thread_id, date_ms ASC);
            CREATE INDEX IF NOT EXISTS idx_messages_account_date ON messages(account_id, date_ms DESC);
            CREATE INDEX IF NOT EXISTS idx_messages_from_email ON messages(from_email);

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
            CREATE INDEX IF NOT EXISTS idx_drafts_account ON drafts(account_id, updated_at DESC);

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
            CREATE INDEX IF NOT EXISTS idx_outbox_status ON outbox_ops(status, next_attempt_at, created_at);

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
            CREATE INDEX IF NOT EXISTS idx_calendars_account ON calendars(account_id);

            CREATE TABLE IF NOT EXISTS events (
                id TEXT PRIMARY KEY,
                calendar_id TEXT NOT NULL REFERENCES calendars(id) ON DELETE CASCADE,
                title TEXT NOT NULL,
                start_ms INTEGER NOT NULL,
                end_ms INTEGER NOT NULL,
                attendee_emails_json TEXT NOT NULL DEFAULT '[]',
                is_all_day INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS idx_events_range ON events(start_ms, end_ms);
            CREATE INDEX IF NOT EXISTS idx_events_calendar ON events(calendar_id);

            CREATE TABLE IF NOT EXISTS address_books (
                id TEXT PRIMARY KEY,
                account_id TEXT NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
                name TEXT NOT NULL,
                is_default INTEGER NOT NULL DEFAULT 0,
                is_read_only INTEGER NOT NULL DEFAULT 0,
                description TEXT
            );
            CREATE INDEX IF NOT EXISTS idx_address_books_account ON address_books(account_id);

            CREATE TABLE IF NOT EXISTS contacts (
                id TEXT PRIMARY KEY,
                address_book_id TEXT REFERENCES address_books(id) ON DELETE CASCADE,
                display_name TEXT NOT NULL DEFAULT '',
                emails_json TEXT NOT NULL DEFAULT '[]',
                groups_json TEXT NOT NULL DEFAULT '[]'
            );
            CREATE INDEX IF NOT EXISTS idx_contacts_book ON contacts(address_book_id);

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
            CREATE INDEX IF NOT EXISTS idx_scam_assessments_checked ON scam_assessments(checked_at DESC);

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
            CREATE INDEX IF NOT EXISTS idx_annotations_ns ON annotations(namespace, updated_at DESC);

            CREATE TABLE IF NOT EXISTS spec_revisions (
                id TEXT PRIMARY KEY,
                spec_yaml TEXT NOT NULL,
                sha256 TEXT NOT NULL,
                source TEXT NOT NULL,
                summary TEXT,
                created_at INTEGER NOT NULL,
                is_active INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS idx_spec_revisions_created ON spec_revisions(created_at DESC);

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

            CREATE TABLE IF NOT EXISTS installed_packs (
                slug TEXT PRIMARY KEY,
                version TEXT NOT NULL,
                sha256 TEXT NOT NULL,
                enabled INTEGER NOT NULL DEFAULT 1,
                updated_at INTEGER NOT NULL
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
            CREATE INDEX IF NOT EXISTS idx_error_logs_created ON error_logs(created_at DESC);
            """;

        await ExecAsync(conn, null, schema, ct).ConfigureAwait(false);
    }

    private void RaiseDataChanged() => DataChanged?.Invoke();

    // --- Accounts ---

    public async Task<IReadOnlyList<AccountRecord>> GetAccountsAsync(CancellationToken ct = default)
        => await ReadAsync(async (conn, token) =>
        {
            const string sql = """
                SELECT id, email, display_name, provider, server_url, username, enabled,
                       created_at, updated_at, last_synced_at, last_error,
                       supports_jmap, supports_caldav, supports_carddav
                FROM accounts ORDER BY created_at ASC, id ASC;
                """;
            using var cmd = CreateCmd(conn, null, sql);
            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            var list = new List<AccountRecord>();
            while (await reader.ReadAsync(token).ConfigureAwait(false))
                list.Add(ReadAccount(reader));
            return (IReadOnlyList<AccountRecord>)list;
        }, ct).ConfigureAwait(false);

    public async Task<AccountRecord?> GetAccountAsync(string accountId, CancellationToken ct = default)
        => await ReadAsync(async (conn, token) =>
        {
            const string sql = """
                SELECT id, email, display_name, provider, server_url, username, enabled,
                       created_at, updated_at, last_synced_at, last_error,
                       supports_jmap, supports_caldav, supports_carddav
                FROM accounts WHERE id = @id;
                """;
            using var cmd = CreateCmd(conn, null, sql);
            cmd.Parameters.AddWithValue("@id", accountId);
            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            return await reader.ReadAsync(token).ConfigureAwait(false) ? ReadAccount(reader) : null;
        }, ct).ConfigureAwait(false);

    public async Task UpsertAccountAsync(AccountRecord account, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        await WriteAsync(async (conn, tx, token) =>
        {
            const string sql = """
                INSERT INTO accounts(
                    id, email, display_name, provider, server_url, username, enabled,
                    created_at, updated_at, last_synced_at, last_error,
                    supports_jmap, supports_caldav, supports_carddav)
                VALUES (
                    @id, @email, @display_name, @provider, @server_url, @username, @enabled,
                    @created_at, @updated_at, @last_synced_at, @last_error,
                    @supports_jmap, @supports_caldav, @supports_carddav)
                ON CONFLICT(id) DO UPDATE SET
                    email = excluded.email,
                    display_name = excluded.display_name,
                    provider = excluded.provider,
                    server_url = excluded.server_url,
                    username = excluded.username,
                    enabled = excluded.enabled,
                    updated_at = excluded.updated_at,
                    last_synced_at = excluded.last_synced_at,
                    last_error = excluded.last_error,
                    supports_jmap = excluded.supports_jmap,
                    supports_caldav = excluded.supports_caldav,
                    supports_carddav = excluded.supports_carddav;
                """;
            using var cmd = CreateCmd(conn, tx, sql);
            cmd.Parameters.AddWithValue("@id", account.Id);
            cmd.Parameters.AddWithValue("@email", account.Email);
            cmd.Parameters.AddWithValue("@display_name", account.DisplayName);
            cmd.Parameters.AddWithValue("@provider", account.Provider);
            cmd.Parameters.AddWithValue("@server_url", DbVal(account.ServerUrl));
            cmd.Parameters.AddWithValue("@username", DbVal(account.Username));
            cmd.Parameters.AddWithValue("@enabled", account.Enabled ? 1 : 0);
            cmd.Parameters.AddWithValue("@created_at", account.CreatedAt.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("@updated_at", account.UpdatedAt.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("@last_synced_at", account.LastSyncedAt.HasValue ? account.LastSyncedAt.Value.ToUnixTimeMilliseconds() : DBNull.Value);
            cmd.Parameters.AddWithValue("@last_error", DbVal(account.LastError));
            cmd.Parameters.AddWithValue("@supports_jmap", account.SupportsJmap ? 1 : 0);
            cmd.Parameters.AddWithValue("@supports_caldav", account.SupportsCalDav ? 1 : 0);
            cmd.Parameters.AddWithValue("@supports_carddav", account.SupportsCardDav ? 1 : 0);
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task DeleteAccountAsync(string accountId, CancellationToken ct = default)
    {
        await WriteAsync(async (conn, tx, token) =>
        {
            using (var ftsCmd = CreateCmd(conn, tx, """
                DELETE FROM messages_fts
                WHERE message_id IN (SELECT id FROM messages WHERE account_id = @id);
                """))
            {
                ftsCmd.Parameters.AddWithValue("@id", accountId);
                await ftsCmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            using (var curCmd = CreateCmd(conn, tx, "DELETE FROM sync_cursors WHERE account_id = @id;"))
            {
                curCmd.Parameters.AddWithValue("@id", accountId);
                await curCmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            using var cmd = CreateCmd(conn, tx, "DELETE FROM accounts WHERE id = @id;");
            cmd.Parameters.AddWithValue("@id", accountId);
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    // --- Identities ---

    public async Task<IReadOnlyList<IdentityRecord>> GetIdentitiesAsync(string accountId, CancellationToken ct = default)
        => await ReadAsync(async (conn, token) =>
        {
            const string sql = """
                SELECT id, account_id, email, name, reply_to, signature, is_default, may_send
                FROM identities WHERE account_id = @account_id
                ORDER BY is_default DESC, email ASC, id ASC;
                """;
            using var cmd = CreateCmd(conn, null, sql);
            cmd.Parameters.AddWithValue("@account_id", accountId);
            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            var list = new List<IdentityRecord>();
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                list.Add(new IdentityRecord(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    ReadOptString(reader, 4),
                    reader.GetString(5),
                    reader.GetInt64(6) != 0,
                    reader.GetInt64(7) != 0));
            }
            return (IReadOnlyList<IdentityRecord>)list;
        }, ct).ConfigureAwait(false);

    public async Task UpsertIdentityAsync(IdentityRecord identity, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(identity);
        await WriteAsync(async (conn, tx, token) =>
        {
            const string sql = """
                INSERT INTO identities(id, account_id, email, name, reply_to, signature, is_default, may_send)
                VALUES (@id, @account_id, @email, @name, @reply_to, @signature, @is_default, @may_send)
                ON CONFLICT(id) DO UPDATE SET
                    account_id = excluded.account_id,
                    email = excluded.email,
                    name = excluded.name,
                    reply_to = excluded.reply_to,
                    signature = excluded.signature,
                    is_default = excluded.is_default,
                    may_send = excluded.may_send;
                """;
            using var cmd = CreateCmd(conn, tx, sql);
            cmd.Parameters.AddWithValue("@id", identity.Id);
            cmd.Parameters.AddWithValue("@account_id", identity.AccountId);
            cmd.Parameters.AddWithValue("@email", identity.Email);
            cmd.Parameters.AddWithValue("@name", identity.Name);
            cmd.Parameters.AddWithValue("@reply_to", DbVal(identity.ReplyTo));
            cmd.Parameters.AddWithValue("@signature", identity.Signature);
            cmd.Parameters.AddWithValue("@is_default", identity.IsDefault ? 1 : 0);
            cmd.Parameters.AddWithValue("@may_send", identity.MaySend ? 1 : 0);
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task DeleteIdentityAsync(string identityId, CancellationToken ct = default)
        => await WriteAsync(async (conn, tx, token) =>
        {
            using var cmd = CreateCmd(conn, tx, "DELETE FROM identities WHERE id = @id;");
            cmd.Parameters.AddWithValue("@id", identityId);
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

    // --- Mailboxes ---

    public async Task<IReadOnlyList<MailboxRecord>> GetMailboxesAsync(string accountId, CancellationToken ct = default)
        => await ReadAsync(async (conn, token) =>
        {
            const string sql = """
                SELECT id, account_id, name, parent_id, role, total_count, unread_count, sort_order, is_subscribed
                FROM mailboxes WHERE account_id = @account_id
                ORDER BY sort_order ASC, name ASC, id ASC;
                """;
            using var cmd = CreateCmd(conn, null, sql);
            cmd.Parameters.AddWithValue("@account_id", accountId);
            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            var list = new List<MailboxRecord>();
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                list.Add(new MailboxRecord(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    ReadOptString(reader, 3),
                    ReadOptString(reader, 4),
                    (int)reader.GetInt64(5),
                    (int)reader.GetInt64(6),
                    (uint)Math.Max(0, reader.GetInt64(7)),
                    reader.GetInt64(8) != 0));
            }
            return (IReadOnlyList<MailboxRecord>)list;
        }, ct).ConfigureAwait(false);

    public async Task UpsertMailboxesAsync(IReadOnlyList<MailboxRecord> mailboxes, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(mailboxes);
        if (mailboxes.Count == 0)
            return;
        await WriteAsync(async (conn, tx, token) =>
        {
            const string sql = """
                INSERT INTO mailboxes(id, account_id, name, parent_id, role, total_count, unread_count, sort_order, is_subscribed)
                VALUES (@id, @account_id, @name, @parent_id, @role, @total_count, @unread_count, @sort_order, @is_subscribed)
                ON CONFLICT(id) DO UPDATE SET
                    account_id = excluded.account_id,
                    name = excluded.name,
                    parent_id = excluded.parent_id,
                    role = excluded.role,
                    total_count = excluded.total_count,
                    unread_count = excluded.unread_count,
                    sort_order = excluded.sort_order,
                    is_subscribed = excluded.is_subscribed;
                """;
            using var cmd = CreateCmd(conn, tx, sql);
            foreach (var mb in mailboxes)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("@id", mb.Id);
                cmd.Parameters.AddWithValue("@account_id", mb.AccountId);
                cmd.Parameters.AddWithValue("@name", mb.Name);
                cmd.Parameters.AddWithValue("@parent_id", DbVal(mb.ParentId));
                cmd.Parameters.AddWithValue("@role", DbVal(mb.Role));
                cmd.Parameters.AddWithValue("@total_count", mb.TotalCount);
                cmd.Parameters.AddWithValue("@unread_count", mb.UnreadCount);
                cmd.Parameters.AddWithValue("@sort_order", (long)mb.SortOrder);
                cmd.Parameters.AddWithValue("@is_subscribed", mb.IsSubscribed ? 1 : 0);
                await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);
    }

    public async Task DeleteMailboxAsync(string mailboxId, CancellationToken ct = default)
        => await WriteAsync(async (conn, tx, token) =>
        {
            using var cmd = CreateCmd(conn, tx, "DELETE FROM mailboxes WHERE id = @id;");
            cmd.Parameters.AddWithValue("@id", mailboxId);
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

    // --- Messages ---

    public async Task<MessageRecord?> GetMessageAsync(string messageId, CancellationToken ct = default)
        => await ReadAsync(async (conn, token) =>
        {
            const string sql = """
                SELECT id, account_id, thread_id, from_name, from_email, to_json, cc_json,
                       subject, snippet, body_text, date_ms, is_read, is_starred,
                       has_list_unsubscribe, auth_results, labels_json, attachments_json,
                       link_hosts_json, local_scam_score
                FROM messages WHERE id = @id;
                """;
            using var cmd = CreateCmd(conn, null, sql);
            cmd.Parameters.AddWithValue("@id", messageId);
            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            return await reader.ReadAsync(token).ConfigureAwait(false) ? ReadMessage(reader) : null;
        }, ct).ConfigureAwait(false);

    public async Task<IReadOnlyList<MessageRecord>> GetMessagesByThreadAsync(string threadId, CancellationToken ct = default)
        => await ReadAsync(async (conn, token) =>
        {
            const string sql = """
                SELECT id, account_id, thread_id, from_name, from_email, to_json, cc_json,
                       subject, snippet, body_text, date_ms, is_read, is_starred,
                       has_list_unsubscribe, auth_results, labels_json, attachments_json,
                       link_hosts_json, local_scam_score
                FROM messages WHERE thread_id = @thread_id
                ORDER BY date_ms ASC, id ASC;
                """;
            using var cmd = CreateCmd(conn, null, sql);
            cmd.Parameters.AddWithValue("@thread_id", threadId);
            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            var list = new List<MessageRecord>();
            while (await reader.ReadAsync(token).ConfigureAwait(false))
                list.Add(ReadMessage(reader));
            return (IReadOnlyList<MessageRecord>)list;
        }, ct).ConfigureAwait(false);

    public async Task UpsertMessagesAsync(IReadOnlyList<MessageRecord> messages, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (messages.Count == 0)
            return;

        await WriteAsync(async (conn, tx, token) =>
        {
            var touchedThreads = new HashSet<string>(StringComparer.Ordinal);
            const string ensureThreadSql = """
                INSERT OR IGNORE INTO threads(
                    id, account_id, subject, snippet, message_count, unread_count,
                    is_starred, has_attachments, last_message_at, labels_json)
                VALUES (@id, @account_id, @subject, @snippet, 0, 0, 0, 0, @date_ms, @labels_json);
                """;
            const string upsertMsgSql = """
                INSERT INTO messages(
                    id, account_id, thread_id, from_name, from_email, to_json, cc_json,
                    subject, snippet, body_text, date_ms, is_read, is_starred,
                    has_list_unsubscribe, has_attachments, auth_results, labels_json,
                    attachments_json, link_hosts_json, local_scam_score)
                VALUES (
                    @id, @account_id, @thread_id, @from_name, @from_email, @to_json, @cc_json,
                    @subject, @snippet, @body_text, @date_ms, @is_read, @is_starred,
                    @has_list_unsubscribe, @has_attachments, @auth_results, @labels_json,
                    @attachments_json, @link_hosts_json, @local_scam_score)
                ON CONFLICT(id) DO UPDATE SET
                    account_id = excluded.account_id,
                    thread_id = excluded.thread_id,
                    from_name = excluded.from_name,
                    from_email = excluded.from_email,
                    to_json = excluded.to_json,
                    cc_json = excluded.cc_json,
                    subject = excluded.subject,
                    snippet = excluded.snippet,
                    body_text = excluded.body_text,
                    date_ms = excluded.date_ms,
                    is_read = excluded.is_read,
                    is_starred = excluded.is_starred,
                    has_list_unsubscribe = excluded.has_list_unsubscribe,
                    has_attachments = excluded.has_attachments,
                    auth_results = excluded.auth_results,
                    labels_json = excluded.labels_json,
                    attachments_json = excluded.attachments_json,
                    link_hosts_json = excluded.link_hosts_json,
                    local_scam_score = excluded.local_scam_score;
                """;

            foreach (var m in messages)
            {
                var labelsJson = SerializeStrings(m.Labels);
                var hasAttachments = m.Attachments.Any(a => !a.IsInline) ? 1 : 0;

                using (var tCmd = CreateCmd(conn, tx, ensureThreadSql))
                {
                    tCmd.Parameters.AddWithValue("@id", m.ThreadId);
                    tCmd.Parameters.AddWithValue("@account_id", m.AccountId);
                    tCmd.Parameters.AddWithValue("@subject", m.Subject);
                    tCmd.Parameters.AddWithValue("@snippet", m.Snippet);
                    tCmd.Parameters.AddWithValue("@date_ms", m.Date.ToUnixTimeMilliseconds());
                    tCmd.Parameters.AddWithValue("@labels_json", labelsJson);
                    await tCmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }

                // Track old thread_id if message moved across threads.
                using (var prevCmd = CreateCmd(conn, tx, "SELECT thread_id FROM messages WHERE id = @id;"))
                {
                    prevCmd.Parameters.AddWithValue("@id", m.Id);
                    var prev = await prevCmd.ExecuteScalarAsync(token).ConfigureAwait(false) as string;
                    if (!string.IsNullOrEmpty(prev))
                        touchedThreads.Add(prev);
                }

                using (var mCmd = CreateCmd(conn, tx, upsertMsgSql))
                {
                    mCmd.Parameters.AddWithValue("@id", m.Id);
                    mCmd.Parameters.AddWithValue("@account_id", m.AccountId);
                    mCmd.Parameters.AddWithValue("@thread_id", m.ThreadId);
                    mCmd.Parameters.AddWithValue("@from_name", m.From.Name);
                    mCmd.Parameters.AddWithValue("@from_email", m.From.Email);
                    mCmd.Parameters.AddWithValue("@to_json", JsonSerializer.Serialize(m.To, DataJsonContext.Default.IReadOnlyListEmailAddress));
                    mCmd.Parameters.AddWithValue("@cc_json", JsonSerializer.Serialize(m.Cc, DataJsonContext.Default.IReadOnlyListEmailAddress));
                    mCmd.Parameters.AddWithValue("@subject", m.Subject);
                    mCmd.Parameters.AddWithValue("@snippet", m.Snippet);
                    mCmd.Parameters.AddWithValue("@body_text", m.BodyText);
                    mCmd.Parameters.AddWithValue("@date_ms", m.Date.ToUnixTimeMilliseconds());
                    mCmd.Parameters.AddWithValue("@is_read", m.IsRead ? 1 : 0);
                    mCmd.Parameters.AddWithValue("@is_starred", m.IsStarred ? 1 : 0);
                    mCmd.Parameters.AddWithValue("@has_list_unsubscribe", m.HasListUnsubscribe ? 1 : 0);
                    mCmd.Parameters.AddWithValue("@has_attachments", hasAttachments);
                    mCmd.Parameters.AddWithValue("@auth_results", m.AuthResults);
                    mCmd.Parameters.AddWithValue("@labels_json", labelsJson);
                    mCmd.Parameters.AddWithValue("@attachments_json", JsonSerializer.Serialize(m.Attachments, DataJsonContext.Default.IReadOnlyListAttachmentRecord));
                    mCmd.Parameters.AddWithValue("@link_hosts_json", SerializeStrings(m.LinkHosts));
                    mCmd.Parameters.AddWithValue("@local_scam_score", m.LocalScamScore);
                    await mCmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }

                // Keep FTS5 table strictly synchronized.
                using (var delFts = CreateCmd(conn, tx, "DELETE FROM messages_fts WHERE message_id = @id;"))
                {
                    delFts.Parameters.AddWithValue("@id", m.Id);
                    await delFts.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }
                using (var insFts = CreateCmd(conn, tx, """
                    INSERT INTO messages_fts(message_id, thread_id, subject, from_text, snippet, body_text)
                    VALUES (@message_id, @thread_id, @subject, @from_text, @snippet, @body_text);
                    """))
                {
                    insFts.Parameters.AddWithValue("@message_id", m.Id);
                    insFts.Parameters.AddWithValue("@thread_id", m.ThreadId);
                    insFts.Parameters.AddWithValue("@subject", m.Subject);
                    insFts.Parameters.AddWithValue("@from_text", $"{m.From.Name} {m.From.Email}".Trim());
                    insFts.Parameters.AddWithValue("@snippet", m.Snippet);
                    insFts.Parameters.AddWithValue("@body_text", m.BodyText);
                    await insFts.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }

                touchedThreads.Add(m.ThreadId);
            }

            foreach (var threadId in touchedThreads)
                await RecalculateThreadRollupAsync(conn, tx, threadId, token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task DeleteMessageAsync(string messageId, CancellationToken ct = default)
        => await WriteAsync(async (conn, tx, token) =>
        {
            string? threadId;
            using (var findCmd = CreateCmd(conn, tx, "SELECT thread_id FROM messages WHERE id = @id;"))
            {
                findCmd.Parameters.AddWithValue("@id", messageId);
                threadId = await findCmd.ExecuteScalarAsync(token).ConfigureAwait(false) as string;
            }

            using (var ftsCmd = CreateCmd(conn, tx, "DELETE FROM messages_fts WHERE message_id = @id;"))
            {
                ftsCmd.Parameters.AddWithValue("@id", messageId);
                await ftsCmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            using (var delCmd = CreateCmd(conn, tx, "DELETE FROM messages WHERE id = @id;"))
            {
                delCmd.Parameters.AddWithValue("@id", messageId);
                await delCmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            if (!string.IsNullOrEmpty(threadId))
                await RecalculateThreadRollupAsync(conn, tx, threadId, token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

    // --- Threads ---

    public async Task<ThreadRecord?> GetThreadAsync(string threadId, CancellationToken ct = default)
        => await ReadAsync(async (conn, token) =>
        {
            const string sql = """
                SELECT id, account_id, subject, snippet, message_count, unread_count,
                       is_starred, has_attachments, last_message_at, labels_json
                FROM threads WHERE id = @id;
                """;
            using var cmd = CreateCmd(conn, null, sql);
            cmd.Parameters.AddWithValue("@id", threadId);
            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            return await reader.ReadAsync(token).ConfigureAwait(false) ? ReadThread(reader) : null;
        }, ct).ConfigureAwait(false);

    public async Task<IReadOnlyList<ThreadRecord>> ListThreadsAsync(
        string? accountId = null,
        string? label = null,
        int limit = 200,
        int offset = 0,
        CancellationToken ct = default)
        => await ReadAsync(async (conn, token) =>
        {
            var sb = new StringBuilder("""
                SELECT id, account_id, subject, snippet, message_count, unread_count,
                       is_starred, has_attachments, last_message_at, labels_json
                FROM threads
                """);
            var clauses = new List<string>();
            using var cmd = conn.CreateCommand();
            if (!string.IsNullOrWhiteSpace(accountId))
            {
                clauses.Add("account_id = @account_id");
                cmd.Parameters.AddWithValue("@account_id", accountId);
            }
            if (!string.IsNullOrWhiteSpace(label))
            {
                clauses.Add("EXISTS (SELECT 1 FROM json_each(labels_json) AS je WHERE lower(je.value) = lower(@label))");
                cmd.Parameters.AddWithValue("@label", label);
            }
            if (clauses.Count > 0)
                sb.Append(" WHERE ").Append(string.Join(" AND ", clauses));

            sb.Append(" ORDER BY last_message_at DESC, id ASC LIMIT @limit OFFSET @offset;");
            cmd.CommandText = sb.ToString();
            cmd.Parameters.AddWithValue("@limit", Math.Max(0, limit));
            cmd.Parameters.AddWithValue("@offset", Math.Max(0, offset));

            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            var list = new List<ThreadRecord>();
            while (await reader.ReadAsync(token).ConfigureAwait(false))
                list.Add(ReadThread(reader));
            return (IReadOnlyList<ThreadRecord>)list;
        }, ct).ConfigureAwait(false);

    public async Task UpsertThreadsAsync(IReadOnlyList<ThreadRecord> threads, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(threads);
        if (threads.Count == 0)
            return;
        await WriteAsync(async (conn, tx, token) =>
        {
            const string sql = """
                INSERT INTO threads(
                    id, account_id, subject, snippet, message_count, unread_count,
                    is_starred, has_attachments, last_message_at, labels_json)
                VALUES (
                    @id, @account_id, @subject, @snippet, @message_count, @unread_count,
                    @is_starred, @has_attachments, @last_message_at, @labels_json)
                ON CONFLICT(id) DO UPDATE SET
                    account_id = excluded.account_id,
                    subject = excluded.subject,
                    snippet = excluded.snippet,
                    message_count = excluded.message_count,
                    unread_count = excluded.unread_count,
                    is_starred = excluded.is_starred,
                    has_attachments = excluded.has_attachments,
                    last_message_at = excluded.last_message_at,
                    labels_json = excluded.labels_json;
                """;
            using var cmd = CreateCmd(conn, tx, sql);
            foreach (var t in threads)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("@id", t.Id);
                cmd.Parameters.AddWithValue("@account_id", t.AccountId);
                cmd.Parameters.AddWithValue("@subject", t.Subject);
                cmd.Parameters.AddWithValue("@snippet", t.Snippet);
                cmd.Parameters.AddWithValue("@message_count", t.MessageCount);
                cmd.Parameters.AddWithValue("@unread_count", t.UnreadCount);
                cmd.Parameters.AddWithValue("@is_starred", t.IsStarred ? 1 : 0);
                cmd.Parameters.AddWithValue("@has_attachments", t.HasAttachments ? 1 : 0);
                cmd.Parameters.AddWithValue("@last_message_at", t.LastMessageAt.ToUnixTimeMilliseconds());
                cmd.Parameters.AddWithValue("@labels_json", SerializeStrings(t.Labels));
                await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);
    }

    public async Task DeleteThreadAsync(string threadId, CancellationToken ct = default)
        => await WriteAsync(async (conn, tx, token) =>
        {
            using (var ftsCmd = CreateCmd(conn, tx, "DELETE FROM messages_fts WHERE thread_id = @id;"))
            {
                ftsCmd.Parameters.AddWithValue("@id", threadId);
                await ftsCmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
            using var cmd = CreateCmd(conn, tx, "DELETE FROM threads WHERE id = @id;");
            cmd.Parameters.AddWithValue("@id", threadId);
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

    // --- Drafts ---

    public async Task<DraftRecord?> GetDraftAsync(string draftId, CancellationToken ct = default)
        => await ReadAsync(async (conn, token) =>
        {
            const string sql = """
                SELECT id, account_id, identity_id, reply_to_message_id, thread_id,
                       to_json, cc_json, bcc_json, subject, body_text, body_html,
                       attachments_json, updated_at, scheduled_send_at
                FROM drafts WHERE id = @id;
                """;
            using var cmd = CreateCmd(conn, null, sql);
            cmd.Parameters.AddWithValue("@id", draftId);
            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            return await reader.ReadAsync(token).ConfigureAwait(false) ? ReadDraft(reader) : null;
        }, ct).ConfigureAwait(false);

    public async Task<IReadOnlyList<DraftRecord>> ListDraftsAsync(string? accountId = null, CancellationToken ct = default)
        => await ReadAsync(async (conn, token) =>
        {
            var sql = """
                SELECT id, account_id, identity_id, reply_to_message_id, thread_id,
                       to_json, cc_json, bcc_json, subject, body_text, body_html,
                       attachments_json, updated_at, scheduled_send_at
                FROM drafts
                """;
            using var cmd = conn.CreateCommand();
            if (!string.IsNullOrWhiteSpace(accountId))
            {
                sql += " WHERE account_id = @account_id";
                cmd.Parameters.AddWithValue("@account_id", accountId);
            }
            sql += " ORDER BY updated_at DESC, id ASC;";
            cmd.CommandText = sql;
            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            var list = new List<DraftRecord>();
            while (await reader.ReadAsync(token).ConfigureAwait(false))
                list.Add(ReadDraft(reader));
            return (IReadOnlyList<DraftRecord>)list;
        }, ct).ConfigureAwait(false);

    public async Task UpsertDraftAsync(DraftRecord draft, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        await WriteAsync(async (conn, tx, token) =>
        {
            const string sql = """
                INSERT INTO drafts(
                    id, account_id, identity_id, reply_to_message_id, thread_id,
                    to_json, cc_json, bcc_json, subject, body_text, body_html,
                    attachments_json, updated_at, scheduled_send_at)
                VALUES (
                    @id, @account_id, @identity_id, @reply_to_message_id, @thread_id,
                    @to_json, @cc_json, @bcc_json, @subject, @body_text, @body_html,
                    @attachments_json, @updated_at, @scheduled_send_at)
                ON CONFLICT(id) DO UPDATE SET
                    account_id = excluded.account_id,
                    identity_id = excluded.identity_id,
                    reply_to_message_id = excluded.reply_to_message_id,
                    thread_id = excluded.thread_id,
                    to_json = excluded.to_json,
                    cc_json = excluded.cc_json,
                    bcc_json = excluded.bcc_json,
                    subject = excluded.subject,
                    body_text = excluded.body_text,
                    body_html = excluded.body_html,
                    attachments_json = excluded.attachments_json,
                    updated_at = excluded.updated_at,
                    scheduled_send_at = excluded.scheduled_send_at;
                """;
            using var cmd = CreateCmd(conn, tx, sql);
            cmd.Parameters.AddWithValue("@id", draft.Id);
            cmd.Parameters.AddWithValue("@account_id", draft.AccountId);
            cmd.Parameters.AddWithValue("@identity_id", DbVal(draft.IdentityId));
            cmd.Parameters.AddWithValue("@reply_to_message_id", DbVal(draft.ReplyToMessageId));
            cmd.Parameters.AddWithValue("@thread_id", DbVal(draft.ThreadId));
            cmd.Parameters.AddWithValue("@to_json", JsonSerializer.Serialize(draft.To, DataJsonContext.Default.IReadOnlyListEmailAddress));
            cmd.Parameters.AddWithValue("@cc_json", JsonSerializer.Serialize(draft.Cc, DataJsonContext.Default.IReadOnlyListEmailAddress));
            cmd.Parameters.AddWithValue("@bcc_json", JsonSerializer.Serialize(draft.Bcc, DataJsonContext.Default.IReadOnlyListEmailAddress));
            cmd.Parameters.AddWithValue("@subject", draft.Subject);
            cmd.Parameters.AddWithValue("@body_text", draft.BodyText);
            cmd.Parameters.AddWithValue("@body_html", DbVal(draft.BodyHtml));
            cmd.Parameters.AddWithValue("@attachments_json", JsonSerializer.Serialize(draft.Attachments, DataJsonContext.Default.IReadOnlyListAttachmentRecord));
            cmd.Parameters.AddWithValue("@updated_at", draft.UpdatedAt.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("@scheduled_send_at", draft.ScheduledSendAt.HasValue ? draft.ScheduledSendAt.Value.ToUnixTimeMilliseconds() : DBNull.Value);
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task DeleteDraftAsync(string draftId, CancellationToken ct = default)
        => await WriteAsync(async (conn, tx, token) =>
        {
            using var cmd = CreateCmd(conn, tx, "DELETE FROM drafts WHERE id = @id;");
            cmd.Parameters.AddWithValue("@id", draftId);
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

    // --- Outbox Ops ---

    public async Task EnqueueOutboxOpAsync(OutboxOpRecord op, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(op);
        await WriteAsync(async (conn, tx, token) =>
        {
            const string sql = """
                INSERT INTO outbox_ops(
                    id, account_id, kind, payload_json, status, attempts,
                    last_error, created_at, updated_at, next_attempt_at)
                VALUES (
                    @id, @account_id, @kind, @payload_json, @status, @attempts,
                    @last_error, @created_at, @updated_at, @next_attempt_at)
                ON CONFLICT(id) DO UPDATE SET
                    account_id = excluded.account_id,
                    kind = excluded.kind,
                    payload_json = excluded.payload_json,
                    status = excluded.status,
                    attempts = excluded.attempts,
                    last_error = excluded.last_error,
                    updated_at = excluded.updated_at,
                    next_attempt_at = excluded.next_attempt_at;
                """;
            using var cmd = CreateCmd(conn, tx, sql);
            BindOutboxOp(cmd, op);
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<OutboxOpRecord>> GetPendingOutboxOpsAsync(
        string? accountId = null,
        int limit = 100,
        CancellationToken ct = default)
        => await ReadAsync(async (conn, token) =>
        {
            var sb = new StringBuilder("""
                SELECT id, account_id, kind, payload_json, status, attempts,
                       last_error, created_at, updated_at, next_attempt_at
                FROM outbox_ops
                WHERE status IN ('pending', 'queued', 'retry')
                """);
            using var cmd = conn.CreateCommand();
            if (!string.IsNullOrWhiteSpace(accountId))
            {
                sb.Append(" AND account_id = @account_id");
                cmd.Parameters.AddWithValue("@account_id", accountId);
            }
            sb.Append(" AND (next_attempt_at IS NULL OR next_attempt_at <= @now)");
            sb.Append(" ORDER BY created_at ASC, id ASC LIMIT @limit;");
            cmd.CommandText = sb.ToString();
            cmd.Parameters.AddWithValue("@now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("@limit", Math.Max(0, limit));

            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            var list = new List<OutboxOpRecord>();
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                list.Add(new OutboxOpRecord(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetString(4),
                    (int)reader.GetInt64(5),
                    ReadOptString(reader, 6),
                    DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(7)),
                    DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(8)),
                    reader.IsDBNull(9) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(9))));
            }
            return (IReadOnlyList<OutboxOpRecord>)list;
        }, ct).ConfigureAwait(false);

    public async Task UpdateOutboxOpAsync(OutboxOpRecord op, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(op);
        await WriteAsync(async (conn, tx, token) =>
        {
            const string sql = """
                UPDATE outbox_ops SET
                    account_id = @account_id,
                    kind = @kind,
                    payload_json = @payload_json,
                    status = @status,
                    attempts = @attempts,
                    last_error = @last_error,
                    updated_at = @updated_at,
                    next_attempt_at = @next_attempt_at
                WHERE id = @id;
                """;
            using var cmd = CreateCmd(conn, tx, sql);
            BindOutboxOp(cmd, op);
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task DeleteOutboxOpAsync(string opId, CancellationToken ct = default)
        => await WriteAsync(async (conn, tx, token) =>
        {
            using var cmd = CreateCmd(conn, tx, "DELETE FROM outbox_ops WHERE id = @id;");
            cmd.Parameters.AddWithValue("@id", opId);
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

    // --- Calendars & Events ---

    public async Task<IReadOnlyList<CalendarRecord>> GetCalendarsAsync(string? accountId = null, CancellationToken ct = default)
        => await ReadAsync(async (conn, token) =>
        {
            var sql = """
                SELECT id, account_id, name, color, is_default, is_read_only, is_visible, description
                FROM calendars
                """;
            using var cmd = conn.CreateCommand();
            if (!string.IsNullOrWhiteSpace(accountId))
            {
                sql += " WHERE account_id = @account_id";
                cmd.Parameters.AddWithValue("@account_id", accountId);
            }
            sql += " ORDER BY is_default DESC, name ASC, id ASC;";
            cmd.CommandText = sql;
            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            var list = new List<CalendarRecord>();
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                list.Add(new CalendarRecord(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    ReadOptString(reader, 3),
                    reader.GetInt64(4) != 0,
                    reader.GetInt64(5) != 0,
                    reader.GetInt64(6) != 0,
                    ReadOptString(reader, 7)));
            }
            return (IReadOnlyList<CalendarRecord>)list;
        }, ct).ConfigureAwait(false);

    public async Task UpsertCalendarAsync(CalendarRecord calendar, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(calendar);
        await WriteAsync(async (conn, tx, token) =>
        {
            const string sql = """
                INSERT INTO calendars(id, account_id, name, color, is_default, is_read_only, is_visible, description)
                VALUES (@id, @account_id, @name, @color, @is_default, @is_read_only, @is_visible, @description)
                ON CONFLICT(id) DO UPDATE SET
                    account_id = excluded.account_id,
                    name = excluded.name,
                    color = excluded.color,
                    is_default = excluded.is_default,
                    is_read_only = excluded.is_read_only,
                    is_visible = excluded.is_visible,
                    description = excluded.description;
                """;
            using var cmd = CreateCmd(conn, tx, sql);
            cmd.Parameters.AddWithValue("@id", calendar.Id);
            cmd.Parameters.AddWithValue("@account_id", calendar.AccountId);
            cmd.Parameters.AddWithValue("@name", calendar.Name);
            cmd.Parameters.AddWithValue("@color", DbVal(calendar.Color));
            cmd.Parameters.AddWithValue("@is_default", calendar.IsDefault ? 1 : 0);
            cmd.Parameters.AddWithValue("@is_read_only", calendar.IsReadOnly ? 1 : 0);
            cmd.Parameters.AddWithValue("@is_visible", calendar.IsVisible ? 1 : 0);
            cmd.Parameters.AddWithValue("@description", DbVal(calendar.Description));
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task DeleteCalendarAsync(string calendarId, CancellationToken ct = default)
        => await WriteAsync(async (conn, tx, token) =>
        {
            using var cmd = CreateCmd(conn, tx, "DELETE FROM calendars WHERE id = @id;");
            cmd.Parameters.AddWithValue("@id", calendarId);
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

    public async Task<IReadOnlyList<CalendarEventRecord>> GetCalendarEventsAsync(
        DateTimeOffset start,
        DateTimeOffset end,
        string? calendarId = null,
        CancellationToken ct = default)
        => await ReadAsync(async (conn, token) =>
        {
            var sb = new StringBuilder("""
                SELECT id, calendar_id, title, start_ms, end_ms, attendee_emails_json, is_all_day
                FROM events
                WHERE start_ms <= @end_ms AND end_ms >= @start_ms
                """);
            using var cmd = conn.CreateCommand();
            cmd.Parameters.AddWithValue("@start_ms", start.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("@end_ms", end.ToUnixTimeMilliseconds());
            if (!string.IsNullOrWhiteSpace(calendarId))
            {
                sb.Append(" AND calendar_id = @calendar_id");
                cmd.Parameters.AddWithValue("@calendar_id", calendarId);
            }
            sb.Append(" ORDER BY start_ms ASC, id ASC;");
            cmd.CommandText = sb.ToString();
            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            var list = new List<CalendarEventRecord>();
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                list.Add(new CalendarEventRecord(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(3)),
                    DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(4)),
                    DeserializeStrings(reader.GetString(5)),
                    reader.GetInt64(6) != 0));
            }
            return (IReadOnlyList<CalendarEventRecord>)list;
        }, ct).ConfigureAwait(false);

    public async Task UpsertCalendarEventsAsync(IReadOnlyList<CalendarEventRecord> events, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(events);
        if (events.Count == 0)
            return;
        await WriteAsync(async (conn, tx, token) =>
        {
            const string sql = """
                INSERT INTO events(id, calendar_id, title, start_ms, end_ms, attendee_emails_json, is_all_day)
                VALUES (@id, @calendar_id, @title, @start_ms, @end_ms, @attendee_emails_json, @is_all_day)
                ON CONFLICT(id) DO UPDATE SET
                    calendar_id = excluded.calendar_id,
                    title = excluded.title,
                    start_ms = excluded.start_ms,
                    end_ms = excluded.end_ms,
                    attendee_emails_json = excluded.attendee_emails_json,
                    is_all_day = excluded.is_all_day;
                """;
            using var cmd = CreateCmd(conn, tx, sql);
            foreach (var ev in events)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("@id", ev.Id);
                cmd.Parameters.AddWithValue("@calendar_id", ev.CalendarId);
                cmd.Parameters.AddWithValue("@title", ev.Title);
                cmd.Parameters.AddWithValue("@start_ms", ev.Start.ToUnixTimeMilliseconds());
                cmd.Parameters.AddWithValue("@end_ms", ev.End.ToUnixTimeMilliseconds());
                cmd.Parameters.AddWithValue("@attendee_emails_json", SerializeStrings(ev.AttendeeEmails));
                cmd.Parameters.AddWithValue("@is_all_day", ev.IsAllDay ? 1 : 0);
                await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);
    }

    public async Task DeleteCalendarEventAsync(string eventId, CancellationToken ct = default)
        => await WriteAsync(async (conn, tx, token) =>
        {
            using var cmd = CreateCmd(conn, tx, "DELETE FROM events WHERE id = @id;");
            cmd.Parameters.AddWithValue("@id", eventId);
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

    // --- Address Books & Contacts ---

    public async Task<IReadOnlyList<AddressBookRecord>> GetAddressBooksAsync(string? accountId = null, CancellationToken ct = default)
        => await ReadAsync(async (conn, token) =>
        {
            var sql = """
                SELECT id, account_id, name, is_default, is_read_only, description
                FROM address_books
                """;
            using var cmd = conn.CreateCommand();
            if (!string.IsNullOrWhiteSpace(accountId))
            {
                sql += " WHERE account_id = @account_id";
                cmd.Parameters.AddWithValue("@account_id", accountId);
            }
            sql += " ORDER BY is_default DESC, name ASC, id ASC;";
            cmd.CommandText = sql;
            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            var list = new List<AddressBookRecord>();
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                list.Add(new AddressBookRecord(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetInt64(3) != 0,
                    reader.GetInt64(4) != 0,
                    ReadOptString(reader, 5)));
            }
            return (IReadOnlyList<AddressBookRecord>)list;
        }, ct).ConfigureAwait(false);

    public async Task UpsertAddressBookAsync(AddressBookRecord addressBook, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(addressBook);
        await WriteAsync(async (conn, tx, token) =>
        {
            const string sql = """
                INSERT INTO address_books(id, account_id, name, is_default, is_read_only, description)
                VALUES (@id, @account_id, @name, @is_default, @is_read_only, @description)
                ON CONFLICT(id) DO UPDATE SET
                    account_id = excluded.account_id,
                    name = excluded.name,
                    is_default = excluded.is_default,
                    is_read_only = excluded.is_read_only,
                    description = excluded.description;
                """;
            using var cmd = CreateCmd(conn, tx, sql);
            cmd.Parameters.AddWithValue("@id", addressBook.Id);
            cmd.Parameters.AddWithValue("@account_id", addressBook.AccountId);
            cmd.Parameters.AddWithValue("@name", addressBook.Name);
            cmd.Parameters.AddWithValue("@is_default", addressBook.IsDefault ? 1 : 0);
            cmd.Parameters.AddWithValue("@is_read_only", addressBook.IsReadOnly ? 1 : 0);
            cmd.Parameters.AddWithValue("@description", DbVal(addressBook.Description));
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task DeleteAddressBookAsync(string addressBookId, CancellationToken ct = default)
        => await WriteAsync(async (conn, tx, token) =>
        {
            using var cmd = CreateCmd(conn, tx, "DELETE FROM address_books WHERE id = @id;");
            cmd.Parameters.AddWithValue("@id", addressBookId);
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

    public async Task<IReadOnlyList<ContactRecord>> GetContactsAsync(
        string? addressBookId = null,
        int limit = 500,
        int offset = 0,
        CancellationToken ct = default)
        => await ReadAsync(async (conn, token) =>
        {
            var sb = new StringBuilder("SELECT id, display_name, emails_json, groups_json FROM contacts");
            using var cmd = conn.CreateCommand();
            if (!string.IsNullOrWhiteSpace(addressBookId))
            {
                sb.Append(" WHERE address_book_id = @book_id");
                cmd.Parameters.AddWithValue("@book_id", addressBookId);
            }
            sb.Append(" ORDER BY display_name ASC, id ASC LIMIT @limit OFFSET @offset;");
            cmd.CommandText = sb.ToString();
            cmd.Parameters.AddWithValue("@limit", Math.Max(0, limit));
            cmd.Parameters.AddWithValue("@offset", Math.Max(0, offset));

            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            var list = new List<ContactRecord>();
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                list.Add(new ContactRecord(
                    reader.GetString(0),
                    reader.GetString(1),
                    DeserializeStrings(reader.GetString(2)),
                    DeserializeStrings(reader.GetString(3))));
            }
            return (IReadOnlyList<ContactRecord>)list;
        }, ct).ConfigureAwait(false);

    public async Task<IReadOnlyList<ContactRecord>> SearchContactsAsync(string query, int limit = 50, CancellationToken ct = default)
        => await ReadAsync(async (conn, token) =>
        {
            var trimmed = (query ?? string.Empty).Trim();
            if (trimmed.Length == 0)
                return (IReadOnlyList<ContactRecord>)Array.Empty<ContactRecord>();

            var pattern = $"%{EscapeLikePattern(trimmed.ToLowerInvariant())}%";
            const string sql = """
                SELECT id, display_name, emails_json, groups_json
                FROM contacts
                WHERE lower(display_name) LIKE @pat ESCAPE '\'
                   OR lower(emails_json) LIKE @pat ESCAPE '\'
                   OR lower(groups_json) LIKE @pat ESCAPE '\'
                ORDER BY display_name ASC, id ASC
                LIMIT @limit;
                """;
            using var cmd = CreateCmd(conn, null, sql);
            cmd.Parameters.AddWithValue("@pat", pattern);
            cmd.Parameters.AddWithValue("@limit", Math.Max(0, limit));
            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            var list = new List<ContactRecord>();
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                list.Add(new ContactRecord(
                    reader.GetString(0),
                    reader.GetString(1),
                    DeserializeStrings(reader.GetString(2)),
                    DeserializeStrings(reader.GetString(3))));
            }
            return (IReadOnlyList<ContactRecord>)list;
        }, ct).ConfigureAwait(false);

    public async Task UpsertContactsAsync(IReadOnlyList<ContactRecord> contacts, CancellationToken ct = default)
        => await UpsertContactsInternalAsync(null, contacts, ct).ConfigureAwait(false);

    public async Task UpsertContactsAsync(string addressBookId, IReadOnlyList<ContactRecord> contacts, CancellationToken ct = default)
        => await UpsertContactsInternalAsync(addressBookId, contacts, ct).ConfigureAwait(false);

    private async Task UpsertContactsInternalAsync(string? addressBookId, IReadOnlyList<ContactRecord> contacts, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(contacts);
        if (contacts.Count == 0)
            return;
        await WriteAsync(async (conn, tx, token) =>
        {
            const string sql = """
                INSERT INTO contacts(id, address_book_id, display_name, emails_json, groups_json)
                VALUES (@id, @address_book_id, @display_name, @emails_json, @groups_json)
                ON CONFLICT(id) DO UPDATE SET
                    address_book_id = COALESCE(excluded.address_book_id, contacts.address_book_id),
                    display_name = excluded.display_name,
                    emails_json = excluded.emails_json,
                    groups_json = excluded.groups_json;
                """;
            using var cmd = CreateCmd(conn, tx, sql);
            foreach (var c in contacts)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("@id", c.Id);
                cmd.Parameters.AddWithValue("@address_book_id", DbVal(addressBookId));
                cmd.Parameters.AddWithValue("@display_name", c.DisplayName);
                cmd.Parameters.AddWithValue("@emails_json", SerializeStrings(c.Emails.Select(e => e.Trim().ToLowerInvariant()).ToArray()));
                cmd.Parameters.AddWithValue("@groups_json", SerializeStrings(c.Groups));
                await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);
    }

    public async Task DeleteContactAsync(string contactId, CancellationToken ct = default)
        => await WriteAsync(async (conn, tx, token) =>
        {
            using var cmd = CreateCmd(conn, tx, "DELETE FROM contacts WHERE id = @id;");
            cmd.Parameters.AddWithValue("@id", contactId);
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

    // --- Scam Shield Assessments & Domain Intel ---

    public async Task<ScamAssessmentRecord?> GetScamAssessmentAsync(string messageId, CancellationToken ct = default)
        => await ReadAsync(async (conn, token) =>
        {
            const string sql = """
                SELECT message_id, thread_id, account_id, local_score, local_flags_json,
                       ai_verdict_json, user_verdict, checked_at, domain_intel_json, user_verdict_at
                FROM scam_assessments WHERE message_id = @id;
                """;
            using var cmd = CreateCmd(conn, null, sql);
            cmd.Parameters.AddWithValue("@id", messageId);
            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            return await reader.ReadAsync(token).ConfigureAwait(false) ? ReadScamAssessment(reader) : null;
        }, ct).ConfigureAwait(false);

    public async Task UpsertScamAssessmentAsync(ScamAssessmentRecord assessment, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(assessment);
        await WriteAsync(async (conn, tx, token) =>
        {
            const string sql = """
                INSERT INTO scam_assessments(
                    message_id, thread_id, account_id, local_score, local_flags_json,
                    ai_verdict_json, user_verdict, checked_at, domain_intel_json, user_verdict_at)
                VALUES (
                    @message_id, @thread_id, @account_id, @local_score, @local_flags_json,
                    @ai_verdict_json, @user_verdict, @checked_at, @domain_intel_json, @user_verdict_at)
                ON CONFLICT(message_id) DO UPDATE SET
                    thread_id = excluded.thread_id,
                    account_id = excluded.account_id,
                    local_score = excluded.local_score,
                    local_flags_json = excluded.local_flags_json,
                    ai_verdict_json = excluded.ai_verdict_json,
                    user_verdict = excluded.user_verdict,
                    checked_at = excluded.checked_at,
                    domain_intel_json = excluded.domain_intel_json,
                    user_verdict_at = excluded.user_verdict_at;
                """;
            using var cmd = CreateCmd(conn, tx, sql);
            cmd.Parameters.AddWithValue("@message_id", assessment.MessageId);
            cmd.Parameters.AddWithValue("@thread_id", assessment.ThreadId);
            cmd.Parameters.AddWithValue("@account_id", assessment.AccountId);
            cmd.Parameters.AddWithValue("@local_score", assessment.LocalScore);
            cmd.Parameters.AddWithValue("@local_flags_json", SerializeStrings(assessment.LocalFlags));
            cmd.Parameters.AddWithValue("@ai_verdict_json", assessment.AiVerdict is null
                ? DBNull.Value
                : JsonSerializer.Serialize(assessment.AiVerdict, DataJsonContext.Default.AiVerdict));
            cmd.Parameters.AddWithValue("@user_verdict", DbVal(assessment.UserVerdict));
            cmd.Parameters.AddWithValue("@checked_at", assessment.CheckedAt.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("@domain_intel_json", assessment.DomainIntel is null
                ? DBNull.Value
                : JsonSerializer.Serialize(assessment.DomainIntel, DataJsonContext.Default.DomainIntelRecord));
            var verdictAt = assessment.UserVerdictAt.HasValue
                ? assessment.UserVerdictAt.Value.ToUnixTimeMilliseconds()
                : (!string.IsNullOrWhiteSpace(assessment.UserVerdict) ? assessment.CheckedAt.ToUnixTimeMilliseconds() : (object)DBNull.Value);
            cmd.Parameters.AddWithValue("@user_verdict_at", verdictAt);
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ScamAssessmentRecord>> ListScamAssessmentsAsync(
        int limit = 200,
        int offset = 0,
        CancellationToken ct = default)
        => await ReadAsync(async (conn, token) =>
        {
            const string sql = """
                SELECT message_id, thread_id, account_id, local_score, local_flags_json,
                       ai_verdict_json, user_verdict, checked_at, domain_intel_json, user_verdict_at
                FROM scam_assessments
                ORDER BY checked_at DESC, message_id ASC
                LIMIT @limit OFFSET @offset;
                """;
            using var cmd = CreateCmd(conn, null, sql);
            cmd.Parameters.AddWithValue("@limit", Math.Max(0, limit));
            cmd.Parameters.AddWithValue("@offset", Math.Max(0, offset));
            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            var list = new List<ScamAssessmentRecord>();
            while (await reader.ReadAsync(token).ConfigureAwait(false))
                list.Add(ReadScamAssessment(reader));
            return (IReadOnlyList<ScamAssessmentRecord>)list;
        }, ct).ConfigureAwait(false);

    public async Task<DomainIntelRecord?> GetDomainIntelAsync(string domain, CancellationToken ct = default)
        => await ReadAsync(async (conn, token) =>
        {
            var normalized = NormalizeDomain(domain);
            const string sql = """
                SELECT domain, age_days, registrar, has_mx_record, has_web_record, esp_hint
                FROM domain_intel WHERE domain = @domain;
                """;
            using var cmd = CreateCmd(conn, null, sql);
            cmd.Parameters.AddWithValue("@domain", normalized);
            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            if (!await reader.ReadAsync(token).ConfigureAwait(false))
                return null;
            return new DomainIntelRecord(
                reader.GetString(0),
                (int)reader.GetInt64(1),
                reader.GetString(2),
                reader.GetInt64(3) != 0,
                reader.GetInt64(4) != 0,
                reader.GetString(5));
        }, ct).ConfigureAwait(false);

    public async Task UpsertDomainIntelAsync(DomainIntelRecord intel, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(intel);
        await WriteAsync(async (conn, tx, token) =>
        {
            var normalized = NormalizeDomain(intel.Domain);
            const string sql = """
                INSERT INTO domain_intel(domain, age_days, registrar, has_mx_record, has_web_record, esp_hint, updated_at)
                VALUES (@domain, @age_days, @registrar, @has_mx_record, @has_web_record, @esp_hint, @updated_at)
                ON CONFLICT(domain) DO UPDATE SET
                    age_days = excluded.age_days,
                    registrar = excluded.registrar,
                    has_mx_record = excluded.has_mx_record,
                    has_web_record = excluded.has_web_record,
                    esp_hint = excluded.esp_hint,
                    updated_at = excluded.updated_at;
                """;
            using var cmd = CreateCmd(conn, tx, sql);
            cmd.Parameters.AddWithValue("@domain", normalized);
            cmd.Parameters.AddWithValue("@age_days", intel.AgeDays);
            cmd.Parameters.AddWithValue("@registrar", intel.Registrar);
            cmd.Parameters.AddWithValue("@has_mx_record", intel.HasMxRecord ? 1 : 0);
            cmd.Parameters.AddWithValue("@has_web_record", intel.HasWebRecord ? 1 : 0);
            cmd.Parameters.AddWithValue("@esp_hint", intel.EspHint);
            cmd.Parameters.AddWithValue("@updated_at", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    // --- Blocklist & Trusted Senders ---

    public async Task<IReadOnlyList<ScamBlockedEntry>> GetBlockedEntriesAsync(CancellationToken ct = default)
        => await ReadAsync(async (conn, token) =>
        {
            const string sql = """
                SELECT kind, value, reason, created_at, remote_rule_id
                FROM blocklist ORDER BY kind ASC, value ASC;
                """;
            using var cmd = CreateCmd(conn, null, sql);
            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            var list = new List<ScamBlockedEntry>();
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                list.Add(new ScamBlockedEntry(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(3)),
                    ReadOptString(reader, 4)));
            }
            return (IReadOnlyList<ScamBlockedEntry>)list;
        }, ct).ConfigureAwait(false);

    public async Task UpsertBlockedEntryAsync(ScamBlockedEntry entry, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var kind = entry.Kind.Trim().ToLowerInvariant();
        if (kind is not ("sender" or "domain"))
            throw new ArgumentException($"Invalid blocked entry kind '{entry.Kind}'. Expected 'sender' or 'domain'.", nameof(entry));
        var value = NormalizeBlockedValue(kind, entry.Value);
        if (value.Length == 0)
            throw new ArgumentException("Blocked entry value cannot be empty.", nameof(entry));

        await WriteAsync(async (conn, tx, token) =>
        {
            const string sql = """
                INSERT INTO blocklist(kind, value, reason, created_at, remote_rule_id)
                VALUES (@kind, @value, @reason, @created_at, @remote_rule_id)
                ON CONFLICT(kind, value) DO UPDATE SET
                    reason = excluded.reason,
                    created_at = excluded.created_at,
                    remote_rule_id = excluded.remote_rule_id;
                """;
            using var cmd = CreateCmd(conn, tx, sql);
            cmd.Parameters.AddWithValue("@kind", kind);
            cmd.Parameters.AddWithValue("@value", value);
            cmd.Parameters.AddWithValue("@reason", entry.Reason.Trim());
            cmd.Parameters.AddWithValue("@created_at", entry.CreatedAt.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("@remote_rule_id", DbVal(entry.RemoteRuleId));
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task DeleteBlockedEntryAsync(string kind, string value, CancellationToken ct = default)
    {
        var k = kind.Trim().ToLowerInvariant();
        var v = NormalizeBlockedValue(k, value);
        await WriteAsync(async (conn, tx, token) =>
        {
            using var cmd = CreateCmd(conn, tx, "DELETE FROM blocklist WHERE kind = @kind AND value = @value;");
            cmd.Parameters.AddWithValue("@kind", k);
            cmd.Parameters.AddWithValue("@value", v);
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ScamTrustedSender>> GetTrustedSendersAsync(CancellationToken ct = default)
        => await ReadAsync(async (conn, token) =>
        {
            const string sql = "SELECT sender_email, created_at FROM scam_trusted_senders ORDER BY sender_email ASC;";
            using var cmd = CreateCmd(conn, null, sql);
            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            var list = new List<ScamTrustedSender>();
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                list.Add(new ScamTrustedSender(
                    reader.GetString(0),
                    DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(1))));
            }
            return (IReadOnlyList<ScamTrustedSender>)list;
        }, ct).ConfigureAwait(false);

    public async Task UpsertTrustedSenderAsync(ScamTrustedSender sender, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sender);
        var email = sender.SenderEmail.Trim().ToLowerInvariant();
        if (email.Length == 0)
            throw new ArgumentException("Sender email cannot be empty.", nameof(sender));

        await WriteAsync(async (conn, tx, token) =>
        {
            const string sql = """
                INSERT INTO scam_trusted_senders(sender_email, created_at)
                VALUES (@email, @created_at)
                ON CONFLICT(sender_email) DO UPDATE SET created_at = excluded.created_at;
                """;
            using var cmd = CreateCmd(conn, tx, sql);
            cmd.Parameters.AddWithValue("@email", email);
            cmd.Parameters.AddWithValue("@created_at", sender.CreatedAt.ToUnixTimeMilliseconds());
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task DeleteTrustedSenderAsync(string senderEmail, CancellationToken ct = default)
        => await WriteAsync(async (conn, tx, token) =>
        {
            using var cmd = CreateCmd(conn, tx, "DELETE FROM scam_trusted_senders WHERE sender_email = @email;");
            cmd.Parameters.AddWithValue("@email", senderEmail.Trim().ToLowerInvariant());
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

    // --- Remote Image Allowlist ---

    public async Task<IReadOnlyList<RemoteImageAllowEntry>> GetRemoteImageAllowlistAsync(CancellationToken ct = default)
        => await ReadAsync(async (conn, token) =>
        {
            const string sql = "SELECT kind, value, created_at FROM remote_image_allowlist ORDER BY kind ASC, value ASC;";
            using var cmd = CreateCmd(conn, null, sql);
            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            var list = new List<RemoteImageAllowEntry>();
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                list.Add(new RemoteImageAllowEntry(
                    reader.GetString(0),
                    reader.GetString(1),
                    DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(2))));
            }
            return (IReadOnlyList<RemoteImageAllowEntry>)list;
        }, ct).ConfigureAwait(false);

    public async Task<bool> IsRemoteImageAllowedAsync(string kind, string value, CancellationToken ct = default)
        => await ReadAsync(async (conn, token) =>
        {
            var k = kind.Trim().ToLowerInvariant();
            var v = NormalizeAllowValue(k, value);
            using var cmd = CreateCmd(conn, null, "SELECT 1 FROM remote_image_allowlist WHERE kind = @kind AND value = @value LIMIT 1;");
            cmd.Parameters.AddWithValue("@kind", k);
            cmd.Parameters.AddWithValue("@value", v);
            var result = await cmd.ExecuteScalarAsync(token).ConfigureAwait(false);
            return result is not null;
        }, ct).ConfigureAwait(false);

    public async Task UpsertRemoteImageAllowEntryAsync(RemoteImageAllowEntry entry, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var kind = entry.Kind.Trim().ToLowerInvariant();
        if (kind is not ("sender" or "thread"))
            throw new ArgumentException($"Invalid allowlist kind '{entry.Kind}'. Expected 'sender' or 'thread'.", nameof(entry));
        var value = NormalizeAllowValue(kind, entry.Value);
        if (value.Length == 0)
            throw new ArgumentException("Allowlist value cannot be empty.", nameof(entry));

        await WriteAsync(async (conn, tx, token) =>
        {
            const string sql = """
                INSERT INTO remote_image_allowlist(kind, value, created_at)
                VALUES (@kind, @value, @created_at)
                ON CONFLICT(kind, value) DO UPDATE SET created_at = excluded.created_at;
                """;
            using var cmd = CreateCmd(conn, tx, sql);
            cmd.Parameters.AddWithValue("@kind", kind);
            cmd.Parameters.AddWithValue("@value", value);
            cmd.Parameters.AddWithValue("@created_at", entry.CreatedAt.ToUnixTimeMilliseconds());
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task DeleteRemoteImageAllowEntryAsync(string kind, string value, CancellationToken ct = default)
    {
        var k = kind.Trim().ToLowerInvariant();
        var v = NormalizeAllowValue(k, value);
        await WriteAsync(async (conn, tx, token) =>
        {
            using var cmd = CreateCmd(conn, tx, "DELETE FROM remote_image_allowlist WHERE kind = @kind AND value = @value;");
            cmd.Parameters.AddWithValue("@kind", k);
            cmd.Parameters.AddWithValue("@value", v);
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    // --- Sync Cursors ---

    public async Task<string?> GetSyncCursorAsync(string accountId, string scope, CancellationToken ct = default)
        => await ReadAsync(async (conn, token) =>
        {
            using var cmd = CreateCmd(conn, null, "SELECT cursor FROM sync_cursors WHERE account_id = @account_id AND scope = @scope;");
            cmd.Parameters.AddWithValue("@account_id", accountId);
            cmd.Parameters.AddWithValue("@scope", scope);
            return await cmd.ExecuteScalarAsync(token).ConfigureAwait(false) as string;
        }, ct).ConfigureAwait(false);

    public async Task SetSyncCursorAsync(string accountId, string scope, string cursor, CancellationToken ct = default)
        => await WriteAsync(async (conn, tx, token) =>
        {
            const string sql = """
                INSERT INTO sync_cursors(account_id, scope, cursor)
                VALUES (@account_id, @scope, @cursor)
                ON CONFLICT(account_id, scope) DO UPDATE SET cursor = excluded.cursor;
                """;
            using var cmd = CreateCmd(conn, tx, sql);
            cmd.Parameters.AddWithValue("@account_id", accountId);
            cmd.Parameters.AddWithValue("@scope", scope);
            cmd.Parameters.AddWithValue("@cursor", cursor);
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

    // --- Settings ---

    public async Task<string?> GetSettingAsync(string key, CancellationToken ct = default)
        => await ReadAsync(async (conn, token) =>
        {
            using var cmd = CreateCmd(conn, null, "SELECT value FROM settings WHERE key = @key;");
            cmd.Parameters.AddWithValue("@key", key);
            return await cmd.ExecuteScalarAsync(token).ConfigureAwait(false) as string;
        }, ct).ConfigureAwait(false);

    public async Task SetSettingAsync(string key, string value, CancellationToken ct = default)
        => await WriteAsync(async (conn, tx, token) =>
        {
            const string sql = """
                INSERT INTO settings(key, value, updated_at)
                VALUES (@key, @value, @updated_at)
                ON CONFLICT(key) DO UPDATE SET value = excluded.value, updated_at = excluded.updated_at;
                """;
            using var cmd = CreateCmd(conn, tx, sql);
            cmd.Parameters.AddWithValue("@key", key);
            cmd.Parameters.AddWithValue("@value", value);
            cmd.Parameters.AddWithValue("@updated_at", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

    public async Task DeleteSettingAsync(string key, CancellationToken ct = default)
        => await WriteAsync(async (conn, tx, token) =>
        {
            using var cmd = CreateCmd(conn, tx, "DELETE FROM settings WHERE key = @key;");
            cmd.Parameters.AddWithValue("@key", key);
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

    public async Task<IReadOnlyDictionary<string, string>> GetAllSettingsAsync(CancellationToken ct = default)
        => await ReadAsync(async (conn, token) =>
        {
            using var cmd = CreateCmd(conn, null, "SELECT key, value FROM settings ORDER BY key ASC;");
            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            var dict = new Dictionary<string, string>(StringComparer.Ordinal);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
                dict[reader.GetString(0)] = reader.GetString(1);
            return (IReadOnlyDictionary<string, string>)dict;
        }, ct).ConfigureAwait(false);

    // --- Annotations ---

    public async Task<AnnotationRecord?> GetAnnotationAsync(
        string entityType,
        string entityId,
        string @namespace,
        CancellationToken ct = default)
        => await ReadAsync(async (conn, token) =>
        {
            const string sql = """
                SELECT entity_type, entity_id, namespace, json_payload, updated_at
                FROM annotations
                WHERE entity_type = @entity_type AND entity_id = @entity_id AND namespace = @ns;
                """;
            using var cmd = CreateCmd(conn, null, sql);
            cmd.Parameters.AddWithValue("@entity_type", entityType);
            cmd.Parameters.AddWithValue("@entity_id", entityId);
            cmd.Parameters.AddWithValue("@ns", @namespace);
            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            return await reader.ReadAsync(token).ConfigureAwait(false)
                ? new AnnotationRecord(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(4)))
                : null;
        }, ct).ConfigureAwait(false);

    public async Task<IReadOnlyList<AnnotationRecord>> GetAnnotationsAsync(
        string entityType,
        string entityId,
        CancellationToken ct = default)
        => await ReadAsync(async (conn, token) =>
        {
            const string sql = """
                SELECT entity_type, entity_id, namespace, json_payload, updated_at
                FROM annotations
                WHERE entity_type = @entity_type AND entity_id = @entity_id
                ORDER BY namespace ASC;
                """;
            using var cmd = CreateCmd(conn, null, sql);
            cmd.Parameters.AddWithValue("@entity_type", entityType);
            cmd.Parameters.AddWithValue("@entity_id", entityId);
            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            var list = new List<AnnotationRecord>();
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                list.Add(new AnnotationRecord(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(4))));
            }
            return (IReadOnlyList<AnnotationRecord>)list;
        }, ct).ConfigureAwait(false);

    public async Task UpsertAnnotationAsync(AnnotationRecord annotation, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(annotation);
        var payload = string.IsNullOrWhiteSpace(annotation.JsonPayload) ? "{}" : annotation.JsonPayload;
        ValidateJson(payload);

        await WriteAsync(async (conn, tx, token) =>
        {
            const string sql = """
                INSERT INTO annotations(entity_type, entity_id, namespace, json_payload, updated_at)
                VALUES (@entity_type, @entity_id, @ns, @json_payload, @updated_at)
                ON CONFLICT(entity_type, entity_id, namespace) DO UPDATE SET
                    json_payload = excluded.json_payload,
                    updated_at = excluded.updated_at
                WHERE excluded.updated_at >= annotations.updated_at;
                """;
            using var cmd = CreateCmd(conn, tx, sql);
            cmd.Parameters.AddWithValue("@entity_type", annotation.EntityType);
            cmd.Parameters.AddWithValue("@entity_id", annotation.EntityId);
            cmd.Parameters.AddWithValue("@ns", annotation.Namespace);
            cmd.Parameters.AddWithValue("@json_payload", payload);
            cmd.Parameters.AddWithValue("@updated_at", annotation.UpdatedAt.ToUnixTimeMilliseconds());
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task DeleteAnnotationAsync(
        string entityType,
        string entityId,
        string @namespace,
        CancellationToken ct = default)
        => await WriteAsync(async (conn, tx, token) =>
        {
            using var cmd = CreateCmd(conn, tx, """
                DELETE FROM annotations
                WHERE entity_type = @entity_type AND entity_id = @entity_id AND namespace = @ns;
                """);
            cmd.Parameters.AddWithValue("@entity_type", entityType);
            cmd.Parameters.AddWithValue("@entity_id", entityId);
            cmd.Parameters.AddWithValue("@ns", @namespace);
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

    // --- Workspace Spec Revisions (immutable history) ---

    public async Task<SpecRevisionRecord?> GetActiveSpecRevisionAsync(CancellationToken ct = default)
        => await ReadAsync(async (conn, token) =>
        {
            const string sql = """
                SELECT id, spec_yaml, sha256, source, summary, created_at, is_active
                FROM spec_revisions WHERE is_active = 1
                ORDER BY created_at DESC, id DESC LIMIT 1;
                """;
            using var cmd = CreateCmd(conn, null, sql);
            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            return await reader.ReadAsync(token).ConfigureAwait(false) ? ReadSpecRevision(reader) : null;
        }, ct).ConfigureAwait(false);

    public async Task<IReadOnlyList<SpecRevisionRecord>> ListSpecRevisionsAsync(int limit = 50, CancellationToken ct = default)
        => await ReadAsync(async (conn, token) =>
        {
            const string sql = """
                SELECT id, spec_yaml, sha256, source, summary, created_at, is_active
                FROM spec_revisions
                ORDER BY created_at DESC, id DESC
                LIMIT @limit;
                """;
            using var cmd = CreateCmd(conn, null, sql);
            cmd.Parameters.AddWithValue("@limit", Math.Max(0, limit));
            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            var list = new List<SpecRevisionRecord>();
            while (await reader.ReadAsync(token).ConfigureAwait(false))
                list.Add(ReadSpecRevision(reader));
            return (IReadOnlyList<SpecRevisionRecord>)list;
        }, ct).ConfigureAwait(false);

    public async Task AddSpecRevisionAsync(SpecRevisionRecord revision, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(revision);
        await WriteAsync(async (conn, tx, token) =>
        {
            if (revision.IsActive)
                await ExecAsync(conn, tx, "UPDATE spec_revisions SET is_active = 0 WHERE is_active = 1;", token).ConfigureAwait(false);

            const string sql = """
                INSERT INTO spec_revisions(id, spec_yaml, sha256, source, summary, created_at, is_active)
                VALUES (@id, @spec_yaml, @sha256, @source, @summary, @created_at, @is_active);
                """;
            using var cmd = CreateCmd(conn, tx, sql);
            cmd.Parameters.AddWithValue("@id", revision.Id);
            cmd.Parameters.AddWithValue("@spec_yaml", revision.SpecYaml);
            cmd.Parameters.AddWithValue("@sha256", revision.Sha256);
            cmd.Parameters.AddWithValue("@source", revision.Source);
            cmd.Parameters.AddWithValue("@summary", DbVal(revision.Summary));
            cmd.Parameters.AddWithValue("@created_at", revision.CreatedAt.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("@is_active", revision.IsActive ? 1 : 0);
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task SetActiveSpecRevisionAsync(string revisionId, CancellationToken ct = default)
        => await WriteAsync(async (conn, tx, token) =>
        {
            using (var checkCmd = CreateCmd(conn, tx, "SELECT 1 FROM spec_revisions WHERE id = @id LIMIT 1;"))
            {
                checkCmd.Parameters.AddWithValue("@id", revisionId);
                if (await checkCmd.ExecuteScalarAsync(token).ConfigureAwait(false) is null)
                    throw new InvalidOperationException($"Spec revision '{revisionId}' does not exist.");
            }

            await ExecAsync(conn, tx, "UPDATE spec_revisions SET is_active = 0 WHERE is_active = 1;", token).ConfigureAwait(false);
            using var setCmd = CreateCmd(conn, tx, "UPDATE spec_revisions SET is_active = 1 WHERE id = @id;");
            setCmd.Parameters.AddWithValue("@id", revisionId);
            await setCmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

    // --- Installed Packs & Keymaps (v2 synced workspace state) ---

    public async Task<IReadOnlyList<SyncedPackRef>> GetInstalledPacksAsync(CancellationToken ct = default)
        => await ReadAsync(async (conn, token) =>
        {
            const string sql = "SELECT slug, version, sha256, enabled, updated_at FROM installed_packs ORDER BY slug ASC;";
            using var cmd = CreateCmd(conn, null, sql);
            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            var list = new List<SyncedPackRef>();
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                list.Add(new SyncedPackRef(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetInt64(3) != 0,
                    DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(4))));
            }
            return (IReadOnlyList<SyncedPackRef>)list;
        }, ct).ConfigureAwait(false);

    public async Task UpsertInstalledPackAsync(SyncedPackRef pack, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pack);
        await WriteAsync(async (conn, tx, token) =>
        {
            const string sql = """
                INSERT INTO installed_packs(slug, version, sha256, enabled, updated_at)
                VALUES (@slug, @version, @sha256, @enabled, @updated_at)
                ON CONFLICT(slug) DO UPDATE SET
                    version = excluded.version,
                    sha256 = excluded.sha256,
                    enabled = excluded.enabled,
                    updated_at = excluded.updated_at
                WHERE excluded.updated_at >= installed_packs.updated_at;
                """;
            using var cmd = CreateCmd(conn, tx, sql);
            cmd.Parameters.AddWithValue("@slug", pack.Slug);
            cmd.Parameters.AddWithValue("@version", pack.Version);
            cmd.Parameters.AddWithValue("@sha256", pack.Sha256);
            cmd.Parameters.AddWithValue("@enabled", pack.Enabled ? 1 : 0);
            cmd.Parameters.AddWithValue("@updated_at", pack.UpdatedAt.ToUnixTimeMilliseconds());
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyDictionary<string, string>> GetKeymapsAsync(CancellationToken ct = default)
        => await ReadAsync(async (conn, token) =>
        {
            const string sql = "SELECT action_id, chord FROM keymaps ORDER BY action_id ASC;";
            using var cmd = CreateCmd(conn, null, sql);
            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            var dict = new Dictionary<string, string>(StringComparer.Ordinal);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
                dict[reader.GetString(0)] = reader.GetString(1);
            return (IReadOnlyDictionary<string, string>)dict;
        }, ct).ConfigureAwait(false);

    public async Task SetKeymapAsync(string actionId, string chord, DateTimeOffset? updatedAt = null, CancellationToken ct = default)
        => await WriteAsync(async (conn, tx, token) =>
        {
            const string sql = """
                INSERT INTO keymaps(action_id, chord, updated_at)
                VALUES (@action_id, @chord, @updated_at)
                ON CONFLICT(action_id) DO UPDATE SET
                    chord = excluded.chord,
                    updated_at = excluded.updated_at
                WHERE excluded.updated_at >= keymaps.updated_at;
                """;
            using var cmd = CreateCmd(conn, tx, sql);
            cmd.Parameters.AddWithValue("@action_id", actionId);
            cmd.Parameters.AddWithValue("@chord", chord);
            cmd.Parameters.AddWithValue("@updated_at", (updatedAt ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds());
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

    // --- Error Logs (device-local, never synced) ---

    public async Task AddErrorLogAsync(ErrorLogEntry entry, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        await WriteAsync(async (conn, tx, token) =>
        {
            const string sql = """
                INSERT INTO error_logs(scope, message, detail, created_at, account_id, severity)
                VALUES (@scope, @message, @detail, @created_at, @account_id, @severity);
                """;
            using (var cmd = CreateCmd(conn, tx, sql))
            {
                cmd.Parameters.AddWithValue("@scope", entry.Scope);
                cmd.Parameters.AddWithValue("@message", entry.Message);
                cmd.Parameters.AddWithValue("@detail", DbVal(entry.Detail));
                cmd.Parameters.AddWithValue("@created_at", entry.CreatedAt.ToUnixTimeMilliseconds());
                cmd.Parameters.AddWithValue("@account_id", DbVal(entry.AccountId));
                cmd.Parameters.AddWithValue("@severity", entry.Severity);
                await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            using var pruneCmd = CreateCmd(conn, tx, """
                DELETE FROM error_logs
                WHERE id NOT IN (SELECT id FROM error_logs ORDER BY id DESC LIMIT @keep);
                """);
            pruneCmd.Parameters.AddWithValue("@keep", MaxErrorLogs);
            await pruneCmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ErrorLogEntry>> ListErrorLogsAsync(int limit = 200, int offset = 0, CancellationToken ct = default)
        => await ReadAsync(async (conn, token) =>
        {
            const string sql = """
                SELECT id, scope, message, detail, created_at, account_id, severity
                FROM error_logs
                ORDER BY created_at DESC, id DESC
                LIMIT @limit OFFSET @offset;
                """;
            using var cmd = CreateCmd(conn, null, sql);
            cmd.Parameters.AddWithValue("@limit", Math.Max(0, limit));
            cmd.Parameters.AddWithValue("@offset", Math.Max(0, offset));
            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            var list = new List<ErrorLogEntry>();
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                list.Add(new ErrorLogEntry(
                    reader.GetInt64(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    ReadOptString(reader, 3),
                    DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(4)),
                    ReadOptString(reader, 5),
                    reader.GetString(6)));
            }
            return (IReadOnlyList<ErrorLogEntry>)list;
        }, ct).ConfigureAwait(false);

    public async Task ClearErrorLogsAsync(CancellationToken ct = default)
        => await WriteAsync(async (conn, tx, token) =>
        {
            await ExecAsync(conn, tx, "DELETE FROM error_logs;", token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

    // --- E2EE Syncable State Export / Merge (strict 14-key allowlist + v2 malleable state) ---

    public async Task<SyncableStateSnapshot> ExportSyncableStateAsync(
        DateTimeOffset? since = null,
        CancellationToken ct = default)
        => await ReadAsync(async (conn, token) =>
        {
            var sinceMs = since.HasValue ? since.Value.ToUnixTimeMilliseconds() : 0L;

            // 1. Trusted senders
            var trusted = new List<ScamTrustedSender>();
            using (var cmd = CreateCmd(conn, null, """
                SELECT sender_email, created_at FROM scam_trusted_senders
                WHERE created_at >= @since ORDER BY sender_email ASC;
                """))
            {
                cmd.Parameters.AddWithValue("@since", sinceMs);
                using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    var email = reader.GetString(0).Trim().ToLowerInvariant();
                    if (email.Length > 0)
                        trusted.Add(new ScamTrustedSender(email, DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(1))));
                }
            }

            // 2. Blocked entries (RemoteRuleId is NEVER exported!)
            var blocked = new List<ScamBlockedEntry>();
            using (var cmd = CreateCmd(conn, null, """
                SELECT kind, value, reason, created_at FROM blocklist
                WHERE created_at >= @since ORDER BY kind ASC, value ASC;
                """))
            {
                cmd.Parameters.AddWithValue("@since", sinceMs);
                using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    var kind = reader.GetString(0).Trim().ToLowerInvariant();
                    var val = NormalizeBlockedValue(kind, reader.GetString(1));
                    if (kind is ("sender" or "domain") && val.Length > 0)
                    {
                        blocked.Add(new ScamBlockedEntry(
                            kind,
                            val,
                            reader.GetString(2),
                            DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(3)),
                            RemoteRuleId: null));
                    }
                }
            }

            // 3. Remote image allowlist
            var allowlist = new List<RemoteImageAllowEntry>();
            using (var cmd = CreateCmd(conn, null, """
                SELECT kind, value, created_at FROM remote_image_allowlist
                WHERE kind IN ('sender', 'thread') AND created_at >= @since
                ORDER BY kind ASC, value ASC;
                """))
            {
                cmd.Parameters.AddWithValue("@since", sinceMs);
                using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    var kind = reader.GetString(0).Trim().ToLowerInvariant();
                    var val = NormalizeAllowValue(kind, reader.GetString(1));
                    if (val.Length > 0)
                        allowlist.Add(new RemoteImageAllowEntry(kind, val, DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(2))));
                }
            }

            // 4. Explicit user Scam Shield verdicts ("safe" or "scam")
            var verdicts = new List<ScamUserVerdictEntry>();
            using (var cmd = CreateCmd(conn, null, """
                SELECT message_id, thread_id, account_id, user_verdict, COALESCE(user_verdict_at, checked_at) AS ts
                FROM scam_assessments
                WHERE user_verdict IN ('safe', 'scam') AND COALESCE(user_verdict_at, checked_at) >= @since
                ORDER BY ts ASC, message_id ASC;
                """))
            {
                cmd.Parameters.AddWithValue("@since", sinceMs);
                using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    verdicts.Add(new ScamUserVerdictEntry(
                        reader.GetString(0),
                        reader.GetString(1),
                        reader.GetString(2),
                        reader.GetString(3),
                        DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(4))));
                }
            }

            // 5. STRICT 14-key preference allowlist only (never secrets/tokens/unknown keys)
            var rawSettings = new Dictionary<string, string>(StringComparer.Ordinal);
            using (var cmd = CreateCmd(conn, null, "SELECT key, value FROM settings ORDER BY key ASC;"))
            {
                using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                    rawSettings[reader.GetString(0)] = reader.GetString(1);
            }
            var safePrefs = SyncableStateSnapshot.FilterSafePreferences(rawSettings);

            // 6. v2 Workspace specs
            var specs = new List<SpecRevisionRecord>();
            using (var cmd = CreateCmd(conn, null, """
                SELECT id, spec_yaml, sha256, source, summary, created_at, is_active
                FROM spec_revisions WHERE created_at >= @since
                ORDER BY created_at ASC, id ASC;
                """))
            {
                cmd.Parameters.AddWithValue("@since", sinceMs);
                using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                    specs.Add(ReadSpecRevision(reader));
            }

            // 7. v2 Installed packs
            var packs = new List<SyncedPackRef>();
            using (var cmd = CreateCmd(conn, null, """
                SELECT slug, version, sha256, enabled, updated_at FROM installed_packs
                WHERE updated_at >= @since ORDER BY slug ASC;
                """))
            {
                cmd.Parameters.AddWithValue("@since", sinceMs);
                using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    packs.Add(new SyncedPackRef(
                        reader.GetString(0),
                        reader.GetString(1),
                        reader.GetString(2),
                        reader.GetInt64(3) != 0,
                        DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(4))));
                }
            }

            // 8. v2 Keymaps
            var keymaps = new Dictionary<string, string>(StringComparer.Ordinal);
            using (var cmd = CreateCmd(conn, null, """
                SELECT action_id, chord FROM keymaps
                WHERE updated_at >= @since ORDER BY action_id ASC;
                """))
            {
                cmd.Parameters.AddWithValue("@since", sinceMs);
                using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                    keymaps[reader.GetString(0)] = reader.GetString(1);
            }

            // 9. v2 Annotations
            var annotations = new List<AnnotationRecord>();
            using (var cmd = CreateCmd(conn, null, """
                SELECT entity_type, entity_id, namespace, json_payload, updated_at FROM annotations
                WHERE updated_at >= @since
                ORDER BY entity_type ASC, entity_id ASC, namespace ASC;
                """))
            {
                cmd.Parameters.AddWithValue("@since", sinceMs);
                using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    annotations.Add(new AnnotationRecord(
                        reader.GetString(0),
                        reader.GetString(1),
                        reader.GetString(2),
                        reader.GetString(3),
                        DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(4))));
                }
            }

            return new SyncableStateSnapshot
            {
                SchemaVersion = SyncableStateSnapshot.SchemaVersionV2,
                ExportedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ScamTrustedSenders = trusted,
                ScamBlockedEntries = blocked,
                RemoteImageAllowlist = allowlist,
                ScamUserVerdicts = verdicts,
                Preferences = safePrefs,
                WorkspaceSpecs = specs,
                InstalledPacks = packs,
                Keymaps = keymaps,
                Annotations = annotations
            };
        }, ct).ConfigureAwait(false);

    public async Task MergeSyncableStateAsync(SyncableStateSnapshot snapshot, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.SchemaVersion is not (SyncableStateSnapshot.SchemaVersionV1 or SyncableStateSnapshot.SchemaVersionV2))
            throw new InvalidDataException($"Unsupported sync schema version: {snapshot.SchemaVersion}.");

        var incomingTs = Math.Max(0L, snapshot.ExportedAtMs);

        await WriteAsync(async (conn, tx, token) =>
        {
            // 1. Trusted senders (LWW by created_at)
            foreach (var entry in snapshot.ScamTrustedSenders)
            {
                var email = entry.SenderEmail.Trim().ToLowerInvariant();
                if (email.Length == 0) continue;
                var ts = Math.Max(0L, entry.CreatedAt.ToUnixTimeMilliseconds());
                using var cmd = CreateCmd(conn, tx, """
                    INSERT INTO scam_trusted_senders(sender_email, created_at) VALUES (@email, @ts)
                    ON CONFLICT(sender_email) DO UPDATE SET
                        created_at = MAX(scam_trusted_senders.created_at, excluded.created_at);
                    """);
                cmd.Parameters.AddWithValue("@email", email);
                cmd.Parameters.AddWithValue("@ts", ts);
                await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            // 2. Blocked entries (LWW by created_at; never touches local remote_rule_id)
            foreach (var entry in snapshot.ScamBlockedEntries)
            {
                var kind = entry.Kind.Trim().ToLowerInvariant();
                if (kind is not ("sender" or "domain")) continue;
                var value = NormalizeBlockedValue(kind, entry.Value);
                if (value.Length == 0) continue;
                var ts = Math.Max(0L, entry.CreatedAt.ToUnixTimeMilliseconds());
                using var cmd = CreateCmd(conn, tx, """
                    INSERT INTO blocklist(kind, value, reason, created_at, remote_rule_id)
                    VALUES (@kind, @value, @reason, @ts, NULL)
                    ON CONFLICT(kind, value) DO UPDATE SET
                        reason = CASE
                            WHEN excluded.created_at >= blocklist.created_at AND excluded.reason != '' THEN excluded.reason
                            ELSE blocklist.reason
                        END,
                        created_at = MAX(blocklist.created_at, excluded.created_at);
                    """);
                cmd.Parameters.AddWithValue("@kind", kind);
                cmd.Parameters.AddWithValue("@value", value);
                cmd.Parameters.AddWithValue("@reason", entry.Reason.Trim());
                cmd.Parameters.AddWithValue("@ts", ts);
                await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            // 3. Remote image allowlist (LWW by created_at)
            foreach (var entry in snapshot.RemoteImageAllowlist)
            {
                var kind = entry.Kind.Trim().ToLowerInvariant();
                if (kind is not ("sender" or "thread")) continue;
                var value = NormalizeAllowValue(kind, entry.Value);
                if (value.Length == 0) continue;
                var ts = Math.Max(0L, entry.CreatedAt.ToUnixTimeMilliseconds());
                using var cmd = CreateCmd(conn, tx, """
                    INSERT INTO remote_image_allowlist(kind, value, created_at)
                    VALUES (@kind, @value, @ts)
                    ON CONFLICT(kind, value) DO UPDATE SET
                        created_at = MAX(remote_image_allowlist.created_at, excluded.created_at);
                    """);
                cmd.Parameters.AddWithValue("@kind", kind);
                cmd.Parameters.AddWithValue("@value", value);
                cmd.Parameters.AddWithValue("@ts", ts);
                await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            // 4. User scam verdicts (LWW by user_verdict_at / checked_at)
            foreach (var v in snapshot.ScamUserVerdicts)
            {
                var msgId = v.MessageId.Trim();
                var verdict = v.UserVerdict.Trim().ToLowerInvariant();
                if (msgId.Length == 0 || verdict is not ("safe" or "scam")) continue;
                var ts = Math.Max(0L, v.CheckedAt.ToUnixTimeMilliseconds());
                using var cmd = CreateCmd(conn, tx, """
                    INSERT INTO scam_assessments(
                        message_id, thread_id, account_id, local_score, local_flags_json,
                        ai_verdict_json, user_verdict, checked_at, domain_intel_json, user_verdict_at)
                    VALUES (@msg_id, @thread_id, @account_id, 0, '[]', NULL, @verdict, @ts, NULL, @ts)
                    ON CONFLICT(message_id) DO UPDATE SET
                        user_verdict = excluded.user_verdict,
                        user_verdict_at = excluded.user_verdict_at
                    WHERE excluded.user_verdict_at >= COALESCE(scam_assessments.user_verdict_at, scam_assessments.checked_at);
                    """);
                cmd.Parameters.AddWithValue("@msg_id", msgId);
                cmd.Parameters.AddWithValue("@thread_id", v.ThreadId.Trim());
                cmd.Parameters.AddWithValue("@account_id", v.AccountId.Trim());
                cmd.Parameters.AddWithValue("@verdict", verdict);
                cmd.Parameters.AddWithValue("@ts", ts);
                await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            // 5. STRICT 14-key preference allowlist only (reject/ignore secrets & unknown keys; LWW by ExportedAtMs)
            foreach (var (key, value) in SyncableStateSnapshot.FilterSafePreferences(snapshot.Preferences))
            {
                using var cmd = CreateCmd(conn, tx, """
                    INSERT INTO settings(key, value, updated_at)
                    VALUES (@key, @value, @ts)
                    ON CONFLICT(key) DO UPDATE SET
                        value = excluded.value,
                        updated_at = excluded.updated_at
                    WHERE excluded.updated_at >= settings.updated_at;
                    """);
                cmd.Parameters.AddWithValue("@key", key);
                cmd.Parameters.AddWithValue("@value", value);
                cmd.Parameters.AddWithValue("@ts", incomingTs);
                await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            // 6. v2 Workspace specs (immutable insert; activate only if newer than current active)
            if (snapshot.SchemaVersion >= SyncableStateSnapshot.SchemaVersionV2)
            {
                SpecRevisionRecord? newestActiveCandidate = null;
                foreach (var rev in snapshot.WorkspaceSpecs)
                {
                    if (string.IsNullOrWhiteSpace(rev.Id)) continue;
                    using var cmd = CreateCmd(conn, tx, """
                        INSERT OR IGNORE INTO spec_revisions(id, spec_yaml, sha256, source, summary, created_at, is_active)
                        VALUES (@id, @spec_yaml, @sha256, @source, @summary, @created_at, 0);
                        """);
                    cmd.Parameters.AddWithValue("@id", rev.Id);
                    cmd.Parameters.AddWithValue("@spec_yaml", rev.SpecYaml);
                    cmd.Parameters.AddWithValue("@sha256", rev.Sha256);
                    cmd.Parameters.AddWithValue("@source", rev.Source);
                    cmd.Parameters.AddWithValue("@summary", DbVal(rev.Summary));
                    cmd.Parameters.AddWithValue("@created_at", rev.CreatedAt.ToUnixTimeMilliseconds());
                    await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);

                    if (rev.IsActive && (newestActiveCandidate is null || rev.CreatedAt > newestActiveCandidate.CreatedAt))
                        newestActiveCandidate = rev;
                }

                if (newestActiveCandidate is not null)
                {
                    long? currentActiveTs = null;
                    using (var curCmd = CreateCmd(conn, tx, """
                        SELECT created_at FROM spec_revisions WHERE is_active = 1
                        ORDER BY created_at DESC LIMIT 1;
                        """))
                    {
                        var scalar = await curCmd.ExecuteScalarAsync(token).ConfigureAwait(false);
                        if (scalar is long l) currentActiveTs = l;
                    }

                    if (currentActiveTs is null || newestActiveCandidate.CreatedAt.ToUnixTimeMilliseconds() > currentActiveTs.Value)
                    {
                        await ExecAsync(conn, tx, "UPDATE spec_revisions SET is_active = 0 WHERE is_active = 1;", token).ConfigureAwait(false);
                        using var actCmd = CreateCmd(conn, tx, "UPDATE spec_revisions SET is_active = 1 WHERE id = @id;");
                        actCmd.Parameters.AddWithValue("@id", newestActiveCandidate.Id);
                        await actCmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                    }
                }

                // 7. v2 Installed packs (LWW by updated_at)
                foreach (var pack in snapshot.InstalledPacks)
                {
                    if (string.IsNullOrWhiteSpace(pack.Slug)) continue;
                    using var cmd = CreateCmd(conn, tx, """
                        INSERT INTO installed_packs(slug, version, sha256, enabled, updated_at)
                        VALUES (@slug, @version, @sha256, @enabled, @updated_at)
                        ON CONFLICT(slug) DO UPDATE SET
                            version = excluded.version,
                            sha256 = excluded.sha256,
                            enabled = excluded.enabled,
                            updated_at = excluded.updated_at
                        WHERE excluded.updated_at >= installed_packs.updated_at;
                        """);
                    cmd.Parameters.AddWithValue("@slug", pack.Slug);
                    cmd.Parameters.AddWithValue("@version", pack.Version);
                    cmd.Parameters.AddWithValue("@sha256", pack.Sha256);
                    cmd.Parameters.AddWithValue("@enabled", pack.Enabled ? 1 : 0);
                    cmd.Parameters.AddWithValue("@updated_at", Math.Max(0L, pack.UpdatedAt.ToUnixTimeMilliseconds()));
                    await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }

                // 8. v2 Keymaps (LWW by ExportedAtMs)
                foreach (var (actionId, chord) in snapshot.Keymaps)
                {
                    if (string.IsNullOrWhiteSpace(actionId)) continue;
                    using var cmd = CreateCmd(conn, tx, """
                        INSERT INTO keymaps(action_id, chord, updated_at)
                        VALUES (@action_id, @chord, @ts)
                        ON CONFLICT(action_id) DO UPDATE SET
                            chord = excluded.chord,
                            updated_at = excluded.updated_at
                        WHERE excluded.updated_at >= keymaps.updated_at;
                        """);
                    cmd.Parameters.AddWithValue("@action_id", actionId);
                    cmd.Parameters.AddWithValue("@chord", chord);
                    cmd.Parameters.AddWithValue("@ts", incomingTs);
                    await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }

                // 9. v2 Annotations (LWW by updated_at; validate JSON)
                foreach (var ann in snapshot.Annotations)
                {
                    if (string.IsNullOrWhiteSpace(ann.EntityType) ||
                        string.IsNullOrWhiteSpace(ann.EntityId) ||
                        string.IsNullOrWhiteSpace(ann.Namespace))
                        continue;

                    var payload = string.IsNullOrWhiteSpace(ann.JsonPayload) ? "{}" : ann.JsonPayload;
                    if (!IsValidJson(payload))
                        continue;

                    using var cmd = CreateCmd(conn, tx, """
                        INSERT INTO annotations(entity_type, entity_id, namespace, json_payload, updated_at)
                        VALUES (@entity_type, @entity_id, @ns, @json_payload, @updated_at)
                        ON CONFLICT(entity_type, entity_id, namespace) DO UPDATE SET
                            json_payload = excluded.json_payload,
                            updated_at = excluded.updated_at
                        WHERE excluded.updated_at >= annotations.updated_at;
                        """);
                    cmd.Parameters.AddWithValue("@entity_type", ann.EntityType);
                    cmd.Parameters.AddWithValue("@entity_id", ann.EntityId);
                    cmd.Parameters.AddWithValue("@ns", ann.Namespace);
                    cmd.Parameters.AddWithValue("@json_payload", payload);
                    cmd.Parameters.AddWithValue("@updated_at", Math.Max(0L, ann.UpdatedAt.ToUnixTimeMilliseconds()));
                    await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }
            }
        }, ct).ConfigureAwait(false);
    }

    // --- Thread Rollup ---

    private static async Task RecalculateThreadRollupAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string threadId,
        CancellationToken ct)
    {
        const string selectSql = """
            SELECT subject, snippet, date_ms, is_read, is_starred, has_attachments, labels_json
            FROM messages
            WHERE thread_id = @thread_id
            ORDER BY date_ms DESC, id DESC;
            """;
        int count = 0;
        int unread = 0;
        bool starred = false;
        bool hasAttachments = false;
        long lastDate = 0;
        string? latestSubject = null;
        string? latestSnippet = null;
        var labelSet = new SortedSet<string>(StringComparer.Ordinal);

        using (var cmd = CreateCmd(conn, tx, selectSql))
        {
            cmd.Parameters.AddWithValue("@thread_id", threadId);
            using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                if (count == 0)
                {
                    latestSubject = reader.GetString(0);
                    latestSnippet = reader.GetString(1);
                    lastDate = reader.GetInt64(2);
                }
                count++;
                if (reader.GetInt64(3) == 0) unread++;
                if (reader.GetInt64(4) != 0) starred = true;
                if (reader.GetInt64(5) != 0) hasAttachments = true;
                foreach (var lbl in DeserializeStrings(reader.GetString(6)))
                {
                    if (!string.IsNullOrWhiteSpace(lbl))
                        labelSet.Add(lbl);
                }
            }
        }

        var updateSql = count == 0
            ? """
              UPDATE threads SET
                  message_count = 0, unread_count = 0, is_starred = 0, has_attachments = 0
              WHERE id = @id;
              """
            : """
              UPDATE threads SET
                  subject = @subject,
                  snippet = @snippet,
                  message_count = @message_count,
                  unread_count = @unread_count,
                  is_starred = @is_starred,
                  has_attachments = @has_attachments,
                  last_message_at = @last_message_at,
                  labels_json = @labels_json
              WHERE id = @id;
              """;
        using var upd = CreateCmd(conn, tx, updateSql);
        upd.Parameters.AddWithValue("@id", threadId);
        if (count > 0)
        {
            upd.Parameters.AddWithValue("@subject", latestSubject ?? string.Empty);
            upd.Parameters.AddWithValue("@snippet", latestSnippet ?? string.Empty);
            upd.Parameters.AddWithValue("@message_count", count);
            upd.Parameters.AddWithValue("@unread_count", unread);
            upd.Parameters.AddWithValue("@is_starred", starred ? 1 : 0);
            upd.Parameters.AddWithValue("@has_attachments", hasAttachments ? 1 : 0);
            upd.Parameters.AddWithValue("@last_message_at", lastDate);
            upd.Parameters.AddWithValue("@labels_json", SerializeStrings(labelSet.ToArray()));
        }
        await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    // --- Core Execution Helpers ---

    private async Task<T> ReadAsync<T>(Func<SqliteConnection, CancellationToken, Task<T>> action, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var conn = await EnsureOpenLockedAsync(ct).ConfigureAwait(false);
            return await action(conn, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task WriteAsync(Func<SqliteConnection, SqliteTransaction, CancellationToken, Task> action, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var conn = await EnsureOpenLockedAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            await action(conn, tx, ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
        RaiseDataChanged();
    }

    private static SqliteCommand CreateCmd(SqliteConnection conn, SqliteTransaction? tx, string sql)
    {
        var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        return cmd;
    }

    private static async Task ExecAsync(SqliteConnection conn, SqliteTransaction? tx, string sql, CancellationToken ct)
    {
        using var cmd = CreateCmd(conn, tx, sql);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static object DbVal(string? value) => value is null ? DBNull.Value : value;
    private static string? ReadOptString(SqliteDataReader r, int ordinal) => r.IsDBNull(ordinal) ? null : r.GetString(ordinal);

    private static string SerializeStrings(IReadOnlyList<string> values)
        => JsonSerializer.Serialize(values, DataJsonContext.Default.IReadOnlyListString);

    private static IReadOnlyList<string> DeserializeStrings(string json)
        => string.IsNullOrWhiteSpace(json)
            ? []
            : JsonSerializer.Deserialize(json, DataJsonContext.Default.IReadOnlyListString) ?? [];

    private static string NormalizeDomain(string domain) => domain.Trim().TrimStart('@').ToLowerInvariant();

    private static string NormalizeBlockedValue(string kind, string value)
    {
        var trimmed = value.Trim().ToLowerInvariant();
        return kind == "domain" ? trimmed.TrimStart('@') : trimmed;
    }

    private static string NormalizeAllowValue(string kind, string value)
        => kind == "sender" ? value.Trim().ToLowerInvariant() : value.Trim();

    private static void ValidateJson(string payload)
    {
        try
        {
            using var _ = JsonDocument.Parse(payload);
        }
        catch (JsonException ex)
        {
            throw new ArgumentException("Annotation payload must be valid JSON.", nameof(payload), ex);
        }
    }

    private static bool IsValidJson(string payload)
    {
        try
        {
            using var _ = JsonDocument.Parse(payload);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static AccountRecord ReadAccount(SqliteDataReader r) => new(
        r.GetString(0),
        r.GetString(1),
        r.GetString(2),
        r.GetString(3),
        ReadOptString(r, 4),
        ReadOptString(r, 5),
        r.GetInt64(6) != 0,
        DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(7)),
        DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(8)),
        r.IsDBNull(9) ? null : DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(9)),
        ReadOptString(r, 10),
        r.GetInt64(11) != 0,
        r.GetInt64(12) != 0,
        r.GetInt64(13) != 0);

    private static MessageRecord ReadMessage(SqliteDataReader r) => new(
        r.GetString(0),
        r.GetString(1),
        r.GetString(2),
        new EmailAddress(r.GetString(3), r.GetString(4)),
        JsonSerializer.Deserialize(r.GetString(5), DataJsonContext.Default.IReadOnlyListEmailAddress) ?? [],
        JsonSerializer.Deserialize(r.GetString(6), DataJsonContext.Default.IReadOnlyListEmailAddress) ?? [],
        r.GetString(7),
        r.GetString(8),
        r.GetString(9),
        DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(10)),
        r.GetInt64(11) != 0,
        r.GetInt64(12) != 0,
        r.GetInt64(13) != 0,
        r.GetString(14),
        DeserializeStrings(r.GetString(15)),
        JsonSerializer.Deserialize(r.GetString(16), DataJsonContext.Default.IReadOnlyListAttachmentRecord) ?? [],
        DeserializeStrings(r.GetString(17)),
        (int)r.GetInt64(18));

    private static ThreadRecord ReadThread(SqliteDataReader r) => new(
        r.GetString(0),
        r.GetString(1),
        r.GetString(2),
        r.GetString(3),
        (int)r.GetInt64(4),
        (int)r.GetInt64(5),
        r.GetInt64(6) != 0,
        r.GetInt64(7) != 0,
        DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(8)),
        DeserializeStrings(r.GetString(9)));

    private static DraftRecord ReadDraft(SqliteDataReader r) => new(
        r.GetString(0),
        r.GetString(1),
        ReadOptString(r, 2),
        ReadOptString(r, 3),
        ReadOptString(r, 4),
        JsonSerializer.Deserialize(r.GetString(5), DataJsonContext.Default.IReadOnlyListEmailAddress) ?? [],
        JsonSerializer.Deserialize(r.GetString(6), DataJsonContext.Default.IReadOnlyListEmailAddress) ?? [],
        JsonSerializer.Deserialize(r.GetString(7), DataJsonContext.Default.IReadOnlyListEmailAddress) ?? [],
        r.GetString(8),
        r.GetString(9),
        ReadOptString(r, 10),
        JsonSerializer.Deserialize(r.GetString(11), DataJsonContext.Default.IReadOnlyListAttachmentRecord) ?? [],
        DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(12)),
        r.IsDBNull(13) ? null : DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(13)));

    private static ScamAssessmentRecord ReadScamAssessment(SqliteDataReader r) => new(
        r.GetString(0),
        r.GetString(1),
        r.GetString(2),
        (int)r.GetInt64(3),
        DeserializeStrings(r.GetString(4)),
        r.IsDBNull(5) ? null : JsonSerializer.Deserialize(r.GetString(5), DataJsonContext.Default.AiVerdict),
        ReadOptString(r, 6),
        DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(7)),
        r.IsDBNull(8) ? null : JsonSerializer.Deserialize(r.GetString(8), DataJsonContext.Default.DomainIntelRecord),
        r.IsDBNull(9) ? null : DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(9)));

    private static SpecRevisionRecord ReadSpecRevision(SqliteDataReader r) => new(
        r.GetString(0),
        r.GetString(1),
        r.GetString(2),
        r.GetString(3),
        ReadOptString(r, 4),
        DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(5)),
        r.GetInt64(6) != 0);

    private static void BindOutboxOp(SqliteCommand cmd, OutboxOpRecord op)
    {
        cmd.Parameters.AddWithValue("@id", op.Id);
        cmd.Parameters.AddWithValue("@account_id", op.AccountId);
        cmd.Parameters.AddWithValue("@kind", op.Kind);
        cmd.Parameters.AddWithValue("@payload_json", op.PayloadJson);
        cmd.Parameters.AddWithValue("@status", op.Status);
        cmd.Parameters.AddWithValue("@attempts", op.Attempts);
        cmd.Parameters.AddWithValue("@last_error", DbVal(op.LastError));
        cmd.Parameters.AddWithValue("@created_at", op.CreatedAt.ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("@updated_at", op.UpdatedAt.ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("@next_attempt_at", op.NextAttemptAt.HasValue ? op.NextAttemptAt.Value.ToUnixTimeMilliseconds() : DBNull.Value);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _connection?.Dispose();
        _connection = null;
        _gate.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        if (_connection is not null)
        {
            await _connection.DisposeAsync().ConfigureAwait(false);
            _connection = null;
        }
        _gate.Dispose();
    }
}
