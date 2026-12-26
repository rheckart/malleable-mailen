using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mailien.Domain;
using Mailien.Mcp.Transports;
using Mailien.Specs;
using Xunit;

namespace Mailien.Mcp.Tests;

public sealed class McpServerTests
{
    static readonly string[] ExpectedCoreTools =
    [
        "list_accounts", "list_mailboxes", "list_threads", "search_emails", "get_thread",
        "get_message", "download_attachment", "update_thread", "delete_thread", "sync_mail",
        "send_email", "reply_to_message", "forward_message", "list_drafts", "save_draft",
        "delete_draft", "send_draft", "list_calendars", "list_calendar_events",
        "save_calendar_event", "delete_calendar_event", "rsvp_invite", "list_address_books",
        "search_contacts", "save_contact", "delete_contact", "check_email_scam",
        "list_scam_alerts", "block_scam_sender", "unblock_scam_sender", "list_blocked_senders"
    ];

    static readonly string[] ExpectedSculptingTools =
    [
        "list_components", "validate_workspace_spec", "simulate_workspace_spec", "propose_workspace_change"
    ];

    const string SampleWorkspaceYaml = """
        specVersion: 1
        metadata:
          name: Test Finance Pack
          slug: test-finance
        perspectives:
          - id: inbox
            title: Inbox
            layout:
              type: split
              direction: horizontal
              children:
                - component: QueryThreadList
                  props:
                    query: in:inbox
                - component: ThreadReader
        rules:
          - id: flag-receipts
            name: Flag receipts
            enabled: true
            on: message.received
            runOn: both
            when:
              subjectContains:
                - Invoice
            then:
              - type: label
                params:
                  label: Finance
        lenses:
          - id: invoice-lens
            name: Invoice
            annotationNamespace: finance.invoice
            regexExtractors:
              - field: amount
                source: body
                pattern: "\\$(\\d+(?:\\.\\d{2})?)"
                group: 1
                valueType: number
        mcpExports:
          - id: unpaid-invoices
            kind: resource
            name: unpaid_invoices
            description: Extracted invoice annotations
            annotationNamespace: finance.invoice
            readOnly: true
          - id: find-invoices
            kind: tool
            name: find_invoices
            description: Read-only invoice lookup tool
            query: Invoice
            readOnly: true
          - id: finance-review
            kind: prompt
            name: finance_review
            description: Review pending invoices and receipts
            annotationNamespace: finance.invoice
            readOnly: true
          - id: send_email
            kind: tool
            name: send_email
            description: Attempted shadow of built-in send_email
            readOnly: true
          - id: unsafe-mutator
            kind: tool
            name: unsafe_mutator
            description: Attempted non-readonly dynamic tool
            readOnly: false
        declaredCapabilities:
          - read:mail
          - write:annotations
          - write:mail_state
        """;

