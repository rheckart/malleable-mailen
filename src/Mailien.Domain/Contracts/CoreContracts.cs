namespace Mailien.Domain.Contracts;

public static class MailMutationKind
{
    public const string MarkRead = "mark_read";
    public const string MarkUnread = "mark_unread";
    public const string Star = "star";
    public const string Unstar = "unstar";
    public const string AddLabel = "add_label";
    public const string RemoveLabel = "remove_label";
    public const string MoveToMailbox = "move_to_mailbox";
    public const string Archive = "archive";
    public const string Trash = "trash";
    public const string PermanentDelete = "permanent_delete";
}

public sealed record MailMutationRequest(
    string AccountId,
    string Kind,
    IReadOnlyList<string> MessageIds,
    string? MailboxId = null,
    string? Label = null,
    string? ThreadId = null);

public sealed record MessageMetadataUpdate(
    string MessageId,
    string ThreadId,
    bool IsRead,
    bool IsStarred,
    IReadOnlyList<string> Labels);

public sealed record OutgoingAttachment(
    string Filename,
    string MimeType,
    byte[] Content,
    bool IsInline = false,
    string? ContentId = null);

public sealed record SendMessageRequest(
    string AccountId,
    string? IdentityId,
    EmailAddress From,
    IReadOnlyList<EmailAddress> To,
    IReadOnlyList<EmailAddress> Cc,
    IReadOnlyList<EmailAddress> Bcc,
    string Subject,
    string BodyText,
    string? BodyHtml = null,
    string? InReplyTo = null,
    string? References = null,
    IReadOnlyList<OutgoingAttachment>? Attachments = null,
    EmailAddress? ReplyTo = null,
    string? ThreadId = null);

public sealed record ProviderSyncResult(
    string AccountId,
    string? NextCursor,
    IReadOnlyList<MailboxRecord> Mailboxes,
    IReadOnlyList<ThreadRecord> Threads,
    IReadOnlyList<MessageRecord> Messages,
    IReadOnlyList<string> DeletedMessageIds,
    bool FullSync = false);

public sealed record CalendarSyncResult(
    string AccountId,
    string? NextCursor,
    IReadOnlyList<CalendarRecord> Calendars,
    IReadOnlyList<CalendarEventRecord> Events,
    IReadOnlyList<string> DeletedEventIds,
    bool FullSync = false);

public sealed record ContactsSyncResult(
    string AccountId,
    string? NextCursor,
    IReadOnlyList<AddressBookRecord> AddressBooks,
    IReadOnlyList<ContactRecord> Contacts,
    IReadOnlyList<string> DeletedContactIds,
    bool FullSync = false);

public sealed record OutboxFlushResult(
    int Succeeded,
    int Failed,
    int Remaining);

public sealed record SanitizedHtmlResult(
    string Html,
    bool HasBlockedRemoteImages,
    IReadOnlyList<string> BlockedImageUrls,
    IReadOnlyList<string> LinkHosts);

public sealed record LensEvaluationResult(
    string LensId,
    string MessageId,
    bool Matched,
    IReadOnlyDictionary<string, string> Fields,
    IReadOnlyDictionary<string, string>? FieldTypes = null,
    string? Error = null);

public sealed record CloudSyncResult(
    bool Ok,
    bool Conflict,
    long LatestSeq,
    bool NeedsCompaction,
    SyncableStateSnapshot? MergedSnapshot = null,
    string? Error = null);

public interface ILocalStore
{
    // Accounts
    Task<IReadOnlyList<AccountRecord>> GetAccountsAsync(CancellationToken ct = default);
    Task<AccountRecord?> GetAccountAsync(string accountId, CancellationToken ct = default);
    Task UpsertAccountAsync(AccountRecord account, CancellationToken ct = default);
    Task DeleteAccountAsync(string accountId, CancellationToken ct = default);

    // Identities
    Task<IReadOnlyList<IdentityRecord>> GetIdentitiesAsync(string accountId, CancellationToken ct = default);
    Task UpsertIdentityAsync(IdentityRecord identity, CancellationToken ct = default);
    Task DeleteIdentityAsync(string identityId, CancellationToken ct = default);

    // Mailboxes
    Task<IReadOnlyList<MailboxRecord>> GetMailboxesAsync(string accountId, CancellationToken ct = default);
    Task UpsertMailboxesAsync(IReadOnlyList<MailboxRecord> mailboxes, CancellationToken ct = default);
    Task DeleteMailboxAsync(string mailboxId, CancellationToken ct = default);

