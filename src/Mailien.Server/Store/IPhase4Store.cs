using Mailien.Domain;

namespace Mailien.Server.Store;

public interface IPhase4Store
{
    // Server automations
    Task<ServerAutomationRecord?> GetServerAutomationAsync(Guid userId, CancellationToken ct = default);
    Task<ServerAutomationRecord> UpsertServerAutomationAsync(
        Guid userId,
        string specYaml,
        bool enabled,
        DateTimeOffset now,
        CancellationToken ct = default);
    Task<IReadOnlyList<ServerAutomationRecord>> ListEnabledServerAutomationsAsync(CancellationToken ct = default);

    // Scheduled jobs
    Task<ScheduledJobRecord> CreateJobAsync(
        Guid userId,
        string kind,
        DateTimeOffset runAt,
        string payloadJson,
        DateTimeOffset now,
        CancellationToken ct = default);
    Task<IReadOnlyList<ScheduledJobRecord>> ListJobsAsync(
        Guid userId,
        string? status = null,
        CancellationToken ct = default);
    Task<ScheduledJobRecord?> GetJobByIdAsync(Guid jobId, CancellationToken ct = default);
    Task DeleteJobAsync(Guid jobId, Guid requesterUserId, CancellationToken ct = default);
    Task<IReadOnlyList<ScheduledJobRecord>> ClaimDueJobsAsync(
        DateTimeOffset now,
        int maxCount,
        CancellationToken ct = default);
    Task CompleteJobAsync(Guid jobId, DateTimeOffset now, CancellationToken ct = default);
    Task FailJobAsync(Guid jobId, string error, DateTimeOffset now, CancellationToken ct = default);
    Task<bool> TryCreateCronDigestJobIfAbsentAsync(
        Guid userId,
        DateTimeOffset runAt,
        string ruleId,
        string payloadJson,
        DateTimeOffset now,
        CancellationToken ct = default);

    // Remote MCP tokens
    Task<McpTokenRecord> CreateMcpTokenAsync(
        Guid userId,
        string name,
        byte[] tokenHash,
        IReadOnlyList<string> scopes,
        bool allowSend,
        bool allowPermanentDelete,
        DateTimeOffset? expiresAt,
        DateTimeOffset now,
        CancellationToken ct = default);
    Task<McpTokenRecord?> FindActiveMcpTokenByHashAsync(
        byte[] tokenHash,
        DateTimeOffset now,
        CancellationToken ct = default);
    Task<IReadOnlyList<McpTokenRecord>> ListMcpTokensAsync(Guid userId, CancellationToken ct = default);
    Task RevokeMcpTokenAsync(
        Guid tokenId,
        Guid requesterUserId,
        DateTimeOffset now,
        CancellationToken ct = default);

    // Metadata-only MCP audit log (zero email content or arguments)
    Task<McpAuditEntry> AppendMcpAuditAsync(
        Guid userId,
        Guid? tokenId,
        string toolName,
        bool ok,
        DateTimeOffset executedAt,
        CancellationToken ct = default);
    Task<IReadOnlyList<McpAuditEntry>> ListMcpAuditAsync(
        Guid userId,
        int limit = 100,
        CancellationToken ct = default);
}
