using System.Net;
using System.Text;
using Mailien.Domain;
using Mailien.Domain.Contracts;
using Microsoft.Extensions.AI;

namespace Mailien.Providers.Tests;

sealed class MockHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
{
    readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler = handler;
    public List<RecordedRequest> Requests { get; } = [];

    public sealed record RecordedRequest(HttpMethod Method, Uri Uri, string Body, string? AuthHeader);

    public MockHttpMessageHandler(Func<HttpRequestMessage, string, HttpResponseMessage> syncHandler)
        : this(async (req, ct) =>
        {
            string body = req.Content is null ? string.Empty : await req.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return syncHandler(req, body);
        })
    {
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        Requests.Add(new RecordedRequest(request.Method, request.RequestUri!, body, request.Headers.Authorization?.ToString()));
        return await this.handler(request, cancellationToken).ConfigureAwait(false);
    }

    public static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static HttpResponseMessage XmlResponse(string xml, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(xml, Encoding.UTF8, "application/xml") };
}

sealed class FakeChatClient(Func<IEnumerable<ChatMessage>, ChatResponse> responder) : IChatClient
{
    readonly Func<IEnumerable<ChatMessage>, ChatResponse> responder = responder;
    public int CallCount { get; private set; }

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        CallCount++;
        return Task.FromResult(this.responder(messages));
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }
}

sealed class FakeMailProvider(string providerKind = "fake_mail") : IMailProvider
{
    public string ProviderKind { get; } = providerKind;
    public Func<AccountRecord, string?, CancellationToken, Task<ProviderSyncResult>>? OnSync { get; set; }
    public Func<AccountRecord, MailMutationRequest, CancellationToken, Task>? OnMutate { get; set; }
    public List<MailMutationRequest> Mutations { get; } = [];

    public Task<ProviderSyncResult> SyncAsync(AccountRecord account, string? cursor, CancellationToken ct = default) =>
        OnSync is not null
            ? OnSync(account, cursor, ct)
            : Task.FromResult(new ProviderSyncResult(account.Id, "c1", [], [], [], []));

    public Task<MessageRecord?> GetMessageAsync(AccountRecord account, string messageId, CancellationToken ct = default) =>
        Task.FromResult<MessageRecord?>(null);

    public Task<byte[]?> DownloadAttachmentAsync(AccountRecord account, string messageId, string attachmentId, CancellationToken ct = default) =>
        Task.FromResult<byte[]?>(null);

    public Task<string> SendMessageAsync(AccountRecord account, SendMessageRequest request, CancellationToken ct = default) =>
        Task.FromResult("sent_1");

    public Task ApplyMutationAsync(AccountRecord account, MailMutationRequest request, CancellationToken ct = default)
    {
        Mutations.Add(request);
        return OnMutate is not null ? OnMutate(account, request, ct) : Task.CompletedTask;
    }

    public Task<bool> TestConnectionAsync(AccountRecord account, CancellationToken ct = default) =>
        Task.FromResult(true);
}

sealed class FakeLocalStore : ILocalStore
{
    readonly Dictionary<string, AccountRecord> accounts = [with(StringComparer.Ordinal)];
    readonly Dictionary<string, IdentityRecord> identities = [with(StringComparer.Ordinal)];
    readonly Dictionary<string, MailboxRecord> mailboxes = [with(StringComparer.Ordinal)];
    readonly Dictionary<string, MessageRecord> messages = [with(StringComparer.Ordinal)];
    readonly Dictionary<string, ThreadRecord> threads = [with(StringComparer.Ordinal)];
    readonly Dictionary<string, DraftRecord> drafts = [with(StringComparer.Ordinal)];
    readonly Dictionary<string, OutboxOpRecord> outbox = [with(StringComparer.Ordinal)];
    readonly Dictionary<string, CalendarRecord> calendars = [with(StringComparer.Ordinal)];
    readonly Dictionary<string, CalendarEventRecord> events = [with(StringComparer.Ordinal)];
    readonly Dictionary<string, AddressBookRecord> books = [with(StringComparer.Ordinal)];
    readonly Dictionary<string, ContactRecord> contacts = [with(StringComparer.Ordinal)];
    readonly Dictionary<string, ScamAssessmentRecord> assessments = [with(StringComparer.Ordinal)];
    readonly Dictionary<string, DomainIntelRecord> domainIntel = [with(StringComparer.OrdinalIgnoreCase)];
    readonly List<ScamBlockedEntry> blocked = [];
    readonly List<ScamTrustedSender> trusted = [];
    readonly List<RemoteImageAllowEntry> remoteAllow = [];
    readonly Dictionary<string, string> cursors = [with(StringComparer.Ordinal)];
    readonly Dictionary<string, string> settings = [with(StringComparer.Ordinal)];
    readonly Dictionary<(string, string, string), AnnotationRecord> annotations = [];
    readonly List<SpecRevisionRecord> revisions = [];
    readonly List<ErrorLogEntry> errors = [];
    long nextErrorId = 1;

