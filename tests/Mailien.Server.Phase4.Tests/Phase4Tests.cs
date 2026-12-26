using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Mailien.Domain;
using Mailien.Scripting;
using Mailien.Scripting.Api;
using Mailien.Server.Auth;
using Mailien.Server.Automations;
using Mailien.Server.Config;
using Mailien.Server.Mailer;
using Mailien.Server.Store;
using Mailien.Specs;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Mailien.Server.Phase4.Tests;

public sealed class Phase4Tests
{
    static readonly string[] RwScopes = ["mcp:read", "mcp:write"];

    const string ValidPhase4SpecYaml = """
        specVersion: 1
        metadata:
          name: Phase 4 Server Pack
          slug: phase4-pack
          description: Tests server rules, lenses, cron, and MCP exports.
          version: 1.0.0
          author: Mailien
        perspectives:
          - id: inbox
            title: Inbox
            layout:
              component: QueryThreadList
              props:
                query: in:inbox
        rules:
          - id: srv-decl-urgent
            name: Flag urgent invoices
            enabled: true
            on: message.received
            runOn: server
            when:
              subjectContains:
                - Invoice
            then:
              - type: label
                params:
                  label: Finance
          - id: both-roslyn-github
            name: Tag merged PRs
            enabled: true
            on: message.received
            runOn: both
            script: |
              if (Message.FromDomain == "github.com" && Regex.IsMatch(Message.BodyText, @"Merged #\d+"))
              {
                  Actions.AddLabel("GitHub/Merged").Archive();
              }
          - id: desktop-only-rule
            name: Desktop notification only
            enabled: true
            on: message.received
            runOn: desktop
            when:
              subjectContains:
                - Invoice
            then:
              - type: notify_urgent
          - id: srv-cron-digest
            name: Weekday Morning Digest
            enabled: true
            on: schedule.cron
            runOn: server
            schedule: "0 9 * * 1-5"
            when:
              subjectContains:
                - Digest
            then:
              - type: label
                params:
                  label: Digest
          - id: desktop-cron-rule
            name: Desktop Only Cron
            enabled: true
            on: schedule.cron
            runOn: desktop
            schedule: "0 9 * * *"
            when:
              subjectContains:
                - IgnoreMe
            then:
              - type: notify
        lenses:
          - id: invoice-lens
            name: Invoice Lens
            annotationNamespace: finance.invoice
            regexExtractors:
              - field: amount
                source: body
                pattern: '\$(\d+(?:\.\d{2})?)'
                group: 1
                valueType: number
        mcpExports:
          - id: exp-resource
            kind: resource
            name: finance_inbox
            description: Open finance threads.
            query: label:Finance
            annotationNamespace: finance.invoice
            readOnly: true
          - id: exp-tool
            kind: tool
            name: lookup_invoices
            description: Lookup extracted invoice amounts.
            query: label:Finance
            annotationNamespace: finance.invoice
            readOnly: true
          - id: exp-prompt
            kind: prompt
            name: summarize_finance
            description: Summarize open invoices.
            query: label:Finance
            readOnly: true
        declaredCapabilities:
          - read:mail
          - write:mail_state
          - write:annotations
          - action:notify
        """;

    [Fact]
    public async Task Automations_PutAndGetSpec_ValidatesSecurityAndCapabilities()
    {
        await using var host = await Phase4TestHost.CreateAsync(selfHosted: true);
        var (user, jwt) = await host.CreateUserAndJwtAsync("alice@example.com");

        // Unauthenticated -> 401
        var unauth = await host.Client.GetAsync("/v1/automations/spec");
        Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);

        // Absent -> 404
        using var missingReq = AuthRequest(HttpMethod.Get, "/v1/automations/spec", jwt);
        var missingResp = await host.Client.SendAsync(missingReq);
        Assert.Equal(HttpStatusCode.NotFound, missingResp.StatusCode);

        // Invalid YAML -> 400
        using var badYaml = AuthJson(HttpMethod.Put, "/v1/automations/spec", jwt, new { spec_yaml = ": [not valid yaml" });
        var badYamlResp = await host.Client.SendAsync(badYaml);
        Assert.Equal(HttpStatusCode.BadRequest, badYamlResp.StatusCode);

        // Schema invalid (missing perspectives) -> 400
        using var badSchema = AuthJson(HttpMethod.Put, "/v1/automations/spec", jwt, new
        {
            spec_yaml = "specVersion: 1\nmetadata:\n  name: Empty\nperspectives: []\n"
        });
        var badSchemaResp = await host.Client.SendAsync(badSchema);
        Assert.Equal(HttpStatusCode.BadRequest, badSchemaResp.StatusCode);

