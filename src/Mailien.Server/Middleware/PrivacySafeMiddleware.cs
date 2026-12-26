using System.Diagnostics;
using Mailien.Server.Http;

namespace Mailien.Server.Middleware;

public sealed class PrivacySafeMiddleware(RequestDelegate next, ILogger<PrivacySafeMiddleware> logger)
{
    readonly RequestDelegate next = next;
    readonly ILogger<PrivacySafeMiddleware> logger = logger;

    public async Task InvokeAsync(HttpContext ctx)
    {
        string requestId = ctx.TraceIdentifier;
        long started = Stopwatch.GetTimestamp();

        try
        {
            await this.next(ctx);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Never log request bodies, query strings, or headers.
            this.logger.LogError(
                "Unhandled exception (request_id={RequestId}, method={Method}, path={Path}, error_type={ErrorType})",
                requestId, ctx.Request.Method, ctx.Request.Path.Value, ex.GetType().Name);

            if (!ctx.Response.HasStarted)
                await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status500InternalServerError, "internal_error", "Internal server error.");
        }
        finally
        {
            double elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            int status = ctx.Response.StatusCode;
            string clientVer = ctx.Request.Headers["X-Mailien-Version"].ToString();
            if (status >= 500)
            {
                if (this.logger.IsEnabled(LogLevel.Error))
                {
                    this.logger.LogError(
                        "HTTP {Method} {Path} -> {Status} in {ElapsedMs:F1}ms (request_id={RequestId}, client={ClientVersion})",
                        ctx.Request.Method, ctx.Request.Path.Value, status, elapsedMs, requestId, clientVer);
                }
            }
            else if (this.logger.IsEnabled(LogLevel.Information))
            {
                this.logger.LogInformation(
                    "HTTP {Method} {Path} -> {Status} in {ElapsedMs:F1}ms (request_id={RequestId}, client={ClientVersion})",
                    ctx.Request.Method, ctx.Request.Path.Value, status, elapsedMs, requestId, clientVer);
            }
        }
    }
}
