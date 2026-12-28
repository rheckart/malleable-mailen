using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mailien.Crypto;
using Mailien.Domain;
using Xunit;

namespace Mailien.Data.Tests;

public sealed class CryptoAndSyncClientTests
{
    static readonly DateTimeOffset T0 = DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000);
    static readonly string TestUserId = "11111111-2222-3333-4444-555555555555";

    static SyncableStateSnapshot SampleSnapshot(string theme, DateTimeOffset ts, string packSlug = "dev-triage") => new()
    {
        SchemaVersion = SyncableStateSnapshot.SchemaVersionV2,
        ExportedAtMs = ts.ToUnixTimeMilliseconds(),
        ScamTrustedSenders = [new ScamTrustedSender("alice@example.com", ts)],
        ScamBlockedEntries = [new ScamBlockedEntry("domain", "bad.test", "phish", ts, RemoteRuleId: "must-strip")],
        RemoteImageAllowlist = [new RemoteImageAllowEntry("sender", "news@good.org", ts)],
        ScamUserVerdicts = [new ScamUserVerdictEntry("m1", "t1", "acc-1", "safe", ts)],
        Preferences = new Dictionary<string, string>
        {
            ["theme_mode"] = theme,
            ["openai_api_key"] = "sk-NEVER-SYNC"
        },
        WorkspaceSpecs = [new SpecRevisionRecord("rev-1", "name: demo", "sha1", "user", "init", ts, IsActive: true)],
        InstalledPacks = [new SyncedPackRef(packSlug, "1.0.0", "sha-p", true, ts)],
        Keymaps = new Dictionary<string, string> { ["archive"] = "e" },
        Annotations = [new AnnotationRecord("message", "m1", "receipt", /*lang=json,strict*/ """{"amount": 42}""", ts)]
    };

    [Fact]
    public void RecoveryKey_GenerationAndCrockfordNormalization()
    {
        string key = CloudCrypto.GenerateRecoveryKey();
        string[] groups = key.Split('-');
        Assert.Equal(6, groups.Length);
        Assert.All(groups, g => Assert.Equal(5, g.Length));
        Assert.DoesNotContain('I', key);
        Assert.DoesNotContain('L', key);
        Assert.DoesNotContain('O', key);
        Assert.DoesNotContain('U', key);

        // Forgiving normalization: lowercase, spaces, no hyphens, O->0, I/L->1.
        string canonical = "01234-56789-ABCDE-FGHJK-MNPQR-STVWX";
        string messy = "o1234  i6789 lbcde-fghjk mnpqr stvwx";
        Assert.Equal("01234-16789-1BCDE-FGHJK-MNPQR-STVWX", CloudCrypto.NormalizeRecoveryKeyOrPassphrase(messy));
        Assert.Equal(canonical, CloudCrypto.NormalizeRecoveryKeyOrPassphrase(canonical.ToLowerInvariant().Replace("-", " ")));

        // Arbitrary passphrases preserved verbatim (trimmed).
        Assert.Equal("correct horse battery staple!", CloudCrypto.NormalizeRecoveryKeyOrPassphrase("  correct horse battery staple!  "));
    }

    [Fact]
    public void KeyDerivation_AadAndDefaultParams()
    {
        byte[] salt = CloudCrypto.GenerateSalt();
        Assert.Equal(16, salt.Length);

        byte[] key1 = CloudCrypto.DeriveMasterKey("01234-56789-ABCDE-FGHJK-MNPQR-STVWX", salt, KdfParams.FastForTests);
        byte[] key2 = CloudCrypto.DeriveMasterKey("oI234 56789 abcde-fghjk mnpqr stvwx", salt, KdfParams.FastForTests);
        // O->0 and I->1 match!
        Assert.Equal(key1, key2);
        Assert.Equal(32, key1.Length);

        byte[] encKey1 = CloudCrypto.DeriveEncryptionKey(key1);
        byte[] encKey2 = CloudCrypto.DeriveEncryptionKey(key2, Encoding.UTF8.GetBytes("mailien-sync-enc-v1"));
        Assert.Equal(encKey1, encKey2);
        Assert.Equal(32, encKey1.Length);

        // Verify default 64 MiB Argon2id parameters execute cleanly once.
        byte[] defaultMsk = CloudCrypto.DeriveMasterKey("passphrase", salt, KdfParams.Default);
        Assert.Equal(32, defaultMsk.Length);

        Assert.Equal(
            Encoding.UTF8.GetBytes("user-123|2|1|delta"),
            CloudCrypto.BuildAad("user-123", 2, 1, "delta"));
    }

    [Fact]
    public void SyncPayload_RoundTripTamperAndWrongAadDetection()
    {
        byte[] salt = CloudCrypto.GenerateSalt();
        byte[] msk = CloudCrypto.DeriveMasterKey("my recovery passphrase", salt, KdfParams.FastForTests);
        var snap = SampleSnapshot("dark", T0);

        var (nonce, ct) = CloudCrypto.EncryptSyncPayload(msk, snap, TestUserId, 2, 1, "delta");
        Assert.Equal(24, nonce.Length);
        Assert.True(ct.Length > 16);

        var dec = CloudCrypto.DecryptSyncPayload(msk, nonce, ct, TestUserId, 2, 1, "delta");
        Assert.Equal("dark", dec.Preferences["theme_mode"]);
        Assert.False(dec.Preferences.ContainsKey("openai_api_key"));
        Assert.Null(Assert.Single(dec.ScamBlockedEntries).RemoteRuleId);
        Assert.Equal("dev-triage", Assert.Single(dec.InstalledPacks).Slug);
        Assert.Equal("rev-1", Assert.Single(dec.WorkspaceSpecs).Id);
        Assert.Equal("e", dec.Keymaps["archive"]);
        Assert.Equal(/*lang=json,strict*/ """{"amount": 42}""", Assert.Single(dec.Annotations).JsonPayload);

        // Tampered ciphertext rejected.
        byte[] badCt = (byte[])ct.Clone();
        badCt[0] ^= 0x01;
        _ = Assert.Throws<CryptographicException>(() =>
            CloudCrypto.DecryptSyncPayload(msk, nonce, badCt, TestUserId, 2, 1, "delta"));

        // Tampered nonce rejected.
        byte[] badNonce = (byte[])nonce.Clone();
        badNonce[^1] ^= 0x80;
        _ = Assert.Throws<CryptographicException>(() =>
            CloudCrypto.DecryptSyncPayload(msk, badNonce, ct, TestUserId, 2, 1, "delta"));

        // Wrong AAD components all rejected.
        _ = Assert.Throws<CryptographicException>(() => CloudCrypto.DecryptSyncPayload(msk, nonce, ct, "other-user", 2, 1, "delta"));
        _ = Assert.Throws<CryptographicException>(() => CloudCrypto.DecryptSyncPayload(msk, nonce, ct, TestUserId, 1, 1, "delta"));
        _ = Assert.Throws<CryptographicException>(() => CloudCrypto.DecryptSyncPayload(msk, nonce, ct, TestUserId, 2, 2, "delta"));
        _ = Assert.Throws<CryptographicException>(() => CloudCrypto.DecryptSyncPayload(msk, nonce, ct, TestUserId, 2, 1, "snapshot"));
    }

    [Fact]
    public void GzipDecompress_RejectsDecompressionBomb()
    {
        byte[] bombPlain = new byte[2 * 1024 * 1024]; // 2 MiB of zeros compresses tiny
        byte[] gz = CloudCrypto.GzipCompress(bombPlain);
        Assert.True(gz.Length < 10_000);

        _ = Assert.Throws<InvalidDataException>(() => CloudCrypto.GzipDecompress(gz, maxBytes: 64 * 1024));

        byte[] msk = CloudCrypto.DeriveMasterKey("pw", CloudCrypto.GenerateSalt(), KdfParams.FastForTests);
        var (nonce, ct) = CloudCrypto.EncryptSyncPayloadJson(msk, bombPlain, TestUserId, 2, 1, "delta");
        _ = Assert.Throws<InvalidDataException>(() =>
            CloudCrypto.DecryptSyncPayloadJson(msk, nonce, ct, TestUserId, 2, 1, "delta", maxDecompressedBytes: 64 * 1024));
    }

    [Fact]
    public async Task CloudSyncClient_PullPushConflictMergeRetryAndCompaction()
    {
        byte[] salt = CloudCrypto.GenerateSalt();
        byte[] msk = CloudCrypto.DeriveMasterKey("sync-test-secret", salt, KdfParams.FastForTests);
        var deviceA = Guid.NewGuid();
        var deviceB = Guid.NewGuid();
        var remoteDelta = SampleSnapshot("dark", T0.AddMinutes(5), packSlug: "finance-receipts");
        var (remoteNonce, remoteCt) = CloudCrypto.EncryptSyncPayload(msk, remoteDelta, TestUserId, 2, 1, "delta");

        var requests = new List<(HttpMethod Method, string Path, JsonElement? Body)>();
        int postCall = 0;

        using var handler = new StubHttpMessageHandler(async req =>
        {
            JsonElement? body = null;
            if (req.Content is not null)
            {
                string raw = await req.Content.ReadAsStringAsync();
                body = JsonElement.Parse(raw);
            }
            requests.Add((req.Method, req.RequestUri!.PathAndQuery, body));

            if (req.Method == HttpMethod.Get && req.RequestUri.PathAndQuery.StartsWith("/v1/sync", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.OK, new
                {
                    latest_seq = 5,
                    key_version = 1,
                    kdf_salt_b64 = Convert.ToBase64String(salt),
                    snapshot = (object?)null,
                    deltas = new[]
                    {
                        new
                        {
                            seq = 5,
                            device_id = deviceB.ToString(),
                            schema_version = 2,
                            key_version = 1,
                            alg = "xchacha20-poly1305",
                            nonce_b64 = Convert.ToBase64String(remoteNonce),
                            ciphertext_b64 = Convert.ToBase64String(remoteCt),
                            created_at = T0.AddMinutes(5).ToUnixTimeMilliseconds()
                        }
                    }
                });
            }

            if (req.Method == HttpMethod.Post && req.RequestUri.AbsolutePath == "/v1/sync")
            {
                postCall++;
                if (postCall == 1)
                {
                    // First attempt: 409 Conflict with deviceB's missed delta at seq 5.
                    return JsonResponse(HttpStatusCode.Conflict, new
                    {
                        error = new { code = "sync_conflict", message = "behind" },
                        latest_seq = 5,
                        key_version = 1,
                        kdf_salt_b64 = Convert.ToBase64String(salt),
                        deltas = new[]
                        {
                            new
                            {
                                seq = 5,
                                device_id = deviceB.ToString(),
                                schema_version = 2,
                                key_version = 1,
                                alg = "xchacha20-poly1305",
                                nonce_b64 = Convert.ToBase64String(remoteNonce),
                                ciphertext_b64 = Convert.ToBase64String(remoteCt),
                                created_at = T0.AddMinutes(5).ToUnixTimeMilliseconds()
                            }
                        }
                    });
                }

                if (postCall == 2)
                {
                    // Retry delta succeeds and triggers server-requested snapshot compaction.
                    return JsonResponse(HttpStatusCode.OK, new { new_seq = 6, needs_compaction = true });
                }

                // Follow-up compaction snapshot succeeds.
                return JsonResponse(HttpStatusCode.OK, new { new_seq = 7, needs_compaction = false });
            }

            return req.Method == HttpMethod.Delete && req.RequestUri.AbsolutePath == "/v1/sync"
                ? new HttpResponseMessage(HttpStatusCode.NoContent)
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://cloud.example.com") };
        var client = new CloudSyncClient(http, new CloudSyncOptions(TestUserId, deviceA, msk, salt));

        // 1. Pull
        var pulled = await client.PullAsync(sinceSeq: 4, includeSnapshot: true);
        Assert.True(pulled.Ok);
        Assert.Equal(5, pulled.LatestSeq);
        Assert.NotNull(pulled.MergedSnapshot);
        Assert.Equal("finance-receipts", Assert.Single(pulled.MergedSnapshot.InstalledPacks).Slug);

        // 2. Push delta with baseSeq=4 -> 409 merge-retry -> 200 needs_compaction -> snapshot push at base_seq=6.
        var localState = SampleSnapshot("light", T0, packSlug: "dev-triage");
        var pushed = await client.PushAsync(localState, baseSeq: 4);
        Assert.True(pushed.Ok);
        Assert.False(pushed.Conflict);
        Assert.Equal(7, pushed.LatestSeq);
        Assert.False(pushed.NeedsCompaction);
        Assert.NotNull(pushed.MergedSnapshot);
        Assert.Equal("dark", pushed.MergedSnapshot.Preferences["theme_mode"]); // newer remote wins LWW
        Assert.False(pushed.MergedSnapshot.Preferences.ContainsKey("openai_api_key")); // secret stripped
        Assert.Equal(2, pushed.MergedSnapshot.InstalledPacks.Count); // both packs merged!

        var posts = requests.Where(r => r.Method == HttpMethod.Post).ToList();
        Assert.Equal(3, posts.Count);
        Assert.Equal("delta", posts[0].Body!.Value.GetProperty("kind").GetString());
        Assert.Equal(4, posts[0].Body!.Value.GetProperty("base_seq").GetInt64());
        Assert.Equal("delta", posts[1].Body!.Value.GetProperty("kind").GetString());
        Assert.Equal(5, posts[1].Body!.Value.GetProperty("base_seq").GetInt64());
        Assert.Equal("snapshot", posts[2].Body!.Value.GetProperty("kind").GetString());
        Assert.Equal(6, posts[2].Body!.Value.GetProperty("base_seq").GetInt64());

        // 3. Verify server-side ciphertext decrypts cleanly & contains no secret preference keys.
        byte[] snapNonce = Convert.FromBase64String(posts[2].Body!.Value.GetProperty("nonce_b64").GetString()!);
        byte[] snapCt = Convert.FromBase64String(posts[2].Body!.Value.GetProperty("ciphertext_b64").GetString()!);
        var decryptedCompacted = CloudCrypto.DecryptSyncPayload(msk, snapNonce, snapCt, TestUserId, 2, 1, "snapshot");
        Assert.Equal(2, decryptedCompacted.InstalledPacks.Count);
        Assert.False(decryptedCompacted.Preferences.ContainsKey("openai_api_key"));

        // 4. Delete vault
        await client.DeleteVaultAsync();
        Assert.Contains(requests, r => r.Method == HttpMethod.Delete && r.Path == "/v1/sync");
    }

    [Fact]
    public async Task CloudSyncClient_AdoptsServerKdfSalt_OnPullAndConflict()
    {
        byte[] serverSalt = CloudCrypto.GenerateSalt();
        byte[] wrongLocalSalt = CloudCrypto.GenerateSalt();
        Assert.False(serverSalt.AsSpan().SequenceEqual(wrongLocalSalt));

        const string passphrase = "shared-device-passphrase";
        byte[] serverMsk = CloudCrypto.DeriveMasterKey(passphrase, serverSalt, KdfParams.FastForTests);
        byte[] wrongLocalMsk = CloudCrypto.DeriveMasterKey(passphrase, wrongLocalSalt, KdfParams.FastForTests);
        var deviceB = Guid.NewGuid();
        var remoteSnap = SampleSnapshot("dark", T0.AddMinutes(10), packSlug: "label-deck");
        var (remoteNonce, remoteCt) = CloudCrypto.EncryptSyncPayload(serverMsk, remoteSnap, TestUserId, 2, 1, "snapshot");

        int postCount = 0;
        using var handler = new StubHttpMessageHandler(req =>
        {
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/v1/sync")
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, new
                {
                    latest_seq = 1,
                    key_version = 1,
                    kdf_salt_b64 = Convert.ToBase64String(serverSalt),
                    snapshot = new
                    {
                        seq = 1,
                        schema_version = 2,
                        key_version = 1,
                        alg = "xchacha20-poly1305",
                        nonce_b64 = Convert.ToBase64String(remoteNonce),
                        ciphertext_b64 = Convert.ToBase64String(remoteCt),
                        updated_at = T0.AddMinutes(10).ToUnixTimeMilliseconds()
                    },
                    deltas = Array.Empty<object>()
                }));
            }

            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/v1/sync")
            {
                postCount++;
                if (postCount == 1)
                {
                    return Task.FromResult(JsonResponse(HttpStatusCode.Conflict, new
                    {
                        error = new { code = "sync_conflict", message = "behind" },
                        latest_seq = 1,
                        key_version = 1,
                        kdf_salt_b64 = Convert.ToBase64String(serverSalt),
                        snapshot = new
                        {
                            seq = 1,
                            schema_version = 2,
                            key_version = 1,
                            alg = "xchacha20-poly1305",
                            nonce_b64 = Convert.ToBase64String(remoteNonce),
                            ciphertext_b64 = Convert.ToBase64String(remoteCt),
                            updated_at = T0.AddMinutes(10).ToUnixTimeMilliseconds()
                        },
                        deltas = Array.Empty<object>()
                    }));
                }

                return Task.FromResult(JsonResponse(HttpStatusCode.OK, new { new_seq = 2, needs_compaction = false }));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://cloud.example.com") };
        // Pull adopts server salt.
        var pullClient = new CloudSyncClient(
            http,
            new CloudSyncOptions(
                TestUserId,
                deviceB,
                wrongLocalMsk,
                wrongLocalSalt,
                DeriveMasterKeyForSalt: salt => CloudCrypto.DeriveMasterKey(passphrase, salt, KdfParams.FastForTests)));
        var pulled = await pullClient.PullAsync(sinceSeq: 0, includeSnapshot: true);
        Assert.True(pulled.Ok, pulled.Error);
        Assert.Equal("label-deck", Assert.Single(pulled.MergedSnapshot!.InstalledPacks).Slug);
        Assert.True(pullClient.GetActiveKdfSalt().AsSpan().SequenceEqual(serverSalt));
        pullClient.ZeroKeys();

        // 409 Conflict also adopts server salt and retries cleanly.
        var pushClient = new CloudSyncClient(
            http,
            new CloudSyncOptions(
                TestUserId,
                deviceB,
                wrongLocalMsk,
                wrongLocalSalt,
                DeriveMasterKeyForSalt: salt => CloudCrypto.DeriveMasterKey(passphrase, salt, KdfParams.FastForTests)));
        var pushed = await pushClient.PushAsync(SampleSnapshot("light", T0, packSlug: "dev-triage"), baseSeq: 0);
        Assert.True(pushed.Ok, pushed.Error);
        Assert.Equal(2, pushed.LatestSeq);
        Assert.True(pushClient.GetActiveKdfSalt().AsSpan().SequenceEqual(serverSalt));
        Assert.Equal(2, pushed.MergedSnapshot!.InstalledPacks.Count);
        pushClient.ZeroKeys();
    }

    [Fact]
    public void DecryptSyncPayload_ReadsLegacySchemaV1UnixTimestampsAndNullSlices()
    {
        byte[] salt = CloudCrypto.GenerateSalt();
        byte[] msk = CloudCrypto.DeriveMasterKey("legacy-passphrase", salt, KdfParams.FastForTests);

        const string legacyJson = """
            {
              "schema_version": 1,
              "exported_at": 1797553007083,
              "scam_trusted_senders": [
                { "sender_email": "alice@example.com", "created_at": 1797553007 }
              ],
              "scam_blocked_entries": null,
              "remote_image_allowlist": [
                { "kind": "sender", "value": "news@good.org", "created_at": 1797553007083 }
              ],
              "scam_user_verdicts": [
                { "message_id": "m-1", "user_verdict": "safe", "checked_at": 0 }
              ],
              "preferences": null
            }
            """;

        byte[] utf8 = Encoding.UTF8.GetBytes(legacyJson);
        var (nonce, ct) = CloudCrypto.EncryptSyncPayloadJson(msk, utf8, TestUserId, 1, 1, "snapshot");
        var dec = CloudCrypto.DecryptSyncPayload(msk, nonce, ct, TestUserId, 1, 1, "snapshot");

        Assert.Equal(1, dec.SchemaVersion);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1797553007), Assert.Single(dec.ScamTrustedSenders).CreatedAt);
        Assert.Empty(dec.ScamBlockedEntries);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1797553007083), Assert.Single(dec.RemoteImageAllowlist).CreatedAt);
        var verdict = Assert.Single(dec.ScamUserVerdicts);
        Assert.Equal(DateTimeOffset.UnixEpoch, verdict.CheckedAt);
        Assert.Equal(string.Empty, verdict.ThreadId);
        Assert.Equal(string.Empty, verdict.AccountId);
        Assert.Empty(dec.Preferences);
        Assert.Empty(dec.WorkspaceSpecs);
        Assert.Empty(dec.InstalledPacks);
        Assert.Empty(dec.Keymaps);
        Assert.Empty(dec.Annotations);

        var merged = CloudSyncMerger.Merge(new SyncableStateSnapshot(), dec);
        _ = Assert.Single(merged.RemoteImageAllowlist);
        _ = Assert.Single(merged.ScamTrustedSenders);
    }

    static HttpResponseMessage JsonResponse(HttpStatusCode status, object payload) => new(status)
    {
        Content = JsonContent.Create(payload)
    };

    sealed class StubHttpMessageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => responder(request);
    }
}
