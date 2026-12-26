namespace Mailien.Domain;

public sealed record EmailAddress(string Name, string Email)
{
    public string Formatted => string.IsNullOrWhiteSpace(Name)
        ? Email.Trim()
        : $"{Name.Trim()} <{Email.Trim()}>";
}

public sealed record AttachmentRecord(
    string Id,
    string Filename,
    string MimeType,
    long SizeBytes,
    bool IsInline = false);

public sealed record MessageRecord(
    string Id,
    string AccountId,
    string ThreadId,
    EmailAddress From,
    IReadOnlyList<EmailAddress> To,
    IReadOnlyList<EmailAddress> Cc,
    string Subject,
    string Snippet,
    string BodyText,
    DateTimeOffset Date,
    bool IsRead,
    bool IsStarred,
    bool HasListUnsubscribe,
    string AuthResults,
    IReadOnlyList<string> Labels,
    IReadOnlyList<AttachmentRecord> Attachments,
    IReadOnlyList<string> LinkHosts,
    int LocalScamScore = 0,
    string? BodyHtml = null);

public sealed record ThreadRecord(
    string Id,
    string AccountId,
    string Subject,
    string Snippet,
    int MessageCount,
    int UnreadCount,
    bool IsStarred,
    bool HasAttachments,
    DateTimeOffset LastMessageAt,
    IReadOnlyList<string> Labels);

public sealed record CalendarEventRecord(
    string Id,
    string CalendarId,
    string Title,
    DateTimeOffset Start,
    DateTimeOffset End,
    IReadOnlyList<string> AttendeeEmails,
    bool IsAllDay = false,
    string? Location = null,
    string? Description = null,
    string? RRule = null);

public sealed record ContactRecord(
    string Id,
    string DisplayName,
    IReadOnlyList<string> Emails,
    IReadOnlyList<string> Groups);

public sealed record DomainIntelRecord(
    string Domain,
    int AgeDays,
    string Registrar,
    bool HasMxRecord,
    bool HasWebRecord,
    string EspHint);

public sealed record AnnotationRecord(
    string EntityType,
    string EntityId,
    string Namespace,
    string JsonPayload,
    DateTimeOffset UpdatedAt);