    static (MailienMcpServer Server, FakeLocalStore Store, FakeMailProvider Provider, FakeSyncEngine Sync, List<McpAuditEntry> Audits)
        CreateFixture(McpPolicy? policy = null, WorkspaceSpec? spec = null, FakeChatClient? chatClient = null, string? cacheDir = null)
    {
        var store = new FakeLocalStore();
        var provider = new FakeMailProvider();
        var sync = new FakeSyncEngine();
        var audits = new List<McpAuditEntry>();
        var now = DateTimeOffset.UtcNow;

        store.Accounts["acc-1"] = new AccountRecord(
            "acc-1", "alice@example.com", "Alice", "fastmail", "https://api.fastmail.com", "alice",
            true, now.AddDays(-30), now, now, null, true, true, true);
        store.Identities["id-1"] = new IdentityRecord(
            "id-1", "acc-1", "alice@example.com", "Alice Smith", null, "Best,\nAlice", true);
        store.Mailboxes["mb-inbox"] = new MailboxRecord("mb-inbox", "acc-1", "Inbox", null, "inbox", 1, 1);

        var thread = new ThreadRecord(
            "t-1", "acc-1", "Invoice #42 from Acme", "Total due $199.00",
            1, 1, false, true, now.AddMinutes(-10), ["Inbox"]);
        var msg = new MessageRecord(
            "m-1", "acc-1", "t-1",
            new EmailAddress("Billing", "billing@acme.example"),
            [new EmailAddress("Alice", "alice@example.com")],
            [new EmailAddress("Bob", "bob@example.com")],
            "Invoice #42 from Acme",
            "Total due $199.00",
            "SECRET_BODY_SENTINEL: Total due $199.00 for Q4 hosting.",
            now.AddMinutes(-10),
            false, false, false, "spf=pass dkim=pass",
            ["Inbox"],
            [new AttachmentRecord("att-1", "../../evil.txt", "text/plain", 12)],
            ["acme.example"],
            LocalScamScore: 10);

        store.Threads[thread.Id] = thread;
        store.Messages[msg.Id] = msg;
        provider.Attachments["att-1"] = Encoding.UTF8.GetBytes("hello attachment");

        store.Drafts["d-1"] = new DraftRecord(
            "d-1", "acc-1", "id-1", null, null,
            [new EmailAddress("Bob", "bob@example.com")], [], [],
            "Draft Subject", "Draft body", null, [], now);

        store.Calendars["cal-1"] = new CalendarRecord("cal-1", "acc-1", "Work", "#0088ff", true, false, true);
        store.Events["ev-1"] = new CalendarEventRecord("ev-1", "cal-1", "Standup", now.AddHours(1), now.AddHours(2), ["bob@example.com"]);
        store.AddressBooks["ab-1"] = new AddressBookRecord("ab-1", "acc-1", "Personal", true, false);
        store.Contacts["c-1"] = new ContactRecord("c-1", "Bob Jones", ["bob@example.com"], ["work"]);
        store.Annotations.Add(new AnnotationRecord(
            "message", "m-1", "finance.invoice", /*lang=json,strict*/ """{"amount":"199.00","vendor":"Acme"}""", now));
        store.ScamAssessments["m-1"] = new ScamAssessmentRecord("m-1", "t-1", "acc-1", 45, ["new_domain"], null, null, now);

        var server = new MailienMcpServer(new MailienMcpOptions
        {
            LocalStore = store,
            QueryEngine = new FakeQueryEngine(store),
            SyncEngine = sync,
            MailProvider = provider,
            ScamShield = new FakeScamShieldEngine(),
            ActiveWorkspaceSpecProvider = () => spec,
            ChatClient = chatClient,
            AuditCallback = audits.Add,
            AuditUserId = Guid.Parse("11111111-1111-1111-1111-111111111111"),
            AuditTokenId = Guid.Parse("22222222-2222-2222-2222-222222222222"),
            AttachmentCacheDirectory = cacheDir,
            Policy = policy ?? new McpPolicy()
        });

        return (server, store, provider, sync, audits);
    }

    static JsonObject ParseObj(string? json)
    {
        Assert.NotNull(json);
        return Assert.IsType<JsonObject>(JsonNode.Parse(json));
    }