    // Messages
    Task<MessageRecord?> GetMessageAsync(string messageId, CancellationToken ct = default);
    Task<IReadOnlyList<MessageRecord>> GetMessagesByThreadAsync(string threadId, CancellationToken ct = default);
    Task UpsertMessagesAsync(IReadOnlyList<MessageRecord> messages, CancellationToken ct = default);
    Task DeleteMessageAsync(string messageId, CancellationToken ct = default);

    async Task<IReadOnlyList<MessageMetadataUpdate>> GetMessageMetadataAsync(
        IReadOnlyList<string> messageIds,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(messageIds);
        var results = new List<MessageMetadataUpdate>(messageIds.Count);
        foreach (string id in messageIds)
        {
            var msg = await GetMessageAsync(id, ct).ConfigureAwait(false);
            if (msg is not null)
                results.Add(new MessageMetadataUpdate(msg.Id, msg.ThreadId, msg.IsRead, msg.IsStarred, msg.Labels));
        }
        return results;
    }

    async Task UpdateMessagesMetadataAsync(
        IReadOnlyList<MessageMetadataUpdate> updates,
        IReadOnlyList<ThreadRecord>? threadFallbacks = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(updates);
        var updatedMessages = new List<MessageRecord>(updates.Count);
        foreach (var update in updates)
        {
            var msg = await GetMessageAsync(update.MessageId, ct).ConfigureAwait(false);
            if (msg is null)
                continue;
            updatedMessages.Add(msg with
            {
                IsRead = update.IsRead,
                IsStarred = update.IsStarred,
                Labels = update.Labels
            });
        }

        if (updatedMessages.Count > 0)
            await UpsertMessagesAsync(updatedMessages, ct).ConfigureAwait(false);

        if (threadFallbacks is { Count: > 0 })
            await UpsertThreadsAsync(threadFallbacks, ct).ConfigureAwait(false);
    }

    // Threads
    Task<ThreadRecord?> GetThreadAsync(string threadId, CancellationToken ct = default);
    Task<IReadOnlyList<ThreadRecord>> ListThreadsAsync(string? accountId = null, string? label = null, int limit = 200, int offset = 0, CancellationToken ct = default);
    Task UpsertThreadsAsync(IReadOnlyList<ThreadRecord> threads, CancellationToken ct = default);
    Task DeleteThreadAsync(string threadId, CancellationToken ct = default);

    // Drafts
    Task<DraftRecord?> GetDraftAsync(string draftId, CancellationToken ct = default);
    Task<IReadOnlyList<DraftRecord>> ListDraftsAsync(string? accountId = null, CancellationToken ct = default);
    Task UpsertDraftAsync(DraftRecord draft, CancellationToken ct = default);
    Task DeleteDraftAsync(string draftId, CancellationToken ct = default);

    // Outbox ops
    Task EnqueueOutboxOpAsync(OutboxOpRecord op, CancellationToken ct = default);
    Task<IReadOnlyList<OutboxOpRecord>> GetPendingOutboxOpsAsync(string? accountId = null, int limit = 100, CancellationToken ct = default);
    Task UpdateOutboxOpAsync(OutboxOpRecord op, CancellationToken ct = default);
    Task DeleteOutboxOpAsync(string opId, CancellationToken ct = default);

    // Calendars & events
    Task<IReadOnlyList<CalendarRecord>> GetCalendarsAsync(string? accountId = null, CancellationToken ct = default);
    Task UpsertCalendarAsync(CalendarRecord calendar, CancellationToken ct = default);
    Task DeleteCalendarAsync(string calendarId, CancellationToken ct = default);
    Task<IReadOnlyList<CalendarEventRecord>> GetCalendarEventsAsync(DateTimeOffset start, DateTimeOffset end, string? calendarId = null, CancellationToken ct = default);
    Task UpsertCalendarEventsAsync(IReadOnlyList<CalendarEventRecord> events, CancellationToken ct = default);
    Task DeleteCalendarEventAsync(string eventId, CancellationToken ct = default);

    // Address books & contacts
    Task<IReadOnlyList<AddressBookRecord>> GetAddressBooksAsync(string? accountId = null, CancellationToken ct = default);
    Task UpsertAddressBookAsync(AddressBookRecord addressBook, CancellationToken ct = default);
    Task DeleteAddressBookAsync(string addressBookId, CancellationToken ct = default);
    Task<IReadOnlyList<ContactRecord>> GetContactsAsync(string? addressBookId = null, int limit = 500, int offset = 0, CancellationToken ct = default);
    Task<IReadOnlyList<ContactRecord>> SearchContactsAsync(string query, int limit = 50, CancellationToken ct = default);
    Task UpsertContactsAsync(IReadOnlyList<ContactRecord> contacts, CancellationToken ct = default);
    Task DeleteContactAsync(string contactId, CancellationToken ct = default);

