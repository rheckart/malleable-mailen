using Tmds.DBus.Protocol;

namespace Mailien.Desktop;

public sealed class LinuxDesktopBridge : IAsyncDisposable
{
    private DBusConnection? _connection;
    private bool _disposed;

    public bool IsConnected => _connection is not null;
    public string? LastError { get; private set; }
    public string? LastTrayTooltip { get; private set; }
    public event Action<string>? MailtoRequested;

    public async Task<bool> TryConnectAsync(CancellationToken ct = default)
    {
        if (!OperatingSystem.IsLinux())
        {
            LastError = "D-Bus desktop integration is only available on Linux.";
            return false;
        }

        var sessionAddress = DBusAddress.Session;
        if (string.IsNullOrWhiteSpace(sessionAddress))
        {
            LastError = "No D-Bus session bus address available.";
            return false;
        }

        try
        {
            ct.ThrowIfCancellationRequested();
            var connection = new DBusConnection(sessionAddress);
            await connection.ConnectAsync().ConfigureAwait(false);
            _connection = connection;
            LastError = null;
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LastError = ex.Message;
            return false;
        }
    }

    public async Task<bool> ShowNotificationAsync(
        string summary,
        string body,
        int expireTimeoutMs = 5000,
        CancellationToken ct = default)
    {
        if (_connection is null && !await TryConnectAsync(ct).ConfigureAwait(false))
            return false;

        try
        {
            var message = BuildNotificationMessage(summary, body, expireTimeoutMs);
            await _connection!.CallMethodAsync(message).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LastError = ex.Message;
            return false;
        }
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

    private MessageBuffer BuildNotificationMessage(string summary, string body, int expireTimeoutMs)
    {
        var writer = _connection!.GetMessageWriter();
        writer.WriteMethodCallHeader(
            destination: "org.freedesktop.Notifications",
            path: "/org/freedesktop/Notifications",
            @interface: "org.freedesktop.Notifications",
            signature: "susssasa{sv}i",
            member: "Notify");
        writer.WriteString("Mailien");
        writer.WriteUInt32(0);
        writer.WriteString("mail-unread");
        writer.WriteString(summary);
        writer.WriteString(body);
        writer.WriteArray(Array.Empty<string>());
        var dictStart = writer.WriteDictionaryStart();
        writer.WriteDictionaryEnd(dictStart);
        writer.WriteInt32(expireTimeoutMs);
        return writer.CreateMessage();
    }

    public ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            _disposed = true;
            _connection?.Dispose();
            _connection = null;
        }
        return ValueTask.CompletedTask;
    }
}
