using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Mailien.Domain;
using Npgsql;
using NpgsqlTypes;

namespace Mailien.Server.Store;

public sealed class PostgresCloudStore(NpgsqlDataSource dataSource) : ICloudStore
{
    readonly NpgsqlDataSource dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));

    public async Task PingAsync(CancellationToken ct = default)
    {
        await using var conn = await this.dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("SELECT 1", conn);
        _ = await cmd.ExecuteScalarAsync(ct);
    }

    public async Task MigrateAsync(CancellationToken ct = default)
    {
        var asm = Assembly.GetExecutingAssembly();
        var names = asm.GetManifestResourceNames()
            .Where(n => n.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.Ordinal)
            .ToList();

        await using var conn = await this.dataSource.OpenConnectionAsync(ct);
        foreach (string? name in names)
        {
            await using var stream = asm.GetManifestResourceStream(name)
                ?? throw new InvalidOperationException($"Missing embedded migration '{name}'.");
            using var reader = new StreamReader(stream);
            string sql = await reader.ReadToEndAsync(ct);
            await using var cmd = new NpgsqlCommand(sql, conn);
            _ = await cmd.ExecuteNonQueryAsync(ct);
        }
    }

    public async Task<AuthChallengeRecord> CreateAuthChallengeAsync(
        string email,
        byte[] codeHash,
        byte[] tokenHash,
        DateTimeOffset expiresAt,
        CancellationToken ct = default)
    {
        await using var conn = await this.dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO auth_challenges (email, code_hash, token_hash, expires_at)
            VALUES ($1, $2, $3, $4)
            RETURNING id, email::text, code_hash, token_hash, attempts, expires_at, consumed_at, created_at
            """, conn);
        _ = cmd.Parameters.AddWithValue(email.Trim().ToLowerInvariant());
        _ = cmd.Parameters.AddWithValue(codeHash);
        _ = cmd.Parameters.AddWithValue(tokenHash);
        _ = cmd.Parameters.AddWithValue(expiresAt.UtcDateTime);

        await using var r = await cmd.ExecuteReaderAsync(ct);
        _ = await r.ReadAsync(ct);
        return new AuthChallengeRecord(
            r.GetGuid(0),
            r.GetString(1),
            (byte[])r.GetValue(2),
            (byte[])r.GetValue(3),
            r.GetInt16(4),
            r.GetFieldValue<DateTimeOffset>(5),
            r.IsDBNull(6) ? null : r.GetFieldValue<DateTimeOffset>(6),
            r.GetFieldValue<DateTimeOffset>(7));
    }

    public async Task<(UserRecord User, SubscriptionRecord Subscription, RefreshTokenRecord RefreshToken)> VerifyAuthChallengeAsync(
        Guid? challengeId,
        byte[]? codeHash,
        byte[]? tokenHash,
        int maxAttempts,
        Guid deviceId,
        string deviceName,
        byte[] refreshTokenHash,
        DateTimeOffset refreshExpiresAt,
        DateTimeOffset now,
        CancellationToken ct = default)
    {
        await using var conn = await this.dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        AuthChallengeRecord? ch = null;
        if (challengeId is { } cid)
        {
            await using var sel = new NpgsqlCommand("""
                SELECT id, email::text, code_hash, token_hash, attempts, expires_at, consumed_at, created_at
                FROM auth_challenges WHERE id = $1 FOR UPDATE
                """, conn, tx);
            _ = sel.Parameters.AddWithValue(cid);
            ch = await ReadChallengeAsync(sel, ct);
        }
        else if (tokenHash is { Length: > 0 })
        {
            await using var sel = new NpgsqlCommand("""
                SELECT id, email::text, code_hash, token_hash, attempts, expires_at, consumed_at, created_at
                FROM auth_challenges WHERE token_hash = $1 FOR UPDATE
                """, conn, tx);
            _ = sel.Parameters.AddWithValue(tokenHash);
            ch = await ReadChallengeAsync(sel, ct);
        }

        if (ch is null)
            throw new StoreException(StoreErrorKind.NotFound, "Challenge not found.");
        if (ch.ConsumedAt is not null)
            throw new StoreException(StoreErrorKind.ChallengeConsumed, "Challenge already consumed.");
        if (now > ch.ExpiresAt)
            throw new StoreException(StoreErrorKind.ChallengeExpired, "Challenge expired.");
        if (ch.Attempts >= maxAttempts)
            throw new StoreException(StoreErrorKind.ChallengeAttemptsExceeded, "Max attempts exceeded.");

        bool matched = false;
        if (codeHash is { Length: > 0 })
            matched = CryptographicOperations.FixedTimeEquals(codeHash, ch.CodeHash);
        else if (tokenHash is { Length: > 0 })
            matched = CryptographicOperations.FixedTimeEquals(tokenHash, ch.TokenHash);

        if (!matched)
        {
            await using var inc = new NpgsqlCommand("UPDATE auth_challenges SET attempts = attempts + 1 WHERE id = $1", conn, tx);
            _ = inc.Parameters.AddWithValue(ch.Id);
            _ = await inc.ExecuteNonQueryAsync(ct);
            await tx.CommitAsync(ct);
            throw new StoreException(StoreErrorKind.InvalidChallengeSecret, "Invalid verification code or token.");
        }

        await using (var consume = new NpgsqlCommand("UPDATE auth_challenges SET consumed_at = $2 WHERE id = $1", conn, tx))
        {
            _ = consume.Parameters.AddWithValue(ch.Id);
            _ = consume.Parameters.AddWithValue(now.UtcDateTime);
            _ = await consume.ExecuteNonQueryAsync(ct);
        }

        UserRecord user;
        await using (var up = new NpgsqlCommand("""
            INSERT INTO users (email) VALUES ($1)
            ON CONFLICT (email) DO UPDATE SET email = users.email
            RETURNING id, email::text, stripe_customer_id, created_at, deleted_at
            """, conn, tx))
        {
            _ = up.Parameters.AddWithValue(ch.Email);
            await using var r = await up.ExecuteReaderAsync(ct);
            _ = await r.ReadAsync(ct);
            user = ReadUser(r);
        }

        if (user.DeletedAt is not null)
            throw new StoreException(StoreErrorKind.AccountDeleted, "Account is deleted.");

        var sub = await GetSubscriptionAsync(conn, tx, user.Id, ct);

        RefreshTokenRecord rt;
        await using (var ins = new NpgsqlCommand("""
            INSERT INTO refresh_tokens (user_id, family_id, device_id, device_name, token_hash, expires_at, last_used_at, created_at)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $7)
            RETURNING id, user_id, family_id, device_id, device_name, token_hash, expires_at, revoked_at, replaced_by, last_used_at, created_at
            """, conn, tx))
        {
            _ = ins.Parameters.AddWithValue(user.Id);
            _ = ins.Parameters.AddWithValue(Guid.NewGuid());
            _ = ins.Parameters.AddWithValue(deviceId);
            _ = ins.Parameters.AddWithValue(deviceName);
            _ = ins.Parameters.AddWithValue(refreshTokenHash);
            _ = ins.Parameters.AddWithValue(refreshExpiresAt.UtcDateTime);
            _ = ins.Parameters.AddWithValue(now.UtcDateTime);
            await using var r = await ins.ExecuteReaderAsync(ct);
            _ = await r.ReadAsync(ct);
            rt = ReadRefreshToken(r);
        }

        await tx.CommitAsync(ct);
        return (user, sub, rt);
    }

    public async Task<(UserRecord User, SubscriptionRecord Subscription, RefreshTokenRecord RefreshToken)> RotateRefreshTokenAsync(
        byte[] oldTokenHash,
        Guid? deviceId,
        byte[] newTokenHash,
        DateTimeOffset newExpiresAt,
        DateTimeOffset now,
        CancellationToken ct = default)
    {
        await using var conn = await this.dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        RefreshTokenRecord? oldRt = null;
        await using (var sel = new NpgsqlCommand("""
            SELECT id, user_id, family_id, device_id, device_name, token_hash, expires_at, revoked_at, replaced_by, last_used_at, created_at
            FROM refresh_tokens WHERE token_hash = $1 FOR UPDATE
            """, conn, tx))
        {
            _ = sel.Parameters.AddWithValue(oldTokenHash);
            await using var r = await sel.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct))
                oldRt = ReadRefreshToken(r);
        }

        if (oldRt is null)
            throw new StoreException(StoreErrorKind.NotFound, "Refresh token not found.");

        if (oldRt.RevokedAt is not null || oldRt.ReplacedBy is not null)
        {
            await using var rev = new NpgsqlCommand(
                "UPDATE refresh_tokens SET revoked_at = COALESCE(revoked_at, $2) WHERE family_id = $1", conn, tx);
            _ = rev.Parameters.AddWithValue(oldRt.FamilyId);
            _ = rev.Parameters.AddWithValue(now.UtcDateTime);
            _ = await rev.ExecuteNonQueryAsync(ct);
            await tx.CommitAsync(ct);
            throw new StoreException(StoreErrorKind.TokenReused, "Refresh token reuse detected.");
        }

        if (now > oldRt.ExpiresAt)
            throw new StoreException(StoreErrorKind.TokenExpired, "Refresh token expired.");

        if (deviceId is { } did && did != Guid.Empty && oldRt.DeviceId != did)
            throw new StoreException(StoreErrorKind.NotFound, "Device mismatch.");

        UserRecord? user = null;
        await using (var selUser = new NpgsqlCommand(
            "SELECT id, email::text, stripe_customer_id, created_at, deleted_at FROM users WHERE id = $1", conn, tx))
        {
            _ = selUser.Parameters.AddWithValue(oldRt.UserId);
            await using var r = await selUser.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct))
                user = ReadUser(r);
        }

        if (user is null)
            throw new StoreException(StoreErrorKind.NotFound, "User not found.");
        if (user.DeletedAt is not null)
            throw new StoreException(StoreErrorKind.AccountDeleted, "Account deleted.");

        var sub = await GetSubscriptionAsync(conn, tx, user.Id, ct);

        RefreshTokenRecord newRt;
        await using (var ins = new NpgsqlCommand("""
            INSERT INTO refresh_tokens (user_id, family_id, device_id, device_name, token_hash, expires_at, last_used_at, created_at)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $7)
            RETURNING id, user_id, family_id, device_id, device_name, token_hash, expires_at, revoked_at, replaced_by, last_used_at, created_at
            """, conn, tx))
        {
            _ = ins.Parameters.AddWithValue(oldRt.UserId);
            _ = ins.Parameters.AddWithValue(oldRt.FamilyId);
            _ = ins.Parameters.AddWithValue(oldRt.DeviceId);
            _ = ins.Parameters.AddWithValue(oldRt.DeviceName);
            _ = ins.Parameters.AddWithValue(newTokenHash);
            _ = ins.Parameters.AddWithValue(newExpiresAt.UtcDateTime);
            _ = ins.Parameters.AddWithValue(now.UtcDateTime);
            await using var r = await ins.ExecuteReaderAsync(ct);
            _ = await r.ReadAsync(ct);
            newRt = ReadRefreshToken(r);
        }

        await using (var upd = new NpgsqlCommand(
            "UPDATE refresh_tokens SET revoked_at = $2, replaced_by = $3, last_used_at = $2 WHERE id = $1", conn, tx))
        {
            _ = upd.Parameters.AddWithValue(oldRt.Id);
            _ = upd.Parameters.AddWithValue(now.UtcDateTime);
            _ = upd.Parameters.AddWithValue(newRt.Id);
            _ = await upd.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
        return (user, sub, newRt);
    }

    public async Task RevokeRefreshTokenAsync(Guid userId, byte[]? tokenHash, bool allDevices, DateTimeOffset now, CancellationToken ct = default)
    {
        await using var conn = await this.dataSource.OpenConnectionAsync(ct);
        if (allDevices)
        {
            await using var cmd = new NpgsqlCommand(
                "UPDATE refresh_tokens SET revoked_at = $2 WHERE user_id = $1 AND revoked_at IS NULL", conn);
            _ = cmd.Parameters.AddWithValue(userId);
            _ = cmd.Parameters.AddWithValue(now.UtcDateTime);
            _ = await cmd.ExecuteNonQueryAsync(ct);
            return;
        }
        if (tokenHash is not { Length: > 0 })
            return;

        await using (var cmd = new NpgsqlCommand(
            "UPDATE refresh_tokens SET revoked_at = $3 WHERE user_id = $1 AND token_hash = $2 AND revoked_at IS NULL", conn))
        {
            _ = cmd.Parameters.AddWithValue(userId);
            _ = cmd.Parameters.AddWithValue(tokenHash);
            _ = cmd.Parameters.AddWithValue(now.UtcDateTime);
            _ = await cmd.ExecuteNonQueryAsync(ct);
        }
    }

    public async Task<(UserRecord User, SubscriptionRecord Subscription)> GetUserAndSubscriptionAsync(Guid userId, CancellationToken ct = default)
    {
        await using var conn = await this.dataSource.OpenConnectionAsync(ct);
        UserRecord? user = null;
        await using (var cmd = new NpgsqlCommand(
            "SELECT id, email::text, stripe_customer_id, created_at, deleted_at FROM users WHERE id = $1", conn))
        {
            _ = cmd.Parameters.AddWithValue(userId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct))
                user = ReadUser(r);
        }

        if (user is null)
            throw new StoreException(StoreErrorKind.NotFound, "User not found.");
        if (user.DeletedAt is not null)
            throw new StoreException(StoreErrorKind.AccountDeleted, "Account deleted.");

        var sub = await GetSubscriptionAsync(conn, null, userId, ct);
        return (user, sub);
    }

    public async Task<string> SetUserStripeCustomerIdAsync(Guid userId, string customerId, CancellationToken ct = default)
    {
        await using var conn = await this.dataSource.OpenConnectionAsync(ct);
        await using (var upd = new NpgsqlCommand("""
            UPDATE users SET stripe_customer_id = $2
            WHERE id = $1 AND stripe_customer_id IS NULL
            RETURNING stripe_customer_id
            """, conn))
        {
            _ = upd.Parameters.AddWithValue(userId);
            _ = upd.Parameters.AddWithValue(customerId);
            object? res = await upd.ExecuteScalarAsync(ct);
            if (res is string stored)
                return stored;
        }

        await using (var sel = new NpgsqlCommand("SELECT stripe_customer_id FROM users WHERE id = $1 AND deleted_at IS NULL", conn))
        {
            _ = sel.Parameters.AddWithValue(userId);
            object? existing = await sel.ExecuteScalarAsync(ct);
            if (existing is string str && !string.IsNullOrEmpty(str))
                return str;
        }

        throw new StoreException(StoreErrorKind.NotFound, "User not found.");
    }

    public async Task<bool> ApplyStripeWebhookEventAsync(string eventId, string eventType, Func<IStripeTransaction, Task> action, CancellationToken ct = default)
    {
        await using var conn = await this.dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        await using var ins = new NpgsqlCommand("""
            INSERT INTO stripe_events (event_id, event_type) VALUES ($1, $2)
            ON CONFLICT (event_id) DO NOTHING
            """, conn, tx);
        _ = ins.Parameters.AddWithValue(eventId);
        _ = ins.Parameters.AddWithValue(eventType);
        int rows = await ins.ExecuteNonQueryAsync(ct);
        if (rows == 0)
        {
            await tx.CommitAsync(ct);
            return true;
        }

        var stx = new PgStripeTransaction(conn, tx);
        await action(stx);
        await tx.CommitAsync(ct);
        return false;
    }

    public async Task<SyncMetaRecord> GetSyncMetaAsync(Guid userId, CancellationToken ct = default)
    {
        await using var conn = await this.dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);

        long snapSeq = 0;
        short keyVersion = 0;
        int snapBytes = 0;
        await using (var cmd = new NpgsqlCommand("SELECT seq, key_version, size_bytes FROM sync_snapshots WHERE user_id = $1", conn, tx))
        {
            _ = cmd.Parameters.AddWithValue(userId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct))
            {
                snapSeq = r.GetInt64(0);
                keyVersion = r.GetInt16(1);
                snapBytes = r.GetInt32(2);
            }
        }

        long maxDeltaSeq;
        await using (var cmd = new NpgsqlCommand("SELECT COALESCE(MAX(seq), 0) FROM sync_deltas WHERE user_id = $1", conn, tx))
        {
            _ = cmd.Parameters.AddWithValue(userId);
            maxDeltaSeq = Convert.ToInt64(await cmd.ExecuteScalarAsync(ct) ?? 0L, CultureInfo.InvariantCulture);
        }

        long latestSeq = Math.Max(snapSeq, maxDeltaSeq);
        if (keyVersion == 0 && maxDeltaSeq > 0)
        {
            await using var cmd = new NpgsqlCommand(
                "SELECT key_version FROM sync_deltas WHERE user_id = $1 ORDER BY seq DESC LIMIT 1", conn, tx);
            _ = cmd.Parameters.AddWithValue(userId);
            object? kv = await cmd.ExecuteScalarAsync(ct);
            if (kv is not null and not DBNull)
                keyVersion = Convert.ToInt16(kv, CultureInfo.InvariantCulture);
        }

        await tx.CommitAsync(ct);
        return new SyncMetaRecord(latestSeq, keyVersion, snapBytes);
    }

    public async Task<SyncStateRecord> GetSyncStateAsync(Guid userId, long sinceSeq, bool includeSnapshot, CancellationToken ct = default)
    {
        await using var conn = await this.dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);

        var snap = await LoadSnapshotAsync(conn, tx, userId, ct);
        long maxDeltaSeq;
        await using (var cmd = new NpgsqlCommand("SELECT COALESCE(MAX(seq), 0) FROM sync_deltas WHERE user_id = $1", conn, tx))
        {
            _ = cmd.Parameters.AddWithValue(userId);
            maxDeltaSeq = Convert.ToInt64(await cmd.ExecuteScalarAsync(ct) ?? 0L, CultureInfo.InvariantCulture);
        }

        long latestSeq = Math.Max(snap?.Seq ?? 0, maxDeltaSeq);
        bool needSnap = snap is not null && (sinceSeq == 0 || includeSnapshot || snap.Seq > sinceSeq);
        long deltaFloor = needSnap ? Math.Max(sinceSeq, snap!.Seq) : sinceSeq;
        var deltas = await LoadDeltasAfterAsync(conn, tx, userId, deltaFloor, ct);
        short keyVersion = snap?.KeyVersion ?? (deltas.Count > 0 ? deltas[^1].KeyVersion : (short)0);

        await tx.CommitAsync(ct);
        return new SyncStateRecord(latestSeq, keyVersion, snap?.KdfSalt ?? [], needSnap ? snap : null, deltas);
    }

    public async Task<SyncPushResult> PushSyncAsync(SyncPushInput input, int compactionThreshold, CancellationToken ct = default)
    {
        await using var conn = await this.dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        await using (var lockCmd = new NpgsqlCommand("SELECT id FROM users WHERE id = $1 AND deleted_at IS NULL FOR UPDATE", conn, tx))
        {
            _ = lockCmd.Parameters.AddWithValue(input.UserId);
            object? idObj = await lockCmd.ExecuteScalarAsync(ct);
            if (idObj is null or DBNull)
                throw new StoreException(StoreErrorKind.NotFound, "User not found.");
        }

        var snap = await LoadSnapshotAsync(conn, tx, input.UserId, ct);
        long maxDeltaSeq;
        await using (var cmd = new NpgsqlCommand("SELECT COALESCE(MAX(seq), 0) FROM sync_deltas WHERE user_id = $1", conn, tx))
        {
            _ = cmd.Parameters.AddWithValue(input.UserId);
            maxDeltaSeq = Convert.ToInt64(await cmd.ExecuteScalarAsync(ct) ?? 0L, CultureInfo.InvariantCulture);
        }

        long latestSeq = Math.Max(snap?.Seq ?? 0, maxDeltaSeq);
        if (input.BaseSeq != latestSeq)
        {
            var missed = await LoadDeltasAfterAsync(conn, tx, input.UserId, input.BaseSeq, ct);
            short kv = snap?.KeyVersion ?? (missed.Count > 0 ? missed[^1].KeyVersion : (short)0);
            var missedSnap = snap is not null && snap.Seq > input.BaseSeq ? snap : null;
            return new SyncPushResult(true, 0, false, latestSeq, kv, snap?.KdfSalt ?? [], missedSnap, missed);
        }

        long newSeq;
        bool needsCompaction = false;

        if (input.Kind == "snapshot")
        {
            await using (var seqCmd = new NpgsqlCommand("SELECT nextval(pg_get_serial_sequence('sync_deltas', 'seq'))", conn, tx))
            {
                newSeq = Convert.ToInt64(await seqCmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
            }

            await using (var up = new NpgsqlCommand("""
                INSERT INTO sync_snapshots (user_id, seq, schema_version, key_version, kdf_salt, alg, nonce, ciphertext, size_bytes, updated_at)
                VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, now())
                ON CONFLICT (user_id) DO UPDATE SET
                    seq = EXCLUDED.seq, schema_version = EXCLUDED.schema_version,
                    key_version = EXCLUDED.key_version, kdf_salt = EXCLUDED.kdf_salt,
                    alg = EXCLUDED.alg, nonce = EXCLUDED.nonce, ciphertext = EXCLUDED.ciphertext,
                    size_bytes = EXCLUDED.size_bytes, updated_at = now()
                """, conn, tx))
            {
                _ = up.Parameters.AddWithValue(input.UserId);
                _ = up.Parameters.AddWithValue(newSeq);
                _ = up.Parameters.AddWithValue(input.SchemaVersion);
                _ = up.Parameters.AddWithValue(input.KeyVersion);
                _ = up.Parameters.AddWithValue(input.KdfSalt);
                _ = up.Parameters.AddWithValue(input.Alg);
                _ = up.Parameters.AddWithValue(input.Nonce);
                _ = up.Parameters.AddWithValue(input.Ciphertext);
                _ = up.Parameters.AddWithValue(input.Ciphertext.Length);
                _ = await up.ExecuteNonQueryAsync(ct);
            }

            await using var del = new NpgsqlCommand("DELETE FROM sync_deltas WHERE user_id = $1 AND seq <= $2", conn, tx);
            _ = del.Parameters.AddWithValue(input.UserId);
            _ = del.Parameters.AddWithValue(newSeq);
            _ = await del.ExecuteNonQueryAsync(ct);
        }
        else
        {
            await using (var ins = new NpgsqlCommand("""
                INSERT INTO sync_deltas (user_id, device_id, schema_version, key_version, alg, nonce, ciphertext, size_bytes)
                VALUES ($1, $2, $3, $4, $5, $6, $7, $8)
                RETURNING seq
                """, conn, tx))
            {
                _ = ins.Parameters.AddWithValue(input.UserId);
                _ = ins.Parameters.AddWithValue(input.DeviceId);
                _ = ins.Parameters.AddWithValue(input.SchemaVersion);
                _ = ins.Parameters.AddWithValue(input.KeyVersion);
                _ = ins.Parameters.AddWithValue(input.Alg);
                _ = ins.Parameters.AddWithValue(input.Nonce);
                _ = ins.Parameters.AddWithValue(input.Ciphertext);
                _ = ins.Parameters.AddWithValue(input.Ciphertext.Length);
                newSeq = Convert.ToInt64(await ins.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
            }

            await using var cnt = new NpgsqlCommand("SELECT COUNT(*) FROM sync_deltas WHERE user_id = $1", conn, tx);
            _ = cnt.Parameters.AddWithValue(input.UserId);
            long count = Convert.ToInt64(await cnt.ExecuteScalarAsync(ct) ?? 0L, CultureInfo.InvariantCulture);
            needsCompaction = count > compactionThreshold;
        }

        await tx.CommitAsync(ct);
        return new SyncPushResult(false, newSeq, needsCompaction, newSeq, input.KeyVersion, snap?.KdfSalt ?? [], null, []);
    }

    public async Task DeleteSyncVaultAsync(Guid userId, CancellationToken ct = default)
    {
        await using var conn = await this.dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using (var cmd1 = new NpgsqlCommand("DELETE FROM sync_snapshots WHERE user_id = $1", conn, tx))
        {
            _ = cmd1.Parameters.AddWithValue(userId);
            _ = await cmd1.ExecuteNonQueryAsync(ct);
        }
        await using (var cmd2 = new NpgsqlCommand("DELETE FROM sync_deltas WHERE user_id = $1", conn, tx))
        {
            _ = cmd2.Parameters.AddWithValue(userId);
            _ = await cmd2.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    public async Task<AiUsageMonthlyRecord> GetAiUsageMonthlyAsync(Guid userId, string periodYm, CancellationToken ct = default)
    {
        await using var conn = await this.dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            SELECT requests_count, input_tokens, output_tokens, estimated_cost_microusd, updated_at
            FROM ai_usage_monthly WHERE user_id = $1 AND period_ym = $2
            """, conn);
        _ = cmd.Parameters.AddWithValue(userId);
        _ = cmd.Parameters.AddWithValue(periodYm);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return !await r.ReadAsync(ct)
            ? new AiUsageMonthlyRecord(userId, periodYm, 0, 0, 0, 0, DateTimeOffset.UtcNow)
            : new AiUsageMonthlyRecord(
            userId, periodYm, r.GetInt32(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetFieldValue<DateTimeOffset>(4));
    }

    public async Task<int> ReserveAiQuotaAsync(Guid userId, string periodYm, int limit, CancellationToken ct = default)
    {
        await using var conn = await this.dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO ai_usage_monthly (user_id, period_ym, requests_count, updated_at)
            VALUES ($1, $2, 1, now())
            ON CONFLICT (user_id, period_ym) DO UPDATE
            SET requests_count = ai_usage_monthly.requests_count + 1, updated_at = now()
            WHERE ai_usage_monthly.requests_count < $3
            RETURNING requests_count
            """, conn);
        _ = cmd.Parameters.AddWithValue(userId);
        _ = cmd.Parameters.AddWithValue(periodYm);
        _ = cmd.Parameters.AddWithValue(limit);
        object? res = await cmd.ExecuteScalarAsync(ct);
        return res is null or DBNull
            ? throw new StoreException(StoreErrorKind.QuotaExceeded, "Monthly AI quota exceeded.")
            : Convert.ToInt32(res, CultureInfo.InvariantCulture);
    }

    public async Task ReleaseAiQuotaAsync(Guid userId, string periodYm, CancellationToken ct = default)
    {
        await using var conn = await this.dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            UPDATE ai_usage_monthly
            SET requests_count = GREATEST(requests_count - 1, 0), updated_at = now()
            WHERE user_id = $1 AND period_ym = $2
            """, conn);
        _ = cmd.Parameters.AddWithValue(userId);
        _ = cmd.Parameters.AddWithValue(periodYm);
        _ = await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task RecordAiUsageTokensAsync(Guid userId, string periodYm, long inputTokens, long outputTokens, long costMicroUsd, CancellationToken ct = default)
    {
        await using var conn = await this.dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            UPDATE ai_usage_monthly
            SET input_tokens = input_tokens + $3,
                output_tokens = output_tokens + $4,
                estimated_cost_microusd = estimated_cost_microusd + $5,
                updated_at = now()
            WHERE user_id = $1 AND period_ym = $2
            """, conn);
        _ = cmd.Parameters.AddWithValue(userId);
        _ = cmd.Parameters.AddWithValue(periodYm);
        _ = cmd.Parameters.AddWithValue(inputTokens);
        _ = cmd.Parameters.AddWithValue(outputTokens);
        _ = cmd.Parameters.AddWithValue(costMicroUsd);
        _ = await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<AiVerdict?> GetCachedAiVerdictAsync(Guid userId, string fingerprint, DateTimeOffset now, CancellationToken ct = default)
    {
        await using var conn = await this.dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(
            "SELECT verdict_json::text FROM ai_verdict_cache WHERE user_id = $1 AND message_fingerprint = $2 AND expires_at > $3", conn);
        _ = cmd.Parameters.AddWithValue(userId);
        _ = cmd.Parameters.AddWithValue(fingerprint);
        _ = cmd.Parameters.AddWithValue(now.UtcDateTime);
        object? raw = await cmd.ExecuteScalarAsync(ct);
        return raw is not string json ? null : JsonSerializer.Deserialize<AiVerdict>(json);
    }

    public async Task PutCachedAiVerdictAsync(Guid userId, string fingerprint, AiVerdict verdict, DateTimeOffset expiresAt, CancellationToken ct = default)
    {
        string json = JsonSerializer.Serialize(verdict);
        await using var conn = await this.dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO ai_verdict_cache (user_id, message_fingerprint, verdict_json, expires_at)
            VALUES ($1, $2, $3::jsonb, $4)
            ON CONFLICT (user_id, message_fingerprint) DO UPDATE
            SET verdict_json = EXCLUDED.verdict_json, expires_at = EXCLUDED.expires_at
            """, conn);
        _ = cmd.Parameters.AddWithValue(userId);
        _ = cmd.Parameters.AddWithValue(fingerprint);
        _ = cmd.Parameters.AddWithValue(json);
        _ = cmd.Parameters.AddWithValue(expiresAt.UtcDateTime);
        _ = await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<PackRecord>> ListPacksAsync(string? query, string? tag, Guid? viewerUserId, CancellationToken ct = default)
    {
        await using var conn = await this.dataSource.OpenConnectionAsync(ct);
        string sql = """
            SELECT id, slug, owner_user_id, name, description, version, visibility, tags,
                   spec_yaml, capabilities_json::text, sha256, downloads, created_at, updated_at
            FROM packs
            WHERE (visibility = 'public' OR ($1::uuid IS NOT NULL AND owner_user_id = $1::uuid))
              AND ($2::text = '' OR name ILIKE '%' || $2 || '%' OR description ILIKE '%' || $2 || '%' OR slug ILIKE '%' || $2 || '%')
              AND ($3::text = '' OR $3 = ANY(tags))
            ORDER BY updated_at DESC
            LIMIT 100
            """;
        await using var cmd = new NpgsqlCommand(sql, conn);
        _ = cmd.Parameters.Add(new NpgsqlParameter { Value = (object?)viewerUserId ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
        _ = cmd.Parameters.AddWithValue(query?.Trim() ?? string.Empty);
        _ = cmd.Parameters.AddWithValue(tag?.Trim() ?? string.Empty);

        var list = new List<PackRecord>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            list.Add(ReadPack(r));
        return list;
    }

    public async Task<PackRecord?> GetPackBySlugAsync(string slug, Guid? viewerUserId, bool incrementDownloads, CancellationToken ct = default)
    {
        await using var conn = await this.dataSource.OpenConnectionAsync(ct);
        string sql = incrementDownloads
            ? """
              UPDATE packs SET downloads = downloads + 1
              WHERE slug = $1 AND (visibility = 'public' OR ($2::uuid IS NOT NULL AND owner_user_id = $2::uuid))
              RETURNING id, slug, owner_user_id, name, description, version, visibility, tags,
                        spec_yaml, capabilities_json::text, sha256, downloads, created_at, updated_at
              """
            : """
              SELECT id, slug, owner_user_id, name, description, version, visibility, tags,
                     spec_yaml, capabilities_json::text, sha256, downloads, created_at, updated_at
              FROM packs
              WHERE slug = $1 AND (visibility = 'public' OR ($2::uuid IS NOT NULL AND owner_user_id = $2::uuid))
              """;
        await using var cmd = new NpgsqlCommand(sql, conn);
        _ = cmd.Parameters.AddWithValue(slug);
        _ = cmd.Parameters.Add(new NpgsqlParameter { Value = (object?)viewerUserId ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? ReadPack(r) : null;
    }

    public async Task<(PackRecord Pack, bool Created)> UpsertPackAsync(
        Guid ownerUserId,
        string slug,
        string name,
        string description,
        string version,
        string visibility,
        IReadOnlyList<string> tags,
        string specYaml,
        CapabilityManifest capabilities,
        string sha256,
        DateTimeOffset now,
        CancellationToken ct = default)
    {
        string capJson = JsonSerializer.Serialize(capabilities);
        await using var conn = await this.dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        Guid? existingOwner = null;
        await using (var chk = new NpgsqlCommand("SELECT owner_user_id FROM packs WHERE slug = $1 FOR UPDATE", conn, tx))
        {
            _ = chk.Parameters.AddWithValue(slug);
            object? obj = await chk.ExecuteScalarAsync(ct);
            if (obj is Guid g)
                existingOwner = g;
        }

        if (existingOwner is { } eo && eo != ownerUserId)
            throw new StoreException(StoreErrorKind.Forbidden, $"Pack slug '{slug}' is owned by another user.");

        bool created = existingOwner is null;
        PackRecord pack;
        await using (var up = new NpgsqlCommand("""
            INSERT INTO packs (slug, owner_user_id, name, description, version, visibility, tags, spec_yaml, capabilities_json, sha256, created_at, updated_at)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9::jsonb, $10, $11, $11)
            ON CONFLICT (slug) DO UPDATE SET
                name = EXCLUDED.name, description = EXCLUDED.description, version = EXCLUDED.version,
                visibility = EXCLUDED.visibility, tags = EXCLUDED.tags, spec_yaml = EXCLUDED.spec_yaml,
                capabilities_json = EXCLUDED.capabilities_json, sha256 = EXCLUDED.sha256, updated_at = EXCLUDED.updated_at
            RETURNING id, slug, owner_user_id, name, description, version, visibility, tags,
                      spec_yaml, capabilities_json::text, sha256, downloads, created_at, updated_at
            """, conn, tx))
        {
            _ = up.Parameters.AddWithValue(slug);
            _ = up.Parameters.AddWithValue(ownerUserId);
            _ = up.Parameters.AddWithValue(name);
            _ = up.Parameters.AddWithValue(description);
            _ = up.Parameters.AddWithValue(version);
            _ = up.Parameters.AddWithValue(visibility);
            _ = up.Parameters.AddWithValue(tags.ToArray());
            _ = up.Parameters.AddWithValue(specYaml);
            _ = up.Parameters.AddWithValue(capJson);
            _ = up.Parameters.AddWithValue(sha256);
            _ = up.Parameters.AddWithValue(now.UtcDateTime);
            await using var r = await up.ExecuteReaderAsync(ct);
            _ = await r.ReadAsync(ct);
            pack = ReadPack(r);
        }

        await tx.CommitAsync(ct);
        return (pack, created);
    }

    public async Task DeletePackAsync(string slug, Guid requesterUserId, CancellationToken ct = default)
    {
        await using var conn = await this.dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        Guid? owner = null;
        await using (var chk = new NpgsqlCommand("SELECT owner_user_id FROM packs WHERE slug = $1 FOR UPDATE", conn, tx))
        {
            _ = chk.Parameters.AddWithValue(slug);
            object? obj = await chk.ExecuteScalarAsync(ct);
            if (obj is Guid g)
                owner = g;
        }
        if (owner is null)
            throw new StoreException(StoreErrorKind.NotFound, "Pack not found.");
        if (owner != requesterUserId)
            throw new StoreException(StoreErrorKind.Forbidden, "Only the pack owner can delete this pack.");

        await using (var del = new NpgsqlCommand("DELETE FROM packs WHERE slug = $1", conn, tx))
        {
            _ = del.Parameters.AddWithValue(slug);
            _ = await del.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    public async Task<(long ChallengesDeleted, long CacheDeleted)> PurgeExpiredChallengesAndCacheAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        await using var conn = await this.dataSource.OpenConnectionAsync(ct);
        long cDel, vDel;
        await using (var cmd1 = new NpgsqlCommand("DELETE FROM auth_challenges WHERE expires_at < $1 - interval '1 day'", conn))
        {
            _ = cmd1.Parameters.AddWithValue(now.UtcDateTime);
            cDel = await cmd1.ExecuteNonQueryAsync(ct);
        }
        await using (var cmd2 = new NpgsqlCommand("DELETE FROM ai_verdict_cache WHERE expires_at < $1", conn))
        {
            _ = cmd2.Parameters.AddWithValue(now.UtcDateTime);
            vDel = await cmd2.ExecuteNonQueryAsync(ct);
        }
        return (cDel, vDel);
    }

    public async Task<long> PurgeOldStripeEventsAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        await using var conn = await this.dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("DELETE FROM stripe_events WHERE processed_at < $1 - interval '90 days'", conn);
        _ = cmd.Parameters.AddWithValue(now.UtcDateTime);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    static async Task<AuthChallengeRecord?> ReadChallengeAsync(NpgsqlCommand cmd, CancellationToken ct)
    {
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return !await r.ReadAsync(ct)
            ? null
            : new AuthChallengeRecord(
            r.GetGuid(0), r.GetString(1), (byte[])r.GetValue(2), (byte[])r.GetValue(3),
            r.GetInt16(4), r.GetFieldValue<DateTimeOffset>(5),
            r.IsDBNull(6) ? null : r.GetFieldValue<DateTimeOffset>(6),
            r.GetFieldValue<DateTimeOffset>(7));
    }

    static UserRecord ReadUser(NpgsqlDataReader r) => new(
        r.GetGuid(0), r.GetString(1),
        r.IsDBNull(2) ? null : r.GetString(2),
        r.GetFieldValue<DateTimeOffset>(3),
        r.IsDBNull(4) ? null : r.GetFieldValue<DateTimeOffset>(4));

    static RefreshTokenRecord ReadRefreshToken(NpgsqlDataReader r) => new(
        r.GetGuid(0), r.GetGuid(1), r.GetGuid(2), r.GetGuid(3), r.GetString(4),
        (byte[])r.GetValue(5), r.GetFieldValue<DateTimeOffset>(6),
        r.IsDBNull(7) ? null : r.GetFieldValue<DateTimeOffset>(7),
        r.IsDBNull(8) ? null : r.GetGuid(8),
        r.GetFieldValue<DateTimeOffset>(9),
        r.GetFieldValue<DateTimeOffset>(10));

    static PackRecord ReadPack(NpgsqlDataReader r)
    {
        string[] tags = r.IsDBNull(7) ? [] : (string[])r.GetValue(7);
        var cap = JsonSerializer.Deserialize<CapabilityManifest>(r.GetString(9))
            ?? new CapabilityManifest([], [], [], 0, false, true);
        return new PackRecord(
            r.GetGuid(0), r.GetString(1), r.GetGuid(2), r.GetString(3), r.GetString(4),
            r.GetString(5), r.GetString(6), tags, r.GetString(8), cap, r.GetString(10),
            r.GetInt32(11), r.GetFieldValue<DateTimeOffset>(12), r.GetFieldValue<DateTimeOffset>(13));
    }

    static async Task<SubscriptionRecord> GetSubscriptionAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, Guid userId, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT stripe_subscription_id, stripe_price_id, plan_tier, status,
                   current_period_start, current_period_end, cancel_at_period_end, grace_until, updated_at
            FROM subscriptions WHERE user_id = $1
            """, conn, tx);
        _ = cmd.Parameters.AddWithValue(userId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return !await r.ReadAsync(ct)
            ? new SubscriptionRecord(userId, null, null, "free", "inactive", null, null, false, null, DateTimeOffset.MinValue)
            : new SubscriptionRecord(
            userId,
            r.IsDBNull(0) ? null : r.GetString(0),
            r.IsDBNull(1) ? null : r.GetString(1),
            r.GetString(2),
            r.GetString(3),
            r.IsDBNull(4) ? null : r.GetFieldValue<DateTimeOffset>(4),
            r.IsDBNull(5) ? null : r.GetFieldValue<DateTimeOffset>(5),
            r.GetBoolean(6),
            r.IsDBNull(7) ? null : r.GetFieldValue<DateTimeOffset>(7),
            r.GetFieldValue<DateTimeOffset>(8));
    }

    static async Task<SyncSnapshotRecord?> LoadSnapshotAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid userId, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT user_id, seq, schema_version, key_version, kdf_salt, alg, nonce, ciphertext, size_bytes, updated_at
            FROM sync_snapshots WHERE user_id = $1
            """, conn, tx);
        _ = cmd.Parameters.AddWithValue(userId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return !await r.ReadAsync(ct)
            ? null
            : new SyncSnapshotRecord(
            r.GetGuid(0), r.GetInt64(1), r.GetInt16(2), r.GetInt16(3),
            (byte[])r.GetValue(4), r.GetString(5), (byte[])r.GetValue(6),
            (byte[])r.GetValue(7), r.GetInt32(8), r.GetFieldValue<DateTimeOffset>(9));
    }

    static async Task<List<SyncDeltaRecord>> LoadDeltasAfterAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid userId, long afterSeq, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT seq, user_id, device_id, schema_version, key_version, alg, nonce, ciphertext, size_bytes, created_at
            FROM sync_deltas WHERE user_id = $1 AND seq > $2 ORDER BY seq ASC
            """, conn, tx);
        _ = cmd.Parameters.AddWithValue(userId);
        _ = cmd.Parameters.AddWithValue(afterSeq);
        var list = new List<SyncDeltaRecord>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new SyncDeltaRecord(
                r.GetInt64(0), r.GetGuid(1), r.GetGuid(2), r.GetInt16(3), r.GetInt16(4),
                r.GetString(5), (byte[])r.GetValue(6), (byte[])r.GetValue(7), r.GetInt32(8),
                r.GetFieldValue<DateTimeOffset>(9)));
        }
        return list;
    }

    sealed class PgStripeTransaction(NpgsqlConnection conn, NpgsqlTransaction tx) : IStripeTransaction
    {
        readonly NpgsqlConnection conn = conn;
        readonly NpgsqlTransaction tx = tx;

        public async Task<Guid?> FindUserIdByCustomerAsync(string customerId, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(customerId)) return null;
            await using var cmd = new NpgsqlCommand("SELECT id FROM users WHERE stripe_customer_id = $1 AND deleted_at IS NULL", this.conn, this.tx);
            _ = cmd.Parameters.AddWithValue(customerId);
            object? obj = await cmd.ExecuteScalarAsync(ct);
            return obj is Guid g ? g : null;
        }

        public async Task<Guid?> FindUserIdBySubscriptionAsync(string subscriptionId, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(subscriptionId)) return null;
            await using var cmd = new NpgsqlCommand("SELECT user_id FROM subscriptions WHERE stripe_subscription_id = $1", this.conn, this.tx);
            _ = cmd.Parameters.AddWithValue(subscriptionId);
            object? obj = await cmd.ExecuteScalarAsync(ct);
            return obj is Guid g ? g : null;
        }

        public async Task LinkCustomerToUserAsync(Guid userId, string customerId, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(customerId)) return;
            await using var cmd = new NpgsqlCommand(
                "UPDATE users SET stripe_customer_id = COALESCE(stripe_customer_id, $2) WHERE id = $1 AND deleted_at IS NULL", this.conn, this.tx);
            _ = cmd.Parameters.AddWithValue(userId);
            _ = cmd.Parameters.AddWithValue(customerId);
            _ = await cmd.ExecuteNonQueryAsync(ct);
        }

        public async Task ActivateCheckoutSubscriptionAsync(Guid userId, string? subscriptionId, string planTier, string? priceId, DateTimeOffset now, CancellationToken ct = default)
        {
            string tier = string.IsNullOrEmpty(planTier) ? "pro_monthly" : planTier;
            await using var cmd = new NpgsqlCommand("""
                INSERT INTO subscriptions (user_id, stripe_subscription_id, stripe_price_id, plan_tier, status, grace_until, updated_at)
                VALUES ($1, NULLIF($2::text, ''), NULLIF($3::text, ''), $4::text, 'active', NULL, $5::timestamptz)
                ON CONFLICT (user_id) DO UPDATE SET
                    stripe_subscription_id = COALESCE(NULLIF($2::text, ''), subscriptions.stripe_subscription_id),
                    stripe_price_id = COALESCE(NULLIF($3::text, ''), subscriptions.stripe_price_id),
                    plan_tier = CASE WHEN subscriptions.plan_tier = 'free' OR subscriptions.plan_tier = '' THEN $4::text ELSE subscriptions.plan_tier END,
                    status = 'active', grace_until = NULL, updated_at = $5::timestamptz
                """, this.conn, this.tx);
            _ = cmd.Parameters.AddWithValue(userId);
            _ = cmd.Parameters.AddWithValue(subscriptionId ?? string.Empty);
            _ = cmd.Parameters.AddWithValue(priceId ?? string.Empty);
            _ = cmd.Parameters.AddWithValue(tier);
            _ = cmd.Parameters.AddWithValue(now.UtcDateTime);
            _ = await cmd.ExecuteNonQueryAsync(ct);
        }

        public async Task UpsertSubscriptionAsync(SubscriptionRecord s, CancellationToken ct = default)
        {
            await using var cmd = new NpgsqlCommand("""
                INSERT INTO subscriptions (
                    user_id, stripe_subscription_id, stripe_price_id, plan_tier, status,
                    current_period_start, current_period_end, cancel_at_period_end, grace_until, updated_at
                ) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10)
                ON CONFLICT (user_id) DO UPDATE SET
                    stripe_subscription_id = COALESCE(EXCLUDED.stripe_subscription_id, subscriptions.stripe_subscription_id),
                    stripe_price_id = COALESCE(EXCLUDED.stripe_price_id, subscriptions.stripe_price_id),
                    plan_tier = EXCLUDED.plan_tier,
                    status = EXCLUDED.status,
                    current_period_start = COALESCE(EXCLUDED.current_period_start, subscriptions.current_period_start),
                    current_period_end = COALESCE(EXCLUDED.current_period_end, subscriptions.current_period_end),
                    cancel_at_period_end = EXCLUDED.cancel_at_period_end,
                    grace_until = CASE
                        WHEN EXCLUDED.status IN ('active', 'trialing', 'canceled') THEN NULL
                        WHEN EXCLUDED.status = 'past_due' THEN COALESCE(subscriptions.grace_until, EXCLUDED.grace_until)
                        ELSE EXCLUDED.grace_until
                    END,
                    updated_at = EXCLUDED.updated_at
                """, this.conn, this.tx);
            _ = cmd.Parameters.AddWithValue(s.UserId);
            _ = cmd.Parameters.AddWithValue((object?)s.StripeSubscriptionId ?? DBNull.Value);
            _ = cmd.Parameters.AddWithValue((object?)s.StripePriceId ?? DBNull.Value);
            _ = cmd.Parameters.AddWithValue(s.PlanTier);
            _ = cmd.Parameters.AddWithValue(s.Status);
            _ = cmd.Parameters.AddWithValue((object?)s.CurrentPeriodStart?.UtcDateTime ?? DBNull.Value);
            _ = cmd.Parameters.AddWithValue((object?)s.CurrentPeriodEnd?.UtcDateTime ?? DBNull.Value);
            _ = cmd.Parameters.AddWithValue(s.CancelAtPeriodEnd);
            _ = cmd.Parameters.AddWithValue((object?)s.GraceUntil?.UtcDateTime ?? DBNull.Value);
            _ = cmd.Parameters.AddWithValue(s.UpdatedAt.UtcDateTime);
            _ = await cmd.ExecuteNonQueryAsync(ct);
        }

        public async Task MarkInvoicePaidAsync(Guid userId, string? subscriptionId, DateTimeOffset? periodStart, DateTimeOffset? periodEnd, DateTimeOffset now, CancellationToken ct = default)
        {
            await using var cmd = new NpgsqlCommand("""
                INSERT INTO subscriptions (user_id, stripe_subscription_id, plan_tier, status, current_period_start, current_period_end, grace_until, updated_at)
                VALUES ($1, NULLIF($2::text, ''), 'pro_monthly', 'active', $3, $4, NULL, $5::timestamptz)
                ON CONFLICT (user_id) DO UPDATE SET
                    stripe_subscription_id = COALESCE(NULLIF($2::text, ''), subscriptions.stripe_subscription_id),
                    status = 'active',
                    current_period_start = COALESCE($3, subscriptions.current_period_start),
                    current_period_end = COALESCE($4, subscriptions.current_period_end),
                    grace_until = NULL, updated_at = $5::timestamptz
                """, this.conn, this.tx);
            _ = cmd.Parameters.AddWithValue(userId);
            _ = cmd.Parameters.AddWithValue(subscriptionId ?? string.Empty);
            _ = cmd.Parameters.AddWithValue((object?)periodStart?.UtcDateTime ?? DBNull.Value);
            _ = cmd.Parameters.AddWithValue((object?)periodEnd?.UtcDateTime ?? DBNull.Value);
            _ = cmd.Parameters.AddWithValue(now.UtcDateTime);
            _ = await cmd.ExecuteNonQueryAsync(ct);
        }

        public async Task MarkPaymentFailedAsync(Guid userId, string? subscriptionId, DateTimeOffset now, CancellationToken ct = default)
        {
            await using var cmd = new NpgsqlCommand("""
                INSERT INTO subscriptions (user_id, stripe_subscription_id, plan_tier, status, grace_until, updated_at)
                VALUES ($1, NULLIF($2::text, ''), 'pro_monthly', 'past_due', $3::timestamptz + interval '7 days', $3::timestamptz)
                ON CONFLICT (user_id) DO UPDATE SET
                    stripe_subscription_id = COALESCE(NULLIF($2::text, ''), subscriptions.stripe_subscription_id),
                    status = 'past_due',
                    grace_until = GREATEST(COALESCE(subscriptions.current_period_end, $3::timestamptz), $3::timestamptz) + interval '7 days',
                    updated_at = $3::timestamptz
                """, this.conn, this.tx);
            _ = cmd.Parameters.AddWithValue(userId);
            _ = cmd.Parameters.AddWithValue(subscriptionId ?? string.Empty);
            _ = cmd.Parameters.AddWithValue(now.UtcDateTime);
            _ = await cmd.ExecuteNonQueryAsync(ct);
        }

        public async Task MarkSubscriptionCanceledAsync(Guid userId, string? subscriptionId, DateTimeOffset? periodEnd, DateTimeOffset now, CancellationToken ct = default)
        {
            await using var cmd = new NpgsqlCommand("""
                INSERT INTO subscriptions (user_id, stripe_subscription_id, plan_tier, status, current_period_end, cancel_at_period_end, grace_until, updated_at)
                VALUES ($1, NULLIF($2::text, ''), 'pro_monthly', 'canceled', $3, false, NULL, $4::timestamptz)
                ON CONFLICT (user_id) DO UPDATE SET
                    stripe_subscription_id = COALESCE(NULLIF($2::text, ''), subscriptions.stripe_subscription_id),
                    status = 'canceled',
                    current_period_end = COALESCE($3, subscriptions.current_period_end),
                    cancel_at_period_end = false, grace_until = NULL, updated_at = $4::timestamptz
                """, this.conn, this.tx);
            _ = cmd.Parameters.AddWithValue(userId);
            _ = cmd.Parameters.AddWithValue(subscriptionId ?? string.Empty);
            _ = cmd.Parameters.AddWithValue((object?)periodEnd?.UtcDateTime ?? DBNull.Value);
            _ = cmd.Parameters.AddWithValue(now.UtcDateTime);
            _ = await cmd.ExecuteNonQueryAsync(ct);
        }
    }
}
