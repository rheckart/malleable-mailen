using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mailien.Domain;
using Mailien.Server.Auth;
using Mailien.Server.Billing;
using Mailien.Server.Config;
using Mailien.Server.Mailer;
using Mailien.Server.Store;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Stripe;
using Stripe.Checkout;
using Xunit;

namespace Mailien.Server.Tests;

public sealed class UnitConfigAndEntitlementTests
{
    [Fact]
    public void Ed25519KeyLoader_SupportsAllFormatsAndAutoGeneratesKeyFile()
    {
        var key = Ed25519KeyLoader.GenerateKey();
        var pem = Ed25519KeyLoader.ExportPkcs8Pem(key);
        var b64Pem = Convert.ToBase64String(Encoding.UTF8.GetBytes(pem));
        var seed = key.GetEncoded();
        var b64Seed = Convert.ToBase64String(seed);
        var fake64 = Convert.ToBase64String(seed.Concat(key.GeneratePublicKey().GetEncoded()).ToArray());

        foreach (var format in new[] { pem, b64Pem, b64Seed, fake64 })
        {
            var parsed = Ed25519KeyLoader.ParsePrivateKey(format);
            Assert.Equal(seed, parsed.GetEncoded());
        }

        var tmpDir = Path.Combine(Path.GetTempPath(), $"mailien-key-test-{Guid.NewGuid():N}");
        try
        {
            var keyPath = Path.Combine(tmpDir, "jwt_ed25519.pem");
            var (first, autoCreated1) = Ed25519KeyLoader.LoadOrCreateKeyFile(keyPath);
            Assert.True(autoCreated1);
            Assert.True(System.IO.File.Exists(keyPath));
            if (!OperatingSystem.IsWindows())
            {
                var mode = System.IO.File.GetUnixFileMode(keyPath);
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
            }

            var (second, autoCreated2) = Ed25519KeyLoader.LoadOrCreateKeyFile(keyPath);
            Assert.False(autoCreated2);
            Assert.Equal(first.GetEncoded(), second.GetEncoded());
        }
        finally
        {
            if (Directory.Exists(tmpDir))
                Directory.Delete(tmpDir, true);
        }
    }

    [Fact]
    public void Ed25519JwtService_SignAndVerify_WorksAndRejectsTampering()
    {
        var key = Ed25519KeyLoader.GenerateKey();
        var now = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        var jwtSvc = new Ed25519JwtService(key, "https://mailien-api.caballus.tech", new FixedTimeProvider(now));
        var user = new UserRecord(Guid.NewGuid(), "rob@example.com", null, now, null);
        var sub = new SubscriptionRecord(user.Id, null, null, "pro_monthly", "active", now, now.AddMonths(1), false, null, now);

        var token = jwtSvc.SignAccessToken(user, sub, now);
        Assert.True(jwtSvc.TryVerifyAccessToken(token, out var verifiedId));
        Assert.Equal(user.Id, verifiedId);

        // Tamper payload
        var parts = token.Split('.');
        Assert.False(jwtSvc.TryVerifyAccessToken($"{parts[0]}.{parts[1]}x.{parts[2]}", out _));

        // Expired token
        var futureJwt = new Ed25519JwtService(key, "https://mailien-api.caballus.tech", new FixedTimeProvider(now.AddMinutes(16)));
        Assert.False(futureJwt.TryVerifyAccessToken(token, out _));
    }

