using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using Mailien.Domain;
using Mailien.Server.Config;
using Mailien.Server.Http;
using Mailien.Server.Mailer;
using Mailien.Server.Store;

namespace Mailien.Server.Auth;

public sealed class AuthEndpoints
{
    public const int MaxAuthBodyBytes = 8 * 1024;
    public const int ChallengeMaxTries = 5;
    public const int StartRateLimit = 5;
    public static readonly TimeSpan ChallengeTtl = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan RefreshTokenTtl = TimeSpan.FromDays(90);
    public static readonly TimeSpan StartRateWindow = TimeSpan.FromHours(1);

    readonly ICloudStore store;
    readonly IAuthMailer mailer;
    readonly Ed25519JwtService jwt;
    readonly ServerConfig config;
    readonly bool aiConfigured;
    readonly HashSet<string>? allowedEmails;
    readonly SlidingWindowRateLimiter startLimiter;
    readonly TimeProvider timeProvider;
    readonly ILogger<AuthEndpoints> logger;

    public AuthEndpoints(
        ICloudStore store,
        IAuthMailer mailer,
        Ed25519JwtService jwt,
        ServerConfig config,
        bool aiConfigured,
        TimeProvider timeProvider,
        ILogger<AuthEndpoints> logger)
    {
        this.store = store;
        this.mailer = mailer;
        this.jwt = jwt;
        this.config = config;
        this.aiConfigured = aiConfigured;
        this.timeProvider = timeProvider;
        this.logger = logger;
        startLimiter = new SlidingWindowRateLimiter(StartRateLimit, StartRateWindow);

        if (config.AllowedEmails.Count > 0)
        {
            allowedEmails = new HashSet<string>(
                config.AllowedEmails.Select(e => ServerConfig.NormalizeEmail(e) ?? e.Trim().ToLowerInvariant()),
                StringComparer.OrdinalIgnoreCase);
        }
    }

    public async Task RequireAuthMiddlewareAsync(HttpContext ctx, RequestDelegate next)
    {
        string authz = ctx.Request.Headers.Authorization.ToString().Trim();
        if (authz.Length < 8 || !authz.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "unauthorized", "Missing or malformed Bearer token.");
            return;
        }

