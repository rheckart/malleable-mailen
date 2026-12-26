using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Mailien.Domain;
using Mailien.Domain.Contracts;
using Microsoft.Extensions.AI;

namespace Mailien.Mcp.Tests;

sealed class FakeLocalStore : ILocalStore
{
    public Dictionary<string, AccountRecord> Accounts { get; } = [with(StringComparer.Ordinal)];
    public Dictionary<string, IdentityRecord> Identities { get; } = [with(StringComparer.Ordinal)];
    public Dictionary<string, MailboxRecord> Mailboxes { get; } = [with(StringComparer.Ordinal)];
    public Dictionary<string, MessageRecord> Messages { get; } = [with(StringComparer.Ordinal)];
    public Dictionary<string, ThreadRecord> Threads { get; } = [with(StringComparer.Ordinal)];
    public Dictionary<string, DraftRecord> Drafts { get; } = [with(StringComparer.Ordinal)];
    public Dictionary<string, OutboxOpRecord> OutboxOps { get; } = [with(StringComparer.Ordinal)];
    public Dictionary<string, CalendarRecord> Calendars { get; } = [with(StringComparer.Ordinal)];
    public Dictionary<string, CalendarEventRecord> Events { get; } = [with(StringComparer.Ordinal)];
    public Dictionary<string, AddressBookRecord> AddressBooks { get; } = [with(StringComparer.Ordinal)];
    public Dictionary<string, ContactRecord> Contacts { get; } = [with(StringComparer.Ordinal)];
    public Dictionary<string, ScamAssessmentRecord> ScamAssessments { get; } = [with(StringComparer.Ordinal)];
    public Dictionary<string, DomainIntelRecord> DomainIntel { get; } = [with(StringComparer.OrdinalIgnoreCase)];
    public List<ScamBlockedEntry> Blocked { get; } = [];
    public List<ScamTrustedSender> Trusted { get; } = [];
    public List<RemoteImageAllowEntry> RemoteImageAllow { get; } = [];
    public Dictionary<(string, string), string> Cursors { get; } = [];
    public Dictionary<string, string> Settings { get; } = [with(StringComparer.Ordinal)];
    public List<AnnotationRecord> Annotations { get; } = [];
    public List<SpecRevisionRecord> SpecRevisions { get; } = [];
    public List<ErrorLogEntry> ErrorLogs { get; } = [];

    public Task<IReadOnlyList<AccountRecord>> GetAccountsAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<AccountRecord>>([.. Accounts.Values]);

    public Task<AccountRecord?> GetAccountAsync(string accountId, CancellationToken ct = default) =>
        Task.FromResult(Accounts.GetValueOrDefault(accountId));

    public Task UpsertAccountAsync(AccountRecord account, CancellationToken ct = default)
    {
        Accounts[account.Id] = account;
        return Task.CompletedTask;
    }

