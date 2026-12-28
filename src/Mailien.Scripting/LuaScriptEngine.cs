using System.Text.RegularExpressions;
using Lua;
using Lua.CodeAnalysis.Syntax;
using Lua.IO;
using Lua.Platforms;
using Lua.Runtime;
using Lua.Standard;
using Mailien.Domain;
using Mailien.Scripting.Api;
using Mailien.Specs;

namespace Mailien.Scripting;

public sealed class LuaScriptEngine : IMailienScriptEngine
{
    public const int DefaultMaxCallDepth = 128;
    const int MaxStringRepLength = 64 * 1024;

    static readonly HashSet<string> SafeBasicFunctions =
    [
        with(StringComparer.Ordinal),
        "assert", "error", "ipairs", "next", "pairs",
        "pcall", "select", "tonumber", "tostring", "type", "xpcall"
    ];

    static readonly LuaPlatform SandboxPlatform = new(
        FileSystem: new DenyAllFileSystem(),
        OsEnvironment: new DenyAllOsEnvironment(),
        StandardIO: new DenyAllStandardIO(),
        TimeProvider: TimeProvider.System);

    public ScriptCompilationResult<IMailienCompiledRule> CompileRule(string scriptText)
    {
        if (string.IsNullOrWhiteSpace(scriptText))
            return new(false, null, [new("MLNSCRIPT001", "Rule script is empty.")], new HashSet<string>(StringComparer.Ordinal));

        string source = ResolveRuleSource(scriptText);
        var (ok, proto, diagnostics, caps) = CompileCore(source, LuaScriptKind.Rule, "rule");
        if (!ok || proto is null)
            return new(false, null, diagnostics, caps);

        var compiled = new CompiledScript<IMailienCompiledRule>(new LuaCompiledRule(proto), caps);
        return new(true, compiled, [], caps);
    }

    public ScriptCompilationResult<IMailienCompiledExtractor> CompileExtractor(string scriptText)
    {
        if (string.IsNullOrWhiteSpace(scriptText))
            return new(false, null, [new("MLNSCRIPT001", "Extractor script is empty.")], new HashSet<string>(StringComparer.Ordinal));

        var (ok, proto, diagnostics, caps) = CompileCore(scriptText, LuaScriptKind.Extractor, "extractor");
        if (!ok || proto is null)
            return new(false, null, diagnostics, caps);

        var compiled = new CompiledScript<IMailienCompiledExtractor>(new LuaCompiledExtractor(proto), caps);
        return new(true, compiled, [], caps);
    }

    public SpecSecurityAnalysisResult AnalyzeWorkspaceSpec(WorkspaceSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);

        var diagnostics = new List<ScriptDiagnostic>();
        var reads = new SortedSet<string>(StringComparer.Ordinal);
        var writes = new SortedSet<string>(StringComparer.Ordinal);
        var actions = new SortedSet<string>(StringComparer.Ordinal);
        int scriptCount = 0;

        void MergeCap(string cap)
        {
            if (cap.StartsWith("read:", StringComparison.Ordinal))
                _ = reads.Add(cap);
            else if (cap.StartsWith("write:", StringComparison.Ordinal))
                _ = writes.Add(cap);
            else
                _ = actions.Add(cap);
        }

        foreach (var rule in spec.Rules)
        {
            if (rule.When is not null)
            {
                _ = reads.Add("read:mail");
                if (rule.When.SenderInContacts is not null)
                    _ = reads.Add("read:contacts");
                if (rule.When.DomainAgeDaysLessThan is not null)
                    _ = reads.Add("read:domain_intel");
            }

            foreach (var action in rule.Then)
            {
                switch (action.Type)
                {
                    case "label" or "remove_label" or "archive" or "trash" or "star" or "mark_read" or "mark_unread" or "snooze":
                        _ = writes.Add("write:mail_state");
                        break;
                    case "classify_labels":
                        _ = writes.Add("write:mail_state");
                        _ = writes.Add("write:annotations");
                        break;
                    case "add_scam_score" or "escalate_ai":
                        _ = writes.Add("write:scam_shield");
                        break;
                    case "extract":
                        _ = writes.Add("write:annotations");
                        break;
                    case "notify" or "notify_urgent" or "suppress_notification":
                        _ = actions.Add("action:notify");
                        break;
                    case "webhook":
                        _ = actions.Add("action:webhook");
                        break;
                    default:
                        break;
                }
            }

            if (!string.IsNullOrWhiteSpace(rule.Script))
            {
                scriptCount++;
                var compiled = CompileRule(rule.Script);
                using (compiled.Script)
                {
                    foreach (var d in compiled.Diagnostics)
                        diagnostics.Add(d with { Message = $"[rule:{rule.Id}] {d.Message}" });
                    foreach (string cap in compiled.InferredCapabilities)
                        MergeCap(cap);
                }
            }
        }

