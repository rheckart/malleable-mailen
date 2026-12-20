using System.Security.Cryptography;
using Mailien.Domain;

namespace Mailien.Server.Store;

public sealed class InMemoryCloudStore : ICloudStore
{
    private readonly Lock _lock = new();
    private readonly Dictionary<Guid, UserRecord> _users = [];
    private readonly Dictionary<string, Guid> _usersByEmail = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Guid, AuthChallengeRecord> _challenges = [];
    private readonly Dictionary<Guid, RefreshTokenRecord> _refreshTokens = [];
    private readonly Dictionary<string, Guid> _refreshByHashHex = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, SubscriptionRecord> _subscriptions = [];
    private readonly HashSet<string> _stripeEvents = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, SyncSnapshotRecord> _syncSnapshots = [];
    private readonly List<SyncDeltaRecord> _syncDeltas = [];
    private long _nextSeq;
    private readonly Dictionary<(Guid UserId, string PeriodYm), AiUsageMonthlyRecord> _aiUsage = [];
    private readonly Dictionary<(Guid UserId, string Fingerprint), (AiVerdict Verdict, DateTimeOffset ExpiresAt)> _verdictCache = [];
    private readonly Dictionary<string, PackRecord> _packsBySlug = new(StringComparer.Ordinal);

    public Task PingAsync(CancellationToken ct = default) => Task.CompletedTask;
    public Task MigrateAsync(CancellationToken ct = default) => Task.CompletedTask;

    public Task<AuthChallengeRecord> CreateAuthChallengeAsync(
        string email,
        byte[] codeHash,
        byte[] tokenHash,
        DateTimeOffset expiresAt,
        CancellationToken ct = default)
    {
        lock (_lock)
        {
            var ch = new AuthChallengeRecord(
                Id: Guid.NewGuid(),
                Email: email.Trim().ToLowerInvariant(),
                CodeHash: (byte[])codeHash.Clone(),
                TokenHash: (byte[])tokenHash.Clone(),
                Attempts: 0,
                ExpiresAt: expiresAt,
                ConsumedAt: null,
                CreatedAt: DateTimeOffset.UtcNow);
            _challenges[ch.Id] = ch;
            return Task.FromResult(ch);
        }
    }

    public Task<(UserRecord User, SubscriptionRecord Subscription, RefreshTokenRecord RefreshToken)> VerifyAuthChallengeAsync(
        Guid? challengeId,
        byte[]? codeHash,
        byte[]? tokenHash,
        int maxAttempts,
        Guid deviceId,
        string deviceName,
        byte[] refreshTokenHash,
        DateTimeOffset refreshExpiresAt,
        DateTimeOffset now,
        CancellationToken ct = default)
    {
        lock (_lock)
        {
            AuthChallengeRecord? ch = null;
            if (challengeId is { } cid)
            {
                _challenges.TryGetValue(cid, out ch);
            }
            else if (tokenHash is { Length: > 0 })
            {
                ch = _challenges.Values.FirstOrDefault(c => CryptographicOperations.FixedTimeEquals(c.TokenHash, tokenHash));
            }

            if (ch is null)
                throw new StoreException(StoreErrorKind.NotFound, "Challenge not found.");
            if (ch.ConsumedAt is not null)
                throw new StoreException(StoreErrorKind.ChallengeConsumed, "Challenge already consumed.");
            if (now > ch.ExpiresAt)
                throw new StoreException(StoreErrorKind.ChallengeExpired, "Challenge expired.");
            if (ch.Attempts >= maxAttempts)
                throw new StoreException(StoreErrorKind.ChallengeAttemptsExceeded, "Max attempts exceeded.");

            bool matched = false;
            if (codeHash is { Length: > 0 })
                matched = CryptographicOperations.FixedTimeEquals(codeHash, ch.CodeHash);
            else if (tokenHash is { Length: > 0 })
                matched = CryptographicOperations.FixedTimeEquals(tokenHash, ch.TokenHash);

            if (!matched)
            {
                _challenges[ch.Id] = ch with { Attempts = (short)(ch.Attempts + 1) };
                throw new StoreException(StoreErrorKind.InvalidChallengeSecret, "Invalid verification code or token.");
            }

            _challenges[ch.Id] = ch with { ConsumedAt = now };

            if (!_usersByEmail.TryGetValue(ch.Email, out var uid))
            {
                uid = Guid.NewGuid();
                var created = new UserRecord(uid, ch.Email, null, now, null);
                _users[uid] = created;
                _usersByEmail[ch.Email] = uid;
            }

            var user = _users[uid];
            if (user.DeletedAt is not null)
                throw new StoreException(StoreErrorKind.AccountDeleted, "Account is deleted.");

            var sub = GetOrDefaultSubLocked(uid);
            var rt = new RefreshTokenRecord(
                Id: Guid.NewGuid(),
                UserId: uid,
                FamilyId: Guid.NewGuid(),
                DeviceId: deviceId,
                DeviceName: deviceName,
                TokenHash: (byte[])refreshTokenHash.Clone(),
                ExpiresAt: refreshExpiresAt,
                RevokedAt: null,
                ReplacedBy: null,
                LastUsedAt: now,
                CreatedAt: now);
            _refreshTokens[rt.Id] = rt;
            _refreshByHashHex[Convert.ToHexStringLower(rt.TokenHash)] = rt.Id;

            return Task.FromResult((user, sub, rt));
        }
    }

