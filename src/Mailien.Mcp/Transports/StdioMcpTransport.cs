using System.Text;

namespace Mailien.Mcp.Transports;

/// <summary>
/// Line-delimited JSON-RPC 2.0 transport over TextReader/TextWriter (for <c>mailien --mcp</c>).
/// </summary>
public sealed class StdioMcpTransport
{
    public const int DefaultMaxLineLength = 8 * 1024 * 1024;

    readonly MailienMcpServer server;
    readonly int maxLineLength;

    public StdioMcpTransport(MailienMcpServer server, int maxLineLength = DefaultMaxLineLength)
    {
        this.server = server ?? throw new ArgumentNullException(nameof(server));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxLineLength);
        this.maxLineLength = maxLineLength;
    }

    public Task RunAsync(CancellationToken ct = default) =>
        RunAsync(Console.In, Console.Out, ct);

    public async Task RunAsync(TextReader input, TextWriter output, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);

        while (!ct.IsCancellationRequested)
        {
            var (eof, line, tooLong) = await ReadBoundedLineAsync(input, maxLineLength, ct).ConfigureAwait(false);
            if (eof)
                break;

            if (tooLong)
            {
                await output.WriteLineAsync(
                    /*lang=json,strict*/
                                         """{"jsonrpc":"2.0","id":null,"error":{"code":-32600,"message":"Request line exceeds maximum allowed size."}}""".AsMemory(),
                    ct)
                    .ConfigureAwait(false);
                await output.FlushAsync(ct).ConfigureAwait(false);
                continue;
            }

            if (string.IsNullOrWhiteSpace(line))
                continue;

            string? response = await server.HandlePayloadAsync(line, ct).ConfigureAwait(false);
            if (response is not null)
            {
                string singleLine = response.Replace("\r", string.Empty, StringComparison.Ordinal)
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
        char[] buf = new char[1];
        bool readAny = false;
        bool tooLong = false;

        while (true)
        {
            int n = await reader.ReadAsync(buf.AsMemory(0, 1), ct).ConfigureAwait(false);
            if (n == 0)
                return (!readAny, sb.ToString(), tooLong);

            readAny = true;
            char ch = buf[0];
            if (ch == '\n')
                return (false, sb.ToString(), tooLong);
            if (ch == '\r')
                continue;

            if (!tooLong)
            {
                if (sb.Length < maxLineLength)
                    _ = sb.Append(ch);
                else
                    tooLong = true;
            }
        }
    }
}
