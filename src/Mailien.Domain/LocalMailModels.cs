using System.Text.Json.Serialization;

namespace Mailien.Domain;

public sealed record AccountRecord(
    string Id,
    string Email,
    string DisplayName,
    string Provider,
    string? ServerUrl,
    string? Username,
    bool Enabled,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? LastSyncedAt = null,
    string? LastError = null,
    bool SupportsJmap = false,
    bool SupportsCalDav = false,
    bool SupportsCardDav = false,
    string? CalDavUrl = null,
    string? CardDavUrl = null);

public sealed record IdentityRecord(
    string Id,
    string AccountId,
    string Email,
    string Name,
    string? ReplyTo,
    string Signature,
    bool IsDefault,
    bool MaySend = true);

public sealed record MailboxRecord(
    string Id,
    string AccountId,
    string Name,
    string? ParentId,
    string? Role,
    int TotalCount,
    int UnreadCount,
    uint SortOrder = 0,
    bool IsSubscribed = true);

public sealed record DraftRecord(
    string Id,
    string AccountId,
    string? IdentityId,
    string? ReplyToMessageId,
    string? ThreadId,
    IReadOnlyList<EmailAddress> To,
    IReadOnlyList<EmailAddress> Cc,
    IReadOnlyList<EmailAddress> Bcc,
    string Subject,
    string BodyText,
    string? BodyHtml,
    IReadOnlyList<AttachmentRecord> Attachments,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? ScheduledSendAt = null);

public sealed record OutboxOpRecord(
    string Id,
    string AccountId,
    string Kind,
    string PayloadJson,
    string Status,
    int Attempts,
    string? LastError,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? NextAttemptAt = null);

public sealed record ScamAssessmentRecord(
    string MessageId,
    string ThreadId,
    string AccountId,
    int LocalScore,
    IReadOnlyList<string> LocalFlags,
    AiVerdict? AiVerdict,
    string? UserVerdict,
    DateTimeOffset CheckedAt,
    DomainIntelRecord? DomainIntel = null,
    DateTimeOffset? UserVerdictAt = null);

public sealed record ScamBlockedEntry(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("value")] string Value,
    [property: JsonPropertyName("reason")] string Reason,
    [property: JsonPropertyName("created_at")] DateTimeOffset CreatedAt,
    [property: JsonIgnore] string? RemoteRuleId = null);

public sealed record ScamTrustedSender(
    [property: JsonPropertyName("sender_email")] string SenderEmail,
    [property: JsonPropertyName("created_at")] DateTimeOffset CreatedAt);

public sealed record RemoteImageAllowEntry(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("value")] string Value,
    [property: JsonPropertyName("created_at")] DateTimeOffset CreatedAt);

public sealed record ScamUserVerdictEntry(
    [property: JsonPropertyName("message_id")] string MessageId,
    [property: JsonPropertyName("thread_id")] string ThreadId,
    [property: JsonPropertyName("account_id")] string AccountId,
    [property: JsonPropertyName("user_verdict")] string UserVerdict,
    [property: JsonPropertyName("checked_at")] DateTimeOffset CheckedAt);

public sealed record ErrorLogEntry(
    long Id,
    string Scope,
    string Message,
    string? Detail,
    DateTimeOffset CreatedAt,
    string? AccountId = null,
    string Severity = "error");

public sealed record CalendarRecord(
    string Id,
    string AccountId,
    string Name,
    string? Color,
    bool IsDefault,
    bool IsReadOnly,
    bool IsVisible = true,
    string? Description = null);

public sealed record AddressBookRecord(
    string Id,
    string AccountId,
    string Name,
    bool IsDefault,
    bool IsReadOnly,
    string? Description = null);

public sealed record SpecRevisionRecord(
    string Id,
    string SpecYaml,
    string Sha256,
    string Source,
    string? Summary,
    DateTimeOffset CreatedAt,
    bool IsActive = false);

public sealed record SyncedPackRef(
    [property: JsonPropertyName("slug")] string Slug,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("enabled")] bool Enabled,
    [property: JsonPropertyName("updated_at")] DateTimeOffset UpdatedAt,
    [property: JsonPropertyName("spec_yaml")] string? SpecYaml = null,
    [property: JsonPropertyName("is_custom")] bool IsCustom = false,
    [property: JsonPropertyName("deleted")] bool Deleted = false);