    public Task<(UserRecord User, SubscriptionRecord Subscription, RefreshTokenRecord RefreshToken)> RotateRefreshTokenAsync(
        byte[] oldTokenHash,
        Guid? deviceId,
        byte[] newTokenHash,
        DateTimeOffset newExpiresAt,
        DateTimeOffset now,
        CancellationToken ct = default)
    {
        lock (_lock)
        {
            var oldHex = Convert.ToHexStringLower(oldTokenHash);
            if (!_refreshByHashHex.TryGetValue(oldHex, out var oldId) || !_refreshTokens.TryGetValue(oldId, out var oldRt))
                throw new StoreException(StoreErrorKind.NotFound, "Refresh token not found.");

            if (oldRt.RevokedAt is not null || oldRt.ReplacedBy is not null)
            {
                // Reuse detected: revoke entire family
                foreach (var key in _refreshTokens.Keys.ToList())
                {
                    var item = _refreshTokens[key];
                    if (item.FamilyId == oldRt.FamilyId && item.RevokedAt is null)
                        _refreshTokens[key] = item with { RevokedAt = now };
                }
                throw new StoreException(StoreErrorKind.TokenReused, "Refresh token reuse detected.");
            }

            if (now > oldRt.ExpiresAt)
                throw new StoreException(StoreErrorKind.TokenExpired, "Refresh token expired.");

            if (deviceId is { } did && did != Guid.Empty && oldRt.DeviceId != did)
                throw new StoreException(StoreErrorKind.NotFound, "Device mismatch.");

            if (!_users.TryGetValue(oldRt.UserId, out var user))
                throw new StoreException(StoreErrorKind.NotFound, "User not found.");
            if (user.DeletedAt is not null)
                throw new StoreException(StoreErrorKind.AccountDeleted, "Account deleted.");

            var sub = GetOrDefaultSubLocked(user.Id);
            var newRt = new RefreshTokenRecord(
                Id: Guid.NewGuid(),
                UserId: oldRt.UserId,
                FamilyId: oldRt.FamilyId,
                DeviceId: oldRt.DeviceId,
                DeviceName: oldRt.DeviceName,
                TokenHash: (byte[])newTokenHash.Clone(),
                ExpiresAt: newExpiresAt,
                RevokedAt: null,
                ReplacedBy: null,
                LastUsedAt: now,
                CreatedAt: now);
            _refreshTokens[newRt.Id] = newRt;
            _refreshByHashHex[Convert.ToHexStringLower(newRt.TokenHash)] = newRt.Id;
            _refreshTokens[oldRt.Id] = oldRt with { RevokedAt = now, ReplacedBy = newRt.Id, LastUsedAt = now };

            return Task.FromResult((user, sub, newRt));
        }
    }

