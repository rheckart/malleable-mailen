using System.Net;
using System.Text;
using Mailien.Domain;
using Mailien.Domain.Contracts;
using Microsoft.Extensions.AI;

namespace Mailien.Providers.Tests;

internal sealed class MockHttpMessageHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;
    public List<RecordedRequest> Requests { get; } = [];

    public sealed record RecordedRequest(HttpMethod Method, Uri Uri, string Body, string? AuthHeader);

    public MockHttpMessageHandler(Func<HttpRequestMessage, string, HttpResponseMessage> syncHandler)
        : this(async (req, ct) =>
        {
            var body = req.Content is null ? string.Empty : await req.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return syncHandler(req, body);
        })
    {
    }

    public MockHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
    {
        _handler = handler;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        Requests.Add(new RecordedRequest(request.Method, request.RequestUri!, body, request.Headers.Authorization?.ToString()));
        return await _handler(request, cancellationToken).ConfigureAwait(false);
    }

    public static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static HttpResponseMessage XmlResponse(string xml, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(xml, Encoding.UTF8, "application/xml") };
}

internal sealed class FakeChatClient : IChatClient
{
    private readonly Func<IEnumerable<ChatMessage>, ChatResponse> _responder;
    public int CallCount { get; private set; }

    public FakeChatClient(Func<IEnumerable<ChatMessage>, ChatResponse> responder) => _responder = responder;

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        CallCount++;
        return Task.FromResult(_responder(messages));
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }
}

internal sealed class FakeMailProvider : IMailProvider
{
    public string ProviderKind { get; }
    public Func<AccountRecord, string?, CancellationToken, Task<ProviderSyncResult>>? OnSync { get; set; }
    public Func<AccountRecord, MailMutationRequest, CancellationToken, Task>? OnMutate { get; set; }
    public List<MailMutationRequest> Mutations { get; } = [];

    public FakeMailProvider(string providerKind = "fake_mail") => ProviderKind = providerKind;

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

internal sealed class FakeLocalStore : ILocalStore
{
    private readonly Dictionary<string, AccountRecord> _accounts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IdentityRecord> _identities = new(StringComparer.Ordinal);
    private readonly Dictionary<string, MailboxRecord> _mailboxes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, MessageRecord> _messages = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ThreadRecord> _threads = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DraftRecord> _drafts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, OutboxOpRecord> _outbox = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CalendarRecord> _calendars = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CalendarEventRecord> _events = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AddressBookRecord> _books = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ContactRecord> _contacts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ScamAssessmentRecord> _assessments = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DomainIntelRecord> _domainIntel = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ScamBlockedEntry> _blocked = [];
    private readonly List<ScamTrustedSender> _trusted = [];
    private readonly List<RemoteImageAllowEntry> _remoteAllow = [];
    private readonly Dictionary<string, string> _cursors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _settings = new(StringComparer.Ordinal);
    private readonly Dictionary<(string, string, string), AnnotationRecord> _annotations = new();
    private readonly List<SpecRevisionRecord> _revisions = [];
    private readonly List<ErrorLogEntry> _errors = [];
    private long _nextErrorId = 1;

    public IReadOnlyList<ErrorLogEntry> Errors => _errors;
    public IReadOnlyList<OutboxOpRecord> AllOutboxOps => _outbox.Values.ToList();

    public Task<IReadOnlyList<AccountRecord>> GetAccountsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<AccountRecord>>(_accounts.Values.ToList());
    public Task<AccountRecord?> GetAccountAsync(string accountId, CancellationToken ct = default) => Task.FromResult(_accounts.GetValueOrDefault(accountId));
    public Task UpsertAccountAsync(AccountRecord account, CancellationToken ct = default) { _accounts[account.Id] = account; return Task.CompletedTask; }
    public Task DeleteAccountAsync(string accountId, CancellationToken ct = default) { _accounts.Remove(accountId); return Task.CompletedTask; }

