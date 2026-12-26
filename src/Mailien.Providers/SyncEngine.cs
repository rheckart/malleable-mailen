using System.Text.Json;
using Mailien.Domain;
using Mailien.Domain.Contracts;

namespace Mailien.Providers;

public sealed record OutboxMutationPayload(
    MailMutationRequest Request,
    IReadOnlyList<MessageRecord> PreviousMessages,
    IReadOnlyList<ThreadRecord> PreviousThreads);

public sealed record SyncEngineEventArgs(string AccountId, string Kind, string? Detail = null);

public sealed class SyncEngine : ISyncEngine
{
    public const int DefaultMaxAttempts = 5;

    private readonly ILocalStore _store;
    private readonly Dictionary<string, IMailProvider> _providers;
    private readonly Dictionary<string, ICalendarProvider> _calendarProviders;
    private readonly Dictionary<string, IContactsProvider> _contactsProviders;
    private readonly ISecretStore? _secrets;
    private readonly TimeProvider _time;
    private readonly int _maxAttempts;
    private readonly TimeSpan _baseRetryDelay;

    public event EventHandler<SyncEngineEventArgs>? DataChanged;
    public event EventHandler<SyncEngineEventArgs>? SyncCompleted;
    public event EventHandler<SyncEngineEventArgs>? SyncFailed;
    public event EventHandler<SyncEngineEventArgs>? ErrorLogged;
    public event EventHandler<OutboxFlushResult>? OutboxFlushed;

    public SyncEngine(
        ILocalStore store,
        IEnumerable<IMailProvider> providers,
        TimeProvider? timeProvider = null,
        int maxAttempts = DefaultMaxAttempts,
        TimeSpan? baseRetryDelay = null,
        IEnumerable<ICalendarProvider>? calendarProviders = null,
        IEnumerable<IContactsProvider>? contactsProviders = null,
        ISecretStore? secrets = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        ArgumentNullException.ThrowIfNull(providers);
        _providers = providers.ToDictionary(p => p.ProviderKind, p => p, StringComparer.OrdinalIgnoreCase);
        _calendarProviders = calendarProviders?.ToDictionary(p => p.ProviderKind, p => p, StringComparer.OrdinalIgnoreCase)
            ?? new Dictionary<string, ICalendarProvider>(StringComparer.OrdinalIgnoreCase);
        _contactsProviders = contactsProviders?.ToDictionary(p => p.ProviderKind, p => p, StringComparer.OrdinalIgnoreCase)
            ?? new Dictionary<string, IContactsProvider>(StringComparer.OrdinalIgnoreCase);
        _secrets = secrets;
        _time = timeProvider ?? TimeProvider.System;
        _maxAttempts = Math.Max(1, maxAttempts);
        _baseRetryDelay = baseRetryDelay ?? TimeSpan.FromSeconds(15);
    }

    public async Task<bool> HasProviderForAccountAsync(AccountRecord account, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        return await TryResolveMailProviderAsync(account, ct).ConfigureAwait(false) is not null;
    }

    public async Task<string> SendMessageAsync(string accountId, SendMessageRequest request, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentNullException.ThrowIfNull(request);

        var account = await _store.GetAccountAsync(accountId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Account '{accountId}' not found.");

        var provider = await TryResolveMailProviderAsync(account, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"No mail provider registered for kind '{account.Provider}'.");

        var sentId = await provider.SendMessageAsync(account, request, ct).ConfigureAwait(false);
        DataChanged?.Invoke(this, new SyncEngineEventArgs(accountId, "sent", sentId));
        return sentId;
    }

    public async Task<(bool Ok, string Message)> TestAccountConnectionAsync(AccountRecord account, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        var provider = await TryResolveMailProviderAsync(account, ct).ConfigureAwait(false);
        if (provider is null)
            return (false, $"No mail provider registered for kind '{account.Provider}'.");

        try
        {
            var ok = await provider.TestConnectionAsync(account, ct).ConfigureAwait(false);
            return ok
                ? (true, $"Connected via {provider.ProviderKind} for {account.Email}.")
                : (false, $"Connection test failed for {account.Email} ({provider.ProviderKind}).");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, $"Connection test failed: {ex.Message}");
        }
    }

