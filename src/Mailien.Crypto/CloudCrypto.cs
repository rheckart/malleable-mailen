using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mailien.Domain;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Parameters;

namespace Mailien.Crypto;

public sealed record KdfParams(int Iterations, long MemoryBytes, int Parallelism = 1)
{
    public static KdfParams Default { get; } = new(3, 64L * 1024L * 1024L, 1);
    public static KdfParams FastForTests { get; } = new(1, 64L * 1024L, 1);
}

public static class CloudCrypto
{
    public const int SaltBytes = 16;
    public const int MasterKeyBytes = 32;
    public const int EncKeyBytes = 32;
    public const int NonceBytes = 24;
    public const int TagBytes = 16;
    public const int DefaultMaxDecompressedBytes = 16 * 1024 * 1024;
    public const string SyncEncInfo = "mailien-sync-enc-v1";
    public const string SyncAlgorithm = "xchacha20-poly1305";

    private const string CrockfordAlphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    private const int RecoveryGroups = 6;
    private const int RecoveryGroupLen = 5;
    private const int RecoveryTotalChars = RecoveryGroups * RecoveryGroupLen;

    public static string GenerateRecoveryKey()
    {
        Span<char> buffer = stackalloc char[RecoveryTotalChars + RecoveryGroups - 1];
        var pos = 0;
        for (var g = 0; g < RecoveryGroups; g++)
        {
            if (g > 0)
                buffer[pos++] = '-';
            for (var i = 0; i < RecoveryGroupLen; i++)
                buffer[pos++] = CrockfordAlphabet[RandomNumberGenerator.GetInt32(32)];
        }
        return new string(buffer);
    }

    public static string NormalizeRecoveryKeyOrPassphrase(string input)
    {
        var trimmed = (input ?? string.Empty).Trim();
        if (trimmed.Length == 0)
            return string.Empty;

        var cleaned = new StringBuilder(RecoveryTotalChars);
        var looksLikeRecoveryKey = true;

        foreach (var ch in trimmed)
        {
            if (ch == '-' || char.IsWhiteSpace(ch))
                continue;
            if (ch > 127)
            {
                looksLikeRecoveryKey = false;
                break;
            }

            var upper = char.ToUpperInvariant(ch);
            if (upper == 'O')
            {
                cleaned.Append('0');
            }
            else if (upper is 'I' or 'L')
            {
                cleaned.Append('1');
            }
            else if ((upper >= '0' && upper <= '9') || (upper >= 'A' && upper <= 'Z' && upper != 'U'))
            {
                cleaned.Append(upper);
            }
            else
            {
                looksLikeRecoveryKey = false;
                break;
            }
        }

        if (looksLikeRecoveryKey && cleaned.Length == RecoveryTotalChars)
        {
            var raw = cleaned.ToString();
            var formatted = new StringBuilder(RecoveryTotalChars + RecoveryGroups - 1);
            for (var g = 0; g < RecoveryGroups; g++)
            {
                if (g > 0)
                    formatted.Append('-');
                formatted.Append(raw, g * RecoveryGroupLen, RecoveryGroupLen);
            }
            return formatted.ToString();
        }

        return trimmed;
    }

    public static byte[] GenerateSalt()
    {
        var salt = new byte[SaltBytes];
        RandomNumberGenerator.Fill(salt);
        return salt;
    }

