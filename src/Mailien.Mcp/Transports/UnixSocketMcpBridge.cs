using System.Net.Sockets;
using System.Text;

namespace Mailien.Mcp.Transports;

/// <summary>
/// User-only (0600) UNIX domain socket server/client bridging CLI <c>--mcp</c> to a live Desktop Mailien instance.
/// </summary>
public static class UnixSocketMcpBridge
{
    public const int DefaultMaxLineLength = 8 * 1024 * 1024;

    public static UnixSocketMcpServer StartServer(
        MailienMcpServer server,
        string socketPath,
        int maxLineLength = DefaultMaxLineLength)
    {
        ArgumentNullException.ThrowIfNull(server);
        if (string.IsNullOrWhiteSpace(socketPath))
            throw new ArgumentException("Socket path is required.", nameof(socketPath));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxLineLength);

        var fullPath = Path.GetFullPath(socketPath);
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        if (File.Exists(fullPath))
            File.Delete(fullPath);

        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            listener.Bind(new UnixDomainSocketEndPoint(fullPath));

            // SECURITY INVARIANT: restrict socket permissions to owner-only (0600) before accepting any connection.
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(fullPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);

            listener.Listen(16);
        }
        catch
        {
            listener.Dispose();
            TryDeleteFile(fullPath);
            throw;
        }

        return new UnixSocketMcpServer(server, listener, fullPath, maxLineLength);
    }

    public static async Task<string?> SendAsync(
        string socketPath,
        string jsonPayload,
        int maxLineLength = DefaultMaxLineLength,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(socketPath))
            throw new ArgumentException("Socket path is required.", nameof(socketPath));

        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(Path.GetFullPath(socketPath)), ct).ConfigureAwait(false);

        await using var stream = new NetworkStream(socket, ownsSocket: false);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
        await using var writer = new StreamWriter(stream, new UTF8Encoding(false), bufferSize: 4096, leaveOpen: true)
        {
            NewLine = "\n",
            AutoFlush = true
        };

        var singleLine = jsonPayload.Replace("\r", string.Empty, StringComparison.Ordinal)
                                    .Replace("\n", string.Empty, StringComparison.Ordinal);
        await writer.WriteLineAsync(singleLine.AsMemory(), ct).ConfigureAwait(false);
        await writer.FlushAsync(ct).ConfigureAwait(false);

        // Shut down write side if caller only sends one request, allowing notification-only calls to observe EOF cleanly.
        socket.Shutdown(SocketShutdown.Send);

        var (eof, line, tooLong) = await StdioMcpTransport.ReadBoundedLineAsync(reader, maxLineLength, ct).ConfigureAwait(false);
        if (eof)
            return null;
        if (tooLong)
            throw new InvalidDataException("Response exceeded maximum allowed line length.");
        return line;
    }

    public static async Task RelayStdioAsync(
        string socketPath,
        TextReader input,
        TextWriter output,
        int maxLineLength = DefaultMaxLineLength,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);

        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(Path.GetFullPath(socketPath)), ct).ConfigureAwait(false);

        await using var stream = new NetworkStream(socket, ownsSocket: false);
        using var sockReader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
        await using var sockWriter = new StreamWriter(stream, new UTF8Encoding(false), bufferSize: 4096, leaveOpen: true)
        {
            NewLine = "\n",
            AutoFlush = true
        };

        using var relayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var pumpIn = Task.Run(async () =>
        {
            try
            {
                while (!relayCts.Token.IsCancellationRequested)
                {
                    var (eof, line, _) = await StdioMcpTransport.ReadBoundedLineAsync(input, maxLineLength, relayCts.Token).ConfigureAwait(false);
                    if (eof)
                        break;
                    if (string.IsNullOrWhiteSpace(line))
                        continue;

                    await sockWriter.WriteLineAsync(line.AsMemory(), relayCts.Token).ConfigureAwait(false);
                    await sockWriter.FlushAsync(relayCts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // Normal shutdown.
            }
            finally
            {
                try { socket.Shutdown(SocketShutdown.Send); } catch (SocketException) { }
            }
        }, relayCts.Token);

        var pumpOut = Task.Run(async () =>
        {
            try
            {
                while (!relayCts.Token.IsCancellationRequested)
                {
                    var (eof, line, _) = await StdioMcpTransport.ReadBoundedLineAsync(sockReader, maxLineLength, relayCts.Token).ConfigureAwait(false);
                    if (eof)
                        break;
                    if (string.IsNullOrWhiteSpace(line))
                        continue;

                    await output.WriteLineAsync(line.AsMemory(), relayCts.Token).ConfigureAwait(false);
                    await output.FlushAsync(relayCts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // Normal shutdown.
            }
        }, relayCts.Token);

        await Task.WhenAll(pumpIn, pumpOut).ConfigureAwait(false);
    }

    internal static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException)
        {
            // Ignore cleanup race.
        }
        catch (UnauthorizedAccessException)
        {
            // Ignore cleanup race.
        }
    }
}

