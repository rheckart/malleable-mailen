using System.Text.RegularExpressions;
using Mailien.Desktop.Components;
using Tmds.DBus.Protocol;

namespace Mailien.Desktop;

public sealed record DesktopNotificationPayload(
    string Summary,
    string Body,
    IReadOnlyList<string> Actions,
    IReadOnlyDictionary<string, object> Hints,
    int ExpireTimeoutMs = 5000,
    string AppIcon = "mailien");

public interface IDesktopNotificationSink
{
    event Action<string, string?>? OtpCodeCopied;
    event Action<string, string>? OtpCopyAndDeleteRequested;
    event Action<string>? OpenThreadRequested;

    Task<bool> NotifyNewMailAsync(
        string summary,
        string body,
        string? threadId = null,
        CancellationToken ct = default);

    Task<bool> NotifyOneTimeCodeAsync(
        string sender,
        string subject,
        string code,
        string? threadId = null,
        CancellationToken ct = default);
}

public sealed partial class LinuxDesktopBridge : IDesktopNotificationSink, IAsyncDisposable
{
    const int MaxTrackedNotifications = 64;
    const string NotificationsService = "org.freedesktop.Notifications";
    const string NotificationsPath = "/org/freedesktop/Notifications";
    const string NotificationsInterface = "org.freedesktop.Notifications";

    readonly Lock trackingGate = new();
    readonly Dictionary<uint, PendingNotification> pendingNotifications = [];
    readonly List<uint> pendingOrder = [];
    readonly SemaphoreSlim signalGate = new(1, 1);

    DBusConnection? connection;
    IDisposable? actionInvokedWatch;
    IDisposable? notificationClosedWatch;
    bool? cachedIsOmarchyServer;
    bool disposed;

    public bool IsConnected => connection is not null;
    public string? LastError { get; private set; }
    public string? LastTrayTooltip { get; private set; }
    public event Action<string>? MailtoRequested;
    public event Action<string, string?>? OtpCodeCopied;
    public event Action<string, string>? OtpCopyAndDeleteRequested;
    public event Action<string>? OpenThreadRequested;

    readonly record struct PendingNotification(string? Code, string? ThreadId, long Token);
    long nextTrackingToken;

    public static bool ShouldSuppressNotifications() =>
        !OperatingSystem.IsLinux()
        || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MAILIEN_DISABLE_NOTIFICATIONS"))
        || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OMARCHY_LOOK_SCREENSHOT"));

    /// <summary>
    /// Mirrors Omarchy's /usr/share/omarchy/shell/plugins/notifications/Detect.js so we omit a
    /// duplicate "Copy code" action only when Omarchy's toast auto-renders one for the code.
    /// </summary>
    public static bool OmarchyDetectMatches(string summary, string body, string code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return false;

        string trimmed = code.Trim();
        if (!MatchesOmarchyCodeShape(trimmed))
            return false;

        string text = $"{summary}\n{body}";
        return OmarchyCodeWordsRegex().IsMatch(text)
            && text.Contains(trimmed, StringComparison.Ordinal);
    }

    public static DesktopNotificationPayload BuildOtpNotification(
        string sender,
        string subject,
        string code,
        bool omarchyAutoCopy)
    {
        string trimmedCode = (code ?? string.Empty).Trim();
        string summary = string.IsNullOrWhiteSpace(sender) ? "One-time code" : sender.Trim();
        string codeLine = $"One-time code: {trimmedCode}";
        string cleanSubject = (subject ?? string.Empty).Trim();
        string body = string.IsNullOrEmpty(cleanSubject) ? codeLine : $"{codeLine}\n{cleanSubject}";

        var actions = new List<string> { "default", "Open" };
        bool relyOnOmarchyCopy = omarchyAutoCopy && OmarchyDetectMatches(summary, body, trimmedCode);
        if (!relyOnOmarchyCopy)
        {
            actions.Add("copy_code");
            actions.Add("Copy code");
        }
        actions.Add("copy_and_delete");
        actions.Add("Copy & delete email");

        var hints = BuildDefaultHints();
        return new DesktopNotificationPayload(
            Summary: summary,
            Body: body,
            Actions: actions,
            Hints: hints,
            ExpireTimeoutMs: 15000,
            AppIcon: "mailien");
    }