    public Task RevokeRefreshTokenAsync(
        Guid userId,
        byte[]? tokenHash,
        bool allDevices,
        DateTimeOffset now,
        CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (allDevices)
            {
                foreach (var key in _refreshTokens.Keys.ToList())
                {
                    var rt = _refreshTokens[key];
                    if (rt.UserId == userId && rt.RevokedAt is null)
                        _refreshTokens[key] = rt with { RevokedAt = now };
                }
                return Task.CompletedTask;
            }

            if (tokenHash is { Length: > 0 })
            {
                var hex = Convert.ToHexStringLower(tokenHash);
                if (_refreshByHashHex.TryGetValue(hex, out var id) && _refreshTokens.TryGetValue(id, out var rt) &&
                    rt.UserId == userId && rt.RevokedAt is null)
                {
                    _refreshTokens[id] = rt with { RevokedAt = now };
                }
            }
            return Task.CompletedTask;
        }
    }

    public Task<(UserRecord User, SubscriptionRecord Subscription)> GetUserAndSubscriptionAsync(
        Guid userId,
        CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (!_users.TryGetValue(userId, out var user))
                throw new StoreException(StoreErrorKind.NotFound, "User not found.");
            if (user.DeletedAt is not null)
                throw new StoreException(StoreErrorKind.AccountDeleted, "Account deleted.");
            return Task.FromResult((user, GetOrDefaultSubLocked(userId)));
        }
    }

    public Task<string> SetUserStripeCustomerIdAsync(Guid userId, string customerId, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (!_users.TryGetValue(userId, out var user) || user.DeletedAt is not null)
                throw new StoreException(StoreErrorKind.NotFound, "User not found.");

            if (!string.IsNullOrEmpty(user.StripeCustomerId))
                return Task.FromResult(user.StripeCustomerId);

            _users[userId] = user with { StripeCustomerId = customerId };
            return Task.FromResult(customerId);
        }
    }

    public async Task<bool> ApplyStripeWebhookEventAsync(
        string eventId,
        string eventType,
        Func<IStripeTransaction, Task> action,
        CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (!_stripeEvents.Add(eventId))
                return true;
        }

        try
        {
            var tx = new InMemoryStripeTransaction(this);
            await action(tx);
            return false;
        }
        catch
        {
            lock (_lock)
            {
                _stripeEvents.Remove(eventId);
            }
            throw;
        }
    }

    public Task<SyncMetaRecord> GetSyncMetaAsync(Guid userId, CancellationToken ct = default)
    {
        lock (_lock)
        {
            _syncSnapshots.TryGetValue(userId, out var snap);
            var userDeltas = _syncDeltas.Where(d => d.UserId == userId).ToList();
            var maxDelta = userDeltas.Count > 0 ? userDeltas.Max(d => d.Seq) : 0;
            var latestSeq = Math.Max(snap?.Seq ?? 0, maxDelta);
            var keyVersion = snap?.KeyVersion ?? (userDeltas.Count > 0 ? userDeltas[^1].KeyVersion : (short)0);
            return Task.FromResult(new SyncMetaRecord(latestSeq, keyVersion, snap?.SizeBytes ?? 0));
        }
    }

    public Task<SyncStateRecord> GetSyncStateAsync(Guid userId, long sinceSeq, bool includeSnapshot, CancellationToken ct = default)
    {
        lock (_lock)
        {
            _syncSnapshots.TryGetValue(userId, out var snap);
            var userDeltas = _syncDeltas.Where(d => d.UserId == userId).OrderBy(d => d.Seq).ToList();
            var latestSeq = Math.Max(snap?.Seq ?? 0, userDeltas.Count > 0 ? userDeltas[^1].Seq : 0);

            var needSnap = snap is not null && (sinceSeq == 0 || includeSnapshot || snap.Seq > sinceSeq);
            var deltaFloor = needSnap ? Math.Max(sinceSeq, snap!.Seq) : sinceSeq;
            var deltas = userDeltas.Where(d => d.Seq > deltaFloor).ToList();
            var keyVersion = snap?.KeyVersion ?? (deltas.Count > 0 ? deltas[^1].KeyVersion : (short)0);
            var kdfSalt = snap?.KdfSalt ?? [];

            return Task.FromResult(new SyncStateRecord(latestSeq, keyVersion, kdfSalt, needSnap ? snap : null, deltas));
        }
    }

    public Task<SyncPushResult> PushSyncAsync(SyncPushInput input, int compactionThreshold, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (!_users.TryGetValue(input.UserId, out var user) || user.DeletedAt is not null)
                throw new StoreException(StoreErrorKind.NotFound, "User not found.");

            _syncSnapshots.TryGetValue(input.UserId, out var snap);
            var userDeltas = _syncDeltas.Where(d => d.UserId == input.UserId).OrderBy(d => d.Seq).ToList();
            var latestSeq = Math.Max(snap?.Seq ?? 0, userDeltas.Count > 0 ? userDeltas[^1].Seq : 0);

            if (input.BaseSeq != latestSeq)
            {
                var missed = userDeltas.Where(d => d.Seq > input.BaseSeq).ToList();
                var missedSnap = snap is not null && snap.Seq > input.BaseSeq ? snap : null;
                var kv = snap?.KeyVersion ?? (missed.Count > 0 ? missed[^1].KeyVersion : (short)0);
                return Task.FromResult(new SyncPushResult(
                    Conflict: true,
                    NewSeq: 0,
                    NeedsCompaction: false,
                    LatestSeq: latestSeq,
                    KeyVersion: kv,
                    KdfSalt: snap?.KdfSalt ?? [],
                    MissedSnapshot: missedSnap,
                    MissedDeltas: missed));
            }

            var newSeq = ++_nextSeq;
            if (input.Kind == "snapshot")
            {
                _syncSnapshots[input.UserId] = new SyncSnapshotRecord(
                    input.UserId, newSeq, input.SchemaVersion, input.KeyVersion,
                    (byte[])input.KdfSalt.Clone(), input.Alg, (byte[])input.Nonce.Clone(),
                    (byte[])input.Ciphertext.Clone(), input.Ciphertext.Length, DateTimeOffset.UtcNow);
                _syncDeltas.RemoveAll(d => d.UserId == input.UserId && d.Seq <= newSeq);
                return Task.FromResult(new SyncPushResult(false, newSeq, false, newSeq, input.KeyVersion, input.KdfSalt, null, []));
            }

            _syncDeltas.Add(new SyncDeltaRecord(
                newSeq, input.UserId, input.DeviceId, input.SchemaVersion, input.KeyVersion,
                input.Alg, (byte[])input.Nonce.Clone(), (byte[])input.Ciphertext.Clone(),
                input.Ciphertext.Length, DateTimeOffset.UtcNow));

            var deltaCount = _syncDeltas.Count(d => d.UserId == input.UserId);
            return Task.FromResult(new SyncPushResult(false, newSeq, deltaCount > compactionThreshold, newSeq, input.KeyVersion, snap?.KdfSalt ?? [], null, []));
        }
    }

    public Task DeleteSyncVaultAsync(Guid userId, CancellationToken ct = default)
    {
        lock (_lock)
        {
            _syncSnapshots.Remove(userId);
            _syncDeltas.RemoveAll(d => d.UserId == userId);
            return Task.CompletedTask;
        }
    }

    public Task<AiUsageMonthlyRecord> GetAiUsageMonthlyAsync(Guid userId, string periodYm, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (_aiUsage.TryGetValue((userId, periodYm), out var rec))
                return Task.FromResult(rec);
            return Task.FromResult(new AiUsageMonthlyRecord(userId, periodYm, 0, 0, 0, 0, DateTimeOffset.UtcNow));
        }
    }

    public Task<int> ReserveAiQuotaAsync(Guid userId, string periodYm, int limit, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var key = (userId, periodYm);
            if (!_aiUsage.TryGetValue(key, out var rec))
            {
                rec = new AiUsageMonthlyRecord(userId, periodYm, 0, 0, 0, 0, DateTimeOffset.UtcNow);
            }

            if (rec.RequestsCount >= limit)
                throw new StoreException(StoreErrorKind.QuotaExceeded, "Monthly AI quota exceeded.");

            var updated = rec with { RequestsCount = rec.RequestsCount + 1, UpdatedAt = DateTimeOffset.UtcNow };
            _aiUsage[key] = updated;
            return Task.FromResult(updated.RequestsCount);
        }
    }

    public Task ReleaseAiQuotaAsync(Guid userId, string periodYm, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var key = (userId, periodYm);
            if (_aiUsage.TryGetValue(key, out var rec))
            {
                _aiUsage[key] = rec with { RequestsCount = Math.Max(0, rec.RequestsCount - 1), UpdatedAt = DateTimeOffset.UtcNow };
            }
            return Task.CompletedTask;
        }
    }

    public Task RecordAiUsageTokensAsync(Guid userId, string periodYm, long inputTokens, long outputTokens, long costMicroUsd, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var key = (userId, periodYm);
            if (_aiUsage.TryGetValue(key, out var rec))
            {
                _aiUsage[key] = rec with
                {
                    InputTokens = rec.InputTokens + inputTokens,
                    OutputTokens = rec.OutputTokens + outputTokens,
                    EstimatedCostMicroUsd = rec.EstimatedCostMicroUsd + costMicroUsd,
                    UpdatedAt = DateTimeOffset.UtcNow
                };
            }
            return Task.CompletedTask;
        }
    }

    public Task<AiVerdict?> GetCachedAiVerdictAsync(Guid userId, string fingerprint, DateTimeOffset now, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (_verdictCache.TryGetValue((userId, fingerprint), out var entry) && entry.ExpiresAt > now)
                return Task.FromResult<AiVerdict?>(entry.Verdict);
            return Task.FromResult<AiVerdict?>(null);
        }
    }

    public Task PutCachedAiVerdictAsync(Guid userId, string fingerprint, AiVerdict verdict, DateTimeOffset expiresAt, CancellationToken ct = default)
    {
        lock (_lock)
        {
            _verdictCache[(userId, fingerprint)] = (verdict, expiresAt);
            return Task.CompletedTask;
        }
    }

    public Task<IReadOnlyList<PackRecord>> ListPacksAsync(string? query, string? tag, Guid? viewerUserId, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var items = _packsBySlug.Values.Where(p =>
                p.Visibility == "public" || (viewerUserId is { } vid && p.OwnerUserId == vid));

            if (!string.IsNullOrWhiteSpace(query))
            {
                var q = query.Trim();
                items = items.Where(p =>
                    p.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    p.Description.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    p.Slug.Contains(q, StringComparison.OrdinalIgnoreCase));
            }

            if (!string.IsNullOrWhiteSpace(tag))
            {
                var t = tag.Trim();
                items = items.Where(p => p.Tags.Any(x => string.Equals(x, t, StringComparison.OrdinalIgnoreCase)));
            }

            return Task.FromResult<IReadOnlyList<PackRecord>>(items.OrderByDescending(p => p.UpdatedAt).ToList());
        }
    }

    public Task<PackRecord?> GetPackBySlugAsync(string slug, Guid? viewerUserId, bool incrementDownloads, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (!_packsBySlug.TryGetValue(slug, out var pack))
                return Task.FromResult<PackRecord?>(null);

            if (pack.Visibility != "public" && pack.OwnerUserId != viewerUserId)
                return Task.FromResult<PackRecord?>(null);

            if (incrementDownloads)
            {
                pack = pack with { Downloads = pack.Downloads + 1 };
                _packsBySlug[slug] = pack;
            }
            return Task.FromResult<PackRecord?>(pack);
        }
    }

    public Task<(PackRecord Pack, bool Created)> UpsertPackAsync(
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
        CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (_packsBySlug.TryGetValue(slug, out var existing))
            {
                if (existing.OwnerUserId != ownerUserId)
                    throw new StoreException(StoreErrorKind.Forbidden, $"Pack slug '{slug}' is owned by another user.");

                var updated = existing with
                {
                    Name = name,
                    Description = description,
                    Version = version,
                    Visibility = visibility,
                    Tags = tags.ToList(),
                    SpecYaml = specYaml,
                    Capabilities = capabilities,
                    Sha256 = sha256,
                    UpdatedAt = now
                };
                _packsBySlug[slug] = updated;
                return Task.FromResult((updated, false));
            }

            var created = new PackRecord(
                Id: Guid.NewGuid(),
                Slug: slug,
                OwnerUserId: ownerUserId,
                Name: name,
                Description: description,
                Version: version,
                Visibility: visibility,
                Tags: tags.ToList(),
                SpecYaml: specYaml,
                Capabilities: capabilities,
                Sha256: sha256,
                Downloads: 0,
                CreatedAt: now,
                UpdatedAt: now);
            _packsBySlug[slug] = created;
            return Task.FromResult((created, true));
        }
    }

    public Task DeletePackAsync(string slug, Guid requesterUserId, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (!_packsBySlug.TryGetValue(slug, out var existing))
                throw new StoreException(StoreErrorKind.NotFound, "Pack not found.");
            if (existing.OwnerUserId != requesterUserId)
                throw new StoreException(StoreErrorKind.Forbidden, "Only the pack owner can delete this pack.");
            _packsBySlug.Remove(slug);
            return Task.CompletedTask;
        }
    }

    public Task<(long ChallengesDeleted, long CacheDeleted)> PurgeExpiredChallengesAndCacheAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var expiredCh = _challenges.Where(kv => kv.Value.ExpiresAt < now.AddDays(-1)).Select(kv => kv.Key).ToList();
            foreach (var k in expiredCh) _challenges.Remove(k);
            var expiredCache = _verdictCache.Where(kv => kv.Value.ExpiresAt < now).Select(kv => kv.Key).ToList();
            foreach (var k in expiredCache) _verdictCache.Remove(k);
            return Task.FromResult(((long)expiredCh.Count, (long)expiredCache.Count));
        }
    }

    public Task<long> PurgeOldStripeEventsAsync(DateTimeOffset now, CancellationToken ct = default) =>
        Task.FromResult(0L);

    private SubscriptionRecord GetOrDefaultSubLocked(Guid userId) =>
        _subscriptions.TryGetValue(userId, out var sub)
            ? sub
            : new SubscriptionRecord(userId, null, null, "free", "inactive", null, null, false, null, DateTimeOffset.MinValue);

    private sealed class InMemoryStripeTransaction : IStripeTransaction
    {
        private readonly InMemoryCloudStore _store;
        public InMemoryStripeTransaction(InMemoryCloudStore store) => _store = store;

        public Task<Guid?> FindUserIdByCustomerAsync(string customerId, CancellationToken ct = default)
        {
            lock (_store._lock)
            {
                var user = _store._users.Values.FirstOrDefault(u => u.DeletedAt is null && u.StripeCustomerId == customerId);
                return Task.FromResult(user?.Id);
            }
        }

        public Task<Guid?> FindUserIdBySubscriptionAsync(string subscriptionId, CancellationToken ct = default)
        {
            lock (_store._lock)
            {
                var sub = _store._subscriptions.Values.FirstOrDefault(s => s.StripeSubscriptionId == subscriptionId);
                return Task.FromResult(sub?.UserId);
            }
        }

        public Task LinkCustomerToUserAsync(Guid userId, string customerId, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(customerId)) return Task.CompletedTask;
            lock (_store._lock)
            {
                if (_store._users.TryGetValue(userId, out var user) && user.DeletedAt is null && string.IsNullOrEmpty(user.StripeCustomerId))
                    _store._users[userId] = user with { StripeCustomerId = customerId };
                return Task.CompletedTask;
            }
        }

        public Task ActivateCheckoutSubscriptionAsync(Guid userId, string? subscriptionId, string planTier, string? priceId, DateTimeOffset now, CancellationToken ct = default)
        {
            lock (_store._lock)
            {
                var existing = _store.GetOrDefaultSubLocked(userId);
                var tier = string.IsNullOrEmpty(existing.PlanTier) || existing.PlanTier == "free"
                    ? (string.IsNullOrEmpty(planTier) ? "pro_monthly" : planTier)
                    : existing.PlanTier;
                _store._subscriptions[userId] = existing with
                {
                    StripeSubscriptionId = string.IsNullOrEmpty(subscriptionId) ? existing.StripeSubscriptionId : subscriptionId,
                    StripePriceId = string.IsNullOrEmpty(priceId) ? existing.StripePriceId : priceId,
                    PlanTier = tier,
                    Status = "active",
                    GraceUntil = null,
                    UpdatedAt = now
                };
                return Task.CompletedTask;
            }
        }

        public Task UpsertSubscriptionAsync(SubscriptionRecord subscription, CancellationToken ct = default)
        {
            lock (_store._lock)
            {
                var existing = _store.GetOrDefaultSubLocked(subscription.UserId);
                DateTimeOffset? grace = subscription.Status switch
                {
                    "active" or "trialing" or "canceled" => null,
                    "past_due" => existing.GraceUntil ?? subscription.GraceUntil,
                    _ => subscription.GraceUntil
                };
                _store._subscriptions[subscription.UserId] = subscription with
                {
                    StripeSubscriptionId = subscription.StripeSubscriptionId ?? existing.StripeSubscriptionId,
                    StripePriceId = subscription.StripePriceId ?? existing.StripePriceId,
                    CurrentPeriodStart = subscription.CurrentPeriodStart ?? existing.CurrentPeriodStart,
                    CurrentPeriodEnd = subscription.CurrentPeriodEnd ?? existing.CurrentPeriodEnd,
                    GraceUntil = grace
                };
                return Task.CompletedTask;
            }
        }

        public Task MarkInvoicePaidAsync(Guid userId, string? subscriptionId, DateTimeOffset? periodStart, DateTimeOffset? periodEnd, DateTimeOffset now, CancellationToken ct = default)
        {
            lock (_store._lock)
            {
                var existing = _store.GetOrDefaultSubLocked(userId);
                _store._subscriptions[userId] = existing with
                {
                    StripeSubscriptionId = string.IsNullOrEmpty(subscriptionId) ? existing.StripeSubscriptionId : subscriptionId,
                    PlanTier = existing.PlanTier == "free" ? "pro_monthly" : existing.PlanTier,
                    Status = "active",
                    CurrentPeriodStart = periodStart ?? existing.CurrentPeriodStart,
                    CurrentPeriodEnd = periodEnd ?? existing.CurrentPeriodEnd,
                    GraceUntil = null,
                    UpdatedAt = now
                };
                return Task.CompletedTask;
            }
        }

        public Task MarkPaymentFailedAsync(Guid userId, string? subscriptionId, DateTimeOffset now, CancellationToken ct = default)
        {
            lock (_store._lock)
            {
                var existing = _store.GetOrDefaultSubLocked(userId);
                var baseTime = existing.CurrentPeriodEnd is { } pe && pe > now ? pe : now;
                _store._subscriptions[userId] = existing with
                {
                    StripeSubscriptionId = string.IsNullOrEmpty(subscriptionId) ? existing.StripeSubscriptionId : subscriptionId,
                    PlanTier = existing.PlanTier == "free" ? "pro_monthly" : existing.PlanTier,
                    Status = "past_due",
                    GraceUntil = baseTime.AddDays(7),
                    UpdatedAt = now
                };
                return Task.CompletedTask;
            }
        }

        public Task MarkSubscriptionCanceledAsync(Guid userId, string? subscriptionId, DateTimeOffset? periodEnd, DateTimeOffset now, CancellationToken ct = default)
        {
            lock (_store._lock)
            {
                var existing = _store.GetOrDefaultSubLocked(userId);
                _store._subscriptions[userId] = existing with
                {
                    StripeSubscriptionId = string.IsNullOrEmpty(subscriptionId) ? existing.StripeSubscriptionId : subscriptionId,
                    PlanTier = existing.PlanTier == "free" ? "pro_monthly" : existing.PlanTier,
                    Status = "canceled",
                    CurrentPeriodEnd = periodEnd ?? existing.CurrentPeriodEnd,
                    CancelAtPeriodEnd = false,
                    GraceUntil = null,
                    UpdatedAt = now
                };
                return Task.CompletedTask;
            }
        }
    }
}
