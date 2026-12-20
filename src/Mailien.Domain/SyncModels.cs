namespace Mailien.Domain;

public sealed record SyncSnapshotRecord(
    Guid UserId,
    long Seq,
    short SchemaVersion,
    short KeyVersion,
    byte[] KdfSalt,
    string Alg,
    byte[] Nonce,
    byte[] Ciphertext,
    int SizeBytes,
    DateTimeOffset UpdatedAt);

public sealed record SyncDeltaRecord(
    long Seq,
    Guid UserId,
    Guid DeviceId,
    short SchemaVersion,
    short KeyVersion,
    string Alg,
    byte[] Nonce,
    byte[] Ciphertext,
    int SizeBytes,
    DateTimeOffset CreatedAt);

public sealed record SyncStateRecord(
    long LatestSeq,
    short KeyVersion,
    byte[] KdfSalt,
    SyncSnapshotRecord? Snapshot,
    IReadOnlyList<SyncDeltaRecord> Deltas);

public sealed record SyncMetaRecord(
    long LatestSeq,
    short KeyVersion,
    int SnapshotBytes);

public sealed record SyncPushInput(
    Guid UserId,
    Guid DeviceId,
    string Kind,
    long BaseSeq,
    short SchemaVersion,
    short KeyVersion,
    byte[] KdfSalt,
    string Alg,
    byte[] Nonce,
    byte[] Ciphertext);

public sealed record SyncPushResult(
    bool Conflict,
    long NewSeq,
    bool NeedsCompaction,
    long LatestSeq,
    short KeyVersion,
    byte[] KdfSalt,
    SyncSnapshotRecord? MissedSnapshot,
    IReadOnlyList<SyncDeltaRecord> MissedDeltas);
