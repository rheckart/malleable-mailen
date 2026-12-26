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

    readonly MailienMcpServer server;
    readonly byte[]? expectedTokenBytes;
    readonly Func<string, CancellationToken, Task<bool>>? bearerTokenValidator;
    readonly int maxBodyBytes;

    public StreamableHttpMcpHandler(
        MailienMcpServer server,
        string? expectedBearerToken = null,
        Func<string, CancellationToken, Task<bool>>? bearerTokenValidator = null,
        int maxBodyBytes = DefaultMaxBodyBytes)
    {
        this.server = server ?? throw new ArgumentNullException(nameof(server));
        expectedTokenBytes = string.IsNullOrEmpty(expectedBearerToken)
            ? null
            : Encoding.UTF8.GetBytes(expectedBearerToken);
        this.bearerTokenValidator = bearerTokenValidator;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBodyBytes);
        this.maxBodyBytes = maxBodyBytes;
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
                /*lang=json,strict*/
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
                /*lang=json,strict*/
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
                /*lang=json,strict*/
                                     """{"jsonrpc":"2.0","id":null,"error":{"code":-32600,"message":"Unsupported Media Type. Expected application/json."}}""");
        }

        if (string.IsNullOrWhiteSpace(body))
        {
            return new StreamableHttpResponse(
                400,
                "application/json",
                /*lang=json,strict*/
                                     """{"jsonrpc":"2.0","id":null,"error":{"code":-32700,"message":"Request body is empty."}}""");
        }

        if (Encoding.UTF8.GetByteCount(body) > maxBodyBytes)
        {
            return new StreamableHttpResponse(
                413,
                "application/json",
                /*lang=json,strict*/
                                     """{"jsonrpc":"2.0","id":null,"error":{"code":-32600,"message":"Request body exceeds maximum allowed size."}}""");
        }

        string? response = await server.HandlePayloadAsync(body, ct).ConfigureAwait(false);
        return response is null ? new StreamableHttpResponse(202, null, null) : new StreamableHttpResponse(200, "application/json", response);
    }

    async Task<bool> IsAuthorizedAsync(string? authorizationHeader, CancellationToken ct)
    {
        if (expectedTokenBytes is null && bearerTokenValidator is null)
            return true;

        string? token = ExtractBearerToken(authorizationHeader);
        if (string.IsNullOrEmpty(token))
            return false;

        if (expectedTokenBytes is not null)
        {
            byte[] actual = Encoding.UTF8.GetBytes(token);
            if (!CryptographicOperations.FixedTimeEquals(actual, expectedTokenBytes))
                return false;
        }

        return bearerTokenValidator is null || await bearerTokenValidator(token, ct).ConfigureAwait(false);
    }

    static string? ExtractBearerToken(string? header)
    {
        if (string.IsNullOrWhiteSpace(header))
            return null;

        const string prefix = "Bearer ";
        string trimmed = header.Trim();
        if (!trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return null;

        string token = trimmed[prefix.Length..].Trim();
        return string.IsNullOrEmpty(token) ? null : token;
    }
}