    public static DesktopNotificationPayload BuildNewMailNotification(
        string summary,
        string body,
        string? threadId = null)
    {
        string cleanSummary = string.IsNullOrWhiteSpace(summary) ? "New email" : summary.Trim();
        string cleanBody = (body ?? string.Empty).Trim();
        string[] actions = !string.IsNullOrWhiteSpace(threadId) ? ["default", "Open"] : [];
        var hints = BuildDefaultHints();
        return new DesktopNotificationPayload(
            Summary: cleanSummary,
            Body: cleanBody,
            Actions: actions,
            Hints: hints,
            ExpireTimeoutMs: 5000,
            AppIcon: "mailien");
    }

    public async Task<bool> TryConnectAsync(CancellationToken ct = default)
    {
        if (!OperatingSystem.IsLinux())
        {
            LastError = "D-Bus desktop integration is only available on Linux.";
            return false;
        }

        string? sessionAddress = DBusAddress.Session;
        if (string.IsNullOrWhiteSpace(sessionAddress))
        {
            LastError = "No D-Bus session bus address available.";
            return false;
        }

        try
        {
            ct.ThrowIfCancellationRequested();
            if (connection is null)
            {
                var nextConnection = new DBusConnection(sessionAddress);
                await nextConnection.ConnectAsync().ConfigureAwait(false);
                connection = nextConnection;
            }
            LastError = null;
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LastError = ex.Message;
            return false;
        }
    }

    public async Task<bool> IsOmarchyNotificationServerAsync(CancellationToken ct = default)
    {
        if (ShouldSuppressNotifications())
            return false;

        if (cachedIsOmarchyServer.HasValue)
            return cachedIsOmarchyServer.Value;

        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        bool hasDetectJs = File.Exists("/usr/share/omarchy/shell/plugins/notifications/Detect.js")
            || (!string.IsNullOrWhiteSpace(home)
                && File.Exists(Path.Combine(home, ".local/share/omarchy/shell/plugins/notifications/Detect.js")));
        if (!hasDetectJs)
        {
            cachedIsOmarchyServer = false;
            return false;
        }

        if (connection is null && !await TryConnectAsync(ct).ConfigureAwait(false))
            return false;

        try
        {
            var writer = connection!.GetMessageWriter();
            writer.WriteMethodCallHeader(
                destination: NotificationsService,
                path: NotificationsPath,
                @interface: NotificationsInterface,
                member: "GetServerInformation");
            var msg = writer.CreateMessage();
            string serverName = await connection.CallMethodAsync(
                msg,
                static (reply, _) => reply.GetBodyReader().ReadString(),
                readerState: null).ConfigureAwait(false);
            bool isOmarchy = string.Equals(serverName, "quickshell", StringComparison.OrdinalIgnoreCase);
            cachedIsOmarchyServer = isOmarchy;
            return isOmarchy;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LastError = ex.Message;
            return false;
        }
    }

    public Task<bool> ShowNotificationAsync(
        string summary,
        string body,
        int expireTimeoutMs = 5000,
        CancellationToken ct = default)
    {
        var payload = new DesktopNotificationPayload(
            Summary: summary,
            Body: body,
            Actions: [],
            Hints: BuildDefaultHints(),
            ExpireTimeoutMs: expireTimeoutMs,
            AppIcon: "mailien");
        return NotifyAsync(payload, otpCode: null, threadId: null, ct);
    }

    public Task<bool> NotifyNewMailAsync(
        string summary,
        string body,
        string? threadId = null,
        CancellationToken ct = default)
    {
        var payload = BuildNewMailNotification(summary, body, threadId);
        return NotifyAsync(payload, otpCode: null, threadId: threadId, ct);
    }

    public async Task<bool> NotifyOneTimeCodeAsync(
        string sender,
        string subject,
        string code,
        string? threadId = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(code))
            return await NotifyNewMailAsync(sender, subject, threadId, ct).ConfigureAwait(false);