        foreach (var lens in spec.Lenses)
        {
            _ = reads.Add("read:mail");
            _ = writes.Add("write:annotations");

            if (!string.IsNullOrWhiteSpace(lens.ExtractorScript))
            {
                scriptCount++;
                var compiled = CompileExtractor(lens.ExtractorScript);
                using (compiled.Script)
                {
                    foreach (var d in compiled.Diagnostics)
                        diagnostics.Add(d with { Message = $"[lens:{lens.Id}] {d.Message}" });
                    foreach (string cap in compiled.InferredCapabilities)
                        MergeCap(cap);
                }
            }
        }

        // Lua-CSharp runs purely managed interpreted bytecode with zero JIT / Dynamic IL emit.
        var manifest = new CapabilityManifest(
            Reads: [.. reads],
            Writes: [.. writes],
            Actions: [.. actions],
            ScriptCount: scriptCount,
            RequiresJitRuntime: false,
            IsAotMobileSafe: true);

        if (spec.DeclaredCapabilities.Count > 0)
        {
            var declared = new HashSet<string>(spec.DeclaredCapabilities, StringComparer.Ordinal);
            foreach (string cap in manifest.AllCapabilities())
            {
                if (!declared.Contains(cap))
                {
                    diagnostics.Add(new(
                        "MLNSEC003",
                        $"Spec uses undeclared capability '{cap}'. Add it to declaredCapabilities."));
                }
            }
        }