    public static byte[] DeriveMasterKey(string keyOrPassphrase, ReadOnlySpan<byte> salt, KdfParams? kdfParams = null)
    {
        var normalized = NormalizeRecoveryKeyOrPassphrase(keyOrPassphrase);
        if (normalized.Length == 0)
            throw new ArgumentException("Recovery key or passphrase cannot be empty.", nameof(keyOrPassphrase));
        if (salt.Length != SaltBytes)
            throw new ArgumentException($"Argon2id salt must be exactly {SaltBytes} bytes.", nameof(salt));

        var kdf = kdfParams ?? KdfParams.Default;
        if (kdf.Iterations < 1)
            throw new ArgumentOutOfRangeException(nameof(kdfParams), "Argon2id iterations must be >= 1.");
        if (kdf.Parallelism < 1)
            throw new ArgumentOutOfRangeException(nameof(kdfParams), "Argon2id parallelism must be >= 1.");
        var memoryKiB = checked((int)(kdf.MemoryBytes / 1024L));
        if (memoryKiB < 8 * kdf.Parallelism)
            throw new ArgumentOutOfRangeException(nameof(kdfParams), "Argon2id memory is below minimum.");

        var secretUtf8 = Encoding.UTF8.GetBytes(normalized);
        var saltCopy = salt.ToArray();
        var masterKey = new byte[MasterKeyBytes];
        try
        {
            var argonParams = new Argon2Parameters.Builder(Argon2Parameters.Argon2id)
                .WithVersion(Argon2Parameters.Version13)
                .WithIterations(kdf.Iterations)
                .WithMemoryAsKB(memoryKiB)
                .WithParallelism(kdf.Parallelism)
                .WithSalt(saltCopy)
                .Build();

            var generator = new Argon2BytesGenerator();
            generator.Init(argonParams);
            generator.GenerateBytes(secretUtf8, masterKey);
            return masterKey;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secretUtf8);
        }
    }

    public static byte[] DeriveEncryptionKey(ReadOnlySpan<byte> masterKey, ReadOnlySpan<byte> info = default)
    {
        if (masterKey.Length != MasterKeyBytes)
            throw new ArgumentException($"Master key must be exactly {MasterKeyBytes} bytes.", nameof(masterKey));

        var infoBytes = info.IsEmpty ? Encoding.UTF8.GetBytes(SyncEncInfo) : info.ToArray();
        var ikm = masterKey.ToArray();
        try
        {
            var hkdf = new HkdfBytesGenerator(new Sha256Digest());
            hkdf.Init(new HkdfParameters(ikm, null, infoBytes));
            var encKey = new byte[EncKeyBytes];
            hkdf.GenerateBytes(encKey, 0, EncKeyBytes);
            return encKey;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(ikm);
        }
    }

    public static byte[] GzipCompress(ReadOnlySpan<byte> plaintext)
    {
        using var ms = new MemoryStream();
        using (var gzip = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            if (!plaintext.IsEmpty)
                gzip.Write(plaintext);
        }
        return ms.ToArray();
    }

    public static byte[] GzipDecompress(ReadOnlySpan<byte> compressed, int maxBytes = DefaultMaxDecompressedBytes)
    {
        if (compressed.IsEmpty)
            throw new InvalidDataException("Compressed input is empty.");
        if (maxBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxBytes), "Maximum decompressed size must be positive.");

        using var input = new MemoryStream(compressed.ToArray(), writable: false);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        var buffer = new byte[16 * 1024];
        var total = 0;

        while (true)
        {
            var read = gzip.Read(buffer, 0, buffer.Length);
            if (read == 0)
                break;

            if (total > maxBytes - read)
                throw new InvalidDataException($"Decompressed payload exceeds safety limit of {maxBytes} bytes.");

            output.Write(buffer, 0, read);
            total += read;
        }

        return output.ToArray();
    }

    public static byte[] BuildAad(string userId, int schemaVersion, int keyVersion, string kind) =>
        Encoding.UTF8.GetBytes($"{userId}|{schemaVersion}|{keyVersion}|{kind}");

    public static (byte[] Nonce, byte[] Ciphertext) EncryptAead(
        ReadOnlySpan<byte> encKey,
        ReadOnlySpan<byte> plaintext,
        ReadOnlySpan<byte> aad)
    {
        if (encKey.Length != EncKeyBytes)
            throw new ArgumentException($"Encryption key must be exactly {EncKeyBytes} bytes.", nameof(encKey));

        var nonce = new byte[NonceBytes];
        RandomNumberGenerator.Fill(nonce);
        var ciphertext = EncryptAeadWithNonce(encKey, nonce, plaintext, aad);
        return (nonce, ciphertext);
    }

    public static byte[] EncryptAeadWithNonce(
        ReadOnlySpan<byte> encKey,
        ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> plaintext,
        ReadOnlySpan<byte> aad)
    {
        if (encKey.Length != EncKeyBytes)
            throw new ArgumentException($"Encryption key must be exactly {EncKeyBytes} bytes.", nameof(encKey));
        if (nonce.Length != NonceBytes)
            throw new ArgumentException($"AEAD nonce must be exactly {NonceBytes} bytes.", nameof(nonce));

        var keyCopy = encKey.ToArray();
        try
        {
            var cipher = new XChaCha20Poly1305();
            var parameters = new AeadParameters(new KeyParameter(keyCopy), TagBytes * 8, nonce.ToArray(), aad.ToArray());
            cipher.Init(true, parameters);

            var ptBytes = plaintext.ToArray();
            var output = new byte[cipher.GetOutputSize(ptBytes.Length)];
            var len = cipher.ProcessBytes(ptBytes, 0, ptBytes.Length, output, 0);
            len += cipher.DoFinal(output, len);

            if (len != output.Length)
                Array.Resize(ref output, len);
            return output;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(keyCopy);
        }
    }

    public static byte[] DecryptAead(
        ReadOnlySpan<byte> encKey,
        ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> ciphertext,
        ReadOnlySpan<byte> aad)
    {
        if (encKey.Length != EncKeyBytes)
            throw new ArgumentException($"Encryption key must be exactly {EncKeyBytes} bytes.", nameof(encKey));
        if (nonce.Length != NonceBytes)
            throw new ArgumentException($"AEAD nonce must be exactly {NonceBytes} bytes.", nameof(nonce));
        if (ciphertext.Length < TagBytes)
            throw new CryptographicException("Ciphertext is too short.");

        var keyCopy = encKey.ToArray();
        try
        {
            var cipher = new XChaCha20Poly1305();
            var parameters = new AeadParameters(new KeyParameter(keyCopy), TagBytes * 8, nonce.ToArray(), aad.ToArray());
            cipher.Init(false, parameters);

            var ctBytes = ciphertext.ToArray();
            var output = new byte[cipher.GetOutputSize(ctBytes.Length)];
            var len = cipher.ProcessBytes(ctBytes, 0, ctBytes.Length, output, 0);
            len += cipher.DoFinal(output, len);

            if (len != output.Length)
                Array.Resize(ref output, len);
            return output;
        }
        catch (InvalidCipherTextException ex)
        {
            throw new CryptographicException("AEAD authentication/decryption failed.", ex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(keyCopy);
        }
    }

    public static (byte[] Nonce, byte[] Ciphertext) EncryptSyncPayloadJson(
        ReadOnlySpan<byte> masterKey,
        ReadOnlySpan<byte> utf8Json,
        string userId,
        int schemaVersion,
        int keyVersion,
        string kind)
    {
        var encKey = DeriveEncryptionKey(masterKey, Encoding.UTF8.GetBytes(SyncEncInfo));
        try
        {
            var gz = GzipCompress(utf8Json);
            var aad = BuildAad(userId, schemaVersion, keyVersion, kind);
            return EncryptAead(encKey, gz, aad);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(encKey);
        }
    }

    public static byte[] DecryptSyncPayloadJson(
        ReadOnlySpan<byte> masterKey,
        ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> ciphertext,
        string userId,
        int schemaVersion,
        int keyVersion,
        string kind,
        int maxDecompressedBytes = DefaultMaxDecompressedBytes)
    {
        var encKey = DeriveEncryptionKey(masterKey, Encoding.UTF8.GetBytes(SyncEncInfo));
        try
        {
            var aad = BuildAad(userId, schemaVersion, keyVersion, kind);
            var gz = DecryptAead(encKey, nonce, ciphertext, aad);
            return GzipDecompress(gz, maxDecompressedBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(encKey);
        }
    }

    public static (byte[] Nonce, byte[] Ciphertext) EncryptSyncPayload(
        ReadOnlySpan<byte> masterKey,
        SyncableStateSnapshot snapshot,
        string userId,
        int schemaVersion,
        int keyVersion,
        string kind)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var sanitized = snapshot with
        {
            SchemaVersion = schemaVersion,
            Preferences = SyncableStateSnapshot.FilterSafePreferences(snapshot.Preferences),
            ScamBlockedEntries = snapshot.ScamBlockedEntries
                .Select(b => b with { RemoteRuleId = null })
                .ToArray()
        };
        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(sanitized, CryptoJsonContext.Default.SyncableStateSnapshot);
        return EncryptSyncPayloadJson(masterKey, jsonBytes, userId, schemaVersion, keyVersion, kind);
    }

    public static SyncableStateSnapshot DecryptSyncPayload(
        ReadOnlySpan<byte> masterKey,
        ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> ciphertext,
        string userId,
        int schemaVersion,
        int keyVersion,
        string kind,
        int maxDecompressedBytes = DefaultMaxDecompressedBytes)
    {
        var jsonBytes = DecryptSyncPayloadJson(
            masterKey, nonce, ciphertext, userId, schemaVersion, keyVersion, kind, maxDecompressedBytes);
        var snapshot = JsonSerializer.Deserialize(jsonBytes, CryptoJsonContext.Default.SyncableStateSnapshot)
            ?? throw new InvalidDataException("Decrypted sync payload is not a valid SyncableStateSnapshot.");

        return snapshot with
        {
            Preferences = SyncableStateSnapshot.FilterSafePreferences(snapshot.Preferences),
            ScamBlockedEntries = snapshot.ScamBlockedEntries
                .Select(b => b with { RemoteRuleId = null })
                .ToArray()
        };
    }
}
