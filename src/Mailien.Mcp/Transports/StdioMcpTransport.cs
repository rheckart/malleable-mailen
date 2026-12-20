using System.Text;

namespace Mailien.Mcp.Transports;

/// <summary>
/// Line-delimited JSON-RPC 2.0 transport over TextReader/TextWriter (for <c>mailien --mcp</c>).
/// </summary>
public sealed class StdioMcpTransport
{
    public const int DefaultMaxLineLength = 8 * 1024 * 1024;

    private readonly MailienMcpServer _server;
    private readonly int _maxLineLength;

    public StdioMcpTransport(MailienMcpServer server, int maxLineLength = DefaultMaxLineLength)
    {
        _server = server ?? throw new ArgumentNullException(nameof(server));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxLineLength);
        _maxLineLength = maxLineLength;
    }

    public Task RunAsync(CancellationToken ct = default) =>
        RunAsync(Console.In, Console.Out, ct);

    public async Task RunAsync(TextReader input, TextWriter output, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);

        while (!ct.IsCancellationRequested)
        {
            var (eof, line, tooLong) = await ReadBoundedLineAsync(input, _maxLineLength, ct).ConfigureAwait(false);
            if (eof)
                break;

            if (tooLong)
            {
                await output.WriteLineAsync(
                    """{"jsonrpc":"2.0","id":null,"error":{"code":-32600,"message":"Request line exceeds maximum allowed size."}}""")
                    .ConfigureAwait(false);
                await output.FlushAsync(ct).ConfigureAwait(false);
                continue;
            }

            if (string.IsNullOrWhiteSpace(line))
                continue;

            var response = await _server.HandlePayloadAsync(line, ct).ConfigureAwait(false);
            if (response is not null)
            {
                var singleLine = response.Replace("\r", string.Empty, StringComparison.Ordinal)
                                         .Replace("\n", string.Empty, StringComparison.Ordinal);
                await output.WriteLineAsync(singleLine.AsMemory(), ct).ConfigureAwait(false);
                await output.FlushAsync(ct).ConfigureAwait(false);
            }
        }
    }

    internal static async Task<(bool Eof, string Line, bool TooLong)> ReadBoundedLineAsync(
        TextReader reader,
        int maxLineLength,
        CancellationToken ct)
    {
        var sb = new StringBuilder();
        var buf = new char[1];
        var readAny = false;
        var tooLong = false;

        while (true)
        {
            var n = await reader.ReadAsync(buf.AsMemory(0, 1), ct).ConfigureAwait(false);
            if (n == 0)
                return (!readAny, sb.ToString(), tooLong);

            readAny = true;
            var ch = buf[0];
            if (ch == '\n')
                return (false, sb.ToString(), tooLong);
            if (ch == '\r')
                continue;

            if (!tooLong)
            {
                if (sb.Length < maxLineLength)
                    sb.Append(ch);
                else
                    tooLong = true;
            }
        }
    }
}