    public async Task<ProviderSyncResult> SyncAccountAsync(string accountId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        var account = await _store.GetAccountAsync(accountId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Account '{accountId}' not found.");

        var provider = await TryResolveMailProviderAsync(account, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"No mail provider registered for kind '{account.Provider}'.");

        // 1. Flush pending outbox ops first (best-effort) so optimistic local edits aren't clobbered.
        var pendingOps = await _store.GetPendingOutboxOpsAsync(accountId, limit: 100, ct).ConfigureAwait(false);
        if (pendingOps.Count > 0)
        {
            try
            {
                await FlushOutboxAsync(accountId, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await LogErrorAsync("outbox_preflush", accountId, $"Outbox pre-flush skipped: {ex.Message}", ex.GetType().Name, ct, "warning").ConfigureAwait(false);
            }
        }

        // 2. Sync mail.
        var cursor = await _store.GetSyncCursorAsync(accountId, "mail", ct).ConfigureAwait(false);
        try
        {
            var result = await provider.SyncAsync(account, cursor, ct).ConfigureAwait(false);

            if (result.Mailboxes.Count > 0)
                await _store.UpsertMailboxesAsync(result.Mailboxes, ct).ConfigureAwait(false);
            if (result.Messages.Count > 0)
                await _store.UpsertMessagesAsync(result.Messages, ct).ConfigureAwait(false);
            if (result.Threads.Count > 0)
                await _store.UpsertThreadsAsync(result.Threads, ct).ConfigureAwait(false);

            foreach (var delId in result.DeletedMessageIds)
                await _store.DeleteMessageAsync(delId, ct).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(result.NextCursor))
                await _store.SetSyncCursorAsync(accountId, "mail", result.NextCursor, ct).ConfigureAwait(false);

            // 3. Best-effort identities / SendAs aliases sync.
            if (provider is FastmailJmapProvider jmap)
            {
                try
                {
                    var identities = await jmap.GetIdentitiesAsync(account, ct).ConfigureAwait(false);
                    foreach (var identity in identities)
                        await _store.UpsertIdentityAsync(identity, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    await LogErrorAsync("identity_sync", accountId, $"Identity sync warning: {ex.Message}", ex.GetType().Name, ct, "warning").ConfigureAwait(false);
                }
            }
            else if (provider is GmailApiProvider gmail)
            {
                try
                {
                    var identities = await gmail.GetSendAsIdentitiesAsync(account, ct).ConfigureAwait(false);
                    foreach (var identity in identities)
                        await _store.UpsertIdentityAsync(identity, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    await LogErrorAsync("identity_sync", accountId, $"Identity sync warning: {ex.Message}", ex.GetType().Name, ct, "warning").ConfigureAwait(false);
                }
            }

            // 4. Best-effort calendars sync.
            var calProvider = ResolveCalendarProvider(account, provider);
            if (calProvider is not null)
            {
                try
                {
                    var calCursor = await _store.GetSyncCursorAsync(accountId, "calendar", ct).ConfigureAwait(false);
                    var existingCalendars = (await _store.GetCalendarsAsync(accountId, ct).ConfigureAwait(false))
                        .ToDictionary(c => c.Id, StringComparer.Ordinal);
                    var calResult = await calProvider.SyncCalendarsAsync(account, calCursor, ct).ConfigureAwait(false);
                    foreach (var cal in calResult.Calendars)
                    {
                        var merged = existingCalendars.TryGetValue(cal.Id, out var existing)
                            ? cal with { IsVisible = existing.IsVisible }
                            : cal;
                        await _store.UpsertCalendarAsync(merged, ct).ConfigureAwait(false);
                    }
                    if (calResult.Events.Count > 0)
                        await _store.UpsertCalendarEventsAsync(calResult.Events, ct).ConfigureAwait(false);
                    foreach (var delEventId in calResult.DeletedEventIds)
                        await _store.DeleteCalendarEventAsync(delEventId, ct).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(calResult.NextCursor))
                        await _store.SetSyncCursorAsync(accountId, "calendar", calResult.NextCursor, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    await LogErrorAsync("calendar_sync", accountId, $"Calendar sync warning: {ex.Message}", ex.GetType().Name, ct, "warning").ConfigureAwait(false);
                }
            }

            // 5. Best-effort contacts sync.
            var contactsProvider = ResolveContactsProvider(account, provider);
            if (contactsProvider is not null)
            {
                try
                {
                    var contactsCursor = await _store.GetSyncCursorAsync(accountId, "contacts", ct).ConfigureAwait(false);
                    var contactsResult = await contactsProvider.SyncContactsAsync(account, contactsCursor, ct).ConfigureAwait(false);
                    foreach (var book in contactsResult.AddressBooks)
                        await _store.UpsertAddressBookAsync(book, ct).ConfigureAwait(false);
                    if (contactsResult.Contacts.Count > 0)
                        await _store.UpsertContactsAsync(contactsResult.Contacts, ct).ConfigureAwait(false);
                    foreach (var delContactId in contactsResult.DeletedContactIds)
                        await _store.DeleteContactAsync(delContactId, ct).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(contactsResult.NextCursor))
                        await _store.SetSyncCursorAsync(accountId, "contacts", contactsResult.NextCursor, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    await LogErrorAsync("contacts_sync", accountId, $"Contacts sync warning: {ex.Message}", ex.GetType().Name, ct, "warning").ConfigureAwait(false);
                }
            }

            var now = _time.GetUtcNow();
            await _store.UpsertAccountAsync(account with { LastSyncedAt = now, LastError = null, UpdatedAt = now }, ct).ConfigureAwait(false);

            var evt = new SyncEngineEventArgs(accountId, "sync", $"Synced {result.Messages.Count} messages");
            SyncCompleted?.Invoke(this, evt);
            DataChanged?.Invoke(this, evt);
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var now = _time.GetUtcNow();
            await _store.UpsertAccountAsync(account with { LastError = ex.Message, UpdatedAt = now }, ct).ConfigureAwait(false);
            await LogErrorAsync("sync", accountId, ex.Message, ex.GetType().Name, ct).ConfigureAwait(false);
            SyncFailed?.Invoke(this, new SyncEngineEventArgs(accountId, "sync_failed", ex.Message));
            throw;
        }
    }

    public async Task SyncAllAccountsAsync(CancellationToken ct = default)
    {
        var accounts = await _store.GetAccountsAsync(ct).ConfigureAwait(false);
        foreach (var account in accounts)
        {
            if (!account.Enabled || await TryResolveMailProviderAsync(account, ct).ConfigureAwait(false) is null)
                continue;
            try
            {
                await SyncAccountAsync(account.Id, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Error already logged and surfaced via SyncFailed; continue syncing remaining accounts.
            }
        }
    }

    public async Task EnqueueMutationAsync(MailMutationRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.MessageIds.Count == 0)
            return;

        // Snapshot prior state for deterministic rollback if the server rejects the mutation.
        var prevMessages = new List<MessageRecord>();
        var affectedThreadIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var msgId in request.MessageIds)
        {
            var msg = await _store.GetMessageAsync(msgId, ct).ConfigureAwait(false);
            if (msg is not null)
            {
                prevMessages.Add(msg);
                if (!string.IsNullOrEmpty(msg.ThreadId))
                    affectedThreadIds.Add(msg.ThreadId);
            }
        }
        if (!string.IsNullOrEmpty(request.ThreadId))
            affectedThreadIds.Add(request.ThreadId);

        var prevThreads = new List<ThreadRecord>();
        foreach (var tid in affectedThreadIds)
        {
            var th = await _store.GetThreadAsync(tid, ct).ConfigureAwait(false);
            if (th is not null)
                prevThreads.Add(th);
        }

        // Apply optimistic local mutation immediately.
        await ApplyOptimisticLocalAsync(request, prevMessages, prevThreads, ct).ConfigureAwait(false);

        var now = _time.GetUtcNow();
        var payload = new OutboxMutationPayload(request, prevMessages, prevThreads);
        var op = new OutboxOpRecord(
            Id: Guid.NewGuid().ToString("N"),
            AccountId: request.AccountId,
            Kind: request.Kind,
            PayloadJson: JsonSerializer.Serialize(payload),
            Status: "pending",
            Attempts: 0,
            LastError: null,
            CreatedAt: now,
            UpdatedAt: now,
            NextAttemptAt: now);

        await _store.EnqueueOutboxOpAsync(op, ct).ConfigureAwait(false);
        DataChanged?.Invoke(this, new SyncEngineEventArgs(request.AccountId, "optimistic_mutation", request.Kind));
    }

    public async Task<OutboxFlushResult> FlushOutboxAsync(string? accountId = null, CancellationToken ct = default)
    {
        var pending = await _store.GetPendingOutboxOpsAsync(accountId, limit: 100, ct).ConfigureAwait(false);
        var now = _time.GetUtcNow();
        var succeeded = 0;
        var failed = 0;
        var remaining = 0;

        foreach (var op in pending)
        {
            if (op.NextAttemptAt.HasValue && op.NextAttemptAt.Value > now)
            {
                remaining++;
                continue;
            }

            OutboxMutationPayload? payload;
            try
            {
                payload = JsonSerializer.Deserialize<OutboxMutationPayload>(op.PayloadJson);
            }
            catch (JsonException ex)
            {
                await _store.DeleteOutboxOpAsync(op.Id, ct).ConfigureAwait(false);
                await LogErrorAsync("outbox", op.AccountId, $"Malformed outbox payload: {ex.Message}", op.Id, ct).ConfigureAwait(false);
                failed++;
                continue;
            }

            if (payload is null)
            {
                await _store.DeleteOutboxOpAsync(op.Id, ct).ConfigureAwait(false);
                failed++;
                continue;
            }

            var account = await _store.GetAccountAsync(op.AccountId, ct).ConfigureAwait(false);
            var provider = account is not null
                ? await TryResolveMailProviderAsync(account, ct).ConfigureAwait(false)
                : null;
            if (account is null || provider is null)
            {
                await RollbackAndFailOpAsync(op, payload, $"No provider available for account '{op.AccountId}'.", ct).ConfigureAwait(false);
                failed++;
                continue;
            }

            try
            {
                await provider.ApplyMutationAsync(account, payload.Request, ct).ConfigureAwait(false);
                await _store.DeleteOutboxOpAsync(op.Id, ct).ConfigureAwait(false);
                succeeded++;
            }
            catch (Exception ex) when (IsTransient(ex))
            {
                var nextAttempts = op.Attempts + 1;
                if (nextAttempts >= _maxAttempts)
                {
                    await RollbackAndFailOpAsync(op with { Attempts = nextAttempts }, payload, $"Exceeded max retry attempts ({_maxAttempts}): {ex.Message}", ct).ConfigureAwait(false);
                    failed++;
                }
                else
                {
                    var backoffSeconds = Math.Pow(2, nextAttempts - 1);
                    var nextAttemptAt = _time.GetUtcNow() + TimeSpan.FromTicks((long)(_baseRetryDelay.Ticks * backoffSeconds));
                    await _store.UpdateOutboxOpAsync(op with
                    {
                        Status = "pending",
                        Attempts = nextAttempts,
                        LastError = ex.Message,
                        UpdatedAt = _time.GetUtcNow(),
                        NextAttemptAt = nextAttemptAt
                    }, ct).ConfigureAwait(false);
                    await LogErrorAsync("outbox_retry", op.AccountId, $"Transient error (attempt {nextAttempts}/{_maxAttempts}): {ex.Message}", op.Id, ct, "warning").ConfigureAwait(false);
                    failed++;
                    remaining++;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Permanent server rejection or auth failure: roll back optimistic local state and log error.
                await RollbackAndFailOpAsync(op with { Attempts = op.Attempts + 1 }, payload, ex.Message, ct).ConfigureAwait(false);
                failed++;
            }
        }

        var result = new OutboxFlushResult(succeeded, failed, remaining);
        OutboxFlushed?.Invoke(this, result);
        return result;
    }

    private async Task ApplyOptimisticLocalAsync(
        MailMutationRequest request,
        IReadOnlyList<MessageRecord> messages,
        IReadOnlyList<ThreadRecord> threads,
        CancellationToken ct)
    {
        if (request.Kind == MailMutationKind.PermanentDelete)
        {
            foreach (var msg in messages)
                await _store.DeleteMessageAsync(msg.Id, ct).ConfigureAwait(false);
            foreach (var th in threads)
            {
                var remaining = await _store.GetMessagesByThreadAsync(th.Id, ct).ConfigureAwait(false);
                if (remaining.Count == 0)
                    await _store.DeleteThreadAsync(th.Id, ct).ConfigureAwait(false);
            }
            return;
        }

        var updatedMsgs = messages.Select(m => MutateMessageLocal(m, request)).ToList();
        if (updatedMsgs.Count > 0)
            await _store.UpsertMessagesAsync(updatedMsgs, ct).ConfigureAwait(false);

        var updatedThreads = new List<ThreadRecord>();
        foreach (var th in threads)
        {
            var thMsgs = await _store.GetMessagesByThreadAsync(th.Id, ct).ConfigureAwait(false);
            if (thMsgs.Count == 0)
            {
                updatedThreads.Add(MutateThreadFallback(th, request));
                continue;
            }
            var latest = thMsgs.OrderByDescending(m => m.Date).First();
            updatedThreads.Add(th with
            {
                UnreadCount = thMsgs.Count(m => !m.IsRead),
                IsStarred = thMsgs.Any(m => m.IsStarred),
                HasAttachments = thMsgs.Any(m => m.Attachments.Count > 0),
                LastMessageAt = latest.Date,
                Labels = thMsgs.SelectMany(m => m.Labels).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            });
        }
        if (updatedThreads.Count > 0)
            await _store.UpsertThreadsAsync(updatedThreads, ct).ConfigureAwait(false);
    }

    private static MessageRecord MutateMessageLocal(MessageRecord msg, MailMutationRequest req)
    {
        var labels = msg.Labels.ToList();
        switch (req.Kind)
        {
            case MailMutationKind.MarkRead:
                return msg with { IsRead = true };
            case MailMutationKind.MarkUnread:
                return msg with { IsRead = false };
            case MailMutationKind.Star:
                return msg with { IsStarred = true };
            case MailMutationKind.Unstar:
                return msg with { IsStarred = false };
            case MailMutationKind.AddLabel:
                if (!string.IsNullOrWhiteSpace(req.Label) && !labels.Contains(req.Label, StringComparer.OrdinalIgnoreCase))
                    labels.Add(req.Label);
                return msg with { Labels = labels };
            case MailMutationKind.RemoveLabel:
                if (!string.IsNullOrWhiteSpace(req.Label))
                    labels.RemoveAll(l => string.Equals(l, req.Label, StringComparison.OrdinalIgnoreCase));
                return msg with { Labels = labels };
            case MailMutationKind.Archive:
                labels.RemoveAll(l => string.Equals(l, "inbox", StringComparison.OrdinalIgnoreCase));
                if (labels.Count == 0)
                    labels.Add("archive");
                return msg with { Labels = labels };
            case MailMutationKind.Trash:
                return msg with { Labels = ["trash"] };
            case MailMutationKind.MoveToMailbox:
                return msg with { Labels = !string.IsNullOrWhiteSpace(req.MailboxId) ? [req.MailboxId] : labels };
            default:
                return msg;
        }
    }

    private static ThreadRecord MutateThreadFallback(ThreadRecord th, MailMutationRequest req)
    {
        var labels = th.Labels.ToList();
        switch (req.Kind)
        {
            case MailMutationKind.MarkRead: return th with { UnreadCount = 0 };
            case MailMutationKind.MarkUnread: return th with { UnreadCount = Math.Max(1, th.MessageCount) };
            case MailMutationKind.Star: return th with { IsStarred = true };
            case MailMutationKind.Unstar: return th with { IsStarred = false };
            case MailMutationKind.Archive:
                labels.RemoveAll(l => string.Equals(l, "inbox", StringComparison.OrdinalIgnoreCase));
                if (labels.Count == 0) labels.Add("archive");
                return th with { Labels = labels };
            case MailMutationKind.Trash: return th with { Labels = ["trash"] };
            default: return th;
        }
    }

    private async Task RollbackAndFailOpAsync(
        OutboxOpRecord op,
        OutboxMutationPayload payload,
        string errorMessage,
        CancellationToken ct)
    {
        // Restore prior messages and threads captured before optimistic mutation.
        if (payload.PreviousMessages.Count > 0)
            await _store.UpsertMessagesAsync(payload.PreviousMessages, ct).ConfigureAwait(false);
        if (payload.PreviousThreads.Count > 0)
            await _store.UpsertThreadsAsync(payload.PreviousThreads, ct).ConfigureAwait(false);

        await _store.UpdateOutboxOpAsync(op with
        {
            Status = "failed",
            LastError = errorMessage,
            UpdatedAt = _time.GetUtcNow(),
            NextAttemptAt = null
        }, ct).ConfigureAwait(false);

        await LogErrorAsync("outbox_rejected", op.AccountId, $"Mutation '{op.Kind}' rejected and rolled back: {errorMessage}", op.Id, ct).ConfigureAwait(false);
        DataChanged?.Invoke(this, new SyncEngineEventArgs(op.AccountId, "rollback", op.Kind));
    }

    private async Task LogErrorAsync(string scope, string accountId, string message, string? detail, CancellationToken ct, string severity = "error")
    {
        await _store.AddErrorLogAsync(new ErrorLogEntry(
            Id: 0,
            Scope: scope,
            Message: message,
            Detail: detail,
            CreatedAt: _time.GetUtcNow(),
            AccountId: accountId,
            Severity: severity), ct).ConfigureAwait(false);
        ErrorLogged?.Invoke(this, new SyncEngineEventArgs(accountId, scope, message));
    }

    private async Task<IMailProvider?> TryResolveMailProviderAsync(AccountRecord account, CancellationToken ct)
    {
        var raw = account.Provider?.Trim() ?? string.Empty;
        if (string.Equals(raw, "gmail", StringComparison.OrdinalIgnoreCase)
            && _secrets is not null
            && _providers.TryGetValue(AccountSecretKeys.GmailOAuth, out var gmailOAuth)
            && await AccountSecretKeys.HasOAuthTokenAsync(_secrets, account.Id, ct).ConfigureAwait(false))
        {
            return gmailOAuth;
        }

        if (_providers.TryGetValue(raw, out var direct))
            return direct;

        var canonical = await AccountSecretKeys.ResolveMailProviderKindAsync(
            raw, account.Id, _secrets, _providers.Keys, ct).ConfigureAwait(false);
        return _providers.GetValueOrDefault(canonical);
    }

    private ICalendarProvider? ResolveCalendarProvider(AccountRecord account, IMailProvider mailProvider)
    {
        var mailKind = AccountSecretKeys.CanonicalizeMailProvider(mailProvider.ProviderKind);
        if (mailKind == AccountSecretKeys.GmailOAuth
            && _calendarProviders.TryGetValue(AccountSecretKeys.GoogleCalendar, out var googleCal))
        {
            return googleCal;
        }

        if ((account.SupportsCalDav
             || AccountSecretKeys.IsFastmailAccount(account)
             || string.Equals(account.Provider?.Trim(), AccountSecretKeys.CalDav, StringComparison.OrdinalIgnoreCase))
            && _calendarProviders.TryGetValue(AccountSecretKeys.CalDav, out var calDav))
        {
            return calDav;
        }

        return null;
    }

    private IContactsProvider? ResolveContactsProvider(AccountRecord account, IMailProvider mailProvider)
    {
        var mailKind = AccountSecretKeys.CanonicalizeMailProvider(mailProvider.ProviderKind);
        if (mailKind == AccountSecretKeys.GmailOAuth
            && _contactsProviders.TryGetValue(AccountSecretKeys.GoogleContacts, out var googleContacts))
        {
            return googleContacts;
        }

        if ((account.SupportsCardDav
             || AccountSecretKeys.IsFastmailAccount(account)
             || string.Equals(account.Provider?.Trim(), AccountSecretKeys.CardDav, StringComparison.OrdinalIgnoreCase))
            && _contactsProviders.TryGetValue(AccountSecretKeys.CardDav, out var cardDav))
        {
            return cardDav;
        }

        return null;
    }

    private static bool IsTransient(Exception ex) =>
        ex is ProviderTransientException or HttpRequestException or TimeoutException;
}