    public Task<IReadOnlyList<IdentityRecord>> GetIdentitiesAsync(string accountId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<IdentityRecord>>(_identities.Values.Where(i => i.AccountId == accountId).ToList());
    public Task UpsertIdentityAsync(IdentityRecord identity, CancellationToken ct = default) { _identities[identity.Id] = identity; return Task.CompletedTask; }
    public Task DeleteIdentityAsync(string identityId, CancellationToken ct = default) { _identities.Remove(identityId); return Task.CompletedTask; }

    public Task<IReadOnlyList<MailboxRecord>> GetMailboxesAsync(string accountId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<MailboxRecord>>(_mailboxes.Values.Where(m => m.AccountId == accountId).ToList());
    public Task UpsertMailboxesAsync(IReadOnlyList<MailboxRecord> mailboxes, CancellationToken ct = default) { foreach (var m in mailboxes) _mailboxes[m.Id] = m; return Task.CompletedTask; }
    public Task DeleteMailboxAsync(string mailboxId, CancellationToken ct = default) { _mailboxes.Remove(mailboxId); return Task.CompletedTask; }

    public Task<MessageRecord?> GetMessageAsync(string messageId, CancellationToken ct = default) => Task.FromResult(_messages.GetValueOrDefault(messageId));
    public Task<IReadOnlyList<MessageRecord>> GetMessagesByThreadAsync(string threadId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<MessageRecord>>(_messages.Values.Where(m => m.ThreadId == threadId).ToList());
    public Task UpsertMessagesAsync(IReadOnlyList<MessageRecord> messages, CancellationToken ct = default) { foreach (var m in messages) _messages[m.Id] = m; return Task.CompletedTask; }
    public Task DeleteMessageAsync(string messageId, CancellationToken ct = default) { _messages.Remove(messageId); return Task.CompletedTask; }

    public Task<ThreadRecord?> GetThreadAsync(string threadId, CancellationToken ct = default) => Task.FromResult(_threads.GetValueOrDefault(threadId));
    public Task<IReadOnlyList<ThreadRecord>> ListThreadsAsync(string? accountId = null, string? label = null, int limit = 200, int offset = 0, CancellationToken ct = default)
    {
        IEnumerable<ThreadRecord> q = _threads.Values;
        if (!string.IsNullOrEmpty(accountId)) q = q.Where(t => t.AccountId == accountId);
        if (!string.IsNullOrEmpty(label)) q = q.Where(t => t.Labels.Contains(label, StringComparer.OrdinalIgnoreCase));
        return Task.FromResult<IReadOnlyList<ThreadRecord>>(q.OrderByDescending(t => t.LastMessageAt).Skip(offset).Take(limit).ToList());
    }
    public Task UpsertThreadsAsync(IReadOnlyList<ThreadRecord> threads, CancellationToken ct = default) { foreach (var t in threads) _threads[t.Id] = t; return Task.CompletedTask; }
    public Task DeleteThreadAsync(string threadId, CancellationToken ct = default) { _threads.Remove(threadId); return Task.CompletedTask; }

    public Task<DraftRecord?> GetDraftAsync(string draftId, CancellationToken ct = default) => Task.FromResult(_drafts.GetValueOrDefault(draftId));
    public Task<IReadOnlyList<DraftRecord>> ListDraftsAsync(string? accountId = null, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DraftRecord>>(_drafts.Values.Where(d => accountId is null || d.AccountId == accountId).ToList());
    public Task UpsertDraftAsync(DraftRecord draft, CancellationToken ct = default) { _drafts[draft.Id] = draft; return Task.CompletedTask; }
    public Task DeleteDraftAsync(string draftId, CancellationToken ct = default) { _drafts.Remove(draftId); return Task.CompletedTask; }

    public Task EnqueueOutboxOpAsync(OutboxOpRecord op, CancellationToken ct = default) { _outbox[op.Id] = op; return Task.CompletedTask; }
    public Task<IReadOnlyList<OutboxOpRecord>> GetPendingOutboxOpsAsync(string? accountId = null, int limit = 100, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<OutboxOpRecord>>(_outbox.Values
            .Where(o => o.Status == "pending" && (accountId is null || o.AccountId == accountId))
            .OrderBy(o => o.CreatedAt)
            .Take(limit)
            .ToList());
    public Task UpdateOutboxOpAsync(OutboxOpRecord op, CancellationToken ct = default) { _outbox[op.Id] = op; return Task.CompletedTask; }
    public Task DeleteOutboxOpAsync(string opId, CancellationToken ct = default) { _outbox.Remove(opId); return Task.CompletedTask; }

    public Task<IReadOnlyList<CalendarRecord>> GetCalendarsAsync(string? accountId = null, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<CalendarRecord>>(_calendars.Values.Where(c => accountId is null || c.AccountId == accountId).ToList());
    public Task UpsertCalendarAsync(CalendarRecord calendar, CancellationToken ct = default) { _calendars[calendar.Id] = calendar; return Task.CompletedTask; }
    public Task DeleteCalendarAsync(string calendarId, CancellationToken ct = default) { _calendars.Remove(calendarId); return Task.CompletedTask; }
    public Task<IReadOnlyList<CalendarEventRecord>> GetCalendarEventsAsync(DateTimeOffset start, DateTimeOffset end, string? calendarId = null, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<CalendarEventRecord>>(_events.Values.Where(e => e.End >= start && e.Start <= end && (calendarId is null || e.CalendarId == calendarId)).ToList());
    public Task UpsertCalendarEventsAsync(IReadOnlyList<CalendarEventRecord> events, CancellationToken ct = default) { foreach (var e in events) _events[e.Id] = e; return Task.CompletedTask; }
    public Task DeleteCalendarEventAsync(string eventId, CancellationToken ct = default) { _events.Remove(eventId); return Task.CompletedTask; }

    public Task<IReadOnlyList<AddressBookRecord>> GetAddressBooksAsync(string? accountId = null, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<AddressBookRecord>>(_books.Values.Where(b => accountId is null || b.AccountId == accountId).ToList());
    public Task UpsertAddressBookAsync(AddressBookRecord addressBook, CancellationToken ct = default) { _books[addressBook.Id] = addressBook; return Task.CompletedTask; }
    public Task DeleteAddressBookAsync(string addressBookId, CancellationToken ct = default) { _books.Remove(addressBookId); return Task.CompletedTask; }
    public Task<IReadOnlyList<ContactRecord>> GetContactsAsync(string? addressBookId = null, int limit = 500, int offset = 0, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<ContactRecord>>(_contacts.Values.Skip(offset).Take(limit).ToList());
    public Task<IReadOnlyList<ContactRecord>> SearchContactsAsync(string query, int limit = 50, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<ContactRecord>>(_contacts.Values.Where(c => c.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) || c.Emails.Any(e => e.Contains(query, StringComparison.OrdinalIgnoreCase))).Take(limit).ToList());
    public Task UpsertContactsAsync(IReadOnlyList<ContactRecord> contacts, CancellationToken ct = default) { foreach (var c in contacts) _contacts[c.Id] = c; return Task.CompletedTask; }
    public Task DeleteContactAsync(string contactId, CancellationToken ct = default) { _contacts.Remove(contactId); return Task.CompletedTask; }

    public Task<ScamAssessmentRecord?> GetScamAssessmentAsync(string messageId, CancellationToken ct = default) => Task.FromResult(_assessments.GetValueOrDefault(messageId));
    public Task UpsertScamAssessmentAsync(ScamAssessmentRecord assessment, CancellationToken ct = default) { _assessments[assessment.MessageId] = assessment; return Task.CompletedTask; }
    public Task<IReadOnlyList<ScamAssessmentRecord>> ListScamAssessmentsAsync(int limit = 200, int offset = 0, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<ScamAssessmentRecord>>(_assessments.Values.Skip(offset).Take(limit).ToList());
    public Task<DomainIntelRecord?> GetDomainIntelAsync(string domain, CancellationToken ct = default) => Task.FromResult(_domainIntel.GetValueOrDefault(domain));
    public Task UpsertDomainIntelAsync(DomainIntelRecord intel, CancellationToken ct = default) { _domainIntel[intel.Domain] = intel; return Task.CompletedTask; }

    public Task<IReadOnlyList<ScamBlockedEntry>> GetBlockedEntriesAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<ScamBlockedEntry>>(_blocked.ToList());
    public Task UpsertBlockedEntryAsync(ScamBlockedEntry entry, CancellationToken ct = default)
    {
        _blocked.RemoveAll(b => string.Equals(b.Kind, entry.Kind, StringComparison.OrdinalIgnoreCase) && string.Equals(b.Value, entry.Value, StringComparison.OrdinalIgnoreCase));
        _blocked.Add(entry);
        return Task.CompletedTask;
    }
    public Task DeleteBlockedEntryAsync(string kind, string value, CancellationToken ct = default)
    {
        _blocked.RemoveAll(b => string.Equals(b.Kind, kind, StringComparison.OrdinalIgnoreCase) && string.Equals(b.Value, value, StringComparison.OrdinalIgnoreCase));
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<ScamTrustedSender>> GetTrustedSendersAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<ScamTrustedSender>>(_trusted.ToList());
    public Task UpsertTrustedSenderAsync(ScamTrustedSender sender, CancellationToken ct = default)
    {
        _trusted.RemoveAll(t => string.Equals(t.SenderEmail, sender.SenderEmail, StringComparison.OrdinalIgnoreCase));
        _trusted.Add(sender);
        return Task.CompletedTask;
    }
    public Task DeleteTrustedSenderAsync(string senderEmail, CancellationToken ct = default)
    {
        _trusted.RemoveAll(t => string.Equals(t.SenderEmail, senderEmail, StringComparison.OrdinalIgnoreCase));
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<RemoteImageAllowEntry>> GetRemoteImageAllowlistAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<RemoteImageAllowEntry>>(_remoteAllow.ToList());
    public Task<bool> IsRemoteImageAllowedAsync(string kind, string value, CancellationToken ct = default) =>
        Task.FromResult(_remoteAllow.Any(e => string.Equals(e.Kind, kind, StringComparison.OrdinalIgnoreCase) && string.Equals(e.Value, value, StringComparison.OrdinalIgnoreCase)));
    public Task UpsertRemoteImageAllowEntryAsync(RemoteImageAllowEntry entry, CancellationToken ct = default)
    {
        _remoteAllow.RemoveAll(e => string.Equals(e.Kind, entry.Kind, StringComparison.OrdinalIgnoreCase) && string.Equals(e.Value, entry.Value, StringComparison.OrdinalIgnoreCase));
        _remoteAllow.Add(entry);
        return Task.CompletedTask;
    }
    public Task DeleteRemoteImageAllowEntryAsync(string kind, string value, CancellationToken ct = default)
    {
        _remoteAllow.RemoveAll(e => string.Equals(e.Kind, kind, StringComparison.OrdinalIgnoreCase) && string.Equals(e.Value, value, StringComparison.OrdinalIgnoreCase));
        return Task.CompletedTask;
    }

    public Task<string?> GetSyncCursorAsync(string accountId, string scope, CancellationToken ct = default) => Task.FromResult(_cursors.GetValueOrDefault($"{accountId}:{scope}"));
    public Task SetSyncCursorAsync(string accountId, string scope, string cursor, CancellationToken ct = default) { _cursors[$"{accountId}:{scope}"] = cursor; return Task.CompletedTask; }

    public Task<string?> GetSettingAsync(string key, CancellationToken ct = default) => Task.FromResult(_settings.GetValueOrDefault(key));
    public Task SetSettingAsync(string key, string value, CancellationToken ct = default) { _settings[key] = value; return Task.CompletedTask; }
    public Task DeleteSettingAsync(string key, CancellationToken ct = default) { _settings.Remove(key); return Task.CompletedTask; }
    public Task<IReadOnlyDictionary<string, string>> GetAllSettingsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>(_settings));

    public Task<AnnotationRecord?> GetAnnotationAsync(string entityType, string entityId, string @namespace, CancellationToken ct = default) => Task.FromResult(_annotations.GetValueOrDefault((entityType, entityId, @namespace)));
    public Task<IReadOnlyList<AnnotationRecord>> GetAnnotationsAsync(string entityType, string entityId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<AnnotationRecord>>(_annotations.Values.Where(a => a.EntityType == entityType && a.EntityId == entityId).ToList());
    public Task UpsertAnnotationAsync(AnnotationRecord annotation, CancellationToken ct = default) { _annotations[(annotation.EntityType, annotation.EntityId, annotation.Namespace)] = annotation; return Task.CompletedTask; }
    public Task DeleteAnnotationAsync(string entityType, string entityId, string @namespace, CancellationToken ct = default) { _annotations.Remove((entityType, entityId, @namespace)); return Task.CompletedTask; }

    public Task<SpecRevisionRecord?> GetActiveSpecRevisionAsync(CancellationToken ct = default) => Task.FromResult(_revisions.LastOrDefault(r => r.IsActive));
    public Task<IReadOnlyList<SpecRevisionRecord>> ListSpecRevisionsAsync(int limit = 50, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<SpecRevisionRecord>>(_revisions.Take(limit).ToList());
    public Task AddSpecRevisionAsync(SpecRevisionRecord revision, CancellationToken ct = default) { _revisions.Add(revision); return Task.CompletedTask; }
    public Task SetActiveSpecRevisionAsync(string revisionId, CancellationToken ct = default)
    {
        for (var i = 0; i < _revisions.Count; i++)
            _revisions[i] = _revisions[i] with { IsActive = _revisions[i].Id == revisionId };
        return Task.CompletedTask;
    }

    public Task AddErrorLogAsync(ErrorLogEntry entry, CancellationToken ct = default) { _errors.Add(entry with { Id = _nextErrorId++ }); return Task.CompletedTask; }
    public Task<IReadOnlyList<ErrorLogEntry>> ListErrorLogsAsync(int limit = 200, int offset = 0, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<ErrorLogEntry>>(_errors.Skip(offset).Take(limit).ToList());
    public Task ClearErrorLogsAsync(CancellationToken ct = default) { _errors.Clear(); return Task.CompletedTask; }

    public Task<SyncableStateSnapshot> ExportSyncableStateAsync(DateTimeOffset? since = null, CancellationToken ct = default) => Task.FromResult(new SyncableStateSnapshot());
    public Task MergeSyncableStateAsync(SyncableStateSnapshot snapshot, CancellationToken ct = default) => Task.CompletedTask;
}
