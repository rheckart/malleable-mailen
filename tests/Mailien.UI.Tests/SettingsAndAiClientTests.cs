using System.Net;
using System.Text;
using System.Text.Json;
using Bunit;
using Mailien.AI;
using Mailien.Data;
using Mailien.Desktop;
using Mailien.Providers;
using Mailien.UI.Components;
using Mailien.UI.Components.Widgets;
using Mailien.UI.Services;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Mailien.UI.Tests;

public sealed class SettingsAndAiClientTests : BunitContext
{
    sealed class StubHttpMessageHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> handler) : HttpMessageHandler
    {
        readonly Func<HttpRequestMessage, string?, HttpResponseMessage> handler = handler;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string? body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return this.handler(request, body);
        }
    }

    [Fact]
    public void SettingsModal_OpensViaButtonAndShortcut_NavigatesAllTabs_AndClosesOnEscape()
    {
        _ = Services.AddMailienUiServices();
        var cut = Render<MalleableShell>();

        // Open via topbar button
        cut.FindAll("button").First(b => b.TextContent.Trim() == "Settings").Click();
        Assert.NotNull(cut.Find(".mln-settings-modal"));
        Assert.Contains("Provider", cut.Find(".mln-settings-modal").TextContent, StringComparison.Ordinal);

        // Navigate all 4 tabs
        cut.Find("[data-settings-tab='accounts']").Click();
        Assert.Contains("Add Fastmail", cut.Find(".mln-settings-modal").TextContent, StringComparison.Ordinal);
        Assert.Contains("Add Gmail", cut.Find(".mln-settings-modal").TextContent, StringComparison.Ordinal);

        cut.Find("[data-settings-tab='cloud']").Click();
        Assert.Contains("Cloud Sync Server URL", cut.Find(".mln-settings-modal").TextContent, StringComparison.Ordinal);

        cut.Find("[data-settings-tab='security']").Click();
        Assert.Contains("mailien --mcp", cut.Find(".mln-settings-modal").TextContent, StringComparison.Ordinal);

        // Close on Escape
        cut.Find(".mln-shell").KeyDown(new KeyboardEventArgs { Key = "Escape" });
        Assert.Empty(cut.FindAll(".mln-settings-modal"));

        // Re-open via Ctrl+,
        cut.Find(".mln-shell").KeyDown(new KeyboardEventArgs { Key = ",", CtrlKey = true });
        Assert.NotNull(cut.Find(".mln-settings-modal"));
    }

    [Fact]
    public void MalleableShell_MobileMode_OpensThreadReaderOnTap_AndScopesDrawer()
    {
        _ = Services.AddMailienUiServices();
        var state = Services.GetRequiredService<WorkspaceStateService>();
        state.SetBreakpoint("mobile");

        var cut = Render<MalleableShell>();

        // Initially on mobile list view, reader overlay is closed even though first thread is selected
        Assert.Empty(cut.FindAll(".mln-mobile-reader"));
        Assert.NotEmpty(cut.FindAll(".mln-thread-row"));

        // Tapping a thread opens full-screen mobile reader with Back button
        cut.FindAll(".mln-thread-row")[0].Click();
        Assert.NotNull(cut.Find(".mln-mobile-reader"));
        Assert.NotNull(cut.Find(".mln-thread-reader"));

        // Clicking Back closes the reader and returns to the list
        cut.Find(".mln-mobile-reader-bar button").Click();
        Assert.Empty(cut.FindAll(".mln-mobile-reader"));

        // Opening Mailboxes drawer shows ScopeTreeWidget and selecting a scope closes it
        cut.Find("button[aria-label='Mailboxes']").Click();
        Assert.NotNull(cut.Find(".mln-mobile-drawer"));
        cut.FindAll(".mln-mobile-drawer .mln-scope-item").First(b => b.TextContent.Contains("Sent", StringComparison.Ordinal)).Click();
        Assert.Empty(cut.FindAll(".mln-mobile-drawer"));
        Assert.Equal("in:sent", state.SearchQuery);
    }

    [Fact]
    public void SettingsModal_CloudTab_SupportsSignInVerificationAndVaultSync()
    {
        _ = Services.AddMailienUiServices();
        var cut = Render<MalleableShell>();

        cut.FindAll("button").First(b => b.TextContent.Trim() == "Settings").Click();
        cut.Find("[data-settings-tab='cloud']").Click();

        // Send verification code
        cut.Find("#mln-cloud-email").Change("rob@example.com");
        cut.FindAll(".mln-settings-modal button").First(b => b.TextContent.Trim() == "Send Code").Click();
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find("#mln-cloud-code")));

        // Verify with OTP code and passphrase
        cut.Find("#mln-cloud-code").Change("123456");
        cut.Find("#mln-cloud-verify-pass").Change("correct-horse-battery-staple");
        cut.FindAll(".mln-settings-modal button").First(b => b.TextContent.Trim() == "Verify & Sync").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("rob@example.com", cut.Find(".mln-settings-modal").TextContent, StringComparison.Ordinal);
            Assert.Contains("Sync Vault Now", cut.Find(".mln-settings-modal").TextContent, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void SettingsModal_OnMobile_DoesNotCloseOnBackdropClickOrTyping_OnlyExplicitClose()
    {
        _ = Services.AddMailienUiServices();
        var state = Services.GetRequiredService<WorkspaceStateService>();
        state.SetBreakpoint("mobile");

        var cut = Render<MalleableShell>();
        cut.FindAll(".mln-mobile-nav-btn").First(b => b.TextContent.Trim() == "Settings").Click();
        Assert.NotNull(cut.Find(".mln-settings-modal"));

        // Clicking backdrop or pressing keys inside modal must not close it on mobile
        cut.Find(".mln-modal-backdrop").Click();
        Assert.NotNull(cut.Find(".mln-settings-modal"));

        cut.Find(".mln-settings-modal").KeyDown(new KeyboardEventArgs { Key = "Escape" });
        Assert.NotNull(cut.Find(".mln-settings-modal"));

        // Explicit Close button closes the modal
        cut.FindAll(".mln-settings-modal .mln-modal-header button").First(b => b.TextContent.Trim() == "Close").Click();
        Assert.Empty(cut.FindAll(".mln-settings-modal"));
    }

    [Fact]
    public async Task LocalDesktopSettingsService_StoresSecretsOnlyInSecretStore_AndHotSwapsSculptorWithoutRestart()
    {
        await using var store = new LocalDbStore(":memory:");
        await store.InitializeAsync();
        var secrets = new InMemorySecretStore();
        var configurable = new ConfigurableChatClient();
        var syncEngine = new SyncEngine(store, []);
        var settingsService = new LocalDesktopSettingsService(store, secrets, configurable, syncEngine);

        _ = Services.AddSingleton(configurable);
        _ = Services.AddSingleton<IChatClient>(configurable);
        _ = Services.AddSingleton<ISettingsService>(settingsService);
        _ = Services.AddMailienUiServices();

        var sculptorCut = Render<AiSculptorDrawerWidget>();
        Assert.Contains("Configure AI Client", sculptorCut.Markup, StringComparison.Ordinal);
        Assert.Equal("unconfigured", sculptorCut.Find("[data-ai-status]").GetAttribute("data-ai-status"));

        const string secretKey = "sk-super-secret-test-key-999";
        await settingsService.SaveAiConfigAsync(
            new AiClientConfig(AiProviderKind.OpenAi, "gpt-4.1-mini", "https://api.openai.com/v1", Enabled: true),
            apiKeyOverride: secretKey);

        // Hot-swap updates sculptor immediately without restart
        sculptorCut.WaitForAssertion(() =>
        {
            Assert.Equal("ready", sculptorCut.Find("[data-ai-status]").GetAttribute("data-ai-status"));
            Assert.Contains("gpt-4.1-mini", sculptorCut.Markup, StringComparison.Ordinal);
        });

        // Verify secret exists ONLY in ISecretStore and never in SQLite settings
        Assert.Equal(secretKey, await secrets.GetAsync(LocalDesktopSettingsService.AiSecretKey(AiProviderKind.OpenAi)));
        var rawValues = await store.ExecuteReadAsync(async (conn, ct) =>
        {
            var list = new List<string>();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT key, value FROM settings;";
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                list.Add($"{reader.GetString(0)}={reader.GetString(1)}");
            return list;
        });
        Assert.Contains(rawValues, v => v == "ai.provider=openai");
        Assert.DoesNotContain(rawValues, v => v.Contains(secretKey, StringComparison.Ordinal));

        // Verify cold reload restores active client from SQLite + Secret Store
        using var reloadedClient = new ConfigurableChatClient();
        var reloadedSettings = new LocalDesktopSettingsService(store, secrets, reloadedClient, syncEngine);
        await reloadedSettings.LoadAndApplySavedAiConfigAsync();
        Assert.True(reloadedClient.IsConfigured);
        Assert.Equal(AiProviderKind.OpenAi, reloadedClient.CurrentConfig.Provider);

        // Verify account secrets also stay in ISecretStore only
        var acct = await settingsService.AddAccountAsync(new UiAddAccountRequest("rob@fastmail.com", "Rob", "jmap", "fmu1-secret-token", "https://api.fastmail.com/jmap/session"));
        Assert.Equal("fmu1-secret-token", await secrets.GetAsync(LocalDesktopSettingsService.AccountJmapTokenKey(acct.Id)));
        await settingsService.RemoveAccountAsync(acct.Id);
        Assert.Null(await secrets.GetAsync(LocalDesktopSettingsService.AccountJmapTokenKey(acct.Id)));
    }

    [Fact]
    public async Task ConfigurableChatClient_TestConnection_SupportsGeminiOpenAiAnthropicAndOllama()
    {
        var seenRequests = new List<(Uri Uri, string? Body, string? GoogKey, string? Bearer, string? AnthropicKey, string? AnthropicVersion)>();
        using var handler = new StubHttpMessageHandler((req, body) =>
        {
            seenRequests.Add((
                req.RequestUri!,
                body,
                req.Headers.TryGetValues("x-goog-api-key", out var g) ? g.FirstOrDefault() : null,
                req.Headers.Authorization?.ToString(),
                req.Headers.TryGetValues("x-api-key", out var a) ? a.FirstOrDefault() : null,
                req.Headers.TryGetValues("anthropic-version", out var v) ? v.FirstOrDefault() : null));

            string json = req.RequestUri!.Host switch
            {
                "generativelanguage.googleapis.com" => JsonSerializer.Serialize(new
                {
                    candidates = new[] { new { content = new { parts = new[] { new { text = /*lang=json,strict*/ "{\"pong\":true}" } } } } },
                    usageMetadata = new { promptTokenCount = 5, candidatesTokenCount = 3 }
                }),
                "api.anthropic.com" => JsonSerializer.Serialize(new
                {
                    content = new[] { new { type = "text", text = /*lang=json,strict*/ "{\"pong\":true}" } },
                    usage = new { input_tokens = 11, output_tokens = 7 }
                }),
                _ => JsonSerializer.Serialize(new
                {
                    choices = new[] { new { message = new { content = /*lang=json,strict*/ "{\"pong\":true}" } } },
                    usage = new { prompt_tokens = 6, completion_tokens = 4 }
                })
            };

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });

        using var client = new ConfigurableChatClient(() => new HttpClient(handler, disposeHandler: false));

        var gemini = await client.TestConnectionAsync(new AiClientConfig(AiProviderKind.Gemini, "gemini-2.5-flash", "", true), "gem-key");
        Assert.True(gemini.Ok);

        var openai = await client.TestConnectionAsync(new AiClientConfig(AiProviderKind.OpenAi, "gpt-4.1-mini", "", true), "oa-key");
        Assert.True(openai.Ok);

        var anthropic = await client.TestConnectionAsync(new AiClientConfig(AiProviderKind.Anthropic, "claude-sonnet-4-20250514", "", true), "ant-key");
        Assert.True(anthropic.Ok);

        var ollama = await client.TestConnectionAsync(new AiClientConfig(AiProviderKind.Ollama, "qwen2.5:7b", "", true), null);
        Assert.True(ollama.Ok);

        Assert.Equal("gem-key", seenRequests[0].GoogKey);
        Assert.Equal("Bearer oa-key", seenRequests[1].Bearer);
        Assert.DoesNotContain("data_collection", seenRequests[1].Body ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal("ant-key", seenRequests[2].AnthropicKey);
        Assert.Equal("2023-06-01", seenRequests[2].AnthropicVersion);
        Assert.Null(seenRequests[3].Bearer);
        Assert.DoesNotContain("data_collection", seenRequests[3].Body ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnthropicChatClient_SeparatesSystemPrompt_AndParsesUsageTokens()
    {
        string? capturedBody = null;
        string? capturedApiKey = null;
        string? capturedVersion = null;
        Uri? capturedUri = null;

        using var handler = new StubHttpMessageHandler((req, body) =>
        {
            capturedUri = req.RequestUri;
            capturedBody = body;
            capturedApiKey = req.Headers.GetValues("x-api-key").Single();
            capturedVersion = req.Headers.GetValues("anthropic-version").Single();

            string responseJson = JsonSerializer.Serialize(new
            {
                content = new[] { new { type = "text", text = /*lang=json,strict*/ "{\"verdict\":\"safe\"}" } },
                usage = new { input_tokens = 21, output_tokens = 9 }
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
            };
        });

        using var http = new HttpClient(handler);
        using var anthropic = new AnthropicChatClient(http, "ant-secret", "claude-sonnet-4-20250514", "https://api.anthropic.com");

        var response = await anthropic.GetResponseAsync(
        [
            new ChatMessage(ChatRole.System, "Return JSON only."),
            new ChatMessage(ChatRole.User, "Hello")
        ],
        new ChatOptions { Temperature = 0.2f });

        Assert.Equal("https://api.anthropic.com/v1/messages", capturedUri?.ToString());
        Assert.Equal("ant-secret", capturedApiKey);
        Assert.Equal("2023-06-01", capturedVersion);
        Assert.Equal(/*lang=json,strict*/ "{\"verdict\":\"safe\"}", response.Text);
        Assert.Equal(21, response.Usage?.InputTokenCount);
        Assert.Equal(9, response.Usage?.OutputTokenCount);
        Assert.Equal(30, response.Usage?.TotalTokenCount);

        using var doc = JsonDocument.Parse(capturedBody!);
        Assert.Equal("Return JSON only.", doc.RootElement.GetProperty("system").GetString());
        _ = Assert.Single(doc.RootElement.GetProperty("messages").EnumerateArray());
    }

    [Fact]
    public async Task GeminiChatClient_NormalizesInteractionsBaseUrl_UsesThinkingLevelForGemini3_AndSkipsThoughtParts()
    {
        Uri? capturedUri = null;
        string? capturedBody = null;

        using var handler = new StubHttpMessageHandler((req, body) =>
        {
            capturedUri = req.RequestUri;
            capturedBody = body;

            string responseJson = /*lang=json,strict*/ """
            {
              "candidates": [{
                "content": {
                  "parts": [
                    { "thought": true, "text": "internal reasoning" },
                    { "text": "{\"ping\":true}" }
                  ]
                }
              }],
              "usageMetadata": { "promptTokenCount": 8, "candidatesTokenCount": 4 }
            }
            """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
            };
        });

        using var http = new HttpClient(handler);
        using var gemini = new GeminiChatClient(
            http,
            "gem-key",
            "gemini-3.5-flash-lite",
            "https://generativelanguage.googleapis.com/v1beta/interactions?alt=sse");

        var resp = await gemini.GetResponseAsync([new ChatMessage(ChatRole.User, /*lang=json,strict*/ "{\"ping\":true}")]);
        Assert.Equal("https://generativelanguage.googleapis.com/v1beta/models/gemini-3.5-flash-lite:generateContent", capturedUri?.ToString());
        Assert.Equal(/*lang=json,strict*/ "{\"ping\":true}", resp.Text);

        using var doc = JsonDocument.Parse(capturedBody!);
        var thinking = doc.RootElement.GetProperty("generationConfig").GetProperty("thinkingConfig");
        Assert.Equal("minimal", thinking.GetProperty("thinkingLevel").GetString());
        Assert.False(thinking.TryGetProperty("thinkingBudget", out _));
    }
}