    // Scam Shield assessments & domain intel
    Task<ScamAssessmentRecord?> GetScamAssessmentAsync(string messageId, CancellationToken ct = default);
    Task UpsertScamAssessmentAsync(ScamAssessmentRecord assessment, CancellationToken ct = default);
    Task<IReadOnlyList<ScamAssessmentRecord>> ListScamAssessmentsAsync(int limit = 200, int offset = 0, CancellationToken ct = default);
    Task<DomainIntelRecord?> GetDomainIntelAsync(string domain, CancellationToken ct = default);
    Task UpsertDomainIntelAsync(DomainIntelRecord intel, CancellationToken ct = default);

    // Blocklist & trusted senders
    Task<IReadOnlyList<ScamBlockedEntry>> GetBlockedEntriesAsync(CancellationToken ct = default);
    Task UpsertBlockedEntryAsync(ScamBlockedEntry entry, CancellationToken ct = default);
    Task DeleteBlockedEntryAsync(string kind, string value, CancellationToken ct = default);
    Task<IReadOnlyList<ScamTrustedSender>> GetTrustedSendersAsync(CancellationToken ct = default);
    Task UpsertTrustedSenderAsync(ScamTrustedSender sender, CancellationToken ct = default);
    Task DeleteTrustedSenderAsync(string senderEmail, CancellationToken ct = default);

    // Remote image allowlist
    Task<IReadOnlyList<RemoteImageAllowEntry>> GetRemoteImageAllowlistAsync(CancellationToken ct = default);
    Task<bool> IsRemoteImageAllowedAsync(string kind, string value, CancellationToken ct = default);
    Task UpsertRemoteImageAllowEntryAsync(RemoteImageAllowEntry entry, CancellationToken ct = default);
    Task DeleteRemoteImageAllowEntryAsync(string kind, string value, CancellationToken ct = default);

    // Sync cursors
    Task<string?> GetSyncCursorAsync(string accountId, string scope, CancellationToken ct = default);
    Task SetSyncCursorAsync(string accountId, string scope, string cursor, CancellationToken ct = default);

    // Settings
    Task<string?> GetSettingAsync(string key, CancellationToken ct = default);
    Task SetSettingAsync(string key, string value, CancellationToken ct = default);
    Task DeleteSettingAsync(string key, CancellationToken ct = default);
    Task<IReadOnlyDictionary<string, string>> GetAllSettingsAsync(CancellationToken ct = default);

    // Annotations
    Task<AnnotationRecord?> GetAnnotationAsync(string entityType, string entityId, string @namespace, CancellationToken ct = default);
    Task<IReadOnlyList<AnnotationRecord>> GetAnnotationsAsync(string entityType, string entityId, CancellationToken ct = default);
    Task UpsertAnnotationAsync(AnnotationRecord annotation, CancellationToken ct = default);
    Task DeleteAnnotationAsync(string entityType, string entityId, string @namespace, CancellationToken ct = default);

    // Workspace spec revisions
    Task<SpecRevisionRecord?> GetActiveSpecRevisionAsync(CancellationToken ct = default);
    Task<IReadOnlyList<SpecRevisionRecord>> ListSpecRevisionsAsync(int limit = 50, CancellationToken ct = default);
    Task AddSpecRevisionAsync(SpecRevisionRecord revision, CancellationToken ct = default);
    Task SetActiveSpecRevisionAsync(string revisionId, CancellationToken ct = default);

    // Installed / enabled add-on packs
    Task<IReadOnlyList<SyncedPackRef>> GetInstalledPacksAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<SyncedPackRef>>([]);
    Task UpsertInstalledPackAsync(SyncedPackRef pack, CancellationToken ct = default) =>
        Task.CompletedTask;

    // Error logs
    Task AddErrorLogAsync(ErrorLogEntry entry, CancellationToken ct = default);
    Task<IReadOnlyList<ErrorLogEntry>> ListErrorLogsAsync(int limit = 200, int offset = 0, CancellationToken ct = default);
    Task ClearErrorLogsAsync(CancellationToken ct = default);

    // E2EE syncable state export/merge
    Task<SyncableStateSnapshot> ExportSyncableStateAsync(DateTimeOffset? since = null, CancellationToken ct = default);
    Task MergeSyncableStateAsync(SyncableStateSnapshot snapshot, CancellationToken ct = default);
}

