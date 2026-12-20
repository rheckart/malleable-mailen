using System.Security.Cryptography;
using System.Text.Json;
using Mailien.Domain;

namespace Mailien.Server.Store;

public sealed class InMemoryPhase4Store : IPhase4Store
{
    private readonly Lock _lock = new();
    private readonly Dictionary<Guid, ServerAutomationRecord> _automations = [];
    private readonly Dictionary<Guid, ScheduledJobRecord> _jobs = [];
    private readonly Dictionary<Guid, McpTokenRecord> _tokens = [];
    private readonly List<McpAuditEntry> _audit = [];
    private long _nextAuditId;

    public Task<ServerAutomationRecord?> GetServerAutomationAsync(Guid userId, CancellationToken ct = default)
    {
        lock (_lock)
        {
            return Task.FromResult(_automations.GetValueOrDefault(userId));
        }
    }

    public Task<ServerAutomationRecord> UpsertServerAutomationAsync(
        Guid userId,
        string specYaml,
        bool enabled,
        DateTimeOffset now,
        CancellationToken ct = default)
    {
        lock (_lock)
        {
            var record = new ServerAutomationRecord(userId, specYaml, enabled, now);
            _automations[userId] = record;
            return Task.FromResult(record);
        }
    }

    public Task<IReadOnlyList<ServerAutomationRecord>> ListEnabledServerAutomationsAsync(CancellationToken ct = default)
    {
        lock (_lock)
        {
            IReadOnlyList<ServerAutomationRecord> list = _automations.Values
                .Where(a => a.Enabled)
                .OrderBy(a => a.UpdatedAt)
                .ToList();
            return Task.FromResult(list);
        }
    }

    public Task<ScheduledJobRecord> CreateJobAsync(
        Guid userId,
        string kind,
        DateTimeOffset runAt,
        string payloadJson,
        DateTimeOffset now,
        CancellationToken ct = default)
    {
        lock (_lock)
        {
            var record = new ScheduledJobRecord(
                Id: Guid.NewGuid(),
                UserId: userId,
                Kind: kind,
                Status: "pending",
                RunAt: runAt,
                PayloadJson: payloadJson,
                LastError: null,
                CreatedAt: now,
                UpdatedAt: now);
            _jobs[record.Id] = record;
            return Task.FromResult(record);
        }
    }

    public Task<IReadOnlyList<ScheduledJobRecord>> ListJobsAsync(
        Guid userId,
        string? status = null,
        CancellationToken ct = default)
    {
        lock (_lock)
        {
            var query = _jobs.Values.Where(j => j.UserId == userId);
            if (!string.IsNullOrWhiteSpace(status))
            {
                var normalized = status.Trim();
                query = query.Where(j => string.Equals(j.Status, normalized, StringComparison.OrdinalIgnoreCase));
            }
            IReadOnlyList<ScheduledJobRecord> list = query
                .OrderBy(j => j.RunAt)
                .ThenBy(j => j.CreatedAt)
                .ToList();
            return Task.FromResult(list);
        }
    }

    public Task<ScheduledJobRecord?> GetJobByIdAsync(Guid jobId, CancellationToken ct = default)
    {
        lock (_lock)
        {
            return Task.FromResult(_jobs.GetValueOrDefault(jobId));
        }
    }

