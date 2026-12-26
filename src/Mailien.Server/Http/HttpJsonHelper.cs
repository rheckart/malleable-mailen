using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mailien.Server.Http;

public sealed record ApiErrorBody(
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("retry_after_sec")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    int RetryAfterSec = 0);

public sealed record ApiErrorEnvelope(
    [property: JsonPropertyName("error")] ApiErrorBody Error);

public static class HttpJsonHelper
{
    public const string UserIdItemKey = "Mailien.UserId";

    public static readonly JsonSerializerOptions SnakeCaseJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true
    };

    public static Guid? GetUserId(HttpContext ctx) =>
        ctx.Items.TryGetValue(UserIdItemKey, out object? value) && value is Guid id && id != Guid.Empty
            ? id
            : null;

    public static async Task WriteErrorAsync(
        HttpContext ctx,
        int statusCode,
        string code,
        string message,
        int retryAfterSec = 0)
    {
        if (retryAfterSec > 0)
            ctx.Response.Headers.RetryAfter = retryAfterSec.ToString(CultureInfo.InvariantCulture);

        ctx.Response.StatusCode = statusCode;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        var envelope = new ApiErrorEnvelope(new ApiErrorBody(code, message, retryAfterSec));
        await JsonSerializer.SerializeAsync(ctx.Response.Body, envelope, SnakeCaseJsonOptions, ctx.RequestAborted);
    }

    public static async Task WriteJsonAsync<T>(HttpContext ctx, int statusCode, T payload)
    {
        ctx.Response.StatusCode = statusCode;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        await JsonSerializer.SerializeAsync(ctx.Response.Body, payload, SnakeCaseJsonOptions, ctx.RequestAborted);
    }

    public static async Task<(bool Ok, bool TooLarge, byte[] Bytes)> ReadRawLimitedAsync(
        HttpRequest req,
        long maxBytes,
        CancellationToken ct)
    {
        if (req.ContentLength is { } cl && cl > maxBytes)
            return (false, true, []);

        using var ms = new MemoryStream();
        byte[] buffer = new byte[8192];
        int read;
        while ((read = await req.Body.ReadAsync(buffer, ct)) > 0)
        {
            if (ms.Length + read > maxBytes)
                return (false, true, []);
            ms.Write(buffer, 0, read);
        }
        return (true, false, ms.ToArray());
    }

    public static async Task<(bool Ok, bool TooLarge, T? Value)> ReadJsonLimitedAsync<T>(
        HttpRequest req,
        long maxBytes,
        CancellationToken ct)
    {
        var (ok, tooLarge, bytes) = await ReadRawLimitedAsync(req, maxBytes, ct);
        if (!ok)
            return (false, tooLarge, default);
        if (bytes.Length == 0)
            return (false, false, default);

        try
        {
            var value = JsonSerializer.Deserialize<T>(bytes, SnakeCaseJsonOptions);
            return (value is not null, false, value);
        }
        catch (JsonException)
        {
            return (false, false, default);
        }
    }

    public static string ExtractClientIp(HttpContext ctx)
    {
        if (ctx.Request.Headers.TryGetValue("X-Real-IP", out var xri))
        {
            string cand = xri.ToString().Trim();
            if (IPAddress.TryParse(cand, out var ip))
                return ip.ToString();
        }

        if (ctx.Request.Headers.TryGetValue("X-Forwarded-For", out var xff))
        {
            foreach (string part in xff.ToString().Split(','))
            {
                string cand = part.Trim();
                if (IPAddress.TryParse(cand, out var ip))
                    return ip.ToString();
            }
        }

        return ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    }
}
