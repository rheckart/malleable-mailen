using System.Security.Cryptography;
using System.Text;

namespace Mailien.Mcp.Transports;

public sealed record StreamableHttpResponse(
    int StatusCode,
    string? ContentType,
    string? Body,
    IReadOnlyDictionary<string, string>? Headers = null);

/// <summary>
/// Framework-agnostic Streamable HTTP MCP handler with optional constant-time Bearer token validation.
/// Reusable by both localhost desktop HTTP endpoints and Phase 4 remote MCP endpoints.
/// </summary>
public sealed class StreamableHttpMcpHandler
{
    public const int DefaultMaxBodyBytes = 4 * 1024 * 1024;

    private readonly MailienMcpServer _server;
    private readonly byte[]? _expectedTokenBytes;
    private readonly Func<string, CancellationToken, Task<bool>>? _bearerTokenValidator;
    private readonly int _maxBodyBytes;

    public StreamableHttpMcpHandler(
        MailienMcpServer server,
        string? expectedBearerToken = null,
        Func<string, CancellationToken, Task<bool>>? bearerTokenValidator = null,
        int maxBodyBytes = DefaultMaxBodyBytes)
    {
        _server = server ?? throw new ArgumentNullException(nameof(server));
        _expectedTokenBytes = string.IsNullOrEmpty(expectedBearerToken)
            ? null
            : Encoding.UTF8.GetBytes(expectedBearerToken);
        _bearerTokenValidator = bearerTokenValidator;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBodyBytes);
        _maxBodyBytes = maxBodyBytes;
    }

    public async Task<StreamableHttpResponse> HandleAsync(
        string httpMethod,
        string? authorizationHeader,
        string? contentType,
        string? body,
        CancellationToken ct = default)
    {
        if (string.Equals(httpMethod, "OPTIONS", StringComparison.OrdinalIgnoreCase))
        {
            return new StreamableHttpResponse(
                204,
                null,
                null,
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Allow"] = "POST, OPTIONS"
                });
        }

        if (!string.Equals(httpMethod, "POST", StringComparison.OrdinalIgnoreCase))
        {
            return new StreamableHttpResponse(
                405,
                "application/json",
                """{"jsonrpc":"2.0","id":null,"error":{"code":-32600,"message":"Method not allowed. Use POST."}}""",
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Allow"] = "POST, OPTIONS"
                });
        }

        if (!await IsAuthorizedAsync(authorizationHeader, ct).ConfigureAwait(false))
        {
            return new StreamableHttpResponse(
                401,
                "application/json",
                """{"jsonrpc":"2.0","id":null,"error":{"code":-32001,"message":"Unauthorized."}}""",
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["WWW-Authenticate"] = "Bearer"
                });
        }

        if (!string.IsNullOrWhiteSpace(contentType) &&
            !contentType.Contains("application/json", StringComparison.OrdinalIgnoreCase))
        {
            return new StreamableHttpResponse(
                415,
                "application/json",
                """{"jsonrpc":"2.0","id":null,"error":{"code":-32600,"message":"Unsupported Media Type. Expected application/json."}}""");
        }

        if (string.IsNullOrWhiteSpace(body))
        {
            return new StreamableHttpResponse(
                400,
                "application/json",
                """{"jsonrpc":"2.0","id":null,"error":{"code":-32700,"message":"Request body is empty."}}""");
        }

        if (Encoding.UTF8.GetByteCount(body) > _maxBodyBytes)
        {
            return new StreamableHttpResponse(
                413,
                "application/json",
                """{"jsonrpc":"2.0","id":null,"error":{"code":-32600,"message":"Request body exceeds maximum allowed size."}}""");
        }

        var response = await _server.HandlePayloadAsync(body, ct).ConfigureAwait(false);
        if (response is null)
            return new StreamableHttpResponse(202, null, null);

        return new StreamableHttpResponse(200, "application/json", response);
    }

    private async Task<bool> IsAuthorizedAsync(string? authorizationHeader, CancellationToken ct)
    {
        if (_expectedTokenBytes is null && _bearerTokenValidator is null)
            return true;

        var token = ExtractBearerToken(authorizationHeader);
        if (string.IsNullOrEmpty(token))
            return false;

        if (_expectedTokenBytes is not null)
        {
            var actual = Encoding.UTF8.GetBytes(token);
            if (!CryptographicOperations.FixedTimeEquals(actual, _expectedTokenBytes))
                return false;
        }

        if (_bearerTokenValidator is not null)
            return await _bearerTokenValidator(token, ct).ConfigureAwait(false);

        return true;
    }

    private static string? ExtractBearerToken(string? header)
    {
        if (string.IsNullOrWhiteSpace(header))
            return null;

        const string prefix = "Bearer ";
        var trimmed = header.Trim();
        if (!trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return null;

        var token = trimmed[prefix.Length..].Trim();
        return string.IsNullOrEmpty(token) ? null : token;
    }
}
