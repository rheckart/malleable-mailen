using Mailien.Domain;
using Mailien.Scripting.Api;
using Mailien.Specs;

namespace Mailien.Scripting;

public sealed record ScriptDiagnostic(string Code, string Message, int Line = 0, int Column = 0);

public sealed class CompiledScript<T> : IDisposable where T : class
{
    T? instance;

    public T Instance => Volatile.Read(ref this.instance) ?? throw new ObjectDisposedException(nameof(CompiledScript<>));
    public IReadOnlySet<string> InferredCapabilities { get; }

    internal CompiledScript(T instance, IReadOnlySet<string> inferredCapabilities)
    {
        this.instance = instance;
        InferredCapabilities = inferredCapabilities;
    }

    public void Dispose() => Interlocked.Exchange(ref this.instance, null);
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

public interface IMailienScriptEngine
{
    ScriptCompilationResult<IMailienCompiledRule> CompileRule(string scriptText);
    ScriptCompilationResult<IMailienCompiledExtractor> CompileExtractor(string scriptText);
    SpecSecurityAnalysisResult AnalyzeWorkspaceSpec(WorkspaceSpec spec);
}
