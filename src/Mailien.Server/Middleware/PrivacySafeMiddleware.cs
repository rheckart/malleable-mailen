using System.Diagnostics;
using Mailien.Server.Http;

namespace Mailien.Server.Middleware;

public sealed class PrivacySafeMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<PrivacySafeMiddleware> _logger;

    public PrivacySafeMiddleware(RequestDelegate next, ILogger<PrivacySafeMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext ctx)
    {
        var requestId = ctx.TraceIdentifier;
        var started = Stopwatch.GetTimestamp();

        try
        {
            await _next(ctx);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Never log request bodies, query strings, or headers.
            _logger.LogError(
                "Unhandled exception (request_id={RequestId}, method={Method}, path={Path}, error_type={ErrorType})",
                requestId, ctx.Request.Method, ctx.Request.Path.Value, ex.GetType().Name);

            if (!ctx.Response.HasStarted)
                await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status500InternalServerError, "internal_error", "Internal server error.");
        }
        finally
        {
            var elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var status = ctx.Response.StatusCode;
            var clientVer = ctx.Request.Headers["X-Mailien-Version"].ToString();
            if (status >= 500)
            {
                _logger.LogError(
                    "HTTP {Method} {Path} -> {Status} in {ElapsedMs:F1}ms (request_id={RequestId}, client={ClientVersion})",
                    ctx.Request.Method, ctx.Request.Path.Value, status, elapsedMs, requestId, clientVer);
            }
            else
            {
                _logger.LogInformation(
                    "HTTP {Method} {Path} -> {Status} in {ElapsedMs:F1}ms (request_id={RequestId}, client={ClientVersion})",
                    ctx.Request.Method, ctx.Request.Path.Value, status, elapsedMs, requestId, clientVer);
            }
        }
    }
}
