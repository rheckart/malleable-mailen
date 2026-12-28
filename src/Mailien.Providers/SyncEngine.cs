using System.Collections.Concurrent;
using System.Text.Json;
using Mailien.Domain;
using Mailien.Domain.Contracts;

namespace Mailien.Providers;

public sealed record OutboxMutationPayload(
    MailMutationRequest Request,
    IReadOnlyList<MessageRecord> PreviousMessages,
    IReadOnlyList<ThreadRecord> PreviousThreads,
    IReadOnlyList<MessageMetadataUpdate>? PreviousMessageMetadata = null);

public sealed class SyncEngineEventArgs(string accountId, string kind, string? detail = null) : EventArgs
{
    public string AccountId { get; } = accountId;
    public string Kind { get; } = kind;
    public string? Detail { get; } = detail;
}

public sealed class NewMessagesArrivedEventArgs(string accountId, IReadOnlyList<MessageRecord> newMessages) : EventArgs
{
    public string AccountId { get; } = accountId;
    public IReadOnlyList<MessageRecord> NewMessages { get; } = newMessages;
}

public sealed class SyncEngine : ISyncEngine
{
    public const int DefaultMaxAttempts = 5;

    readonly ILocalStore store;
    readonly Dictionary<string, IMailProvider> providers;
    readonly Dictionary<string, ICalendarProvider> calendarProviders;
    readonly Dictionary<string, IContactsProvider> contactsProviders;
    readonly ISecretStore? secrets;
    readonly TimeProvider time;
    readonly int maxAttempts;
    readonly TimeSpan baseRetryDelay;
    readonly ConcurrentDictionary<string, SemaphoreSlim> accountSyncLocks = new(StringComparer.Ordinal);

    public event EventHandler<SyncEngineEventArgs>? DataChanged;
    public event EventHandler<SyncEngineEventArgs>? SyncCompleted;
    public event EventHandler<SyncEngineEventArgs>? SyncFailed;
    public event EventHandler<SyncEngineEventArgs>? ErrorLogged;
    public event EventHandler<OutboxFlushResult>? OutboxFlushed;
    public event EventHandler<NewMessagesArrivedEventArgs>? NewMessagesArrived;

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
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        ArgumentNullException.ThrowIfNull(providers);
        this.providers = providers.ToDictionary(p => p.ProviderKind, p => p, StringComparer.OrdinalIgnoreCase);
        this.calendarProviders = calendarProviders?.ToDictionary(p => p.ProviderKind, p => p, StringComparer.OrdinalIgnoreCase)
            ?? [with(StringComparer.OrdinalIgnoreCase)];
        this.contactsProviders = contactsProviders?.ToDictionary(p => p.ProviderKind, p => p, StringComparer.OrdinalIgnoreCase)
            ?? [with(StringComparer.OrdinalIgnoreCase)];
        this.secrets = secrets;
        time = timeProvider ?? TimeProvider.System;
        this.maxAttempts = Math.Max(1, maxAttempts);
        this.baseRetryDelay = baseRetryDelay ?? TimeSpan.FromSeconds(15);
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

