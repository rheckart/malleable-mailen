using System.Diagnostics;
using Mailien.Scripting.Api;
using Mailien.Specs;

namespace Mailien.Scripting;

public sealed record SimulationEmail(
    MessageView Message,
    ThreadView Thread,
    SenderView Sender,
    DomainIntelView Domain,
    CalendarView Calendar,
    UserView Me);

public sealed record SimulationEmailResult(
    string MessageId,
    IReadOnlyList<string> MatchedRules,
    IReadOnlyList<PlannedAction> PlannedActions,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>> ExtractedAnnotations);

public sealed record SimulationReport(
    IReadOnlyList<SimulationEmailResult> Results,
    IReadOnlyList<ScriptDiagnostic> RuntimeErrors,
    double ElapsedMs);

public sealed class InboxSimulator
{
    private readonly RoslynScriptCompiler _compiler;

    public InboxSimulator(RoslynScriptCompiler? compiler = null)
    {
        _compiler = compiler ?? new RoslynScriptCompiler();
    }

    public SimulationReport Simulate(
        WorkspaceSpec spec,
        IReadOnlyList<SimulationEmail> emails,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(emails);

        var sw = Stopwatch.StartNew();
        var runtimeErrors = new List<ScriptDiagnostic>();
        var compiledRules = new List<(RuleSpec Spec, CompiledScript<IMailienCompiledRule>? Script)>();
        var compiledLenses = new List<(LensSpec Spec, CompiledScript<IMailienCompiledExtractor>? Script)>();

        try
        {
            foreach (var rule in spec.Rules.Where(r => r.Enabled))
            {
                CompiledScript<IMailienCompiledRule>? compiled = null;
                if (!string.IsNullOrWhiteSpace(rule.Script))
                {
                    var res = _compiler.CompileRule(rule.Script);
                    if (!res.Success)
                    {
                        runtimeErrors.AddRange(res.Diagnostics.Select(d => d with { Message = $"[rule:{rule.Id}] {d.Message}" }));
                        continue;
                    }
                    compiled = res.Script;
                }
                compiledRules.Add((rule, compiled));
            }

            foreach (var lens in spec.Lenses)
            {
                CompiledScript<IMailienCompiledExtractor>? compiled = null;
                if (!string.IsNullOrWhiteSpace(lens.ExtractorScript))
                {
                    var res = _compiler.CompileExtractor(lens.ExtractorScript);
                    if (!res.Success)
                    {
                        runtimeErrors.AddRange(res.Diagnostics.Select(d => d with { Message = $"[lens:{lens.Id}] {d.Message}" }));
                        continue;
                    }
                    compiled = res.Script;
                }
                compiledLenses.Add((lens, compiled));
            }

            var emailResults = new List<SimulationEmailResult>(emails.Count);

            foreach (var email in emails)
            {
                var matchedRules = new List<string>();
                var plannedActions = new List<PlannedAction>();
                var annotations = new Dictionary<string, IReadOnlyDictionary<string, object?>>(StringComparer.Ordinal);

                foreach (var (rule, compiled) in compiledRules)
                {
                    bool matched = true;
                    if (rule.When is not null)
                    {
                        matched = DeclarativeRuleEvaluator.EvaluateCondition(
                            rule.When, email.Message, email.Sender, email.Domain, now);
                    }

                    if (matched && compiled is not null)
                    {
                        var ctx = new RuleContext
                        {
                            Message = email.Message,
                            Thread = email.Thread,
                            Sender = email.Sender,
                            Domain = email.Domain,
                            Calendar = email.Calendar,
                            Me = email.Me,
                            Now = now
                        };

                        try
                        {
                            matched = compiled.Instance.Execute(ctx, new ScriptBudget());
                            if (ctx.Actions.HasActions)
                                plannedActions.AddRange(ctx.Actions.Actions);
                        }
                        catch (Exception ex)
                        {
                            runtimeErrors.Add(new("MLNRUN001", $"[rule:{rule.Id}] Runtime failure on message '{email.Message.Id}': {ex.Message}"));
                            matched = false;
                        }
                    }

                    if (matched)
                    {
                        matchedRules.Add(rule.Id);
                        foreach (var a in rule.Then)
                            plannedActions.Add(new(a.Type, new Dictionary<string, object?>(a.Params, StringComparer.Ordinal)));
                    }
                }

                foreach (var (lens, compiled) in compiledLenses)
                {
                    var extracted = new Dictionary<string, object?>(StringComparer.Ordinal);
                    if (lens.RegexExtractors.Count > 0)
                    {
                        try
                        {
                            foreach (var kv in DeclarativeRuleEvaluator.RunRegexExtractors(lens, email.Message))
                                extracted[kv.Key] = kv.Value;
                        }
                        catch (Exception ex)
                        {
                            runtimeErrors.Add(new("MLNRUN002", $"[lens:{lens.Id}] Regex extractor error: {ex.Message}"));
                        }
                    }

                    if (compiled is not null)
                    {
                        var ctx = new ExtractorContext
                        {
                            Message = email.Message,
                            Thread = email.Thread,
                            Sender = email.Sender,
                            Domain = email.Domain,
                            Now = now
                        };
                        try
                        {
                            foreach (var kv in compiled.Instance.Execute(ctx, new ScriptBudget()))
                                extracted[kv.Key] = kv.Value;
                        }
                        catch (Exception ex)
                        {
                            runtimeErrors.Add(new("MLNRUN003", $"[lens:{lens.Id}] Script extractor error: {ex.Message}"));
                        }
                    }

                    if (extracted.Count > 0)
                        annotations[lens.AnnotationNamespace] = extracted;
                }

                emailResults.Add(new(email.Message.Id, matchedRules, plannedActions, annotations));
            }

            return new SimulationReport(emailResults, runtimeErrors, sw.Elapsed.TotalMilliseconds);
        }
        finally
        {
            foreach (var (_, s) in compiledRules)
                s?.Dispose();
            foreach (var (_, s) in compiledLenses)
                s?.Dispose();
        }
    }
}
