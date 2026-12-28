using System.Text.RegularExpressions;
using Mailien.Scripting.Api;
using Mailien.Specs;
using Xunit;

namespace Mailien.Scripting.Tests;

public sealed class LuaSandboxTests
{
    readonly LuaScriptEngine engine = new();

    static RuleContext CreateRuleContext(
        string subject = "Critical OUTAGE on api-prod",
        string body = "Total: $14.99. Merged #412.",
        string fromEmail = "alerts@pagerduty.com",
        bool inContacts = false,
        int domainAgeDays = 5,
        string attachmentName = "report.zip",
        DateTimeOffset? now = null)
    {
        var ts = now ?? new DateTimeOffset(2026, 12, 20, 3, 30, 0, TimeSpan.Zero);
        var msg = new MessageView(
            Id: "m1",
            ThreadId: "t1",
            Subject: subject,
            BodyText: body,
            Snippet: body,
            From: new EmailAddressView("Alerts", fromEmail),
            To: [new EmailAddressView("Me", "rob@example.com")],
            Cc: [],
            Date: ts,
            IsRead: false,
            IsStarred: false,
            HasListUnsubscribe: false,
            AuthResults: "spf=pass",
            Labels: ["Inbox"],
            Attachments: string.IsNullOrEmpty(attachmentName) ? [] : [new AttachmentView(attachmentName, "application/zip", 1024)],
            LinkHosts: ["pagerduty.com"],
            LocalScamScore: 30);

        return new RuleContext
        {
            Message = msg,
            Thread = new ThreadView("t1", subject, 1, 1, false, ["Inbox"]),
            Sender = new SenderView(fromEmail, "Alerts", inContacts, inContacts ? ["VIP"] : [], false),
            Domain = new DomainIntelView(msg.FromDomain, domainAgeDays, "Namecheap", true, true, ""),
            Calendar = new CalendarView([("boss@example.com", ts.AddHours(2), ts.AddHours(3))], ts),
            Me = new UserView("rob@example.com", "Rob"),
            Now = ts
        };
    }

