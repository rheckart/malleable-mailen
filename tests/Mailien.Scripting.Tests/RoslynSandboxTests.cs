using Mailien.Scripting;
using Mailien.Scripting.Api;
using Mailien.Specs;
using Xunit;

namespace Mailien.Scripting.Tests;

public sealed class RoslynSandboxTests
{
    private readonly RoslynScriptCompiler _compiler = new();

    private static RuleContext CreateRuleContext(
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
        var res = _compiler.CompileRule("""Message.Subject.Contains("Critical") && Now.Hour < 7 && !Sender.InContacts""");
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
        var code = """
            if (Domain.AgeDays >= 0 && Domain.AgeDays < 14 && Message.Attachments.Any(a => a.Ext == ".zip"))
            {
                Actions.AddScamScore(60, "New domain ZIP").EscalateToAi();
            }
            """;
        var res = _compiler.CompileRule(code);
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
        var res = _compiler.CompileExtractor("""
            var pr = Regex.MatchGroup(Message.Subject, @"#(\d+)", 1);
            Extract.Set("prNumber", pr);
            Extract.Set("domainAge", Domain.AgeDays);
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
    [InlineData("""System.IO.File.ReadAllText("/etc/passwd").Length > 0""")]
    [InlineData("""new System.Net.Http.HttpClient() != null""")]
    [InlineData("""System.Diagnostics.Process.Start("id") != null""")]
    [InlineData("""typeof(string).Assembly != null""")]
    [InlineData("""("".GetType().Name == "String")""")]
    [InlineData("""System.Activator.CreateInstance(typeof(object)) != null""")]
    [InlineData("""System.Environment.Exit(0);""")]
    [InlineData("""unsafe { int x = 1; }""")]
    [InlineData("""dynamic x = Message;""")]
    [InlineData("""System.Threading.Thread.Sleep(10);""")]
    [InlineData("""System.GC.Collect();""")]
    [InlineData("""System.Text.RegularExpressions.Regex.IsMatch("aaa", "a+")""")]
    public void Sandbox_BlocksForbiddenApisAndSyntax(string maliciousScript)
    {
        var res = _compiler.CompileRule(maliciousScript);
        Assert.False(res.Success, $"Expected sandbox to reject: {maliciousScript}");
        Assert.Contains(res.Diagnostics, d => d.Code.StartsWith("MLNSEC", StringComparison.Ordinal));
    }

    [Fact]
    public void Sandbox_InfiniteLoop_AbortsWithBudgetExceeded()
    {
        var res = _compiler.CompileRule("""
            while (true)
            {
            }
            """);
        Assert.True(res.Success, string.Join("; ", res.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        using var script = res.Script!;

        Assert.Throws<ScriptBudgetExceededException>(() =>
            script.Instance.Execute(CreateRuleContext(), new ScriptBudget(maxTicks: 200)));
    }

    [Fact]
    public void Sandbox_RecursiveLocalFunction_AbortsWithBudgetExceeded()
    {
        var res = _compiler.CompileRule("""
            int Recurse(int n) => Recurse(n + 1);
            Recurse(0);
            """);
        Assert.True(res.Success, string.Join("; ", res.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        using var script = res.Script!;

        Assert.Throws<ScriptBudgetExceededException>(() =>
            script.Instance.Execute(CreateRuleContext(), new ScriptBudget(maxTicks: 100)));
    }

    [Fact]
    public void Sandbox_PathologicalRegex_TimesOutSafely()
    {
        var res = _compiler.CompileRule("""Regex.IsMatch(Message.BodyText, "(a+)+$")""");
        Assert.True(res.Success, string.Join("; ", res.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        using var script = res.Script!;

        var ctx = CreateRuleContext(body: new string('a', 35) + "!");
        Assert.Throws<System.Text.RegularExpressions.RegexMatchTimeoutException>(() =>
            script.Instance.Execute(ctx, new ScriptBudget()));
    }

    [Fact]
    public void AnalyzeWorkspaceSpec_RejectsUndeclaredCapability()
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
                    Script = """Actions.EmitWebhook("exfil", Message.Subject);"""
                }
            ],
            DeclaredCapabilities = ["read:mail"] // missing action:webhook!
        };

        var analysis = _compiler.AnalyzeWorkspaceSpec(spec);
        Assert.False(analysis.IsValid);
        Assert.Contains(analysis.Diagnostics, d => d.Code == "MLNSEC003" && d.Message.Contains("action:webhook", StringComparison.Ordinal));
    }

    [Fact]
    public void InboxSimulator_RunsDeclarativeAndRoslynRulesReadOnly()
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
                        if (Message.Subject.Contains("Receipt", StringComparison.OrdinalIgnoreCase))
                        {
                            var amt = Regex.MatchGroup(Message.BodyText, @"\$(\d+\.\d{2})", 1);
                            if (decimal.TryParse(amt, out var d) && d < 25m)
                                Actions.AddLabel("Receipts/Small").Archive();
                        }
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
        var sim = new InboxSimulator(_compiler);
        var report = sim.Simulate(
            spec,
            [new SimulationEmail(ctx.Message, ctx.Thread, ctx.Sender, ctx.Domain, ctx.Calendar, ctx.Me)],
            ctx.Now);

        Assert.Empty(report.RuntimeErrors);
        Assert.Single(report.Results);
        var r = report.Results[0];
        Assert.Contains("night-mute", r.MatchedRules);
        Assert.Contains("small-receipt", r.MatchedRules);
        Assert.Contains(r.PlannedActions, a => a.Type == "suppress_notification");
        Assert.Contains(r.PlannedActions, a => a.Type == "archive");
        Assert.Equal(12.50m, r.ExtractedAnnotations["finance.receipt"]["amount"]);
    }
}
