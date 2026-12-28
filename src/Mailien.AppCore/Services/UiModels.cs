using Mailien.Domain;
using Mailien.Specs;

namespace Mailien.UI.Services;

public sealed record UiScopeItem(
    string Id,
    string Group,
    string Label,
    string Query,
    int UnreadCount = 0,
    string? Icon = null);

public sealed record UiThreadSummary(
    string Id,
    string AccountId,
    string Subject,
    string Snippet,
    string SenderName,
    string SenderEmail,
    DateTimeOffset LastMessageAt,
    int MessageCount,
    int UnreadCount,
    bool IsStarred,
    bool HasAttachments,
    bool HasListUnsubscribe,
    bool SenderInContacts,
    int LocalScamScore,
    IReadOnlyList<string> Labels,
    IReadOnlyList<string> Chips);

public sealed record UiMessageView(
    string Id,
    string ThreadId,
    EmailAddress From,
    IReadOnlyList<EmailAddress> To,
    IReadOnlyList<EmailAddress> Cc,
    string Subject,
    string BodyText,
    string SanitizedHtml,
    DateTimeOffset Date,
    bool IsRead,
    bool IsStarred,
    bool HasListUnsubscribe,
    string AuthResults,
    bool HasBlockedRemoteImages,
    IReadOnlyList<string> BlockedImageUrls,
    IReadOnlyList<AttachmentRecord> Attachments,
    IReadOnlyList<string> Labels,
    int LocalScamScore,
    bool HasHtmlBody = false,
    string? RichHtmlDocument = null,
    string? AccountId = null);

public sealed record UiLensCardView(
    string LensId,
    string Namespace,
    string ThreadId,
    string MessageId,
    string Title,
    string? Subtitle,
    string? Badge,
    string Severity,
    IReadOnlyDictionary<string, string> Fields,
    IReadOnlyList<CardActionSpec> Actions,
    LensSpec? SourceLens = null);

public sealed record UiCalendarInfo(
    string Id,
    string AccountId,
    string AccountEmail,
    string Name,
    string Color,
    bool IsDefault = false,
    bool IsReadOnly = false,
    bool IsVisible = true);

public sealed record UiCalendarEventView(
    string Id,
    string CalendarId,
    string CalendarName,
    string Title,
    DateTimeOffset Start,
    DateTimeOffset End,
    bool IsAllDay,
    IReadOnlyList<string> AttendeeEmails,
    string? Location = null,
    bool IsDuplicate = false,
    string? Description = null,
    string? CalendarColor = null,
    bool IsRecurring = false,
    bool IsReadOnly = false,
    string? RRule = null,
    string? SourceEventId = null);

public sealed record UiContactView(
    string Id,
    string DisplayName,
    IReadOnlyList<string> Emails,
    IReadOnlyList<string> Groups,
    string? Organization = null,
    string? Notes = null);

public sealed record UiDossierView(
    string Email,
    string DisplayName,
    ContactRecord? Contact,
    DomainIntelRecord? DomainIntel,
    IReadOnlyList<UiThreadSummary> RecentThreads,
    IReadOnlyList<UiCalendarEventView> UpcomingMeetings,
    int? LatestScamScore);

public sealed record UiAnnotationRow(
    string EntityId,
    string ThreadId,
    string Namespace,
    DateTimeOffset UpdatedAt,
    IReadOnlyDictionary<string, string> Fields);

public sealed record UiScamAlertView(
    string MessageId,
    string ThreadId,
    string Subject,
    string SenderName,
    string SenderEmail,
    int LocalScore,
    int DomainAgeDays,
    IReadOnlyList<string> Flags,
    string? AiVerdict,
    double? AiConfidence,
    string? AiSummary,
    string? UserVerdict,
    bool IsTrusted,
    DateTimeOffset CheckedAt);