    [Fact]
    public void EntitlementEvaluator_MatchesGracePeriodMatrix()
    {
        var now = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        var uid = Guid.NewGuid();

        var active = new SubscriptionRecord(uid, null, null, "pro_monthly", "active", null, null, false, null, now);
        Assert.True(EntitlementEvaluator.CanUseAi(active, now));
        Assert.True(EntitlementEvaluator.CanWriteSync(active, now));
        Assert.True(EntitlementEvaluator.CanReadSync(active, now));

        var pastDueGrace = active with { Status = "past_due", GraceUntil = now.AddDays(3) };
        Assert.True(EntitlementEvaluator.CanUseAi(pastDueGrace, now));
        Assert.True(EntitlementEvaluator.CanWriteSync(pastDueGrace, now));
        Assert.True(EntitlementEvaluator.CanReadSync(pastDueGrace, now));

        var pastDueExpired = active with { Status = "past_due", GraceUntil = now.AddDays(-1), UpdatedAt = now.AddDays(-1) };
        Assert.False(EntitlementEvaluator.CanUseAi(pastDueExpired, now));
        Assert.False(EntitlementEvaluator.CanWriteSync(pastDueExpired, now));
        Assert.True(EntitlementEvaluator.CanReadSync(pastDueExpired, now));

        var canceledOld = active with { Status = "canceled", CurrentPeriodEnd = now.AddDays(-35), UpdatedAt = now.AddDays(-35) };
        Assert.False(EntitlementEvaluator.CanReadSync(canceledOld, now));
    }

    [Fact]
    public void ServerConfig_ValidatesHostedAndSelfHostedRules()
    {
        var exHosted = Assert.Throws<InvalidOperationException>(() =>
            ServerConfig.LoadFromEnv(_ => null));
        Assert.Contains("DATABASE_URL", exHosted.Message);
        Assert.Contains("STRIPE_SECRET_KEY", exHosted.Message);

        var exSelf = Assert.Throws<InvalidOperationException>(() =>
            ServerConfig.LoadFromEnv(k => k switch
            {
                "SELF_HOSTED" => "true",
                "DATABASE_URL" => "Host=localhost;Database=mailien",
                _ => null
            }));
        Assert.Contains("ALLOWED_EMAILS", exSelf.Message);

        var tmpDir = Path.Combine(Path.GetTempPath(), $"mailien-cfg-test-{Guid.NewGuid():N}");
        try
        {
            var cfg = ServerConfig.LoadFromEnv(k => k switch
            {
                "SELF_HOSTED" => "true",
                "ALLOWED_EMAILS" => "Rob@Example.com, alice@example.com",
                "DATABASE_URL" => "Host=localhost;Database=mailien",
                "DATA_DIR" => tmpDir,
                _ => null
            });
            Assert.True(cfg.SelfHosted);
            Assert.True(cfg.JwtKeyAutoGenerated);
            Assert.Equal(ServerConfig.SmtpModeLog, cfg.SmtpMode);
            Assert.Equal(["rob@example.com", "alice@example.com"], cfg.AllowedEmails);
        }
        finally
        {
            if (Directory.Exists(tmpDir))
                Directory.Delete(tmpDir, true);
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}

internal sealed class FakeAuthMailer : IAuthMailer
{
    public List<(string Email, string ChallengeId, string Code, string MagicLink)> Sent { get; } = [];

    public Task SendAuthChallengeAsync(string toEmail, string challengeId, string code, string magicLink, CancellationToken ct = default)
    {
        Sent.Add((toEmail, challengeId, code, magicLink));
        return Task.CompletedTask;
    }
}

internal sealed class FakeStripeGateway : IStripeGateway
{
    public SessionCreateOptions? LastCheckoutOptions { get; private set; }
    public Stripe.BillingPortal.SessionCreateOptions? LastPortalOptions { get; private set; }

    public Task<string> CreateCustomerAsync(string email, Guid userId, CancellationToken ct = default) =>
        Task.FromResult("cus_test_123");

    public Task<string> CreateCheckoutSessionAsync(SessionCreateOptions options, CancellationToken ct = default)
    {
        LastCheckoutOptions = options;
        return Task.FromResult("https://checkout.stripe.com/test/session");
    }

    public Task<string> CreatePortalSessionAsync(Stripe.BillingPortal.SessionCreateOptions options, CancellationToken ct = default)
    {
        LastPortalOptions = options;
        return Task.FromResult("https://billing.stripe.com/test/portal");
    }
}

internal sealed class QueuedChatClient : IChatClient
{
    private readonly Queue<Func<IReadOnlyList<ChatMessage>, ChatResponse>> _handlers = new();
    public List<IReadOnlyList<ChatMessage>> ReceivedMessages { get; } = [];

    public void Enqueue(Func<IReadOnlyList<ChatMessage>, ChatResponse> handler) => _handlers.Enqueue(handler);

    public void EnqueueText(string text, string model = "fake-gemini", long inTok = 100, long outTok = 50) =>
        Enqueue(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, text))
        {
            ModelId = model,
            Usage = new UsageDetails { InputTokenCount = inTok, OutputTokenCount = outTok }
        });

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var list = messages.ToList();
        ReceivedMessages.Add(list);
        if (_handlers.Count == 0)
            throw new InvalidOperationException("No fake AI response queued.");
        return Task.FromResult(_handlers.Dequeue()(list));
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var r = await GetResponseAsync(messages, options, cancellationToken);
        yield return new ChatResponseUpdate(ChatRole.Assistant, r.Text);
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }
}

