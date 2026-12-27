using Mailien.Domain;
using Mailien.Domain.Contracts;
using Mailien.Intelligence;
using Mailien.Providers;
using Mailien.UI.Services;

namespace Mailien.Desktop;

/// <summary>
/// Coordinates OS desktop notifications for newly arrived unread Inbox emails (including 1Password / OTP codes)
/// and routes notification toast actions ("Copy code", "Copy &amp; delete email", "Open") back to the store/UI.
/// </summary>
public sealed class DesktopNotificationCoordinator(
    ILocalStore store,
    SyncEngine syncEngine,
    IDesktopNotificationSink sink,
    IMailienUiDataAdapter dataAdapter) : IDisposable
{
    const int MaxNotifiedHistory = 256;

    readonly ILocalStore store = store ?? throw new ArgumentNullException(nameof(store));
    readonly SyncEngine syncEngine = syncEngine ?? throw new ArgumentNullException(nameof(syncEngine));
    readonly IDesktopNotificationSink sink = sink ?? throw new ArgumentNullException(nameof(sink));
    readonly IMailienUiDataAdapter dataAdapter = dataAdapter ?? throw new ArgumentNullException(nameof(dataAdapter));

    readonly Lock dedupeGate = new();
    readonly HashSet<string> notifiedIds = [with(StringComparer.Ordinal)];
    readonly Queue<string> notifiedOrder = [];
    bool attached;

    public event Action<string, string>? OtpCodeCopiedFromNotification;
    public event Action<string, string>? OtpCopiedAndTrashedFromNotification;
    public event Action<string>? OpenThreadFromNotification;

    public void Attach()
    {
        if (attached)
            return;
        attached = true;
        this.syncEngine.NewMessagesArrived += OnNewMessagesArrived;
        this.sink.OtpCodeCopied += OnSinkOtpCodeCopied;
        this.sink.OtpCopyAndDeleteRequested += OnSinkOtpCopyAndDeleteRequested;
        this.sink.OpenThreadRequested += OnSinkOpenThreadRequested;
    }

    public void Detach()
    {
        if (!attached)
            return;
        attached = false;
        this.syncEngine.NewMessagesArrived -= OnNewMessagesArrived;
        this.sink.OtpCodeCopied -= OnSinkOtpCodeCopied;
        this.sink.OtpCopyAndDeleteRequested -= OnSinkOtpCopyAndDeleteRequested;
        this.sink.OpenThreadRequested -= OnSinkOpenThreadRequested;
    }

    public void Dispose() => Detach();

    void OnNewMessagesArrived(object? sender, NewMessagesArrivedEventArgs e) =>
        _ = HandleNewMessagesAsync(e.NewMessages);

    void OnSinkOtpCodeCopied(string code, string? threadId) =>
        OtpCodeCopiedFromNotification?.Invoke(code, threadId ?? string.Empty);

    void OnSinkOtpCopyAndDeleteRequested(string code, string threadId) =>
        _ = HandleOtpCopyAndDeleteAsync(code, threadId);

    void OnSinkOpenThreadRequested(string threadId) =>
        OpenThreadFromNotification?.Invoke(threadId);

    public async Task HandleNewMessagesAsync(IReadOnlyList<MessageRecord> newMessages, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(newMessages);
        if (newMessages.Count == 0)
            return;

        try
        {
            if (!await AreNotificationsEnabledAsync(ct).ConfigureAwait(false))
                return;

            var blockedEntries = await this.store.GetBlockedEntriesAsync(ct).ConfigureAwait(false);
            var blockedSenders = new HashSet<string>(
                blockedEntries.Where(b => string.Equals(b.Kind, "sender", StringComparison.OrdinalIgnoreCase))
                    .Select(b => b.Value.Trim()),
                StringComparer.OrdinalIgnoreCase);
            var blockedDomains = new HashSet<string>(
                blockedEntries.Where(b => string.Equals(b.Kind, "domain", StringComparison.OrdinalIgnoreCase))
                    .Select(b => b.Value.Trim()),
                StringComparer.OrdinalIgnoreCase);

            var eligible = new List<MessageRecord>();
            foreach (var msg in newMessages.OrderByDescending(m => m.Date))
            {
                if (msg.IsRead)
                    continue;
                if (!UserLabelResolver.IsInInbox(msg.Labels))
                    continue;
                if (msg.Labels.Any(static l =>
                        string.Equals(l, "draft", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(l, "drafts", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }
                if (IsBlockedSender(msg.From.Email, blockedSenders, blockedDomains))
                    continue;
                if (!TryClaimNotificationId(msg.Id))
                    continue;

                eligible.Add(msg);
            }

            if (eligible.Count == 0)
                return;

            foreach (var msg in eligible)
            {
                string code = OtpLensDetector.ExtractCode(msg.Subject, msg.BodyText, msg.BodyHtml, msg.Snippet);
                if (string.IsNullOrWhiteSpace(code))
                    continue;

                string sender = ResolveSenderLabel(msg, "One-time code");
                _ = await this.sink.NotifyOneTimeCodeAsync(sender, msg.Subject, code, msg.ThreadId, ct).ConfigureAwait(false);
                return;
            }

            var latest = eligible[0];
            string summary = eligible.Count == 1
                ? ResolveSenderLabel(latest, "New email")
                : $"{eligible.Count} new emails";
            string body = !string.IsNullOrWhiteSpace(latest.Subject) ? latest.Subject : latest.Snippet;
            _ = await this.sink.NotifyNewMailAsync(summary, body, latest.ThreadId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Keep sync loop resilient if a notification lookup or D-Bus call fails.
        }
    }

    public async Task HandleOtpCopyAndDeleteAsync(string code, string threadId, CancellationToken ct = default)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(threadId))
            {
                var msgs = await this.store.GetMessagesByThreadAsync(threadId, ct).ConfigureAwait(false);
                bool alreadyInTrash = msgs.Count > 0
                    && msgs.All(m => m.Labels.Contains("trash", StringComparer.OrdinalIgnoreCase));
                if (msgs.Count > 0 && !alreadyInTrash)
                    await this.dataAdapter.ApplyThreadActionAsync(threadId, "trash", ct: ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Still notify UI listeners so feedback isn't swallowed silently.
        }

        OtpCopiedAndTrashedFromNotification?.Invoke(code, threadId);
    }

    async Task<bool> AreNotificationsEnabledAsync(CancellationToken ct)
    {
        string? raw = await this.store.GetSettingAsync(LocalDesktopSettingsService.KeyNotificationsEnabled, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(raw))
            return true;

        string trimmed = raw.Trim();
        return !string.Equals(trimmed, "0", StringComparison.Ordinal)
            && !string.Equals(trimmed, "false", StringComparison.OrdinalIgnoreCase);
    }

    bool TryClaimNotificationId(string messageId)
    {
        if (string.IsNullOrWhiteSpace(messageId))
            return true;

        lock (dedupeGate)
        {
            if (!notifiedIds.Add(messageId))
                return false;

            notifiedOrder.Enqueue(messageId);
            while (notifiedOrder.Count > MaxNotifiedHistory)
            {
                string evicted = notifiedOrder.Dequeue();
                _ = notifiedIds.Remove(evicted);
            }
            return true;
        }
    }

    static bool IsBlockedSender(string email, HashSet<string> blockedSenders, HashSet<string> blockedDomains)
    {
        if (string.IsNullOrWhiteSpace(email))
            return false;

        string normalized = email.Trim();
        if (blockedSenders.Contains(normalized))
            return true;

        int at = normalized.LastIndexOf('@');
        if (at >= 0 && at + 1 < normalized.Length)
        {
            string domain = normalized[(at + 1)..].Trim();
            if (blockedDomains.Contains(domain))
                return true;
        }

        return false;
    }

    static string ResolveSenderLabel(MessageRecord msg, string fallback) =>
        !string.IsNullOrWhiteSpace(msg.From.Name)
            ? msg.From.Name.Trim()
            : !string.IsNullOrWhiteSpace(msg.From.Email)
                ? msg.From.Email.Trim()
                : fallback;
}