    public Task DeleteJobAsync(Guid jobId, Guid requesterUserId, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (!_jobs.TryGetValue(jobId, out var job))
                throw new StoreException(StoreErrorKind.NotFound, "Scheduled job not found.");
            if (job.UserId != requesterUserId)
                throw new StoreException(StoreErrorKind.Forbidden, "Cannot delete another user's scheduled job.");

            _jobs.Remove(jobId);
            return Task.CompletedTask;
        }
    }

    public Task<IReadOnlyList<ScheduledJobRecord>> ClaimDueJobsAsync(
        DateTimeOffset now,
        int maxCount,
        CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (maxCount <= 0)
                return Task.FromResult<IReadOnlyList<ScheduledJobRecord>>([]);

            var due = _jobs.Values
                .Where(j => j.Status == "pending" && j.RunAt <= now)
                .OrderBy(j => j.RunAt)
                .ThenBy(j => j.CreatedAt)
                .Take(maxCount)
                .ToList();

            var claimed = new List<ScheduledJobRecord>(due.Count);
            foreach (var job in due)
            {
                var updated = job with { Status = "running", UpdatedAt = now };
                _jobs[job.Id] = updated;
                claimed.Add(updated);
            }
            return Task.FromResult<IReadOnlyList<ScheduledJobRecord>>(claimed);
        }
    }

    public Task CompleteJobAsync(Guid jobId, DateTimeOffset now, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (_jobs.TryGetValue(jobId, out var job))
                _jobs[jobId] = job with { Status = "completed", LastError = null, UpdatedAt = now };
            return Task.CompletedTask;
        }
    }

    public Task FailJobAsync(Guid jobId, string error, DateTimeOffset now, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (_jobs.TryGetValue(jobId, out var job))
            {
                var truncated = error.Length > 512 ? error[..512] : error;
                _jobs[jobId] = job with { Status = "failed", LastError = truncated, UpdatedAt = now };
            }
            return Task.CompletedTask;
        }
    }

    public Task<bool> TryCreateCronDigestJobIfAbsentAsync(
        Guid userId,
        DateTimeOffset runAt,
        string ruleId,
        string payloadJson,
        DateTimeOffset now,
        CancellationToken ct = default)
    {
        lock (_lock)
        {
            var exists = _jobs.Values.Any(j =>
                j.UserId == userId &&
                j.Kind == ScheduledJobKinds.CronDigest &&
                j.Status != "canceled" &&
                j.RunAt == runAt &&
                string.Equals(ExtractRuleId(j.PayloadJson), ruleId, StringComparison.Ordinal));

            if (exists)
                return Task.FromResult(false);

            var record = new ScheduledJobRecord(
                Id: Guid.NewGuid(),
                UserId: userId,
                Kind: ScheduledJobKinds.CronDigest,
                Status: "pending",
                RunAt: runAt,
                PayloadJson: payloadJson,
                LastError: null,
                CreatedAt: now,
                UpdatedAt: now);
            _jobs[record.Id] = record;
            return Task.FromResult(true);
        }
    }

    public Task<McpTokenRecord> CreateMcpTokenAsync(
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
        lock (_lock)
        {
            var record = new McpTokenRecord(
                Id: Guid.NewGuid(),
                UserId: userId,
                Name: name,
                TokenHash: (byte[])tokenHash.Clone(),
                Scopes: scopes.ToArray(),
                AllowSend: allowSend,
                AllowPermanentDelete: allowPermanentDelete,
                ExpiresAt: expiresAt,
                RevokedAt: null,
                CreatedAt: now);
            _tokens[record.Id] = record;
            return Task.FromResult(CloneToken(record));
        }
    }

    public Task<McpTokenRecord?> FindActiveMcpTokenByHashAsync(
        byte[] tokenHash,
        DateTimeOffset now,
        CancellationToken ct = default)
    {
        lock (_lock)
        {
            McpTokenRecord? matched = null;
            foreach (var token in _tokens.Values)
            {
                if (CryptographicOperations.FixedTimeEquals(token.TokenHash, tokenHash))
                {
                    matched = token;
                }
            }

            if (matched is null || matched.RevokedAt is not null)
                return Task.FromResult<McpTokenRecord?>(null);
            if (matched.ExpiresAt is { } exp && now >= exp)
                return Task.FromResult<McpTokenRecord?>(null);

            return Task.FromResult<McpTokenRecord?>(CloneToken(matched));
        }
    }

    public Task<IReadOnlyList<McpTokenRecord>> ListMcpTokensAsync(Guid userId, CancellationToken ct = default)
    {
        lock (_lock)
        {
            IReadOnlyList<McpTokenRecord> list = _tokens.Values
                .Where(t => t.UserId == userId)
                .OrderByDescending(t => t.CreatedAt)
                .Select(CloneToken)
                .ToList();
            return Task.FromResult(list);
        }
    }

    public Task RevokeMcpTokenAsync(
        Guid tokenId,
        Guid requesterUserId,
        DateTimeOffset now,
        CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (!_tokens.TryGetValue(tokenId, out var token))
                throw new StoreException(StoreErrorKind.NotFound, "MCP token not found.");
            if (token.UserId != requesterUserId)
                throw new StoreException(StoreErrorKind.Forbidden, "Cannot revoke another user's MCP token.");

            if (token.RevokedAt is null)
                _tokens[tokenId] = token with { RevokedAt = now };
            return Task.CompletedTask;
        }
    }

    public Task<McpAuditEntry> AppendMcpAuditAsync(
        Guid userId,
        Guid? tokenId,
        string toolName,
        bool ok,
        DateTimeOffset executedAt,
        CancellationToken ct = default)
    {
        lock (_lock)
        {
            var entry = new McpAuditEntry(
                Id: ++_nextAuditId,
                UserId: userId,
                TokenId: tokenId,
                ToolName: toolName,
                Ok: ok,
                ExecutedAt: executedAt);
            _audit.Add(entry);
            return Task.FromResult(entry);
        }
    }

    public Task<IReadOnlyList<McpAuditEntry>> ListMcpAuditAsync(
        Guid userId,
        int limit = 100,
        CancellationToken ct = default)
    {
        lock (_lock)
        {
            var take = Math.Clamp(limit, 1, 500);
            IReadOnlyList<McpAuditEntry> list = _audit
                .Where(a => a.UserId == userId)
                .OrderByDescending(a => a.ExecutedAt)
                .ThenByDescending(a => a.Id)
                .Take(take)
                .ToList();
            return Task.FromResult(list);
        }
    }

    private static McpTokenRecord CloneToken(McpTokenRecord t) =>
        t with { TokenHash = (byte[])t.TokenHash.Clone(), Scopes = t.Scopes.ToArray() };

    private static string? ExtractRuleId(string payloadJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object &&
                   doc.RootElement.TryGetProperty("rule_id", out var prop) &&
                   prop.ValueKind == JsonValueKind.String
                ? prop.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
