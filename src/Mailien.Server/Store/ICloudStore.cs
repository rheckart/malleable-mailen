using Mailien.Domain;

namespace Mailien.Server.Store;

public interface ICloudStore
{
    Task PingAsync(CancellationToken ct = default);
    Task MigrateAsync(CancellationToken ct = default);

    // Auth
    Task<AuthChallengeRecord> CreateAuthChallengeAsync(
        string email,
        byte[] codeHash,
        byte[] tokenHash,
        DateTimeOffset expiresAt,
        CancellationToken ct = default);

    Task<(UserRecord User, SubscriptionRecord Subscription, RefreshTokenRecord RefreshToken)> VerifyAuthChallengeAsync(
        Guid? challengeId,
        byte[]? codeHash,
        byte[]? tokenHash,
        int maxAttempts,
        Guid deviceId,
        string deviceName,
        byte[] refreshTokenHash,
        DateTimeOffset refreshExpiresAt,
        DateTimeOffset now,
        CancellationToken ct = default);

    Task<(UserRecord User, SubscriptionRecord Subscription, RefreshTokenRecord RefreshToken)> RotateRefreshTokenAsync(
        byte[] oldTokenHash,
        Guid? deviceId,
        byte[] newTokenHash,
        DateTimeOffset newExpiresAt,
        DateTimeOffset now,
        CancellationToken ct = default);

    Task RevokeRefreshTokenAsync(
        Guid userId,
        byte[]? tokenHash,
        bool allDevices,
        DateTimeOffset now,
        CancellationToken ct = default);

    Task<(UserRecord User, SubscriptionRecord Subscription)> GetUserAndSubscriptionAsync(
        Guid userId,
        CancellationToken ct = default);

    // Billing
    Task<string> SetUserStripeCustomerIdAsync(
        Guid userId,
        string customerId,
        CancellationToken ct = default);

    Task<bool> ApplyStripeWebhookEventAsync(
        string eventId,
        string eventType,
        Func<IStripeTransaction, Task> action,
        CancellationToken ct = default);

    // Sync
    Task<SyncMetaRecord> GetSyncMetaAsync(Guid userId, CancellationToken ct = default);
    Task<SyncStateRecord> GetSyncStateAsync(Guid userId, long sinceSeq, bool includeSnapshot, CancellationToken ct = default);
    Task<SyncPushResult> PushSyncAsync(SyncPushInput input, int compactionThreshold, CancellationToken ct = default);
    Task DeleteSyncVaultAsync(Guid userId, CancellationToken ct = default);

    // AI
    Task<AiUsageMonthlyRecord> GetAiUsageMonthlyAsync(Guid userId, string periodYm, CancellationToken ct = default);
    Task<int> ReserveAiQuotaAsync(Guid userId, string periodYm, int limit, CancellationToken ct = default);
    Task ReleaseAiQuotaAsync(Guid userId, string periodYm, CancellationToken ct = default);
    Task RecordAiUsageTokensAsync(Guid userId, string periodYm, long inputTokens, long outputTokens, long costMicroUsd, CancellationToken ct = default);
    Task<AiVerdict?> GetCachedAiVerdictAsync(Guid userId, string fingerprint, DateTimeOffset now, CancellationToken ct = default);
    Task PutCachedAiVerdictAsync(Guid userId, string fingerprint, AiVerdict verdict, DateTimeOffset expiresAt, CancellationToken ct = default);

    // Packs
    Task<IReadOnlyList<PackRecord>> ListPacksAsync(string? query, string? tag, Guid? viewerUserId, CancellationToken ct = default);
    Task<PackRecord?> GetPackBySlugAsync(string slug, Guid? viewerUserId, bool incrementDownloads, CancellationToken ct = default);
    Task<(PackRecord Pack, bool Created)> UpsertPackAsync(
        Guid ownerUserId,
        string slug,
        string name,
        string description,
        string version,
        string visibility,
        IReadOnlyList<string> tags,
        string specYaml,
        CapabilityManifest capabilities,
        string sha256,
        DateTimeOffset now,
        CancellationToken ct = default);
    Task DeletePackAsync(string slug, Guid requesterUserId, CancellationToken ct = default);

    // Maintenance
    Task<(long ChallengesDeleted, long CacheDeleted)> PurgeExpiredChallengesAndCacheAsync(DateTimeOffset now, CancellationToken ct = default);
    Task<long> PurgeOldStripeEventsAsync(DateTimeOffset now, CancellationToken ct = default);
}

public interface IStripeTransaction
{
    Task<Guid?> FindUserIdByCustomerAsync(string customerId, CancellationToken ct = default);
    Task<Guid?> FindUserIdBySubscriptionAsync(string subscriptionId, CancellationToken ct = default);
    Task LinkCustomerToUserAsync(Guid userId, string customerId, CancellationToken ct = default);
    Task ActivateCheckoutSubscriptionAsync(Guid userId, string? subscriptionId, string planTier, string? priceId, DateTimeOffset now, CancellationToken ct = default);
    Task UpsertSubscriptionAsync(SubscriptionRecord subscription, CancellationToken ct = default);
    Task MarkInvoicePaidAsync(Guid userId, string? subscriptionId, DateTimeOffset? periodStart, DateTimeOffset? periodEnd, DateTimeOffset now, CancellationToken ct = default);
    Task MarkPaymentFailedAsync(Guid userId, string? subscriptionId, DateTimeOffset now, CancellationToken ct = default);
    Task MarkSubscriptionCanceledAsync(Guid userId, string? subscriptionId, DateTimeOffset? periodEnd, DateTimeOffset now, CancellationToken ct = default);
}
