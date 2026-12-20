using System.Diagnostics;
using Mailien.Scripting;
using Mailien.Scripting.Api;
using Mailien.Specs;

namespace Mailien.Server.Automations;

public sealed record ServerEvaluationInput(
    MessageView Message,
    ThreadView Thread,
    SenderView Sender,
    DomainIntelView Domain,
    CalendarView Calendar,
    UserView Me);

public sealed record ServerEvaluationItemResult(
    string MessageId,
    IReadOnlyList<string> MatchedRules,
    IReadOnlyList<PlannedAction> PlannedActions,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>> ExtractedAnnotations);

public sealed record ServerEvaluationResult(
    IReadOnlyList<ServerEvaluationItemResult> Results,
    IReadOnlyList<ScriptDiagnostic> RuntimeErrors,
    IReadOnlyList<string> EvaluatedRuleIds,
    IReadOnlyList<string> SkippedRuleIds,
    double ElapsedMs);

public sealed class ServerRuleRunner
{
    public const int DefaultMaxTicks = ScriptBudget.DefaultMaxTicks;
    public const long DefaultMaxAllocatedBytes = ScriptBudget.DefaultMaxAllocatedBytes;
    public static readonly TimeSpan DefaultTimeout = ScriptBudget.DefaultTimeout;

    private readonly RoslynScriptCompiler _compiler;
    private readonly int _maxTicks;
    private readonly TimeSpan _timeout;
    private readonly long _maxAllocatedBytes;

    public ServerRuleRunner(
        RoslynScriptCompiler? compiler = null,
        int maxTicks = DefaultMaxTicks,
        TimeSpan? timeout = null,
        long maxAllocatedBytes = DefaultMaxAllocatedBytes)
    {
        _compiler = compiler ?? new RoslynScriptCompiler();
        _maxTicks = maxTicks;
        _timeout = timeout ?? DefaultTimeout;
        _maxAllocatedBytes = maxAllocatedBytes;
    }

    public static bool IsServerTarget(string? runOn) =>
        string.Equals(runOn, "server", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(runOn, "both", StringComparison.OrdinalIgnoreCase);

    public ServerEvaluationResult Evaluate(
        WorkspaceSpec spec,
        IReadOnlyList<ServerEvaluationInput> messages,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(messages);

        var sw = Stopwatch.StartNew();
        var runtimeErrors = new List<ScriptDiagnostic>();
        var evaluatedRuleIds = new List<string>();
        var skippedRuleIds = new List<string>();
        var compiledRules = new List<(RuleSpec Spec, CompiledScript<IMailienCompiledRule>? Script)>();
        var compiledLenses = new List<(LensSpec Spec, CompiledScript<IMailienCompiledExtractor>? Script)>();

        try
        {
            foreach (var rule in spec.Rules)
            {
                if (!rule.Enabled || !IsServerTarget(rule.RunOn))
                {
                    skippedRuleIds.Add(rule.Id);
                    continue;
                }

                CompiledScript<IMailienCompiledRule>? compiled = null;
                if (!string.IsNullOrWhiteSpace(rule.Script))
                {
                    var res = _compiler.CompileRule(rule.Script);
                    if (!res.Success)
                    {
                        runtimeErrors.AddRange(res.Diagnostics.Select(d => d with { Message = $"[rule:{rule.Id}] {d.Message}" }));
                        skippedRuleIds.Add(rule.Id);
                        continue;
                    }
                    compiled = res.Script;
                }

                evaluatedRuleIds.Add(rule.Id);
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

            var itemResults = new List<ServerEvaluationItemResult>(messages.Count);

            foreach (var input in messages)
            {
                var matchedRules = new List<string>();
                var plannedActions = new List<PlannedAction>();
                var annotations = new Dictionary<string, IReadOnlyDictionary<string, object?>>(StringComparer.Ordinal);

                foreach (var (rule, compiled) in compiledRules)
                {
                    var matched = true;
                    if (rule.When is not null)
                    {
                        matched = DeclarativeRuleEvaluator.EvaluateCondition(
                            rule.When, input.Message, input.Sender, input.Domain, now);
                    }

                    IReadOnlyList<PlannedAction>? scriptActions = null;
                    if (matched && compiled is not null)
                    {
                        var ctx = new RuleContext
                        {
                            Message = input.Message,
                            Thread = input.Thread,
                            Sender = input.Sender,
                            Domain = input.Domain,
                            Calendar = input.Calendar,
                            Me = input.Me,
                            Now = now
                        };

                        try
                        {
                            var budget = new ScriptBudget(_maxTicks, _timeout, _maxAllocatedBytes);
                            matched = compiled.Instance.Execute(ctx, budget);
                            if (ctx.Actions.HasActions)
                                scriptActions = ctx.Actions.Actions;
                        }
                        catch (ScriptBudgetExceededException ex)
                        {
                            runtimeErrors.Add(new("MLNRUN_BUDGET", $"[rule:{rule.Id}] Budget exceeded on message '{input.Message.Id}': {ex.Message}"));
                            matched = false;
                        }
                        catch (Exception ex)
                        {
                            runtimeErrors.Add(new("MLNRUN001", $"[rule:{rule.Id}] Runtime failure on message '{input.Message.Id}': {ex.Message}"));
                            matched = false;
                        }
                    }

                    if (matched)
                    {
                        matchedRules.Add(rule.Id);
                        if (scriptActions is not null)
                            plannedActions.AddRange(scriptActions);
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
                            foreach (var kv in DeclarativeRuleEvaluator.RunRegexExtractors(lens, input.Message))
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
                            Message = input.Message,
                            Thread = input.Thread,
                            Sender = input.Sender,
                            Domain = input.Domain,
                            Now = now
                        };
                        try
                        {
                            var budget = new ScriptBudget(_maxTicks, _timeout, _maxAllocatedBytes);
                            foreach (var kv in compiled.Instance.Execute(ctx, budget))
                                extracted[kv.Key] = kv.Value;
                        }
                        catch (ScriptBudgetExceededException ex)
                        {
                            runtimeErrors.Add(new("MLNRUN_BUDGET", $"[lens:{lens.Id}] Budget exceeded on message '{input.Message.Id}': {ex.Message}"));
                        }
                        catch (Exception ex)
                        {
                            runtimeErrors.Add(new("MLNRUN003", $"[lens:{lens.Id}] Script extractor error: {ex.Message}"));
                        }
                    }

                    if (extracted.Count > 0)
                        annotations[lens.AnnotationNamespace] = extracted;
                }

                itemResults.Add(new(input.Message.Id, matchedRules, plannedActions, annotations));
            }

            return new ServerEvaluationResult(itemResults, runtimeErrors, evaluatedRuleIds, skippedRuleIds, sw.Elapsed.TotalMilliseconds);
        }
        finally
        {
            foreach (var (_, script) in compiledRules)
                script?.Dispose();
            foreach (var (_, script) in compiledLenses)
                script?.Dispose();
        }
    }
}