    public Task DeleteAccountAsync(string accountId, CancellationToken ct = default)
    {
        _ = Accounts.Remove(accountId);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<IdentityRecord>> GetIdentitiesAsync(string accountId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<IdentityRecord>>([.. Identities.Values.Where(i => i.AccountId == accountId)]);

    public Task UpsertIdentityAsync(IdentityRecord identity, CancellationToken ct = default)
    {
        Identities[identity.Id] = identity;
        return Task.CompletedTask;
    }

    public Task DeleteIdentityAsync(string identityId, CancellationToken ct = default)
    {
        _ = Identities.Remove(identityId);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<MailboxRecord>> GetMailboxesAsync(string accountId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<MailboxRecord>>([.. Mailboxes.Values.Where(m => m.AccountId == accountId)]);

    public Task UpsertMailboxesAsync(IReadOnlyList<MailboxRecord> mailboxes, CancellationToken ct = default)
    {
        foreach (var mb in mailboxes) Mailboxes[mb.Id] = mb;
        return Task.CompletedTask;
    }

    public Task DeleteMailboxAsync(string mailboxId, CancellationToken ct = default)
    {
        _ = Mailboxes.Remove(mailboxId);
        return Task.CompletedTask;
    }

    public Task<MessageRecord?> GetMessageAsync(string messageId, CancellationToken ct = default) =>
        Task.FromResult(Messages.GetValueOrDefault(messageId));

    public Task<IReadOnlyList<MessageRecord>> GetMessagesByThreadAsync(string threadId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<MessageRecord>>([.. Messages.Values.Where(m => m.ThreadId == threadId).OrderBy(m => m.Date)]);

    public Task UpsertMessagesAsync(IReadOnlyList<MessageRecord> messages, CancellationToken ct = default)
    {
        foreach (var m in messages) Messages[m.Id] = m;
        return Task.CompletedTask;
    }

    public Task DeleteMessageAsync(string messageId, CancellationToken ct = default)
    {
        _ = Messages.Remove(messageId);
        return Task.CompletedTask;
    }

    public Task<ThreadRecord?> GetThreadAsync(string threadId, CancellationToken ct = default) =>
        Task.FromResult(Threads.GetValueOrDefault(threadId));

    public Task<IReadOnlyList<ThreadRecord>> ListThreadsAsync(string? accountId = null, string? label = null, int limit = 200, int offset = 0, CancellationToken ct = default)
    {
        IEnumerable<ThreadRecord> q = Threads.Values;
        if (!string.IsNullOrEmpty(accountId))
            q = q.Where(t => t.AccountId == accountId);
        if (!string.IsNullOrEmpty(label))
            q = q.Where(t => t.Labels.Any(l => l.Equals(label, StringComparison.OrdinalIgnoreCase)));
        return Task.FromResult<IReadOnlyList<ThreadRecord>>([.. q.OrderByDescending(t => t.LastMessageAt).Skip(offset).Take(limit)]);
    }

    public Task UpsertThreadsAsync(IReadOnlyList<ThreadRecord> threads, CancellationToken ct = default)
    {
        foreach (var t in threads) Threads[t.Id] = t;
        return Task.CompletedTask;
    }

    public Task DeleteThreadAsync(string threadId, CancellationToken ct = default)
    {
        _ = Threads.Remove(threadId);
        return Task.CompletedTask;
    }

    public Task<DraftRecord?> GetDraftAsync(string draftId, CancellationToken ct = default) =>
        Task.FromResult(Drafts.GetValueOrDefault(draftId));

    public Task<IReadOnlyList<DraftRecord>> ListDraftsAsync(string? accountId = null, CancellationToken ct = default)
    {
        IEnumerable<DraftRecord> q = Drafts.Values;
        if (!string.IsNullOrEmpty(accountId))
            q = q.Where(d => d.AccountId == accountId);
        return Task.FromResult<IReadOnlyList<DraftRecord>>([.. q]);
    }

    public Task UpsertDraftAsync(DraftRecord draft, CancellationToken ct = default)
    {
        Drafts[draft.Id] = draft;
        return Task.CompletedTask;
    }

    public Task DeleteDraftAsync(string draftId, CancellationToken ct = default)
    {
        _ = Drafts.Remove(draftId);
        return Task.CompletedTask;
    }

    public Task EnqueueOutboxOpAsync(OutboxOpRecord op, CancellationToken ct = default)
    {
        OutboxOps[op.Id] = op;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<OutboxOpRecord>> GetPendingOutboxOpsAsync(string? accountId = null, int limit = 100, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<OutboxOpRecord>>([.. OutboxOps.Values.Take(limit)]);

    public Task UpdateOutboxOpAsync(OutboxOpRecord op, CancellationToken ct = default)
    {
        OutboxOps[op.Id] = op;
        return Task.CompletedTask;
    }

    public Task DeleteOutboxOpAsync(string opId, CancellationToken ct = default)
    {
        _ = OutboxOps.Remove(opId);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<CalendarRecord>> GetCalendarsAsync(string? accountId = null, CancellationToken ct = default)
    {
        IEnumerable<CalendarRecord> q = Calendars.Values;
        if (!string.IsNullOrEmpty(accountId))
            q = q.Where(c => c.AccountId == accountId);
        return Task.FromResult<IReadOnlyList<CalendarRecord>>([.. q]);
    }

    public Task UpsertCalendarAsync(CalendarRecord calendar, CancellationToken ct = default)
    {
        Calendars[calendar.Id] = calendar;
        return Task.CompletedTask;
    }

    public Task DeleteCalendarAsync(string calendarId, CancellationToken ct = default)
    {
        _ = Calendars.Remove(calendarId);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<CalendarEventRecord>> GetCalendarEventsAsync(DateTimeOffset start, DateTimeOffset end, string? calendarId = null, CancellationToken ct = default)
    {
        var q = Events.Values.Where(e => e.End >= start && e.Start <= end);
        if (!string.IsNullOrEmpty(calendarId))
            q = q.Where(e => e.CalendarId == calendarId);
        return Task.FromResult<IReadOnlyList<CalendarEventRecord>>([.. q]);
    }

    public Task UpsertCalendarEventsAsync(IReadOnlyList<CalendarEventRecord> events, CancellationToken ct = default)
    {
        foreach (var e in events) Events[e.Id] = e;
        return Task.CompletedTask;
    }

    public Task DeleteCalendarEventAsync(string eventId, CancellationToken ct = default)
    {
        _ = Events.Remove(eventId);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<AddressBookRecord>> GetAddressBooksAsync(string? accountId = null, CancellationToken ct = default)
    {
        IEnumerable<AddressBookRecord> q = AddressBooks.Values;
        if (!string.IsNullOrEmpty(accountId))
            q = q.Where(a => a.AccountId == accountId);
        return Task.FromResult<IReadOnlyList<AddressBookRecord>>([.. q]);
    }

    public Task UpsertAddressBookAsync(AddressBookRecord addressBook, CancellationToken ct = default)
    {
        AddressBooks[addressBook.Id] = addressBook;
        return Task.CompletedTask;
    }

    public Task DeleteAddressBookAsync(string addressBookId, CancellationToken ct = default)
    {
        _ = AddressBooks.Remove(addressBookId);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<ContactRecord>> GetContactsAsync(string? addressBookId = null, int limit = 500, int offset = 0, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<ContactRecord>>([.. Contacts.Values.Skip(offset).Take(limit)]);

    public Task<IReadOnlyList<ContactRecord>> SearchContactsAsync(string query, int limit = 50, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<ContactRecord>>(
            [.. Contacts.Values.Where(c =>
                c.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                c.Emails.Any(e => e.Contains(query, StringComparison.OrdinalIgnoreCase)))
            .Take(limit)]);

    public Task UpsertContactsAsync(IReadOnlyList<ContactRecord> contacts, CancellationToken ct = default)
    {
        foreach (var c in contacts) Contacts[c.Id] = c;
        return Task.CompletedTask;
    }

    public Task DeleteContactAsync(string contactId, CancellationToken ct = default)
    {
        _ = Contacts.Remove(contactId);
        return Task.CompletedTask;
    }

    public Task<ScamAssessmentRecord?> GetScamAssessmentAsync(string messageId, CancellationToken ct = default) =>
        Task.FromResult(ScamAssessments.GetValueOrDefault(messageId));

    public Task UpsertScamAssessmentAsync(ScamAssessmentRecord assessment, CancellationToken ct = default)
    {
        ScamAssessments[assessment.MessageId] = assessment;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<ScamAssessmentRecord>> ListScamAssessmentsAsync(int limit = 200, int offset = 0, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<ScamAssessmentRecord>>([.. ScamAssessments.Values.Skip(offset).Take(limit)]);

    public Task<DomainIntelRecord?> GetDomainIntelAsync(string domain, CancellationToken ct = default) =>
        Task.FromResult(DomainIntel.GetValueOrDefault(domain));

    public Task UpsertDomainIntelAsync(DomainIntelRecord intel, CancellationToken ct = default)
    {
        DomainIntel[intel.Domain] = intel;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<ScamBlockedEntry>> GetBlockedEntriesAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<ScamBlockedEntry>>([.. Blocked]);

    public Task UpsertBlockedEntryAsync(ScamBlockedEntry entry, CancellationToken ct = default)
    {
        _ = Blocked.RemoveAll(b => b.Kind == entry.Kind && b.Value.Equals(entry.Value, StringComparison.OrdinalIgnoreCase));
        Blocked.Add(entry);
        return Task.CompletedTask;
    }

    public Task DeleteBlockedEntryAsync(string kind, string value, CancellationToken ct = default)
    {
        _ = Blocked.RemoveAll(b => b.Kind == kind && b.Value.Equals(value, StringComparison.OrdinalIgnoreCase));
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<ScamTrustedSender>> GetTrustedSendersAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<ScamTrustedSender>>([.. Trusted]);

    public Task UpsertTrustedSenderAsync(ScamTrustedSender sender, CancellationToken ct = default)
    {
        Trusted.Add(sender);
        return Task.CompletedTask;
    }

    public Task DeleteTrustedSenderAsync(string senderEmail, CancellationToken ct = default)
    {
        _ = Trusted.RemoveAll(t => t.SenderEmail.Equals(senderEmail, StringComparison.OrdinalIgnoreCase));
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<RemoteImageAllowEntry>> GetRemoteImageAllowlistAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<RemoteImageAllowEntry>>([.. RemoteImageAllow]);

    public Task<bool> IsRemoteImageAllowedAsync(string kind, string value, CancellationToken ct = default) =>
        Task.FromResult(RemoteImageAllow.Any(e => e.Kind == kind && e.Value == value));

    public Task UpsertRemoteImageAllowEntryAsync(RemoteImageAllowEntry entry, CancellationToken ct = default)
    {
        RemoteImageAllow.Add(entry);
        return Task.CompletedTask;
    }

    public Task DeleteRemoteImageAllowEntryAsync(string kind, string value, CancellationToken ct = default)
    {
        _ = RemoteImageAllow.RemoveAll(e => e.Kind == kind && e.Value == value);
        return Task.CompletedTask;
    }

    public Task<string?> GetSyncCursorAsync(string accountId, string scope, CancellationToken ct = default) =>
        Task.FromResult(Cursors.GetValueOrDefault((accountId, scope)));

    public Task SetSyncCursorAsync(string accountId, string scope, string cursor, CancellationToken ct = default)
    {
        Cursors[(accountId, scope)] = cursor;
        return Task.CompletedTask;
    }

    public Task<string?> GetSettingAsync(string key, CancellationToken ct = default) =>
        Task.FromResult(Settings.GetValueOrDefault(key));

    public Task SetSettingAsync(string key, string value, CancellationToken ct = default)
    {
        Settings[key] = value;
        return Task.CompletedTask;
    }

    public Task DeleteSettingAsync(string key, CancellationToken ct = default)
    {
        _ = Settings.Remove(key);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyDictionary<string, string>> GetAllSettingsAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>(Settings, StringComparer.Ordinal));

    public Task<AnnotationRecord?> GetAnnotationAsync(string entityType, string entityId, string @namespace, CancellationToken ct = default) =>
        Task.FromResult(Annotations.FirstOrDefault(a => a.EntityType == entityType && a.EntityId == entityId && a.Namespace == @namespace));

    public Task<IReadOnlyList<AnnotationRecord>> GetAnnotationsAsync(string entityType, string entityId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<AnnotationRecord>>([.. Annotations.Where(a => a.EntityType == entityType && a.EntityId == entityId)]);

    public Task UpsertAnnotationAsync(AnnotationRecord annotation, CancellationToken ct = default)
    {
        _ = Annotations.RemoveAll(a => a.EntityType == annotation.EntityType && a.EntityId == annotation.EntityId && a.Namespace == annotation.Namespace);
        Annotations.Add(annotation);
        return Task.CompletedTask;
    }

    public Task DeleteAnnotationAsync(string entityType, string entityId, string @namespace, CancellationToken ct = default)
    {
        _ = Annotations.RemoveAll(a => a.EntityType == entityType && a.EntityId == entityId && a.Namespace == @namespace);
        return Task.CompletedTask;
    }

    public Task<SpecRevisionRecord?> GetActiveSpecRevisionAsync(CancellationToken ct = default) =>
        Task.FromResult(SpecRevisions.FirstOrDefault(r => r.IsActive) ?? SpecRevisions.LastOrDefault());

    public Task<IReadOnlyList<SpecRevisionRecord>> ListSpecRevisionsAsync(int limit = 50, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<SpecRevisionRecord>>([.. SpecRevisions.Take(limit)]);

    public Task AddSpecRevisionAsync(SpecRevisionRecord revision, CancellationToken ct = default)
    {
        if (revision.IsActive)
        {
            for (int i = 0; i < SpecRevisions.Count; i++)
                SpecRevisions[i] = SpecRevisions[i] with { IsActive = false };
        }
        SpecRevisions.Add(revision);
        return Task.CompletedTask;
    }

    public Task SetActiveSpecRevisionAsync(string revisionId, CancellationToken ct = default)
    {
        for (int i = 0; i < SpecRevisions.Count; i++)
            SpecRevisions[i] = SpecRevisions[i] with { IsActive = SpecRevisions[i].Id == revisionId };
        return Task.CompletedTask;
    }

    public Task AddErrorLogAsync(ErrorLogEntry entry, CancellationToken ct = default)
    {
        ErrorLogs.Add(entry);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<ErrorLogEntry>> ListErrorLogsAsync(int limit = 200, int offset = 0, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<ErrorLogEntry>>([.. ErrorLogs.Skip(offset).Take(limit)]);

    public Task ClearErrorLogsAsync(CancellationToken ct = default)
    {
        ErrorLogs.Clear();
        return Task.CompletedTask;
    }

    public Task<SyncableStateSnapshot> ExportSyncableStateAsync(DateTimeOffset? since = null, CancellationToken ct = default) =>
        Task.FromResult(new SyncableStateSnapshot { ExportedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });

    public Task MergeSyncableStateAsync(SyncableStateSnapshot snapshot, CancellationToken ct = default) =>
        Task.CompletedTask;
}

sealed class FakeQueryEngine(FakeLocalStore store) : IQueryEngine
{
    public Task<IReadOnlyList<ThreadRecord>> QueryThreadsAsync(string query, int limit = 200, int offset = 0, CancellationToken ct = default)
    {
        IEnumerable<ThreadRecord> q = store.Threads.Values;
        string[] tokens = (query ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string tok in tokens)
        {
            if (tok.StartsWith("in:", StringComparison.OrdinalIgnoreCase))
            {
                string lbl = tok[3..];
                q = q.Where(t => t.Labels.Any(l => l.Equals(lbl, StringComparison.OrdinalIgnoreCase)));
            }
            else if (tok.StartsWith("label:", StringComparison.OrdinalIgnoreCase))
            {
                string lbl = tok[6..];
                q = q.Where(t => t.Labels.Any(l => l.Equals(lbl, StringComparison.OrdinalIgnoreCase)));
            }
            else if (tok.Equals("unread:true", StringComparison.OrdinalIgnoreCase))
            {
                q = q.Where(t => t.UnreadCount > 0);
            }
            else if (tok.Equals("starred:true", StringComparison.OrdinalIgnoreCase))
            {
                q = q.Where(t => t.IsStarred);
            }
            else if (tok.Equals("has:attachment", StringComparison.OrdinalIgnoreCase))
            {
                q = q.Where(t => t.HasAttachments);
            }
            else if (!tok.Contains(':'))
            {
                q = q.Where(t =>
                    t.Subject.Contains(tok, StringComparison.OrdinalIgnoreCase) ||
                    t.Snippet.Contains(tok, StringComparison.OrdinalIgnoreCase));
            }
        }
        return Task.FromResult<IReadOnlyList<ThreadRecord>>([.. q.Skip(offset).Take(limit)]);
    }

    public Task<IReadOnlyList<MessageRecord>> QueryMessagesAsync(string query, int limit = 200, int offset = 0, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<MessageRecord>>([.. store.Messages.Values.Skip(offset).Take(limit)]);

    public Task<IReadOnlyList<AnnotationRecord>> QueryAnnotationsAsync(string @namespace, string? query = null, int limit = 200, CancellationToken ct = default)
    {
        var q = store.Annotations.Where(a => a.Namespace == @namespace);
        if (!string.IsNullOrWhiteSpace(query))
            q = q.Where(a => a.JsonPayload.Contains(query, StringComparison.OrdinalIgnoreCase));
        return Task.FromResult<IReadOnlyList<AnnotationRecord>>([.. q.Take(limit)]);
    }
}

sealed class FakeMailProvider : IMailProvider
{
    public string ProviderKind => "fake";
    public List<SendMessageRequest> SentMessages { get; } = [];
    public List<MailMutationRequest> Mutations { get; } = [];
    public Dictionary<string, byte[]> Attachments { get; } = [with(StringComparer.Ordinal)];

    public Task<ProviderSyncResult> SyncAsync(AccountRecord account, string? cursor, CancellationToken ct = default) =>
        Task.FromResult(new ProviderSyncResult(account.Id, "c2", [], [], [], []));

    public Task<MessageRecord?> GetMessageAsync(AccountRecord account, string messageId, CancellationToken ct = default) =>
        Task.FromResult<MessageRecord?>(null);

    public Task<byte[]?> DownloadAttachmentAsync(AccountRecord account, string messageId, string attachmentId, CancellationToken ct = default) =>
        Task.FromResult(Attachments.GetValueOrDefault(attachmentId));

    public Task<string> SendMessageAsync(AccountRecord account, SendMessageRequest request, CancellationToken ct = default)
    {
        SentMessages.Add(request);
        return Task.FromResult($"sent-{SentMessages.Count}");
    }

    public Task ApplyMutationAsync(AccountRecord account, MailMutationRequest request, CancellationToken ct = default)
    {
        Mutations.Add(request);
        return Task.CompletedTask;
    }

    public Task<bool> TestConnectionAsync(AccountRecord account, CancellationToken ct = default) =>
        Task.FromResult(true);
}

sealed class FakeSyncEngine : ISyncEngine
{
    public List<MailMutationRequest> EnqueuedMutations { get; } = [];
    public int SyncAccountCalls { get; private set; }
    public int SyncAllCalls { get; private set; }

    public Task<ProviderSyncResult> SyncAccountAsync(string accountId, CancellationToken ct = default)
    {
        SyncAccountCalls++;
        return Task.FromResult(new ProviderSyncResult(accountId, "next", [], [], [], []));
    }

    public Task SyncAllAccountsAsync(CancellationToken ct = default)
    {
        SyncAllCalls++;
        return Task.CompletedTask;
    }

    public Task<OutboxFlushResult> FlushOutboxAsync(string? accountId = null, CancellationToken ct = default) =>
        Task.FromResult(new OutboxFlushResult(0, 0, 0));

    public Task EnqueueMutationAsync(MailMutationRequest request, CancellationToken ct = default)
    {
        EnqueuedMutations.Add(request);
        return Task.CompletedTask;
    }
}

sealed class FakeScamShieldEngine : IScamShieldEngine
{
    public Task<ScamAssessmentRecord> AssessMessageAsync(MessageRecord message, ScamContext? context = null, bool allowRemoteAi = false, CancellationToken ct = default) =>
        Task.FromResult(new ScamAssessmentRecord(
            message.Id,
            message.ThreadId,
            message.AccountId,
            LocalScore: 80,
            LocalFlags: ["spoofed_display_name"],
            AiVerdict: allowRemoteAi ? new AiVerdict("scam", 0.95, ["urgency"], "Likely phishing", "fake-model") : null,
            UserVerdict: null,
            CheckedAt: DateTimeOffset.UtcNow));

    public Task SetUserVerdictAsync(string messageId, string verdict, CancellationToken ct = default) => Task.CompletedTask;
    public Task<bool> IsSenderTrustedAsync(string senderEmail, CancellationToken ct = default) => Task.FromResult(false);
    public Task<bool> IsBlockedAsync(string senderEmail, CancellationToken ct = default) => Task.FromResult(false);
}

sealed class FakeChatClient(Func<IList<ChatMessage>, string> responder) : IChatClient
{
    public ConcurrentQueue<IList<ChatMessage>> Calls { get; } = new();

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var list = messages.ToList();
        Calls.Enqueue(list);
        string text = responder(list);
        return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, text))
        {
            ModelId = "fake-sculptor-model",
            Usage = new UsageDetails { InputTokenCount = 120, OutputTokenCount = 85 }
        });
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.CompletedTask;
        yield break;
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }
}
