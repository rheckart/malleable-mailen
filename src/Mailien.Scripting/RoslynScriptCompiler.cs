using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.RegularExpressions;
using Mailien.Domain;
using Mailien.Scripting.Api;
using Mailien.Specs;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Mailien.Scripting;

public sealed class CompiledScript<T> : IDisposable where T : class
{
    ScriptLoadContext? loadContext;

    [AllowNull]
    public T Instance { get => field ?? throw new ObjectDisposedException(nameof(CompiledScript<>)); private set; }
    public IReadOnlySet<string> InferredCapabilities { get; }

    internal CompiledScript(ScriptLoadContext loadContext, T instance, IReadOnlySet<string> inferredCapabilities)
    {
        this.loadContext = loadContext;
        Instance = instance;
        InferredCapabilities = inferredCapabilities;
    }

    public void Dispose()
    {
        Instance = null;
        var alc = Interlocked.Exchange(ref loadContext, null);
        alc?.Unload();
    }
}

sealed class ScriptLoadContext : AssemblyLoadContext
{
    public ScriptLoadContext() : base(isCollectible: true) { }
    protected override Assembly? Load(AssemblyName assemblyName) => null;
}

public sealed record ScriptCompilationResult<T>(
    bool Success,
    CompiledScript<T>? Script,
    IReadOnlyList<ScriptDiagnostic> Diagnostics,
    IReadOnlySet<string> InferredCapabilities) where T : class;

public sealed record SpecSecurityAnalysisResult(
    bool IsValid,
    CapabilityManifest Capabilities,
    IReadOnlyList<ScriptDiagnostic> Diagnostics);

public sealed class RoslynScriptCompiler
{
    static readonly Lazy<IReadOnlyList<MetadataReference>> MinimalReferences = new(BuildMinimalReferences);

