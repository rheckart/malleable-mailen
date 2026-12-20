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
        TimeSpan? baseRetryDelay = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        ArgumentNullException.ThrowIfNull(providers);
        _providers = providers.ToDictionary(p => p.ProviderKind, p => p, StringComparer.OrdinalIgnoreCase);
        _time = timeProvider ?? TimeProvider.System;
        _maxAttempts = Math.Max(1, maxAttempts);
        _baseRetryDelay = baseRetryDelay ?? TimeSpan.FromSeconds(15);
    }

    public async Task<ProviderSyncResult> SyncAccountAsync(string accountId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        var account = await _store.GetAccountAsync(accountId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Account '{accountId}' not found.");

        if (!_providers.TryGetValue(account.Provider, out var provider))
            throw new InvalidOperationException($"No mail provider registered for kind '{account.Provider}'.");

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
            if (!account.Enabled || !_providers.ContainsKey(account.Provider))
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
            if (account is null || !_providers.TryGetValue(account.Provider, out var provider))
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

    private static bool IsTransient(Exception ex) =>
        ex is ProviderTransientException or HttpRequestException or TimeoutException;
}
