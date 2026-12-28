using System.Net;
using Mailien.AI;
using Mailien.Domain;
using Mailien.Intelligence;
using Mailien.Specs;
using Microsoft.Extensions.AI;
using Xunit;

namespace Mailien.Providers.Tests;

public sealed class IntelligenceTests
{
    static MessageRecord MakeMsg(
        string id = "m1",
        string fromName = "Sender",
        string fromEmail = "sender@example.org",
        string subject = "Hello",
        string body = "Hi there",
        string auth = "",
        bool hasUnsub = false,
        IReadOnlyList<AttachmentRecord>? attachments = null,
        IReadOnlyList<string>? linkHosts = null,
        int scamScore = 0) =>
        new(
            Id: id,
            AccountId: "a1",
            ThreadId: "t1",
            From: new EmailAddress(fromName, fromEmail),
            To: [new EmailAddress("Maya", "maya@fastmail.example")],
            Cc: [],
            Subject: subject,
            Snippet: body,
            BodyText: body,
            Date: DateTimeOffset.UtcNow,
            IsRead: false,
            IsStarred: false,
            HasListUnsubscribe: hasUnsub,
            AuthResults: auth,
            Labels: ["inbox"],
            Attachments: attachments ?? [],
            LinkHosts: linkHosts ?? [],
            LocalScamScore: scamScore);