        string trimmedCode = code.Trim();
        bool omarchyAutoCopy = await IsOmarchyNotificationServerAsync(ct).ConfigureAwait(false);
        var payload = BuildOtpNotification(sender, subject, trimmedCode, omarchyAutoCopy);
        return await NotifyAsync(payload, trimmedCode, threadId, ct).ConfigureAwait(false);
    }

    public async Task<bool> NotifyAsync(
        DesktopNotificationPayload payload,
        string? otpCode = null,
        string? threadId = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (ShouldSuppressNotifications())
            return false;

        if (connection is null && !await TryConnectAsync(ct).ConfigureAwait(false))
            return false;

        if (payload.Actions.Count > 0)
            await EnsureSignalWatchersAsync(ct).ConfigureAwait(false);

        try
        {
            var message = BuildNotificationMessage(payload);
            uint notificationId = await connection!.CallMethodAsync(
                message,
                static (reply, _) => reply.GetBodyReader().ReadUInt32(),
                readerState: null).ConfigureAwait(false);

            if (notificationId > 0
                && payload.Actions.Count > 0
                && (!string.IsNullOrWhiteSpace(otpCode) || !string.IsNullOrWhiteSpace(threadId)))
            {
                TrackNotification(notificationId, otpCode, threadId);
            }

            LastError = null;
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LastError = ex.Message;
            return false;
        }
    }

    public void TrackNotification(uint id, string? code, string? threadId)
    {
        if (id == 0)
            return;

        lock (trackingGate)
        {
            long token = ++nextTrackingToken;
            pendingNotifications[id] = new PendingNotification(code, threadId, token);
            _ = pendingOrder.Remove(id);
            pendingOrder.Add(id);
            while (pendingOrder.Count > MaxTrackedNotifications)
            {
                uint oldest = pendingOrder[0];
                pendingOrder.RemoveAt(0);
                _ = pendingNotifications.Remove(oldest);
            }
        }
    }

    public void HandleNotificationAction(uint id, string actionKey)
    {
        PendingNotification entry;
        lock (trackingGate)
        {
            if (!pendingNotifications.TryGetValue(id, out entry))
                return;

            if (string.Equals(actionKey, "copy_and_delete", StringComparison.Ordinal)
                || string.Equals(actionKey, "default", StringComparison.Ordinal))
            {
                _ = pendingNotifications.Remove(id);
                _ = pendingOrder.Remove(id);
            }
        }

        if (string.Equals(actionKey, "copy_code", StringComparison.Ordinal))
        {
            if (!string.IsNullOrWhiteSpace(entry.Code))
            {
                _ = DesktopClipboard.TryCopyText(entry.Code, out _, sensitive: true);
                OtpCodeCopied?.Invoke(entry.Code, entry.ThreadId);
            }
            return;
        }

        if (string.Equals(actionKey, "copy_and_delete", StringComparison.Ordinal))
        {
            if (!string.IsNullOrWhiteSpace(entry.Code))
                _ = DesktopClipboard.TryCopyText(entry.Code, out _, sensitive: true);
            OtpCopyAndDeleteRequested?.Invoke(entry.Code ?? string.Empty, entry.ThreadId ?? string.Empty);
            return;
        }

        if (string.Equals(actionKey, "default", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(entry.ThreadId))
            OpenThreadRequested?.Invoke(entry.ThreadId);
    }

    public void HandleNotificationClosed(uint id, uint reason)
    {
        _ = reason;
        long token;
        lock (trackingGate)
        {
            if (!pendingNotifications.TryGetValue(id, out var entry))
                return;
            token = entry.Token;
        }

        // Delay eviction briefly so any ActionInvoked signal racing right behind NotificationClosed still resolves.
        _ = Task.Run(async () =>
        {
            await Task.Delay(5000).ConfigureAwait(false);
            lock (trackingGate)
            {
                if (pendingNotifications.TryGetValue(id, out var current) && current.Token == token)
                {
                    _ = pendingNotifications.Remove(id);
                    _ = pendingOrder.Remove(id);
                }
            }
        });
    }

    public Task<bool> SetTrayTooltipAsync(string tooltip, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        LastTrayTooltip = tooltip;
        return Task.FromResult(IsConnected);
    }

    public void HandleMailtoUri(string uri)
    {
        if (!string.IsNullOrWhiteSpace(uri) && uri.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
            MailtoRequested?.Invoke(uri);
    }

    async Task EnsureSignalWatchersAsync(CancellationToken ct)
    {
        if (connection is null)
            return;

        await signalGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (connection is null || (actionInvokedWatch is not null && notificationClosedWatch is not null))
                return;

            actionInvokedWatch ??= await connection.WatchSignalAsync(
                sender: null,
                path: NotificationsPath,
                @interface: NotificationsInterface,
                signal: "ActionInvoked",
                reader: static (msg, _) =>
                {
                    var r = msg.GetBodyReader();
                    uint id = r.ReadUInt32();
                    string key = r.ReadString();
                    return (id, key);
                },
                handler: notification =>
                {
                    if (!notification.HasValue)
                        return;
                    try
                    {
                        HandleNotificationAction(notification.Value.id, notification.Value.key);
                    }
                    catch
                    {
                        // Tmds.DBus.Protocol disconnects the bus if a signal handler throws.
                    }
                },
                flags: ObserverFlags.None,
                emitOnCapturedContext: false,
                state: null).ConfigureAwait(false);

            notificationClosedWatch ??= await connection.WatchSignalAsync(
                sender: null,
                path: NotificationsPath,
                @interface: NotificationsInterface,
                signal: "NotificationClosed",
                reader: static (msg, _) =>
                {
                    var r = msg.GetBodyReader();
                    uint id = r.ReadUInt32();
                    uint reason = r.ReadUInt32();
                    return (id, reason);
                },
                handler: notification =>
                {
                    if (!notification.HasValue)
                        return;
                    try
                    {
                        HandleNotificationClosed(notification.Value.id, notification.Value.reason);
                    }
                    catch
                    {
                        // Tmds.DBus.Protocol disconnects the bus if a signal handler throws.
                    }
                },
                flags: ObserverFlags.None,
                emitOnCapturedContext: false,
                state: null).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LastError = ex.Message;
        }
        finally
        {
            _ = signalGate.Release();
        }
    }

    MessageBuffer BuildNotificationMessage(DesktopNotificationPayload payload)
    {
        var writer = connection!.GetMessageWriter();
        writer.WriteMethodCallHeader(
            destination: NotificationsService,
            path: NotificationsPath,
            @interface: NotificationsInterface,
            signature: "susssasa{sv}i",
            member: "Notify");
        writer.WriteString("Mailien");
        writer.WriteUInt32(0);
        writer.WriteString(payload.AppIcon);
        writer.WriteString(payload.Summary);
        writer.WriteString(payload.Body);
        string[] actionArray = payload.Actions as string[] ?? [.. payload.Actions];
        writer.WriteArray(actionArray);
        var dictStart = writer.WriteDictionaryStart();
        foreach (var (key, value) in payload.Hints)
        {
            switch (value)
            {
                case string s:
                    writer.WriteDictionaryEntryStart();
                    writer.WriteString(key);
                    writer.WriteVariantString(s);
                    break;
                case long l:
                    writer.WriteDictionaryEntryStart();
                    writer.WriteString(key);
                    writer.WriteVariantInt64(l);
                    break;
                case int i:
                    writer.WriteDictionaryEntryStart();
                    writer.WriteString(key);
                    writer.WriteVariantInt32(i);
                    break;
                case uint u:
                    writer.WriteDictionaryEntryStart();
                    writer.WriteString(key);
                    writer.WriteVariantUInt32(u);
                    break;
                case byte b:
                    writer.WriteDictionaryEntryStart();
                    writer.WriteString(key);
                    writer.WriteVariantByte(b);
                    break;
                case bool flag:
                    writer.WriteDictionaryEntryStart();
                    writer.WriteString(key);
                    writer.WriteVariantBool(flag);
                    break;
                default:
                    break;
            }
        }
        writer.WriteDictionaryEnd(dictStart);
        writer.WriteInt32(payload.ExpireTimeoutMs);
        return writer.CreateMessage();
    }

    static Dictionary<string, object> BuildDefaultHints() =>
        new(StringComparer.Ordinal)
        {
            ["category"] = "email.arrived",
            ["desktop-entry"] = "mailien",
            ["sender-pid"] = (long)Environment.ProcessId
        };

    static bool MatchesOmarchyCodeShape(string code)
    {
        if (OmarchyNumericCodeRegex().IsMatch(code))
            return !OmarchyYearRegex().IsMatch(code);

        return OmarchyAlnumCodeRegex().IsMatch(code)
            && code.Any(char.IsAsciiDigit)
            && code.Any(static c => c is >= 'A' and <= 'Z');
    }

    public ValueTask DisposeAsync()
    {
        if (!disposed)
        {
            disposed = true;
            actionInvokedWatch?.Dispose();
            actionInvokedWatch = null;
            notificationClosedWatch?.Dispose();
            notificationClosedWatch = null;
            connection?.Dispose();
            connection = null;
            signalGate.Dispose();
        }
        return ValueTask.CompletedTask;
    }

    [GeneratedRegex(@"\b(code|otp|one[\s-]?time|verification|verify|passcode|pin|2fa|two[\s-]factor|security key|confirm(?:ation)?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OmarchyCodeWordsRegex();

    [GeneratedRegex(@"^\d{4,8}$", RegexOptions.CultureInvariant)]
    private static partial Regex OmarchyNumericCodeRegex();

    [GeneratedRegex(@"^(?:19|20)\d\d$", RegexOptions.CultureInvariant)]
    private static partial Regex OmarchyYearRegex();

    [GeneratedRegex(@"^[A-Z0-9]{5,8}$", RegexOptions.CultureInvariant)]
    private static partial Regex OmarchyAlnumCodeRegex();
}