        return new SpecSecurityAnalysisResult(diagnostics.Count == 0, manifest, diagnostics);
    }

    static string ResolveRuleSource(string scriptText)
    {
        string trimmed = scriptText.Trim();
        string exprCandidate = $"return ({trimmed})";
        try
        {
            _ = LuaSyntaxTree.Parse(exprCandidate, "rule");
            return exprCandidate;
        }
        catch (LuaParseException)
        {
            return scriptText;
        }
        catch (LuaCompileException)
        {
            return scriptText;
        }
    }

    static (bool Ok, Prototype? Proto, IReadOnlyList<ScriptDiagnostic> Diagnostics, IReadOnlySet<string> Capabilities) CompileCore(
        string source,
        LuaScriptKind kind,
        string chunkName)
    {
        var emptyCaps = new HashSet<string>(StringComparer.Ordinal);

        LuaSyntaxTree tree;
        try
        {
            tree = LuaSyntaxTree.Parse(source, chunkName);
        }
        catch (LuaParseException ex)
        {
            return (false, null, [new("MLNSCRIPT002", ex.Message, Math.Max(1, ex.Position.Line), Math.Max(1, ex.Position.Column))], emptyCaps);
        }
        catch (LuaCompileException ex)
        {
            return (false, null, [new("MLNSCRIPT002", ex.Message, Math.Max(1, ex.Position.Line), Math.Max(1, ex.Position.Column))], emptyCaps);
        }

        var analysis = LuaSandboxAnalyzer.Analyze(tree, kind);
        if (analysis.Diagnostics.Count > 0)
            return (false, null, analysis.Diagnostics, analysis.Capabilities);

        try
        {
            using var compileState = CreateSandboxState();
            var closure = compileState.Load(source.AsSpan(), chunkName);
            return (true, closure.Proto, [], analysis.Capabilities);
        }
        catch (LuaParseException ex)
        {
            return (false, null, [new("MLNSCRIPT002", ex.Message, Math.Max(1, ex.Position.Line), Math.Max(1, ex.Position.Column))], analysis.Capabilities);
        }
        catch (LuaCompileException ex)
        {
            return (false, null, [new("MLNSCRIPT002", ex.Message, Math.Max(1, ex.Position.Line), Math.Max(1, ex.Position.Column))], analysis.Capabilities);
        }
    }

    internal static LuaState CreateSandboxState()
    {
        var state = LuaState.Create(SandboxPlatform);
        state.MaxCallDepth = DefaultMaxCallDepth;

        var env = state.Environment;
        foreach (var func in BasicLibrary.Instance.Functions)
        {
            if (SafeBasicFunctions.Contains(func.Name))
                env[func.Name] = func;
        }

        state.OpenStringLibrary();
        state.OpenTableLibrary();
        state.OpenMathLibrary();
        state.OpenBitwiseLibrary();

        if (env["string"].TryRead<LuaTable>(out var stringTable))
        {
            stringTable["dump"] = LuaValue.Nil;
            var originalRep = stringTable["rep"];
            stringTable["rep"] = new LuaFunction("string.rep", (ctx, ct) =>
            {
                string input = ctx.GetArgument<string>(0);
                double countRaw = ctx.GetArgument<double>(1);
                string sep = ctx.HasArgument(2) ? ctx.GetArgument<string>(2) : string.Empty;
                if (!double.IsFinite(countRaw) || countRaw <= 0)
                    return new(ctx.Return(string.Empty));

                long n = (long)Math.Truncate(countRaw);
                if (n > 0)
                {
                    long approxBytes = (n * input.Length) + ((n - 1) * sep.Length);
                    if (approxBytes > MaxStringRepLength || input.Length > MaxStringRepLength)
                        throw new LuaRuntimeException(ctx.State, $"string.rep output exceeds {MaxStringRepLength} bytes limit.");
                }

                if (!originalRep.TryRead<LuaFunction>(out var repFunc))
                    return new(ctx.Return(string.Empty));

                var vt = ctx.State.CallAsync(repFunc, ctx.Arguments.ToArray(), ct);
                return CallAndForwardAsync(vt, ctx);
            });
        }

        return state;
    }

    static async ValueTask<int> CallAndForwardAsync(ValueTask<LuaValue[]> task, LuaFunctionExecutionContext ctx)
    {
        var res = await task.ConfigureAwait(false);
        return ctx.Return(res);
    }

    internal static LuaValue[] ExecutePrototype(
        Prototype proto,
        Action<LuaTable> bindGlobals,
        ScriptBudget budget)
    {
        using var state = CreateSandboxState();
        bindGlobals(state.Environment);

        using var budgetCts = new CancellationTokenSource();
        ScriptBudgetExceededException? budgetFailure = null;

        var hook = new LuaFunction("budget_hook", (_, _) =>
        {
            try
            {
                budget.Tick();
                return new(0);
            }
            catch (ScriptBudgetExceededException ex)
            {
                budgetFailure = ex;
                budgetCts.Cancel();
                throw new OperationCanceledException(ex.Message, ex, budgetCts.Token);
            }
        });

        state.SetHook(hook, "", count: 1);

        try
        {
            var closure = new LuaClosure(state, proto);
            var vt = state.RunAsync(closure, argumentCount: 0, returnBase: 0, cancellationToken: budgetCts.Token);
            int count = vt.IsCompleted ? vt.Result : vt.AsTask().GetAwaiter().GetResult();
            if (count <= 0)
                return [];
            var results = new LuaValue[count];
            for (int i = 0; i < count; i++)
                results[i] = state.Stack[i];
            return results;
        }
        catch (OperationCanceledException) when (budgetFailure is not null)
        {
            throw budgetFailure;
        }
        catch (LuaStackOverflowException ex)
        {
            throw new ScriptBudgetExceededException($"Script exceeded maximum call stack depth ({DefaultMaxCallDepth}): {ex.Message}");
        }
        catch (LuaRuntimeException ex) when (ex.InnerException is RegexMatchTimeoutException rme)
        {
            throw rme;
        }
        catch (LuaRuntimeException ex) when (ex.InnerException is ScriptBudgetExceededException sbe)
        {
            throw sbe;
        }
    }

    sealed class LuaCompiledRule(Prototype proto) : IMailienCompiledRule
    {
        public bool Execute(RuleContext ctx, ScriptBudget budget)
        {
            var results = ExecutePrototype(proto, env =>
            {
                env["Message"] = LuaHostObjects.BuildMessage(ctx.Message);
                env["Thread"] = LuaHostObjects.BuildThread(ctx.Thread);
                env["Sender"] = LuaHostObjects.BuildSender(ctx.Sender);
                env["Domain"] = LuaHostObjects.BuildDomainIntel(ctx.Domain);
                env["Calendar"] = LuaHostObjects.BuildCalendar(ctx.Calendar);
                env["Me"] = LuaHostObjects.BuildUser(ctx.Me);
                env["Now"] = LuaHostObjects.BuildDateTime(ctx.Now);
                env["Actions"] = LuaHostObjects.BuildActionBuilder(ctx.Actions);
                env["Regex"] = LuaHostObjects.BuildRegex();
            }, budget);

            return results.Length > 0 && results[0].Type == LuaValueType.Boolean
                ? results[0].Read<bool>()
                : ctx.Actions.HasActions;
        }
    }

    sealed class LuaCompiledExtractor(Prototype proto) : IMailienCompiledExtractor
    {
        public IReadOnlyDictionary<string, object?> Execute(ExtractorContext ctx, ScriptBudget budget)
        {
            _ = ExecutePrototype(proto, env =>
            {
                env["Message"] = LuaHostObjects.BuildMessage(ctx.Message);
                env["Thread"] = LuaHostObjects.BuildThread(ctx.Thread);
                env["Sender"] = LuaHostObjects.BuildSender(ctx.Sender);
                env["Domain"] = LuaHostObjects.BuildDomainIntel(ctx.Domain);
                env["Now"] = LuaHostObjects.BuildDateTime(ctx.Now);
                env["Extract"] = LuaHostObjects.BuildExtractBuilder(ctx.Extract);
                env["Regex"] = LuaHostObjects.BuildRegex();
            }, budget);

            return ctx.Extract.Build();
        }
    }

    sealed class DenyAllFileSystem : ILuaFileSystem
    {
        public bool IsReadable(string path) => false;
        public ValueTask<ILuaStream> Open(string path, LuaFileOpenMode mode, CancellationToken cancellationToken) =>
            throw new UnauthorizedAccessException("File system access is disabled in Mailien sandbox scripts.");
        public ValueTask Rename(string oldName, string newName, CancellationToken cancellationToken) =>
            throw new UnauthorizedAccessException("File system access is disabled in Mailien sandbox scripts.");
        public ValueTask Remove(string path, CancellationToken cancellationToken) =>
            throw new UnauthorizedAccessException("File system access is disabled in Mailien sandbox scripts.");
        public string GetTempFileName() =>
            throw new UnauthorizedAccessException("File system access is disabled in Mailien sandbox scripts.");
        public ValueTask<ILuaStream> OpenTempFileStream(CancellationToken cancellationToken) =>
            throw new UnauthorizedAccessException("File system access is disabled in Mailien sandbox scripts.");
    }

    sealed class DenyAllOsEnvironment : ILuaOsEnvironment
    {
        public string? GetEnvironmentVariable(string name) => null;
        public ValueTask Exit(int exitCode, CancellationToken cancellationToken) =>
            throw new UnauthorizedAccessException("OS exit is disabled in Mailien sandbox scripts.");
        public double GetTotalProcessorTime() => 0;
    }

    sealed class DenyAllStandardIO : ILuaStandardIO
    {
        public ILuaStream Input => throw new UnauthorizedAccessException("Standard I/O is disabled in Mailien sandbox scripts.");
        public ILuaStream Output => throw new UnauthorizedAccessException("Standard I/O is disabled in Mailien sandbox scripts.");
        public ILuaStream Error => throw new UnauthorizedAccessException("Standard I/O is disabled in Mailien sandbox scripts.");
    }
}
