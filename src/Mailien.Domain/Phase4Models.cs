namespace Mailien.Domain;

public static class ScheduledJobKinds
{
    public const string ScheduledSend = "scheduled_send";
    public const string Snooze = "snooze";
    public const string CronDigest = "cron_digest";
}

public sealed record ScheduledJobRecord(
    Guid Id,
    Guid UserId,
    string Kind,
    string Status,
    DateTimeOffset RunAt,
    string PayloadJson,
    string? LastError,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record ServerAutomationRecord(
    Guid UserId,
    string SpecYaml,
    bool Enabled,
    DateTimeOffset UpdatedAt);

public sealed record McpTokenRecord(
    Guid Id,
    Guid UserId,
    string Name,
    byte[] TokenHash,
    IReadOnlyList<string> Scopes,
    bool AllowSend,
    bool AllowPermanentDelete,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset? RevokedAt,
    DateTimeOffset CreatedAt);

/// <summary>
/// Metadata-only audit entry for hosted MCP tool calls. Contains zero email content.
/// </summary>
public sealed record McpAuditEntry(
    long Id,
    Guid UserId,
    Guid? TokenId,
    string ToolName,
    bool Ok,
    DateTimeOffset ExecutedAt);
