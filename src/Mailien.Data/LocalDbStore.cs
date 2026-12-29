using System.Text;
using System.Text.Json;
using Mailien.Domain;
using Mailien.Domain.Contracts;
using Microsoft.Data.Sqlite;

namespace Mailien.Data;

public sealed record ThreadMessageBrief(
    string MessageId,
    string ThreadId,
    string AccountId,
    string FromName,
    string FromEmail,
    string Subject,
    string Snippet,
    DateTimeOffset Date,
    bool IsRead,
    bool IsStarred,
    bool HasListUnsubscribe,
    string AuthResults,
    IReadOnlyList<string> Labels,
    IReadOnlyList<AttachmentRecord> Attachments,
    int LocalScamScore,
    string BodyTextPrefix,
    string? BodyHtmlPrefix);

public sealed record ThreadMessageMetadata(
    string MessageId,
    string AccountId,
    bool IsRead,
    bool IsStarred,
    IReadOnlyList<string> Labels);

public sealed class LocalDbStore : ILocalStore, IDisposable, IAsyncDisposable
{
    const int MaxErrorLogs = 500;
    readonly bool isMemory;
    readonly SemaphoreSlim gate = new(1, 1);
    SqliteConnection? connection;
    bool initialized;
    bool disposed;

    public event Action? DataChanged;

    public string DbPath { get; }