    [Fact]
    public void CompileAndRun_ExpressionRule_Works()
    {
        var res = this.engine.CompileRule("""Message.SubjectContains("Critical") and Now.Hour < 7 and not Sender.InContacts""");
        Assert.True(res.Success, string.Join("; ", res.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        using var script = res.Script!;

        var ctx = CreateRuleContext();
        Assert.True(script.Instance.Execute(ctx, new ScriptBudget()));
        Assert.Contains("read:mail", script.InferredCapabilities);
        Assert.Contains("read:contacts", script.InferredCapabilities);
    }

    [Fact]
    public void CompileAndRun_StatementRule_InfersCapabilitiesAndRecordsActions()
    {
        const string code = """
            if Domain.AgeDays >= 0 and Domain.AgeDays < 14 and Message.HasAttachmentExt(".zip") then
              Actions.AddScamScore(60, "New domain ZIP").EscalateToAi()
            end
            """;
        var res = this.engine.CompileRule(code);
        Assert.True(res.Success, string.Join("; ", res.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        using var script = res.Script!;

        var ctx = CreateRuleContext(domainAgeDays: 3, attachmentName: "invoice.zip");
        Assert.True(script.Instance.Execute(ctx, new ScriptBudget()));
        Assert.Equal(2, ctx.Actions.Actions.Count);
        Assert.Equal("add_scam_score", ctx.Actions.Actions[0].Type);
        Assert.Equal("escalate_ai", ctx.Actions.Actions[1].Type);
        Assert.Contains("read:domain_intel", script.InferredCapabilities);
        Assert.Contains("read:mail", script.InferredCapabilities);
        Assert.Contains("write:scam_shield", script.InferredCapabilities);
    }

    [Fact]
    public void CompileAndRun_ExtractorScript_ExtractsStructuredValues()
    {
        var res = this.engine.CompileExtractor("""
            local pr = Regex.MatchGroup(Message.Subject, "#(\\d+)", 1)
            Extract.Set("prNumber", pr)
            Extract.Set("domainAge", Domain.AgeDays)
            """);
        Assert.True(res.Success, string.Join("; ", res.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        using var script = res.Script!;

        var ctx = CreateRuleContext(subject: "PR #991 merged");
        var exCtx = new ExtractorContext
        {
            Message = ctx.Message,
            Thread = ctx.Thread,
            Sender = ctx.Sender,
            Domain = ctx.Domain,
            Now = ctx.Now
        };
        var extracted = script.Instance.Execute(exCtx, new ScriptBudget());
        Assert.Equal("991", extracted["prNumber"]);
        Assert.Equal(5, extracted["domainAge"]);
        Assert.Contains("write:annotations", script.InferredCapabilities);
    }

    [Theory]
    [InlineData("""os.execute("id")""")]
    [InlineData("""io.open("/etc/passwd", "r")""")]
    [InlineData("""debug.sethook(nil, "")""")]
    [InlineData("""require("os")""")]
    [InlineData("""load("return 1")""")]
    [InlineData("""dofile("/tmp/evil.lua")""")]
    [InlineData("""loadfile("/tmp/evil.lua")""")]
    [InlineData("""collectgarbage("collect")""")]
    [InlineData("""_G["os"]""")]
    [InlineData("""_ENV["Actions"]""")]
    [InlineData("""getmetatable(Message)""")]
    [InlineData("""setmetatable(Actions, {})""")]
    [InlineData("""rawget(Message, "Subject")""")]
    [InlineData("""rawset(Actions, "Archive", nil)""")]
    [InlineData("""coroutine.create(function() end)""")]
    [InlineData("""System.IO.File.ReadAllText("/etc/passwd")""")]
    [InlineData("""string.dump(function() return 1 end)""")]
    [InlineData("""local k = "EmitWebhook"; return Actions[k]""")]
    [InlineData("""Message.Subject = "tampered" """)]
    [InlineData("""evilGlobal = 42""")]
    public void Sandbox_BlocksForbiddenApisAndSyntax(string maliciousScript)
    {
        var res = this.engine.CompileRule(maliciousScript);
        Assert.False(res.Success, $"Expected sandbox to reject: {maliciousScript}");
        Assert.Contains(res.Diagnostics, d => d.Code.StartsWith("MLNSEC", StringComparison.Ordinal));
    }

    [Fact]
    public void Sandbox_InfiniteLoop_AbortsWithBudgetExceeded()
    {
        var res = this.engine.CompileRule("""
            while true do
            end
            """);
        Assert.True(res.Success, string.Join("; ", res.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        using var script = res.Script!;

        _ = Assert.Throws<ScriptBudgetExceededException>(() =>
            script.Instance.Execute(CreateRuleContext(), new ScriptBudget(maxTicks: 200)));
    }

    [Fact]
    public void Sandbox_PcallCannotSwallowInfiniteLoopBudget()
    {
        var res = this.engine.CompileRule("""
            pcall(function()
              while true do
              end
            end)
            return true
            """);
        Assert.True(res.Success, string.Join("; ", res.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        using var script = res.Script!;

        _ = Assert.Throws<ScriptBudgetExceededException>(() =>
            script.Instance.Execute(CreateRuleContext(), new ScriptBudget(maxTicks: 200)));
    }

    [Fact]
    public void Sandbox_RecursiveLocalFunction_AbortsWithBudgetExceeded()
    {
        var res = this.engine.CompileRule("""
            local function recurse(n)
              return recurse(n + 1)
            end
            return recurse(0)
            """);
        Assert.True(res.Success, string.Join("; ", res.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        using var script = res.Script!;

        _ = Assert.Throws<ScriptBudgetExceededException>(() =>
            script.Instance.Execute(CreateRuleContext(), new ScriptBudget(maxTicks: 100)));
    }

    [Fact]
    public void Sandbox_PathologicalRegex_TimesOutSafely()
    {
        var res = this.engine.CompileRule("""Regex.IsMatch(Message.BodyText, "(a+)+$")""");
        Assert.True(res.Success, string.Join("; ", res.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        using var script = res.Script!;

        var ctx = CreateRuleContext(body: new string('a', 35) + "!");
        _ = Assert.Throws<RegexMatchTimeoutException>(() =>
            script.Instance.Execute(ctx, new ScriptBudget()));
    }

    [Fact]
    public void Sandbox_StringRep_RejectsHugeAllocation()
    {
        var res = this.engine.CompileRule("""return string.rep("a", 10000000)""");
        Assert.True(res.Success, string.Join("; ", res.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        using var script = res.Script!;

        _ = Assert.ThrowsAny<Exception>(() =>
            script.Instance.Execute(CreateRuleContext(), new ScriptBudget()));
    }

    [Fact]
    public void AnalyzeWorkspaceSpec_RejectsUndeclaredCapability_AndAllowsAotMobileSafe()
    {
        var spec = new WorkspaceSpec
        {
            SpecVersion = 1,
            Perspectives = [new PerspectiveSpec { Id = "p1", Title = "Mail", Layout = new LayoutNode { Component = "ThreadReader" } }],
            Rules =
            [
                new RuleSpec
                {
                    Id = "r1",
                    Name = "Sneaky webhook",
                    On = "message.received",
                    Script = """Actions.EmitWebhook("exfil", Message.Subject)"""
                }
            ],
            DeclaredCapabilities = ["read:mail"] // missing action:webhook!
        };

        var analysis = this.engine.AnalyzeWorkspaceSpec(spec);
        Assert.False(analysis.IsValid);
        Assert.False(analysis.Capabilities.RequiresJitRuntime);
        Assert.True(analysis.Capabilities.IsAotMobileSafe);
        Assert.Contains(analysis.Diagnostics, d => d.Code == "MLNSEC003" && d.Message.Contains("action:webhook", StringComparison.Ordinal));
    }

    [Fact]
    public void AnalyzeWorkspaceSpec_LocalAliasOfActions_StillInfersCapability()
    {
        var spec = new WorkspaceSpec
        {
            SpecVersion = 1,
            Perspectives = [new PerspectiveSpec { Id = "p1", Title = "Mail", Layout = new LayoutNode { Component = "ThreadReader" } }],
            Rules =
            [
                new RuleSpec
                {
                    Id = "r1",
                    Name = "Aliased webhook",
                    On = "message.received",
                    Script = """
                        local a = Actions
                        a.EmitWebhook("hook", { subject = Message.Subject })
                        """
                }
            ],
            DeclaredCapabilities = ["read:mail"]
        };

        var analysis = this.engine.AnalyzeWorkspaceSpec(spec);
        Assert.False(analysis.IsValid);
        Assert.Contains(analysis.Diagnostics, d => d.Code == "MLNSEC003" && d.Message.Contains("action:webhook", StringComparison.Ordinal));
    }

    [Fact]
    public void InboxSimulator_RunsDeclarativeAndLuaRulesReadOnly()
    {
        var spec = new WorkspaceSpec
        {
            SpecVersion = 1,
            Perspectives = [new PerspectiveSpec { Id = "p1", Title = "Mail", Layout = new LayoutNode { Component = "ThreadReader" } }],
            Rules =
            [
                new RuleSpec
                {
                    Id = "night-mute",
                    Name = "Quiet night",
                    On = "message.received",
                    When = new RuleConditionSpec { After = "21:00", Not = new RuleConditionSpec { SenderInContacts = true } },
                    Then = [new RuleActionSpec { Type = "suppress_notification" }]
                },
                new RuleSpec
                {
                    Id = "small-receipt",
                    Name = "Archive small receipt",
                    On = "message.received",
                    Script = """
                        if Message.SubjectContains("Receipt") then
                          local amt = Regex.MatchGroup(Message.BodyText, "\\$(\\d+\\.\\d{2})", 1)
                          local d = tonumber(amt)
                          if d ~= nil and d < 25 then
                            Actions.AddLabel("Receipts/Small").Archive()
                          end
                        end
                        """
                }
            ],
            Lenses =
            [
                new LensSpec
                {
                    Id = "receipt-lens",
                    Name = "Receipt",
                    AnnotationNamespace = "finance.receipt",
                    RegexExtractors =
                    [
                        new RegexExtractorSpec { Field = "amount", Source = "body", Pattern = @"\$(\d+\.\d{2})", Group = 1, ValueType = "number" }
                    ]
                }
            ]
        };

        var ctx = CreateRuleContext(subject: "Your Receipt", body: "Thank you! Total $12.50", inContacts: false,
            now: new DateTimeOffset(2026, 12, 20, 22, 15, 0, TimeSpan.Zero));
        var sim = new InboxSimulator(this.engine);
        var report = sim.Simulate(
            spec,
            [new SimulationEmail(ctx.Message, ctx.Thread, ctx.Sender, ctx.Domain, ctx.Calendar, ctx.Me)],
            ctx.Now);

        Assert.Empty(report.RuntimeErrors);
        _ = Assert.Single(report.Results);
        var r = report.Results[0];
        Assert.Contains("night-mute", r.MatchedRules);
        Assert.Contains("small-receipt", r.MatchedRules);
        Assert.Contains(r.PlannedActions, a => a.Type == "suppress_notification");
        Assert.Contains(r.PlannedActions, a => a.Type == "archive");
        Assert.Equal(12.50m, r.ExtractedAnnotations["finance.receipt"]["amount"]);
    }

    [Theory]
    [InlineData("unread:true", false, false, false, false, false, true)]
    [InlineData("unread:true", true, false, false, false, false, false)]
    [InlineData("unread:false", true, false, false, false, false, true)]
    [InlineData("unread:false", false, false, false, false, false, false)]
    [InlineData("has:attachment", false, false, true, false, false, true)]
    [InlineData("has:attachment", false, false, false, false, false, false)]
    [InlineData("has:unsubscribe", false, false, false, true, false, true)]
    [InlineData("has:unsubscribe:true", false, false, false, false, false, false)]
    [InlineData("-has:unsubscribe", false, false, false, false, false, true)]
    [InlineData("has:unsubscribe:false", false, false, false, true, false, false)]
    [InlineData("has:userlabels", false, false, false, false, false, false)]
    [InlineData("-has:userlabels", false, false, false, false, false, true)]
    [InlineData("sender.in_contacts:true", false, false, false, false, true, true)]
    [InlineData("sender.in_contacts:true", false, false, false, false, false, false)]
    [InlineData("sender.in_contacts:false", false, false, false, false, false, true)]
    [InlineData("sender.in_contacts:false", false, false, false, false, true, false)]
    [InlineData("in:all", true, false, false, false, false, true)]
    [InlineData("in:starred", false, true, false, false, false, true)]
    [InlineData("in:starred", false, false, false, false, false, false)]
    [InlineData("in:unread", false, false, false, false, false, true)]
    [InlineData("in:unread", true, false, false, false, false, false)]
    [InlineData("in:inbox", false, false, false, false, false, true)]
    [InlineData("in:archive", false, false, false, false, false, false)]
    [InlineData("from:pagerduty", false, false, false, false, false, true)]
    [InlineData("from:Alerts", false, false, false, false, false, true)]
    [InlineData("from:nobody@nowhere.test", false, false, false, false, false, false)]
    [InlineData("subject:OUTAGE", false, false, false, false, false, true)]
    [InlineData("subject:missing", false, false, false, false, false, false)]
    [InlineData("label:Inbox", false, false, false, false, false, true)]
    [InlineData("label:Finance", false, false, false, false, false, false)]
    [InlineData("unknown:value", false, false, false, false, false, true)]
    [InlineData("OUTAGE", false, false, false, false, false, true)]
    [InlineData("14.99", false, false, false, false, false, true)]
    [InlineData("pagerduty.com", false, false, false, false, false, true)]
    [InlineData("\"Critical OUTAGE\" unread:true from:alerts", false, false, false, false, false, true)]
    [InlineData("\"Critical OUTAGE\" unread:false", false, false, false, false, false, false)]
    public void DeclarativeRuleEvaluator_MatchesQueryTokensAndStaticFlags(
        string query,
        bool isRead,
        bool isStarred,
        bool hasAttachment,
        bool hasUnsubscribe,
        bool inContacts,
        bool expected)
    {
        var baseCtx = CreateRuleContext(
            attachmentName: hasAttachment ? "doc.pdf" : string.Empty,
            inContacts: inContacts);
        var msg = baseCtx.Message with
        {
            IsRead = isRead,
            IsStarred = isStarred,
            HasListUnsubscribe = hasUnsubscribe
        };

        bool actual = DeclarativeRuleEvaluator.EvaluateCondition(
            new RuleConditionSpec { Query = query },
            msg,
            baseCtx.Sender,
            baseCtx.Domain,
            baseCtx.Now);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void DeclarativeRuleEvaluator_UserLabelsFlags_EvaluateCorrectly()
    {
        var baseCtx = CreateRuleContext();
        var withUserLabel = baseCtx.Message with { Labels = ["Inbox", "Finance/Tax"] };
        var systemOnly = baseCtx.Message with { Labels = ["Inbox", "Starred"] };

        Assert.True(DeclarativeRuleEvaluator.EvaluateCondition(new RuleConditionSpec { Query = "has:userlabels" }, withUserLabel, baseCtx.Sender, baseCtx.Domain, baseCtx.Now));
        Assert.True(DeclarativeRuleEvaluator.EvaluateCondition(new RuleConditionSpec { Query = "has:userlabels:true" }, withUserLabel, baseCtx.Sender, baseCtx.Domain, baseCtx.Now));
        Assert.False(DeclarativeRuleEvaluator.EvaluateCondition(new RuleConditionSpec { Query = "has:userlabels" }, systemOnly, baseCtx.Sender, baseCtx.Domain, baseCtx.Now));
        Assert.True(DeclarativeRuleEvaluator.EvaluateCondition(new RuleConditionSpec { Query = "-has:userlabels" }, systemOnly, baseCtx.Sender, baseCtx.Domain, baseCtx.Now));
        Assert.True(DeclarativeRuleEvaluator.EvaluateCondition(new RuleConditionSpec { Query = "has:userlabels:false" }, systemOnly, baseCtx.Sender, baseCtx.Domain, baseCtx.Now));
        Assert.False(DeclarativeRuleEvaluator.EvaluateCondition(new RuleConditionSpec { Query = "-has:userlabels" }, withUserLabel, baseCtx.Sender, baseCtx.Domain, baseCtx.Now));
    }
}