    [Fact]
    public async Task HtmlEmailSanitizer_StripsXssAndBlocksRemoteImagesUnlessAllowlisted()
    {
        var sanitizer = new HtmlEmailSanitizer();
        const string dirty = """
            <div>
              <p onclick="alert(1)">Hello <a href="https://mailien.dev/docs">Docs</a></p>
              <a href="javascript:alert(2)">Bad JS</a>
              <a href="vbscript:msgbox(1)">Bad VB</a>
              <a href="data:text/html,<script>alert(3)</script>">Bad Data</a>
              <script>alert('xss')</script>
              <iframe src="https://evil.test/frame"></iframe>
              <object data="https://evil.test/obj"></object>
              <embed src="https://evil.test/emb">
              <img src="https://cdn.tracker.example/pixel.png" onerror="alert(4)" alt="px">
              <img src="data:image/svg+xml,<svg onload=alert(5)>">
            </div>
            """;

        var blocked = sanitizer.Sanitize(dirty, allowRemoteImages: false);
        Assert.DoesNotContain("<script", blocked.Html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<iframe", blocked.Html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<object", blocked.Html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<embed", blocked.Html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onclick", blocked.Html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onerror", blocked.Html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("javascript:", blocked.Html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("vbscript:", blocked.Html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("data:text/html", blocked.Html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("data:image/svg", blocked.Html, StringComparison.OrdinalIgnoreCase);
        Assert.True(blocked.HasBlockedRemoteImages);
        Assert.Contains("https://cdn.tracker.example/pixel.png", blocked.BlockedImageUrls);
        Assert.Contains("mailien.dev", blocked.LinkHosts);
        Assert.DoesNotContain(" src=\"https://cdn.tracker.example/pixel.png\"", blocked.Html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("data-blocked-src=\"https://cdn.tracker.example/pixel.png\"", blocked.Html, StringComparison.OrdinalIgnoreCase);

        var allowed = sanitizer.Sanitize(dirty, allowRemoteImages: true);
        Assert.False(allowed.HasBlockedRemoteImages);
        Assert.Contains("https://cdn.tracker.example/pixel.png", allowed.Html, StringComparison.OrdinalIgnoreCase);

        var store = new FakeLocalStore();
        await store.UpsertRemoteImageAllowEntryAsync(new RemoteImageAllowEntry("sender", "trusted@design.example", DateTimeOffset.UtcNow));
        var viaAllowlist = await sanitizer.SanitizeForSenderAsync(dirty, "trusted@design.example", "t1", store);
        Assert.False(viaAllowlist.HasBlockedRemoteImages);
    }

    [Fact]
    public async Task DomainIntelChecker_CachesInLocalStore_And_ExtractsRdapAndDns()
    {
        var store = new FakeLocalStore();
        int calls = 0;
        var handler = new MockHttpMessageHandler((req, _) =>
        {
            calls++;
            string url = req.RequestUri!.ToString();
            if (url.Contains("dns.json"))
                return MockHttpMessageHandler.JsonResponse(/*lang=json,strict*/ """{"services":[[["example","com"],["https://rdap.test/"]]]}""");
            if (url.Contains("/domain/fresh-burner.example"))
            {
                string recent = DateTimeOffset.UtcNow.AddDays(-5).ToString("O");
                return MockHttpMessageHandler.JsonResponse($$"""
                {
                  "events": [{"eventAction":"registration","eventDate":"{{recent}}"}],
                  "entities": [{"roles":["registrar"],"vcardArray":["vcard",[["fn",{},"text","Shady Registrar LLC"]]]}]
                }
                """);
            }
            return MockHttpMessageHandler.JsonResponse("{}", HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var dns = new StubDnsClient(new DnsProbeResult(true, false, ["mx.mailgun.org"], "v=spf1 include:mailgun.org ~all"));
        var checker = new DomainIntelChecker(store, http, dns, allowReservedDomains: true);

        var first = await checker.CheckDomainAsync("sub.fresh-burner.example");
        Assert.Equal("fresh-burner.example", first.Domain);
        Assert.InRange(first.AgeDays, 4, 6);
        Assert.Equal("Shady Registrar LLC", first.Registrar);
        Assert.True(first.HasMxRecord);
        Assert.False(first.HasWebRecord);
        Assert.Equal("mailgun", first.EspHint);
        Assert.Equal(2, calls);

        // Second lookup must hit ILocalStore cache with zero new HTTP requests.
        var second = await checker.CheckDomainAsync("fresh-burner.example");
        Assert.Equal(first, second);
        Assert.Equal(2, calls);

        // Multi-part suffix handling.
        Assert.Equal("bbc.co.uk", DomainIntelChecker.RegistrableDomain("mail.bbc.co.uk"));
        Assert.Equal("northstar", DomainIntelChecker.BrandStem("try-northstar-mail.com"));
    }

    [Fact]
    public async Task ScamShieldEngine_DetectsLookalike_AuthFail_Blocklist_And_AiEscalation()
    {
        var store = new FakeLocalStore();
        await store.UpsertContactsAsync([new ContactRecord("c1", "Clara Vance", ["clara@designworks.example"], ["Work"])]);
        await store.UpsertDomainIntelAsync(new DomainIntelRecord("designw0rks-billing.example", 4, "BurnerReg", true, false, "mailgun"));

        var fakeAi = new FakeChatClient(_ => new ChatResponse(
            new ChatMessage(ChatRole.Assistant, /*lang=json,strict*/ """{"verdict":"likely_scam","confidence":0.94,"red_flags":["impersonates Clara","requests gift cards"],"summary":"Likely CEO/colleague gift card scam."}"""))
        {
            ModelId = "test-model"
        });
        var analyzer = new ScamShieldAiAnalyzer(fakeAi);
        var engine = new ScamShieldEngine(store, aiAnalyzer: analyzer, options: new ScamShieldOptions(AiEscalationThreshold: 25));

        // 1. Display-name impersonation + auth failure + gift card + urgent phrasing + AI escalation.
        var phish = MakeMsg(
            id: "phish1",
            fromName: "Clara Vance",
            fromEmail: "clara@designw0rks-billing.example",
            subject: "Quick favor",
            body: "I'm in a meeting right now. Please kindly buy Apple gift cards and keep this confidential. See https://other-burner.example/pay",
            auth: "mx.test; spf=fail; dkim=fail; dmarc=fail",
            linkHosts: ["other-burner.example"]);

        var assessed = await engine.AssessMessageAsync(phish, allowRemoteAi: true);
        Assert.True(assessed.LocalScore >= 80);
        Assert.Contains(assessed.LocalFlags, f => f.Contains("DMARC", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(assessed.LocalFlags, f => f.Contains("gift card", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(assessed.AiVerdict);
        Assert.Equal("likely_scam", assessed.AiVerdict!.Verdict);
        Assert.Equal(1, fakeAi.CallCount);

        // 2. Persistent domain blocklist forces score 100 and user verdict "scam".
        await store.UpsertBlockedEntryAsync(new ScamBlockedEntry("domain", "badactor.test", "known scam", DateTimeOffset.UtcNow));
        Assert.True(await engine.IsBlockedAsync("phish@sub.badactor.test"));
        var blocked = await engine.AssessMessageAsync(MakeMsg(id: "b1", fromEmail: "phish@sub.badactor.test", subject: "Hi"));
        Assert.Equal(100, blocked.LocalScore);
        Assert.Equal("scam", blocked.UserVerdict);

        // 3. Trusted sender bypasses scoring.
        await store.UpsertTrustedSenderAsync(new ScamTrustedSender("friend@example.org", DateTimeOffset.UtcNow));
        var trusted = await engine.AssessMessageAsync(MakeMsg(id: "tr1", fromEmail: "friend@example.org", body: "buy a gift card for Sarah's birthday", auth: "spf=fail"));
        Assert.Equal(0, trusted.LocalScore);
        Assert.Equal("safe", trusted.UserVerdict);
    }

    [Fact]
    public void ScamShieldEngine_DetectsDeceptiveLinks_And_SiblingClusters()
    {
        var warnings = ScamShieldEngine.DetectDeceptiveLinks("""<a href="https://evil.example/login">https://bank.example/verify</a>""");
        _ = Assert.Single(warnings);

        var msg = MakeMsg(
            fromEmail: "hello@try-northstar-mail.example",
            body: "Check https://northstar-labs.example/info",
            linkHosts: ["northstar-labs.example"]);
        var doms = ScamShieldEngine.ExtractMessageDomains(msg, returnPath: "bounce@get-northstar-hq.example");
        Assert.True(doms.SiblingClusterDomains.Count >= 2);
    }

    [Fact]
    public async Task FirstPartyLenses_And_LensRuntime_EvaluateAndForkCleanly()
    {
        var runtime = new LensRuntime();

        // OTP lens
        var otpMsg = MakeMsg(id: "o1", subject: "Your verification code", body: "Use one-time code 482-913 to sign in. Order #998877 is unrelated.");
        var otpRes = await runtime.EvaluateAsync(BuiltInLenses.Otp.SpecYaml, otpMsg);
        Assert.True(otpRes.Matched);
        Assert.Equal("482913", otpRes.Fields["code"]);

        // OTP negative: order number / product name should not false-positive
        var nonOtp = MakeMsg(id: "o2", subject: "Claude Code invoice #123456", body: "Total $1234.56 for 2026.");
        Assert.False(BuiltInLenses.Otp.Evaluate(nonOtp).Matched);

        // OTP HTML-only 1Password verification email (empty BodyText)
        var htmlOtpMsg = MakeMsg(id: "o3", subject: "Your 1Password verification code", body: string.Empty) with
        {
            BodyHtml = "<div><style>.x{color:#123456}</style><p>Your 1Password verification code is <strong>482-913</strong>.</p></div>"
        };
        var htmlOtpRes = BuiltInLenses.Otp.Evaluate(htmlOtpMsg);
        Assert.True(htmlOtpRes.Matched);
        Assert.Equal("482913", htmlOtpRes.Fields["code"]);

        // OTP lens exposes both Copy code and Copy Code and Delete Email actions
        Assert.NotNull(BuiltInLenses.Otp.Spec.Card);
        Assert.Contains(BuiltInLenses.Otp.Spec.Card!.Actions, a => a.Label == "Copy code" && a.Action == "copy");
        Assert.Contains(BuiltInLenses.Otp.Spec.Card!.Actions, a => a.Label == "Copy Code and Delete Email" && a.Action == "copy_and_trash");

        // ICS invite lens
        string icsBody = "BEGIN:VEVENT\nUID:u1\nSUMMARY:Design Sync\nDTSTART:20261222T150000Z\nLOCATION:Room 9\nORGANIZER:mailto:clara@example.org\nEND:VEVENT";
        var icsMsg = MakeMsg(id: "i1", subject: "Invitation: Design Sync", body: icsBody, attachments: [new AttachmentRecord("a1", "invite.ics", "text/calendar", 100)]);
        var icsRes = await runtime.EvaluateAsync(BuiltInLenses.IcsInvite.SpecYaml, icsMsg);
        Assert.True(icsRes.Matched);
        Assert.Equal("Design Sync", icsRes.Fields["title"]);
        Assert.Equal("Room 9", icsRes.Fields["location"]);

        // Scam check lens
        var scamMsg = MakeMsg(id: "s1", subject: "Urgent", body: "Please buy an Apple gift card and keep this confidential", auth: "dmarc=fail");
        var scamRes = await runtime.EvaluateAsync(BuiltInLenses.ScamCheck.SpecYaml, scamMsg);
        Assert.True(scamRes.Matched);
        Assert.Equal("likely_scam", scamRes.Fields["risk_level"]);

        // Newsletter lens
        var newsMsg = MakeMsg(id: "n1", fromEmail: "digest@systemsweekly.example", subject: "Systems Weekly #214", body: "Click unsubscribe anytime", hasUnsub: true);
        var newsRes = await runtime.EvaluateAsync(BuiltInLenses.Newsletter.SpecYaml, newsMsg);
        Assert.True(newsRes.Matched);
        Assert.Equal("214", newsRes.Fields["issue"]);
        Assert.Equal("weekly", newsRes.Fields["cadence_hint"]);

        // Transactional email with footer "unsubscribe"/"manage preferences" but NO List-Unsubscribe header must NOT trigger Newsletter card
        var transactionalMsg = MakeMsg(id: "tx1", fromEmail: "billing@flywire.com", subject: "Payment Receipt", body: "Thank you for your payment. Manage preferences or unsubscribe from reminders.", hasUnsub: false);
        var txRes = await runtime.EvaluateAsync(BuiltInLenses.Newsletter.SpecYaml, transactionalMsg);
        Assert.False(txRes.Matched);

        // Every first-party lens emits valid YAML that users can Inspect & Fork into any workspace!
        foreach (var builtIn in BuiltInLenses.All)
        {
            var spec = WorkspaceSpecCodec.DeserializeYaml(builtIn.SpecYaml);
            spec.Perspectives.Add(new PerspectiveSpec
            {
                Id = "preview",
                Title = "Preview",
                Layout = new LayoutNode { Type = "component", Component = "ThreadReader" }
            });
            var validation = WorkspaceSpecValidator.Validate(spec);
            Assert.True(validation.IsValid, $"{builtIn.Id} YAML invalid: {string.Join("; ", validation.Errors)}");
        }

        // Forked custom Lens with RegexExtractor + sandboxed C# ExtractorScript
        const string forkedYaml = """
            specVersion: 1
            lenses:
              - id: custom.receipt-fork
                name: Receipt Total Fork
                annotationNamespace: receipt
                regexExtractors:
                  - field: order_id
                    source: subject
                    pattern: "#(\\d+)"
                    group: 1
                extractorScript: |
                  local m = Regex.MatchGroup(Message.BodyText, "\\$(\\d+\\.\\d{2})", 1)
                  if #m > 0 then Extract.Set("amount", m) end
            declaredCapabilities:
              - read:mail
              - write:annotations
            """;
        var forkedMsg = MakeMsg(id: "r1", subject: "Receipt #8842", body: "Amount paid: $49.00");
        var forkedRes = await runtime.EvaluateAsync(forkedYaml, forkedMsg);
        Assert.True(forkedRes.Matched);
        Assert.Equal("8842", forkedRes.Fields["order_id"]);
        Assert.Equal("49.00", forkedRes.Fields["amount"]);
    }

    sealed class StubDnsClient(DnsProbeResult result) : IDnsLookupClient
    {
        public Task<DnsProbeResult> ProbeAsync(string domain, CancellationToken ct = default) => Task.FromResult(result);
    }
}