    public LocalDbStore(string? dbPath = null)
    {
        if (string.IsNullOrWhiteSpace(dbPath) ||
            string.Equals(dbPath.Trim(), ":memory:", StringComparison.OrdinalIgnoreCase))
        {
            DbPath = ":memory:";
            isMemory = true;
        }
        else
        {
            DbPath = Path.GetFullPath(dbPath);
            isMemory = false;
        }
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _ = await EnsureOpenLockedAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _ = gate.Release();
        }
    }

    public async Task<T> ExecuteReadAsync<T>(
        Func<SqliteConnection, CancellationToken, Task<T>> reader,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ObjectDisposedException.ThrowIf(disposed, this);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var conn = await EnsureOpenLockedAsync(ct).ConfigureAwait(false);
            return await reader(conn, ct).ConfigureAwait(false);
        }
        finally
        {
            _ = gate.Release();
        }
    }

    public static string BuildFtsPrefixQuery(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        string[] parts = raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var tokens = new List<string>(parts.Length);
        foreach (string part in parts)
        {
            string sanitized = part.Replace("\0", string.Empty, StringComparison.Ordinal)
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

    async Task<SqliteConnection> EnsureOpenLockedAsync(CancellationToken ct)
    {
        if (initialized && connection is not null)
            return connection;

        if (!isMemory)
        {
            string? dir = Path.GetDirectoryName(DbPath);
            if (!string.IsNullOrEmpty(dir))
                _ = Directory.CreateDirectory(dir);
        }

        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = DbPath,
            Mode = isMemory ? SqliteOpenMode.Memory : SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Default,
            Pooling = false
        };

        var conn = new SqliteConnection(csb.ToString());
        await conn.OpenAsync(ct).ConfigureAwait(false);

        await ExecAsync(conn, null, "PRAGMA foreign_keys = ON;", ct).ConfigureAwait(false);
        await ExecAsync(conn, null, "PRAGMA busy_timeout = 5000;", ct).ConfigureAwait(false);
        if (!isMemory)
        {
            await ExecAsync(conn, null, "PRAGMA journal_mode = WAL;", ct).ConfigureAwait(false);
            await ExecAsync(conn, null, "PRAGMA synchronous = NORMAL;", ct).ConfigureAwait(false);
        }

        await SqliteSchemaMigrator.MigrateAsync(conn, isMemory, DbPath, ct).ConfigureAwait(false);

        connection = conn;
        initialized = true;
        return conn;
    }

    void RaiseDataChanged() => DataChanged?.Invoke();

    // --- Accounts ---

    public async Task<IReadOnlyList<AccountRecord>> GetAccountsAsync(CancellationToken ct = default)
        => await ReadAsync(async (conn, token) =>
        {
            const string sql = """
                SELECT id, email, display_name, provider, server_url, username, enabled,
                       created_at, updated_at, last_synced_at, last_error,
                       supports_jmap, supports_caldav, supports_carddav,
                       caldav_url, carddav_url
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
                       supports_jmap, supports_caldav, supports_carddav,
                       caldav_url, carddav_url
                FROM accounts WHERE id = @id;
                """;
            using var cmd = CreateCmd(conn, null, sql);
            _ = cmd.Parameters.AddWithValue("@id", accountId);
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
                    supports_jmap, supports_caldav, supports_carddav,
                    caldav_url, carddav_url)
                VALUES (
                    @id, @email, @display_name, @provider, @server_url, @username, @enabled,
                    @created_at, @updated_at, @last_synced_at, @last_error,
                    @supports_jmap, @supports_caldav, @supports_carddav,
                    @caldav_url, @carddav_url)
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
                    supports_carddav = excluded.supports_carddav,
                    caldav_url = excluded.caldav_url,
                    carddav_url = excluded.carddav_url;
                """;
            using var cmd = CreateCmd(conn, tx, sql);
            _ = cmd.Parameters.AddWithValue("@id", account.Id);
            _ = cmd.Parameters.AddWithValue("@email", account.Email);
            _ = cmd.Parameters.AddWithValue("@display_name", account.DisplayName);
            _ = cmd.Parameters.AddWithValue("@provider", account.Provider);
            _ = cmd.Parameters.AddWithValue("@server_url", DbVal(account.ServerUrl));
            _ = cmd.Parameters.AddWithValue("@username", DbVal(account.Username));
            _ = cmd.Parameters.AddWithValue("@enabled", account.Enabled ? 1 : 0);
            _ = cmd.Parameters.AddWithValue("@created_at", account.CreatedAt.ToUnixTimeMilliseconds());
            _ = cmd.Parameters.AddWithValue("@updated_at", account.UpdatedAt.ToUnixTimeMilliseconds());
            _ = cmd.Parameters.AddWithValue("@last_synced_at", account.LastSyncedAt.HasValue ? account.LastSyncedAt.Value.ToUnixTimeMilliseconds() : DBNull.Value);
            _ = cmd.Parameters.AddWithValue("@last_error", DbVal(account.LastError));
            _ = cmd.Parameters.AddWithValue("@supports_jmap", account.SupportsJmap ? 1 : 0);
            _ = cmd.Parameters.AddWithValue("@supports_caldav", account.SupportsCalDav ? 1 : 0);
            _ = cmd.Parameters.AddWithValue("@supports_carddav", account.SupportsCardDav ? 1 : 0);
            _ = cmd.Parameters.AddWithValue("@caldav_url", DbVal(account.CalDavUrl));
            _ = cmd.Parameters.AddWithValue("@carddav_url", DbVal(account.CardDavUrl));
            _ = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task DeleteAccountAsync(string accountId, CancellationToken ct = default) => await WriteAsync(async (conn, tx, token) =>
                                                                                                   {
                                                                                                       var rows = new List<(long RowId, string MessageId)>();
                                                                                                       using (var findCmd = CreateCmd(conn, tx, "SELECT rowid, id FROM messages WHERE account_id = @id;"))
                                                                                                       {
                                                                                                           _ = findCmd.Parameters.AddWithValue("@id", accountId);
                                                                                                           using var reader = await findCmd.ExecuteReaderAsync(token).ConfigureAwait(false);
                                                                                                           while (await reader.ReadAsync(token).ConfigureAwait(false))
                                                                                                               rows.Add((reader.GetInt64(0), reader.GetString(1)));
                                                                                                       }

                                                                                                       int deletedFts = 0;
                                                                                                       foreach (var (rowId, messageId) in rows)
                                                                                                       {
                                                                                                           using var ftsCmd = CreateCmd(conn, tx, "DELETE FROM messages_fts WHERE rowid = @rowid AND message_id = @msg_id;");
                                                                                                           _ = ftsCmd.Parameters.AddWithValue("@rowid", rowId);
                                                                                                           _ = ftsCmd.Parameters.AddWithValue("@msg_id", messageId);
                                                                                                           deletedFts += await ftsCmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                                                                                                       }

                                                                                                       if (deletedFts < rows.Count)
                                                                                                       {
                                                                                                           using var fallbackCmd = CreateCmd(conn, tx, """
                DELETE FROM messages_fts
                WHERE message_id IN (SELECT id FROM messages WHERE account_id = @id);
                """);
                                                                                                           _ = fallbackCmd.Parameters.AddWithValue("@id", accountId);
                                                                                                           _ = await fallbackCmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                                                                                                       }

                                                                                                       using (var curCmd = CreateCmd(conn, tx, "DELETE FROM sync_cursors WHERE account_id = @id;"))
                                                                                                       {
                                                                                                           _ = curCmd.Parameters.AddWithValue("@id", accountId);
                                                                                                           _ = await curCmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                                                                                                       }

                                                                                                       using var cmd = CreateCmd(conn, tx, "DELETE FROM accounts WHERE id = @id;");
                                                                                                       _ = cmd.Parameters.AddWithValue("@id", accountId);
                                                                                                       _ = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                                                                                                   }, ct).ConfigureAwait(false);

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
            _ = cmd.Parameters.AddWithValue("@account_id", accountId);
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
            _ = cmd.Parameters.AddWithValue("@id", identity.Id);
            _ = cmd.Parameters.AddWithValue("@account_id", identity.AccountId);
            _ = cmd.Parameters.AddWithValue("@email", identity.Email);
            _ = cmd.Parameters.AddWithValue("@name", identity.Name);
            _ = cmd.Parameters.AddWithValue("@reply_to", DbVal(identity.ReplyTo));
            _ = cmd.Parameters.AddWithValue("@signature", identity.Signature);
            _ = cmd.Parameters.AddWithValue("@is_default", identity.IsDefault ? 1 : 0);
            _ = cmd.Parameters.AddWithValue("@may_send", identity.MaySend ? 1 : 0);
            _ = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task DeleteIdentityAsync(string identityId, CancellationToken ct = default)
        => await WriteAsync(async (conn, tx, token) =>
        {
            using var cmd = CreateCmd(conn, tx, "DELETE FROM identities WHERE id = @id;");
            _ = cmd.Parameters.AddWithValue("@id", identityId);
            _ = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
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
            _ = cmd.Parameters.AddWithValue("@account_id", accountId);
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
                _ = cmd.Parameters.AddWithValue("@id", mb.Id);
                _ = cmd.Parameters.AddWithValue("@account_id", mb.AccountId);
                _ = cmd.Parameters.AddWithValue("@name", mb.Name);
                _ = cmd.Parameters.AddWithValue("@parent_id", DbVal(mb.ParentId));
                _ = cmd.Parameters.AddWithValue("@role", DbVal(mb.Role));
                _ = cmd.Parameters.AddWithValue("@total_count", mb.TotalCount);
                _ = cmd.Parameters.AddWithValue("@unread_count", mb.UnreadCount);
                _ = cmd.Parameters.AddWithValue("@sort_order", (long)mb.SortOrder);
                _ = cmd.Parameters.AddWithValue("@is_subscribed", mb.IsSubscribed ? 1 : 0);
                _ = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);
    }

    public async Task DeleteMailboxAsync(string mailboxId, CancellationToken ct = default)
        => await WriteAsync(async (conn, tx, token) =>
        {
            using var cmd = CreateCmd(conn, tx, "DELETE FROM mailboxes WHERE id = @id;");
            _ = cmd.Parameters.AddWithValue("@id", mailboxId);
            _ = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

    // --- Messages ---

    public async Task<MessageRecord?> GetMessageAsync(string messageId, CancellationToken ct = default)
        => await ReadAsync(async (conn, token) =>
        {
            const string sql = """
                SELECT id, account_id, thread_id, from_name, from_email, to_json, cc_json,
                       subject, snippet, body_text, date_ms, is_read, is_starred,
                       has_list_unsubscribe, auth_results, labels_json, attachments_json,
                       link_hosts_json, local_scam_score, body_html
                FROM messages WHERE id = @id;
                """;
            using var cmd = CreateCmd(conn, null, sql);
            _ = cmd.Parameters.AddWithValue("@id", messageId);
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
                       link_hosts_json, local_scam_score, body_html
                FROM messages WHERE thread_id = @thread_id
                ORDER BY date_ms ASC, id ASC;
                """;
            using var cmd = CreateCmd(conn, null, sql);
            _ = cmd.Parameters.AddWithValue("@thread_id", threadId);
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
                    subject, snippet, body_text, body_html, date_ms, is_read, is_starred,
                    has_list_unsubscribe, has_attachments, auth_results, labels_json,
                    attachments_json, link_hosts_json, local_scam_score)
                VALUES (
                    @id, @account_id, @thread_id, @from_name, @from_email, @to_json, @cc_json,
                    @subject, @snippet, @body_text, @body_html, @date_ms, @is_read, @is_starred,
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
                    body_html = excluded.body_html,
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
                string labelsJson = SerializeStrings(m.Labels);
                int hasAttachments = m.Attachments.Any(a => !a.IsInline) ? 1 : 0;

                using (var tCmd = CreateCmd(conn, tx, ensureThreadSql))
                {
                    _ = tCmd.Parameters.AddWithValue("@id", m.ThreadId);
                    _ = tCmd.Parameters.AddWithValue("@account_id", m.AccountId);
                    _ = tCmd.Parameters.AddWithValue("@subject", m.Subject);
                    _ = tCmd.Parameters.AddWithValue("@snippet", m.Snippet);
                    _ = tCmd.Parameters.AddWithValue("@date_ms", m.Date.ToUnixTimeMilliseconds());
                    _ = tCmd.Parameters.AddWithValue("@labels_json", labelsJson);
                    _ = await tCmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }

                // Check existing row and FTS-indexed fields before upserting.
                long? existingRowId = null;
                bool ftsChanged = true;
                using (var prevCmd = CreateCmd(conn, tx, """
                    SELECT rowid, thread_id, subject, from_name, from_email, snippet, body_text
                    FROM messages WHERE id = @id;
                    """))
                {
                    _ = prevCmd.Parameters.AddWithValue("@id", m.Id);
                    using var prevReader = await prevCmd.ExecuteReaderAsync(token).ConfigureAwait(false);
                    if (await prevReader.ReadAsync(token).ConfigureAwait(false))
                    {
                        existingRowId = prevReader.GetInt64(0);
                        string prevThreadId = prevReader.GetString(1);
                        string prevSubject = prevReader.GetString(2);
                        string prevFromName = prevReader.GetString(3);
                        string prevFromEmail = prevReader.GetString(4);
                        string prevSnippet = prevReader.GetString(5);
                        string prevBodyText = prevReader.GetString(6);
                        if (!string.IsNullOrEmpty(prevThreadId))
                            _ = touchedThreads.Add(prevThreadId);

                        ftsChanged = !string.Equals(prevThreadId, m.ThreadId, StringComparison.Ordinal)
                            || !string.Equals(prevSubject, m.Subject, StringComparison.Ordinal)
                            || !string.Equals(prevFromName, m.From.Name, StringComparison.Ordinal)
                            || !string.Equals(prevFromEmail, m.From.Email, StringComparison.Ordinal)
                            || !string.Equals(prevSnippet, m.Snippet, StringComparison.Ordinal)
                            || !string.Equals(prevBodyText, m.BodyText, StringComparison.Ordinal);
                    }
                }

                using (var mCmd = CreateCmd(conn, tx, upsertMsgSql))
                {
                    _ = mCmd.Parameters.AddWithValue("@id", m.Id);
                    _ = mCmd.Parameters.AddWithValue("@account_id", m.AccountId);
                    _ = mCmd.Parameters.AddWithValue("@thread_id", m.ThreadId);
                    _ = mCmd.Parameters.AddWithValue("@from_name", m.From.Name);
                    _ = mCmd.Parameters.AddWithValue("@from_email", m.From.Email);
                    _ = mCmd.Parameters.AddWithValue("@to_json", JsonSerializer.Serialize(m.To, DataJsonContext.Default.IReadOnlyListEmailAddress));
                    _ = mCmd.Parameters.AddWithValue("@cc_json", JsonSerializer.Serialize(m.Cc, DataJsonContext.Default.IReadOnlyListEmailAddress));
                    _ = mCmd.Parameters.AddWithValue("@subject", m.Subject);
                    _ = mCmd.Parameters.AddWithValue("@snippet", m.Snippet);
                    _ = mCmd.Parameters.AddWithValue("@body_text", m.BodyText);
                    _ = mCmd.Parameters.AddWithValue("@body_html", DbVal(m.BodyHtml));
                    _ = mCmd.Parameters.AddWithValue("@date_ms", m.Date.ToUnixTimeMilliseconds());
                    _ = mCmd.Parameters.AddWithValue("@is_read", m.IsRead ? 1 : 0);
                    _ = mCmd.Parameters.AddWithValue("@is_starred", m.IsStarred ? 1 : 0);
                    _ = mCmd.Parameters.AddWithValue("@has_list_unsubscribe", m.HasListUnsubscribe ? 1 : 0);
                    _ = mCmd.Parameters.AddWithValue("@has_attachments", hasAttachments);
                    _ = mCmd.Parameters.AddWithValue("@auth_results", m.AuthResults);
                    _ = mCmd.Parameters.AddWithValue("@labels_json", labelsJson);
                    _ = mCmd.Parameters.AddWithValue("@attachments_json", JsonSerializer.Serialize(m.Attachments, DataJsonContext.Default.IReadOnlyListAttachmentRecord));
                    _ = mCmd.Parameters.AddWithValue("@link_hosts_json", SerializeStrings(m.LinkHosts));
                    _ = mCmd.Parameters.AddWithValue("@local_scam_score", m.LocalScamScore);
                    _ = await mCmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }

                // Keep FTS5 table strictly synchronized with messages.rowid, skipping unchanged text rows.
                if (ftsChanged)
                {
                    long rowId;
                    if (existingRowId.HasValue)
                    {
                        rowId = existingRowId.Value;
                        int deleted;
                        using (var delFts = CreateCmd(conn, tx, "DELETE FROM messages_fts WHERE rowid = @rowid AND message_id = @id;"))
                        {
                            _ = delFts.Parameters.AddWithValue("@rowid", rowId);
                            _ = delFts.Parameters.AddWithValue("@id", m.Id);
                            deleted = await delFts.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                        }
                        if (deleted == 0)
                        {
                            using var fallbackDel = CreateCmd(conn, tx, "DELETE FROM messages_fts WHERE message_id = @id;");
                            _ = fallbackDel.Parameters.AddWithValue("@id", m.Id);
                            _ = await fallbackDel.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        using var rowIdCmd = CreateCmd(conn, tx, "SELECT rowid FROM messages WHERE id = @id;");
                        _ = rowIdCmd.Parameters.AddWithValue("@id", m.Id);
                        rowId = Convert.ToInt64(await rowIdCmd.ExecuteScalarAsync(token).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture);
                    }

                    using var insFts = CreateCmd(conn, tx, """
                        INSERT INTO messages_fts(rowid, message_id, thread_id, subject, from_text, snippet, body_text)
                        VALUES (@rowid, @message_id, @thread_id, @subject, @from_text, @snippet, @body_text);
                        """);
                    _ = insFts.Parameters.AddWithValue("@rowid", rowId);
                    _ = insFts.Parameters.AddWithValue("@message_id", m.Id);
                    _ = insFts.Parameters.AddWithValue("@thread_id", m.ThreadId);
                    _ = insFts.Parameters.AddWithValue("@subject", m.Subject);
                    _ = insFts.Parameters.AddWithValue("@from_text", $"{m.From.Name} {m.From.Email}".Trim());
                    _ = insFts.Parameters.AddWithValue("@snippet", m.Snippet);
                    _ = insFts.Parameters.AddWithValue("@body_text", m.BodyText);
                    _ = await insFts.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }

                _ = touchedThreads.Add(m.ThreadId);
            }

            foreach (string threadId in touchedThreads)
                await RecalculateThreadRollupAsync(conn, tx, threadId, token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<MessageMetadataUpdate>> GetMessageMetadataAsync(
        IReadOnlyList<string> messageIds,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(messageIds);
        if (messageIds.Count == 0)
            return [];

        return await ReadAsync(async (conn, token) =>
        {
            var results = new List<MessageMetadataUpdate>(messageIds.Count);
            const int chunkSize = 500;
            for (int offset = 0; offset < messageIds.Count; offset += chunkSize)
            {
                int count = Math.Min(chunkSize, messageIds.Count - offset);
                using var cmd = conn.CreateCommand();
                string[] paramNames = new string[count];
                for (int i = 0; i < count; i++)
                {
                    string name = $"@p{i}";
                    paramNames[i] = name;
                    _ = cmd.Parameters.AddWithValue(name, messageIds[offset + i]);
                }

                cmd.CommandText = $"""
                    SELECT id, thread_id, is_read, is_starred, labels_json
                    FROM messages
                    WHERE id IN ({string.Join(", ", paramNames)});
                    """;
                using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    results.Add(new MessageMetadataUpdate(
                        reader.GetString(0),
                        reader.GetString(1),
                        reader.GetInt64(2) != 0,
                        reader.GetInt64(3) != 0,
                        DeserializeStrings(reader.GetString(4))));
                }
            }
            return (IReadOnlyList<MessageMetadataUpdate>)results;
        }, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ThreadMessageMetadata>> GetThreadMessageMetadataAsync(
        string threadId,
        CancellationToken ct = default)
        => await ReadAsync(async (conn, token) =>
        {
            const string sql = """
                SELECT id, account_id, is_read, is_starred, labels_json
                FROM messages
                WHERE thread_id = @thread_id
                ORDER BY date_ms ASC, id ASC;
                """;
            using var cmd = CreateCmd(conn, null, sql);
            _ = cmd.Parameters.AddWithValue("@thread_id", threadId);
            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            var list = new List<ThreadMessageMetadata>();
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                list.Add(new ThreadMessageMetadata(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetInt64(2) != 0,
                    reader.GetInt64(3) != 0,
                    DeserializeStrings(reader.GetString(4))));
            }
            return (IReadOnlyList<ThreadMessageMetadata>)list;
        }, ct).ConfigureAwait(false);

    public async Task UpdateMessagesMetadataAsync(
        IReadOnlyList<MessageMetadataUpdate> updates,
        IReadOnlyList<ThreadRecord>? threadFallbacks = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(updates);
        if (updates.Count == 0 && (threadFallbacks is null || threadFallbacks.Count == 0))
            return;

        await WriteAsync(async (conn, tx, token) =>
        {
            var touchedThreads = new HashSet<string>(StringComparer.Ordinal);
            if (updates.Count > 0)
            {
                const string updateSql = """
                    UPDATE messages
                    SET is_read = @is_read,
                        is_starred = @is_starred,
                        labels_json = @labels_json
                    WHERE id = @id;
                    """;
                using var cmd = CreateCmd(conn, tx, updateSql);
                foreach (var update in updates)
                {
                    cmd.Parameters.Clear();
                    _ = cmd.Parameters.AddWithValue("@id", update.MessageId);
                    _ = cmd.Parameters.AddWithValue("@is_read", update.IsRead ? 1 : 0);
                    _ = cmd.Parameters.AddWithValue("@is_starred", update.IsStarred ? 1 : 0);
                    _ = cmd.Parameters.AddWithValue("@labels_json", SerializeStrings(update.Labels));
                    _ = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(update.ThreadId))
                        _ = touchedThreads.Add(update.ThreadId);
                }
            }

            var fallbackById = new Dictionary<string, ThreadRecord>(StringComparer.Ordinal);
            if (threadFallbacks is { Count: > 0 })
            {
                foreach (var fallback in threadFallbacks)
                {
                    fallbackById[fallback.Id] = fallback;
                    _ = touchedThreads.Add(fallback.Id);
                }
            }

            foreach (string threadId in touchedThreads)
            {
                bool hasMessages;
                using (var existsCmd = CreateCmd(conn, tx, "SELECT 1 FROM messages WHERE thread_id = @id LIMIT 1;"))
                {
                    _ = existsCmd.Parameters.AddWithValue("@id", threadId);
                    hasMessages = await existsCmd.ExecuteScalarAsync(token).ConfigureAwait(false) is not null;
                }

                if (hasMessages)
                {
                    await RecalculateThreadRollupAsync(conn, tx, threadId, token).ConfigureAwait(false);
                }
                else if (fallbackById.TryGetValue(threadId, out var fallback))
                {
                    const string threadSql = """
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
                    using var tCmd = CreateCmd(conn, tx, threadSql);
                    _ = tCmd.Parameters.AddWithValue("@id", fallback.Id);
                    _ = tCmd.Parameters.AddWithValue("@account_id", fallback.AccountId);
                    _ = tCmd.Parameters.AddWithValue("@subject", fallback.Subject);
                    _ = tCmd.Parameters.AddWithValue("@snippet", fallback.Snippet);
                    _ = tCmd.Parameters.AddWithValue("@message_count", fallback.MessageCount);
                    _ = tCmd.Parameters.AddWithValue("@unread_count", fallback.UnreadCount);
                    _ = tCmd.Parameters.AddWithValue("@is_starred", fallback.IsStarred ? 1 : 0);
                    _ = tCmd.Parameters.AddWithValue("@has_attachments", fallback.HasAttachments ? 1 : 0);
                    _ = tCmd.Parameters.AddWithValue("@last_message_at", fallback.LastMessageAt.ToUnixTimeMilliseconds());
                    _ = tCmd.Parameters.AddWithValue("@labels_json", SerializeStrings(fallback.Labels));
                    _ = await tCmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }
            }
        }, ct).ConfigureAwait(false);
    }

    public async Task<int> CountHighRiskThreadsAsync(int minScore = 25, CancellationToken ct = default)
        => await ReadAsync(async (conn, token) =>
        {
            using var cmd = CreateCmd(conn, null, """
                SELECT COUNT(DISTINCT thread_id)
                FROM messages
                WHERE local_scam_score >= @min_score;
                """);
            _ = cmd.Parameters.AddWithValue("@min_score", minScore);
            object? scalar = await cmd.ExecuteScalarAsync(token).ConfigureAwait(false);
            return scalar is null or DBNull
                ? 0
                : Convert.ToInt32(scalar, System.Globalization.CultureInfo.InvariantCulture);
        }, ct).ConfigureAwait(false);

    public async Task<Dictionary<string, List<ThreadMessageBrief>>> GetThreadMessageBriefsAsync(
        IReadOnlyList<string> threadIds,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(threadIds);
        var map = new Dictionary<string, List<ThreadMessageBrief>>(StringComparer.Ordinal);
        if (threadIds.Count == 0)
            return map;

        return await ReadAsync(async (conn, token) =>
        {
            const int chunkSize = 500;
            for (int offset = 0; offset < threadIds.Count; offset += chunkSize)
            {
                int count = Math.Min(chunkSize, threadIds.Count - offset);
                using var cmd = conn.CreateCommand();
                string[] paramNames = new string[count];
                for (int i = 0; i < count; i++)
                {
                    string name = $"@t{i}";
                    paramNames[i] = name;
                    _ = cmd.Parameters.AddWithValue(name, threadIds[offset + i]);
                }

                cmd.CommandText = $"""
                    SELECT id, thread_id, account_id, from_name, from_email, subject, snippet,
                           date_ms, is_read, is_starred, has_list_unsubscribe, auth_results,
                           labels_json, attachments_json, local_scam_score,
                           substr(body_text, 1, 32768),
                           CASE WHEN length(trim(body_text)) = 0 THEN substr(COALESCE(body_html, ''), 1, 32768) ELSE NULL END
                    FROM messages
                    WHERE thread_id IN ({string.Join(", ", paramNames)})
                    ORDER BY thread_id ASC, date_ms DESC, id DESC;
                    """;
                using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    var brief = new ThreadMessageBrief(
                        MessageId: reader.GetString(0),
                        ThreadId: reader.GetString(1),
                        AccountId: reader.GetString(2),
                        FromName: reader.GetString(3),
                        FromEmail: reader.GetString(4),
                        Subject: reader.GetString(5),
                        Snippet: reader.GetString(6),
                        Date: DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(7)),
                        IsRead: reader.GetInt64(8) != 0,
                        IsStarred: reader.GetInt64(9) != 0,
                        HasListUnsubscribe: reader.GetInt64(10) != 0,
                        AuthResults: reader.GetString(11),
                        Labels: DeserializeStrings(reader.GetString(12)),
                        Attachments: JsonSerializer.Deserialize(reader.GetString(13), DataJsonContext.Default.IReadOnlyListAttachmentRecord) ?? [],
                        LocalScamScore: (int)reader.GetInt64(14),
                        BodyTextPrefix: reader.GetString(15),
                        BodyHtmlPrefix: ReadOptString(reader, 16));
                    if (!map.TryGetValue(brief.ThreadId, out var list))
                    {
                        list = [];
                        map[brief.ThreadId] = list;
                    }
                    list.Add(brief);
                }
            }

            return map;
        }, ct).ConfigureAwait(false);
    }

    public async Task DeleteMessageAsync(string messageId, CancellationToken ct = default)
        => await WriteAsync(async (conn, tx, token) =>
        {
            long? rowId = null;
            string? threadId = null;
            using (var findCmd = CreateCmd(conn, tx, "SELECT rowid, thread_id FROM messages WHERE id = @id;"))
            {
                _ = findCmd.Parameters.AddWithValue("@id", messageId);
                using var reader = await findCmd.ExecuteReaderAsync(token).ConfigureAwait(false);
                if (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    rowId = reader.GetInt64(0);
                    threadId = reader.GetString(1);
                }
            }

            int deletedFts = 0;
            if (rowId.HasValue)
            {
                using var ftsCmd = CreateCmd(conn, tx, "DELETE FROM messages_fts WHERE rowid = @rowid AND message_id = @id;");
                _ = ftsCmd.Parameters.AddWithValue("@rowid", rowId.Value);
                _ = ftsCmd.Parameters.AddWithValue("@id", messageId);
                deletedFts = await ftsCmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            if (deletedFts == 0)
            {
                using var fallbackCmd = CreateCmd(conn, tx, "DELETE FROM messages_fts WHERE message_id = @id;");
                _ = fallbackCmd.Parameters.AddWithValue("@id", messageId);
                _ = await fallbackCmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            using (var delCmd = CreateCmd(conn, tx, "DELETE FROM messages WHERE id = @id;"))
            {
                _ = delCmd.Parameters.AddWithValue("@id", messageId);
                _ = await delCmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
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
            _ = cmd.Parameters.AddWithValue("@id", threadId);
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
                _ = cmd.Parameters.AddWithValue("@account_id", accountId);
            }
            if (!string.IsNullOrWhiteSpace(label))
            {
                clauses.Add("EXISTS (SELECT 1 FROM json_each(labels_json) AS je WHERE lower(je.value) = lower(@label))");
                _ = cmd.Parameters.AddWithValue("@label", label);
            }
            if (clauses.Count > 0)
                _ = sb.Append(" WHERE ").Append(string.Join(" AND ", clauses));

            _ = sb.Append(" ORDER BY last_message_at DESC, id ASC LIMIT @limit OFFSET @offset;");
            cmd.CommandText = sb.ToString();
            _ = cmd.Parameters.AddWithValue("@limit", Math.Max(0, limit));
            _ = cmd.Parameters.AddWithValue("@offset", Math.Max(0, offset));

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
                _ = cmd.Parameters.AddWithValue("@id", t.Id);
                _ = cmd.Parameters.AddWithValue("@account_id", t.AccountId);
                _ = cmd.Parameters.AddWithValue("@subject", t.Subject);
                _ = cmd.Parameters.AddWithValue("@snippet", t.Snippet);
                _ = cmd.Parameters.AddWithValue("@message_count", t.MessageCount);
                _ = cmd.Parameters.AddWithValue("@unread_count", t.UnreadCount);
                _ = cmd.Parameters.AddWithValue("@is_starred", t.IsStarred ? 1 : 0);
                _ = cmd.Parameters.AddWithValue("@has_attachments", t.HasAttachments ? 1 : 0);
                _ = cmd.Parameters.AddWithValue("@last_message_at", t.LastMessageAt.ToUnixTimeMilliseconds());
                _ = cmd.Parameters.AddWithValue("@labels_json", SerializeStrings(t.Labels));
                _ = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);
    }

    public async Task DeleteThreadAsync(string threadId, CancellationToken ct = default)
        => await WriteAsync(async (conn, tx, token) =>
        {
            var rows = new List<(long RowId, string MessageId)>();
            using (var findCmd = CreateCmd(conn, tx, "SELECT rowid, id FROM messages WHERE thread_id = @id;"))
            {
                _ = findCmd.Parameters.AddWithValue("@id", threadId);
                using var reader = await findCmd.ExecuteReaderAsync(token).ConfigureAwait(false);
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                    rows.Add((reader.GetInt64(0), reader.GetString(1)));
            }

            int deletedFts = 0;
            foreach (var (rowId, messageId) in rows)
            {
                using var ftsCmd = CreateCmd(conn, tx, "DELETE FROM messages_fts WHERE rowid = @rowid AND message_id = @msg_id;");
                _ = ftsCmd.Parameters.AddWithValue("@rowid", rowId);
                _ = ftsCmd.Parameters.AddWithValue("@msg_id", messageId);
                deletedFts += await ftsCmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            if (rows.Count == 0 || deletedFts < rows.Count)
            {
                using var fallbackCmd = CreateCmd(conn, tx, "DELETE FROM messages_fts WHERE thread_id = @id;");
                _ = fallbackCmd.Parameters.AddWithValue("@id", threadId);
                _ = await fallbackCmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            using var cmd = CreateCmd(conn, tx, "DELETE FROM threads WHERE id = @id;");
            _ = cmd.Parameters.AddWithValue("@id", threadId);
            _ = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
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
            _ = cmd.Parameters.AddWithValue("@id", draftId);
            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            return await reader.ReadAsync(token).ConfigureAwait(false) ? ReadDraft(reader) : null;
        }, ct).ConfigureAwait(false);

    public async Task<IReadOnlyList<DraftRecord>> ListDraftsAsync(string? accountId = null, CancellationToken ct = default)
        => await ReadAsync(async (conn, token) =>
        {
            string sql = """
                SELECT id, account_id, identity_id, reply_to_message_id, thread_id,
                       to_json, cc_json, bcc_json, subject, body_text, body_html,
                       attachments_json, updated_at, scheduled_send_at
                FROM drafts
                """;
            using var cmd = conn.CreateCommand();
            if (!string.IsNullOrWhiteSpace(accountId))
            {
                sql += " WHERE account_id = @account_id";
                _ = cmd.Parameters.AddWithValue("@account_id", accountId);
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
            _ = cmd.Parameters.AddWithValue("@id", draft.Id);
            _ = cmd.Parameters.AddWithValue("@account_id", draft.AccountId);
            _ = cmd.Parameters.AddWithValue("@identity_id", DbVal(draft.IdentityId));
            _ = cmd.Parameters.AddWithValue("@reply_to_message_id", DbVal(draft.ReplyToMessageId));
            _ = cmd.Parameters.AddWithValue("@thread_id", DbVal(draft.ThreadId));
            _ = cmd.Parameters.AddWithValue("@to_json", JsonSerializer.Serialize(draft.To, DataJsonContext.Default.IReadOnlyListEmailAddress));
            _ = cmd.Parameters.AddWithValue("@cc_json", JsonSerializer.Serialize(draft.Cc, DataJsonContext.Default.IReadOnlyListEmailAddress));
            _ = cmd.Parameters.AddWithValue("@bcc_json", JsonSerializer.Serialize(draft.Bcc, DataJsonContext.Default.IReadOnlyListEmailAddress));
            _ = cmd.Parameters.AddWithValue("@subject", draft.Subject);
            _ = cmd.Parameters.AddWithValue("@body_text", draft.BodyText);
            _ = cmd.Parameters.AddWithValue("@body_html", DbVal(draft.BodyHtml));
            _ = cmd.Parameters.AddWithValue("@attachments_json", JsonSerializer.Serialize(draft.Attachments, DataJsonContext.Default.IReadOnlyListAttachmentRecord));
            _ = cmd.Parameters.AddWithValue("@updated_at", draft.UpdatedAt.ToUnixTimeMilliseconds());
            _ = cmd.Parameters.AddWithValue("@scheduled_send_at", draft.ScheduledSendAt.HasValue ? draft.ScheduledSendAt.Value.ToUnixTimeMilliseconds() : DBNull.Value);
            _ = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task DeleteDraftAsync(string draftId, CancellationToken ct = default)
        => await WriteAsync(async (conn, tx, token) =>
        {
            using var cmd = CreateCmd(conn, tx, "DELETE FROM drafts WHERE id = @id;");
            _ = cmd.Parameters.AddWithValue("@id", draftId);
            _ = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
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
            _ = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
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
                _ = sb.Append(" AND account_id = @account_id");
                _ = cmd.Parameters.AddWithValue("@account_id", accountId);
            }
            _ = sb.Append(" AND (next_attempt_at IS NULL OR next_attempt_at <= @now)");
            _ = sb.Append(" ORDER BY created_at ASC, id ASC LIMIT @limit;");
            cmd.CommandText = sb.ToString();
            _ = cmd.Parameters.AddWithValue("@now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            _ = cmd.Parameters.AddWithValue("@limit", Math.Max(0, limit));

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
            _ = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task DeleteOutboxOpAsync(string opId, CancellationToken ct = default)
        => await WriteAsync(async (conn, tx, token) =>
        {
            using var cmd = CreateCmd(conn, tx, "DELETE FROM outbox_ops WHERE id = @id;");
            _ = cmd.Parameters.AddWithValue("@id", opId);
            _ = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

    // --- Calendars & Events ---

    public async Task<IReadOnlyList<CalendarRecord>> GetCalendarsAsync(string? accountId = null, CancellationToken ct = default)
        => await ReadAsync(async (conn, token) =>
        {
            string sql = """
                SELECT id, account_id, name, color, is_default, is_read_only, is_visible, description
                FROM calendars
                """;
            using var cmd = conn.CreateCommand();
            if (!string.IsNullOrWhiteSpace(accountId))
            {
                sql += " WHERE account_id = @account_id";
                _ = cmd.Parameters.AddWithValue("@account_id", accountId);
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
            _ = cmd.Parameters.AddWithValue("@id", calendar.Id);
            _ = cmd.Parameters.AddWithValue("@account_id", calendar.AccountId);
            _ = cmd.Parameters.AddWithValue("@name", calendar.Name);
            _ = cmd.Parameters.AddWithValue("@color", DbVal(calendar.Color));
            _ = cmd.Parameters.AddWithValue("@is_default", calendar.IsDefault ? 1 : 0);
            _ = cmd.Parameters.AddWithValue("@is_read_only", calendar.IsReadOnly ? 1 : 0);
            _ = cmd.Parameters.AddWithValue("@is_visible", calendar.IsVisible ? 1 : 0);
            _ = cmd.Parameters.AddWithValue("@description", DbVal(calendar.Description));
            _ = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task DeleteCalendarAsync(string calendarId, CancellationToken ct = default)
        => await WriteAsync(async (conn, tx, token) =>
        {
            using var cmd = CreateCmd(conn, tx, "DELETE FROM calendars WHERE id = @id;");
            _ = cmd.Parameters.AddWithValue("@id", calendarId);
            _ = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

    public async Task<IReadOnlyList<CalendarEventRecord>> GetCalendarEventsAsync(
        DateTimeOffset start,
        DateTimeOffset end,
        string? calendarId = null,
        CancellationToken ct = default)
        => await ReadAsync(async (conn, token) =>
        {
            var sb = new StringBuilder("""
                SELECT id, calendar_id, title, start_ms, end_ms, attendee_emails_json, is_all_day,
                       location, description, rrule
                FROM events
                WHERE ((start_ms <= @end_ms AND end_ms >= @start_ms)
                       OR (rrule IS NOT NULL AND rrule != '' AND start_ms <= @end_ms))
                """);
            using var cmd = conn.CreateCommand();
            _ = cmd.Parameters.AddWithValue("@start_ms", start.ToUnixTimeMilliseconds());
            _ = cmd.Parameters.AddWithValue("@end_ms", end.ToUnixTimeMilliseconds());
            if (!string.IsNullOrWhiteSpace(calendarId))
            {
                _ = sb.Append(" AND calendar_id = @calendar_id");
                _ = cmd.Parameters.AddWithValue("@calendar_id", calendarId);
            }
            _ = sb.Append(" ORDER BY start_ms ASC, id ASC;");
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
                    reader.GetInt64(6) != 0,
                    ReadOptString(reader, 7),
                    ReadOptString(reader, 8),
                    ReadOptString(reader, 9)));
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
                INSERT INTO events(
                    id, calendar_id, title, start_ms, end_ms, attendee_emails_json, is_all_day,
                    location, description, rrule)
                VALUES (
                    @id, @calendar_id, @title, @start_ms, @end_ms, @attendee_emails_json, @is_all_day,
                    @location, @description, @rrule)
                ON CONFLICT(id) DO UPDATE SET
                    calendar_id = excluded.calendar_id,
                    title = excluded.title,
                    start_ms = excluded.start_ms,
                    end_ms = excluded.end_ms,
                    attendee_emails_json = excluded.attendee_emails_json,
                    is_all_day = excluded.is_all_day,
                    location = excluded.location,
                    description = excluded.description,
                    rrule = excluded.rrule;
                """;
            using var cmd = CreateCmd(conn, tx, sql);
            foreach (var ev in events)
            {
                cmd.Parameters.Clear();
                _ = cmd.Parameters.AddWithValue("@id", ev.Id);
                _ = cmd.Parameters.AddWithValue("@calendar_id", ev.CalendarId);
                _ = cmd.Parameters.AddWithValue("@title", ev.Title);
                _ = cmd.Parameters.AddWithValue("@start_ms", ev.Start.ToUnixTimeMilliseconds());
                _ = cmd.Parameters.AddWithValue("@end_ms", ev.End.ToUnixTimeMilliseconds());
                _ = cmd.Parameters.AddWithValue("@attendee_emails_json", SerializeStrings(ev.AttendeeEmails));
                _ = cmd.Parameters.AddWithValue("@is_all_day", ev.IsAllDay ? 1 : 0);
                _ = cmd.Parameters.AddWithValue("@location", DbVal(ev.Location));
                _ = cmd.Parameters.AddWithValue("@description", DbVal(ev.Description));
                _ = cmd.Parameters.AddWithValue("@rrule", DbVal(ev.RRule));
                _ = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);
    }

    public async Task DeleteCalendarEventAsync(string eventId, CancellationToken ct = default)
        => await WriteAsync(async (conn, tx, token) =>
        {
            using var cmd = CreateCmd(conn, tx, "DELETE FROM events WHERE id = @id;");
            _ = cmd.Parameters.AddWithValue("@id", eventId);
            _ = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

    // --- Address Books & Contacts ---

    public async Task<IReadOnlyList<AddressBookRecord>> GetAddressBooksAsync(string? accountId = null, CancellationToken ct = default)
        => await ReadAsync(async (conn, token) =>
        {
            string sql = """
                SELECT id, account_id, name, is_default, is_read_only, description
                FROM address_books
                """;
            using var cmd = conn.CreateCommand();
            if (!string.IsNullOrWhiteSpace(accountId))
            {
                sql += " WHERE account_id = @account_id";
                _ = cmd.Parameters.AddWithValue("@account_id", accountId);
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
            _ = cmd.Parameters.AddWithValue("@id", addressBook.Id);
            _ = cmd.Parameters.AddWithValue("@account_id", addressBook.AccountId);
            _ = cmd.Parameters.AddWithValue("@name", addressBook.Name);
            _ = cmd.Parameters.AddWithValue("@is_default", addressBook.IsDefault ? 1 : 0);
            _ = cmd.Parameters.AddWithValue("@is_read_only", addressBook.IsReadOnly ? 1 : 0);
            _ = cmd.Parameters.AddWithValue("@description", DbVal(addressBook.Description));
            _ = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task DeleteAddressBookAsync(string addressBookId, CancellationToken ct = default)
        => await WriteAsync(async (conn, tx, token) =>
        {
            using var cmd = CreateCmd(conn, tx, "DELETE FROM address_books WHERE id = @id;");
            _ = cmd.Parameters.AddWithValue("@id", addressBookId);
            _ = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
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
                _ = sb.Append(" WHERE address_book_id = @book_id");
                _ = cmd.Parameters.AddWithValue("@book_id", addressBookId);
            }
            _ = sb.Append(" ORDER BY display_name ASC, id ASC LIMIT @limit OFFSET @offset;");
            cmd.CommandText = sb.ToString();
            _ = cmd.Parameters.AddWithValue("@limit", Math.Max(0, limit));
            _ = cmd.Parameters.AddWithValue("@offset", Math.Max(0, offset));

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
            string trimmed = (query ?? string.Empty).Trim();
            if (trimmed.Length == 0)
                return [];

            string pattern = $"%{EscapeLikePattern(trimmed.ToLowerInvariant())}%";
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
            _ = cmd.Parameters.AddWithValue("@pat", pattern);
            _ = cmd.Parameters.AddWithValue("@limit", Math.Max(0, limit));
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
            return list;
        }, ct).ConfigureAwait(false);

    public async Task UpsertContactsAsync(IReadOnlyList<ContactRecord> contacts, CancellationToken ct = default)
        => await UpsertContactsInternalAsync(null, contacts, ct).ConfigureAwait(false);

    public async Task UpsertContactsAsync(string addressBookId, IReadOnlyList<ContactRecord> contacts, CancellationToken ct = default)
        => await UpsertContactsInternalAsync(addressBookId, contacts, ct).ConfigureAwait(false);

    async Task UpsertContactsInternalAsync(string? addressBookId, IReadOnlyList<ContactRecord> contacts, CancellationToken ct)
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
                _ = cmd.Parameters.AddWithValue("@id", c.Id);
                _ = cmd.Parameters.AddWithValue("@address_book_id", DbVal(addressBookId));
                _ = cmd.Parameters.AddWithValue("@display_name", c.DisplayName);
                _ = cmd.Parameters.AddWithValue("@emails_json", SerializeStrings([.. c.Emails.Select(e => e.Trim().ToLowerInvariant())]));
                _ = cmd.Parameters.AddWithValue("@groups_json", SerializeStrings(c.Groups));
                _ = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);
    }

    public async Task DeleteContactAsync(string contactId, CancellationToken ct = default)
        => await WriteAsync(async (conn, tx, token) =>
        {
            using var cmd = CreateCmd(conn, tx, "DELETE FROM contacts WHERE id = @id;");
            _ = cmd.Parameters.AddWithValue("@id", contactId);
            _ = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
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
            _ = cmd.Parameters.AddWithValue("@id", messageId);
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
            _ = cmd.Parameters.AddWithValue("@message_id", assessment.MessageId);
            _ = cmd.Parameters.AddWithValue("@thread_id", assessment.ThreadId);
            _ = cmd.Parameters.AddWithValue("@account_id", assessment.AccountId);
            _ = cmd.Parameters.AddWithValue("@local_score", assessment.LocalScore);
            _ = cmd.Parameters.AddWithValue("@local_flags_json", SerializeStrings(assessment.LocalFlags));
            _ = cmd.Parameters.AddWithValue("@ai_verdict_json", assessment.AiVerdict is null
                ? DBNull.Value
                : JsonSerializer.Serialize(assessment.AiVerdict, DataJsonContext.Default.AiVerdict));
            _ = cmd.Parameters.AddWithValue("@user_verdict", DbVal(assessment.UserVerdict));
            _ = cmd.Parameters.AddWithValue("@checked_at", assessment.CheckedAt.ToUnixTimeMilliseconds());
            _ = cmd.Parameters.AddWithValue("@domain_intel_json", assessment.DomainIntel is null
                ? DBNull.Value
                : JsonSerializer.Serialize(assessment.DomainIntel, DataJsonContext.Default.DomainIntelRecord));
            object verdictAt = assessment.UserVerdictAt.HasValue
                ? assessment.UserVerdictAt.Value.ToUnixTimeMilliseconds()
                : (!string.IsNullOrWhiteSpace(assessment.UserVerdict) ? assessment.CheckedAt.ToUnixTimeMilliseconds() : DBNull.Value);
            _ = cmd.Parameters.AddWithValue("@user_verdict_at", verdictAt);
            _ = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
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
            _ = cmd.Parameters.AddWithValue("@limit", Math.Max(0, limit));
            _ = cmd.Parameters.AddWithValue("@offset", Math.Max(0, offset));
            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            var list = new List<ScamAssessmentRecord>();
            while (await reader.ReadAsync(token).ConfigureAwait(false))
                list.Add(ReadScamAssessment(reader));
            return (IReadOnlyList<ScamAssessmentRecord>)list;
        }, ct).ConfigureAwait(false);

    public async Task<DomainIntelRecord?> GetDomainIntelAsync(string domain, CancellationToken ct = default)
        => await ReadAsync(async (conn, token) =>
        {
            string normalized = NormalizeDomain(domain);
            const string sql = """
                SELECT domain, age_days, registrar, has_mx_record, has_web_record, esp_hint
                FROM domain_intel WHERE domain = @domain;
                """;
            using var cmd = CreateCmd(conn, null, sql);
            _ = cmd.Parameters.AddWithValue("@domain", normalized);
            using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            return !await reader.ReadAsync(token).ConfigureAwait(false)
                ? null
                : new DomainIntelRecord(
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
            string normalized = NormalizeDomain(intel.Domain);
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
            _ = cmd.Parameters.AddWithValue("@domain", normalized);
            _ = cmd.Parameters.AddWithValue("@age_days", intel.AgeDays);
            _ = cmd.Parameters.AddWithValue("@registrar", intel.Registrar);
            _ = cmd.Parameters.AddWithValue("@has_mx_record", intel.HasMxRecord ? 1 : 0);
            _ = cmd.Parameters.AddWithValue("@has_web_record", intel.HasWebRecord ? 1 : 0);
            _ = cmd.Parameters.AddWithValue("@esp_hint", intel.EspHint);
            _ = cmd.Parameters.AddWithValue("@updated_at", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            _ = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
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
        string kind = entry.Kind.Trim().ToLowerInvariant();
        if (kind is not ("sender" or "domain"))
            throw new ArgumentException($"Invalid blocked entry kind '{entry.Kind}'. Expected 'sender' or 'domain'.", nameof(entry));
        string value = NormalizeBlockedValue(kind, entry.Value);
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
            _ = cmd.Parameters.AddWithValue("@kind", kind);
            _ = cmd.Parameters.AddWithValue("@value", value);
            _ = cmd.Parameters.AddWithValue("@reason", entry.Reason.Trim());
            _ = cmd.Parameters.AddWithValue("@created_at", entry.CreatedAt.ToUnixTimeMilliseconds());
            _ = cmd.Parameters.AddWithValue("@remote_rule_id", DbVal(entry.RemoteRuleId));
            _ = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task DeleteBlockedEntryAsync(string kind, string value, CancellationToken ct = default)
    {
        string k = kind.Trim().ToLowerInvariant();
        string v = NormalizeBlockedValue(k, value);
        await WriteAsync(async (conn, tx, token) =>
        {
            using var cmd = CreateCmd(conn, tx, "DELETE FROM blocklist WHERE kind = @kind AND value = @value;");
            _ = cmd.Parameters.AddWithValue("@kind", k);
            _ = cmd.Parameters.AddWithValue("@value", v);
            _ = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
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
        string email = sender.SenderEmail.Trim().ToLowerInvariant();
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
            _ = cmd.Parameters.AddWithValue("@email", email);
            _ = cmd.Parameters.AddWithValue("@created_at", sender.CreatedAt.ToUnixTimeMilliseconds());
            _ = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task DeleteTrustedSenderAsync(string senderEmail, CancellationToken ct = default)
        => await WriteAsync(async (conn, tx, token) =>
        {
            using var cmd = CreateCmd(conn, tx, "DELETE FROM scam_trusted_senders WHERE sender_email = @email;");
            _ = cmd.Parameters.AddWithValue("@email", senderEmail.Trim().ToLowerInvariant());
            _ = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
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
            string k = kind.Trim().ToLowerInvariant();
            string v = NormalizeAllowValue(k, value);
            using var cmd = CreateCmd(conn, null, "SELECT 1 FROM remote_image_allowlist WHERE kind = @kind AND value = @value LIMIT 1;");
            _ = cmd.Parameters.AddWithValue("@kind", k);
            _ = cmd.Parameters.AddWithValue("@value", v);
            object? result = await cmd.ExecuteScalarAsync(token).ConfigureAwait(false);
            return result is not null;
        }, ct).ConfigureAwait(false);

    public async Task UpsertRemoteImageAllowEntryAsync(RemoteImageAllowEntry entry, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        string kind = entry.Kind.Trim().ToLowerInvariant();
        if (kind is not ("sender" or "thread"))
            throw new ArgumentException($"Invalid allowlist kind '{entry.Kind}'. Expected 'sender' or 'thread'.", nameof(entry));
        string value = NormalizeAllowValue(kind, entry.Value);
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
            _ = cmd.Parameters.AddWithValue("@kind", kind);
            _ = cmd.Parameters.AddWithValue("@value", value);
            _ = cmd.Parameters.AddWithValue("@created_at", entry.CreatedAt.ToUnixTimeMilliseconds());
            _ = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task DeleteRemoteImageAllowEntryAsync(string kind, string value, CancellationToken ct = default)
    {
        string k = kind.Trim().ToLowerInvariant();
        string v = NormalizeAllowValue(k, value);
        await WriteAsync(async (conn, tx, token) =>
        {
            using var cmd = CreateCmd(conn, tx, "DELETE FROM remote_image_allowlist WHERE kind = @kind AND value = @value;");
            _ = cmd.Parameters.AddWithValue("@kind", k);
            _ = cmd.Parameters.AddWithValue("@value", v);
            _ = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    // --- Sync Cursors ---

    public async Task<string?> GetSyncCursorAsync(string accountId, string scope, CancellationToken ct = default)
        => await ReadAsync(async (conn, token) =>
        {
            using var cmd = CreateCmd(conn, null, "SELECT cursor FROM sync_cursors WHERE account_id = @account_id AND scope = @scope;");
            _ = cmd.Parameters.AddWithValue("@account_id", accountId);
            _ = cmd.Parameters.AddWithValue("@scope", scope);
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
            _ = cmd.Parameters.AddWithValue("@account_id", accountId);
            _ = cmd.Parameters.AddWithValue("@scope", scope);
            _ = cmd.Parameters.AddWithValue("@cursor", cursor);
            _ = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

    // --- Settings ---

    public async Task<string?> GetSettingAsync(string key, CancellationToken ct = default)
        => await ReadAsync(async (conn, token) =>
        {
            using var cmd = CreateCmd(conn, null, "SELECT value FROM settings WHERE key = @key;");
            _ = cmd.Parameters.AddWithValue("@key", key);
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
            _ = cmd.Parameters.AddWithValue("@key", key);
            _ = cmd.Parameters.AddWithValue("@value", value);
            _ = cmd.Parameters.AddWithValue("@updated_at", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            _ = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

    public async Task DeleteSettingAsync(string key, CancellationToken ct = default)
        => await WriteAsync(async (conn, tx, token) =>
        {
            using var cmd = CreateCmd(conn, tx, "DELETE FROM settings WHERE key = @key;");
            _ = cmd.Parameters.AddWithValue("@key", key);
            _ = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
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
            _ = cmd.Parameters.AddWithValue("@entity_type", entityType);
            _ = cmd.Parameters.AddWithValue("@entity_id", entityId);
            _ = cmd.Parameters.AddWithValue("@ns", @namespace);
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
            _ = cmd.Parameters.AddWithValue("@entity_type", entityType);
            _ = cmd.Parameters.AddWithValue("@entity_id", entityId);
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
        string payload = string.IsNullOrWhiteSpace(annotation.JsonPayload) ? "{}" : annotation.JsonPayload;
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
            _ = cmd.Parameters.AddWithValue("@entity_type", annotation.EntityType);
            _ = cmd.Parameters.AddWithValue("@entity_id", annotation.EntityId);
            _ = cmd.Parameters.AddWithValue("@ns", annotation.Namespace);
            _ = cmd.Parameters.AddWithValue("@json_payload", payload);
            _ = cmd.Parameters.AddWithValue("@updated_at", annotation.UpdatedAt.ToUnixTimeMilliseconds());
            _ = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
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
            _ = cmd.Parameters.AddWithValue("@entity_type", entityType);
            _ = cmd.Parameters.AddWithValue("@entity_id", entityId);
            _ = cmd.Parameters.AddWithValue("@ns", @namespace);
            _ = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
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
            _ = cmd.Parameters.AddWithValue("@limit", Math.Max(0, limit));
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
            _ = cmd.Parameters.AddWithValue("@id", revision.Id);
            _ = cmd.Parameters.AddWithValue("@spec_yaml", revision.SpecYaml);
            _ = cmd.Parameters.AddWithValue("@sha256", revision.Sha256);
            _ = cmd.Parameters.AddWithValue("@source", revision.Source);
            _ = cmd.Parameters.AddWithValue("@summary", DbVal(revision.Summary));
            _ = cmd.Parameters.AddWithValue("@created_at", revision.CreatedAt.ToUnixTimeMilliseconds());
            _ = cmd.Parameters.AddWithValue("@is_active", revision.IsActive ? 1 : 0);
            _ = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    public async Task SetActiveSpecRevisionAsync(string revisionId, CancellationToken ct = default)
        => await WriteAsync(async (conn, tx, token) =>
        {
            using (var checkCmd = CreateCmd(conn, tx, "SELECT 1 FROM spec_revisions WHERE id = @id LIMIT 1;"))
            {
                _ = checkCmd.Parameters.AddWithValue("@id", revisionId);
                if (await checkCmd.ExecuteScalarAsync(token).ConfigureAwait(false) is null)
                    throw new InvalidOperationException($"Spec revision '{revisionId}' does not exist.");
            }

            await ExecAsync(conn, tx, "UPDATE spec_revisions SET is_active = 0 WHERE is_active = 1;", token).ConfigureAwait(false);
            using var setCmd = CreateCmd(conn, tx, "UPDATE spec_revisions SET is_active = 1 WHERE id = @id;");
            _ = setCmd.Parameters.AddWithValue("@id", revisionId);
            _ = await setCmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

    // --- Installed Packs & Keymaps (v2 synced workspace state) ---

    public async Task<IReadOnlyList<SyncedPackRef>> GetInstalledPacksAsync(CancellationToken ct = default)
        => await ReadAsync(async (conn, token) =>
        {
            const string sql = "SELECT slug, version, sha256, enabled, updated_at, spec_yaml, is_custom, deleted FROM installed_packs ORDER BY slug ASC;";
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
                    DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(4)),
                    reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.GetInt64(6) != 0,
                    reader.GetInt64(7) != 0));
            }
            return (IReadOnlyList<SyncedPackRef>)list;
        }, ct).ConfigureAwait(false);

    const string UpsertInstalledPackSql = """
        INSERT INTO installed_packs(slug, version, sha256, enabled, updated_at, spec_yaml, is_custom, deleted)
        VALUES (@slug, @version, @sha256, CASE WHEN @deleted != 0 THEN 0 ELSE @enabled END, @updated_at, CASE WHEN @deleted != 0 THEN NULL ELSE @spec_yaml END, @is_custom, @deleted)
        ON CONFLICT(slug) DO UPDATE SET
            version = CASE WHEN excluded.updated_at >= installed_packs.updated_at THEN excluded.version ELSE installed_packs.version END,
            sha256 = CASE WHEN excluded.updated_at >= installed_packs.updated_at THEN excluded.sha256 ELSE installed_packs.sha256 END,
            enabled = CASE
                WHEN excluded.updated_at >= installed_packs.updated_at AND excluded.deleted != 0 THEN 0
                WHEN excluded.updated_at >= installed_packs.updated_at THEN excluded.enabled
                ELSE installed_packs.enabled
            END,
            updated_at = MAX(installed_packs.updated_at, excluded.updated_at),
            spec_yaml = CASE
                WHEN excluded.updated_at >= installed_packs.updated_at AND excluded.deleted != 0 THEN NULL
                WHEN excluded.updated_at >= installed_packs.updated_at AND excluded.spec_yaml IS NOT NULL AND excluded.spec_yaml != '' THEN excluded.spec_yaml
                WHEN installed_packs.deleted = 0 AND (installed_packs.spec_yaml IS NULL OR installed_packs.spec_yaml = '') AND excluded.spec_yaml IS NOT NULL AND excluded.spec_yaml != '' THEN excluded.spec_yaml
                ELSE installed_packs.spec_yaml
            END,
            is_custom = CASE WHEN installed_packs.is_custom != 0 OR excluded.is_custom != 0 THEN 1 ELSE 0 END,
            deleted = CASE WHEN excluded.updated_at >= installed_packs.updated_at THEN excluded.deleted ELSE installed_packs.deleted END
        WHERE excluded.updated_at >= installed_packs.updated_at
           OR (installed_packs.deleted = 0 AND (installed_packs.spec_yaml IS NULL OR installed_packs.spec_yaml = '') AND excluded.spec_yaml IS NOT NULL AND excluded.spec_yaml != '');
        """;

    public async Task UpsertInstalledPackAsync(SyncedPackRef pack, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pack);
        await WriteAsync(async (conn, tx, token) =>
        {
            using var cmd = CreateCmd(conn, tx, UpsertInstalledPackSql);
            _ = cmd.Parameters.AddWithValue("@slug", pack.Slug);
            _ = cmd.Parameters.AddWithValue("@version", pack.Version);
            _ = cmd.Parameters.AddWithValue("@sha256", pack.Sha256);
            _ = cmd.Parameters.AddWithValue("@enabled", pack.Enabled && !pack.Deleted ? 1 : 0);
            _ = cmd.Parameters.AddWithValue("@updated_at", Math.Max(0L, pack.UpdatedAt.ToUnixTimeMilliseconds()));
            _ = cmd.Parameters.AddWithValue("@spec_yaml", pack.Deleted || string.IsNullOrWhiteSpace(pack.SpecYaml) ? DBNull.Value : pack.SpecYaml);
            _ = cmd.Parameters.AddWithValue("@is_custom", pack.IsCustom ? 1 : 0);
            _ = cmd.Parameters.AddWithValue("@deleted", pack.Deleted ? 1 : 0);
            _ = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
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
            _ = cmd.Parameters.AddWithValue("@action_id", actionId);
            _ = cmd.Parameters.AddWithValue("@chord", chord);
            _ = cmd.Parameters.AddWithValue("@updated_at", (updatedAt ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds());
            _ = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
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
                _ = cmd.Parameters.AddWithValue("@scope", entry.Scope);
                _ = cmd.Parameters.AddWithValue("@message", entry.Message);
                _ = cmd.Parameters.AddWithValue("@detail", DbVal(entry.Detail));
                _ = cmd.Parameters.AddWithValue("@created_at", entry.CreatedAt.ToUnixTimeMilliseconds());
                _ = cmd.Parameters.AddWithValue("@account_id", DbVal(entry.AccountId));
                _ = cmd.Parameters.AddWithValue("@severity", entry.Severity);
                _ = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            using var pruneCmd = CreateCmd(conn, tx, """
                DELETE FROM error_logs
                WHERE id NOT IN (SELECT id FROM error_logs ORDER BY id DESC LIMIT @keep);
                """);
            _ = pruneCmd.Parameters.AddWithValue("@keep", MaxErrorLogs);
            _ = await pruneCmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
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
            _ = cmd.Parameters.AddWithValue("@limit", Math.Max(0, limit));
            _ = cmd.Parameters.AddWithValue("@offset", Math.Max(0, offset));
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
        => await WriteAsync(async (conn, tx, token) => await ExecAsync(conn, tx, "DELETE FROM error_logs;", token).ConfigureAwait(false), ct).ConfigureAwait(false);

    // --- E2EE Syncable State Export / Merge (strict 14-key allowlist + v2 malleable state) ---

    public async Task<SyncableStateSnapshot> ExportSyncableStateAsync(
        DateTimeOffset? since = null,
        CancellationToken ct = default)
        => await ReadAsync(async (conn, token) =>
        {
            long sinceMs = since.HasValue ? since.Value.ToUnixTimeMilliseconds() : 0L;

            // 1. Trusted senders
            var trusted = new List<ScamTrustedSender>();
            using (var cmd = CreateCmd(conn, null, """
                SELECT sender_email, created_at FROM scam_trusted_senders
                WHERE created_at >= @since ORDER BY sender_email ASC;
                """))
            {
                _ = cmd.Parameters.AddWithValue("@since", sinceMs);
                using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    string email = reader.GetString(0).Trim().ToLowerInvariant();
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
                _ = cmd.Parameters.AddWithValue("@since", sinceMs);
                using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    string kind = reader.GetString(0).Trim().ToLowerInvariant();
                    string val = NormalizeBlockedValue(kind, reader.GetString(1));
                    if (kind is "sender" or "domain" && val.Length > 0)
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
                _ = cmd.Parameters.AddWithValue("@since", sinceMs);
                using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    string kind = reader.GetString(0).Trim().ToLowerInvariant();
                    string val = NormalizeAllowValue(kind, reader.GetString(1));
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
                _ = cmd.Parameters.AddWithValue("@since", sinceMs);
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
                _ = cmd.Parameters.AddWithValue("@since", sinceMs);
                using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                    specs.Add(ReadSpecRevision(reader));
            }

            // 7. v2 Installed packs
            var packs = new List<SyncedPackRef>();
            using (var cmd = CreateCmd(conn, null, """
                SELECT slug, version, sha256, enabled, updated_at, spec_yaml, is_custom, deleted FROM installed_packs
                WHERE updated_at >= @since ORDER BY slug ASC;
                """))
            {
                _ = cmd.Parameters.AddWithValue("@since", sinceMs);
                using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    packs.Add(new SyncedPackRef(
                        reader.GetString(0),
                        reader.GetString(1),
                        reader.GetString(2),
                        reader.GetInt64(3) != 0,
                        DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(4)),
                        reader.IsDBNull(5) ? null : reader.GetString(5),
                        reader.GetInt64(6) != 0,
                        reader.GetInt64(7) != 0));
                }
            }

            // 8. v2 Keymaps
            var keymaps = new Dictionary<string, string>(StringComparer.Ordinal);
            using (var cmd = CreateCmd(conn, null, """
                SELECT action_id, chord FROM keymaps
                WHERE updated_at >= @since ORDER BY action_id ASC;
                """))
            {
                _ = cmd.Parameters.AddWithValue("@since", sinceMs);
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
                _ = cmd.Parameters.AddWithValue("@since", sinceMs);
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

            // 10. v2 Accounts (non-secret metadata only; E2EE credential enrichment happens in cloud sync layer)
            var accounts = new List<SyncedAccountEntry>();
            using (var cmd = CreateCmd(conn, null, """
                SELECT id, email, display_name, provider, server_url, username, enabled,
                       created_at, updated_at, last_synced_at, last_error,
                       supports_jmap, supports_caldav, supports_carddav,
                       caldav_url, carddav_url
                FROM accounts
                WHERE updated_at >= @since
                ORDER BY created_at ASC, id ASC;
                """))
            {
                _ = cmd.Parameters.AddWithValue("@since", sinceMs);
                using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    var rec = ReadAccount(reader);
                    accounts.Add(new SyncedAccountEntry(
                        Id: rec.Id,
                        Email: rec.Email,
                        DisplayName: rec.DisplayName,
                        Provider: rec.Provider,
                        ServerUrl: rec.ServerUrl,
                        Username: rec.Username,
                        Enabled: rec.Enabled,
                        CreatedAt: rec.CreatedAt,
                        UpdatedAt: rec.UpdatedAt,
                        SupportsJmap: rec.SupportsJmap,
                        SupportsCalDav: rec.SupportsCalDav,
                        SupportsCardDav: rec.SupportsCardDav,
                        CalDavUrl: rec.CalDavUrl,
                        CardDavUrl: rec.CardDavUrl));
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
                Annotations = annotations,
                Accounts = accounts
            };
        }, ct).ConfigureAwait(false);

    public async Task MergeSyncableStateAsync(SyncableStateSnapshot snapshot, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.SchemaVersion is not (SyncableStateSnapshot.SchemaVersionV1 or SyncableStateSnapshot.SchemaVersionV2))
            throw new InvalidDataException($"Unsupported sync schema version: {snapshot.SchemaVersion}.");

        long incomingTs = Math.Max(0L, snapshot.ExportedAtMs);

        await WriteAsync(async (conn, tx, token) =>
        {
            // 1. Trusted senders (LWW by created_at)
            foreach (var entry in snapshot.ScamTrustedSenders)
            {
                string email = entry.SenderEmail.Trim().ToLowerInvariant();
                if (email.Length == 0) continue;
                long ts = Math.Max(0L, entry.CreatedAt.ToUnixTimeMilliseconds());
                using var cmd = CreateCmd(conn, tx, """
                    INSERT INTO scam_trusted_senders(sender_email, created_at) VALUES (@email, @ts)
                    ON CONFLICT(sender_email) DO UPDATE SET
                        created_at = MAX(scam_trusted_senders.created_at, excluded.created_at);
                    """);
                _ = cmd.Parameters.AddWithValue("@email", email);
                _ = cmd.Parameters.AddWithValue("@ts", ts);
                _ = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            // 2. Blocked entries (LWW by created_at; never touches local remote_rule_id)
            foreach (var entry in snapshot.ScamBlockedEntries)
            {
                string kind = entry.Kind.Trim().ToLowerInvariant();
                if (kind is not ("sender" or "domain")) continue;
                string value = NormalizeBlockedValue(kind, entry.Value);
                if (value.Length == 0) continue;
                long ts = Math.Max(0L, entry.CreatedAt.ToUnixTimeMilliseconds());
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
                _ = cmd.Parameters.AddWithValue("@kind", kind);
                _ = cmd.Parameters.AddWithValue("@value", value);
                _ = cmd.Parameters.AddWithValue("@reason", entry.Reason.Trim());
                _ = cmd.Parameters.AddWithValue("@ts", ts);
                _ = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            // 3. Remote image allowlist (LWW by created_at)
            foreach (var entry in snapshot.RemoteImageAllowlist)
            {
                string kind = entry.Kind.Trim().ToLowerInvariant();
                if (kind is not ("sender" or "thread")) continue;
                string value = NormalizeAllowValue(kind, entry.Value);
                if (value.Length == 0) continue;
                long ts = Math.Max(0L, entry.CreatedAt.ToUnixTimeMilliseconds());
                using var cmd = CreateCmd(conn, tx, """
                    INSERT INTO remote_image_allowlist(kind, value, created_at)
                    VALUES (@kind, @value, @ts)
                    ON CONFLICT(kind, value) DO UPDATE SET
                        created_at = MAX(remote_image_allowlist.created_at, excluded.created_at);
                    """);
                _ = cmd.Parameters.AddWithValue("@kind", kind);
                _ = cmd.Parameters.AddWithValue("@value", value);
                _ = cmd.Parameters.AddWithValue("@ts", ts);
                _ = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }

            // 4. User scam verdicts (LWW by user_verdict_at / checked_at)
            foreach (var v in snapshot.ScamUserVerdicts)
            {
                string msgId = v.MessageId.Trim();
                string verdict = v.UserVerdict.Trim().ToLowerInvariant();
                if (msgId.Length == 0 || verdict is not ("safe" or "scam")) continue;
                long ts = Math.Max(0L, v.CheckedAt.ToUnixTimeMilliseconds());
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
                _ = cmd.Parameters.AddWithValue("@msg_id", msgId);
                _ = cmd.Parameters.AddWithValue("@thread_id", v.ThreadId.Trim());
                _ = cmd.Parameters.AddWithValue("@account_id", v.AccountId.Trim());
                _ = cmd.Parameters.AddWithValue("@verdict", verdict);
                _ = cmd.Parameters.AddWithValue("@ts", ts);
                _ = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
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
                _ = cmd.Parameters.AddWithValue("@key", key);
                _ = cmd.Parameters.AddWithValue("@value", value);
                _ = cmd.Parameters.AddWithValue("@ts", incomingTs);
                _ = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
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
                    _ = cmd.Parameters.AddWithValue("@id", rev.Id);
                    _ = cmd.Parameters.AddWithValue("@spec_yaml", rev.SpecYaml);
                    _ = cmd.Parameters.AddWithValue("@sha256", rev.Sha256);
                    _ = cmd.Parameters.AddWithValue("@source", rev.Source);
                    _ = cmd.Parameters.AddWithValue("@summary", DbVal(rev.Summary));
                    _ = cmd.Parameters.AddWithValue("@created_at", rev.CreatedAt.ToUnixTimeMilliseconds());
                    _ = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);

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
                        object? scalar = await curCmd.ExecuteScalarAsync(token).ConfigureAwait(false);
                        if (scalar is long l) currentActiveTs = l;
                    }

                    if (currentActiveTs is null || newestActiveCandidate.CreatedAt.ToUnixTimeMilliseconds() > currentActiveTs.Value)
                    {
                        await ExecAsync(conn, tx, "UPDATE spec_revisions SET is_active = 0 WHERE is_active = 1;", token).ConfigureAwait(false);
                        using var actCmd = CreateCmd(conn, tx, "UPDATE spec_revisions SET is_active = 1 WHERE id = @id;");
                        _ = actCmd.Parameters.AddWithValue("@id", newestActiveCandidate.Id);
                        _ = await actCmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                    }
                }

                // 7. v2 Installed packs (LWW by updated_at; preserve SpecYaml/IsCustom and respect Deleted tombstones)
                foreach (var pack in snapshot.InstalledPacks)
                {
                    if (string.IsNullOrWhiteSpace(pack.Slug)) continue;
                    using var cmd = CreateCmd(conn, tx, UpsertInstalledPackSql);
                    _ = cmd.Parameters.AddWithValue("@slug", pack.Slug);
                    _ = cmd.Parameters.AddWithValue("@version", pack.Version);
                    _ = cmd.Parameters.AddWithValue("@sha256", pack.Sha256);
                    _ = cmd.Parameters.AddWithValue("@enabled", pack.Enabled && !pack.Deleted ? 1 : 0);
                    _ = cmd.Parameters.AddWithValue("@updated_at", Math.Max(0L, pack.UpdatedAt.ToUnixTimeMilliseconds()));
                    _ = cmd.Parameters.AddWithValue("@spec_yaml", pack.Deleted || string.IsNullOrWhiteSpace(pack.SpecYaml) ? DBNull.Value : pack.SpecYaml);
                    _ = cmd.Parameters.AddWithValue("@is_custom", pack.IsCustom ? 1 : 0);
                    _ = cmd.Parameters.AddWithValue("@deleted", pack.Deleted ? 1 : 0);
                    _ = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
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
                    _ = cmd.Parameters.AddWithValue("@action_id", actionId);
                    _ = cmd.Parameters.AddWithValue("@chord", chord);
                    _ = cmd.Parameters.AddWithValue("@ts", incomingTs);
                    _ = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }

                // 9. v2 Annotations (LWW by updated_at; validate JSON)
                foreach (var ann in snapshot.Annotations)
                {
                    if (string.IsNullOrWhiteSpace(ann.EntityType) ||
                        string.IsNullOrWhiteSpace(ann.EntityId) ||
                        string.IsNullOrWhiteSpace(ann.Namespace))
                    {
                        continue;
                    }

                    string payload = string.IsNullOrWhiteSpace(ann.JsonPayload) ? "{}" : ann.JsonPayload;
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
                    _ = cmd.Parameters.AddWithValue("@entity_type", ann.EntityType);
                    _ = cmd.Parameters.AddWithValue("@entity_id", ann.EntityId);
                    _ = cmd.Parameters.AddWithValue("@ns", ann.Namespace);
                    _ = cmd.Parameters.AddWithValue("@json_payload", payload);
                    _ = cmd.Parameters.AddWithValue("@updated_at", Math.Max(0L, ann.UpdatedAt.ToUnixTimeMilliseconds()));
                    _ = await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }

                // 10. v2 Accounts (LWW by updated_at; preserve local last_synced_at & last_error; avoid duplicate email+provider)
                foreach (var acc in snapshot.Accounts)
                {
                    if (string.IsNullOrWhiteSpace(acc.Id))
                        continue;

                    long accUpdatedAt = Math.Max(0L, acc.UpdatedAt.ToUnixTimeMilliseconds());
                    if (acc.Deleted)
                    {
                        using var delCmd = CreateCmd(conn, tx, """
                            DELETE FROM accounts WHERE id = @id AND updated_at <= @updated_at;
                            """);
                        _ = delCmd.Parameters.AddWithValue("@id", acc.Id.Trim());
                        _ = delCmd.Parameters.AddWithValue("@updated_at", accUpdatedAt);
                        _ = await delCmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                        continue;
                    }

                    string email = acc.Email.Trim();
                    string provider = acc.Provider.Trim();
                    if (email.Length == 0 || provider.Length == 0)
                        continue;

                    // If another local account already represents the exact same email+provider, update that row instead of duplicating.
                    string targetId = acc.Id.Trim();
                    using (var existingByIdCmd = CreateCmd(conn, tx, "SELECT 1 FROM accounts WHERE id = @id LIMIT 1;"))
                    {
                        _ = existingByIdCmd.Parameters.AddWithValue("@id", targetId);
                        object? hasId = await existingByIdCmd.ExecuteScalarAsync(token).ConfigureAwait(false);
                        if (hasId is null)
                        {
                            using var dupCmd = CreateCmd(conn, tx, """
                                SELECT id FROM accounts
                                WHERE LOWER(email) = LOWER(@email) AND LOWER(provider) = LOWER(@provider)
                                LIMIT 1;
                                """);
                            _ = dupCmd.Parameters.AddWithValue("@email", email);
                            _ = dupCmd.Parameters.AddWithValue("@provider", provider);
                            if (await dupCmd.ExecuteScalarAsync(token).ConfigureAwait(false) is string existingId &&
                                !string.IsNullOrWhiteSpace(existingId))
                            {
                                targetId = existingId;
                            }
                        }
                    }

                    using var upsertCmd = CreateCmd(conn, tx, """
                        INSERT INTO accounts(
                            id, email, display_name, provider, server_url, username, enabled,
                            created_at, updated_at, last_synced_at, last_error,
                            supports_jmap, supports_caldav, supports_carddav,
                            caldav_url, carddav_url)
                        VALUES (
                            @id, @email, @display_name, @provider, @server_url, @username, @enabled,
                            @created_at, @updated_at, NULL, NULL,
                            @supports_jmap, @supports_caldav, @supports_carddav,
                            @caldav_url, @carddav_url)
                        ON CONFLICT(id) DO UPDATE SET
                            email = excluded.email,
                            display_name = excluded.display_name,
                            provider = excluded.provider,
                            server_url = excluded.server_url,
                            username = excluded.username,
                            enabled = excluded.enabled,
                            updated_at = excluded.updated_at,
                            supports_jmap = excluded.supports_jmap,
                            supports_caldav = excluded.supports_caldav,
                            supports_carddav = excluded.supports_carddav,
                            caldav_url = excluded.caldav_url,
                            carddav_url = excluded.carddav_url
                        WHERE excluded.updated_at >= accounts.updated_at;
                        """);
                    _ = upsertCmd.Parameters.AddWithValue("@id", targetId);
                    _ = upsertCmd.Parameters.AddWithValue("@email", email);
                    _ = upsertCmd.Parameters.AddWithValue("@display_name", string.IsNullOrWhiteSpace(acc.DisplayName) ? email : acc.DisplayName.Trim());
                    _ = upsertCmd.Parameters.AddWithValue("@provider", provider);
                    _ = upsertCmd.Parameters.AddWithValue("@server_url", DbVal(acc.ServerUrl));
                    _ = upsertCmd.Parameters.AddWithValue("@username", DbVal(string.IsNullOrWhiteSpace(acc.Username) ? email : acc.Username));
                    _ = upsertCmd.Parameters.AddWithValue("@enabled", acc.Enabled ? 1 : 0);
                    _ = upsertCmd.Parameters.AddWithValue("@created_at", Math.Max(0L, acc.CreatedAt.ToUnixTimeMilliseconds()));
                    _ = upsertCmd.Parameters.AddWithValue("@updated_at", accUpdatedAt);
                    _ = upsertCmd.Parameters.AddWithValue("@supports_jmap", acc.SupportsJmap ? 1 : 0);
                    _ = upsertCmd.Parameters.AddWithValue("@supports_caldav", acc.SupportsCalDav ? 1 : 0);
                    _ = upsertCmd.Parameters.AddWithValue("@supports_carddav", acc.SupportsCardDav ? 1 : 0);
                    _ = upsertCmd.Parameters.AddWithValue("@caldav_url", DbVal(acc.CalDavUrl));
                    _ = upsertCmd.Parameters.AddWithValue("@carddav_url", DbVal(acc.CardDavUrl));
                    _ = await upsertCmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }
            }
        }, ct).ConfigureAwait(false);
    }

    // --- Thread Rollup ---

    static async Task RecalculateThreadRollupAsync(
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
            _ = cmd.Parameters.AddWithValue("@thread_id", threadId);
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
                foreach (string lbl in DeserializeStrings(reader.GetString(6)))
                {
                    if (!string.IsNullOrWhiteSpace(lbl))
                        _ = labelSet.Add(lbl);
                }
            }
        }

        string updateSql = count == 0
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
        _ = upd.Parameters.AddWithValue("@id", threadId);
        if (count > 0)
        {
            _ = upd.Parameters.AddWithValue("@subject", latestSubject ?? string.Empty);
            _ = upd.Parameters.AddWithValue("@snippet", latestSnippet ?? string.Empty);
            _ = upd.Parameters.AddWithValue("@message_count", count);
            _ = upd.Parameters.AddWithValue("@unread_count", unread);
            _ = upd.Parameters.AddWithValue("@is_starred", starred ? 1 : 0);
            _ = upd.Parameters.AddWithValue("@has_attachments", hasAttachments ? 1 : 0);
            _ = upd.Parameters.AddWithValue("@last_message_at", lastDate);
            _ = upd.Parameters.AddWithValue("@labels_json", SerializeStrings([.. labelSet]));
        }
        _ = await upd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    // --- Core Execution Helpers ---

    async Task<T> ReadAsync<T>(Func<SqliteConnection, CancellationToken, Task<T>> action, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var conn = await EnsureOpenLockedAsync(ct).ConfigureAwait(false);
            return await action(conn, ct).ConfigureAwait(false);
        }
        finally
        {
            _ = gate.Release();
        }
    }

    async Task WriteAsync(Func<SqliteConnection, SqliteTransaction, CancellationToken, Task> action, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var conn = await EnsureOpenLockedAsync(ct).ConfigureAwait(false);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            await action(conn, tx, ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _ = gate.Release();
        }
        RaiseDataChanged();
    }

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

    static object DbVal(string? value) => value is null ? DBNull.Value : value;
    static string? ReadOptString(SqliteDataReader r, int ordinal) => r.IsDBNull(ordinal) ? null : r.GetString(ordinal);

    static string SerializeStrings(IReadOnlyList<string> values)
        => JsonSerializer.Serialize(values, DataJsonContext.Default.IReadOnlyListString);

    static IReadOnlyList<string> DeserializeStrings(string json)
        => string.IsNullOrWhiteSpace(json)
            ? []
            : JsonSerializer.Deserialize(json, DataJsonContext.Default.IReadOnlyListString) ?? [];

    static string NormalizeDomain(string domain) => domain.Trim().TrimStart('@').ToLowerInvariant();

    static string NormalizeBlockedValue(string kind, string value)
    {
        string trimmed = value.Trim().ToLowerInvariant();
        return kind == "domain" ? trimmed.TrimStart('@') : trimmed;
    }

    static string NormalizeAllowValue(string kind, string value)
        => kind == "sender" ? value.Trim().ToLowerInvariant() : value.Trim();

    static void ValidateJson(string payload)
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

    static bool IsValidJson(string payload)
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

    static AccountRecord ReadAccount(SqliteDataReader r)
    {
        string email = r.GetString(1);
        return new AccountRecord(
            r.GetString(0),
            email,
            ReadOptString(r, 2) ?? email,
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
            r.GetInt64(13) != 0,
            ReadOptString(r, 14),
            ReadOptString(r, 15));
    }

    static MessageRecord ReadMessage(SqliteDataReader r) => new(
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
        (int)r.GetInt64(18),
        ReadOptString(r, 19));

    static ThreadRecord ReadThread(SqliteDataReader r) => new(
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

    static DraftRecord ReadDraft(SqliteDataReader r) => new(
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

    static ScamAssessmentRecord ReadScamAssessment(SqliteDataReader r) => new(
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

    static SpecRevisionRecord ReadSpecRevision(SqliteDataReader r) => new(
        r.GetString(0),
        r.GetString(1),
        r.GetString(2),
        r.GetString(3),
        ReadOptString(r, 4),
        DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(5)),
        r.GetInt64(6) != 0);

    static void BindOutboxOp(SqliteCommand cmd, OutboxOpRecord op)
    {
        _ = cmd.Parameters.AddWithValue("@id", op.Id);
        _ = cmd.Parameters.AddWithValue("@account_id", op.AccountId);
        _ = cmd.Parameters.AddWithValue("@kind", op.Kind);
        _ = cmd.Parameters.AddWithValue("@payload_json", op.PayloadJson);
        _ = cmd.Parameters.AddWithValue("@status", op.Status);
        _ = cmd.Parameters.AddWithValue("@attempts", op.Attempts);
        _ = cmd.Parameters.AddWithValue("@last_error", DbVal(op.LastError));
        _ = cmd.Parameters.AddWithValue("@created_at", op.CreatedAt.ToUnixTimeMilliseconds());
        _ = cmd.Parameters.AddWithValue("@updated_at", op.UpdatedAt.ToUnixTimeMilliseconds());
        _ = cmd.Parameters.AddWithValue("@next_attempt_at", op.NextAttemptAt.HasValue ? op.NextAttemptAt.Value.ToUnixTimeMilliseconds() : DBNull.Value);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        connection?.Dispose();
        connection = null;
        gate.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        if (connection is not null)
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            connection = null;
        }
        gate.Dispose();
    }
}