public sealed record SyncedAccountEntry(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("email")] string Email,
    [property: JsonPropertyName("display_name")] string DisplayName,
    [property: JsonPropertyName("provider")] string Provider,
    [property: JsonPropertyName("server_url")] string? ServerUrl,
    [property: JsonPropertyName("username")] string? Username,
    [property: JsonPropertyName("enabled")] bool Enabled,
    [property: JsonPropertyName("created_at")] DateTimeOffset CreatedAt,
    [property: JsonPropertyName("updated_at")] DateTimeOffset UpdatedAt,
    [property: JsonPropertyName("supports_jmap")] bool SupportsJmap = false,
    [property: JsonPropertyName("supports_caldav")] bool SupportsCalDav = false,
    [property: JsonPropertyName("supports_carddav")] bool SupportsCardDav = false,
    [property: JsonPropertyName("caldav_url")] string? CalDavUrl = null,
    [property: JsonPropertyName("carddav_url")] string? CardDavUrl = null,
    [property: JsonPropertyName("deleted")] bool Deleted = false,
    [property: JsonPropertyName("secrets")] IReadOnlyDictionary<string, string>? Secrets = null);

public sealed record SyncableStateSnapshot
{
    public const int SchemaVersionV1 = 1;
    public const int SchemaVersionV2 = 2;

    /// <summary>
    /// Strict whitelist of the 14 non-secret preference keys permitted in schema v1/v2 E2EE sync.
    /// Credentials, API keys, tokens, and custom AI base URLs must never be added here.
    /// </summary>
    public static IReadOnlySet<string> SafePreferenceKeys { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "theme_mode",
        "remote_images_default",
        "notifications_enabled",
        "keep_in_tray",
        "event_reminders_enabled",
        "calendar_dedupe_events",
        "scam_shield_enabled",
        "scam_shield_auto_label",
        "scam_shield_label_name",
        "scam_shield_notifications",
        "scam_shield_ai_provider",
        "scam_shield_ai_model",
        "mcp_allow_send",
        "mcp_allow_permanent_delete"
    };

    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; init; } = SchemaVersionV2;

    [JsonPropertyName("exported_at")]
    public long ExportedAtMs { get; init; }

    [JsonPropertyName("scam_trusted_senders")]
    public IReadOnlyList<ScamTrustedSender> ScamTrustedSenders { get; init; } = [];

    [JsonPropertyName("scam_blocked_entries")]
    public IReadOnlyList<ScamBlockedEntry> ScamBlockedEntries { get; init; } = [];

    [JsonPropertyName("remote_image_allowlist")]
    public IReadOnlyList<RemoteImageAllowEntry> RemoteImageAllowlist { get; init; } = [];

    [JsonPropertyName("scam_user_verdicts")]
    public IReadOnlyList<ScamUserVerdictEntry> ScamUserVerdicts { get; init; } = [];

    [JsonPropertyName("preferences")]
    public IReadOnlyDictionary<string, string> Preferences { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    // Schema v2 malleable workspace state.
    [JsonPropertyName("workspace_specs")]
    public IReadOnlyList<SpecRevisionRecord> WorkspaceSpecs { get; init; } = [];

    [JsonPropertyName("installed_packs")]
    public IReadOnlyList<SyncedPackRef> InstalledPacks { get; init; } = [];

    [JsonPropertyName("keymaps")]
    public IReadOnlyDictionary<string, string> Keymaps { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    [JsonPropertyName("annotations")]
    public IReadOnlyList<AnnotationRecord> Annotations { get; init; } = [];

    [JsonPropertyName("accounts")]
    public IReadOnlyList<SyncedAccountEntry> Accounts { get; init; } = [];

    public static bool IsSafePreferenceKey(string key) =>
        SafePreferenceKeys.Contains(key);

    public static IReadOnlyDictionary<string, string> FilterSafePreferences(IReadOnlyDictionary<string, string>? raw)
    {
        var filtered = new Dictionary<string, string>(StringComparer.Ordinal);
        if (raw is null)
            return filtered;
        foreach (var (key, value) in raw)
        {
            if (SafePreferenceKeys.Contains(key) && value is not null)
                filtered[key] = value;
        }
        return filtered;
    }
}
