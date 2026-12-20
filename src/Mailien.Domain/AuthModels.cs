namespace Mailien.Domain;

public enum StoreErrorKind
{
    NotFound,
    AccountDeleted,
    ChallengeConsumed,
    ChallengeExpired,
    ChallengeAttemptsExceeded,
    InvalidChallengeSecret,
    TokenReused,
    TokenExpired,
    QuotaExceeded,
    PackSlugConflict,
    Forbidden
}

public sealed class StoreException : Exception
{
    public StoreErrorKind Kind { get; }

    public StoreException(StoreErrorKind kind, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
    }
}

public sealed record UserRecord(
    Guid Id,
    string Email,
    string? StripeCustomerId,
    DateTimeOffset CreatedAt,
    DateTimeOffset? DeletedAt);

public sealed record AuthChallengeRecord(
    Guid Id,
    string Email,
    byte[] CodeHash,
    byte[] TokenHash,
    short Attempts,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? ConsumedAt,
    DateTimeOffset CreatedAt);

public sealed record RefreshTokenRecord(
    Guid Id,
    Guid UserId,
    Guid FamilyId,
    Guid DeviceId,
    string DeviceName,
    byte[] TokenHash,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? RevokedAt,
    Guid? ReplacedBy,
    DateTimeOffset LastUsedAt,
    DateTimeOffset CreatedAt);
