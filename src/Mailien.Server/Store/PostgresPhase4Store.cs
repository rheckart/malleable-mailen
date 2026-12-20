using Mailien.Domain;
using Npgsql;
using NpgsqlTypes;

namespace Mailien.Server.Store;

public sealed class PostgresPhase4Store : IPhase4Store
{
    private readonly NpgsqlDataSource _dataSource;

    public PostgresPhase4Store(NpgsqlDataSource dataSource)
    {
        _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
    }

    public async Task<ServerAutomationRecord?> GetServerAutomationAsync(Guid userId, CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            SELECT user_id, spec_yaml, enabled, updated_at
            FROM server_automations
            WHERE user_id = $1
            """, conn);
        cmd.Parameters.AddWithValue(userId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct))
            return null;

        return new ServerAutomationRecord(
            r.GetGuid(0),
            r.GetString(1),
            r.GetBoolean(2),
            r.GetFieldValue<DateTimeOffset>(3));
    }

    public async Task<ServerAutomationRecord> UpsertServerAutomationAsync(
        Guid userId,
        string specYaml,
        bool enabled,
        DateTimeOffset now,
        CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO server_automations (user_id, spec_yaml, enabled, updated_at)
            VALUES ($1, $2, $3, $4)
            ON CONFLICT (user_id) DO UPDATE SET
                spec_yaml = EXCLUDED.spec_yaml,
                enabled = EXCLUDED.enabled,
                updated_at = EXCLUDED.updated_at
            RETURNING user_id, spec_yaml, enabled, updated_at
            """, conn);
        cmd.Parameters.AddWithValue(userId);
        cmd.Parameters.AddWithValue(specYaml);
        cmd.Parameters.AddWithValue(enabled);
        cmd.Parameters.AddWithValue(now.UtcDateTime);