    public IReadOnlyList<ErrorLogEntry> Errors => errors;
    public IReadOnlyList<OutboxOpRecord> AllOutboxOps => [.. outbox.Values];

    public Task<IReadOnlyList<AccountRecord>> GetAccountsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<AccountRecord>>([.. accounts.Values]);
    public Task<AccountRecord?> GetAccountAsync(string accountId, CancellationToken ct = default) => Task.FromResult(accounts.GetValueOrDefault(accountId));
    public Task UpsertAccountAsync(AccountRecord account, CancellationToken ct = default) { accounts[account.Id] = account; return Task.CompletedTask; }
    public Task DeleteAccountAsync(string accountId, CancellationToken ct = default) { _ = accounts.Remove(accountId); return Task.CompletedTask; }

    public Task<IReadOnlyList<IdentityRecord>> GetIdentitiesAsync(string accountId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<IdentityRecord>>([.. identities.Values.Where(i => i.AccountId == accountId)]);
    public Task UpsertIdentityAsync(IdentityRecord identity, CancellationToken ct = default) { identities[identity.Id] = identity; return Task.CompletedTask; }
    public Task DeleteIdentityAsync(string identityId, CancellationToken ct = default) { _ = identities.Remove(identityId); return Task.CompletedTask; }

    public Task<IReadOnlyList<MailboxRecord>> GetMailboxesAsync(string accountId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<MailboxRecord>>([.. mailboxes.Values.Where(m => m.AccountId == accountId)]);
    public Task UpsertMailboxesAsync(IReadOnlyList<MailboxRecord> mailboxes, CancellationToken ct = default) { foreach (var m in mailboxes) this.mailboxes[m.Id] = m; return Task.CompletedTask; }
    public Task DeleteMailboxAsync(string mailboxId, CancellationToken ct = default) { _ = mailboxes.Remove(mailboxId); return Task.CompletedTask; }

    public Task<MessageRecord?> GetMessageAsync(string messageId, CancellationToken ct = default) => Task.FromResult(messages.GetValueOrDefault(messageId));
    public Task<IReadOnlyList<MessageRecord>> GetMessagesByThreadAsync(string threadId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<MessageRecord>>([.. messages.Values.Where(m => m.ThreadId == threadId)]);
    public Task UpsertMessagesAsync(IReadOnlyList<MessageRecord> messages, CancellationToken ct = default) { foreach (var m in messages) this.messages[m.Id] = m; return Task.CompletedTask; }
    public Task DeleteMessageAsync(string messageId, CancellationToken ct = default) { _ = messages.Remove(messageId); return Task.CompletedTask; }

    public Task<ThreadRecord?> GetThreadAsync(string threadId, CancellationToken ct = default) => Task.FromResult(threads.GetValueOrDefault(threadId));
    public Task<IReadOnlyList<ThreadRecord>> ListThreadsAsync(string? accountId = null, string? label = null, int limit = 200, int offset = 0, CancellationToken ct = default)
    {
        IEnumerable<ThreadRecord> q = threads.Values;
        if (!string.IsNullOrEmpty(accountId)) q = q.Where(t => t.AccountId == accountId);
        if (!string.IsNullOrEmpty(label)) q = q.Where(t => t.Labels.Contains(label, StringComparer.OrdinalIgnoreCase));
        return Task.FromResult<IReadOnlyList<ThreadRecord>>([.. q.OrderByDescending(t => t.LastMessageAt).Skip(offset).Take(limit)]);
    }
    public Task UpsertThreadsAsync(IReadOnlyList<ThreadRecord> threads, CancellationToken ct = default) { foreach (var t in threads) this.threads[t.Id] = t; return Task.CompletedTask; }
    public Task DeleteThreadAsync(string threadId, CancellationToken ct = default) { _ = threads.Remove(threadId); return Task.CompletedTask; }

    public Task<DraftRecord?> GetDraftAsync(string draftId, CancellationToken ct = default) => Task.FromResult(drafts.GetValueOrDefault(draftId));
    public Task<IReadOnlyList<DraftRecord>> ListDraftsAsync(string? accountId = null, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DraftRecord>>([.. drafts.Values.Where(d => accountId is null || d.AccountId == accountId)]);
    public Task UpsertDraftAsync(DraftRecord draft, CancellationToken ct = default) { drafts[draft.Id] = draft; return Task.CompletedTask; }
    public Task DeleteDraftAsync(string draftId, CancellationToken ct = default) { _ = drafts.Remove(draftId); return Task.CompletedTask; }

    public Task EnqueueOutboxOpAsync(OutboxOpRecord op, CancellationToken ct = default) { outbox[op.Id] = op; return Task.CompletedTask; }
    public Task<IReadOnlyList<OutboxOpRecord>> GetPendingOutboxOpsAsync(string? accountId = null, int limit = 100, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<OutboxOpRecord>>([.. outbox.Values
            .Where(o => o.Status == "pending" && (accountId is null || o.AccountId == accountId))
            .OrderBy(o => o.CreatedAt)
            .Take(limit)]);
    public Task UpdateOutboxOpAsync(OutboxOpRecord op, CancellationToken ct = default) { outbox[op.Id] = op; return Task.CompletedTask; }
    public Task DeleteOutboxOpAsync(string opId, CancellationToken ct = default) { _ = outbox.Remove(opId); return Task.CompletedTask; }

    public Task<IReadOnlyList<CalendarRecord>> GetCalendarsAsync(string? accountId = null, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<CalendarRecord>>([.. calendars.Values.Where(c => accountId is null || c.AccountId == accountId)]);
    public Task UpsertCalendarAsync(CalendarRecord calendar, CancellationToken ct = default) { calendars[calendar.Id] = calendar; return Task.CompletedTask; }
    public Task DeleteCalendarAsync(string calendarId, CancellationToken ct = default) { _ = calendars.Remove(calendarId); return Task.CompletedTask; }
    public Task<IReadOnlyList<CalendarEventRecord>> GetCalendarEventsAsync(DateTimeOffset start, DateTimeOffset end, string? calendarId = null, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<CalendarEventRecord>>([.. events.Values.Where(e => e.End >= start && e.Start <= end && (calendarId is null || e.CalendarId == calendarId))]);
    public Task UpsertCalendarEventsAsync(IReadOnlyList<CalendarEventRecord> events, CancellationToken ct = default) { foreach (var e in events) this.events[e.Id] = e; return Task.CompletedTask; }
    public Task DeleteCalendarEventAsync(string eventId, CancellationToken ct = default) { _ = events.Remove(eventId); return Task.CompletedTask; }

    public Task<IReadOnlyList<AddressBookRecord>> GetAddressBooksAsync(string? accountId = null, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<AddressBookRecord>>([.. books.Values.Where(b => accountId is null || b.AccountId == accountId)]);
    public Task UpsertAddressBookAsync(AddressBookRecord addressBook, CancellationToken ct = default) { books[addressBook.Id] = addressBook; return Task.CompletedTask; }
    public Task DeleteAddressBookAsync(string addressBookId, CancellationToken ct = default) { _ = books.Remove(addressBookId); return Task.CompletedTask; }
    public Task<IReadOnlyList<ContactRecord>> GetContactsAsync(string? addressBookId = null, int limit = 500, int offset = 0, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<ContactRecord>>([.. contacts.Values.Skip(offset).Take(limit)]);
    public Task<IReadOnlyList<ContactRecord>> SearchContactsAsync(string query, int limit = 50, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<ContactRecord>>([.. contacts.Values.Where(c => c.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) || c.Emails.Any(e => e.Contains(query, StringComparison.OrdinalIgnoreCase))).Take(limit)]);
    public Task UpsertContactsAsync(IReadOnlyList<ContactRecord> contacts, CancellationToken ct = default) { foreach (var c in contacts) this.contacts[c.Id] = c; return Task.CompletedTask; }
    public Task DeleteContactAsync(string contactId, CancellationToken ct = default) { _ = contacts.Remove(contactId); return Task.CompletedTask; }

    public Task<ScamAssessmentRecord?> GetScamAssessmentAsync(string messageId, CancellationToken ct = default) => Task.FromResult(assessments.GetValueOrDefault(messageId));
    public Task UpsertScamAssessmentAsync(ScamAssessmentRecord assessment, CancellationToken ct = default) { assessments[assessment.MessageId] = assessment; return Task.CompletedTask; }
    public Task<IReadOnlyList<ScamAssessmentRecord>> ListScamAssessmentsAsync(int limit = 200, int offset = 0, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<ScamAssessmentRecord>>([.. assessments.Values.Skip(offset).Take(limit)]);
    public Task<DomainIntelRecord?> GetDomainIntelAsync(string domain, CancellationToken ct = default) => Task.FromResult(domainIntel.GetValueOrDefault(domain));
    public Task UpsertDomainIntelAsync(DomainIntelRecord intel, CancellationToken ct = default) { domainIntel[intel.Domain] = intel; return Task.CompletedTask; }

    public Task<IReadOnlyList<ScamBlockedEntry>> GetBlockedEntriesAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<ScamBlockedEntry>>([.. blocked]);
    public Task UpsertBlockedEntryAsync(ScamBlockedEntry entry, CancellationToken ct = default)
    {
        _ = blocked.RemoveAll(b => string.Equals(b.Kind, entry.Kind, StringComparison.OrdinalIgnoreCase) && string.Equals(b.Value, entry.Value, StringComparison.OrdinalIgnoreCase));
        blocked.Add(entry);
        return Task.CompletedTask;
    }
    public Task DeleteBlockedEntryAsync(string kind, string value, CancellationToken ct = default)
    {
        _ = blocked.RemoveAll(b => string.Equals(b.Kind, kind, StringComparison.OrdinalIgnoreCase) && string.Equals(b.Value, value, StringComparison.OrdinalIgnoreCase));
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<ScamTrustedSender>> GetTrustedSendersAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<ScamTrustedSender>>([.. trusted]);
    public Task UpsertTrustedSenderAsync(ScamTrustedSender sender, CancellationToken ct = default)
    {
        _ = trusted.RemoveAll(t => string.Equals(t.SenderEmail, sender.SenderEmail, StringComparison.OrdinalIgnoreCase));
        trusted.Add(sender);
        return Task.CompletedTask;
    }
    public Task DeleteTrustedSenderAsync(string senderEmail, CancellationToken ct = default)
    {
        _ = trusted.RemoveAll(t => string.Equals(t.SenderEmail, senderEmail, StringComparison.OrdinalIgnoreCase));
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<RemoteImageAllowEntry>> GetRemoteImageAllowlistAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<RemoteImageAllowEntry>>([.. remoteAllow]);
    public Task<bool> IsRemoteImageAllowedAsync(string kind, string value, CancellationToken ct = default) =>
        Task.FromResult(remoteAllow.Any(e => string.Equals(e.Kind, kind, StringComparison.OrdinalIgnoreCase) && string.Equals(e.Value, value, StringComparison.OrdinalIgnoreCase)));
    public Task UpsertRemoteImageAllowEntryAsync(RemoteImageAllowEntry entry, CancellationToken ct = default)
    {
        _ = remoteAllow.RemoveAll(e => string.Equals(e.Kind, entry.Kind, StringComparison.OrdinalIgnoreCase) && string.Equals(e.Value, entry.Value, StringComparison.OrdinalIgnoreCase));
        remoteAllow.Add(entry);
        return Task.CompletedTask;
    }
    public Task DeleteRemoteImageAllowEntryAsync(string kind, string value, CancellationToken ct = default)
    {
        _ = remoteAllow.RemoveAll(e => string.Equals(e.Kind, kind, StringComparison.OrdinalIgnoreCase) && string.Equals(e.Value, value, StringComparison.OrdinalIgnoreCase));
        return Task.CompletedTask;
    }

    public Task<string?> GetSyncCursorAsync(string accountId, string scope, CancellationToken ct = default) => Task.FromResult(cursors.GetValueOrDefault($"{accountId}:{scope}"));
    public Task SetSyncCursorAsync(string accountId, string scope, string cursor, CancellationToken ct = default) { cursors[$"{accountId}:{scope}"] = cursor; return Task.CompletedTask; }

    public Task<string?> GetSettingAsync(string key, CancellationToken ct = default) => Task.FromResult(settings.GetValueOrDefault(key));
    public Task SetSettingAsync(string key, string value, CancellationToken ct = default) { settings[key] = value; return Task.CompletedTask; }
    public Task DeleteSettingAsync(string key, CancellationToken ct = default) { _ = settings.Remove(key); return Task.CompletedTask; }
    public Task<IReadOnlyDictionary<string, string>> GetAllSettingsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>(settings));

    public Task<AnnotationRecord?> GetAnnotationAsync(string entityType, string entityId, string @namespace, CancellationToken ct = default) => Task.FromResult(annotations.GetValueOrDefault((entityType, entityId, @namespace)));
    public Task<IReadOnlyList<AnnotationRecord>> GetAnnotationsAsync(string entityType, string entityId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<AnnotationRecord>>([.. annotations.Values.Where(a => a.EntityType == entityType && a.EntityId == entityId)]);
    public Task UpsertAnnotationAsync(AnnotationRecord annotation, CancellationToken ct = default) { annotations[(annotation.EntityType, annotation.EntityId, annotation.Namespace)] = annotation; return Task.CompletedTask; }
    public Task DeleteAnnotationAsync(string entityType, string entityId, string @namespace, CancellationToken ct = default) { _ = annotations.Remove((entityType, entityId, @namespace)); return Task.CompletedTask; }

    public Task<SpecRevisionRecord?> GetActiveSpecRevisionAsync(CancellationToken ct = default) => Task.FromResult(revisions.LastOrDefault(r => r.IsActive));
    public Task<IReadOnlyList<SpecRevisionRecord>> ListSpecRevisionsAsync(int limit = 50, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<SpecRevisionRecord>>([.. revisions.Take(limit)]);
    public Task AddSpecRevisionAsync(SpecRevisionRecord revision, CancellationToken ct = default) { revisions.Add(revision); return Task.CompletedTask; }
    public Task SetActiveSpecRevisionAsync(string revisionId, CancellationToken ct = default)
    {
        for (int i = 0; i < revisions.Count; i++)
            revisions[i] = revisions[i] with { IsActive = revisions[i].Id == revisionId };
        return Task.CompletedTask;
    }

    public Task AddErrorLogAsync(ErrorLogEntry entry, CancellationToken ct = default) { errors.Add(entry with { Id = nextErrorId++ }); return Task.CompletedTask; }
    public Task<IReadOnlyList<ErrorLogEntry>> ListErrorLogsAsync(int limit = 200, int offset = 0, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<ErrorLogEntry>>([.. errors.Skip(offset).Take(limit)]);
    public Task ClearErrorLogsAsync(CancellationToken ct = default) { errors.Clear(); return Task.CompletedTask; }

    public Task<SyncableStateSnapshot> ExportSyncableStateAsync(DateTimeOffset? since = null, CancellationToken ct = default) => Task.FromResult(new SyncableStateSnapshot());
    public Task MergeSyncableStateAsync(SyncableStateSnapshot snapshot, CancellationToken ct = default) => Task.CompletedTask;
}