    static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Latest);

    static IReadOnlyList<MetadataReference> BuildMinimalReferences()
    {
        var paths = new HashSet<string>(StringComparer.Ordinal);
        void AddAssembly(Assembly asm)
        {
            if (!string.IsNullOrEmpty(asm.Location))
                _ = paths.Add(asm.Location);
        }

        AddAssembly(typeof(object).Assembly);
        AddAssembly(typeof(Enumerable).Assembly);
        AddAssembly(typeof(Dictionary<,>).Assembly);
        AddAssembly(typeof(Match).Assembly);
        AddAssembly(typeof(RuleContext).Assembly);
        AddAssembly(typeof(DateTimeOffset).Assembly);

        foreach (string? name in new[] { "System.Runtime", "System.Collections", "System.Linq", "System.Text.RegularExpressions" })
        {
            try
            {
                AddAssembly(Assembly.Load(name));
            }
            catch (Exception)
            {
                // Ignore if already covered by core runtime assembly
            }
        }

        return [.. paths.Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))];
    }

    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Part of the public RoslynScriptCompiler instance API; making it static would break existing callers.")]
    public ScriptCompilationResult<IMailienCompiledRule> CompileRule(string scriptText)
    {
        if (string.IsNullOrWhiteSpace(scriptText))
        {
            return new(false, null, [new("MLNSCRIPT001", "Rule script is empty.")], new HashSet<string>());
        }

        bool isExpression = LooksLikeExpression(scriptText);
        string className = $"CompiledRule_{Guid.NewGuid():N}";
        const int headerLines = 18;

        string bodyCode = isExpression
            ? $"        return (bool)({scriptText});"
            : $"        {scriptText}\n        return Actions.HasActions;";

        string source = $$"""
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using System.Text.RegularExpressions;
            using Mailien.Scripting.Api;

            namespace Mailien.Scripting.Generated;

            public sealed class {{className}} : IMailienCompiledRule
            {
                public bool Execute(RuleContext ctx, ScriptBudget budget)
                {
                    var Message = ctx.Message;
                    var Thread = ctx.Thread;
                    var Sender = ctx.Sender;
                    var Domain = ctx.Domain;
                    var Calendar = ctx.Calendar;
                    var Me = ctx.Me;
                    var Now = ctx.Now;
                    var Actions = ctx.Actions;
                    var Regex = ctx.Regex;
            {{bodyCode}}
                }
            }
            """;

        return CompileCore<IMailienCompiledRule>(source, className, headerLines + 3, isExpression ? 1 : 0);
    }

    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Part of the public RoslynScriptCompiler instance API; making it static would break existing callers.")]
    public ScriptCompilationResult<IMailienCompiledExtractor> CompileExtractor(string scriptText)
    {
        if (string.IsNullOrWhiteSpace(scriptText))
        {
            return new(false, null, [new("MLNSCRIPT001", "Extractor script is empty.")], new HashSet<string>());
        }

        string className = $"CompiledExtractor_{Guid.NewGuid():N}";
        const int headerLines = 16;

        string source = $$"""
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using System.Text.RegularExpressions;
            using Mailien.Scripting.Api;

            namespace Mailien.Scripting.Generated;

            public sealed class {{className}} : IMailienCompiledExtractor
            {
                public IReadOnlyDictionary<string, object?> Execute(ExtractorContext ctx, ScriptBudget budget)
                {
                    var Message = ctx.Message;
                    var Thread = ctx.Thread;
                    var Sender = ctx.Sender;
                    var Domain = ctx.Domain;
                    var Now = ctx.Now;
                    var Extract = ctx.Extract;
                    var Regex = ctx.Regex;
                    {{scriptText}}
                    return Extract.Build();
                }
            }
            """;

        return CompileCore<IMailienCompiledExtractor>(source, className, headerLines + 3, 0);
    }

    static ScriptCompilationResult<T> CompileCore<T>(
        string wrappedSource,
        string className,
        int userLineOffset,
        int userStatementSkipAfterAliases) where T : class
    {
        var emptyCaps = new HashSet<string>(StringComparer.Ordinal);
        var tree = CSharpSyntaxTree.ParseText(wrappedSource, ParseOptions);
        var root = tree.GetRoot();

        // Check syntax errors first
        var parseErrors = tree.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d => ToScriptDiagnostic(d, userLineOffset))
            .ToList();
        if (parseErrors.Count > 0)
            return new(false, null, parseErrors, emptyCaps);

        var methodDecl = root.DescendantNodes().OfType<MethodDeclarationSyntax>().First();
        var body = methodDecl.Body!;

        // Determine user statements (skip the alias declarations injected at top of Execute).
        int aliasCount = body.Statements
            .TakeWhile(s => s is LocalDeclarationStatementSyntax ld &&
                            ld.Declaration.Variables.Count == 1 &&
                            ld.Declaration.Variables[0].Initializer?.Value is MemberAccessExpressionSyntax ma &&
                            ma.Expression is IdentifierNameSyntax id && id.Identifier.Text == "ctx")
            .Count();

        var userStatements = body.Statements.Skip(aliasCount).ToList();
        var syntaxWalker = new SandboxSyntaxWalker(userLineOffset);
        foreach (var stmt in userStatements)
        {
            // Skip our synthetic trailing `return Actions.HasActions;` / `return Extract.Build();`
            if (userStatementSkipAfterAliases == 0 && stmt == userStatements[^1] &&
                stmt is ReturnStatementSyntax rs &&
                (rs.Expression?.ToString() is "Actions.HasActions" or "Extract.Build()"))
            {
                continue;
            }
            syntaxWalker.Visit(stmt);
        }

        if (syntaxWalker.Diagnostics.Count > 0)
            return new(false, null, syntaxWalker.Diagnostics, emptyCaps);

        // First compilation pass for semantic analysis + budget rewriting
        var initialCompilation = CSharpCompilation.Create(
            assemblyName: $"MailienScript_{className}",
            syntaxTrees: [tree],
            references: MinimalReferences.Value,
            options: new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: OptimizationLevel.Release,
                allowUnsafe: false));

        var initialModel = initialCompilation.GetSemanticModel(tree);
        var nodesToAnalyze = userStatements
            .Where(stmt => !(userStatementSkipAfterAliases == 0 && stmt == userStatements[^1] &&
                             stmt is ReturnStatementSyntax rs &&
                             (rs.Expression?.ToString() is "Actions.HasActions" or "Extract.Build()")))
            .Cast<SyntaxNode>()
            .ToList();

        var analyzer = new SandboxSemanticAnalyzer();
        var (secDiagnostics, inferredCaps) = analyzer.Analyze(initialModel, nodesToAnalyze, userLineOffset);

        var initialErrors = initialCompilation.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d => ToScriptDiagnostic(d, userLineOffset))
            .ToList();

        if (secDiagnostics.Count > 0)
            return new(false, null, [.. secDiagnostics, .. initialErrors], inferredCaps);

        if (initialErrors.Count > 0)
            return new(false, null, initialErrors, inferredCaps);

        // Rewrite loops, lambdas, and local functions to inject budget.Tick().
        var rewriter = new BudgetAndRegexRewriter(initialModel, body);
        var rewrittenRoot = rewriter.Visit(root)!;
        var rewrittenTree = CSharpSyntaxTree.Create((CSharpSyntaxNode)rewrittenRoot, ParseOptions);

        var finalCompilation = CSharpCompilation.Create(
            assemblyName: $"MailienScript_{className}",
            syntaxTrees: [rewrittenTree],
            references: MinimalReferences.Value,
            options: new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: OptimizationLevel.Release,
                allowUnsafe: false));

        using var peStream = new MemoryStream();
        var emitResult = finalCompilation.Emit(peStream);
        if (!emitResult.Success)
        {
            var emitErrors = emitResult.Diagnostics
                .Where(d => d.Severity == DiagnosticSeverity.Error)
                .Select(d => ToScriptDiagnostic(d, userLineOffset))
                .ToList();
            return new(false, null, emitErrors, inferredCaps);
        }

        peStream.Position = 0;
        var alc = new ScriptLoadContext();
        var asm = alc.LoadFromStream(peStream);
        var type = asm.GetType($"Mailien.Scripting.Generated.{className}")
            ?? throw new InvalidOperationException($"Generated script type '{className}' not found.");

        var instance = (T)Activator.CreateInstance(type)!;
        var compiled = new CompiledScript<T>(alc, instance, inferredCaps);
        return new(true, compiled, [], inferredCaps);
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

        // Declarative rule capabilities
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

        // Lens capabilities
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

        var manifest = new CapabilityManifest(
            Reads: [.. reads],
            Writes: [.. writes],
            Actions: [.. actions],
            ScriptCount: scriptCount,
            RequiresJitRuntime: scriptCount > 0,
            IsAotMobileSafe: scriptCount == 0);

        // Enforce declaredCapabilities when provided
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

    static bool LooksLikeExpression(string scriptText)
    {
        string trimmed = scriptText.Trim();
        if (trimmed.Contains(';') || trimmed.Contains('{') || trimmed.Contains('}'))
            return false;

        var expr = SyntaxFactory.ParseExpression(trimmed, options: ParseOptions);
        return !expr.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error);
    }

    static ScriptDiagnostic ToScriptDiagnostic(Diagnostic d, int lineOffset)
    {
        var pos = d.Location.GetLineSpan().StartLinePosition;
        int line = Math.Max(1, pos.Line + 1 - lineOffset);
        return new ScriptDiagnostic(d.Id, d.GetMessage(CultureInfo.InvariantCulture), line, pos.Character + 1);
    }
}
