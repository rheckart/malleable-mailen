using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mailien.Domain;

namespace Mailien.Crypto;

sealed record SyncSnapshotWireDto(
    [property: JsonPropertyName("seq")] long Seq,
    [property: JsonPropertyName("schema_version")] short SchemaVersion,
    [property: JsonPropertyName("key_version")] short KeyVersion,
    [property: JsonPropertyName("alg")] string Alg,
    [property: JsonPropertyName("nonce_b64")] string NonceB64,
    [property: JsonPropertyName("ciphertext_b64")] string CiphertextB64,
    [property: JsonPropertyName("updated_at")] long UpdatedAt);

sealed record SyncDeltaWireDto(
    [property: JsonPropertyName("seq")] long Seq,
    [property: JsonPropertyName("device_id")] string DeviceId,
    [property: JsonPropertyName("schema_version")] short SchemaVersion,
    [property: JsonPropertyName("key_version")] short KeyVersion,
    [property: JsonPropertyName("alg")] string Alg,
    [property: JsonPropertyName("nonce_b64")] string NonceB64,
    [property: JsonPropertyName("ciphertext_b64")] string CiphertextB64,
    [property: JsonPropertyName("created_at")] long CreatedAt);

sealed record GetSyncWireResponse(
    [property: JsonPropertyName("latest_seq")] long LatestSeq,
    [property: JsonPropertyName("key_version")] short KeyVersion,
    [property: JsonPropertyName("kdf_salt_b64")] string KdfSaltB64,
    [property: JsonPropertyName("snapshot")] SyncSnapshotWireDto? Snapshot,
    [property: JsonPropertyName("deltas")] IReadOnlyList<SyncDeltaWireDto> Deltas);

sealed record PushSyncWireRequest(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("base_seq")] long BaseSeq,
    [property: JsonPropertyName("schema_version")] short SchemaVersion,
    [property: JsonPropertyName("key_version")] short KeyVersion,
    [property: JsonPropertyName("kdf_salt_b64")] string KdfSaltB64,
    [property: JsonPropertyName("alg")] string Alg,
    [property: JsonPropertyName("nonce_b64")] string NonceB64,
    [property: JsonPropertyName("ciphertext_b64")] string CiphertextB64,
    [property: JsonPropertyName("device_id")] string DeviceId);

sealed record PushSyncWireResponse(
    [property: JsonPropertyName("new_seq")] long NewSeq,
    [property: JsonPropertyName("needs_compaction")] bool NeedsCompaction);

sealed record SyncConflictWireResponse(
    [property: JsonPropertyName("latest_seq")] long LatestSeq,
    [property: JsonPropertyName("key_version")] short KeyVersion,
    [property: JsonPropertyName("kdf_salt_b64")] string KdfSaltB64,
    [property: JsonPropertyName("snapshot")] SyncSnapshotWireDto? Snapshot,
    [property: JsonPropertyName("deltas")] IReadOnlyList<SyncDeltaWireDto> Deltas);

sealed class FlexibleUnixOrIsoDateTimeOffsetConverter : JsonConverter<DateTimeOffset>
{
    const long MillisecondThreshold = 100_000_000_000L;
    static readonly long MinUnixMs = DateTimeOffset.MinValue.ToUnixTimeMilliseconds();
    static readonly long MaxUnixMs = DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();
    static readonly long MinUnixSec = DateTimeOffset.MinValue.ToUnixTimeSeconds();
    static readonly long MaxUnixSec = DateTimeOffset.MaxValue.ToUnixTimeSeconds();

    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Number)
        {
            long raw = reader.TryGetInt64(out long i64)
                ? i64
                : Convert.ToInt64(Math.Truncate(reader.GetDouble()));
            return FromUnixFlexible(raw);
        }

        if (reader.TokenType == JsonTokenType.String)
        {
            string? s = reader.GetString();
            if (string.IsNullOrWhiteSpace(s))
                return DateTimeOffset.UnixEpoch;
            if (DateTimeOffset.TryParse(
                s,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind | DateTimeStyles.AssumeUniversal,
                out var parsed))
            {
                return parsed;
            }
            return long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out long num)
                ? FromUnixFlexible(num)
                : throw new JsonException($"Invalid DateTimeOffset string value: '{s}'.");
        }

        return reader.TokenType == JsonTokenType.Null
            ? DateTimeOffset.UnixEpoch
            : throw new JsonException($"Unexpected token {reader.TokenType} when parsing DateTimeOffset.");
    }

    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value);

    static DateTimeOffset FromUnixFlexible(long raw) =>
        raw == 0
            ? DateTimeOffset.UnixEpoch
            : raw is >= MillisecondThreshold or <= -MillisecondThreshold
                ? DateTimeOffset.FromUnixTimeMilliseconds(Math.Clamp(raw, MinUnixMs, MaxUnixMs))
                : DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(raw, MinUnixSec, MaxUnixSec));
}

[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    Converters = [typeof(FlexibleUnixOrIsoDateTimeOffsetConverter)])]
[JsonSerializable(typeof(SyncableStateSnapshot))]
[JsonSerializable(typeof(GetSyncWireResponse))]
[JsonSerializable(typeof(PushSyncWireRequest))]
[JsonSerializable(typeof(PushSyncWireResponse))]
[JsonSerializable(typeof(SyncConflictWireResponse))]
sealed partial class CryptoJsonContext : JsonSerializerContext
{
}
