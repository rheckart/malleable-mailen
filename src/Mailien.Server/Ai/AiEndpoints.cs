using System.Globalization;
using System.Text.Json.Serialization;
using Mailien.AI;
using Mailien.Domain;
using Mailien.Server.Config;
using Mailien.Server.Http;
using Mailien.Server.Store;

namespace Mailien.Server.Ai;

public sealed class AiEndpoints(
    ICloudStore store,
    ScamShieldAiAnalyzer scamAnalyzer,
    WorkspaceSculptorService sculptor,
    bool hasProvider,
    ServerConfig config,
    TimeProvider timeProvider,
    ILogger<AiEndpoints> logger)
{
    public const int MaxScamRequestBytes = 16 * 1024;
    public const int MaxSculptRequestBytes = 64 * 1024;
    public static readonly TimeSpan VerdictCacheTtl = TimeSpan.FromHours(24);

    readonly ICloudStore store = store;
    readonly ScamShieldAiAnalyzer scamAnalyzer = scamAnalyzer;
    readonly WorkspaceSculptorService sculptor = sculptor;
    readonly bool hasProvider = hasProvider;
    readonly ServerConfig config = config;
    readonly TimeProvider timeProvider = timeProvider;
    readonly ILogger<AiEndpoints> logger = logger;

    public async Task HandleScamCheckAsync(HttpContext ctx)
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
            (_, sub) = await this.store.GetUserAndSubscriptionAsync(userId.Value, ctx.RequestAborted);
        }
        catch (StoreException)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "unauthorized", "Account not active.");
            return;
        }

        var now = this.timeProvider.GetUtcNow();
        if (this.config.SelfHosted)
            sub = EntitlementEvaluator.SelfHostedSubscription(userId.Value);

        if (!EntitlementEvaluator.CanUseAi(sub, now))
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status402PaymentRequired, "subscription_inactive",
                "Active Mailien Pro subscription required for Managed AI Scam Shield.");
            return;
        }

        if (!this.hasProvider)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status503ServiceUnavailable, "ai_not_configured",
                "Managed AI is not configured on this self-hosted server. Set GEMINI_API_KEY, OPENROUTER_API_KEY, or an OpenAI-compatible endpoint, or use local BYOK in Mailien Settings.");
            return;
        }

        var (ok, tooLarge, req) = await HttpJsonHelper.ReadJsonLimitedAsync<ScamCheckRequest>(ctx.Request, MaxScamRequestBytes, ctx.RequestAborted);
        if (tooLarge)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status413PayloadTooLarge, "payload_too_large", "Request body exceeds 16 KB limit.");
            return;
        }
        if (!ok || req is null)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "invalid_request", "Invalid JSON payload.");
            return;
        }

        string fingerprint = (req.MessageFingerprint ?? string.Empty).Trim();
        if (fingerprint.Length > 128)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "invalid_request", "message_fingerprint exceeds maximum length.");
            return;
        }

        string periodYm = now.UtcDateTime.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        var resetAt = NextMonthStartUtc(now);

        if (!req.ForceFresh && !string.IsNullOrEmpty(fingerprint))
        {
            var cached = await this.store.GetCachedAiVerdictAsync(userId.Value, fingerprint, now, ctx.RequestAborted);
            if (cached is not null)
            {
                var usage = await this.store.GetAiUsageMonthlyAsync(userId.Value, periodYm, ctx.RequestAborted);
                SetQuotaHeaders(ctx, this.config.AiMonthlyQuotaPro, usage.RequestsCount, resetAt);
                if (this.logger.IsEnabled(LogLevel.Information))
                    this.logger.LogInformation("AI scam check completed (cached=true, model={Model}, user={UserId})", cached.Model, userId.Value);

                await HttpJsonHelper.WriteJsonAsync(ctx, StatusCodes.Status200OK, new ScamCheckResponse(
                    cached.Verdict, cached.Confidence, cached.RedFlags, cached.Summary, cached.Model,
                    Cached: true, new UsageDto(usage.RequestsCount, this.config.AiMonthlyQuotaPro)));
                return;
            }
        }

        int usedAfterReserve;
        try
        {
            usedAfterReserve = await this.store.ReserveAiQuotaAsync(userId.Value, periodYm, this.config.AiMonthlyQuotaPro, ctx.RequestAborted);
        }
        catch (StoreException ex) when (ex.Kind == StoreErrorKind.QuotaExceeded)
        {
            int retryAfter = Math.Max(1, (int)(resetAt - now).TotalSeconds);
            SetQuotaHeaders(ctx, this.config.AiMonthlyQuotaPro, this.config.AiMonthlyQuotaPro, resetAt);
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status429TooManyRequests, "quota_exceeded",
                $"Monthly Mailien Pro AI check limit ({this.config.AiMonthlyQuotaPro}) reached.", retryAfter);
            return;
        }

        ScamAnalysisResult analysis;
        try
        {
            analysis = await this.scamAnalyzer.AnalyzeAsync(req.Context ?? new ScamContext(), ctx.RequestAborted);
        }
        catch (Exception)
        {
            await this.store.ReleaseAiQuotaAsync(userId.Value, periodYm, ctx.RequestAborted);
            SetQuotaHeaders(ctx, this.config.AiMonthlyQuotaPro, Math.Max(0, usedAfterReserve - 1), resetAt);
            this.logger.LogWarning("AI scam check upstream unavailable for user {UserId}", userId.Value);
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status502BadGateway, "upstream_ai_unavailable",
                "AI verification upstreams are currently unavailable.");
            return;
        }

        long costMicroUsd = ((analysis.InputTokens * 3) + (analysis.OutputTokens * 25)) / 10;
        await this.store.RecordAiUsageTokensAsync(userId.Value, periodYm, analysis.InputTokens, analysis.OutputTokens, costMicroUsd, ctx.RequestAborted);

        if (!string.IsNullOrEmpty(fingerprint))
            await this.store.PutCachedAiVerdictAsync(userId.Value, fingerprint, analysis.Verdict, now + VerdictCacheTtl, ctx.RequestAborted);

        SetQuotaHeaders(ctx, this.config.AiMonthlyQuotaPro, usedAfterReserve, resetAt);
        if (this.logger.IsEnabled(LogLevel.Information))
        {
            this.logger.LogInformation("AI scam check completed (cached=false, model={Model}, in={InTok}, out={OutTok}, user={UserId})",
                analysis.Verdict.Model, analysis.InputTokens, analysis.OutputTokens, userId.Value);
        }

        await HttpJsonHelper.WriteJsonAsync(ctx, StatusCodes.Status200OK, new ScamCheckResponse(
            analysis.Verdict.Verdict, analysis.Verdict.Confidence, analysis.Verdict.RedFlags,
            analysis.Verdict.Summary, analysis.Verdict.Model, Cached: false,
            new UsageDto(usedAfterReserve, this.config.AiMonthlyQuotaPro)));
    }

    public async Task HandleSculptAsync(HttpContext ctx)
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
            (_, sub) = await this.store.GetUserAndSubscriptionAsync(userId.Value, ctx.RequestAborted);
        }
        catch (StoreException)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "unauthorized", "Account not active.");
            return;
        }

        var now = this.timeProvider.GetUtcNow();
        if (this.config.SelfHosted)
            sub = EntitlementEvaluator.SelfHostedSubscription(userId.Value);

        if (!EntitlementEvaluator.CanUseAi(sub, now))
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status402PaymentRequired, "subscription_inactive",
                "Active Mailien Pro subscription required for Workspace Sculpting.");
            return;
        }

        if (!this.hasProvider)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status503ServiceUnavailable, "ai_not_configured",
                "Managed AI is not configured on this self-hosted server.");
            return;
        }

        var (ok, tooLarge, req) = await HttpJsonHelper.ReadJsonLimitedAsync<SculptHttpRequest>(ctx.Request, MaxSculptRequestBytes, ctx.RequestAborted);
        if (tooLarge)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status413PayloadTooLarge, "payload_too_large", "Request body exceeds 64 KB limit.");
            return;
        }
        if (!ok || req is null || string.IsNullOrWhiteSpace(req.Prompt))
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "invalid_request", "A non-empty 'prompt' is required.");
            return;
        }

        string periodYm = now.UtcDateTime.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        var resetAt = NextMonthStartUtc(now);

        int usedAfterReserve;
        try
        {
            usedAfterReserve = await this.store.ReserveAiQuotaAsync(userId.Value, periodYm, this.config.AiMonthlyQuotaPro, ctx.RequestAborted);
        }
        catch (StoreException ex) when (ex.Kind == StoreErrorKind.QuotaExceeded)
        {
            int retryAfter = Math.Max(1, (int)(resetAt - now).TotalSeconds);
            SetQuotaHeaders(ctx, this.config.AiMonthlyQuotaPro, this.config.AiMonthlyQuotaPro, resetAt);
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status429TooManyRequests, "quota_exceeded",
                $"Monthly Mailien Pro AI check limit ({this.config.AiMonthlyQuotaPro}) reached.", retryAfter);
            return;
        }

        SculptResult result;
        try
        {
            result = await this.sculptor.SculptAsync(
                new SculptRequest(req.CurrentSpecYaml ?? string.Empty, req.Prompt.Trim(), req.RoslynDiagnosticsHint),
                cancellationToken: ctx.RequestAborted);
        }
        catch (Exception)
        {
            await this.store.ReleaseAiQuotaAsync(userId.Value, periodYm, ctx.RequestAborted);
            SetQuotaHeaders(ctx, this.config.AiMonthlyQuotaPro, Math.Max(0, usedAfterReserve - 1), resetAt);
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status502BadGateway, "upstream_ai_unavailable",
                "AI workspace sculptor upstreams are currently unavailable.");
            return;
        }

        long costMicroUsd = ((result.InputTokens * 3) + (result.OutputTokens * 25)) / 10;
        await this.store.RecordAiUsageTokensAsync(userId.Value, periodYm, result.InputTokens, result.OutputTokens, costMicroUsd, ctx.RequestAborted);
        SetQuotaHeaders(ctx, this.config.AiMonthlyQuotaPro, usedAfterReserve, resetAt);

        if (!result.Success)
        {
            await HttpJsonHelper.WriteJsonAsync(ctx, StatusCodes.Status422UnprocessableEntity, new
            {
                error = new ApiErrorBody("sculpt_validation_failed", "Generated workspace spec failed validation or Roslyn sandbox checks."),
                diagnostics = result.Diagnostics.Select(d => new { code = d.Code, message = d.Message }).ToList(),
                attempts = result.Attempts,
                model = result.Model,
                usage = new UsageDto(usedAfterReserve, this.config.AiMonthlyQuotaPro)
            });
            return;
        }

        await HttpJsonHelper.WriteJsonAsync(ctx, StatusCodes.Status200OK, new SculptHttpResponse(
            result.ProposedSpecYaml!,
            result.DiffSummary ?? string.Empty,
            result.Capabilities!,
            result.Warnings,
            result.Model,
            result.Attempts,
            new UsageDto(usedAfterReserve, this.config.AiMonthlyQuotaPro)));
    }

    static DateTimeOffset NextMonthStartUtc(DateTimeOffset now)
    {
        var utc = now.UtcDateTime;
        return new DateTimeOffset(utc.Year, utc.Month, 1, 0, 0, 0, TimeSpan.Zero).AddMonths(1);
    }

    static void SetQuotaHeaders(HttpContext ctx, int limit, int used, DateTimeOffset resetAt)
    {
        ctx.Response.Headers["X-Quota-Limit"] = limit.ToString(CultureInfo.InvariantCulture);
        ctx.Response.Headers["X-Quota-Remaining"] = Math.Max(0, limit - used).ToString(CultureInfo.InvariantCulture);
        ctx.Response.Headers["X-Quota-Reset"] = resetAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
    }

    sealed record UsageDto(int Used, int Limit);

    sealed record ScamCheckRequest(
        [property: JsonPropertyName("message_fingerprint")] string? MessageFingerprint,
        [property: JsonPropertyName("force_fresh")] bool ForceFresh,
        ScamContext? Context);

    sealed record ScamCheckResponse(
        string Verdict,
        double Confidence,
        [property: JsonPropertyName("red_flags")] IReadOnlyList<string> RedFlags,
        string Summary,
        string Model,
        bool Cached,
        UsageDto Usage);

    sealed record SculptHttpRequest(
        [property: JsonPropertyName("current_spec_yaml")] string? CurrentSpecYaml,
        string? Prompt,
        [property: JsonPropertyName("roslyn_diagnostics_hint")] IReadOnlyList<string>? RoslynDiagnosticsHint);

    sealed record SculptHttpResponse(
        [property: JsonPropertyName("proposed_spec_yaml")] string ProposedSpecYaml,
        [property: JsonPropertyName("diff_summary")] string DiffSummary,
        CapabilityManifest Capabilities,
        IReadOnlyList<string> Warnings,
        string Model,
        int Attempts,
        UsageDto Usage);
}