public interface IQueryEngine
{
    Task<IReadOnlyList<ThreadRecord>> QueryThreadsAsync(string query, int limit = 200, int offset = 0, CancellationToken ct = default);
    Task<IReadOnlyList<MessageRecord>> QueryMessagesAsync(string query, int limit = 200, int offset = 0, CancellationToken ct = default);
    Task<IReadOnlyList<AnnotationRecord>> QueryAnnotationsAsync(string @namespace, string? query = null, int limit = 200, CancellationToken ct = default);
}

public interface ISecretStore
{
    Task<string?> GetAsync(string key, CancellationToken ct = default);
    Task SetAsync(string key, string value, CancellationToken ct = default);
    Task DeleteAsync(string key, CancellationToken ct = default);
}

public interface IMailProvider
{
    string ProviderKind { get; }
    Task<ProviderSyncResult> SyncAsync(AccountRecord account, string? cursor, CancellationToken ct = default);
    Task<MessageRecord?> GetMessageAsync(AccountRecord account, string messageId, CancellationToken ct = default);
    Task<byte[]?> DownloadAttachmentAsync(AccountRecord account, string messageId, string attachmentId, CancellationToken ct = default);
    Task<string> SendMessageAsync(AccountRecord account, SendMessageRequest request, CancellationToken ct = default);
    Task ApplyMutationAsync(AccountRecord account, MailMutationRequest request, CancellationToken ct = default);
    Task<bool> TestConnectionAsync(AccountRecord account, CancellationToken ct = default);
}

public interface ICalendarProvider
{
    string ProviderKind { get; }
    Task<CalendarSyncResult> SyncCalendarsAsync(AccountRecord account, string? cursor, CancellationToken ct = default);
    Task<CalendarEventRecord> UpsertEventAsync(AccountRecord account, CalendarEventRecord calendarEvent, CancellationToken ct = default);
    Task DeleteEventAsync(AccountRecord account, string calendarId, string eventId, CancellationToken ct = default);
}

public interface IContactsProvider
{
    string ProviderKind { get; }
    Task<ContactsSyncResult> SyncContactsAsync(AccountRecord account, string? cursor, CancellationToken ct = default);
    Task<ContactRecord> UpsertContactAsync(AccountRecord account, string addressBookId, ContactRecord contact, CancellationToken ct = default);
    Task DeleteContactAsync(AccountRecord account, string addressBookId, string contactId, CancellationToken ct = default);
}

public interface ISyncEngine
{
    Task<ProviderSyncResult> SyncAccountAsync(string accountId, CancellationToken ct = default);
    Task SyncAllAccountsAsync(CancellationToken ct = default);
    Task<OutboxFlushResult> FlushOutboxAsync(string? accountId = null, CancellationToken ct = default);
    Task EnqueueMutationAsync(MailMutationRequest request, CancellationToken ct = default);
}

public interface IScamShieldEngine
{
    Task<ScamAssessmentRecord> AssessMessageAsync(MessageRecord message, ScamContext? context = null, bool allowRemoteAi = false, CancellationToken ct = default);
    Task SetUserVerdictAsync(string messageId, string verdict, CancellationToken ct = default);
    Task<bool> IsSenderTrustedAsync(string senderEmail, CancellationToken ct = default);
    Task<bool> IsBlockedAsync(string senderEmail, CancellationToken ct = default);
}

public interface IDomainIntelChecker
{
    Task<DomainIntelRecord> CheckDomainAsync(string domain, CancellationToken ct = default);
}

public interface IHtmlEmailSanitizer
{
    SanitizedHtmlResult Sanitize(string html, bool allowRemoteImages = false);
}

public interface ILensRuntime
{
    Task<LensEvaluationResult> EvaluateAsync(string specYaml, MessageRecord message, CancellationToken ct = default);
    Task<IReadOnlyList<LensEvaluationResult>> EvaluateBatchAsync(string specYaml, IReadOnlyList<MessageRecord> messages, CancellationToken ct = default);
}

public interface ICloudSyncClient
{
    Task<CloudSyncResult> PullAsync(long sinceSeq = 0, bool includeSnapshot = false, CancellationToken ct = default);
    Task<CloudSyncResult> PushAsync(SyncableStateSnapshot snapshot, long baseSeq, bool forceSnapshot = false, CancellationToken ct = default);
    Task DeleteVaultAsync(CancellationToken ct = default);
}
