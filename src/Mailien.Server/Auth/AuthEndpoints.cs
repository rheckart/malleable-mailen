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

    private readonly ICloudStore _store;
    private readonly IAuthMailer _mailer;
    private readonly Ed25519JwtService _jwt;
    private readonly ServerConfig _config;
    private readonly bool _aiConfigured;
    private readonly HashSet<string>? _allowedEmails;
    private readonly SlidingWindowRateLimiter _startLimiter;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<AuthEndpoints> _logger;

    public AuthEndpoints(
        ICloudStore store,
        IAuthMailer mailer,
        Ed25519JwtService jwt,
        ServerConfig config,
        bool aiConfigured,
        TimeProvider timeProvider,
        ILogger<AuthEndpoints> logger)
    {
        _store = store;
        _mailer = mailer;
        _jwt = jwt;
        _config = config;
        _aiConfigured = aiConfigured;
        _timeProvider = timeProvider;
        _logger = logger;
        _startLimiter = new SlidingWindowRateLimiter(StartRateLimit, StartRateWindow);

        if (config.AllowedEmails.Count > 0)
        {
            _allowedEmails = new HashSet<string>(
                config.AllowedEmails.Select(e => ServerConfig.NormalizeEmail(e) ?? e.Trim().ToLowerInvariant()),
                StringComparer.OrdinalIgnoreCase);
        }
    }

    public async Task RequireAuthMiddlewareAsync(HttpContext ctx, RequestDelegate next)
    {
        var authz = ctx.Request.Headers.Authorization.ToString().Trim();
        if (authz.Length < 8 || !authz.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "unauthorized", "Missing or malformed Bearer token.");
            return;
        }

        var token = authz[7..].Trim();
        if (string.IsNullOrEmpty(token) || !_jwt.TryVerifyAccessToken(token, out var userId))
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "unauthorized", "Invalid or expired access token.");
            return;
        }

        ctx.Items[HttpJsonHelper.UserIdItemKey] = userId;
        await next(ctx);
    }

    public Guid? TryAuthenticateHeader(HttpContext ctx)
    {
        var authz = ctx.Request.Headers.Authorization.ToString().Trim();
        if (authz.Length < 8 || !authz.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return null;
        var token = authz[7..].Trim();
        return _jwt.TryVerifyAccessToken(token, out var userId) ? userId : null;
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

        var email = ServerConfig.NormalizeEmail(req.Email);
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

        var now = _timeProvider.GetUtcNow();
        var clientIp = HttpJsonHelper.ExtractClientIp(ctx);
        var (allowed, retryAfter) = _startLimiter.AllowPair($"ip:{clientIp}", $"email:{email}", now);
        if (!allowed)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status429TooManyRequests, "rate_limited",
                "Too many verification requests. Please wait before trying again.", retryAfter);
            return;
        }

        var code = Generate6DigitOtp();
        var rawToken = GenerateUrlToken(32);
        var codeHash = Ed25519KeyLoader.Sha256Bytes(code);
        var tokenHash = Ed25519KeyLoader.Sha256Bytes(rawToken);
        var challenge = await _store.CreateAuthChallengeAsync(email, codeHash, tokenHash, now + ChallengeTtl, ctx.RequestAborted);

        var magicLink = $"{_config.WebBaseUrl}/auth/verify?challenge_id={Uri.EscapeDataString(challenge.Id.ToString())}&token={Uri.EscapeDataString(rawToken)}";
        try
        {
            await _mailer.SendAuthChallengeAsync(email, challenge.Id.ToString(), code, magicLink, ctx.RequestAborted);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send auth challenge email for {ChallengeId}", challenge.Id);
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

        var code = (req.Code ?? string.Empty).Trim();
        var token = (req.Token ?? string.Empty).Trim();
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

        var devRaw = string.IsNullOrWhiteSpace(req.DeviceId)
            ? ctx.Request.Headers["X-Device-Id"].ToString().Trim()
            : req.DeviceId.Trim();
        if (!Guid.TryParse(devRaw, out var deviceId) || deviceId == Guid.Empty)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "invalid_request", "Valid device_id UUID is required.");
            return;
        }

        var deviceName = (req.DeviceName ?? string.Empty).Trim();
        if (deviceName.Length > 128)
            deviceName = deviceName[..128];

        var refreshPlain = GenerateRefreshToken();
        var now = _timeProvider.GetUtcNow();

        UserRecord user;
        SubscriptionRecord sub;
        try
        {
            (user, sub, _) = await _store.VerifyAuthChallengeAsync(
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
            await _store.RevokeRefreshTokenAsync(user.Id, Ed25519KeyLoader.Sha256Bytes(refreshPlain), false, now, ctx.RequestAborted);
            await WriteEmailNotAllowedAsync(ctx);
            return;
        }

        if (_config.SelfHosted)
            sub = EntitlementEvaluator.SelfHostedSubscription(user.Id);

        var accessJwt = _jwt.SignAccessToken(user, sub, now);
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

        var oldPlain = (req.RefreshToken ?? string.Empty).Trim();
        if (!oldPlain.StartsWith("mlr_", StringComparison.Ordinal) || oldPlain.Length < 20)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "invalid_token", "Invalid refresh token.");
            return;
        }

        Guid? deviceId = null;
        var devRaw = string.IsNullOrWhiteSpace(req.DeviceId)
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

        var newPlain = GenerateRefreshToken();
        var now = _timeProvider.GetUtcNow();

        UserRecord user;
        SubscriptionRecord sub;
        try
        {
            (user, sub, _) = await _store.RotateRefreshTokenAsync(
                Ed25519KeyLoader.Sha256Bytes(oldPlain),
                deviceId,
                Ed25519KeyLoader.Sha256Bytes(newPlain),
                now + RefreshTokenTtl,
                now,
                ctx.RequestAborted);
        }
        catch (StoreException ex)
        {
            switch (ex.Kind)
            {
                case StoreErrorKind.TokenReused:
                    await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "token_reused", "Refresh token reuse detected; session family revoked.");
                    break;
                case StoreErrorKind.TokenExpired:
                    await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "token_expired", "Refresh token expired.");
                    break;
                case StoreErrorKind.AccountDeleted:
                    await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status403Forbidden, "account_deleted", "Account is deleted.");
                    break;
                default:
                    await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "invalid_token", "Invalid refresh token.");
                    break;
            }
            return;
        }

        if (!IsEmailAllowed(user.Email))
        {
            await _store.RevokeRefreshTokenAsync(user.Id, Ed25519KeyLoader.Sha256Bytes(newPlain), false, now, ctx.RequestAborted);
            await WriteEmailNotAllowedAsync(ctx);
            return;
        }

        if (_config.SelfHosted)
            sub = EntitlementEvaluator.SelfHostedSubscription(user.Id);

        var accessJwt = _jwt.SignAccessToken(user, sub, now);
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

        var tokenHash = string.IsNullOrWhiteSpace(req.RefreshToken)
            ? null
            : Ed25519KeyLoader.Sha256Bytes(req.RefreshToken.Trim());

        await _store.RevokeRefreshTokenAsync(userId.Value, tokenHash, req.AllDevices, _timeProvider.GetUtcNow(), ctx.RequestAborted);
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
            (user, sub) = await _store.GetUserAndSubscriptionAsync(userId.Value, ctx.RequestAborted);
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

        var now = _timeProvider.GetUtcNow();
        if (_config.SelfHosted)
            sub = EntitlementEvaluator.SelfHostedSubscription(user.Id);

        var periodYm = now.UtcDateTime.ToString("yyyy-MM");
        var usage = await _store.GetAiUsageMonthlyAsync(user.Id, periodYm, ctx.RequestAborted);
        var syncMeta = await _store.GetSyncMetaAsync(user.Id, ctx.RequestAborted);
        var limit = _aiConfigured && EntitlementEvaluator.CanUseAi(sub, now) ? _config.AiMonthlyQuotaPro : 0;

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

    private bool IsEmailAllowed(string email)
    {
        if (_allowedEmails is null || _allowedEmails.Count == 0)
            return true;
        var norm = ServerConfig.NormalizeEmail(email) ?? email.Trim().ToLowerInvariant();
        return _allowedEmails.Contains(norm);
    }

    private static Task WriteEmailNotAllowedAsync(HttpContext ctx) =>
        HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status403Forbidden, "email_not_allowed",
            "This email address is not authorized on this Mailien server.");

    private static Task WriteAuthStoreErrorAsync(HttpContext ctx, StoreErrorKind kind) => kind switch
    {
        StoreErrorKind.NotFound => HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "invalid_challenge", "Invalid verification challenge."),
        StoreErrorKind.ChallengeConsumed => HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "challenge_consumed", "Verification challenge has already been used."),
        StoreErrorKind.ChallengeExpired => HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "challenge_expired", "Verification code has expired. Please request a new one."),
        StoreErrorKind.ChallengeAttemptsExceeded => HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status429TooManyRequests, "too_many_attempts", "Maximum verification attempts exceeded. Please request a new code."),
        StoreErrorKind.InvalidChallengeSecret => HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "invalid_code", "Invalid verification code or token."),
        StoreErrorKind.AccountDeleted => HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status403Forbidden, "account_deleted", "Account is deleted."),
        _ => HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status500InternalServerError, "internal_error", "Verification failed.")
    };

    private static AuthSessionResponse BuildSessionResponse(string accessJwt, string refreshPlain, UserRecord user, SubscriptionRecord sub) =>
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

    private static string Generate6DigitOtp() =>
        RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");

    private static string GenerateUrlToken(int byteLen)
    {
        var bytes = RandomNumberGenerator.GetBytes(byteLen);
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static string GenerateRefreshToken() =>
        "mlr_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    private sealed record StartRequest(string? Email);
    private sealed record StartResponse([property: JsonPropertyName("challenge_id")] string ChallengeId, [property: JsonPropertyName("expires_in_sec")] int ExpiresInSec);
    private sealed record VerifyRequest(string? ChallengeId, string? Code, string? Token, string? DeviceId, string? DeviceName);
    private sealed record RefreshRequest(string? RefreshToken, string? DeviceId);
    private sealed record LogoutRequest(string? RefreshToken, bool AllDevices);

    private sealed record AuthSessionUser(
        string Id,
        string Email,
        string Plan,
        string Status,
        [property: JsonPropertyName("current_period_end")] long? CurrentPeriodEnd,
        [property: JsonPropertyName("grace_until")] long? GraceUntil);

    private sealed record AuthSessionResponse(
        [property: JsonPropertyName("access_token")] string AccessToken,
        [property: JsonPropertyName("expires_in_sec")] int ExpiresInSec,
        [property: JsonPropertyName("refresh_token")] string RefreshToken,
        AuthSessionUser User);

    private sealed record MeUser(string Id, string Email);
    private sealed record MeSubscription(
        string Plan,
        string Status,
        [property: JsonPropertyName("cancel_at_period_end")] bool CancelAtPeriodEnd,
        [property: JsonPropertyName("current_period_end")] long? CurrentPeriodEnd,
        [property: JsonPropertyName("grace_until")] long? GraceUntil);
    private sealed record MeAiUsage(string Period, int Used, int Limit);
    private sealed record MeSync(
        [property: JsonPropertyName("latest_seq")] long LatestSeq,
        [property: JsonPropertyName("key_version")] short KeyVersion,
        [property: JsonPropertyName("snapshot_bytes")] int SnapshotBytes);
    private sealed record MeResponse(
        MeUser User,
        MeSubscription Subscription,
        [property: JsonPropertyName("ai_usage")] MeAiUsage AiUsage,
        MeSync Sync);
}