public sealed class UnixSocketMcpServer : IAsyncDisposable
{
    private readonly MailienMcpServer _server;
    private readonly Socket _listener;
    private readonly int _maxLineLength;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private int _disposed;

    public string SocketPath { get; }

    internal UnixSocketMcpServer(MailienMcpServer server, Socket listener, string socketPath, int maxLineLength)
    {
        _server = server;
        _listener = listener;
        SocketPath = socketPath;
        _maxLineLength = maxLineLength;
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    private async Task AcceptLoopAsync()
    {
        var activeClients = new List<Task>();
        try
        {
            while (!_cts.Token.IsCancellationRequested)
            {
                Socket client;
                try
                {
                    client = await _listener.AcceptAsync(_cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException) when (_cts.Token.IsCancellationRequested)
                {
                    break;
                }

                activeClients.RemoveAll(t => t.IsCompleted);
                activeClients.Add(HandleClientAsync(client, _cts.Token));
            }
        }
        finally
        {
            if (activeClients.Count > 0)
            {
                try
                {
                    await Task.WhenAll(activeClients).ConfigureAwait(false);
                }
                catch
                {
                    // Ignore client errors during shutdown.
                }
            }
        }
    }

    private async Task HandleClientAsync(Socket client, CancellationToken ct)
    {
        using (client)
        await using (var stream = new NetworkStream(client, ownsSocket: false))
        using (var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true))
        await using (var writer = new StreamWriter(stream, new UTF8Encoding(false), bufferSize: 4096, leaveOpen: true)
        {
            NewLine = "\n",
            AutoFlush = true
        })
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var (eof, line, tooLong) = await StdioMcpTransport.ReadBoundedLineAsync(reader, _maxLineLength, ct).ConfigureAwait(false);
                    if (eof)
                        break;

                    if (tooLong)
                    {
                        await writer.WriteLineAsync(
                            """{"jsonrpc":"2.0","id":null,"error":{"code":-32600,"message":"Request line exceeds maximum allowed size."}}""")
                            .ConfigureAwait(false);
                        await writer.FlushAsync(ct).ConfigureAwait(false);
                        continue;
                    }

                    if (string.IsNullOrWhiteSpace(line))
                        continue;

                    var response = await _server.HandlePayloadAsync(line, ct).ConfigureAwait(false);
                    if (response is not null)
                    {
                        var singleLine = response.Replace("\r", string.Empty, StringComparison.Ordinal)
                                                 .Replace("\n", string.Empty, StringComparison.Ordinal);
                        await writer.WriteLineAsync(singleLine.AsMemory(), ct).ConfigureAwait(false);
                        await writer.FlushAsync(ct).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Normal shutdown.
            }
            catch (IOException)
            {
                // Client disconnected abruptly.
            }
            catch (SocketException)
            {
                // Client disconnected abruptly.
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        await _cts.CancelAsync().ConfigureAwait(false);
        _listener.Dispose();
        try
        {
            await _acceptLoop.ConfigureAwait(false);
        }
        catch
        {
            // Ignore shutdown errors.
        }
        _cts.Dispose();
        UnixSocketMcpBridge.TryDeleteFile(SocketPath);
    }
}