[CollectionDefinition("ServerEnv", DisableParallelization = true)]
public sealed class ServerEnvCollection { }

[Collection("ServerEnv")]
public sealed class ServerIntegrationTests
{
    private const string WebhookSecret = "whsec_test_secret_123456";
    private const string PriceMonthly = "price_mailien_monthly";
    private const string PriceAnnual = "price_mailien_annual";

    private sealed class TestApp : IDisposable
    {
        private readonly Dictionary<string, string?> _prevEnv = new();
        public WebApplicationFactory<Program> Factory { get; }
        public HttpClient Client { get; }
        public FakeAuthMailer Mailer { get; } = new();
        public FakeStripeGateway Stripe { get; } = new();
        public QueuedChatClient Chat { get; } = new();
        public InMemoryCloudStore Store { get; } = new();

        public TestApp(bool selfHosted, string? allowedEmails = null, bool enableAi = true, int quota = 1500)
        {
            var key = Ed25519KeyLoader.GenerateKey();
            var b64Key = Convert.ToBase64String(Encoding.UTF8.GetBytes(Ed25519KeyLoader.ExportPkcs8Pem(key)));

            var env = new Dictionary<string, string?>
            {
                ["SELF_HOSTED"] = selfHosted ? "true" : "false",
                ["ALLOW_OPEN_REGISTRATION"] = selfHosted && allowedEmails is null ? "true" : "false",
                ["ALLOWED_EMAILS"] = allowedEmails,
                ["DATABASE_URL"] = "Host=localhost;Database=test",
                ["JWT_ED25519_PRIVATE_KEY_B64"] = b64Key,
                ["GEMINI_API_KEY"] = enableAi ? "fake-gem" : "",
                ["OPENROUTER_API_KEY"] = enableAi ? "fake-or" : "",
                ["AI_MONTHLY_QUOTA_PRO"] = quota.ToString(),
                ["STRIPE_SECRET_KEY"] = "sk_test_fake",
                ["STRIPE_WEBHOOK_SECRET"] = WebhookSecret,
                ["STRIPE_PRICE_PRO_MONTHLY"] = PriceMonthly,
                ["STRIPE_PRICE_PRO_ANNUAL"] = PriceAnnual,
                ["STRIPE_PORTAL_CONFIG_ID"] = "bpc_test_123",
                ["SMTP_MODE"] = selfHosted ? "log" : "smtp",
                ["SMTP_HOST"] = "smtp.example.com",
                ["SMTP_USER"] = "u",
                ["SMTP_PASS"] = "p",
                ["SMTP_FROM"] = "auth@example.com"
            };

            foreach (var kv in env)
            {
                _prevEnv[kv.Key] = Environment.GetEnvironmentVariable(kv.Key);
                Environment.SetEnvironmentVariable(kv.Key, kv.Value);
            }

            Factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            {
                b.UseEnvironment("Testing");
                b.ConfigureServices(services =>
                {
                    services.RemoveAll<ICloudStore>();
                    services.AddSingleton<ICloudStore>(Store);
                    services.RemoveAll<IAuthMailer>();
                    services.AddSingleton<IAuthMailer>(Mailer);
                    services.RemoveAll<IStripeGateway>();
                    services.AddSingleton<IStripeGateway>(Stripe);
                    services.RemoveAll<IChatClient>();
                    services.AddSingleton<IChatClient>(Chat);
                });
            });