        string token = authz[7..].Trim();
        if (string.IsNullOrEmpty(token) || !jwt.TryVerifyAccessToken(token, out var userId))
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "unauthorized", "Invalid or expired access token.");
            return;
        }

        ctx.Items[HttpJsonHelper.UserIdItemKey] = userId;
        await next(ctx);
    }

    public Guid? TryAuthenticateHeader(HttpContext ctx)
    {
        string authz = ctx.Request.Headers.Authorization.ToString().Trim();
        if (authz.Length < 8 || !authz.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return null;
        string token = authz[7..].Trim();
        return jwt.TryVerifyAccessToken(token, out var userId) ? userId : null;
    }

    public async Task HandleStartAsync(HttpContext ctx)
    {
        var (ok, tooLarge, req) = await HttpJsonHelper.ReadJsonLimitedAsync<StartRequest>(ctx.Request, MaxAuthBodyBytes, ctx.RequestAborted);
        if (tooLarge)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status413PayloadTooLarge, "payload_too_large", "Request body too large.");
            return;
        }
        if (!ok || req is null)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "invalid_request", "Invalid JSON payload.");
            return;
        }

        string? email = ServerConfig.NormalizeEmail(req.Email);
        if (email is null)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "invalid_email", "Please provide a valid email address.");
            return;
        }

        if (!IsEmailAllowed(email))
        {
            await WriteEmailNotAllowedAsync(ctx);
            return;
        }

        var now = timeProvider.GetUtcNow();
        string clientIp = HttpJsonHelper.ExtractClientIp(ctx);
        var (allowed, retryAfter) = startLimiter.AllowPair($"ip:{clientIp}", $"email:{email}", now);
        if (!allowed)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status429TooManyRequests, "rate_limited",
                "Too many verification requests. Please wait before trying again.", retryAfter);
            return;
        }

        string code = Generate6DigitOtp();
        string rawToken = GenerateUrlToken(32);
        byte[] codeHash = Ed25519KeyLoader.Sha256Bytes(code);
        byte[] tokenHash = Ed25519KeyLoader.Sha256Bytes(rawToken);
        var challenge = await store.CreateAuthChallengeAsync(email, codeHash, tokenHash, now + ChallengeTtl, ctx.RequestAborted);

        string magicLink = $"{config.WebBaseUrl}/auth/verify?challenge_id={Uri.EscapeDataString(challenge.Id.ToString())}&token={Uri.EscapeDataString(rawToken)}";
        try
        {
            await mailer.SendAuthChallengeAsync(email, challenge.Id.ToString(), code, magicLink, ctx.RequestAborted);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to send auth challenge email for {ChallengeId}", challenge.Id);
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status502BadGateway, "email_delivery_failed",
                "Unable to send verification email right now.");
            return;
        }

        await HttpJsonHelper.WriteJsonAsync(ctx, StatusCodes.Status202Accepted, new StartResponse(
            challenge.Id.ToString(),
            (int)ChallengeTtl.TotalSeconds));
    }

    public async Task HandleVerifyAsync(HttpContext ctx)
    {
        var (ok, tooLarge, req) = await HttpJsonHelper.ReadJsonLimitedAsync<VerifyRequest>(ctx.Request, MaxAuthBodyBytes, ctx.RequestAborted);
        if (tooLarge)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status413PayloadTooLarge, "payload_too_large", "Request body too large.");
            return;
        }
        if (!ok || req is null)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "invalid_request", "Invalid JSON payload.");
            return;
        }

        string code = (req.Code ?? string.Empty).Trim();
        string token = (req.Token ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(code) && string.IsNullOrEmpty(token))
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "invalid_request", "Either code or token is required.");
            return;
        }

        Guid? challengeId = null;
        if (!string.IsNullOrWhiteSpace(req.ChallengeId))
        {
            if (!Guid.TryParse(req.ChallengeId.Trim(), out var cid))
            {
                await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "invalid_request", "Invalid challenge_id.");
                return;
            }
            challengeId = cid;
        }
        else if (string.IsNullOrEmpty(token))
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "invalid_request", "challenge_id is required when verifying by code.");
            return;
        }

        string devRaw = string.IsNullOrWhiteSpace(req.DeviceId)
            ? ctx.Request.Headers["X-Device-Id"].ToString().Trim()
            : req.DeviceId.Trim();
        if (!Guid.TryParse(devRaw, out var deviceId) || deviceId == Guid.Empty)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "invalid_request", "Valid device_id UUID is required.");
            return;
        }

        string deviceName = (req.DeviceName ?? string.Empty).Trim();
        if (deviceName.Length > 128)
            deviceName = deviceName[..128];

        string refreshPlain = GenerateRefreshToken();
        var now = timeProvider.GetUtcNow();

        UserRecord user;
        SubscriptionRecord sub;
        try
        {
            (user, sub, _) = await store.VerifyAuthChallengeAsync(
                challengeId,
                string.IsNullOrEmpty(code) ? null : Ed25519KeyLoader.Sha256Bytes(code),
                string.IsNullOrEmpty(token) ? null : Ed25519KeyLoader.Sha256Bytes(token),
                ChallengeMaxTries,
                deviceId,
                deviceName,
                Ed25519KeyLoader.Sha256Bytes(refreshPlain),
                now + RefreshTokenTtl,
                now,
                ctx.RequestAborted);
        }
        catch (StoreException ex)
        {
            await WriteAuthStoreErrorAsync(ctx, ex.Kind);
            return;
        }

        if (!IsEmailAllowed(user.Email))
        {
            await store.RevokeRefreshTokenAsync(user.Id, Ed25519KeyLoader.Sha256Bytes(refreshPlain), false, now, ctx.RequestAborted);
            await WriteEmailNotAllowedAsync(ctx);
            return;
        }

        if (config.SelfHosted)
            sub = EntitlementEvaluator.SelfHostedSubscription(user.Id);

        string accessJwt = jwt.SignAccessToken(user, sub, now);
        await HttpJsonHelper.WriteJsonAsync(ctx, StatusCodes.Status200OK, BuildSessionResponse(accessJwt, refreshPlain, user, sub));
    }

    public async Task HandleRefreshAsync(HttpContext ctx)
    {
        var (ok, tooLarge, req) = await HttpJsonHelper.ReadJsonLimitedAsync<RefreshRequest>(ctx.Request, MaxAuthBodyBytes, ctx.RequestAborted);
        if (tooLarge)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status413PayloadTooLarge, "payload_too_large", "Request body too large.");
            return;
        }
        if (!ok || req is null)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "invalid_request", "Invalid JSON payload.");
            return;
        }

        string oldPlain = (req.RefreshToken ?? string.Empty).Trim();
        if (!oldPlain.StartsWith("mlr_", StringComparison.Ordinal) || oldPlain.Length < 20)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "invalid_token", "Invalid refresh token.");
            return;
        }

        Guid? deviceId = null;
        string devRaw = string.IsNullOrWhiteSpace(req.DeviceId)
            ? ctx.Request.Headers["X-Device-Id"].ToString().Trim()
            : req.DeviceId.Trim();
        if (!string.IsNullOrEmpty(devRaw))
        {
            if (!Guid.TryParse(devRaw, out var parsed))
            {
                await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "invalid_request", "Invalid device_id UUID.");
                return;
            }
            deviceId = parsed;
        }

        string newPlain = GenerateRefreshToken();
        var now = timeProvider.GetUtcNow();

        UserRecord user;
        SubscriptionRecord sub;
        try
        {
            (user, sub, _) = await store.RotateRefreshTokenAsync(
                Ed25519KeyLoader.Sha256Bytes(oldPlain),
                deviceId,
                Ed25519KeyLoader.Sha256Bytes(newPlain),
                now + RefreshTokenTtl,
                now,
                ctx.RequestAborted);
        }
        catch (StoreException ex)
        {
            await WriteRefreshStoreErrorAsync(ctx, ex.Kind);
            return;
        }

        if (!IsEmailAllowed(user.Email))
        {
            await store.RevokeRefreshTokenAsync(user.Id, Ed25519KeyLoader.Sha256Bytes(newPlain), false, now, ctx.RequestAborted);
            await WriteEmailNotAllowedAsync(ctx);
            return;
        }

        if (config.SelfHosted)
            sub = EntitlementEvaluator.SelfHostedSubscription(user.Id);

        string accessJwt = jwt.SignAccessToken(user, sub, now);
        await HttpJsonHelper.WriteJsonAsync(ctx, StatusCodes.Status200OK, BuildSessionResponse(accessJwt, newPlain, user, sub));
    }

    public async Task HandleLogoutAsync(HttpContext ctx)
    {
        var userId = HttpJsonHelper.GetUserId(ctx);
        if (userId is null)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "unauthorized", "Authentication required.");
            return;
        }

        LogoutRequest req = new(null, false);
        if (ctx.Request.ContentLength is not 0)
        {
            var (ok, tooLarge, parsed) = await HttpJsonHelper.ReadJsonLimitedAsync<LogoutRequest>(ctx.Request, MaxAuthBodyBytes, ctx.RequestAborted);
            if (tooLarge)
            {
                await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status413PayloadTooLarge, "payload_too_large", "Request body too large.");
                return;
            }
            if (ok && parsed is not null)
                req = parsed;
        }

        byte[]? tokenHash = string.IsNullOrWhiteSpace(req.RefreshToken)
            ? null
            : Ed25519KeyLoader.Sha256Bytes(req.RefreshToken.Trim());

        await store.RevokeRefreshTokenAsync(userId.Value, tokenHash, req.AllDevices, timeProvider.GetUtcNow(), ctx.RequestAborted);
        ctx.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    public async Task HandleMeAsync(HttpContext ctx)
    {
        var userId = HttpJsonHelper.GetUserId(ctx);
        if (userId is null)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "unauthorized", "Authentication required.");
            return;
        }

        UserRecord user;
        SubscriptionRecord sub;
        try
        {
            (user, sub) = await store.GetUserAndSubscriptionAsync(userId.Value, ctx.RequestAborted);
        }
        catch (StoreException)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "unauthorized", "Account not active.");
            return;
        }

        if (!IsEmailAllowed(user.Email))
        {
            await WriteEmailNotAllowedAsync(ctx);
            return;
        }

        var now = timeProvider.GetUtcNow();
        if (config.SelfHosted)
            sub = EntitlementEvaluator.SelfHostedSubscription(user.Id);

        string periodYm = now.UtcDateTime.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        var usage = await store.GetAiUsageMonthlyAsync(user.Id, periodYm, ctx.RequestAborted);
        var syncMeta = await store.GetSyncMetaAsync(user.Id, ctx.RequestAborted);
        int limit = aiConfigured && EntitlementEvaluator.CanUseAi(sub, now) ? config.AiMonthlyQuotaPro : 0;

        await HttpJsonHelper.WriteJsonAsync(ctx, StatusCodes.Status200OK, new MeResponse(
            new MeUser(user.Id.ToString(), user.Email),
            new MeSubscription(
                sub.PlanTier,
                sub.Status,
                sub.CancelAtPeriodEnd,
                sub.CurrentPeriodEnd?.ToUnixTimeSeconds(),
                sub.GraceUntil?.ToUnixTimeSeconds()),
            new MeAiUsage(periodYm, usage.RequestsCount, limit),
            new MeSync(syncMeta.LatestSeq, syncMeta.KeyVersion, syncMeta.SnapshotBytes)));
    }

    bool IsEmailAllowed(string email)
    {
        if (allowedEmails is null || allowedEmails.Count == 0)
            return true;
        string norm = ServerConfig.NormalizeEmail(email) ?? email.Trim().ToLowerInvariant();
        return allowedEmails.Contains(norm);
    }

    static Task WriteEmailNotAllowedAsync(HttpContext ctx) =>
        HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status403Forbidden, "email_not_allowed",
            "This email address is not authorized on this Mailien server.");

    static Task WriteAuthStoreErrorAsync(HttpContext ctx, StoreErrorKind kind) => kind switch
    {
        StoreErrorKind.NotFound => HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "invalid_challenge", "Invalid verification challenge."),
        StoreErrorKind.ChallengeConsumed => HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "challenge_consumed", "Verification challenge has already been used."),
        StoreErrorKind.ChallengeExpired => HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "challenge_expired", "Verification code has expired. Please request a new one."),
        StoreErrorKind.ChallengeAttemptsExceeded => HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status429TooManyRequests, "too_many_attempts", "Maximum verification attempts exceeded. Please request a new code."),
        StoreErrorKind.InvalidChallengeSecret => HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "invalid_code", "Invalid verification code or token."),
        StoreErrorKind.AccountDeleted => HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status403Forbidden, "account_deleted", "Account is deleted."),
        _ => HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status500InternalServerError, "internal_error", "Verification failed.")
    };

    static Task WriteRefreshStoreErrorAsync(HttpContext ctx, StoreErrorKind kind) => kind switch
    {
        StoreErrorKind.TokenReused => HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "token_reused", "Refresh token reuse detected; session family revoked."),
        StoreErrorKind.TokenExpired => HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "token_expired", "Refresh token expired."),
        StoreErrorKind.AccountDeleted => HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status403Forbidden, "account_deleted", "Account is deleted."),
        _ => HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "invalid_token", "Invalid refresh token.")
    };

    static AuthSessionResponse BuildSessionResponse(string accessJwt, string refreshPlain, UserRecord user, SubscriptionRecord sub) =>
        new(
            accessJwt,
            (int)Ed25519JwtService.AccessTokenTtl.TotalSeconds,
            refreshPlain,
            new AuthSessionUser(
                user.Id.ToString(),
                user.Email,
                sub.PlanTier,
                sub.Status,
                sub.CurrentPeriodEnd?.ToUnixTimeSeconds(),
                sub.GraceUntil?.ToUnixTimeSeconds()));

    static string Generate6DigitOtp() =>
        RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", CultureInfo.InvariantCulture);

    static string GenerateUrlToken(int byteLen)
    {
        byte[] bytes = RandomNumberGenerator.GetBytes(byteLen);
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    static string GenerateRefreshToken() =>
        "mlr_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    sealed record StartRequest(string? Email);
    sealed record StartResponse([property: JsonPropertyName("challenge_id")] string ChallengeId, [property: JsonPropertyName("expires_in_sec")] int ExpiresInSec);
    sealed record VerifyRequest(string? ChallengeId, string? Code, string? Token, string? DeviceId, string? DeviceName);
    sealed record RefreshRequest(string? RefreshToken, string? DeviceId);
    sealed record LogoutRequest(string? RefreshToken, bool AllDevices);

    sealed record AuthSessionUser(
        string Id,
        string Email,
        string Plan,
        string Status,
        [property: JsonPropertyName("current_period_end")] long? CurrentPeriodEnd,
        [property: JsonPropertyName("grace_until")] long? GraceUntil);

    sealed record AuthSessionResponse(
        [property: JsonPropertyName("access_token")] string AccessToken,
        [property: JsonPropertyName("expires_in_sec")] int ExpiresInSec,
        [property: JsonPropertyName("refresh_token")] string RefreshToken,
        AuthSessionUser User);

    sealed record MeUser(string Id, string Email);
    sealed record MeSubscription(
        string Plan,
        string Status,
        [property: JsonPropertyName("cancel_at_period_end")] bool CancelAtPeriodEnd,
        [property: JsonPropertyName("current_period_end")] long? CurrentPeriodEnd,
        [property: JsonPropertyName("grace_until")] long? GraceUntil);
    sealed record MeAiUsage(string Period, int Used, int Limit);
    sealed record MeSync(
        [property: JsonPropertyName("latest_seq")] long LatestSeq,
        [property: JsonPropertyName("key_version")] short KeyVersion,
        [property: JsonPropertyName("snapshot_bytes")] int SnapshotBytes);
    sealed record MeResponse(
        MeUser User,
        MeSubscription Subscription,
        [property: JsonPropertyName("ai_usage")] MeAiUsage AiUsage,
        MeSync Sync);
}
