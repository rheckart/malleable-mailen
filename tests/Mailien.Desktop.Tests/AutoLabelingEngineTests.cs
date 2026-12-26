using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Mailien.AI;
using Mailien.Data;
using Mailien.Domain;
using Mailien.Domain.Contracts;
using Mailien.Providers;
using Mailien.Query;
using Mailien.Specs;
using Mailien.UI.Services;
using Microsoft.Extensions.AI;
using Xunit;

namespace Mailien.Desktop.Tests;

public sealed class AutoLabelingEngineTests
{
    sealed class StubHttpHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string? body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return handler(request, body);
        }
    }

    sealed class StubChatClient(Func<IReadOnlyList<ChatMessage>, string> responder, string modelId = "gemini-2.5-flash") : IChatClient
    {
        public int CallCount { get; private set; }
        public string? LastUserText { get; private set; }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            CallCount++;
            var list = messages.ToList();
            LastUserText = list.LastOrDefault(m => m.Role == ChatRole.User)?.Text;
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, responder(list))) { ModelId = modelId });
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var resp = await GetResponseAsync(messages, options, cancellationToken);
            yield return new ChatResponseUpdate(ChatRole.Assistant, resp.Text) { ModelId = resp.ModelId };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    sealed class StubDecisionsClient(Func<string, IReadOnlyDictionary<string, string>, string?, GeminiChoiceDecisionResult> responder, bool configured = true) : IGeminiDecisionsClient
    {
        public int CallCount { get; private set; }
        public bool IsConfigured => configured;

        public Task<GeminiChoiceDecisionResult> EvaluateChoiceAsync(
            string input,
            string instructions,
            IReadOnlyDictionary<string, string> criteria,
            string? model = null,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(responder(input, criteria, model));
        }
    }

    sealed class RecordingMailProvider(string kind, Action<AccountRecord, MailMutationRequest>? onMutate = null) : IMailProvider
    {
        public List<MailMutationRequest> Mutations { get; } = [];
        public string ProviderKind => kind;

        public Task<ProviderSyncResult> SyncAsync(AccountRecord account, string? cursor, CancellationToken ct = default) =>
            Task.FromResult(new ProviderSyncResult(account.Id, cursor, [], [], [], []));

        public Task<MessageRecord?> GetMessageAsync(AccountRecord account, string messageId, CancellationToken ct = default) =>
            Task.FromResult<MessageRecord?>(null);

        public Task<byte[]?> DownloadAttachmentAsync(AccountRecord account, string messageId, string attachmentId, CancellationToken ct = default) =>
            Task.FromResult<byte[]?>(null);

        public Task<string> SendMessageAsync(AccountRecord account, SendMessageRequest request, CancellationToken ct = default) =>
            Task.FromResult("sent-1");

        public Task ApplyMutationAsync(AccountRecord account, MailMutationRequest request, CancellationToken ct = default)
        {
            onMutate?.Invoke(account, request);
            Mutations.Add(request);
            return Task.CompletedTask;
        }

        public Task<bool> TestConnectionAsync(AccountRecord account, CancellationToken ct = default) => Task.FromResult(true);
    }

    [Fact]
    public async Task GeminiDecisionsClient_PostsGeminiDecision2Payload_AndParsesChoiceAndProbabilities()
    {
        Uri? capturedUri = null;
        string? capturedKey = null;
        string? capturedBody = null;

        using var handler = new StubHttpHandler((req, body) =>
        {
            capturedUri = req.RequestUri;
            capturedKey = req.Headers.GetValues("x-goog-api-key").Single();
            capturedBody = body;

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(/*lang=json,strict*/ """
                {
                  "answers": {
                    "label": {
                      "type": "choice",
                      "choice": "Finance/Receipts",
                      "confidence": 0.94,
                      "probabilities": {
                        "Finance/Receipts": 0.94,
                        "Work": 0.04,
                        "other": 0.02
                      }
                    }
                  },
                  "usage": {
                    "total_tokens": 120,
                    "total_input_tokens": 120,
                    "total_output_tokens": 0
                  }
                }
                """, Encoding.UTF8, "application/json")
            };
        });

        using var http = new HttpClient(handler);
        var client = new GeminiDecisionsClient(http, "gem-secret-key");

        var result = await client.EvaluateChoiceAsync(
            "From: Stripe\nSubject: Your receipt",
            "Pick best label",
            new Dictionary<string, string>
            {
                ["Finance/Receipts"] = "Email belongs in Finance/Receipts",
                ["Work"] = "Email belongs in Work",
                ["other"] = "No label fits"
            });

        Assert.Equal("https://generativelanguage.googleapis.com/v1beta/decisions", capturedUri?.ToString());
        Assert.Equal("gem-secret-key", capturedKey);
        Assert.Equal("Finance/Receipts", result.Choice);
        Assert.Equal(0.94, result.Confidence, 3);
        Assert.Equal(120, result.InputTokens);
        Assert.Equal("gemini-decision-2", result.Model);

        using var doc = JsonDocument.Parse(capturedBody!);
        Assert.Equal("gemini-decision-2", doc.RootElement.GetProperty("model").GetString());
        Assert.Equal("choice", doc.RootElement.GetProperty("questions").GetProperty("label").GetProperty("type").GetString());
    }

    [Fact]
    public async Task TwoStageClassifier_HandlesHighConfidence_LowConfidenceFallback_AndRejectsInventedLabels()
    {
        var labels = new List<UserLabelOption>
        {
            new("Label_1", "Finance/Receipts"),
            new("Label_2", "Other"), // tests catch-all collision avoidance -> "__other__"
            new("Label_3", "Work")
        };

        var prepared = TwoStageEmailLabelClassifier.PrepareCriteria(labels);
        Assert.Equal("__other__", prepared.CatchAllKey);
        Assert.Contains("__other__", prepared.Criteria.Keys);

        var msg = new MessageRecord(
            "m1", "a1", "t1",
            new EmailAddress("Stripe", "receipts@stripe.com"), [], [],
            "Your Stripe receipt", "Paid $15", "Paid $15 for subscription",
            DateTimeOffset.UtcNow, false, false, false, string.Empty, ["inbox"], [], []);

        // 1. Stage 1 high confidence (>= 0.7) -> does NOT call Stage 2 chat client
        var chat1 = new StubChatClient(_ => /*lang=json,strict*/ """{"label":"Work","reason":"unused"}""");
        var dec1 = new StubDecisionsClient((_, _, m) => new GeminiChoiceDecisionResult(
            "Finance/Receipts", 0.91,
            new Dictionary<string, double> { ["Finance/Receipts"] = 0.91, ["Work"] = 0.05, ["__other__"] = 0.04 },
            m ?? "gemini-decision-2", 100));
        var clf1 = new TwoStageEmailLabelClassifier(dec1, chat1);

        var res1 = await clf1.ClassifyAsync(msg, labels);
        Assert.Equal("decision", res1.Stage);
        Assert.Equal("Finance/Receipts", res1.LabelName);
        Assert.Equal("Label_1", res1.LabelId);
        Assert.Equal(0, chat1.CallCount);

        // 2. Stage 1 low confidence (< 0.7) -> falls back to Stage 2 chat client with top-3 candidates
        var chat2 = new StubChatClient(_ => /*lang=json,strict*/ """{"label":"Finance/Receipts","reason":"Receipt from Stripe"}""");
        var dec2 = new StubDecisionsClient((_, _, m) => new GeminiChoiceDecisionResult(
            "Finance/Receipts", 0.52,
            new Dictionary<string, double> { ["Finance/Receipts"] = 0.52, ["Work"] = 0.28, ["__other__"] = 0.20 },
            m ?? "gemini-decision-2", 100));
        var clf2 = new TwoStageEmailLabelClassifier(dec2, chat2);

        var res2 = await clf2.ClassifyAsync(msg, labels);
        Assert.Equal("fallback", res2.Stage);
        Assert.Equal("Finance/Receipts", res2.LabelName);
        Assert.Equal("Label_1", res2.LabelId);
        Assert.Equal(1, chat2.CallCount);
        Assert.Contains("decision_top_candidates", chat2.LastUserText ?? string.Empty);

        // 3. Stage 2 invents a non-existent label -> rejected cleanly as "none"
        var chat3 = new StubChatClient(_ => /*lang=json,strict*/ """{"label":"BrandNewInventedLabel","reason":"made up"}""");
        var dec3 = new StubDecisionsClient((_, _, m) => new GeminiChoiceDecisionResult(
            "__other__", 0.85,
            new Dictionary<string, double> { ["__other__"] = 0.85, ["Work"] = 0.15 },
            m ?? "gemini-decision-2", 100));
        var clf3 = new TwoStageEmailLabelClassifier(dec3, chat3);

        var res3 = await clf3.ClassifyAsync(msg, labels);
        Assert.Equal("none", res3.Stage);
        Assert.False(res3.HasLabel);
    }

    [Fact]
    public async Task WorkspaceRuleExecutionEngine_LabelsGmailAndFastmailIndependently_KeepsInbox_AndSkipsReprocessing()
    {
        await using var store = new LocalDbStore(":memory:");
        await store.InitializeAsync();

        var now = DateTimeOffset.UtcNow;
        var gmailAcct = new AccountRecord("gm1", "rob@gmail.com", "Rob Gmail", "gmail_oauth", null, "rob@gmail.com", true, now, now);
        var fastmailAcct = new AccountRecord("fm1", "rob@fastmail.com", "Rob Fastmail", "fastmail_jmap", "https://api.fastmail.com/jmap/session", "rob@fastmail.com", true, now, now);
        await store.UpsertAccountAsync(gmailAcct);
        await store.UpsertAccountAsync(fastmailAcct);

        await store.UpsertMailboxesAsync([
            new MailboxRecord("INBOX", "gm1", "INBOX", null, "inbox", 2, 2),
            new MailboxRecord("CATEGORY_UPDATES", "gm1", "CATEGORY_UPDATES", null, "category_updates", 1, 1),
            new MailboxRecord("Label_10", "gm1", "Receipts", null, null, 0, 0),
            new MailboxRecord("mb_inbox", "fm1", "Inbox", null, "inbox", 2, 2),
            new MailboxRecord("mb_fin", "fm1", "Finance", null, null, 0, 0),
            new MailboxRecord("mb_rec", "fm1", "Receipts", "mb_fin", null, 0, 0)
        ]);

        // Gmail: 1 unlabeled inbox message (will be classified), 1 already-labeled inbox message (must be skipped)
        // Fastmail: 1 unlabeled inbox message (will fall back to NONE), 1 unlabeled inbox message (will be labeled Finance/Receipts)
        await store.UpsertMessagesAsync([
            new MessageRecord("gm_m1", "gm1", "gm_t1", new EmailAddress("Stripe", "receipts@stripe.com"), [], [], "Receipt #1", "Paid $10", "Paid $10", now, false, false, false, "", ["inbox"], [], []),
            new MessageRecord("gm_m2", "gm1", "gm_t2", new EmailAddress("Alice", "alice@co.test"), [], [], "Already labeled", "Hi", "Hi", now.AddMinutes(-5), false, false, false, "", ["inbox", "Receipts"], [], []),
            new MessageRecord("fm_m1", "fm1", "fm_t1", new EmailAddress("Stripe", "receipts@stripe.com"), [], [], "Fastmail Receipt", "Paid $25", "Paid $25", now, false, false, false, "", ["inbox"], [], []),
            new MessageRecord("fm_m2", "fm1", "fm_t2", new EmailAddress("Random", "hi@unknown.test"), [], [], "Just saying hi", "Hey there", "Hey there", now.AddMinutes(-1), false, false, false, "", ["inbox"], [], [])
        ]);

        var gmailProv = new RecordingMailProvider("gmail_oauth");
        var fastmailProv = new RecordingMailProvider("fastmail_jmap");
        var syncEngine = new SyncEngine(store, [gmailProv, fastmailProv]);

        var decisions = new StubDecisionsClient((input, criteria, model) =>
        {
            if (input.Contains("Receipt", StringComparison.OrdinalIgnoreCase))
            {
                string key = criteria.Keys.First(k => k.Contains("Receipts", StringComparison.OrdinalIgnoreCase));
                return new GeminiChoiceDecisionResult(key, 0.93, new Dictionary<string, double> { [key] = 0.93, ["other"] = 0.07 }, model ?? "gemini-decision-2", 80);
            }
            return new GeminiChoiceDecisionResult("other", 0.88, new Dictionary<string, double> { ["other"] = 0.88 }, model ?? "gemini-decision-2", 80);
        });
        var chat = new StubChatClient(_ => /*lang=json,strict*/ """{"label":"NONE","reason":"Personal note, no label fits"}""");
        var classifier = new TwoStageEmailLabelClassifier(decisions, chat);

        var catalog = new StarterPackCatalog();
        Assert.True(catalog.TryGet("auto-label-inbox", out var pack) && pack is not null);
        var spec = WorkspaceSpecCodec.DeserializeYaml(pack.SpecYaml);

        using var engine = new WorkspaceRuleExecutionEngine(store, syncEngine, classifier);
        var report = await engine.ExecuteAsync(spec, new RuleExecutionOptions(Target: "desktop", FlushOutbox: true));

        Assert.Equal(2, report.TotalDecision);
        Assert.Equal(0, report.TotalFallback);
        Assert.Equal(1, report.TotalLeftUnlabeled);
        Assert.False(report.HasErrors);

        // Verify Gmail mutation sent Label_10 and kept inbox!
        var gmMut = Assert.Single(gmailProv.Mutations);
        Assert.Equal(MailMutationKind.AddLabel, gmMut.Kind);
        Assert.Equal("Label_10", gmMut.MailboxId);
        Assert.Equal("Receipts", gmMut.Label);
        var gmMsgAfter = await store.GetMessageAsync("gm_m1");
        Assert.Contains("inbox", gmMsgAfter!.Labels);
        Assert.Contains("Receipts", gmMsgAfter.Labels);

        // Verify Fastmail mutation sent mb_rec ("Finance/Receipts") and kept inbox!
        var fmMut = Assert.Single(fastmailProv.Mutations);
        Assert.Equal(MailMutationKind.AddLabel, fmMut.Kind);
        Assert.Equal("mb_rec", fmMut.MailboxId);
        Assert.Equal("Finance/Receipts", fmMut.Label);
        var fmMsgAfter = await store.GetMessageAsync("fm_m1");
        Assert.Contains("inbox", fmMsgAfter!.Labels);
        Assert.Contains("Finance/Receipts", fmMsgAfter.Labels);

        // Verify fm_m2 stayed unlabeled in inbox with mailien.auto_label annotation
        var fmNoneAfter = await store.GetMessageAsync("fm_m2");
        Assert.Contains("inbox", fmNoneAfter!.Labels);
        Assert.False(UserLabelResolver.HasUserLabels(fmNoneAfter.Labels));
        Assert.NotNull(await store.GetAnnotationAsync("message", "fm_m2", WorkspaceRuleExecutionEngine.AutoLabelAnnotationNamespace));

        // Second run must skip already-labeled AND previously-declined NONE messages (0 extra LLM calls!)
        int decisionsBefore = decisions.CallCount;
        int chatBefore = chat.CallCount;
        var report2 = await engine.ExecuteAsync(spec, new RuleExecutionOptions(Target: "desktop", FlushOutbox: true));
        Assert.Equal(decisionsBefore, decisions.CallCount);
        Assert.Equal(chatBefore, chat.CallCount);
        Assert.Equal(0, report2.TotalLabeled);
    }

    [Fact]
    public async Task QueryEngine_SupportsNegativeHasUserLabels_HasUnsubscribeFalse_AndQuotedLabelsWithSpaces()
    {
        await using var store = new LocalDbStore(":memory:");
        await store.InitializeAsync();
        using var query = new ReactiveQueryService(store);

        var now = DateTimeOffset.UtcNow;
        await store.UpsertAccountAsync(new AccountRecord("a1", "rob@example.com", "Rob", "fastmail_jmap", null, "rob@example.com", true, now, now));
        await store.UpsertMessagesAsync([
            new MessageRecord("m1", "a1", "t1", new EmailAddress("Alice", "alice@co.test"), [], [], "Unlabeled Inbox", "Hi", "Hi", now, false, false, false, "", ["inbox"], [], []),
            new MessageRecord("m2", "a1", "t2", new EmailAddress("News", "news@list.test"), [], [], "Newsletter", "Read", "Read", now.AddMinutes(-1), false, false, true, "", ["inbox", "Action Required"], [], [])
        ]);

        var unlabeled = await query.QueryThreadsAsync("in:inbox -has:userlabels");
        Assert.Equal(["t1"], [.. unlabeled.Select(t => t.Id)]);

        var labeled = await query.QueryThreadsAsync("in:inbox has:userlabels");
        Assert.Equal(["t2"], [.. labeled.Select(t => t.Id)]);

        var nonNewsletter = await query.QueryThreadsAsync("in:inbox has:unsubscribe:false");
        Assert.Equal(["t1"], [.. nonNewsletter.Select(t => t.Id)]);

        var spacedLabel = await query.QueryThreadsAsync("label:\"Action Required\"");
        Assert.Equal(["t2"], [.. spacedLabel.Select(t => t.Id)]);
    }

    [Fact]
    public async Task WorkspaceStateService_ComposesDisplayPackWithAutoLabelRulePack_AndPersistsAcrossRestart()
    {
        await using var store = new LocalDbStore(":memory:");
        await store.InitializeAsync();

        var state1 = new WorkspaceStateService(new StarterPackCatalog(), store);
        await state1.LoadPersistedRevisionsAsync();

        // Keep Classic Omamail display layout AND enable Auto-Label Inbox rules simultaneously.
        Assert.Equal("classic-omamail", state1.BaseSpec.Metadata.Slug);
        Assert.True(state1.SetOverlayPackEnabled("auto-label-inbox", true));
        await state1.FlushPersistenceAsync();

        Assert.Equal("classic-omamail", state1.ActiveSpec.Metadata.Slug);
        Assert.Equal(["mail", "calendar", "contacts"], [.. state1.ActiveSpec.Perspectives.Select(p => p.Id)]);
        Assert.Contains(state1.ActiveSpec.Rules, r => r.Id == "auto-classify-inbox");
        Assert.Contains(state1.ActiveSpec.Rules, r => r.Id == "quiet-evenings");

        // Switching display layout to Dev Triage preserves the enabled auto-label rule pack!
        Assert.True(state1.SwitchStarterPack("dev-triage"));
        await state1.FlushPersistenceAsync();

        Assert.Equal("dev-triage", state1.BaseSpec.Metadata.Slug);
        Assert.Equal(["triage", "security"], [.. state1.ActiveSpec.Perspectives.Select(p => p.Id)]);
        Assert.Contains(state1.ActiveSpec.Rules, r => r.Id == "auto-classify-inbox");
        Assert.Contains(state1.ActiveSpec.Rules, r => r.Id == "wake-for-outages");

        // Simulated restart reloads both the active display layout AND enabled rule pack from SQLite.
        var state2 = new WorkspaceStateService(new StarterPackCatalog(), store);
        await state2.LoadPersistedRevisionsAsync();

        Assert.Equal("dev-triage", state2.BaseSpec.Metadata.Slug);
        Assert.True(state2.IsOverlayPackEnabled("auto-label-inbox"));
        Assert.Contains(state2.ActiveSpec.Rules, r => r.Id == "auto-classify-inbox");
        _ = Assert.Single(state2.ActiveOverlayPacks);
        Assert.Equal("auto-label-inbox", state2.ActiveOverlayPacks[0].Slug);

        // Disabling the overlay removes its rules without touching the display layout.
        Assert.True(state2.SetOverlayPackEnabled("auto-label-inbox", false));
        await state2.FlushPersistenceAsync();
        Assert.DoesNotContain(state2.ActiveSpec.Rules, r => r.Id == "auto-classify-inbox");
        Assert.Equal("dev-triage", state2.BaseSpec.Metadata.Slug);
    }
}