        // Invalid cron expression -> 400
        const string badCronYaml = """
            specVersion: 1
            metadata:
              name: Bad Cron
            perspectives:
              - id: p1
                title: Inbox
                layout:
                  component: QueryThreadList
            rules:
              - id: r1
                name: Bad Cron
                on: schedule.cron
                runOn: server
                schedule: "not-a-cron"
                when:
                  subjectContains: ["hi"]
                then:
                  - type: archive
            """;
        using var badCron = AuthJson(HttpMethod.Put, "/v1/automations/spec", jwt, new { spec_yaml = badCronYaml });
        var badCronResp = await host.Client.SendAsync(badCron);
        Assert.Equal(HttpStatusCode.BadRequest, badCronResp.StatusCode);

        // Unsafe Roslyn script (System.IO.File) -> 422 automation_security_violation
        const string unsafeYaml = """
            specVersion: 1
            metadata:
              name: Unsafe
            perspectives:
              - id: p1
                title: Inbox
                layout:
                  component: QueryThreadList
            rules:
              - id: evil
                name: Read file
                on: message.received
                runOn: server
                script: |
                  var x = System.IO.File.ReadAllText("/etc/passwd");
                  if (x.Length > 0) Actions.Archive();
            """;
        using var unsafeReq = AuthJson(HttpMethod.Put, "/v1/automations/spec", jwt, new { spec_yaml = unsafeYaml });
        var unsafeResp = await host.Client.SendAsync(unsafeReq);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unsafeResp.StatusCode);
        var unsafeJson = await unsafeResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("automation_security_violation", unsafeJson.GetProperty("error").GetProperty("code").GetString());

        // Undeclared capability -> 422 automation_security_violation
        const string undeclaredYaml = """
            specVersion: 1
            metadata:
              name: Undeclared
            perspectives:
              - id: p1
                title: Inbox
                layout:
                  component: QueryThreadList
            rules:
              - id: labeler
                name: Labeler
                on: message.received
                runOn: server
                when:
                  subjectContains: ["test"]
                then:
                  - type: label
                    params:
                      label: Test
            declaredCapabilities:
              - read:mail
            """;
        using var undecReq = AuthJson(HttpMethod.Put, "/v1/automations/spec", jwt, new { spec_yaml = undeclaredYaml });
        var undecResp = await host.Client.SendAsync(undecReq);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, undecResp.StatusCode);
        var undecJson = await undecResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("automation_security_violation", undecJson.GetProperty("error").GetProperty("code").GetString());

        // Valid spec -> 200 and persisted
        using var validReq = AuthJson(HttpMethod.Put, "/v1/automations/spec", jwt, new { spec_yaml = ValidPhase4SpecYaml, enabled = true });
        var validResp = await host.Client.SendAsync(validReq);
        Assert.Equal(HttpStatusCode.OK, validResp.StatusCode);
        var validJson = await validResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(validJson.GetProperty("enabled").GetBoolean());
        Assert.Equal(3, validJson.GetProperty("server_rule_count").GetInt32());

        using var getReq = AuthRequest(HttpMethod.Get, "/v1/automations/spec", jwt);
        var getResp = await host.Client.SendAsync(getReq);
        Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);
        var getJson = await getResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("srv-decl-urgent", getJson.GetProperty("spec_yaml").GetString());
        Assert.NotEqual(Guid.Empty, user.Id);
    }

    [Fact]
    public async Task Automations_PutSpec_InactiveSubscription_Returns402()
    {
        await using var host = await Phase4TestHost.CreateAsync(selfHosted: false);
        var (_, jwt) = await host.CreateUserAndJwtAsync("free@example.com", status: "inactive", planTier: "free");

        using var req = AuthJson(HttpMethod.Put, "/v1/automations/spec", jwt, new { spec_yaml = ValidPhase4SpecYaml });
        var resp = await host.Client.SendAsync(req);
        Assert.Equal(HttpStatusCode.PaymentRequired, resp.StatusCode);
    }

    [Fact]
    public async Task Automations_Evaluate_RunsServerAndBothRules_SkipsDesktopOnly()
    {
        await using var host = await Phase4TestHost.CreateAsync(selfHosted: true);
        var (_, jwt) = await host.CreateUserAndJwtAsync("runner@example.com");

        using var putReq = AuthJson(HttpMethod.Put, "/v1/automations/spec", jwt, new { spec_yaml = ValidPhase4SpecYaml, enabled = true });
        Assert.Equal(HttpStatusCode.OK, (await host.Client.SendAsync(putReq)).StatusCode);

        using var evalReq = AuthJson(HttpMethod.Post, "/v1/automations/evaluate", jwt, new
        {
            messages = new object[]
            {
                new
                {
                    id = "m1",
                    subject = "Monthly Invoice #42",
                    body_text = "Total due is $199.50 today.",
                    from_name = "Billing",
                    from_email = "billing@vendor.example"
                },
                new
                {
                    id = "m2",
                    subject = "PR update",
                    body_text = "Merged #123 into main",
                    from_name = "GitHub",
                    from_email = "notifications@github.com"
                }
            }
        });
        var evalResp = await host.Client.SendAsync(evalReq);
        Assert.Equal(HttpStatusCode.OK, evalResp.StatusCode);
        var json = await evalResp.Content.ReadFromJsonAsync<JsonElement>();

        Assert.True(json.GetProperty("enabled").GetBoolean());
        Assert.Equal(0, json.GetProperty("runtime_errors").GetArrayLength());

        var evaluated = json.GetProperty("evaluated_rules").EnumerateArray().Select(x => x.GetString()).ToList();
        var skipped = json.GetProperty("skipped_rules").EnumerateArray().Select(x => x.GetString()).ToList();
        Assert.Contains("srv-decl-urgent", evaluated);
        Assert.Contains("both-roslyn-github", evaluated);
        Assert.Contains("desktop-only-rule", skipped);
        Assert.Contains("desktop-cron-rule", skipped);
        Assert.DoesNotContain("desktop-only-rule", evaluated);

        var results = json.GetProperty("results").EnumerateArray().ToList();
        Assert.Equal(2, results.Count);

        var m1 = results.Single(r => r.GetProperty("message_id").GetString() == "m1");
        var m1Matched = m1.GetProperty("matched_rules").EnumerateArray().Select(x => x.GetString()).ToList();
        Assert.Contains("srv-decl-urgent", m1Matched);
        Assert.DoesNotContain("desktop-only-rule", m1Matched);
        Assert.Equal(199.50m, m1.GetProperty("extracted_annotations").GetProperty("finance.invoice").GetProperty("amount").GetDecimal());

        var m2 = results.Single(r => r.GetProperty("message_id").GetString() == "m2");
        var m2Matched = m2.GetProperty("matched_rules").EnumerateArray().Select(x => x.GetString()).ToList();
        Assert.Contains("both-roslyn-github", m2Matched);
        var m2Actions = m2.GetProperty("planned_actions").EnumerateArray().Select(a => a.GetProperty("type").GetString()).ToList();
        Assert.Contains("label", m2Actions);
        Assert.Contains("archive", m2Actions);
    }

    [Fact]
    public void ServerRuleRunner_InfiniteLoop_AbortsOnBudget()
    {
        var spec = new WorkspaceSpec
        {
            SpecVersion = 1,
            Metadata = new SpecMetadata { Name = "Loop Test" },
            Perspectives =
            [
                new PerspectiveSpec
                {
                    Id = "p1",
                    Title = "Inbox",
                    Layout = new LayoutNode { Component = "QueryThreadList" }
                }
            ],
            Rules =
            [
                new RuleSpec
                {
                    Id = "infinite-loop",
                    Name = "Infinite Loop",
                    Enabled = true,
                    On = "message.received",
                    RunOn = "server",
                    Script = "while (true) { }"
                },
                new RuleSpec
                {
                    Id = "desktop-skip",
                    Name = "Skipped Desktop",
                    Enabled = true,
                    On = "message.received",
                    RunOn = "desktop",
                    When = new RuleConditionSpec { SubjectContains = ["hi"] },
                    Then = [new RuleActionSpec { Type = "archive" }]
                }
            ]
        };

        var runner = new ServerRuleRunner(new RoslynScriptCompiler(), maxTicks: 250, timeout: TimeSpan.FromMilliseconds(500));
        var now = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        var input = new ServerEvaluationInput(
            new MessageView("m1", "t1", "hi", "body", "body", new EmailAddressView("A", "a@example.com"), [], [], now, false, false, false, "", [], [], [], 0),
            new ThreadView("t1", "hi", 1, 1, false, []),
            new SenderView("a@example.com", "A", false, [], false),
            new DomainIntelView("example.com", 100, "Reg", true, true, ""),
            new CalendarView([], now),
            new UserView("me@example.com", "Me"));

        var result = runner.Evaluate(spec, [input], now);
        Assert.Contains("infinite-loop", result.EvaluatedRuleIds);
        Assert.Contains("desktop-skip", result.SkippedRuleIds);
        _ = Assert.Single(result.RuntimeErrors);
        Assert.Equal("MLNRUN_BUDGET", result.RuntimeErrors[0].Code);
        Assert.Empty(result.Results[0].MatchedRules);
        Assert.Empty(result.Results[0].PlannedActions);
    }

    [Fact]
    public async Task Jobs_ScheduleListDelete_EnforcesValidationAndOwnership()
    {
        await using var host = await Phase4TestHost.CreateAsync(selfHosted: true);
        var (_, jwtA) = await host.CreateUserAndJwtAsync("usera@example.com");
        var (_, jwtB) = await host.CreateUserAndJwtAsync("userb@example.com");
        var future = host.Time.GetUtcNow().AddMinutes(30);

        // Invalid kind -> 400
        using var badKind = AuthJson(HttpMethod.Post, "/v1/jobs/schedule", jwtA, new { kind = "bogus", run_at = future });
        Assert.Equal(HttpStatusCode.BadRequest, (await host.Client.SendAsync(badKind)).StatusCode);

        // Past run_at -> 400
        using var pastRun = AuthJson(HttpMethod.Post, "/v1/jobs/schedule", jwtA, new { kind = "snooze", run_at = host.Time.GetUtcNow().AddMinutes(-5) });
        Assert.Equal(HttpStatusCode.BadRequest, (await host.Client.SendAsync(pastRun)).StatusCode);

        // Payload > 64 KB -> 413
        string hugePayload = JsonSerializer.Serialize(new { data = new string('x', 65 * 1024) });
        using var tooBig = AuthJson(HttpMethod.Post, "/v1/jobs/schedule", jwtA, new { kind = "snooze", run_at = future, payload_json = hugePayload });
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await host.Client.SendAsync(tooBig)).StatusCode);

        // Invalid payload JSON -> 400
        using var badJson = AuthJson(HttpMethod.Post, "/v1/jobs/schedule", jwtA, new { kind = "snooze", run_at = future, payload_json = "{oops" });
        Assert.Equal(HttpStatusCode.BadRequest, (await host.Client.SendAsync(badJson)).StatusCode);

        // Valid create -> 201
        using var createReq = AuthJson(HttpMethod.Post, "/v1/jobs/schedule", jwtA, new
        {
            kind = "snooze",
            run_at = future,
            payload_json = /*lang=json,strict*/ """{"thread_id":"t-1"}"""
        });
        var createResp = await host.Client.SendAsync(createReq);
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        var created = await createResp.Content.ReadFromJsonAsync<JsonElement>();
        string jobId = created.GetProperty("id").GetString()!;
        Assert.Equal("pending", created.GetProperty("status").GetString());

        // List with status filter (user A sees 1, user B sees 0)
        using var listA = AuthRequest(HttpMethod.Get, "/v1/jobs?status=pending", jwtA);
        var jobsA = await (await host.Client.SendAsync(listA)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, jobsA.GetProperty("jobs").GetArrayLength());

        using var listB = AuthRequest(HttpMethod.Get, "/v1/jobs", jwtB);
        var jobsB = await (await host.Client.SendAsync(listB)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(0, jobsB.GetProperty("jobs").GetArrayLength());

        // User B deleting User A's job -> 403
        using var delB = AuthRequest(HttpMethod.Delete, $"/v1/jobs/{jobId}", jwtB);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.Client.SendAsync(delB)).StatusCode);

        // Unknown job -> 404
        using var delMissing = AuthRequest(HttpMethod.Delete, $"/v1/jobs/{Guid.NewGuid()}", jwtA);
        Assert.Equal(HttpStatusCode.NotFound, (await host.Client.SendAsync(delMissing)).StatusCode);

        // User A deleting own job -> 204
        using var delA = AuthRequest(HttpMethod.Delete, $"/v1/jobs/{jobId}", jwtA);
        Assert.Equal(HttpStatusCode.NoContent, (await host.Client.SendAsync(delA)).StatusCode);
    }

    [Fact]
    public async Task BackgroundAutomation_ProcessesDueJobsAndCronosSchedules()
    {
        var start = new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero); // Friday
        var next = BackgroundAutomationService.GetNextCronOccurrence("0 9 * * 1-5", start);
        Assert.Equal(new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero), next); // Monday 09:00 UTC

        var executor = new RecordingJobExecutor();
        await using var host = await Phase4TestHost.CreateAsync(selfHosted: true, startTime: start, executor: executor);
        var (user, jwt) = await host.CreateUserAndJwtAsync("cron@example.com");

        // Save spec containing weekday server cron rule + desktop cron rule
        using var putReq = AuthJson(HttpMethod.Put, "/v1/automations/spec", jwt, new { spec_yaml = ValidPhase4SpecYaml, enabled = true });
        Assert.Equal(HttpStatusCode.OK, (await host.Client.SendAsync(putReq)).StatusCode);

        var bg = host.App.Services.GetRequiredService<BackgroundAutomationService>();

        // Enqueue across Monday 09:00 UTC (deduplicated on repeat!)
        var windowEnd = new DateTimeOffset(2026, 12, 21, 9, 5, 0, TimeSpan.Zero);
        Assert.Equal(1, await bg.EnqueueDueCronRulesOnceAsync(start, windowEnd));
        Assert.Equal(0, await bg.EnqueueDueCronRulesOnceAsync(start, windowEnd));

        // Add one failing job
        var failJob = await host.Phase4Store.CreateJobAsync(
            user.Id, ScheduledJobKinds.Snooze, start.AddMinutes(1), /*lang=json,strict*/ """{"fail":true}""", start);

        // Advance clock past due jobs and process
        host.Time.AdvanceTo(windowEnd);
        int processed = await bg.ProcessDueJobsOnceAsync();
        Assert.Equal(2, processed);
        Assert.Equal(2, executor.SeenJobs.Count);

        var jobs = await host.Phase4Store.ListJobsAsync(user.Id);
        var cronJob = jobs.Single(j => j.Kind == ScheduledJobKinds.CronDigest);
        Assert.Equal("completed", cronJob.Status);

        var failed = jobs.Single(j => j.Id == failJob.Id);
        Assert.Equal("failed", failed.Status);
        Assert.Contains("boom", failed.LastError);
    }

    [Fact]
    public async Task RemoteMcp_TokensDynamicExportsPolicyAndZeroContentAudit()
    {
        await using var host = await Phase4TestHost.CreateAsync(selfHosted: true);
        var (_, jwtA) = await host.CreateUserAndJwtAsync("mcp-a@example.com");
        var (_, jwtB) = await host.CreateUserAndJwtAsync("mcp-b@example.com");

        // Save spec with resource, tool, and prompt MCP exports
        using var putReq = AuthJson(HttpMethod.Put, "/v1/automations/spec", jwtA, new { spec_yaml = ValidPhase4SpecYaml, enabled = true });
        Assert.Equal(HttpStatusCode.OK, (await host.Client.SendAsync(putReq)).StatusCode);

        // Mint read-only token (defaults: allow_send=false, allow_permanent_delete=false)
        using var roCreate = AuthJson(HttpMethod.Post, "/v1/mcp/tokens", jwtA, new { name = "ro-agent" });
        var roResp = await host.Client.SendAsync(roCreate);
        Assert.Equal(HttpStatusCode.Created, roResp.StatusCode);
        var roJson = await roResp.Content.ReadFromJsonAsync<JsonElement>();
        string roTokenId = roJson.GetProperty("id").GetString()!;
        string roPlain = roJson.GetProperty("token").GetString()!;
        Assert.StartsWith("mlm_", roPlain);
        Assert.False(roJson.GetProperty("allow_send").GetBoolean());
        Assert.False(roJson.GetProperty("allow_permanent_delete").GetBoolean());

        // Mint privileged token
        using var rwCreate = AuthJson(HttpMethod.Post, "/v1/mcp/tokens", jwtA, new
        {
            name = "rw-agent",
            scopes = RwScopes,
            allow_send = true,
            allow_permanent_delete = true,
            expires_in_days = 7
        });
        var rwJson = await (await host.Client.SendAsync(rwCreate)).Content.ReadFromJsonAsync<JsonElement>();
        string rwPlain = rwJson.GetProperty("token").GetString()!;

        // List tokens never returns hashes or plaintext tokens
        using var listTokReq = AuthRequest(HttpMethod.Get, "/v1/mcp/tokens", jwtA);
        string listTokRaw = await (await host.Client.SendAsync(listTokReq)).Content.ReadAsStringAsync();
        Assert.DoesNotContain("token_hash", listTokRaw);
        Assert.DoesNotContain(roPlain, listTokRaw);
        Assert.DoesNotContain(rwPlain, listTokRaw);

        // Invalid token -> 401
        using var badTok = AuthJson(HttpMethod.Post, "/mcp", "mlm_deadbeef", new { jsonrpc = "2.0", id = 1, method = "initialize" });
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.Client.SendAsync(badTok)).StatusCode);

        // initialize + tools/list + resources/list + resources/read + prompts/list + prompts/get
        var init = await CallMcpAsync(host.Client, roPlain, new { jsonrpc = "2.0", id = 1, method = "initialize" });
        Assert.Equal("mailien-cloud-mcp", init.GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString());

        var toolsList = await CallMcpAsync(host.Client, roPlain, new { jsonrpc = "2.0", id = 2, method = "tools/list" });
        var toolNames = toolsList.GetProperty("result").GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToList();
        Assert.Contains("list_server_automations", toolNames);
        Assert.Contains("evaluate_server_rules", toolNames);
        Assert.Contains("schedule_job", toolNames);
        Assert.Contains("list_jobs", toolNames);
        Assert.Contains("send_scheduled_email", toolNames);
        Assert.Contains("delete_permanent_stub", toolNames);
        Assert.Contains("lookup_invoices", toolNames); // Dynamic WorkspaceSpec.McpExports tool

        var resList = await CallMcpAsync(host.Client, roPlain, new { jsonrpc = "2.0", id = 3, method = "resources/list" });
        string resUri = resList.GetProperty("result").GetProperty("resources")[0].GetProperty("uri").GetString()!;
        Assert.Contains("exp-resource", resUri);

        var resRead = await CallMcpAsync(host.Client, roPlain, new { jsonrpc = "2.0", id = 4, method = "resources/read", @params = new { uri = resUri } });
        Assert.Contains("finance_inbox", resRead.GetProperty("result").GetProperty("contents")[0].GetProperty("text").GetString());

        var promptsList = await CallMcpAsync(host.Client, roPlain, new { jsonrpc = "2.0", id = 5, method = "prompts/list" });
        Assert.Equal("summarize_finance", promptsList.GetProperty("result").GetProperty("prompts")[0].GetProperty("name").GetString());

        var promptGet = await CallMcpAsync(host.Client, roPlain, new { jsonrpc = "2.0", id = 6, method = "prompts/get", @params = new { name = "summarize_finance" } });
        Assert.Contains("label:Finance", promptGet.GetProperty("result").GetProperty("messages")[0].GetProperty("content").GetProperty("text").GetString());

        // Dynamic tool call
        var dynCall = await CallMcpAsync(host.Client, roPlain, new { jsonrpc = "2.0", id = 7, method = "tools/call", @params = new { name = "lookup_invoices", arguments = new { } } });
        Assert.False(dynCall.GetProperty("result").GetProperty("isError").GetBoolean());

        // Policy enforcement on read-only token: send_scheduled_email, schedule_job(scheduled_send), delete_permanent_stub MUST fail
        string future = host.Time.GetUtcNow().AddHours(2).ToString("O");
        var sendDenied = await CallMcpAsync(host.Client, roPlain, new
        {
            jsonrpc = "2.0",
            id = 8,
            method = "tools/call",
            @params = new
            {
                name = "send_scheduled_email",
                arguments = new { run_at = future, payload_json = /*lang=json,strict*/ """{"body":"SUPER_SECRET_BODY_99","subject":"CONFIDENTIAL_SUBJECT_88"}""" }
            }
        });
        Assert.True(sendDenied.GetProperty("result").GetProperty("isError").GetBoolean());

        var schedSendDenied = await CallMcpAsync(host.Client, roPlain, new
        {
            jsonrpc = "2.0",
            id = 9,
            method = "tools/call",
            @params = new { name = "schedule_job", arguments = new { kind = "scheduled_send", run_at = future, payload_json = "{}" } }
        });
        Assert.True(schedSendDenied.GetProperty("result").GetProperty("isError").GetBoolean());

        var delDenied = await CallMcpAsync(host.Client, roPlain, new
        {
            jsonrpc = "2.0",
            id = 10,
            method = "tools/call",
            @params = new { name = "delete_permanent_stub", arguments = new { thread_id = "t-secret" } }
        });
        Assert.True(delDenied.GetProperty("result").GetProperty("isError").GetBoolean());

        // Direct JWT also defaults to least-privilege (allow_send=false)
        var jwtSendDenied = await CallMcpAsync(host.Client, jwtA, new
        {
            jsonrpc = "2.0",
            id = 11,
            method = "tools/call",
            @params = new { name = "send_scheduled_email", arguments = new { run_at = future, payload_json = "{}" } }
        });
        Assert.True(jwtSendDenied.GetProperty("result").GetProperty("isError").GetBoolean());

        // Privileged token succeeds for both send_scheduled_email and delete_permanent_stub
        var sendAllowed = await CallMcpAsync(host.Client, rwPlain, new
        {
            jsonrpc = "2.0",
            id = 12,
            method = "tools/call",
            @params = new
            {
                name = "send_scheduled_email",
                arguments = new { run_at = future, payload_json = /*lang=json,strict*/ """{"to":"private@secret.invalid","body":"SUPER_SECRET_BODY_99"}""" }
            }
        });
        Assert.False(sendAllowed.GetProperty("result").GetProperty("isError").GetBoolean());

        var delAllowed = await CallMcpAsync(host.Client, rwPlain, new
        {
            jsonrpc = "2.0",
            id = 13,
            method = "tools/call",
            @params = new { name = "delete_permanent_stub", arguments = new { thread_id = "t-1" } }
        });
        Assert.False(delAllowed.GetProperty("result").GetProperty("isError").GetBoolean());

        // Unrecognized tool name must NOT be smuggled into audit log
        var unknownTool = await CallMcpAsync(host.Client, roPlain, new
        {
            jsonrpc = "2.0",
            id = 14,
            method = "tools/call",
            @params = new { name = "SMUGGLED_SUBJECT_77", arguments = new { } }
        });
        Assert.Equal(-32602, unknownTool.GetProperty("error").GetProperty("code").GetInt32());

        // Malformed messages payload in evaluate_server_rules returns JSON-RPC -32602 (not HTTP 500)
        var malformedEval = await CallMcpAsync(host.Client, roPlain, new
        {
            jsonrpc = "2.0",
            id = 15,
            method = "tools/call",
            @params = new
            {
                name = "evaluate_server_rules",
                arguments = new { messages = new[] { new { local_scam_score = "not-an-int" } } }
            }
        });
        Assert.Equal(-32602, malformedEval.GetProperty("error").GetProperty("code").GetInt32());

        // Audit log zero-content check
        using var auditReq = AuthRequest(HttpMethod.Get, "/v1/mcp/audit", jwtA);
        string auditRaw = await (await host.Client.SendAsync(auditReq)).Content.ReadAsStringAsync();
        Assert.DoesNotContain("SUPER_SECRET_BODY_99", auditRaw);
        Assert.DoesNotContain("CONFIDENTIAL_SUBJECT_88", auditRaw);
        Assert.DoesNotContain("private@secret.invalid", auditRaw);
        Assert.DoesNotContain("t-secret", auditRaw);
        Assert.DoesNotContain("SMUGGLED_SUBJECT_77", auditRaw);
        Assert.DoesNotContain("arguments", auditRaw);

        var auditEntries = JsonElement.Parse(auditRaw).GetProperty("entries").EnumerateArray().ToList();
        Assert.True(auditEntries.Count >= 8);
        Assert.Contains(auditEntries, e => e.GetProperty("tool_name").GetString() == "(unknown)" && !e.GetProperty("ok").GetBoolean());
        Assert.Contains(auditEntries, e => e.GetProperty("tool_name").GetString() == "evaluate_server_rules" && !e.GetProperty("ok").GetBoolean());
        Assert.Contains(auditEntries, e => e.GetProperty("tool_name").GetString() == "lookup_invoices" && e.GetProperty("ok").GetBoolean());
        Assert.Contains(auditEntries, e => e.GetProperty("tool_name").GetString() == "send_scheduled_email" && !e.GetProperty("ok").GetBoolean());
        Assert.Contains(auditEntries, e => e.GetProperty("tool_name").GetString() == "send_scheduled_email" && e.GetProperty("ok").GetBoolean());
        Assert.Contains(auditEntries, e => e.GetProperty("tool_name").GetString() == "delete_permanent_stub" && !e.GetProperty("ok").GetBoolean());
        Assert.Contains(auditEntries, e => e.GetProperty("tool_name").GetString() == "delete_permanent_stub" && e.GetProperty("ok").GetBoolean());

        // Notification returns 202 with empty body
        using var notifReq = AuthJson(HttpMethod.Post, "/mcp", roPlain, new { jsonrpc = "2.0", method = "notifications/initialized" });
        Assert.Equal(HttpStatusCode.Accepted, (await host.Client.SendAsync(notifReq)).StatusCode);

        // User B cannot revoke User A's token -> 403
        using var revokeB = AuthRequest(HttpMethod.Delete, $"/v1/mcp/tokens/{roTokenId}", jwtB);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.Client.SendAsync(revokeB)).StatusCode);

        // User A revokes ro token -> 204, subsequent /mcp call -> 401
        using var revokeA = AuthRequest(HttpMethod.Delete, $"/v1/mcp/tokens/{roTokenId}", jwtA);
        Assert.Equal(HttpStatusCode.NoContent, (await host.Client.SendAsync(revokeA)).StatusCode);

        using var afterRevoke = AuthJson(HttpMethod.Post, "/mcp", roPlain, new { jsonrpc = "2.0", id = 99, method = "ping" });
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.Client.SendAsync(afterRevoke)).StatusCode);

        // Expired token rejected -> 401
        string expPlain = "mlm_expired_" + Guid.NewGuid().ToString("N");
        _ = await host.Phase4Store.CreateMcpTokenAsync(
            (await host.CloudStore.GetUserAndSubscriptionAsync(Guid.Parse(
                JsonElement.Parse(Encoding.UTF8.GetString(DecodePayload(jwtA))).GetProperty("sub").GetString()!))).User.Id,
            "expired",
            Ed25519KeyLoader.Sha256Bytes(expPlain),
            ["mcp:read"],
            false,
            false,
            host.Time.GetUtcNow().AddMinutes(-1),
            host.Time.GetUtcNow().AddHours(-1));
        using var expReq = AuthJson(HttpMethod.Post, "/mcp", expPlain, new { jsonrpc = "2.0", id = 100, method = "ping" });
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.Client.SendAsync(expReq)).StatusCode);
    }

    static async Task<JsonElement> CallMcpAsync(HttpClient client, string bearer, object payload)
    {
        using var req = AuthJson(HttpMethod.Post, "/mcp", bearer, payload);
        var resp = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        return await resp.Content.ReadFromJsonAsync<JsonElement>();
    }

    static HttpRequestMessage AuthRequest(HttpMethod method, string path, string token)
    {
        var req = new HttpRequestMessage(method, path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return req;
    }

    static HttpRequestMessage AuthJson(HttpMethod method, string path, string token, object body)
    {
        var req = AuthRequest(method, path, token);
        req.Content = JsonContent.Create(body);
        return req;
    }

    static byte[] DecodePayload(string jwt)
    {
        string part = jwt.Split('.')[1].Replace('-', '+').Replace('_', '/');
        switch (part.Length % 4)
        {
            case 2: part += "=="; break;
            case 3: part += "="; break;
            default:
                break;
        }
        return Convert.FromBase64String(part);
    }

    sealed class RecordingJobExecutor : IScheduledJobExecutor
    {
        public List<ScheduledJobRecord> SeenJobs { get; } = [];

        public Task ExecuteAsync(ScheduledJobRecord job, CancellationToken ct = default)
        {
            SeenJobs.Add(job);
            return job.PayloadJson.Contains("\"fail\":true", StringComparison.Ordinal)
                ? throw new InvalidOperationException("boom")
                : Task.CompletedTask;
        }
    }

    sealed class MutableTimeProvider(DateTimeOffset start) : TimeProvider
    {
        DateTimeOffset now = start;

        public override DateTimeOffset GetUtcNow() => now;
        public void AdvanceTo(DateTimeOffset target) => now = target;
    }

    sealed class Phase4TestHost : IAsyncDisposable
    {
        public WebApplication App { get; }
        public HttpClient Client { get; }
        public InMemoryCloudStore CloudStore { get; }
        public IPhase4Store Phase4Store { get; }
        public Ed25519JwtService Jwt { get; }
        public MutableTimeProvider Time { get; }

        Phase4TestHost(
            WebApplication app,
            InMemoryCloudStore cloudStore,
            IPhase4Store phase4Store,
            Ed25519JwtService jwt,
            MutableTimeProvider time)
        {
            App = app;
            Client = app.GetTestClient();
            CloudStore = cloudStore;
            Phase4Store = phase4Store;
            Jwt = jwt;
            Time = time;
        }

        public static async Task<Phase4TestHost> CreateAsync(
            bool selfHosted,
            DateTimeOffset? startTime = null,
            IScheduledJobExecutor? executor = null)
        {
            var time = new MutableTimeProvider(startTime ?? new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
            var jwtKey = Ed25519KeyLoader.GenerateKey();
            var cfg = new ServerConfig
            {
                SelfHosted = selfHosted,
                AllowOpenRegistration = true,
                JwtPrivateKey = jwtKey,
                AppBaseUrl = "http://localhost",
                WebBaseUrl = "http://localhost",
                DatabaseUrl = "Host=localhost;Database=test",
                SmtpMode = ServerConfig.SmtpModeLog
            };

            var cloudStore = new InMemoryCloudStore();
            var jwt = new Ed25519JwtService(jwtKey, cfg.AppBaseUrl, time);
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
            _ = builder.WebHost.UseTestServer();
            _ = builder.Services.AddSingleton(cfg);
            _ = builder.Services.AddSingleton<TimeProvider>(time);
            _ = builder.Services.AddSingleton<ICloudStore>(cloudStore);
            _ = builder.Services.AddSingleton<IAuthMailer>(new LogAuthMailer(NullLogger<LogAuthMailer>.Instance));
            _ = builder.Services.AddSingleton(jwt);
            _ = builder.Services.AddSingleton<RoslynScriptCompiler>();
            _ = builder.Services.AddSingleton(sp => new AuthEndpoints(
                cloudStore,
                sp.GetRequiredService<IAuthMailer>(),
                jwt,
                cfg,
                aiConfigured: false,
                time,
                NullLogger<AuthEndpoints>.Instance));
            if (executor is not null)
                _ = builder.Services.AddSingleton(executor);
            _ = builder.Services.AddPhase4Services(useInMemory: true);

            var app = builder.Build();
            var auth = app.Services.GetRequiredService<AuthEndpoints>();
            _ = app.MapPhase4Endpoints(auth);
            await app.StartAsync();

            return new Phase4TestHost(app, cloudStore, app.Services.GetRequiredService<IPhase4Store>(), jwt, time);
        }

        public async Task<(UserRecord User, string Jwt)> CreateUserAndJwtAsync(
            string email,
            string status = "active",
            string planTier = "pro_monthly")
        {
            var now = Time.GetUtcNow();
            var ch = await CloudStore.CreateAuthChallengeAsync(
                email,
                Ed25519KeyLoader.Sha256Bytes("123456"),
                Ed25519KeyLoader.Sha256Bytes("tok-" + email),
                now.AddMinutes(10));
            var (user, sub, _) = await CloudStore.VerifyAuthChallengeAsync(
                ch.Id,
                Ed25519KeyLoader.Sha256Bytes("123456"),
                null,
                5,
                Guid.NewGuid(),
                "test-device",
                Ed25519KeyLoader.Sha256Bytes("mlr_" + Guid.NewGuid().ToString("N")),
                now.AddDays(30),
                now);

            var desiredSub = sub with { Status = status, PlanTier = planTier, CurrentPeriodEnd = now.AddDays(30) };
            _ = await CloudStore.ApplyStripeWebhookEventAsync($"evt-{Guid.NewGuid():N}", "test", tx => tx.UpsertSubscriptionAsync(desiredSub));
            return (user, Jwt.SignAccessToken(user, desiredSub, now));
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await App.DisposeAsync();
        }
    }
}