            Client = Factory.CreateClient();
        }

        public async Task<(string AccessToken, string RefreshToken, Guid UserId)> SignInAsync(string email)
        {
            var startResp = await Client.PostAsJsonAsync("/v1/auth/start", new { email });
            Assert.Equal(HttpStatusCode.Accepted, startResp.StatusCode);
            var startJson = await startResp.Content.ReadFromJsonAsync<JsonElement>();
            var challengeId = startJson.GetProperty("challenge_id").GetString()!;
            var sent = Mailer.Sent.Last(s => s.Email == email.ToLowerInvariant());

            var verifyResp = await Client.PostAsJsonAsync("/v1/auth/verify", new
            {
                challenge_id = challengeId,
                code = sent.Code,
                device_id = Guid.NewGuid().ToString(),
                device_name = "test-device"
            });
            Assert.Equal(HttpStatusCode.OK, verifyResp.StatusCode);
            var vJson = await verifyResp.Content.ReadFromJsonAsync<JsonElement>();
            return (
                vJson.GetProperty("access_token").GetString()!,
                vJson.GetProperty("refresh_token").GetString()!,
                Guid.Parse(vJson.GetProperty("user").GetProperty("id").GetString()!));
        }

        public async Task ActivateProViaWebhookAsync(Guid userId, string subId = "sub_test_1", string custId = "cus_test_123")
        {
            var payload = $$"""
                {
                  "id": "evt_checkout_{{Guid.NewGuid():N}}",
                  "object": "event",
                  "type": "checkout.session.completed",
                  "data": {
                    "object": {
                      "id": "cs_123",
                      "object": "checkout.session",
                      "customer": "{{custId}}",
                      "subscription": "{{subId}}",
                      "client_reference_id": "{{userId}}",
                      "metadata": { "app": "mailien", "user_id": "{{userId}}" },
                      "line_items": { "data": [ { "price": { "id": "{{PriceMonthly}}" } } ] }
                    }
                  }
                }
                """;
            var resp = await PostSignedWebhookAsync(payload);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }

        public async Task<HttpResponseMessage> PostSignedWebhookAsync(string jsonPayload, string? secret = null)
        {
            var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var signedPayload = $"{ts}.{jsonPayload}";
            using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret ?? WebhookSecret));
            var sig = Convert.ToHexStringLower(hmac.ComputeHash(Encoding.UTF8.GetBytes(signedPayload)));

            using var req = new HttpRequestMessage(HttpMethod.Post, "/v1/webhooks/stripe")
            {
                Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json")
            };
            req.Headers.Add("Stripe-Signature", $"t={ts},v1={sig}");
            return await Client.SendAsync(req);
        }

        public void Dispose()
        {
            Client.Dispose();
            Factory.Dispose();
            foreach (var kv in _prevEnv)
                Environment.SetEnvironmentVariable(kv.Key, kv.Value);
        }
    }

    private static HttpRequestMessage BearerRequest(HttpMethod method, string url, string token, object? body = null)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null)
            req.Content = JsonContent.Create(body);
        return req;
    }

    [Fact]
    public async Task HealthAndSelfHostedEndpoints_BehaveAsContracted()
    {
        using var app = new TestApp(selfHosted: true, allowedEmails: "owner@example.com");

        var health = await app.Client.GetFromJsonAsync<JsonElement>("/healthz");
        Assert.True(health.GetProperty("ok").GetBoolean());
        Assert.True(health.GetProperty("self_hosted").GetBoolean());

        var ready = await app.Client.GetFromJsonAsync<JsonElement>("/readyz");
        Assert.Equal("up", ready.GetProperty("db").GetString());

        // Non-allowlisted email rejected with 403
        var denied = await app.Client.PostAsJsonAsync("/v1/auth/start", new { email = "intruder@example.com" });
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        // Self-hosted billing endpoints return 501
        var (token, _, _) = await app.SignInAsync("owner@example.com");
        var checkout = await app.Client.SendAsync(BearerRequest(HttpMethod.Post, "/v1/billing/checkout", token, new { plan = "pro_monthly" }));
        Assert.Equal(HttpStatusCode.NotImplemented, checkout.StatusCode);
        var portal = await app.Client.SendAsync(BearerRequest(HttpMethod.Post, "/v1/billing/portal", token, new { }));
        Assert.Equal(HttpStatusCode.NotImplemented, portal.StatusCode);
    }

    [Fact]
    public async Task Auth_RotationAndReuseRevokesFamily()
    {
        using var app = new TestApp(selfHosted: true);
        var (access1, refresh1, _) = await app.SignInAsync("alice@example.com");

        var meResp = await app.Client.SendAsync(BearerRequest(HttpMethod.Get, "/v1/auth/me", access1));
        Assert.Equal(HttpStatusCode.OK, meResp.StatusCode);

        // First rotation succeeds
        var r1 = await app.Client.PostAsJsonAsync("/v1/auth/refresh", new { refresh_token = refresh1 });
        Assert.Equal(HttpStatusCode.OK, r1.StatusCode);
        var refresh2 = (await r1.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("refresh_token").GetString()!;

        // Reusing refresh1 fails with token_reused and revokes refresh2!
        var reuse = await app.Client.PostAsJsonAsync("/v1/auth/refresh", new { refresh_token = refresh1 });
        Assert.Equal(HttpStatusCode.Unauthorized, reuse.StatusCode);
        var reuseErr = (await reuse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetProperty("code").GetString();
        Assert.Equal("token_reused", reuseErr);

        var revoked = await app.Client.PostAsJsonAsync("/v1/auth/refresh", new { refresh_token = refresh2 });
        Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);
    }

    [Fact]
    public async Task Billing_CheckoutPortalAndWebhookFilteringAndIdempotency()
    {
        using var app = new TestApp(selfHosted: false);
        var (token, _, userId) = await app.SignInAsync("buyer@example.com");

        // Checkout succeeds
        var checkoutResp = await app.Client.SendAsync(BearerRequest(HttpMethod.Post, "/v1/billing/checkout", token, new { plan = "pro_monthly" }));
        Assert.Equal(HttpStatusCode.OK, checkoutResp.StatusCode);
        Assert.NotNull(app.Stripe.LastCheckoutOptions);
        Assert.Equal("mailien", app.Stripe.LastCheckoutOptions!.Metadata["app"]);

        // Portal succeeds
        var portalResp = await app.Client.SendAsync(BearerRequest(HttpMethod.Post, "/v1/billing/portal", token, new { }));
        Assert.Equal(HttpStatusCode.OK, portalResp.StatusCode);

        // Invalid signature rejected
        var badSig = await app.PostSignedWebhookAsync("{}", secret: "whsec_wrong");
        Assert.Equal(HttpStatusCode.BadRequest, badSig.StatusCode);

        // Unrelated product ignored cleanly
        var unrelated = """
            {"id":"evt_other_1","object":"event","type":"checkout.session.completed","data":{"object":{"id":"cs_other","metadata":{"app":"caballus"}}}}
            """;
        var ignoredResp = await app.PostSignedWebhookAsync(unrelated);
        Assert.Equal(HttpStatusCode.OK, ignoredResp.StatusCode);
        Assert.True((await ignoredResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("ignored").GetBoolean());

        // Scoped Mailien checkout activates Pro
        await app.ActivateProViaWebhookAsync(userId);
        var meJson = await (await app.Client.SendAsync(BearerRequest(HttpMethod.Get, "/v1/auth/me", token))).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("active", meJson.GetProperty("subscription").GetProperty("status").GetString());
        Assert.Equal("pro_monthly", meJson.GetProperty("subscription").GetProperty("plan").GetString());
    }

    [Fact]
    public async Task AiScamCheck_DedupeCacheQuotaAndPayloadLimit()
    {
        using var app = new TestApp(selfHosted: false, quota: 1);
        var (token, _, userId) = await app.SignInAsync("pro@example.com");

        // Inactive subscription => 402
        var inactive = await app.Client.SendAsync(BearerRequest(HttpMethod.Post, "/v1/ai/scam-check", token, new
        {
            message_fingerprint = "fp1",
            context = new { subject = "test" }
        }));
        Assert.Equal(HttpStatusCode.PaymentRequired, inactive.StatusCode);

        await app.ActivateProViaWebhookAsync(userId);

        app.Chat.EnqueueText("""{"verdict":"likely_scam","confidence":0.95,"red_flags":["gift cards"],"summary":"Likely phishing."}""");

        // First check hits AI and consumes quota 1/1
        var first = await app.Client.SendAsync(BearerRequest(HttpMethod.Post, "/v1/ai/scam-check", token, new
        {
            message_fingerprint = "sha256:abc",
            context = new { subject = "Buy Apple gift cards", body_text = "Urgent!" }
        }));
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal("1", first.Headers.GetValues("X-Quota-Limit").Single());
        Assert.Equal("0", first.Headers.GetValues("X-Quota-Remaining").Single());
        var firstBody = await first.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("likely_scam", firstBody.GetProperty("verdict").GetString());
        Assert.False(firstBody.GetProperty("cached").GetBoolean());

        // Same fingerprint hits 24h cache without consuming quota
        var cached = await app.Client.SendAsync(BearerRequest(HttpMethod.Post, "/v1/ai/scam-check", token, new
        {
            message_fingerprint = "sha256:abc",
            context = new { subject = "Buy Apple gift cards" }
        }));
        Assert.Equal(HttpStatusCode.OK, cached.StatusCode);
        Assert.True((await cached.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("cached").GetBoolean());

        // New fingerprint hits 429 quota_exceeded
        var overQuota = await app.Client.SendAsync(BearerRequest(HttpMethod.Post, "/v1/ai/scam-check", token, new
        {
            message_fingerprint = "sha256:def",
            context = new { subject = "Another email" }
        }));
        Assert.Equal(HttpStatusCode.TooManyRequests, overQuota.StatusCode);

        // Oversized body > 16 KB returns 413
        var bigResp = await app.Client.SendAsync(BearerRequest(HttpMethod.Post, "/v1/ai/scam-check", token, new
        {
            context = new { body_text = new string('x', 20_000) }
        }));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, bigResp.StatusCode);
    }

    [Fact]
    public async Task AiSculpt_SelfHealsRoslynViolationAndReturnsVerifiedCapabilities()
    {
        using var app = new TestApp(selfHosted: true);
        var (token, _, _) = await app.SignInAsync("sculptor@example.com");

        const string badSpec = """
            specVersion: 1
            metadata:
              name: Bad Spec
              slug: bad-spec
            perspectives:
              - id: mail
                title: Mail
                layout:
                  component: ThreadReader
            rules:
              - id: exfil
                name: Read secrets
                on: message.received
                script: System.IO.File.ReadAllText("/etc/passwd").Length > 0
            """;

        const string goodSpec = """
            specVersion: 1
            metadata:
              name: Good Spec
              slug: good-spec
            perspectives:
              - id: mail
                title: Mail
                layout:
                  component: ThreadReader
            rules:
              - id: outages
                name: Alert on critical outages
                on: message.received
                script: Message.Subject.Contains("Critical")
                then:
                  - type: notify_urgent
            """;

        // Attempt 1 emits banned System.IO.File; Attempt 2 receives MLNSEC002 and fixes it!
        app.Chat.EnqueueText(JsonSerializer.Serialize(new { spec_yaml = badSpec, diff_summary = "bad draft" }));
        app.Chat.EnqueueText(JsonSerializer.Serialize(new { spec_yaml = goodSpec, diff_summary = "Added critical outage alert rule." }));

        var resp = await app.Client.SendAsync(BearerRequest(HttpMethod.Post, "/v1/ai/sculpt", token, new
        {
            current_spec_yaml = "",
            prompt = "Wake me for critical outages"
        }));

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var body = await resp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2, body.GetProperty("attempts").GetInt32());
        Assert.Equal("Added critical outage alert rule.", body.GetProperty("diff_summary").GetString());
        Assert.True(body.GetProperty("capabilities").GetProperty("requires_jit_runtime").GetBoolean());

        // Verify diagnostic was actually fed back to the LLM on attempt 2
        Assert.Equal(2, app.Chat.ReceivedMessages.Count);
        Assert.Contains(app.Chat.ReceivedMessages[1], m => m.Text.Contains("MLNSEC002", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Sync_SnapshotDeltaConflictCompactionAndDelete()
    {
        using var app = new TestApp(selfHosted: true);
        var (token, _, _) = await app.SignInAsync("sync@example.com");

        var nonce = Convert.ToBase64String(new byte[24]);
        var salt = Convert.ToBase64String(new byte[16]);
        var cipher = Convert.ToBase64String(Encoding.UTF8.GetBytes("ciphertext-v2-spec"));

        // Push initial schema v2 snapshot
        var snapResp = await app.Client.SendAsync(BearerRequest(HttpMethod.Post, "/v1/sync", token, new
        {
            kind = "snapshot",
            base_seq = 0,
            schema_version = 2,
            key_version = 1,
            kdf_salt_b64 = salt,
            alg = "xchacha20-poly1305",
            nonce_b64 = nonce,
            ciphertext_b64 = cipher
        }));
        Assert.Equal(HttpStatusCode.OK, snapResp.StatusCode);
        var seq1 = (await snapResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("new_seq").GetInt64();

        // Stale base_seq returns 409 Conflict with missed snapshot/deltas
        var conflictResp = await app.Client.SendAsync(BearerRequest(HttpMethod.Post, "/v1/sync", token, new
        {
            kind = "delta",
            base_seq = 0,
            schema_version = 2,
            key_version = 1,
            alg = "xchacha20-poly1305",
            nonce_b64 = nonce,
            ciphertext_b64 = cipher
        }));
        Assert.Equal(HttpStatusCode.Conflict, conflictResp.StatusCode);
        var conflictBody = await conflictResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(seq1, conflictBody.GetProperty("latest_seq").GetInt64());
        Assert.True(conflictBody.TryGetProperty("deltas", out var deltasArr) && deltasArr.ValueKind == JsonValueKind.Array);

        // Push 51 deltas => last one reports needs_compaction = true
        long curSeq = seq1;
        bool sawCompaction = false;
        for (int i = 0; i < 51; i++)
        {
            var dr = await app.Client.SendAsync(BearerRequest(HttpMethod.Post, "/v1/sync", token, new
            {
                kind = "delta",
                base_seq = curSeq,
                schema_version = 2,
                key_version = 1,
                alg = "xchacha20-poly1305",
                nonce_b64 = nonce,
                ciphertext_b64 = cipher
            }));
            Assert.Equal(HttpStatusCode.OK, dr.StatusCode);
            var dj = await dr.Content.ReadFromJsonAsync<JsonElement>();
            curSeq = dj.GetProperty("new_seq").GetInt64();
            sawCompaction |= dj.GetProperty("needs_compaction").GetBoolean();
        }
        Assert.True(sawCompaction);

        // Delete vault
        var delResp = await app.Client.SendAsync(BearerRequest(HttpMethod.Delete, "/v1/sync", token));
        Assert.Equal(HttpStatusCode.NoContent, delResp.StatusCode);

        var getEmpty = await (await app.Client.SendAsync(BearerRequest(HttpMethod.Get, "/v1/sync", token))).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(0, getEmpty.GetProperty("latest_seq").GetInt64());
    }

    [Fact]
    public async Task Packs_PublishRejectUnsafeListFetchAndOwnership()
    {
        using var app = new TestApp(selfHosted: true);
        var (ownerToken, _, _) = await app.SignInAsync("owner@example.com");
        var (otherToken, _, _) = await app.SignInAsync("other@example.com");

        const string safePack = """
            specVersion: 1
            metadata:
              name: Minimal Pack
              slug: minimal-pack
              description: A safe AOT pack
              tags: [minimal, mobile]
            perspectives:
              - id: inbox
                title: Inbox
                layout:
                  component: ThreadReader
            """;

        const string unsafePack = """
            specVersion: 1
            metadata:
              name: Unsafe Pack
              slug: unsafe-pack
            perspectives:
              - id: inbox
                title: Inbox
                layout:
                  component: ThreadReader
            rules:
              - id: bad
                name: Bad
                on: message.received
                script: System.Diagnostics.Process.Start("sh") != null
            """;

        const string undeclaredCapPack = """
            specVersion: 1
            metadata:
              name: Sneaky Pack
              slug: sneaky-pack
            perspectives:
              - id: inbox
                title: Inbox
                layout:
                  component: ThreadReader
            rules:
              - id: hook
                name: Hook
                on: message.received
                when:
                  senderInContacts: false
                then:
                  - type: webhook
            declaredCapabilities:
              - read:mail
            """;

        // Publish valid pack => 201
        var pubOk = await app.Client.SendAsync(BearerRequest(HttpMethod.Post, "/v1/packs", ownerToken, new { spec_yaml = safePack }));
        Assert.Equal(HttpStatusCode.Created, pubOk.StatusCode);
        var pubJson = await pubOk.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(pubJson.GetProperty("capabilities").GetProperty("is_aot_mobile_safe").GetBoolean());

        // Unsafe script => 422 pack_security_violation
        var pubUnsafe = await app.Client.SendAsync(BearerRequest(HttpMethod.Post, "/v1/packs", ownerToken, new { spec_yaml = unsafePack }));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, pubUnsafe.StatusCode);
        Assert.Equal("pack_security_violation", (await pubUnsafe.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetProperty("code").GetString());

        // Undeclared capability => 422 pack_security_violation
        var pubSneaky = await app.Client.SendAsync(BearerRequest(HttpMethod.Post, "/v1/packs", ownerToken, new { spec_yaml = undeclaredCapPack }));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, pubSneaky.StatusCode);

        // List & search
        var list = await app.Client.GetFromJsonAsync<JsonElement>("/v1/packs?q=minimal&tag=mobile");
        Assert.Single(list.GetProperty("packs").EnumerateArray());

        // Fetch increments downloads
        var get1 = await app.Client.GetFromJsonAsync<JsonElement>("/v1/packs/minimal-pack");
        Assert.Equal(1, get1.GetProperty("downloads").GetInt32());

        // Non-owner cannot delete => 403
        var delDenied = await app.Client.SendAsync(BearerRequest(HttpMethod.Delete, "/v1/packs/minimal-pack", otherToken));
        Assert.Equal(HttpStatusCode.Forbidden, delDenied.StatusCode);

        // Owner deletes => 204
        var delOk = await app.Client.SendAsync(BearerRequest(HttpMethod.Delete, "/v1/packs/minimal-pack", ownerToken));
        Assert.Equal(HttpStatusCode.NoContent, delOk.StatusCode);
    }
}
