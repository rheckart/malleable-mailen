using System.Text;
using System.Text.Json;
using Mailien.Domain;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace Mailien.Server.Auth;

public sealed class Ed25519JwtService(Ed25519PrivateKeyParameters privateKey, string issuer, TimeProvider? timeProvider = null)
{
    public static readonly TimeSpan AccessTokenTtl = TimeSpan.FromMinutes(15);

    static readonly string HeaderB64 = Base64UrlEncode(Encoding.UTF8.GetBytes(/*lang=json,strict*/ """{"alg":"EdDSA","typ":"JWT"}"""));

    readonly Ed25519PrivateKeyParameters privateKey = privateKey ?? throw new ArgumentNullException(nameof(privateKey));
    readonly Ed25519PublicKeyParameters publicKey = privateKey.GeneratePublicKey();
    readonly string issuer = string.IsNullOrWhiteSpace(issuer) ? "mailien-cloud" : issuer.TrimEnd('/');
    readonly TimeProvider timeProvider = timeProvider ?? TimeProvider.System;

    public string SignAccessToken(UserRecord user, SubscriptionRecord sub, DateTimeOffset now)
    {
        long entitledUntil = sub.Status == "past_due" && sub.GraceUntil is { } g
            ? g.ToUnixTimeSeconds()
            : sub.CurrentPeriodEnd?.ToUnixTimeSeconds() ?? 0;

        var payload = new Dictionary<string, object>
        {
            ["iss"] = this.issuer,
            ["sub"] = user.Id.ToString(),
            ["jti"] = Guid.NewGuid().ToString(),
            ["iat"] = now.ToUnixTimeSeconds(),
            ["exp"] = now.Add(AccessTokenTtl).ToUnixTimeSeconds(),
            ["plan"] = sub.PlanTier,
            ["status"] = sub.Status,
            ["entitled_until"] = entitledUntil
        };

        byte[] payloadBytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        string payloadB64 = Base64UrlEncode(payloadBytes);
        string signingInput = $"{HeaderB64}.{payloadB64}";
        byte[] signingBytes = Encoding.ASCII.GetBytes(signingInput);

        var signer = new Ed25519Signer();
        signer.Init(true, this.privateKey);
        signer.BlockUpdate(signingBytes, 0, signingBytes.Length);
        byte[] signature = signer.GenerateSignature();

        return $"{signingInput}.{Base64UrlEncode(signature)}";
    }

    public bool TryVerifyAccessToken(string token, out Guid userId)
    {
        userId = Guid.Empty;
        if (string.IsNullOrWhiteSpace(token))
            return false;

        string[] parts = token.Split('.');
        if (parts.Length != 3)
            return false;

        try
        {
            string headerJson = Encoding.UTF8.GetString(Base64UrlDecode(parts[0]));
            using (var headerDoc = JsonDocument.Parse(headerJson))
            {
                if (!headerDoc.RootElement.TryGetProperty("alg", out var algProp) ||
                    !string.Equals(algProp.GetString(), "EdDSA", StringComparison.Ordinal))
                {
                    return false;
                }
            }

            byte[] signingBytes = Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}");
            byte[] sigBytes = Base64UrlDecode(parts[2]);

            var verifier = new Ed25519Signer();
            verifier.Init(false, publicKey);
            verifier.BlockUpdate(signingBytes, 0, signingBytes.Length);
            if (!verifier.VerifySignature(sigBytes))
                return false;

            string payloadJson = Encoding.UTF8.GetString(Base64UrlDecode(parts[1]));
            using var payloadDoc = JsonDocument.Parse(payloadJson);
            var root = payloadDoc.RootElement;

            long nowUnix = this.timeProvider.GetUtcNow().ToUnixTimeSeconds();
            if (!root.TryGetProperty("exp", out var expProp) || expProp.ValueKind != JsonValueKind.Number)
                return false;
            if (expProp.GetInt64() < nowUnix)
                return false;

            if (root.TryGetProperty("nbf", out var nbfProp) && nbfProp.ValueKind == JsonValueKind.Number &&
                nbfProp.GetInt64() > nowUnix)
            {
                return false;
            }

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

    static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    static byte[] Base64UrlDecode(string raw)
    {
        string padded = raw.Replace('-', '+').Replace('_', '/');
        switch (padded.Length % 4)
        {
            case 2: padded += "=="; break;
            case 3: padded += "="; break;
            case 1: throw new FormatException("Invalid base64url length.");
            default:
                break;
        }
        return Convert.FromBase64String(padded);
    }
}
