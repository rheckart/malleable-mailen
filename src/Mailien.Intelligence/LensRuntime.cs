using System.Globalization;
using Mailien.Domain;
using Mailien.Domain.Contracts;
using Mailien.Scripting;
using Mailien.Scripting.Api;
using Mailien.Specs;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Mailien.Intelligence;

public sealed class LensRuntime : ILensRuntime
{
    private static readonly IDeserializer LensYamlDeserializer = new DeserializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .IgnoreUnmatchedProperties()
        .Build();

    private readonly RoslynScriptCompiler _compiler;
    private readonly IReadOnlyDictionary<string, IBuiltInLens> _builtIns;

    public LensRuntime(RoslynScriptCompiler? compiler = null, IEnumerable<IBuiltInLens>? builtIns = null)
    {
        _compiler = compiler ?? new RoslynScriptCompiler();
        _builtIns = (builtIns ?? BuiltInLenses.All).ToDictionary(l => l.Id, l => l, StringComparer.OrdinalIgnoreCase);
    }

    public static IReadOnlyList<LensSpec> ParseLensesYaml(string specYaml)
    {
        if (string.IsNullOrWhiteSpace(specYaml))
            throw new FormatException("Lens spec YAML is empty.");

        // Accept either a full WorkspaceSpec YAML containing `lenses:` or a single LensSpec YAML.
        var trimmed = specYaml.TrimStart();
        if (trimmed.Contains("lenses:", StringComparison.Ordinal))
        {
            var ws = WorkspaceSpecCodec.DeserializeYaml(specYaml);
            if (ws.Lenses.Count > 0)
                return ws.Lenses;
        }

        var single = LensYamlDeserializer.Deserialize<LensSpec>(specYaml);
        if (single is not null && !string.IsNullOrWhiteSpace(single.Id))
            return [single];

        throw new FormatException("YAML did not contain a valid LensSpec.");
    }

    public Task<LensEvaluationResult> EvaluateAsync(string specYaml, MessageRecord message, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        ct.ThrowIfCancellationRequested();
        var lenses = ParseLensesYaml(specYaml);
        return EvaluateLensAsync(lenses[0], message, ct);
    }

    public async Task<IReadOnlyList<LensEvaluationResult>> EvaluateBatchAsync(
        string specYaml,
        IReadOnlyList<MessageRecord> messages,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var lenses = ParseLensesYaml(specYaml);
        var lens = lenses[0];

        CompiledScript<IMailienCompiledExtractor>? compiled = null;
        if (!string.IsNullOrWhiteSpace(lens.ExtractorScript))
        {
            var res = _compiler.CompileExtractor(lens.ExtractorScript);
            if (!res.Success || res.Script is null)
            {
                var err = string.Join("; ", res.Diagnostics.Select(d => d.Message));
                return messages.Select(m => new LensEvaluationResult(lens.Id, m.Id, false, new Dictionary<string, string>(), Error: err)).ToList();
            }
            compiled = res.Script;
        }

        using (compiled)
        {
            var results = new List<LensEvaluationResult>(messages.Count);
            foreach (var msg in messages)
            {
                ct.ThrowIfCancellationRequested();
                results.Add(await EvaluateLensCoreAsync(lens, msg, compiled?.Instance).ConfigureAwait(false));
            }
            return results;
        }
    }

    public IReadOnlyList<LensEvaluationResult> EvaluateAllBuiltIns(MessageRecord message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return _builtIns.Values.Select(b => b.Evaluate(message)).ToList();
    }

    public async Task<LensEvaluationResult> EvaluateLensAsync(LensSpec lens, MessageRecord message, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(lens);
        ArgumentNullException.ThrowIfNull(message);
        ct.ThrowIfCancellationRequested();

        CompiledScript<IMailienCompiledExtractor>? compiled = null;
        if (!string.IsNullOrWhiteSpace(lens.ExtractorScript))
        {
            var res = _compiler.CompileExtractor(lens.ExtractorScript);
            if (!res.Success || res.Script is null)
            {
                var err = string.Join("; ", res.Diagnostics.Select(d => d.Message));
                return new LensEvaluationResult(lens.Id, message.Id, false, new Dictionary<string, string>(), Error: err);
            }
            compiled = res.Script;
        }

        using (compiled)
            return await EvaluateLensCoreAsync(lens, message, compiled?.Instance).ConfigureAwait(false);
    }