        await using var r = await cmd.ExecuteReaderAsync(ct);
        await r.ReadAsync(ct);
        return new ServerAutomationRecord(
            r.GetGuid(0),
            r.GetString(1),
            r.GetBoolean(2),
            r.GetFieldValue<DateTimeOffset>(3));
    }

    public async Task<IReadOnlyList<ServerAutomationRecord>> ListEnabledServerAutomationsAsync(CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            SELECT user_id, spec_yaml, enabled, updated_at
            FROM server_automations
            WHERE enabled = true
            ORDER BY updated_at ASC
            """, conn);

        var list = new List<ServerAutomationRecord>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new ServerAutomationRecord(
                r.GetGuid(0),
                r.GetString(1),
                r.GetBoolean(2),
                r.GetFieldValue<DateTimeOffset>(3)));
        }
        return list;
    }

    public async Task<ScheduledJobRecord> CreateJobAsync(
        Guid userId,
        string kind,
        DateTimeOffset runAt,
        string payloadJson,
        DateTimeOffset now,
        CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO scheduled_jobs (user_id, kind, status, run_at, payload_json, created_at, updated_at)
            VALUES ($1, $2, 'pending', $3, $4, $5, $5)
            RETURNING id, user_id, kind, status, run_at, payload_json::text, last_error, created_at, updated_at
            """, conn);
        cmd.Parameters.AddWithValue(userId);
        cmd.Parameters.AddWithValue(kind);
        cmd.Parameters.AddWithValue(runAt.UtcDateTime);
        cmd.Parameters.Add(new NpgsqlParameter { Value = payloadJson, NpgsqlDbType = NpgsqlDbType.Jsonb });
        cmd.Parameters.AddWithValue(now.UtcDateTime);

        await using var r = await cmd.ExecuteReaderAsync(ct);
        await r.ReadAsync(ct);
        return ReadJob(r);
    }

    public async Task<IReadOnlyList<ScheduledJobRecord>> ListJobsAsync(
        Guid userId,
        string? status = null,
        CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        var hasStatus = !string.IsNullOrWhiteSpace(status);
        var sql = hasStatus
            ? """
              SELECT id, user_id, kind, status, run_at, payload_json::text, last_error, created_at, updated_at
              FROM scheduled_jobs
              WHERE user_id = $1 AND status = $2
              ORDER BY run_at ASC, created_at ASC
              """
            : """
              SELECT id, user_id, kind, status, run_at, payload_json::text, last_error, created_at, updated_at
              FROM scheduled_jobs
              WHERE user_id = $1
              ORDER BY run_at ASC, created_at ASC
              """;

        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue(userId);
        if (hasStatus)
            cmd.Parameters.AddWithValue(status!.Trim().ToLowerInvariant());

        var list = new List<ScheduledJobRecord>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            list.Add(ReadJob(r));
        return list;
    }

    public async Task<ScheduledJobRecord?> GetJobByIdAsync(Guid jobId, CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            SELECT id, user_id, kind, status, run_at, payload_json::text, last_error, created_at, updated_at
            FROM scheduled_jobs
            WHERE id = $1
            """, conn);
        cmd.Parameters.AddWithValue(jobId);

        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? ReadJob(r) : null;
    }

    public async Task DeleteJobAsync(Guid jobId, Guid requesterUserId, CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        Guid? owner = null;
        await using (var chk = new NpgsqlCommand("SELECT user_id FROM scheduled_jobs WHERE id = $1 FOR UPDATE", conn, tx))
        {
            chk.Parameters.AddWithValue(jobId);
            var obj = await chk.ExecuteScalarAsync(ct);
            if (obj is Guid g)
                owner = g;
        }

        if (owner is null)
            throw new StoreException(StoreErrorKind.NotFound, "Scheduled job not found.");
        if (owner != requesterUserId)
            throw new StoreException(StoreErrorKind.Forbidden, "Cannot delete another user's scheduled job.");

        await using (var del = new NpgsqlCommand("DELETE FROM scheduled_jobs WHERE id = $1", conn, tx))
        {
            del.Parameters.AddWithValue(jobId);
            await del.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<ScheduledJobRecord>> ClaimDueJobsAsync(
        DateTimeOffset now,
        int maxCount,
        CancellationToken ct = default)
    {
        if (maxCount <= 0)
            return [];

        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            WITH due AS (
                SELECT id
                FROM scheduled_jobs
                WHERE status = 'pending' AND run_at <= $1
                ORDER BY run_at ASC, created_at ASC
                LIMIT $2
                FOR UPDATE SKIP LOCKED
            )
            UPDATE scheduled_jobs j
            SET status = 'running', updated_at = $1
            FROM due
            WHERE j.id = due.id
            RETURNING j.id, j.user_id, j.kind, j.status, j.run_at, j.payload_json::text, j.last_error, j.created_at, j.updated_at
            """, conn);
        cmd.Parameters.AddWithValue(now.UtcDateTime);
        cmd.Parameters.AddWithValue(maxCount);

        var list = new List<ScheduledJobRecord>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            list.Add(ReadJob(r));
        return list;
    }

    public async Task CompleteJobAsync(Guid jobId, DateTimeOffset now, CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            UPDATE scheduled_jobs
            SET status = 'completed', last_error = NULL, updated_at = $2
            WHERE id = $1
            """, conn);
        cmd.Parameters.AddWithValue(jobId);
        cmd.Parameters.AddWithValue(now.UtcDateTime);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task FailJobAsync(Guid jobId, string error, DateTimeOffset now, CancellationToken ct = default)
    {
        var truncated = error.Length > 512 ? error[..512] : error;
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            UPDATE scheduled_jobs
            SET status = 'failed', last_error = $2, updated_at = $3
            WHERE id = $1
            """, conn);
        cmd.Parameters.AddWithValue(jobId);
        cmd.Parameters.AddWithValue(truncated);
        cmd.Parameters.AddWithValue(now.UtcDateTime);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<bool> TryCreateCronDigestJobIfAbsentAsync(
        Guid userId,
        DateTimeOffset runAt,
        string ruleId,
        string payloadJson,
        DateTimeOffset now,
        CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        await using (var chk = new NpgsqlCommand("""
            SELECT 1
            FROM scheduled_jobs
            WHERE user_id = $1
              AND kind = 'cron_digest'
              AND status <> 'canceled'
              AND run_at = $2
              AND payload_json->>'rule_id' = $3
            LIMIT 1
            """, conn, tx))
        {
            chk.Parameters.AddWithValue(userId);
            chk.Parameters.AddWithValue(runAt.UtcDateTime);
            chk.Parameters.AddWithValue(ruleId);
            if (await chk.ExecuteScalarAsync(ct) is not null)
            {
                await tx.CommitAsync(ct);
                return false;
            }
        }

        await using (var ins = new NpgsqlCommand("""
            INSERT INTO scheduled_jobs (user_id, kind, status, run_at, payload_json, created_at, updated_at)
            VALUES ($1, 'cron_digest', 'pending', $2, $3, $4, $4)
            """, conn, tx))
        {
            ins.Parameters.AddWithValue(userId);
            ins.Parameters.AddWithValue(runAt.UtcDateTime);
            ins.Parameters.Add(new NpgsqlParameter { Value = payloadJson, NpgsqlDbType = NpgsqlDbType.Jsonb });
            ins.Parameters.AddWithValue(now.UtcDateTime);
            await ins.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<McpTokenRecord> CreateMcpTokenAsync(
        Guid userId,
        string name,
        byte[] tokenHash,
        IReadOnlyList<string> scopes,
        bool allowSend,
        bool allowPermanentDelete,
        DateTimeOffset? expiresAt,
        DateTimeOffset now,
        CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO mcp_tokens (user_id, name, token_hash, scopes, allow_send, allow_permanent_delete, expires_at, created_at)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8)
            RETURNING id, user_id, name, token_hash, scopes, allow_send, allow_permanent_delete, expires_at, revoked_at, created_at
            """, conn);
        cmd.Parameters.AddWithValue(userId);
        cmd.Parameters.AddWithValue(name);
        cmd.Parameters.AddWithValue(tokenHash);
        cmd.Parameters.Add(new NpgsqlParameter { Value = scopes.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
        cmd.Parameters.AddWithValue(allowSend);
        cmd.Parameters.AddWithValue(allowPermanentDelete);
        cmd.Parameters.AddWithValue((object?)expiresAt?.UtcDateTime ?? DBNull.Value);
        cmd.Parameters.AddWithValue(now.UtcDateTime);

        await using var r = await cmd.ExecuteReaderAsync(ct);
        await r.ReadAsync(ct);
        return ReadToken(r);
    }

    public async Task<McpTokenRecord?> FindActiveMcpTokenByHashAsync(
        byte[] tokenHash,
        DateTimeOffset now,
        CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            SELECT id, user_id, name, token_hash, scopes, allow_send, allow_permanent_delete, expires_at, revoked_at, created_at
            FROM mcp_tokens
            WHERE token_hash = $1
              AND revoked_at IS NULL
              AND (expires_at IS NULL OR expires_at > $2)
            """, conn);
        cmd.Parameters.AddWithValue(tokenHash);
        cmd.Parameters.AddWithValue(now.UtcDateTime);

        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? ReadToken(r) : null;
    }

    public async Task<IReadOnlyList<McpTokenRecord>> ListMcpTokensAsync(Guid userId, CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            SELECT id, user_id, name, token_hash, scopes, allow_send, allow_permanent_delete, expires_at, revoked_at, created_at
            FROM mcp_tokens
            WHERE user_id = $1
            ORDER BY created_at DESC
            """, conn);
        cmd.Parameters.AddWithValue(userId);

        var list = new List<McpTokenRecord>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            list.Add(ReadToken(r));
        return list;
    }

    public async Task RevokeMcpTokenAsync(
        Guid tokenId,
        Guid requesterUserId,
        DateTimeOffset now,
        CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        Guid? owner = null;
        await using (var chk = new NpgsqlCommand("SELECT user_id FROM mcp_tokens WHERE id = $1 FOR UPDATE", conn, tx))
        {
            chk.Parameters.AddWithValue(tokenId);
            var obj = await chk.ExecuteScalarAsync(ct);
            if (obj is Guid g)
                owner = g;
        }

        if (owner is null)
            throw new StoreException(StoreErrorKind.NotFound, "MCP token not found.");
        if (owner != requesterUserId)
            throw new StoreException(StoreErrorKind.Forbidden, "Cannot revoke another user's MCP token.");

        await using (var upd = new NpgsqlCommand("""
            UPDATE mcp_tokens
            SET revoked_at = COALESCE(revoked_at, $2)
            WHERE id = $1
            """, conn, tx))
        {
            upd.Parameters.AddWithValue(tokenId);
            upd.Parameters.AddWithValue(now.UtcDateTime);
            await upd.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
    }

    public async Task<McpAuditEntry> AppendMcpAuditAsync(
        Guid userId,
        Guid? tokenId,
        string toolName,
        bool ok,
        DateTimeOffset executedAt,
        CancellationToken ct = default)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO mcp_audit_log (user_id, token_id, tool_name, ok, executed_at)
            VALUES ($1, $2, $3, $4, $5)
            RETURNING id, user_id, token_id, tool_name, ok, executed_at
            """, conn);
        cmd.Parameters.AddWithValue(userId);
        cmd.Parameters.AddWithValue((object?)tokenId ?? DBNull.Value);
        cmd.Parameters.AddWithValue(toolName);
        cmd.Parameters.AddWithValue(ok);
        cmd.Parameters.AddWithValue(executedAt.UtcDateTime);

        await using var r = await cmd.ExecuteReaderAsync(ct);
        await r.ReadAsync(ct);
        return ReadAudit(r);
    }

    public async Task<IReadOnlyList<McpAuditEntry>> ListMcpAuditAsync(
        Guid userId,
        int limit = 100,
        CancellationToken ct = default)
    {
        var take = Math.Clamp(limit, 1, 500);
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            SELECT id, user_id, token_id, tool_name, ok, executed_at
            FROM mcp_audit_log
            WHERE user_id = $1
            ORDER BY executed_at DESC, id DESC
            LIMIT $2
            """, conn);
        cmd.Parameters.AddWithValue(userId);
        cmd.Parameters.AddWithValue(take);

        var list = new List<McpAuditEntry>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            list.Add(ReadAudit(r));
        return list;
    }

    private static ScheduledJobRecord ReadJob(NpgsqlDataReader r) => new(
        r.GetGuid(0),
        r.GetGuid(1),
        r.GetString(2),
        r.GetString(3),
        r.GetFieldValue<DateTimeOffset>(4),
        r.GetString(5),
        r.IsDBNull(6) ? null : r.GetString(6),
        r.GetFieldValue<DateTimeOffset>(7),
        r.GetFieldValue<DateTimeOffset>(8));

    private static McpTokenRecord ReadToken(NpgsqlDataReader r) => new(
        r.GetGuid(0),
        r.GetGuid(1),
        r.GetString(2),
        (byte[])r.GetValue(3),
        r.IsDBNull(4) ? [] : (string[])r.GetValue(4),
        r.GetBoolean(5),
        r.GetBoolean(6),
        r.IsDBNull(7) ? null : r.GetFieldValue<DateTimeOffset>(7),
        r.IsDBNull(8) ? null : r.GetFieldValue<DateTimeOffset>(8),
        r.GetFieldValue<DateTimeOffset>(9));

    private static McpAuditEntry ReadAudit(NpgsqlDataReader r) => new(
        r.GetInt64(0),
        r.GetGuid(1),
        r.IsDBNull(2) ? null : r.GetGuid(2),
        r.GetString(3),
        r.GetBoolean(4),
        r.GetFieldValue<DateTimeOffset>(5));
}
