using System.Text;
using System.Text.Json;
using Mailien.Domain;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace Mailien.Server.Auth;

public sealed class Ed25519JwtService
{
    public static readonly TimeSpan AccessTokenTtl = TimeSpan.FromMinutes(15);

    private static readonly string HeaderB64 = Base64UrlEncode(Encoding.UTF8.GetBytes("""{"alg":"EdDSA","typ":"JWT"}"""));

    private readonly Ed25519PrivateKeyParameters _privateKey;
    private readonly Ed25519PublicKeyParameters _publicKey;
    private readonly string _issuer;
    private readonly TimeProvider _timeProvider;

    public Ed25519JwtService(Ed25519PrivateKeyParameters privateKey, string issuer, TimeProvider? timeProvider = null)
    {
        _privateKey = privateKey ?? throw new ArgumentNullException(nameof(privateKey));
        _publicKey = privateKey.GeneratePublicKey();
        _issuer = string.IsNullOrWhiteSpace(issuer) ? "mailien-cloud" : issuer.TrimEnd('/');
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public string SignAccessToken(UserRecord user, SubscriptionRecord sub, DateTimeOffset now)
    {
        var entitledUntil = sub.Status == "past_due" && sub.GraceUntil is { } g
            ? g.ToUnixTimeSeconds()
            : sub.CurrentPeriodEnd?.ToUnixTimeSeconds() ?? 0;

        var payload = new Dictionary<string, object>
        {
            ["iss"] = _issuer,
            ["sub"] = user.Id.ToString(),
            ["jti"] = Guid.NewGuid().ToString(),
            ["iat"] = now.ToUnixTimeSeconds(),
            ["exp"] = now.Add(AccessTokenTtl).ToUnixTimeSeconds(),
            ["plan"] = sub.PlanTier,
            ["status"] = sub.Status,
            ["entitled_until"] = entitledUntil
        };

        var payloadBytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        var payloadB64 = Base64UrlEncode(payloadBytes);
        var signingInput = $"{HeaderB64}.{payloadB64}";
        var signingBytes = Encoding.ASCII.GetBytes(signingInput);

        var signer = new Ed25519Signer();
        signer.Init(true, _privateKey);
        signer.BlockUpdate(signingBytes, 0, signingBytes.Length);
        var signature = signer.GenerateSignature();

        return $"{signingInput}.{Base64UrlEncode(signature)}";
    }

    public bool TryVerifyAccessToken(string token, out Guid userId)
    {
        userId = Guid.Empty;
        if (string.IsNullOrWhiteSpace(token))
            return false;

        var parts = token.Split('.');
        if (parts.Length != 3)
            return false;

        try
        {
            var headerJson = Encoding.UTF8.GetString(Base64UrlDecode(parts[0]));
            using (var headerDoc = JsonDocument.Parse(headerJson))
            {
                if (!headerDoc.RootElement.TryGetProperty("alg", out var algProp) ||
                    !string.Equals(algProp.GetString(), "EdDSA", StringComparison.Ordinal))
                {
                    return false;
                }
            }

            var signingBytes = Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}");
            var sigBytes = Base64UrlDecode(parts[2]);

            var verifier = new Ed25519Signer();
            verifier.Init(false, _publicKey);
            verifier.BlockUpdate(signingBytes, 0, signingBytes.Length);
            if (!verifier.VerifySignature(sigBytes))
                return false;

            var payloadJson = Encoding.UTF8.GetString(Base64UrlDecode(parts[1]));
            using var payloadDoc = JsonDocument.Parse(payloadJson);
            var root = payloadDoc.RootElement;

            var nowUnix = _timeProvider.GetUtcNow().ToUnixTimeSeconds();
            if (!root.TryGetProperty("exp", out var expProp) || expProp.ValueKind != JsonValueKind.Number)
                return false;
            if (expProp.GetInt64() < nowUnix)
                return false;

            if (root.TryGetProperty("nbf", out var nbfProp) && nbfProp.ValueKind == JsonValueKind.Number &&
                nbfProp.GetInt64() > nowUnix)
                return false;

            if (!root.TryGetProperty("sub", out var subProp) ||
                !Guid.TryParse(subProp.GetString(), out var parsed) ||
                parsed == Guid.Empty)
            {
                return false;
            }

            userId = parsed;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Base64UrlDecode(string raw)
    {
        var padded = raw.Replace('-', '+').Replace('_', '/');
        switch (padded.Length % 4)
        {
            case 2: padded += "=="; break;
            case 3: padded += "="; break;
            case 1: throw new FormatException("Invalid base64url length.");
        }
        return Convert.FromBase64String(padded);
    }
}