public sealed record UiSendIdentity(
    string Key,
    string AccountId,
    string? IdentityId,
    string DisplayName,
    string Email,
    string Provider,
    string SignatureHtml = "",
    string? ReplyTo = null,
    bool IsDefault = false)
{
    public string Formatted => string.IsNullOrWhiteSpace(DisplayName)
        ? Email.Trim()
        : $"{DisplayName.Trim()} <{Email.Trim()}>";
}

public sealed record UiComposeAttachment(
    string Filename,
    string MimeType,
    byte[] Content,
    bool IsInline = false,
    string? ContentId = null,
    string? LocalPath = null)
{
    public long SizeBytes => Content?.LongLength ?? 0L;
}

public sealed record UiDraftSummary(
    string Id,
    string AccountId,
    string? IdentityId,
    string To,
    string Subject,
    string Snippet,
    DateTimeOffset UpdatedAt,
    int AttachmentCount = 0);

public sealed record UiComposeRequest(
    string Kind = "new",
    string? AccountId = null,
    string? IdentityId = null,
    string? FromEmail = null,
    string? To = null,
    string? Cc = null,
    string? Bcc = null,
    string? ReplyTo = null,
    string? Subject = null,
    string? BodyText = null,
    string? BodyHtml = null,
    string? ReplyToThreadId = null,
    string? ReplyToMessageId = null,
    string? References = null,
    string? DraftId = null);

public sealed record UiComposeDraft(
    string To,
    string Cc,
    string Bcc,
    string Subject,
    string BodyText,
    string? ReplyToThreadId = null,
    string? ReplyToMessageId = null,
    string Mode = "inline",
    string? Template = null,
    string? AccountId = null,
    string? IdentityId = null,
    string? FromEmail = null,
    string? FromName = null,
    string? ReplyTo = null,
    string? BodyHtml = null,
    string? References = null,
    IReadOnlyList<UiComposeAttachment>? Attachments = null,
    string? DraftId = null);

public sealed record UiMailboxActionResult(
    bool Ok,
    string Message,
    string? ClipboardText = null);

public sealed record StarterPackInfo(
    string Slug,
    string Name,
    string Description,
    string Version,
    IReadOnlyList<string> Tags,
    string SpecYaml,
    bool IsCustom = false);

public sealed record SpecHistoryEntry(
    int Index,
    string SpecYaml,
    string Sha256,
    string Source,
    string Summary,
    DateTimeOffset Timestamp,
    string? RevisionId = null);

public sealed record ThemePalette(
    string Mode,
    string Background,
    string BackgroundDark,
    string Surface,
    string SurfaceHover,
    string Foreground,
    string ForegroundMuted,
    string Accent,
    string Border,
    string Danger,
    string Warning,
    string Success)
{
    public static ThemePalette DefaultDark { get; } = new(
        Mode: "dark",
        Background: "#161b18",
        BackgroundDark: "#101412",
        Surface: "#1d2420",
        SurfaceHover: "#252f29",
        Foreground: "#e4ece7",
        ForegroundMuted: "#8ea398",
        Accent: "#7ab89d",
        Border: "#2b3831",
        Danger: "#d47c80",
        Warning: "#c9b36b",
        Success: "#7ab89d");

    public static ThemePalette DefaultLight { get; } = new(
        Mode: "light",
        Background: "#f7f8f6",
        BackgroundDark: "#ecefe9",
        Surface: "#ffffff",
        SurfaceHover: "#f0f3ee",
        Foreground: "#1c2420",
        ForegroundMuted: "#5e6e65",
        Accent: "#2f6f58",
        Border: "#d5ddd7",
        Danger: "#b8444a",
        Warning: "#9b7214",
        Success: "#2f6f58");

    public IReadOnlyDictionary<string, string> ToCssVariables() => new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["--bg"] = Background,
        ["--bg-dark"] = BackgroundDark,
        ["--surface"] = Surface,
        ["--surface-hover"] = SurfaceHover,
        ["--fg"] = Foreground,
        ["--fg-muted"] = ForegroundMuted,
        ["--accent"] = Accent,
        ["--border"] = Border,
        ["--danger"] = Danger,
        ["--warning"] = Warning,
        ["--success"] = Success
    };
}