        var account = await store.GetAccountAsync(accountId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Account '{accountId}' not found.");

        var provider = await TryResolveMailProviderAsync(account, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"No mail provider registered for kind '{account.Provider}'.");

        string sentId = await provider.SendMessageAsync(account, request, ct).ConfigureAwait(false);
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
            bool ok = await provider.TestConnectionAsync(account, ct).ConfigureAwait(false);
            return ok
                ? (true, $"Connected via {provider.ProviderKind} for {account.Email}.")
                : (false, $"Connection test failed for {account.Email} ({provider.ProviderKind}).");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, $"Connection test failed: {ex.Message}");
        }
    }

    public Task<ProviderSyncResult> SyncAccountAsync(string accountId, CancellationToken ct = default) =>
        SyncAccountAsync(accountId, includeAuxiliary: true, ct);

    public async Task<ProviderSyncResult> SyncAccountAsync(string accountId, bool includeAuxiliary, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        var accountGate = accountSyncLocks.GetOrAdd(accountId, static _ => new SemaphoreSlim(1, 1));
        await accountGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await SyncAccountCoreAsync(accountId, includeAuxiliary, ct).ConfigureAwait(false);
        }
        finally
        {
            _ = accountGate.Release();
        }
    }

    async Task<ProviderSyncResult> SyncAccountCoreAsync(string accountId, bool includeAuxiliary, CancellationToken ct)
    {
        var account = await store.GetAccountAsync(accountId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Account '{accountId}' not found.");

        var provider = await TryResolveMailProviderAsync(account, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"No mail provider registered for kind '{account.Provider}'.");

        // 1. Flush pending outbox ops first (best-effort) so optimistic local edits aren't clobbered.
        var pendingOps = await store.GetPendingOutboxOpsAsync(accountId, limit: 100, ct).ConfigureAwait(false);
        if (pendingOps.Count > 0)
        {
            try
            {
                _ = await FlushOutboxAsync(accountId, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await LogErrorAsync("outbox_preflush", accountId, $"Outbox pre-flush skipped: {ex.Message}", ex.GetType().Name, ct, "warning").ConfigureAwait(false);
            }
        }

        // 2. Sync mail.
        string? cursor = await store.GetSyncCursorAsync(accountId, "mail", ct).ConfigureAwait(false);
        bool hadCursor = !string.IsNullOrWhiteSpace(cursor);
        try
        {
            var result = await provider.SyncAsync(account, cursor, ct).ConfigureAwait(false);

            var newlyArrived = new List<MessageRecord>();
            if (hadCursor && !result.FullSync && result.Messages.Count > 0)
            {
                var seenIds = new HashSet<string>(StringComparer.Ordinal);
                foreach (var msg in result.Messages)
                {
                    if (!seenIds.Add(msg.Id))
                        continue;
                    if (await store.GetMessageAsync(msg.Id, ct).ConfigureAwait(false) is null)
                        newlyArrived.Add(msg);
                }
            }

            if (result.Mailboxes.Count > 0)
                await store.UpsertMailboxesAsync(result.Mailboxes, ct).ConfigureAwait(false);
            if (result.Messages.Count > 0)
                await store.UpsertMessagesAsync(result.Messages, ct).ConfigureAwait(false);
            if (result.Threads.Count > 0)
                await store.UpsertThreadsAsync(result.Threads, ct).ConfigureAwait(false);

            foreach (string delId in result.DeletedMessageIds)
                await store.DeleteMessageAsync(delId, ct).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(result.NextCursor))
                await store.SetSyncCursorAsync(accountId, "mail", result.NextCursor, ct).ConfigureAwait(false);

            if (includeAuxiliary)
            {
                // 3. Best-effort identities / SendAs aliases sync.
                if (provider is FastmailJmapProvider jmap)
                {
                    try
                    {
                        var identities = await jmap.GetIdentitiesAsync(account, ct).ConfigureAwait(false);
                        foreach (var identity in identities)
                            await store.UpsertIdentityAsync(identity, ct).ConfigureAwait(false);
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
                            await store.UpsertIdentityAsync(identity, ct).ConfigureAwait(false);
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
                        string? calCursor = await store.GetSyncCursorAsync(accountId, "calendar", ct).ConfigureAwait(false);
                        var existingCalendars = (await store.GetCalendarsAsync(accountId, ct).ConfigureAwait(false))
                            .ToDictionary(c => c.Id, StringComparer.Ordinal);
                        var calResult = await calProvider.SyncCalendarsAsync(account, calCursor, ct).ConfigureAwait(false);
                        foreach (var cal in calResult.Calendars)
                        {
                            var merged = existingCalendars.TryGetValue(cal.Id, out var existing)
                                ? cal with { IsVisible = existing.IsVisible }
                                : cal;
                            await store.UpsertCalendarAsync(merged, ct).ConfigureAwait(false);
                        }
                        if (calResult.Events.Count > 0)
                            await store.UpsertCalendarEventsAsync(calResult.Events, ct).ConfigureAwait(false);
                        foreach (string delEventId in calResult.DeletedEventIds)
                            await store.DeleteCalendarEventAsync(delEventId, ct).ConfigureAwait(false);
                        if (!string.IsNullOrWhiteSpace(calResult.NextCursor))
                            await store.SetSyncCursorAsync(accountId, "calendar", calResult.NextCursor, ct).ConfigureAwait(false);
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
                        string? contactsCursor = await store.GetSyncCursorAsync(accountId, "contacts", ct).ConfigureAwait(false);
                        var contactsResult = await contactsProvider.SyncContactsAsync(account, contactsCursor, ct).ConfigureAwait(false);
                        foreach (var book in contactsResult.AddressBooks)
                            await store.UpsertAddressBookAsync(book, ct).ConfigureAwait(false);
                        if (contactsResult.Contacts.Count > 0)
                            await store.UpsertContactsAsync(contactsResult.Contacts, ct).ConfigureAwait(false);
                        foreach (string delContactId in contactsResult.DeletedContactIds)
                            await store.DeleteContactAsync(delContactId, ct).ConfigureAwait(false);
                        if (!string.IsNullOrWhiteSpace(contactsResult.NextCursor))
                            await store.SetSyncCursorAsync(accountId, "contacts", contactsResult.NextCursor, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        await LogErrorAsync("contacts_sync", accountId, $"Contacts sync warning: {ex.Message}", ex.GetType().Name, ct, "warning").ConfigureAwait(false);
                    }
                }
            }

            var now = time.GetUtcNow();
            await store.UpsertAccountAsync(account with { LastSyncedAt = now, LastError = null, UpdatedAt = now }, ct).ConfigureAwait(false);

            if (newlyArrived.Count > 0)
                NewMessagesArrived?.Invoke(this, new NewMessagesArrivedEventArgs(accountId, newlyArrived));

            var evt = new SyncEngineEventArgs(accountId, "sync", $"Synced {result.Messages.Count} messages");
            SyncCompleted?.Invoke(this, evt);
            DataChanged?.Invoke(this, evt);
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var now = time.GetUtcNow();
            await store.UpsertAccountAsync(account with { LastError = ex.Message, UpdatedAt = now }, ct).ConfigureAwait(false);
            await LogErrorAsync("sync", accountId, ex.Message, ex.GetType().Name, ct).ConfigureAwait(false);
            SyncFailed?.Invoke(this, new SyncEngineEventArgs(accountId, "sync_failed", ex.Message));
            throw;
        }
    }

    public Task SyncAllAccountsAsync(CancellationToken ct = default) =>
        SyncAllAccountsAsync(includeAuxiliary: true, ct);

    public async Task SyncAllAccountsAsync(bool includeAuxiliary, CancellationToken ct = default)
    {
        var accounts = await store.GetAccountsAsync(ct).ConfigureAwait(false);
        foreach (var account in accounts)
        {
            if (!account.Enabled || await TryResolveMailProviderAsync(account, ct).ConfigureAwait(false) is null)
                continue;
            try
            {
                _ = await SyncAccountAsync(account.Id, includeAuxiliary, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Error already logged and surfaced via SyncFailed; continue syncing remaining accounts.
            }
        }
    }

    public async Task<int> SyncAllAccountsMailOnlyAsync(CancellationToken ct = default)
    {
        int totalNew = 0;
        void OnNewMessages(object? _, NewMessagesArrivedEventArgs e) =>
            Interlocked.Add(ref totalNew, e.NewMessages.Count);

        NewMessagesArrived += OnNewMessages;
        try
        {
            await SyncAllAccountsAsync(includeAuxiliary: false, ct).ConfigureAwait(false);
        }
        finally
        {
            NewMessagesArrived -= OnNewMessages;
        }
        return totalNew;
    }

    public async Task EnqueueMutationAsync(MailMutationRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.MessageIds.Count == 0)
            return;

        // Snapshot prior state for deterministic rollback if the server rejects the mutation.
        var affectedThreadIds = new HashSet<string>(StringComparer.Ordinal);
        OutboxMutationPayload payload;

        if (request.Kind == MailMutationKind.PermanentDelete)
        {
            var prevMessages = new List<MessageRecord>();
            foreach (string msgId in request.MessageIds)
            {
                var msg = await store.GetMessageAsync(msgId, ct).ConfigureAwait(false);
                if (msg is not null)
                {
                    prevMessages.Add(msg);
                    if (!string.IsNullOrEmpty(msg.ThreadId))
                        _ = affectedThreadIds.Add(msg.ThreadId);
                }
            }
            if (!string.IsNullOrEmpty(request.ThreadId))
                _ = affectedThreadIds.Add(request.ThreadId);

            var prevThreads = new List<ThreadRecord>();
            foreach (string tid in affectedThreadIds)
            {
                var th = await store.GetThreadAsync(tid, ct).ConfigureAwait(false);
                if (th is not null)
                    prevThreads.Add(th);
            }

            await ApplyOptimisticLocalAsync(request, prevMessages, prevThreads, ct).ConfigureAwait(false);
            payload = new OutboxMutationPayload(request, prevMessages, prevThreads);
        }
        else
        {
            var prevMeta = await store.GetMessageMetadataAsync(request.MessageIds, ct).ConfigureAwait(false);
            var threadsWithMessages = new HashSet<string>(StringComparer.Ordinal);
            foreach (var meta in prevMeta)
            {
                if (!string.IsNullOrEmpty(meta.ThreadId))
                {
                    _ = affectedThreadIds.Add(meta.ThreadId);
                    _ = threadsWithMessages.Add(meta.ThreadId);
                }
            }
            if (!string.IsNullOrEmpty(request.ThreadId))
                _ = affectedThreadIds.Add(request.ThreadId);

            var prevThreads = new List<ThreadRecord>();
            var fallbackThreads = new List<ThreadRecord>();
            foreach (string tid in affectedThreadIds)
            {
                var th = await store.GetThreadAsync(tid, ct).ConfigureAwait(false);
                if (th is not null)
                {
                    prevThreads.Add(th);
                    if (!threadsWithMessages.Contains(tid))
                        fallbackThreads.Add(MutateThreadFallback(th, request));
                }
            }

            var updatedMeta = prevMeta.Select(m => MutateMetadataLocal(m, request)).ToList();
            await store.UpdateMessagesMetadataAsync(updatedMeta, fallbackThreads, ct).ConfigureAwait(false);
            payload = new OutboxMutationPayload(request, [], prevThreads, prevMeta);
        }

        var now = time.GetUtcNow();
        var op = new OutboxOpRecord(
            Id: Guid.NewGuid().ToString("N"),
            AccountId: request.AccountId,
            Kind: request.Kind,
            PayloadJson: JsonSerializer.Serialize(payload, ProvidersJsonContext.Default.OutboxMutationPayload),
            Status: "pending",
            Attempts: 0,
            LastError: null,
            CreatedAt: now,
            UpdatedAt: now,
            NextAttemptAt: now);

        await store.EnqueueOutboxOpAsync(op, ct).ConfigureAwait(false);
        DataChanged?.Invoke(this, new SyncEngineEventArgs(request.AccountId, "optimistic_mutation", request.Kind));
    }

    public async Task<OutboxFlushResult> FlushOutboxAsync(string? accountId = null, CancellationToken ct = default)
    {
        var pending = await store.GetPendingOutboxOpsAsync(accountId, limit: 100, ct).ConfigureAwait(false);
        var now = time.GetUtcNow();
        int succeeded = 0;
        int failed = 0;
        int remaining = 0;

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
                payload = JsonSerializer.Deserialize(op.PayloadJson, ProvidersJsonContext.Default.OutboxMutationPayload);
            }
            catch (JsonException ex)
            {
                await store.DeleteOutboxOpAsync(op.Id, ct).ConfigureAwait(false);
                await LogErrorAsync("outbox", op.AccountId, $"Malformed outbox payload: {ex.Message}", op.Id, ct).ConfigureAwait(false);
                failed++;
                continue;
            }

            if (payload is null)
            {
                await store.DeleteOutboxOpAsync(op.Id, ct).ConfigureAwait(false);
                failed++;
                continue;
            }

            var account = await store.GetAccountAsync(op.AccountId, ct).ConfigureAwait(false);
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
                await store.DeleteOutboxOpAsync(op.Id, ct).ConfigureAwait(false);
                succeeded++;
            }
            catch (Exception ex) when (IsTransient(ex))
            {
                int nextAttempts = op.Attempts + 1;
                if (nextAttempts >= maxAttempts)
                {
                    await RollbackAndFailOpAsync(op with { Attempts = nextAttempts }, payload, $"Exceeded max retry attempts ({maxAttempts}): {ex.Message}", ct).ConfigureAwait(false);
                    failed++;
                }
                else
                {
                    double backoffSeconds = Math.Pow(2, nextAttempts - 1);
                    var nextAttemptAt = time.GetUtcNow() + TimeSpan.FromTicks((long)(baseRetryDelay.Ticks * backoffSeconds));
                    await store.UpdateOutboxOpAsync(op with
                    {
                        Status = "pending",
                        Attempts = nextAttempts,
                        LastError = ex.Message,
                        UpdatedAt = time.GetUtcNow(),
                        NextAttemptAt = nextAttemptAt
                    }, ct).ConfigureAwait(false);
                    await LogErrorAsync("outbox_retry", op.AccountId, $"Transient error (attempt {nextAttempts}/{maxAttempts}): {ex.Message}", op.Id, ct, "warning").ConfigureAwait(false);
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

    async Task ApplyOptimisticLocalAsync(
        MailMutationRequest request,
        IReadOnlyList<MessageRecord> messages,
        IReadOnlyList<ThreadRecord> threads,
        CancellationToken ct)
    {
        if (request.Kind == MailMutationKind.PermanentDelete)
        {
            foreach (var msg in messages)
                await store.DeleteMessageAsync(msg.Id, ct).ConfigureAwait(false);
            foreach (var th in threads)
            {
                var remaining = await store.GetMessagesByThreadAsync(th.Id, ct).ConfigureAwait(false);
                if (remaining.Count == 0)
                    await store.DeleteThreadAsync(th.Id, ct).ConfigureAwait(false);
            }
            return;
        }

        var updatedMsgs = messages.Select(m => MutateMessageLocal(m, request)).ToList();
        if (updatedMsgs.Count > 0)
            await store.UpsertMessagesAsync(updatedMsgs, ct).ConfigureAwait(false);

        var updatedThreads = new List<ThreadRecord>();
        foreach (var th in threads)
        {
            var thMsgs = await store.GetMessagesByThreadAsync(th.Id, ct).ConfigureAwait(false);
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
                Labels = [.. thMsgs.SelectMany(m => m.Labels).Distinct(StringComparer.OrdinalIgnoreCase)]
            });
        }
        if (updatedThreads.Count > 0)
            await store.UpsertThreadsAsync(updatedThreads, ct).ConfigureAwait(false);
    }

    static MessageRecord MutateMessageLocal(MessageRecord msg, MailMutationRequest req)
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
                    _ = labels.RemoveAll(l => string.Equals(l, req.Label, StringComparison.OrdinalIgnoreCase));
                return msg with { Labels = labels };
            case MailMutationKind.Archive:
                _ = labels.RemoveAll(l => string.Equals(l, "inbox", StringComparison.OrdinalIgnoreCase));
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

    static MessageMetadataUpdate MutateMetadataLocal(MessageMetadataUpdate meta, MailMutationRequest req)
    {
        var labels = meta.Labels.ToList();
        switch (req.Kind)
        {
            case MailMutationKind.MarkRead:
                return meta with { IsRead = true };
            case MailMutationKind.MarkUnread:
                return meta with { IsRead = false };
            case MailMutationKind.Star:
                return meta with { IsStarred = true };
            case MailMutationKind.Unstar:
                return meta with { IsStarred = false };
            case MailMutationKind.AddLabel:
                if (!string.IsNullOrWhiteSpace(req.Label) && !labels.Contains(req.Label, StringComparer.OrdinalIgnoreCase))
                    labels.Add(req.Label);
                return meta with { Labels = labels };
            case MailMutationKind.RemoveLabel:
                if (!string.IsNullOrWhiteSpace(req.Label))
                    _ = labels.RemoveAll(l => string.Equals(l, req.Label, StringComparison.OrdinalIgnoreCase));
                return meta with { Labels = labels };
            case MailMutationKind.Archive:
                _ = labels.RemoveAll(l => string.Equals(l, "inbox", StringComparison.OrdinalIgnoreCase));
                if (labels.Count == 0)
                    labels.Add("archive");
                return meta with { Labels = labels };
            case MailMutationKind.Trash:
                return meta with { Labels = ["trash"] };
            case MailMutationKind.MoveToMailbox:
                return meta with { Labels = !string.IsNullOrWhiteSpace(req.MailboxId) ? [req.MailboxId] : labels };
            default:
                return meta;
        }
    }

    static ThreadRecord MutateThreadFallback(ThreadRecord th, MailMutationRequest req)
    {
        var labels = th.Labels.ToList();
        switch (req.Kind)
        {
            case MailMutationKind.MarkRead: return th with { UnreadCount = 0 };
            case MailMutationKind.MarkUnread: return th with { UnreadCount = Math.Max(1, th.MessageCount) };
            case MailMutationKind.Star: return th with { IsStarred = true };
            case MailMutationKind.Unstar: return th with { IsStarred = false };
            case MailMutationKind.Archive:
                _ = labels.RemoveAll(l => string.Equals(l, "inbox", StringComparison.OrdinalIgnoreCase));
                if (labels.Count == 0) labels.Add("archive");
                return th with { Labels = labels };
            case MailMutationKind.Trash: return th with { Labels = ["trash"] };
            default: return th;
        }
    }

    async Task RollbackAndFailOpAsync(
        OutboxOpRecord op,
        OutboxMutationPayload payload,
        string errorMessage,
        CancellationToken ct)
    {
        // Restore prior messages and threads captured before optimistic mutation.
        if (payload.PreviousMessages.Count > 0)
            await store.UpsertMessagesAsync(payload.PreviousMessages, ct).ConfigureAwait(false);
        else if (payload.PreviousMessageMetadata is { Count: > 0 })
            await store.UpdateMessagesMetadataAsync(payload.PreviousMessageMetadata, payload.PreviousThreads, ct).ConfigureAwait(false);
        if (payload.PreviousThreads.Count > 0)
            await store.UpsertThreadsAsync(payload.PreviousThreads, ct).ConfigureAwait(false);

        await store.UpdateOutboxOpAsync(op with
        {
            Status = "failed",
            LastError = errorMessage,
            UpdatedAt = time.GetUtcNow(),
            NextAttemptAt = null
        }, ct).ConfigureAwait(false);

        await LogErrorAsync("outbox_rejected", op.AccountId, $"Mutation '{op.Kind}' rejected and rolled back: {errorMessage}", op.Id, ct).ConfigureAwait(false);
        DataChanged?.Invoke(this, new SyncEngineEventArgs(op.AccountId, "rollback", op.Kind));
    }

    async Task LogErrorAsync(string scope, string accountId, string message, string? detail, CancellationToken ct, string severity = "error")
    {
        await store.AddErrorLogAsync(new ErrorLogEntry(
            Id: 0,
            Scope: scope,
            Message: message,
            Detail: detail,
            CreatedAt: time.GetUtcNow(),
            AccountId: accountId,
            Severity: severity), ct).ConfigureAwait(false);
        ErrorLogged?.Invoke(this, new SyncEngineEventArgs(accountId, scope, message));
    }

    async Task<IMailProvider?> TryResolveMailProviderAsync(AccountRecord account, CancellationToken ct)
    {
        string raw = account.Provider?.Trim() ?? string.Empty;
        if (string.Equals(raw, "gmail", StringComparison.OrdinalIgnoreCase)
            && secrets is not null
            && providers.TryGetValue(AccountSecretKeys.GmailOAuth, out var gmailOAuth)
            && await AccountSecretKeys.HasOAuthTokenAsync(secrets, account.Id, ct).ConfigureAwait(false))
        {
            return gmailOAuth;
        }

        if (providers.TryGetValue(raw, out var direct))
            return direct;

        string canonical = await AccountSecretKeys.ResolveMailProviderKindAsync(
            raw, account.Id, secrets, providers.Keys, ct).ConfigureAwait(false);
        return providers.GetValueOrDefault(canonical);
    }

    ICalendarProvider? ResolveCalendarProvider(AccountRecord account, IMailProvider mailProvider)
    {
        string mailKind = AccountSecretKeys.CanonicalizeMailProvider(mailProvider.ProviderKind);
        if (mailKind == AccountSecretKeys.GmailOAuth
            && calendarProviders.TryGetValue(AccountSecretKeys.GoogleCalendar, out var googleCal))
        {
            return googleCal;
        }

        return (account.SupportsCalDav
             || AccountSecretKeys.IsFastmailAccount(account)
             || string.Equals(account.Provider?.Trim(), AccountSecretKeys.CalDav, StringComparison.OrdinalIgnoreCase))
            && calendarProviders.TryGetValue(AccountSecretKeys.CalDav, out var calDav)
            ? calDav
            : null;
    }

    IContactsProvider? ResolveContactsProvider(AccountRecord account, IMailProvider mailProvider)
    {
        string mailKind = AccountSecretKeys.CanonicalizeMailProvider(mailProvider.ProviderKind);
        if (mailKind == AccountSecretKeys.GmailOAuth
            && contactsProviders.TryGetValue(AccountSecretKeys.GoogleContacts, out var googleContacts))
        {
            return googleContacts;
        }

        return (account.SupportsCardDav
             || AccountSecretKeys.IsFastmailAccount(account)
             || string.Equals(account.Provider?.Trim(), AccountSecretKeys.CardDav, StringComparison.OrdinalIgnoreCase))
            && contactsProviders.TryGetValue(AccountSecretKeys.CardDav, out var cardDav)
            ? cardDav
            : null;
    }

    static bool IsTransient(Exception ex) =>
        ex is ProviderTransientException or HttpRequestException or TimeoutException;
}