    private Task<LensEvaluationResult> EvaluateLensCoreAsync(
        LensSpec lens,
        MessageRecord message,
        IMailienCompiledExtractor? compiledExtractor)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var fieldTypes = new Dictionary<string, string>(StringComparer.Ordinal);
        var matched = false;
        string? error = null;

        // If this is a first-party built-in lens with no custom script override, run its rich C# detector.
        if (compiledExtractor is null && _builtIns.TryGetValue(lens.Id, out var builtIn))
        {
            var bi = builtIn.Evaluate(message);
            matched = bi.Matched;
            foreach (var (k, v) in bi.Fields)
                fields[k] = v;
            if (bi.FieldTypes is not null)
            {
                foreach (var (k, v) in bi.FieldTypes)
                    fieldTypes[k] = v;
            }
        }
        else
        {
            var msgView = ToMessageView(message);
            if (lens.RegexExtractors.Count > 0)
            {
                var regexFields = DeclarativeRuleEvaluator.RunRegexExtractors(lens, msgView);
                foreach (var (k, v) in regexFields)
                {
                    if (v is not null)
                    {
                        fields[k] = FormatValue(v);
                        var ex = lens.RegexExtractors.FirstOrDefault(r => r.Field == k);
                        if (ex is not null)
                            fieldTypes[k] = ex.ValueType;
                        matched = true;
                    }
                }
            }

            if (compiledExtractor is not null)
            {
                try
                {
                    var ctx = new ExtractorContext
                    {
                        Message = msgView,
                        Thread = new ThreadView(message.ThreadId, message.Subject, 1, message.IsRead ? 0 : 1, message.IsStarred, message.Labels),
                        Sender = new SenderView(message.From.Email, message.From.Name, false, [], false),
                        Domain = new DomainIntelView(DomainIntelChecker.RegistrableDomain(message.From.Email), -1, string.Empty, false, false, string.Empty),
                        Now = DateTimeOffset.UtcNow
                    };
                    var extracted = compiledExtractor.Execute(ctx, new ScriptBudget());
                    foreach (var (k, v) in extracted)
                    {
                        if (v is not null)
                        {
                            fields[k] = FormatValue(v);
                            fieldTypes[k] = v is int or long or double or decimal or float ? "number" : v is bool ? "bool" : "string";
                            matched = true;
                        }
                    }
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                }
            }
        }

        return Task.FromResult(new LensEvaluationResult(lens.Id, message.Id, matched, fields, fieldTypes, error));
    }

    private static MessageView ToMessageView(MessageRecord m) =>
        new(
            Id: m.Id,
            ThreadId: m.ThreadId,
            Subject: m.Subject,
            BodyText: m.BodyText,
            Snippet: m.Snippet,
            From: new EmailAddressView(m.From.Name, m.From.Email),
            To: m.To.Select(a => new EmailAddressView(a.Name, a.Email)).ToList(),
            Cc: m.Cc.Select(a => new EmailAddressView(a.Name, a.Email)).ToList(),
            Date: m.Date,
            IsRead: m.IsRead,
            IsStarred: m.IsStarred,
            HasListUnsubscribe: m.HasListUnsubscribe,
            AuthResults: m.AuthResults,
            Labels: m.Labels,
            Attachments: m.Attachments.Select(a => new AttachmentView(a.Filename, a.MimeType, a.SizeBytes)).ToList(),
            LinkHosts: m.LinkHosts,
            LocalScamScore: m.LocalScamScore);

    private static string FormatValue(object value) => value switch
    {
        DateTimeOffset dto => dto.ToString("O", CultureInfo.InvariantCulture),
        IFormattable fmt => fmt.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty
    };
}