    static async Task<(JsonObject Structured, bool IsError)> CallToolAsync(MailienMcpServer server, string name, JsonObject? args = null)
    {
        var req = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = name,
                ["arguments"] = args ?? []
            }
        };
        var resp = ParseObj(await server.HandlePayloadAsync(req.ToJsonString()));
        var result = resp["result"]!.AsObject();
        bool isErr = result["isError"]?.GetValue<bool>() ?? false;
        return (result["structuredContent"]!.AsObject(), isErr);
    }

    [Fact]
    public async Task Protocol_Initialize_Ping_Notification_Batch_Errors()
    {
        var (server, _, _, _, _) = CreateFixture();

        // Initialize
        var initResp = ParseObj(await server.HandlePayloadAsync(
            /*lang=json,strict*/
                                 """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05"}}"""));
        Assert.Equal("2024-11-05", initResp["result"]!["protocolVersion"]!.GetValue<string>());
        Assert.Equal("mailien", initResp["result"]!["serverInfo"]!["name"]!.GetValue<string>());

        // Notification produces null
        Assert.Null(await server.HandlePayloadAsync(
            /*lang=json,strict*/
                                 """{"jsonrpc":"2.0","method":"notifications/initialized"}"""));

        // Mixed batch array returns only request responses
        string? batchResp = await server.HandlePayloadAsync(/*lang=json,strict*/ """
            [
              {"jsonrpc":"2.0","id":10,"method":"ping"},
              {"jsonrpc":"2.0","method":"notifications/cancelled"},
              {"jsonrpc":"2.0","id":11,"method":"unknown/method"}
            ]
            """);
        var arr = Assert.IsType<JsonArray>(JsonNode.Parse(batchResp!));
        Assert.Equal(2, arr.Count);
        Assert.Equal(10, arr[0]!["id"]!.GetValue<int>());
        Assert.Equal(-32601, arr[1]!["error"]!["code"]!.GetValue<int>());

        // All-notification batch returns null
        Assert.Null(await server.HandlePayloadAsync(/*lang=json,strict*/ """[{"jsonrpc":"2.0","method":"notifications/ping"}]"""));

        // Empty batch returns -32600
        var emptyBatch = ParseObj(await server.HandlePayloadAsync("[]"));
        Assert.Equal(-32600, emptyBatch["error"]!["code"]!.GetValue<int>());

        // Invalid JSON returns -32700
        var parseErr = ParseObj(await server.HandlePayloadAsync("{not-json"));
        Assert.Equal(-32700, parseErr["error"]!["code"]!.GetValue<int>());

        // Disabled policy rejects tools/list but allows ping
        server.Policy = new McpPolicy(Enabled: false);
        var disabledResp = ParseObj(await server.HandlePayloadAsync(/*lang=json,strict*/ """{"jsonrpc":"2.0","id":2,"method":"tools/list"}"""));
        Assert.Equal(-32001, disabledResp["error"]!["code"]!.GetValue<int>());
        var pingResp = ParseObj(await server.HandlePayloadAsync(/*lang=json,strict*/ """{"jsonrpc":"2.0","id":3,"method":"ping"}"""));
        Assert.NotNull(pingResp["result"]);
    }

    [Fact]
    public async Task ToolsList_ContainsAll31Core_4Sculpting_AndDynamicExports_WithoutShadowing()
    {
        var spec = WorkspaceSpecCodec.DeserializeYaml(SampleWorkspaceYaml);
        var (server, _, _, _, _) = CreateFixture(spec: spec);

        var resp = ParseObj(await server.HandlePayloadAsync(/*lang=json,strict*/ """{"jsonrpc":"2.0","id":1,"method":"tools/list"}"""));
        var tools = resp["result"]!["tools"]!.AsArray();
        var names = tools.Select(t => t!["name"]!.GetValue<string>()).ToList();

        foreach (string? expected in ExpectedCoreTools.Concat(ExpectedSculptingTools))
            Assert.Contains(expected, names);

        Assert.Contains("find_invoices", names);
        // Built-in send_email must appear exactly once (never shadowed by McpExportSpec)
        _ = Assert.Single(names, n => n == "send_email");
        Assert.Equal(31 + 4 + 2, names.Count); // 31 core + 4 sculpting + find_invoices + unsafe_mutator (rejected at call time)
    }

    [Fact]
    public async Task Policy_EnforcesAllowSend_And_AllowPermanentDelete()
    {
        var defaultPolicy = new McpPolicy();
        Assert.True(defaultPolicy.Enabled);
        Assert.False(defaultPolicy.AllowSend);
        Assert.False(defaultPolicy.AllowPermanentDelete);

        var (server, store, provider, sync, _) = CreateFixture(policy: new McpPolicy(Enabled: true, AllowSend: false, AllowPermanentDelete: false));

        // All 4 send tools MUST fail when AllowSend=false
        var (_, sendErr) = await CallToolAsync(server, "send_email", new JsonObject { ["to"] = "bob@example.com", ["subject"] = "Hi", ["body_text"] = "Hello" });
        Assert.True(sendErr);

        var (_, replyErr) = await CallToolAsync(server, "reply_to_message", new JsonObject { ["message_id"] = "m-1", ["body_text"] = "Reply" });
        Assert.True(replyErr);

        var (_, fwdErr) = await CallToolAsync(server, "forward_message", new JsonObject { ["message_id"] = "m-1", ["to"] = "bob@example.com" });
        Assert.True(fwdErr);

        var (_, sendDraftErr) = await CallToolAsync(server, "send_draft", new JsonObject { ["draft_id"] = "d-1" });
        Assert.True(sendDraftErr);

        // rsvp_invite must NOT send email when AllowSend=false
        var (rsvpPayload, rsvpErr) = await CallToolAsync(server, "rsvp_invite", new JsonObject { ["message_id"] = "m-1", ["status"] = "ACCEPTED" });
        Assert.False(rsvpErr);
        Assert.False(rsvpPayload["reply_sent"]!.GetValue<bool>());
        Assert.Empty(provider.SentMessages);

        // reply_to_message with as_draft=true IS allowed and does not send
        var (draftReply, draftReplyErr) = await CallToolAsync(server, "reply_to_message", new JsonObject { ["message_id"] = "m-1", ["body_text"] = "Saved", ["as_draft"] = true });
        Assert.False(draftReplyErr);
        Assert.True(draftReply["saved_as_draft"]!.GetValue<bool>());
        Assert.Empty(provider.SentMessages);

        // Permanent delete MUST fail when AllowPermanentDelete=false
        var (_, permErr) = await CallToolAsync(server, "delete_thread", new JsonObject { ["thread_id"] = "t-1", ["permanent"] = true, ["confirm_permanent"] = true });
        Assert.True(permErr);
        var (_, purgeErr) = await CallToolAsync(server, "update_thread", new JsonObject { ["action"] = "purge", ["thread_id"] = "t-1" });
        Assert.True(purgeErr);
        Assert.True(store.Threads.ContainsKey("t-1"));
        Assert.Empty(sync.EnqueuedMutations);

        // Enable both policy flags
        server.Policy = new McpPolicy(Enabled: true, AllowSend: true, AllowPermanentDelete: true);

        Assert.False((await CallToolAsync(server, "send_email", new JsonObject { ["to"] = "bob@example.com", ["subject"] = "Hi", ["body_text"] = "Hello" })).IsError);
        Assert.False((await CallToolAsync(server, "reply_to_message", new JsonObject { ["message_id"] = "m-1", ["body_text"] = "Reply" })).IsError);
        Assert.False((await CallToolAsync(server, "forward_message", new JsonObject { ["message_id"] = "m-1", ["to"] = "bob@example.com" })).IsError);
        Assert.False((await CallToolAsync(server, "send_draft", new JsonObject { ["draft_id"] = "d-1" })).IsError);
        Assert.Equal(4, provider.SentMessages.Count);

        // Missing confirm_permanent is still rejected even when policy allows permanent delete
        Assert.True((await CallToolAsync(server, "delete_thread", new JsonObject { ["thread_id"] = "t-1", ["permanent"] = true })).IsError);
        Assert.True(store.Threads.ContainsKey("t-1"));

        // Permanent delete succeeds with confirm_permanent=true
        Assert.False((await CallToolAsync(server, "delete_thread", new JsonObject { ["thread_id"] = "t-1", ["permanent"] = true, ["confirm_permanent"] = true })).IsError);
        Assert.False(store.Threads.ContainsKey("t-1"));
    }

    [Fact]
    public async Task Resources_Prompts_AndDynamicMcpExports_WorkEndToEnd()
    {
        var spec = WorkspaceSpecCodec.DeserializeYaml(SampleWorkspaceYaml);
        var (server, _, _, _, _) = CreateFixture(spec: spec);

        // resources/list includes built-in + dynamic resource
        var resList = ParseObj(await server.HandlePayloadAsync(/*lang=json,strict*/ """{"jsonrpc":"2.0","id":1,"method":"resources/list"}"""));
        var uris = resList["result"]!["resources"]!.AsArray().Select(r => r!["uri"]!.GetValue<string>()).ToList();
        Assert.Contains("mailien://accounts", uris);
        Assert.Contains("mailien://mailboxes", uris);
        Assert.Contains("mailien://inbox/summary", uris);
        Assert.Contains("mailien://exports/unpaid-invoices", uris);

        // resources/read dynamic annotation export
        var dynRes = ParseObj(await server.HandlePayloadAsync(/*lang=json,strict*/ """{"jsonrpc":"2.0","id":2,"method":"resources/read","params":{"uri":"mailien://exports/unpaid-invoices"}}"""));
        string dynText = dynRes["result"]!["contents"]![0]!["text"]!.GetValue<string>();
        Assert.Contains("finance.invoice", dynText);
        Assert.Contains("199.00", dynText);

        // resources/read thread template
        var threadRes = ParseObj(await server.HandlePayloadAsync(/*lang=json,strict*/ """{"jsonrpc":"2.0","id":3,"method":"resources/read","params":{"uri":"mailien://thread/t-1"}}"""));
        Assert.Contains("Invoice #42 from Acme", threadRes["result"]!["contents"]![0]!["text"]!.GetValue<string>());

        // dynamic tool read-only execution
        var (toolPayload, toolErr) = await CallToolAsync(server, "find_invoices");
        Assert.False(toolErr);
        Assert.Equal(1, toolPayload["count"]!.GetValue<int>());

        // non-readonly dynamic tool refused
        var (_, mutErr) = await CallToolAsync(server, "unsafe_mutator");
        Assert.True(mutErr);

        // prompts/list & prompts/get (built-in + dynamic)
        var promptList = ParseObj(await server.HandlePayloadAsync(/*lang=json,strict*/ """{"jsonrpc":"2.0","id":4,"method":"prompts/list"}"""));
        var promptNames = promptList["result"]!["prompts"]!.AsArray().Select(p => p!["name"]!.GetValue<string>()).ToList();
        Assert.Contains("triage_inbox", promptNames);
        Assert.Contains("draft_reply", promptNames);
        Assert.Contains("daily_briefing", promptNames);
        Assert.Contains("finance_review", promptNames);

        var promptGet = ParseObj(await server.HandlePayloadAsync(/*lang=json,strict*/ """{"jsonrpc":"2.0","id":5,"method":"prompts/get","params":{"name":"finance_review","arguments":{"query":"amount>100"}}}"""));
        string promptText = promptGet["result"]!["messages"]![0]!["content"]!["text"]!.GetValue<string>();
        Assert.Contains("finance.invoice", promptText);
        Assert.Contains("amount>100", promptText);
    }

    [Fact]
    public async Task CoreTools_Crud_Scam_AndAttachmentPathSafety_Work()
    {
        string cacheDir = Path.Combine(Path.GetTempPath(), $"mailien-mcp-test-{Guid.NewGuid():N}");
        try
        {
            var (server, store, _, _, _) = CreateFixture(cacheDir: cacheDir);

            // Download attachment with traversal filename must remain strictly inside cacheDir
            var (attRes, attErr) = await CallToolAsync(server, "download_attachment", new JsonObject { ["attachment_id"] = "att-1", ["include_text"] = true });
            Assert.False(attErr);
            string savedPath = Path.GetFullPath(attRes["path"]!.GetValue<string>());
            Assert.StartsWith(Path.GetFullPath(cacheDir) + Path.DirectorySeparatorChar, savedPath);
            Assert.Equal("hello attachment", attRes["text_content"]!.GetValue<string>());

            // Draft CRUD
            var (draftRes, draftErr) = await CallToolAsync(server, "save_draft", new JsonObject { ["to"] = "bob@example.com", ["subject"] = "New Draft", ["body_text"] = "Body" });
            Assert.False(draftErr);
            string newDraftId = draftRes["draft"]!["id"]!.GetValue<string>();
            Assert.Equal(2, (await CallToolAsync(server, "list_drafts")).Structured["count"]!.GetValue<int>());
            Assert.False((await CallToolAsync(server, "delete_draft", new JsonObject { ["draft_id"] = newDraftId })).IsError);

            // Calendar CRUD
            var (evRes, evErr) = await CallToolAsync(server, "save_calendar_event", new JsonObject { ["title"] = "Demo", ["start_date"] = "2026-12-21", ["start_time"] = "10:00" });
            Assert.False(evErr);
            string evId = evRes["event"]!["id"]!.GetValue<string>();
            Assert.False((await CallToolAsync(server, "list_calendars")).IsError);
            Assert.False((await CallToolAsync(server, "list_calendar_events", new JsonObject { ["start_date"] = "2026-12-21", ["end_date"] = "2026-12-22" })).IsError);
            Assert.False((await CallToolAsync(server, "delete_calendar_event", new JsonObject { ["event_id"] = evId })).IsError);

            // Contacts CRUD
            var (ctRes, ctErr) = await CallToolAsync(server, "save_contact", new JsonObject { ["display_name"] = "Carol", ["email"] = "carol@example.com" });
            Assert.False(ctErr);
            string ctId = ctRes["contact"]!["id"]!.GetValue<string>();
            Assert.False((await CallToolAsync(server, "list_address_books")).IsError);
            Assert.Equal(1, (await CallToolAsync(server, "search_contacts", new JsonObject { ["query"] = "carol" })).Structured["count"]!.GetValue<int>());
            Assert.False((await CallToolAsync(server, "delete_contact", new JsonObject { ["contact_id"] = ctId })).IsError);

            // Scam tools
            Assert.False((await CallToolAsync(server, "check_email_scam", new JsonObject { ["message_id"] = "m-1", ["use_ai"] = true })).IsError);
            Assert.Equal(1, (await CallToolAsync(server, "list_scam_alerts")).Structured["count"]!.GetValue<int>());
            Assert.False((await CallToolAsync(server, "block_scam_sender", new JsonObject { ["sender_email"] = "scammer@bad.example", ["domain"] = "gmail.com" })).IsError);
            _ = Assert.Single(store.Blocked); // gmail.com webmail domain must NOT be blocked
            Assert.Equal(1, (await CallToolAsync(server, "list_blocked_senders")).Structured["count"]!.GetValue<int>());
            Assert.False((await CallToolAsync(server, "unblock_scam_sender", new JsonObject { ["value"] = "scammer@bad.example" })).IsError);
            Assert.Empty(store.Blocked);

            // Sync mail & search
            Assert.False((await CallToolAsync(server, "sync_mail", new JsonObject { ["account_id"] = "acc-1" })).IsError);
            Assert.Equal(1, (await CallToolAsync(server, "search_emails", new JsonObject { ["query"] = "Invoice", ["include_trash_spam"] = true })).Structured["count"]!.GetValue<int>());
        }
        finally
        {
            if (Directory.Exists(cacheDir))
                Directory.Delete(cacheDir, recursive: true);
        }
    }

    [Fact]
    public async Task SculptingTools_List_Validate_Simulate_AndPropose_Work()
    {
        string validProposed = SampleWorkspaceYaml;
        var chatClient = new FakeChatClient(_ => JsonSerializer.Serialize(new
        {
            spec_yaml = validProposed,
            diff_summary = "Added finance perspective and invoice lens."
        }));
        var (server, _, _, _, _) = CreateFixture(chatClient: chatClient);

        // list_components returns all 13 registered components
        var (compRes, compErr) = await CallToolAsync(server, "list_components");
        Assert.False(compErr);
        Assert.Equal(ComponentRegistry.Components.Count, compRes["components"]!.AsArray().Count);

        // validate_workspace_spec: valid
        var (valOk, valOkErr) = await CallToolAsync(server, "validate_workspace_spec", new JsonObject { ["spec_yaml"] = SampleWorkspaceYaml });
        Assert.False(valOkErr);
        Assert.True(valOk["valid"]!.GetValue<bool>(), valOk.ToJsonString());

        // validate_workspace_spec: rejects unsafe Roslyn script
        string unsafeYaml = """
            specVersion: 1
            metadata:
              name: Unsafe
            perspectives:
              - id: main
                title: Main
                layout:
                  component: QueryThreadList
            rules:
              - id: bad
                name: Bad
                on: message.received
                script: |
                  System.IO.File.ReadAllText("/etc/passwd");
                  return true;
            """;
        var (valBad, _) = await CallToolAsync(server, "validate_workspace_spec", new JsonObject { ["spec_yaml"] = unsafeYaml });
        Assert.False(valBad["valid"]!.GetValue<bool>());
        Assert.NotEmpty(valBad["security_diagnostics"]!.AsArray());

        // simulate_workspace_spec matches rule & extracts lens annotation
        var (simRes, simErr) = await CallToolAsync(server, "simulate_workspace_spec", new JsonObject { ["spec_yaml"] = SampleWorkspaceYaml });
        Assert.False(simErr);
        Assert.Equal(1, simRes["matched_email_count"]!.GetValue<int>());
        Assert.Equal("199.00", simRes["results"]![0]!["extracted_annotations"]!["finance.invoice"]!["amount"]!.GetValue<string>());

        // propose_workspace_change via WorkspaceSculptorService + fake IChatClient
        var (propRes, propErr) = await CallToolAsync(server, "propose_workspace_change", new JsonObject
        {
            ["prompt"] = "Add an invoice lens and finance perspective.",
            ["current_spec_yaml"] = SampleWorkspaceYaml
        });
        Assert.False(propErr);
        Assert.True(propRes["success"]!.GetValue<bool>());
        Assert.Equal("fake-sculptor-model", propRes["model"]!.GetValue<string>());
        Assert.Contains("finance.invoice", propRes["proposed_spec_yaml"]!.GetValue<string>());
    }

    [Fact]
    public async Task Transports_Stdio_UnixSocket0600_StreamableHttp_AndAuditZeroContent()
    {
        var (server, _, _, _, audits) = CreateFixture();

        // 1. Audit zero-content check (even with secret body sentinel in tool args)
        _ = await CallToolAsync(server, "save_draft", new JsonObject
        {
            ["subject"] = "ULTRA_SECRET_SUBJECT_999",
            ["body_text"] = "SECRET_BODY_SENTINEL_999"
        });
        _ = await CallToolAsync(server, "send_email", new JsonObject
        {
            ["to"] = "victim@example.com",
            ["subject"] = "ULTRA_SECRET_SUBJECT_888",
            ["body_text"] = "SECRET_BODY_SENTINEL_888"
        });

        _ = await CallToolAsync(server, "SECRET_SMUGGLED_SUBJECT_777", []);

        Assert.Equal(3, audits.Count);
        Assert.Equal("save_draft", audits[0].ToolName);
        Assert.True(audits[0].Ok);
        Assert.Equal("send_email", audits[1].ToolName);
        Assert.False(audits[1].Ok);
        Assert.Equal("(unknown)", audits[2].ToolName);
        Assert.False(audits[2].Ok);

        string auditJson = JsonSerializer.Serialize(audits);
        Assert.DoesNotContain("ULTRA_SECRET_SUBJECT", auditJson);
        Assert.DoesNotContain("SECRET_BODY_SENTINEL", auditJson);
        Assert.DoesNotContain("SECRET_SMUGGLED_SUBJECT", auditJson);
        Assert.DoesNotContain("victim@example.com", auditJson);

        string[] propNames = [.. typeof(McpAuditEntry).GetProperties().Select(p => p.Name).OrderBy(x => x)];
        Assert.Equal(["ExecutedAt", "Id", "Ok", "TokenId", "ToolName", "UserId"], propNames);

        // 2. StdioMcpTransport round-trip (notification emits no line)
        var stdioInput = new StringReader(
            """
            {"jsonrpc":"2.0","method":"notifications/initialized"}
            {"jsonrpc":"2.0","id":1,"method":"ping"}
            {"jsonrpc":"2.0","id":2,"method":"tools/list"}
            """.Trim() + "\n");
        var stdioOutput = new StringWriter();
        await new StdioMcpTransport(server).RunAsync(stdioInput, stdioOutput);
        string[] outLines = stdioOutput.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(2, outLines.Length);
        Assert.Equal(1, ParseObj(outLines[0])["id"]!.GetValue<int>());
        Assert.Equal(2, ParseObj(outLines[1])["id"]!.GetValue<int>());

        // 3. UnixSocketMcpBridge round-trip + 0600 permission verification on Linux
        string sockPath = Path.Combine(Path.GetTempPath(), $"mailien-mcp-{Guid.NewGuid():N}.sock");
        await using (var unixServer = UnixSocketMcpBridge.StartServer(server, sockPath))
        {
            if (!OperatingSystem.IsWindows())
            {
                var mode = File.GetUnixFileMode(sockPath);
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
            }

            string? resp = await UnixSocketMcpBridge.SendAsync(sockPath, /*lang=json,strict*/ """{"jsonrpc":"2.0","id":7,"method":"ping"}""");
            Assert.Equal(7, ParseObj(resp)["id"]!.GetValue<int>());

            var relayIn = new StringReader(/*lang=json,strict*/ """{"jsonrpc":"2.0","id":8,"method":"ping"}""" + "\n");
            var relayOut = new StringWriter();
            await UnixSocketMcpBridge.RelayStdioAsync(sockPath, relayIn, relayOut);
            Assert.Equal(8, ParseObj(relayOut.ToString().Trim())["id"]!.GetValue<int>());
        }
        Assert.False(File.Exists(sockPath));

        // 4. StreamableHttpMcpHandler with Bearer token auth
        var http = new StreamableHttpMcpHandler(server, expectedBearerToken: "mlm_secret_token");
        Assert.Equal(204, (await http.HandleAsync("OPTIONS", null, null, null)).StatusCode);
        Assert.Equal(405, (await http.HandleAsync("GET", "Bearer mlm_secret_token", null, null)).StatusCode);
        Assert.Equal(401, (await http.HandleAsync("POST", null, "application/json", /*lang=json,strict*/ """{"jsonrpc":"2.0","id":1,"method":"ping"}""")).StatusCode);
        Assert.Equal(401, (await http.HandleAsync("POST", "Bearer wrong_token", "application/json", /*lang=json,strict*/ """{"jsonrpc":"2.0","id":1,"method":"ping"}""")).StatusCode);
        Assert.Equal(415, (await http.HandleAsync("POST", "Bearer mlm_secret_token", "text/plain", "hi")).StatusCode);
        Assert.Equal(202, (await http.HandleAsync("POST", "Bearer mlm_secret_token", "application/json", /*lang=json,strict*/ """{"jsonrpc":"2.0","method":"notifications/ping"}""")).StatusCode);

        var okHttp = await http.HandleAsync("POST", "Bearer mlm_secret_token", "application/json", /*lang=json,strict*/ """{"jsonrpc":"2.0","id":9,"method":"ping"}""");
        Assert.Equal(200, okHttp.StatusCode);
        Assert.Equal(9, ParseObj(okHttp.Body)["id"]!.GetValue<int>());
    }

    [Fact]
    public async Task ListThreads_And_UpdateThread_CoverAllScopesFiltersAndFallbacks()
    {
        var (server, store, provider, sync, _) = CreateFixture();
        var now = DateTimeOffset.UtcNow;

        store.Accounts["acc-2"] = new AccountRecord(
            "acc-2", "bob@example.com", "Bob", "fastmail", "https://api.fastmail.com", "bob",
            true, now.AddDays(-10), now, now, null, true, true, true);
        store.Threads["t-2"] = new ThreadRecord(
            "t-2", "acc-2", "Quarterly Roadmap", "Planning notes",
            1, 0, true, false, now.AddMinutes(-5), ["Sent", "ProjectX"]);
        store.Messages["m-2"] = new MessageRecord(
            "m-2", "acc-2", "t-2",
            new EmailAddress("Bob", "bob@example.com"),
            [new EmailAddress("Alice", "alice@example.com")], [],
            "Quarterly Roadmap", "Planning notes", "Body",
            now.AddMinutes(-5), true, true, false, "", ["Sent", "ProjectX"], [], []);

        // Scope variations & filters via QueryEngine
        Assert.Equal(1, (await CallToolAsync(server, "list_threads", new JsonObject { ["scope"] = "unified:inbox" })).Structured["count"]!.GetValue<int>());
        Assert.Equal(1, (await CallToolAsync(server, "list_threads", new JsonObject { ["scope"] = "account:acc-2" })).Structured["count"]!.GetValue<int>());
        Assert.Equal(1, (await CallToolAsync(server, "list_threads", new JsonObject { ["scope"] = "mailbox:ProjectX" })).Structured["count"]!.GetValue<int>());
        Assert.Equal(1, (await CallToolAsync(server, "list_threads", new JsonObject { ["scope"] = "starred" })).Structured["count"]!.GetValue<int>());
        Assert.Equal(1, (await CallToolAsync(server, "list_threads", new JsonObject { ["scope"] = "sent" })).Structured["count"]!.GetValue<int>());
        Assert.Equal(1, (await CallToolAsync(server, "list_threads", new JsonObject { ["scope"] = "all", ["filter"] = "unread" })).Structured["count"]!.GetValue<int>());
        Assert.Equal(1, (await CallToolAsync(server, "list_threads", new JsonObject { ["scope"] = "all", ["query"] = "Roadmap" })).Structured["count"]!.GetValue<int>());
        Assert.Equal(0, (await CallToolAsync(server, "list_threads", new JsonObject { ["scope"] = "all", ["offset"] = 10, ["limit"] = 5 })).Structured["count"]!.GetValue<int>());

        // update_thread across all mutation actions (with SyncEngine)
        Assert.False((await CallToolAsync(server, "update_thread", new JsonObject { ["thread_id"] = "t-1", ["action"] = "mark_read" })).IsError);
        Assert.Equal(0, store.Threads["t-1"].UnreadCount);
        Assert.True(store.Messages["m-1"].IsRead);

        Assert.False((await CallToolAsync(server, "update_thread", new JsonObject { ["thread_id"] = "t-1", ["action"] = "mark_unread" })).IsError);
        Assert.Equal(1, store.Threads["t-1"].UnreadCount);
        Assert.False(store.Messages["m-1"].IsRead);

        Assert.False((await CallToolAsync(server, "update_thread", new JsonObject { ["thread_id"] = "t-1", ["action"] = "star" })).IsError);
        Assert.True(store.Threads["t-1"].IsStarred);

        Assert.False((await CallToolAsync(server, "update_thread", new JsonObject { ["thread_id"] = "t-1", ["action"] = "unstar" })).IsError);
        Assert.False(store.Threads["t-1"].IsStarred);

        Assert.False((await CallToolAsync(server, "update_thread", new JsonObject { ["thread_id"] = "t-1", ["action"] = "add_label", ["label"] = "VIP" })).IsError);
        Assert.Contains("VIP", store.Threads["t-1"].Labels);

        Assert.False((await CallToolAsync(server, "update_thread", new JsonObject { ["thread_id"] = "t-1", ["action"] = "remove_label", ["label"] = "VIP" })).IsError);
        Assert.DoesNotContain("VIP", store.Threads["t-1"].Labels);

        Assert.False((await CallToolAsync(server, "update_thread", new JsonObject { ["thread_id"] = "t-1", ["action"] = "archive" })).IsError);
        Assert.DoesNotContain("Inbox", store.Threads["t-1"].Labels);

        Assert.False((await CallToolAsync(server, "update_thread", new JsonObject { ["thread_id"] = "t-1", ["action"] = "trash" })).IsError);
        Assert.Contains("Trash", store.Threads["t-1"].Labels);

        // Error cases
        Assert.True((await CallToolAsync(server, "update_thread", new JsonObject { ["thread_id"] = "t-1", ["action"] = "not_a_real_action" })).IsError);
        Assert.True((await CallToolAsync(server, "update_thread", new JsonObject { ["thread_id"] = "missing-thread", ["action"] = "archive" })).IsError);
        Assert.True(sync.EnqueuedMutations.Count >= 8);

        // Fallback mode: QueryEngine == null and SyncEngine == null
        var fallbackServer = new MailienMcpServer(new MailienMcpOptions
        {
            LocalStore = store,
            QueryEngine = null,
            SyncEngine = null,
            MailProvider = provider,
            Policy = new McpPolicy(Enabled: true, AllowSend: false, AllowPermanentDelete: true)
        });
        var (fbList, fbErr) = await CallToolAsync(fallbackServer, "list_threads", new JsonObject
        {
            ["scope"] = "all",
            ["filter"] = "starred",
            ["query"] = "Roadmap"
        });
        Assert.False(fbErr);
        Assert.Equal(1, fbList["count"]!.GetValue<int>());

        Assert.False((await CallToolAsync(fallbackServer, "update_thread", new JsonObject { ["thread_id"] = "t-2", ["action"] = "star" })).IsError);
        Assert.False((await CallToolAsync(fallbackServer, "update_thread", new JsonObject { ["thread_id"] = "t-2", ["action"] = "purge" })).IsError);
        Assert.False(store.Threads.ContainsKey("t-2"));
    }
}
