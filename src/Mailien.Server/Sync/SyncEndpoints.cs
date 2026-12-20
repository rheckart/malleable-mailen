using System.Text.Json.Serialization;
using Mailien.Domain;
using Mailien.Server.Config;
using Mailien.Server.Http;
using Mailien.Server.Store;

namespace Mailien.Server.Sync;

public sealed class SyncEndpoints
{
    public const string RequiredSyncAlg = "xchacha20-poly1305";
    public const int RequiredNonceLen = 24;
    public const int RequiredKdfSaltLen = 16;
    public const int MaxDeltaCipherBytes = 256 * 1024;
    public const int MaxSnapshotCipherBytes = 2 * 1024 * 1024;
    public const int MaxSyncHttpBodyBytes = 4 * 1024 * 1024;
    public const int CompactionThreshold = 50;

    private readonly ICloudStore _store;
    private readonly ServerConfig _config;
    private readonly TimeProvider _timeProvider;

    public SyncEndpoints(ICloudStore store, ServerConfig config, TimeProvider timeProvider)
    {
        _store = store;
        _config = config;
        _timeProvider = timeProvider;
    }

    public async Task HandleGetSyncAsync(HttpContext ctx)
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
            (_, sub) = await _store.GetUserAndSubscriptionAsync(userId.Value, ctx.RequestAborted);
        }
        catch (StoreException)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "unauthorized", "Account not active.");
            return;
        }

        var now = _timeProvider.GetUtcNow();
        if (_config.SelfHosted)
            sub = EntitlementEvaluator.SelfHostedSubscription(userId.Value);

        if (!EntitlementEvaluator.CanReadSync(sub, now))
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status402PaymentRequired, "subscription_inactive",
                "Active Mailien Pro subscription required to read cloud sync.");
            return;
        }

        long sinceSeq = 0;
        var rawSince = ctx.Request.Query["since_seq"].ToString().Trim();
        if (!string.IsNullOrEmpty(rawSince))
        {
            if (!long.TryParse(rawSince, out sinceSeq) || sinceSeq < 0)
            {
                await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "invalid_request",
                    "since_seq must be a non-negative integer.");
                return;
            }
        }

        bool includeSnapshot = false;
        var rawInc = ctx.Request.Query["include_snapshot"].ToString().Trim();
        if (!string.IsNullOrEmpty(rawInc))
        {
            if (!bool.TryParse(rawInc, out includeSnapshot))
            {
                await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "invalid_request",
                    "include_snapshot must be a boolean.");
                return;
            }
        }

        var state = await _store.GetSyncStateAsync(userId.Value, sinceSeq, includeSnapshot, ctx.RequestAborted);
        await HttpJsonHelper.WriteJsonAsync(ctx, StatusCodes.Status200OK, new GetSyncResponse(
            state.LatestSeq,
            state.KeyVersion,
            EncodeB64(state.KdfSalt),
            ToSnapshotDto(state.Snapshot),
            state.Deltas.Select(ToDeltaDto).ToList()));
    }

    public async Task HandlePostSyncAsync(HttpContext ctx)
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
            (_, sub) = await _store.GetUserAndSubscriptionAsync(userId.Value, ctx.RequestAborted);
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
                "Active Mailien Pro subscription required to push cloud sync updates.");
            return;
        }

        var (ok, tooLarge, req) = await HttpJsonHelper.ReadJsonLimitedAsync<PushSyncRequest>(ctx.Request, MaxSyncHttpBodyBytes, ctx.RequestAborted);
        if (tooLarge)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status413PayloadTooLarge, "payload_too_large", "Sync payload exceeds maximum size.");
            return;
        }
        if (!ok || req is null)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "invalid_request", "Invalid JSON payload.");
            return;
        }

        var kind = string.IsNullOrWhiteSpace(req.Kind) ? "delta" : req.Kind.Trim().ToLowerInvariant();
        if (kind is not ("delta" or "snapshot"))
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "invalid_request", "kind must be 'delta' or 'snapshot'.");
            return;
        }
        if (req.BaseSeq < 0 || req.SchemaVersion < 1 || req.KeyVersion < 1)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "invalid_request",
                "Invalid base_seq, schema_version, or key_version.");
            return;
        }
        if (!string.Equals(req.Alg?.Trim(), RequiredSyncAlg, StringComparison.Ordinal))
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "invalid_alg",
                "alg must be 'xchacha20-poly1305'.");
            return;
        }

        if (!TryDecodeB64(req.NonceB64, out var nonce) || nonce.Length != RequiredNonceLen)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "invalid_nonce",
                "nonce_b64 must decode to exactly 24 bytes.");
            return;
        }
        if (!TryDecodeB64(req.CiphertextB64, out var ciphertext) || ciphertext.Length == 0)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "invalid_ciphertext",
                "ciphertext_b64 must be non-empty base64.");
            return;
        }
        if (kind == "delta" && ciphertext.Length > MaxDeltaCipherBytes)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status413PayloadTooLarge, "payload_too_large",
                "Encrypted delta exceeds 256 KB limit.");
            return;
        }
        if (kind == "snapshot" && ciphertext.Length > MaxSnapshotCipherBytes)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status413PayloadTooLarge, "payload_too_large",
                "Encrypted snapshot exceeds 2 MB limit.");
            return;
        }

        byte[] kdfSalt = [];
        if (!string.IsNullOrWhiteSpace(req.KdfSaltB64))
        {
            if (!TryDecodeB64(req.KdfSaltB64, out kdfSalt))
            {
                await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "invalid_kdf_salt",
                    "kdf_salt_b64 must be valid base64.");
                return;
            }
        }
        if (kind == "snapshot" && kdfSalt.Length != RequiredKdfSaltLen)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "invalid_kdf_salt",
                "kdf_salt_b64 must decode to 16 bytes for snapshots.");
            return;
        }

        Guid deviceId = Guid.Empty;
        var devRaw = string.IsNullOrWhiteSpace(req.DeviceId)
            ? ctx.Request.Headers["X-Device-Id"].ToString().Trim()
            : req.DeviceId.Trim();
        if (!string.IsNullOrEmpty(devRaw) && !Guid.TryParse(devRaw, out deviceId))
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "invalid_request", "Invalid device_id UUID.");
            return;
        }

        var result = await _store.PushSyncAsync(new SyncPushInput(
            userId.Value, deviceId, kind, req.BaseSeq, req.SchemaVersion, req.KeyVersion,
            kdfSalt, RequiredSyncAlg, nonce, ciphertext), CompactionThreshold, ctx.RequestAborted);

        if (result.Conflict)
        {
            await HttpJsonHelper.WriteJsonAsync(ctx, StatusCodes.Status409Conflict, new SyncConflictResponse(
                new ApiErrorBody("sync_conflict", "Sync state is behind the server; merge missed updates and retry."),
                result.LatestSeq,
                result.KeyVersion,
                EncodeB64(result.KdfSalt),
                ToSnapshotDto(result.MissedSnapshot),
                result.MissedDeltas.Select(ToDeltaDto).ToList()));
            return;
        }

        await HttpJsonHelper.WriteJsonAsync(ctx, StatusCodes.Status200OK, new PushSyncResponse(
            result.NewSeq,
            result.NeedsCompaction));
    }

    public async Task HandleDeleteSyncAsync(HttpContext ctx)
    {
        var userId = HttpJsonHelper.GetUserId(ctx);
        if (userId is null)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "unauthorized", "Authentication required.");
            return;
        }

        await _store.DeleteSyncVaultAsync(userId.Value, ctx.RequestAborted);
        ctx.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    private static SyncSnapshotDto? ToSnapshotDto(SyncSnapshotRecord? snap) =>
        snap is null ? null : new SyncSnapshotDto(
            snap.Seq, snap.SchemaVersion, snap.KeyVersion, snap.Alg,
            Convert.ToBase64String(snap.Nonce), Convert.ToBase64String(snap.Ciphertext),
            snap.UpdatedAt.ToUnixTimeMilliseconds());

    private static SyncDeltaDto ToDeltaDto(SyncDeltaRecord d) => new(
        d.Seq, d.DeviceId.ToString(), d.SchemaVersion, d.KeyVersion, d.Alg,
        Convert.ToBase64String(d.Nonce), Convert.ToBase64String(d.Ciphertext),
        d.CreatedAt.ToUnixTimeMilliseconds());

    private static string EncodeB64(byte[] bytes) =>
        bytes.Length == 0 ? string.Empty : Convert.ToBase64String(bytes);

    private static bool TryDecodeB64(string? raw, out byte[] bytes)
    {
        bytes = [];
        var trimmed = (raw ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed))
            return false;

        try
        {
            bytes = Convert.FromBase64String(trimmed);
            return true;
        }
        catch (FormatException)
        {
            var mod = trimmed.Length % 4;
            if (mod == 2) trimmed += "==";
            else if (mod == 3) trimmed += "=";
            else return false;
            try
            {
                bytes = Convert.FromBase64String(trimmed);
                return true;
            }
            catch (FormatException)
            {
                return false;
            }
        }
    }

    private sealed record SyncSnapshotDto(
        long Seq,
        [property: JsonPropertyName("schema_version")] short SchemaVersion,
        [property: JsonPropertyName("key_version")] short KeyVersion,
        string Alg,
        [property: JsonPropertyName("nonce_b64")] string NonceB64,
        [property: JsonPropertyName("ciphertext_b64")] string CiphertextB64,
        [property: JsonPropertyName("updated_at")] long UpdatedAt);

    private sealed record SyncDeltaDto(
        long Seq,
        [property: JsonPropertyName("device_id")] string DeviceId,
        [property: JsonPropertyName("schema_version")] short SchemaVersion,
        [property: JsonPropertyName("key_version")] short KeyVersion,
        string Alg,
        [property: JsonPropertyName("nonce_b64")] string NonceB64,
        [property: JsonPropertyName("ciphertext_b64")] string CiphertextB64,
        [property: JsonPropertyName("created_at")] long CreatedAt);

    private sealed record GetSyncResponse(
        [property: JsonPropertyName("latest_seq")] long LatestSeq,
        [property: JsonPropertyName("key_version")] short KeyVersion,
        [property: JsonPropertyName("kdf_salt_b64")] string KdfSaltB64,
        SyncSnapshotDto? Snapshot,
        IReadOnlyList<SyncDeltaDto> Deltas);

    private sealed record PushSyncRequest(
        string? Kind,
        [property: JsonPropertyName("base_seq")] long BaseSeq,
        [property: JsonPropertyName("schema_version")] short SchemaVersion,
        [property: JsonPropertyName("key_version")] short KeyVersion,
        [property: JsonPropertyName("kdf_salt_b64")] string? KdfSaltB64,
        string? Alg,
        [property: JsonPropertyName("nonce_b64")] string? NonceB64,
        [property: JsonPropertyName("ciphertext_b64")] string? CiphertextB64,
        [property: JsonPropertyName("device_id")] string? DeviceId);

    private sealed record PushSyncResponse(
        [property: JsonPropertyName("new_seq")] long NewSeq,
        [property: JsonPropertyName("needs_compaction")] bool NeedsCompaction);

    private sealed record SyncConflictResponse(
        ApiErrorBody Error,
        [property: JsonPropertyName("latest_seq")] long LatestSeq,
        [property: JsonPropertyName("key_version")] short KeyVersion,
        [property: JsonPropertyName("kdf_salt_b64")] string KdfSaltB64,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SyncSnapshotDto? Snapshot,
        IReadOnlyList<SyncDeltaDto> Deltas);
}
