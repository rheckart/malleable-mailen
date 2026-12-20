using System.Text.Json.Serialization;
using Mailien.Domain;

namespace Mailien.Crypto;

internal sealed record SyncSnapshotWireDto(
    [property: JsonPropertyName("seq")] long Seq,
    [property: JsonPropertyName("schema_version")] short SchemaVersion,
    [property: JsonPropertyName("key_version")] short KeyVersion,
    [property: JsonPropertyName("alg")] string Alg,
    [property: JsonPropertyName("nonce_b64")] string NonceB64,
    [property: JsonPropertyName("ciphertext_b64")] string CiphertextB64,
    [property: JsonPropertyName("updated_at")] long UpdatedAt);

internal sealed record SyncDeltaWireDto(
    [property: JsonPropertyName("seq")] long Seq,
    [property: JsonPropertyName("device_id")] string DeviceId,
    [property: JsonPropertyName("schema_version")] short SchemaVersion,
    [property: JsonPropertyName("key_version")] short KeyVersion,
    [property: JsonPropertyName("alg")] string Alg,
    [property: JsonPropertyName("nonce_b64")] string NonceB64,
    [property: JsonPropertyName("ciphertext_b64")] string CiphertextB64,
    [property: JsonPropertyName("created_at")] long CreatedAt);

internal sealed record GetSyncWireResponse(
    [property: JsonPropertyName("latest_seq")] long LatestSeq,
    [property: JsonPropertyName("key_version")] short KeyVersion,
    [property: JsonPropertyName("kdf_salt_b64")] string KdfSaltB64,
    [property: JsonPropertyName("snapshot")] SyncSnapshotWireDto? Snapshot,
    [property: JsonPropertyName("deltas")] IReadOnlyList<SyncDeltaWireDto> Deltas);

internal sealed record PushSyncWireRequest(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("base_seq")] long BaseSeq,
    [property: JsonPropertyName("schema_version")] short SchemaVersion,
    [property: JsonPropertyName("key_version")] short KeyVersion,
    [property: JsonPropertyName("kdf_salt_b64")] string KdfSaltB64,
    [property: JsonPropertyName("alg")] string Alg,
    [property: JsonPropertyName("nonce_b64")] string NonceB64,
    [property: JsonPropertyName("ciphertext_b64")] string CiphertextB64,
    [property: JsonPropertyName("device_id")] string DeviceId);

internal sealed record PushSyncWireResponse(
    [property: JsonPropertyName("new_seq")] long NewSeq,
    [property: JsonPropertyName("needs_compaction")] bool NeedsCompaction);

internal sealed record SyncConflictWireResponse(
    [property: JsonPropertyName("latest_seq")] long LatestSeq,
    [property: JsonPropertyName("key_version")] short KeyVersion,
    [property: JsonPropertyName("kdf_salt_b64")] string KdfSaltB64,
    [property: JsonPropertyName("snapshot")] SyncSnapshotWireDto? Snapshot,
    [property: JsonPropertyName("deltas")] IReadOnlyList<SyncDeltaWireDto> Deltas);

[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(SyncableStateSnapshot))]
[JsonSerializable(typeof(GetSyncWireResponse))]
[JsonSerializable(typeof(PushSyncWireRequest))]
[JsonSerializable(typeof(PushSyncWireResponse))]
[JsonSerializable(typeof(SyncConflictWireResponse))]
internal sealed partial class CryptoJsonContext : JsonSerializerContext
{
}
