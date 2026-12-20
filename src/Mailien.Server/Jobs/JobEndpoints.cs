using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mailien.Domain;
using Mailien.Server.Config;
using Mailien.Server.Http;
using Mailien.Server.Store;

namespace Mailien.Server.Jobs;

public sealed class JobEndpoints
{
    public const int MaxPayloadBytes = 64 * 1024;
    public const int MaxRequestBodyBytes = 72 * 1024;

    private static readonly HashSet<string> AllowedKinds = new(StringComparer.Ordinal)
    {
        ScheduledJobKinds.ScheduledSend,
        ScheduledJobKinds.Snooze,
        ScheduledJobKinds.CronDigest
    };

    private readonly ICloudStore _cloudStore;
    private readonly IPhase4Store _phase4Store;
    private readonly ServerConfig _config;
    private readonly TimeProvider _timeProvider;

    public JobEndpoints(
        ICloudStore cloudStore,
        IPhase4Store phase4Store,
        ServerConfig config,
        TimeProvider timeProvider)
    {
        _cloudStore = cloudStore;
        _phase4Store = phase4Store;
        _config = config;
        _timeProvider = timeProvider;
    }

    public static bool IsValidKind(string? kind) =>
        !string.IsNullOrWhiteSpace(kind) && AllowedKinds.Contains(kind.Trim());

    public static (bool Ok, bool TooLarge, string PayloadJson, string Error) NormalizePayload(
        string? payloadJsonRaw,
        JsonElement? payloadElement)
    {
        string raw;
        if (!string.IsNullOrWhiteSpace(payloadJsonRaw))
        {
            raw = payloadJsonRaw;
        }
        else if (payloadElement is { ValueKind: not JsonValueKind.Undefined and not JsonValueKind.Null } elem)
        {
            raw = elem.GetRawText();
        }
        else
        {
            return (true, false, "{}", string.Empty);
        }

        if (Encoding.UTF8.GetByteCount(raw) > MaxPayloadBytes)
            return (false, true, string.Empty, "Job payload exceeds 64 KB limit.");

        try
        {
            using var _ = JsonDocument.Parse(raw);
            return (true, false, raw, string.Empty);
        }
        catch (JsonException)
        {
            return (false, false, string.Empty, "Job payload must be valid JSON.");
        }
    }

    public async Task HandleScheduleJobAsync(HttpContext ctx)
    {
        var userId = HttpJsonHelper.GetUserId(ctx);
        if (userId is null)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "unauthorized", "Authentication required.");
            return;
        }

        SubscriptionRecord sub;
        try
        {
            (_, sub) = await _cloudStore.GetUserAndSubscriptionAsync(userId.Value, ctx.RequestAborted);
        }
        catch (StoreException)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "unauthorized", "Account not active.");
            return;
        }

        var now = _timeProvider.GetUtcNow();
        if (_config.SelfHosted)
            sub = EntitlementEvaluator.SelfHostedSubscription(userId.Value);

        if (!EntitlementEvaluator.CanWriteSync(sub, now))
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status402PaymentRequired, "subscription_inactive",
                "Active Mailien Pro subscription required to schedule jobs.");
            return;
        }

        var (ok, tooLarge, req) = await HttpJsonHelper.ReadJsonLimitedAsync<ScheduleJobRequest>(
            ctx.Request, MaxRequestBodyBytes, ctx.RequestAborted);
        if (tooLarge)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status413PayloadTooLarge, "payload_too_large",
                "Schedule request body too large.");
            return;
        }
        if (!ok || req is null)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "invalid_request", "Invalid JSON payload.");
            return;
        }

        var kind = (req.Kind ?? string.Empty).Trim();
        if (!IsValidKind(kind))
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "invalid_job_kind",
                "kind must be one of 'scheduled_send', 'snooze', or 'cron_digest'.");
            return;
        }

        if (req.RunAt is not { } runAt)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "invalid_run_at",
                "'run_at' ISO-8601 timestamp is required.");
            return;
        }

        var runAtUtc = runAt.ToUniversalTime();
        if (runAtUtc <= now)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "invalid_run_at",
                "'run_at' must be in the future.");
            return;
        }

        var (payloadOk, payloadTooLarge, payloadJson, payloadErr) = NormalizePayload(req.PayloadJson, req.Payload);
        if (payloadTooLarge)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status413PayloadTooLarge, "payload_too_large", payloadErr);
            return;
        }
        if (!payloadOk)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "invalid_payload", payloadErr);
            return;
        }

        var job = await _phase4Store.CreateJobAsync(userId.Value, kind, runAtUtc, payloadJson, now, ctx.RequestAborted);
        await HttpJsonHelper.WriteJsonAsync(ctx, StatusCodes.Status201Created, ToDto(job));
    }

    public async Task HandleListJobsAsync(HttpContext ctx)
    {
        var userId = HttpJsonHelper.GetUserId(ctx);
        if (userId is null)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "unauthorized", "Authentication required.");
            return;
        }

        var statusFilter = ctx.Request.Query["status"].ToString();
        var jobs = await _phase4Store.ListJobsAsync(
            userId.Value,
            string.IsNullOrWhiteSpace(statusFilter) ? null : statusFilter.Trim().ToLowerInvariant(),
            ctx.RequestAborted);

        await HttpJsonHelper.WriteJsonAsync(ctx, StatusCodes.Status200OK, new
        {
            jobs = jobs.Select(ToDto).ToList()
        });
    }

    public async Task HandleDeleteJobAsync(HttpContext ctx, string id)
    {
        var userId = HttpJsonHelper.GetUserId(ctx);
        if (userId is null)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "unauthorized", "Authentication required.");
            return;
        }

        if (!Guid.TryParse(id, out var jobId) || jobId == Guid.Empty)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "invalid_id", "Invalid job UUID.");
            return;
        }

        try
        {
            await _phase4Store.DeleteJobAsync(jobId, userId.Value, ctx.RequestAborted);
            ctx.Response.StatusCode = StatusCodes.Status204NoContent;
        }
        catch (StoreException ex) when (ex.Kind == StoreErrorKind.NotFound)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status404NotFound, "not_found", ex.Message);
        }
        catch (StoreException ex) when (ex.Kind == StoreErrorKind.Forbidden)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status403Forbidden, "forbidden", ex.Message);
        }
    }

    public static object ToDto(ScheduledJobRecord j) => new
    {
        id = j.Id.ToString(),
        kind = j.Kind,
        status = j.Status,
        run_at = j.RunAt.ToUniversalTime().ToString("O"),
        payload_json = j.PayloadJson,
        last_error = j.LastError,
        created_at = j.CreatedAt.ToUnixTimeSeconds(),
        updated_at = j.UpdatedAt.ToUnixTimeSeconds()
    };

    private sealed record ScheduleJobRequest(
        string? Kind,
        [property: JsonPropertyName("run_at")] DateTimeOffset? RunAt,
        [property: JsonPropertyName("payload_json")] string? PayloadJson,
        JsonElement? Payload);
}
