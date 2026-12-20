using System.Text.Json.Serialization;
using Mailien.Domain;
using Mailien.Scripting;
using Mailien.Scripting.Api;
using Mailien.Server.Config;
using Mailien.Server.Http;
using Mailien.Server.Store;
using Mailien.Specs;

namespace Mailien.Server.Automations;

public sealed class AutomationEndpoints
{
    public const int MaxSpecBodyBytes = 256 * 1024;
    public const int MaxEvaluateBodyBytes = 512 * 1024;

    private readonly ICloudStore _cloudStore;
    private readonly IPhase4Store _phase4Store;
    private readonly RoslynScriptCompiler _compiler;
    private readonly ServerRuleRunner _runner;
    private readonly ServerConfig _config;
    private readonly TimeProvider _timeProvider;

    public AutomationEndpoints(
        ICloudStore cloudStore,
        IPhase4Store phase4Store,
        RoslynScriptCompiler compiler,
        ServerRuleRunner runner,
        ServerConfig config,
        TimeProvider timeProvider)
    {
        _cloudStore = cloudStore;
        _phase4Store = phase4Store;
        _compiler = compiler;
        _runner = runner;
        _config = config;
        _timeProvider = timeProvider;
    }

    public async Task HandleGetSpecAsync(HttpContext ctx)
    {
        var userId = HttpJsonHelper.GetUserId(ctx);
        if (userId is null)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "unauthorized", "Authentication required.");
            return;
        }

        var record = await _phase4Store.GetServerAutomationAsync(userId.Value, ctx.RequestAborted);
        if (record is null)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status404NotFound, "not_found", "No server automation spec configured.");
            return;
        }

        await HttpJsonHelper.WriteJsonAsync(ctx, StatusCodes.Status200OK, new
        {
            spec_yaml = record.SpecYaml,
            enabled = record.Enabled,
            updated_at = record.UpdatedAt.ToUnixTimeSeconds()
        });
    }

    public async Task HandlePutSpecAsync(HttpContext ctx)
    {
        var userId = HttpJsonHelper.GetUserId(ctx);
        if (userId is null)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "unauthorized", "Authentication required.");
            return;
        }

        SubscriptionRecord sub;
        try
        {
            (_, sub) = await _cloudStore.GetUserAndSubscriptionAsync(userId.Value, ctx.RequestAborted);
        }
        catch (StoreException)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "unauthorized", "Account not active.");
            return;
        }

        var now = _timeProvider.GetUtcNow();
        if (_config.SelfHosted)
            sub = EntitlementEvaluator.SelfHostedSubscription(userId.Value);

        if (!EntitlementEvaluator.CanWriteSync(sub, now))
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status402PaymentRequired, "subscription_inactive",
                "Active Mailien Pro subscription required to configure server automations.");
            return;
        }

        var (ok, tooLarge, req) = await HttpJsonHelper.ReadJsonLimitedAsync<PutAutomationSpecRequest>(
            ctx.Request, MaxSpecBodyBytes, ctx.RequestAborted);
        if (tooLarge)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status413PayloadTooLarge, "payload_too_large",
                "Automation spec payload exceeds 256 KB limit.");
            return;
        }
        if (!ok || req is null || string.IsNullOrWhiteSpace(req.SpecYaml))
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "invalid_request", "'spec_yaml' is required.");
            return;
        }

        WorkspaceSpec spec;
        try
        {
            spec = WorkspaceSpecCodec.DeserializeYaml(req.SpecYaml);
        }
        catch (Exception ex)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "invalid_spec", $"Invalid YAML spec: {ex.Message}");
            return;
        }

        var validation = WorkspaceSpecValidator.Validate(spec);
        if (!validation.IsValid)
        {
            await HttpJsonHelper.WriteJsonAsync(ctx, StatusCodes.Status400BadRequest, new
            {
                error = new ApiErrorBody("invalid_spec", "Workspace spec failed schema validation."),
                diagnostics = validation.Errors.Select(e => new { code = e.Code, path = e.Path, message = e.Message }).ToList()
            });
            return;
        }

        foreach (var rule in spec.Rules)
        {
            if (string.Equals(rule.On, "schedule.cron", StringComparison.OrdinalIgnoreCase) &&
                !BackgroundAutomationService.TryParseCron(rule.Schedule, out _))
            {
                await HttpJsonHelper.WriteJsonAsync(ctx, StatusCodes.Status400BadRequest, new
                {
                    error = new ApiErrorBody("invalid_spec", $"Rule '{rule.Id}' has invalid cron expression."),
                    diagnostics = new[]
                    {
                        new { code = "MLN_CRON_INVALID", path = $"rules[{rule.Id}].schedule", message = $"Invalid cron expression '{rule.Schedule}'." }
                    }
                });
                return;
            }
        }

        var security = _compiler.AnalyzeWorkspaceSpec(spec);
        if (!security.IsValid)
        {
            await HttpJsonHelper.WriteJsonAsync(ctx, StatusCodes.Status422UnprocessableEntity, new
            {
                error = new ApiErrorBody("automation_security_violation", "Automation spec failed Roslyn sandbox security or capability checks."),
                diagnostics = security.Diagnostics.Select(d => new { code = d.Code, message = d.Message, line = d.Line, column = d.Column }).ToList()
            });
            return;
        }

        var canonicalYaml = WorkspaceSpecCodec.SerializeYaml(spec);
        var enabled = req.Enabled ?? true;
        var saved = await _phase4Store.UpsertServerAutomationAsync(userId.Value, canonicalYaml, enabled, now, ctx.RequestAborted);
        var serverRuleCount = spec.Rules.Count(r => r.Enabled && ServerRuleRunner.IsServerTarget(r.RunOn));

        await HttpJsonHelper.WriteJsonAsync(ctx, StatusCodes.Status200OK, new
        {
            spec_yaml = saved.SpecYaml,
            enabled = saved.Enabled,
            updated_at = saved.UpdatedAt.ToUnixTimeSeconds(),
            capabilities = security.Capabilities,
            server_rule_count = serverRuleCount
        });
    }

    public async Task HandleEvaluateAsync(HttpContext ctx)
    {
        var userId = HttpJsonHelper.GetUserId(ctx);
        if (userId is null)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "unauthorized", "Authentication required.");
            return;
        }

        var (ok, tooLarge, req) = await HttpJsonHelper.ReadJsonLimitedAsync<EvaluateRequest>(
            ctx.Request, MaxEvaluateBodyBytes, ctx.RequestAborted);
        if (tooLarge)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status413PayloadTooLarge, "payload_too_large",
                "Evaluation request exceeds 512 KB limit.");
            return;
        }
        if (!ok || req is null)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "invalid_request", "Invalid JSON payload.");
            return;
        }

        var record = await _phase4Store.GetServerAutomationAsync(userId.Value, ctx.RequestAborted);
        if (record is null)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status404NotFound, "not_found", "No server automation spec configured.");
            return;
        }

        if (!record.Enabled)
        {
            await HttpJsonHelper.WriteJsonAsync(ctx, StatusCodes.Status200OK, new
            {
                enabled = false,
                results = Array.Empty<object>(),
                runtime_errors = Array.Empty<object>(),
                evaluated_rules = Array.Empty<string>(),
                skipped_rules = Array.Empty<string>(),
                elapsed_ms = 0.0
            });
            return;
        }

        var now = req.Now ?? _timeProvider.GetUtcNow();
        var inputs = (req.Messages ?? []).Select(m => MapInput(m, now)).ToList();
        var eval = EvaluateRecord(record, inputs, now);

        await HttpJsonHelper.WriteJsonAsync(ctx, StatusCodes.Status200OK, new
        {
            enabled = true,
            results = eval.Results.Select(r => new
            {
                message_id = r.MessageId,
                matched_rules = r.MatchedRules,
                planned_actions = r.PlannedActions.Select(a => new { type = a.Type, @params = a.Params }).ToList(),
                extracted_annotations = r.ExtractedAnnotations
            }).ToList(),
            runtime_errors = eval.RuntimeErrors.Select(d => new
            {
                code = d.Code,
                message = d.Message,
                line = d.Line,
                column = d.Column
            }).ToList(),
            evaluated_rules = eval.EvaluatedRuleIds,
            skipped_rules = eval.SkippedRuleIds,
            elapsed_ms = eval.ElapsedMs
        });
    }

    public ServerEvaluationResult EvaluateRecord(
        ServerAutomationRecord record,
        IReadOnlyList<ServerEvaluationInput> inputs,
        DateTimeOffset now)
    {
        var spec = WorkspaceSpecCodec.DeserializeYaml(record.SpecYaml);
        return _runner.Evaluate(spec, inputs, now);
    }

    public static ServerEvaluationInput MapInput(EvaluationMessageDto dto, DateTimeOffset now)
    {
        var from = new EmailAddressView(dto.FromName ?? string.Empty, dto.FromEmail ?? string.Empty);
        var to = (dto.To ?? []).Select(a => new EmailAddressView(a.Name ?? string.Empty, a.Email ?? string.Empty)).ToList();
        var cc = (dto.Cc ?? []).Select(a => new EmailAddressView(a.Name ?? string.Empty, a.Email ?? string.Empty)).ToList();
        var attachments = (dto.Attachments ?? []).Select(a => new AttachmentView(a.Filename ?? string.Empty, a.MimeType ?? string.Empty, a.SizeBytes)).ToList();
        var msgId = string.IsNullOrWhiteSpace(dto.Id) ? Guid.NewGuid().ToString("N") : dto.Id;
        var threadId = string.IsNullOrWhiteSpace(dto.ThreadId) ? msgId : dto.ThreadId;

        var msg = new MessageView(
            Id: msgId,
            ThreadId: threadId,
            Subject: dto.Subject ?? string.Empty,
            BodyText: dto.BodyText ?? string.Empty,
            Snippet: dto.Snippet ?? string.Empty,
            From: from,
            To: to,
            Cc: cc,
            Date: dto.Date ?? now,
            IsRead: dto.IsRead,
            IsStarred: dto.IsStarred,
            HasListUnsubscribe: dto.HasListUnsubscribe,
            AuthResults: dto.AuthResults ?? string.Empty,
            Labels: dto.Labels ?? [],
            Attachments: attachments,
            LinkHosts: dto.LinkHosts ?? [],
            LocalScamScore: dto.LocalScamScore);

        var thread = new ThreadView(
            Id: threadId,
            Subject: dto.Subject ?? string.Empty,
            MessageCount: Math.Max(1, dto.ThreadMessageCount),
            UnreadCount: dto.IsRead ? 0 : 1,
            IsStarred: dto.IsStarred,
            Labels: dto.Labels ?? []);

        var sender = new SenderView(
            Email: dto.FromEmail ?? string.Empty,
            DisplayName: dto.FromName ?? string.Empty,
            InContacts: dto.SenderInContacts,
            Groups: dto.SenderGroups ?? [],
            HasSentReplyTo: dto.HasSentReplyTo);

        var domain = new DomainIntelView(
            Domain: from.Domain,
            AgeDays: dto.DomainAgeDays ?? -1,
            Registrar: dto.DomainRegistrar ?? string.Empty,
            HasMxRecord: dto.DomainHasMxRecord ?? true,
            HasWebRecord: dto.DomainHasWebRecord ?? true,
            EspHint: dto.DomainEspHint ?? string.Empty);

        var calendar = new CalendarView([], now);
        var me = new UserView(dto.MeEmail ?? string.Empty, dto.MeDisplayName ?? string.Empty);
        return new ServerEvaluationInput(msg, thread, sender, domain, calendar, me);
    }

    public sealed record EvaluationAddressDto(string? Name, string? Email);
    public sealed record EvaluationAttachmentDto(string? Filename, string? MimeType, long SizeBytes);

    public sealed record EvaluationMessageDto(
        string? Id,
        string? ThreadId,
        string? Subject,
        string? BodyText,
        string? Snippet,
        string? FromName,
        string? FromEmail,
        IReadOnlyList<EvaluationAddressDto>? To,
        IReadOnlyList<EvaluationAddressDto>? Cc,
        DateTimeOffset? Date,
        bool IsRead,
        bool IsStarred,
        bool HasListUnsubscribe,
        string? AuthResults,
        IReadOnlyList<string>? Labels,
        IReadOnlyList<EvaluationAttachmentDto>? Attachments,
        IReadOnlyList<string>? LinkHosts,
        int LocalScamScore,
        int ThreadMessageCount = 1,
        bool SenderInContacts = false,
        IReadOnlyList<string>? SenderGroups = null,
        bool HasSentReplyTo = false,
        int? DomainAgeDays = null,
        string? DomainRegistrar = null,
        bool? DomainHasMxRecord = null,
        bool? DomainHasWebRecord = null,
        string? DomainEspHint = null,
        string? MeEmail = null,
        string? MeDisplayName = null);

    private sealed record PutAutomationSpecRequest(
        [property: JsonPropertyName("spec_yaml")] string? SpecYaml,
        bool? Enabled);

    private sealed record EvaluateRequest(
        IReadOnlyList<EvaluationMessageDto>? Messages,
        DateTimeOffset? Now);
}
