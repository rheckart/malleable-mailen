using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mailien.Domain;
using Mailien.Server.Auth;
using Mailien.Server.Automations;
using Mailien.Server.Config;
using Mailien.Server.Http;
using Mailien.Server.Jobs;
using Mailien.Server.Store;
using Mailien.Specs;

namespace Mailien.Server.Mcp;

public sealed class RemoteMcpEndpoints
{
    public const string TokenPrefix = "mlm_";
    public const string ProtocolVersion = "2025-03-26";
    public const int MaxTokenRequestBytes = 8 * 1024;
    public const int MaxMcpBodyBytes = 512 * 1024;
    public const int MaxToolNameLength = 128;

    private static readonly HashSet<string> CoreToolNames = new(StringComparer.Ordinal)
    {
        "list_server_automations",
        "evaluate_server_rules",
        "schedule_job",
        "list_jobs",
        "send_scheduled_email",
        "delete_permanent_stub"
    };

    private readonly ICloudStore _cloudStore;
    private readonly IPhase4Store _phase4Store;
    private readonly AuthEndpoints _auth;
    private readonly AutomationEndpoints _automations;
    private readonly ServerConfig _config;
    private readonly TimeProvider _timeProvider;

    public RemoteMcpEndpoints(
        ICloudStore cloudStore,
        IPhase4Store phase4Store,
        AuthEndpoints auth,
        AutomationEndpoints automations,
        ServerConfig config,
        TimeProvider timeProvider)
    {
        _cloudStore = cloudStore;
        _phase4Store = phase4Store;
        _auth = auth;
        _automations = automations;
        _config = config;
        _timeProvider = timeProvider;
    }

    public async Task HandleCreateTokenAsync(HttpContext ctx)
    {
        var userId = HttpJsonHelper.GetUserId(ctx);
        if (userId is null)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "unauthorized", "Authentication required.");
            return;
        }

        var (ok, tooLarge, req) = await HttpJsonHelper.ReadJsonLimitedAsync<CreateMcpTokenRequest>(
            ctx.Request, MaxTokenRequestBytes, ctx.RequestAborted);
        if (tooLarge)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status413PayloadTooLarge, "payload_too_large", "Request body too large.");
            return;
        }
        if (!ok || req is null)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "invalid_request", "Invalid JSON payload.");
            return;
        }

        var name = (req.Name ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 128)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "invalid_request",
                "'name' is required and must be 1-128 characters.");
            return;
        }

        var now = _timeProvider.GetUtcNow();
        DateTimeOffset? expiresAt = null;
        if (req.ExpiresAt is { } explicitExp)
        {
            var expUtc = explicitExp.ToUniversalTime();
            if (expUtc <= now)
            {
                await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "invalid_request",
                    "'expires_at' must be in the future.");
                return;
            }
            expiresAt = expUtc;
        }
        else if (req.ExpiresInDays is { } days)
        {
            if (days is < 1 or > 3650)
            {
                await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "invalid_request",
                    "'expires_in_days' must be between 1 and 3650.");
                return;
            }
            expiresAt = now.AddDays(days);
        }

        var scopes = NormalizeScopes(req.Scopes);
        var plaintext = TokenPrefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var hash = Ed25519KeyLoader.Sha256Bytes(plaintext);

        var created = await _phase4Store.CreateMcpTokenAsync(
            userId.Value,
            name,
            hash,
            scopes,
            allowSend: req.AllowSend ?? false,
            allowPermanentDelete: req.AllowPermanentDelete ?? false,
            expiresAt: expiresAt,
            now: now,
            ct: ctx.RequestAborted);

        await HttpJsonHelper.WriteJsonAsync(ctx, StatusCodes.Status201Created, new
        {
            id = created.Id.ToString(),
            name = created.Name,
            token = plaintext,
            scopes = created.Scopes,
            allow_send = created.AllowSend,
            allow_permanent_delete = created.AllowPermanentDelete,
            expires_at = created.ExpiresAt?.ToUnixTimeSeconds(),
            created_at = created.CreatedAt.ToUnixTimeSeconds()
        });
    }

    public async Task HandleListTokensAsync(HttpContext ctx)
    {
        var userId = HttpJsonHelper.GetUserId(ctx);
        if (userId is null)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "unauthorized", "Authentication required.");
            return;
        }

        var tokens = await _phase4Store.ListMcpTokensAsync(userId.Value, ctx.RequestAborted);
        await HttpJsonHelper.WriteJsonAsync(ctx, StatusCodes.Status200OK, new
        {
            // Never return token hashes or plaintext tokens.
            tokens = tokens.Select(t => new
            {
                id = t.Id.ToString(),
                name = t.Name,
                scopes = t.Scopes,
                allow_send = t.AllowSend,
                allow_permanent_delete = t.AllowPermanentDelete,
                expires_at = t.ExpiresAt?.ToUnixTimeSeconds(),
                revoked_at = t.RevokedAt?.ToUnixTimeSeconds(),
                created_at = t.CreatedAt.ToUnixTimeSeconds()
            }).ToList()
        });
    }

    public async Task HandleRevokeTokenAsync(HttpContext ctx, string id)
    {
        var userId = HttpJsonHelper.GetUserId(ctx);
        if (userId is null)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "unauthorized", "Authentication required.");
            return;
        }

        if (!Guid.TryParse(id, out var tokenId) || tokenId == Guid.Empty)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "invalid_id", "Invalid token UUID.");
            return;
        }

        try
        {
            await _phase4Store.RevokeMcpTokenAsync(tokenId, userId.Value, _timeProvider.GetUtcNow(), ctx.RequestAborted);
            ctx.Response.StatusCode = StatusCodes.Status204NoContent;
        }
        catch (StoreException ex) when (ex.Kind == StoreErrorKind.NotFound)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status404NotFound, "not_found", ex.Message);
        }
        catch (StoreException ex) when (ex.Kind == StoreErrorKind.Forbidden)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status403Forbidden, "forbidden", ex.Message);
        }
    }

    public async Task HandleListAuditAsync(HttpContext ctx)
    {
        var userId = HttpJsonHelper.GetUserId(ctx);
        if (userId is null)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "unauthorized", "Authentication required.");
            return;
        }

        var limit = 100;
        if (int.TryParse(ctx.Request.Query["limit"].ToString(), out var parsed))
            limit = Math.Clamp(parsed, 1, 500);

        var entries = await _phase4Store.ListMcpAuditAsync(userId.Value, limit, ctx.RequestAborted);
        await HttpJsonHelper.WriteJsonAsync(ctx, StatusCodes.Status200OK, new
        {
            entries = entries.Select(e => new
            {
                id = e.Id,
                token_id = e.TokenId?.ToString(),
                tool_name = e.ToolName,
                ok = e.Ok,
                executed_at = e.ExecutedAt.ToUnixTimeSeconds()
            }).ToList()
        });
    }

    public async Task HandleMcpPostAsync(HttpContext ctx)
    {
        var now = _timeProvider.GetUtcNow();
        var principal = await AuthenticateMcpAsync(ctx, now);
        if (principal is null)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "unauthorized",
                "Valid MCP token or Ed25519 access token is required.");
            return;
        }

        var (ok, tooLarge, rawBytes) = await HttpJsonHelper.ReadRawLimitedAsync(ctx.Request, MaxMcpBodyBytes, ctx.RequestAborted);
        if (tooLarge)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status413PayloadTooLarge, "payload_too_large",
                "MCP payload exceeds 512 KB limit.");
            return;
        }
        if (!ok || rawBytes.Length == 0)
        {
            await WriteJsonRpcAsync(ctx, StatusCodes.Status400BadRequest, JsonRpcError(null, -32700, "Empty or unreadable JSON-RPC body."));
            return;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(rawBytes);
        }
        catch (JsonException)
        {
            await WriteJsonRpcAsync(ctx, StatusCodes.Status400BadRequest, JsonRpcError(null, -32700, "Parse error: invalid JSON."));
            return;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                var responses = new List<object>();
                foreach (var item in root.EnumerateArray())
                {
                    var single = await DispatchJsonRpcAsync(item, principal, now, ctx.RequestAborted);
                    if (single is not null)
                        responses.Add(single);
                }

                if (responses.Count == 0)
                {
                    ctx.Response.StatusCode = StatusCodes.Status202Accepted;
                    return;
                }

                await WriteJsonRpcAsync(ctx, StatusCodes.Status200OK, responses);
                return;
            }

            if (root.ValueKind != JsonValueKind.Object)
            {
                await WriteJsonRpcAsync(ctx, StatusCodes.Status400BadRequest, JsonRpcError(null, -32600, "Invalid Request."));
                return;
            }

            var response = await DispatchJsonRpcAsync(root, principal, now, ctx.RequestAborted);
            if (response is null)
            {
                ctx.Response.StatusCode = StatusCodes.Status202Accepted;
                return;
            }

            await WriteJsonRpcAsync(ctx, StatusCodes.Status200OK, response);
        }
    }

    private async Task<McpPrincipal?> AuthenticateMcpAsync(HttpContext ctx, DateTimeOffset now)
    {
        var authz = ctx.Request.Headers.Authorization.ToString().Trim();
        if (authz.Length < 8 || !authz.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return null;

        var bearer = authz[7..].Trim();
        if (string.IsNullOrEmpty(bearer))
            return null;

        if (bearer.StartsWith(TokenPrefix, StringComparison.Ordinal))
        {
            var hash = Ed25519KeyLoader.Sha256Bytes(bearer);
            var token = await _phase4Store.FindActiveMcpTokenByHashAsync(hash, now, ctx.RequestAborted);
            if (token is null)
                return null;

            return new McpPrincipal(token.UserId, token.Id, token.Scopes, token.AllowSend, token.AllowPermanentDelete);
        }

        var jwtUserId = _auth.TryAuthenticateHeader(ctx);
        if (jwtUserId is null)
            return null;

        // Least privilege: direct JWT sessions default allow_send and allow_permanent_delete to false.
        // Callers must mint an explicit scoped mlm_ token to authorize sending or permanent deletion.
        return new McpPrincipal(jwtUserId.Value, null, ["mcp:read"], false, false);
    }

    private async Task<object?> DispatchJsonRpcAsync(
        JsonElement req,
        McpPrincipal principal,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (req.ValueKind != JsonValueKind.Object)
            return JsonRpcError(null, -32600, "Invalid Request.");

        var hasId = req.TryGetProperty("id", out var idElem);
        object? id = hasId ? CloneId(idElem) : null;

        if (!req.TryGetProperty("method", out var methodProp) || methodProp.ValueKind != JsonValueKind.String)
            return hasId ? JsonRpcError(id, -32600, "Invalid Request: missing method.") : null;

        var method = methodProp.GetString() ?? string.Empty;
        if (!hasId)
            return null; // Notification

        var @params = req.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object
            ? p
            : default;

        return method switch
        {
            "initialize" => JsonRpcResult(id, new
            {
                protocolVersion = ProtocolVersion,
                capabilities = new
                {
                    tools = new { listChanged = true },
                    resources = new { listChanged = true },
                    prompts = new { listChanged = true }
                },
                serverInfo = new
                {
                    name = "mailien-cloud-mcp",
                    version = "1.0.0"
                }
            }),
            "ping" => JsonRpcResult(id, new { }),
            "tools/list" => JsonRpcResult(id, await HandleToolsListAsync(principal, ct)),
            "tools/call" => await HandleToolsCallAsync(id, @params, principal, now, ct),
            "resources/list" => JsonRpcResult(id, await HandleResourcesListAsync(principal, ct)),
            "resources/read" => await HandleResourcesReadAsync(id, @params, principal, ct),
            "prompts/list" => JsonRpcResult(id, await HandlePromptsListAsync(principal, ct)),
            "prompts/get" => await HandlePromptsGetAsync(id, @params, principal, ct),
            _ => JsonRpcError(id, -32601, $"Method not found: '{method}'.")
        };
    }

    private async Task<object> HandleToolsListAsync(McpPrincipal principal, CancellationToken ct)
    {
        var tools = new List<object>
        {
            new
            {
                name = "list_server_automations",
                description = "Lists the user's active server automation rules, lenses, and MCP exports.",
                inputSchema = new { type = "object", properties = new { } }
            },
            new
            {
                name = "evaluate_server_rules",
                description = "Evaluates active server rules (run_on: server | both) against supplied sanitized message descriptors.",
                inputSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        messages = new { type = "array", description = "Sanitized evaluation message objects." }
                    }
                }
            },
            new
            {
                name = "schedule_job",
                description = "Schedules a job (scheduled_send, snooze, or cron_digest). scheduled_send requires allow_send.",
                inputSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        kind = new { type = "string", @enum = new[] { "scheduled_send", "snooze", "cron_digest" } },
                        run_at = new { type = "string", description = "Future ISO-8601 timestamp." },
                        payload_json = new { type = "string" }
                    },
                    required = new[] { "kind", "run_at" }
                }
            },
            new
            {
                name = "list_jobs",
                description = "Lists the caller's scheduled jobs with optional status filter.",
                inputSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        status = new { type = "string" }
                    }
                }
            },
            new
            {
                name = "send_scheduled_email",
                description = "Queues a scheduled_send email job. Strictly requires token allow_send=true.",
                inputSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        run_at = new { type = "string", description = "Future ISO-8601 timestamp." },
                        payload_json = new { type = "string" }
                    },
                    required = new[] { "run_at" }
                }
            },
            new
            {
                name = "delete_permanent_stub",
                description = "Authorization-gated stub for permanent deletion. Strictly requires token allow_permanent_delete=true.",
                inputSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        thread_id = new { type = "string" }
                    }
                }
            }
        };

        var (_, exports) = await LoadActiveSpecAsync(principal.UserId, ct);
        foreach (var exp in exports.Where(e => string.Equals(e.Kind, "tool", StringComparison.OrdinalIgnoreCase)))
        {
            var toolName = ResolveDynamicToolName(exp.Name);
            tools.Add(new
            {
                name = toolName,
                description = exp.Description,
                inputSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        query = new { type = "string", description = "Optional filter query." }
                    }
                }
            });
        }

        return new { tools };
    }

    private async Task<object> HandleToolsCallAsync(
        object? id,
        JsonElement @params,
        McpPrincipal principal,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var toolName = @params.ValueKind == JsonValueKind.Object &&
                       @params.TryGetProperty("name", out var n) &&
                       n.ValueKind == JsonValueKind.String
            ? n.GetString() ?? string.Empty
            : string.Empty;

        var safeToolName = string.IsNullOrWhiteSpace(toolName)
            ? "(missing)"
            : (CoreToolNames.Contains(toolName) ? toolName : "(unknown)");

        var args = @params.ValueKind == JsonValueKind.Object &&
                   @params.TryGetProperty("arguments", out var a) &&
                   a.ValueKind == JsonValueKind.Object
            ? a
            : default;

        var auditOk = false;
        try
        {
            if (string.IsNullOrWhiteSpace(toolName))
                return JsonRpcError(id, -32602, "Missing tool name.");

            switch (toolName)
            {
                case "list_server_automations":
                {
                    var rec = await _phase4Store.GetServerAutomationAsync(principal.UserId, ct);
                    if (rec is null)
                    {
                        auditOk = true;
                        return ToolTextResult(id, JsonSerializer.Serialize(new { configured = false, enabled = false, rules = Array.Empty<object>(), mcp_exports = Array.Empty<object>() }));
                    }
                    var spec = TryDeserializeSpec(rec.SpecYaml);
                    auditOk = true;
                    return ToolTextResult(id, JsonSerializer.Serialize(new
                    {
                        configured = true,
                        enabled = rec.Enabled,
                        updated_at = rec.UpdatedAt.ToUnixTimeSeconds(),
                        rules = spec?.Rules.Select(r => new { id = r.Id, name = r.Name, enabled = r.Enabled, on = r.On, run_on = r.RunOn, schedule = r.Schedule }).ToList() ?? [],
                        lenses = spec?.Lenses.Select(l => new { id = l.Id, name = l.Name, annotation_namespace = l.AnnotationNamespace }).ToList() ?? [],
                        mcp_exports = spec?.McpExports.Select(e => new { id = e.Id, kind = e.Kind, name = e.Name, read_only = e.ReadOnly }).ToList() ?? []
                    }));
                }

                case "evaluate_server_rules":
                {
                    var rec = await _phase4Store.GetServerAutomationAsync(principal.UserId, ct);
                    if (rec is null || !rec.Enabled)
                    {
                        auditOk = true;
                        return ToolTextResult(id, JsonSerializer.Serialize(new { enabled = rec?.Enabled ?? false, results = Array.Empty<object>(), runtime_errors = Array.Empty<object>() }));
                    }

                    IReadOnlyList<ServerEvaluationInput> inputs;
                    try
                    {
                        inputs = ParseEvaluationInputs(args, now);
                    }
                    catch (JsonException)
                    {
                        return JsonRpcError(id, -32602, "Invalid 'messages' payload.");
                    }

                    var eval = _automations.EvaluateRecord(rec, inputs, now);
                    auditOk = true;
                    return ToolTextResult(id, JsonSerializer.Serialize(new
                    {
                        enabled = true,
                        results = eval.Results.Select(r => new
                        {
                            message_id = r.MessageId,
                            matched_rules = r.MatchedRules,
                            planned_actions = r.PlannedActions.Select(pa => new { type = pa.Type, @params = pa.Params }).ToList(),
                            extracted_annotations = r.ExtractedAnnotations
                        }).ToList(),
                        runtime_errors = eval.RuntimeErrors.Select(d => new { code = d.Code, message = d.Message }).ToList(),
                        evaluated_rules = eval.EvaluatedRuleIds,
                        skipped_rules = eval.SkippedRuleIds
                    }));
                }

                case "list_jobs":
                {
                    var statusFilter = GetOptionalString(args, "status");
                    var jobs = await _phase4Store.ListJobsAsync(principal.UserId, statusFilter, ct);
                    auditOk = true;
                    return ToolTextResult(id, JsonSerializer.Serialize(new { jobs = jobs.Select(JobEndpoints.ToDto).ToList() }));
                }

                case "schedule_job":
                {
                    var kind = (GetOptionalString(args, "kind") ?? string.Empty).Trim();
                    if (!JobEndpoints.IsValidKind(kind))
                        return ToolErrorResult(id, "Invalid kind. Expected scheduled_send, snooze, or cron_digest.");

                    if (kind == ScheduledJobKinds.ScheduledSend && !principal.AllowSend)
                        return ToolErrorResult(id, "Permission denied: allow_send is not enabled for this token.");

                    if (!await CanWriteAsync(principal.UserId, now, ct))
                        return ToolErrorResult(id, "Active subscription required to schedule jobs.");

                    var runAtRaw = GetOptionalString(args, "run_at");
                    if (!DateTimeOffset.TryParse(runAtRaw, out var runAt) || runAt.ToUniversalTime() <= now)
                        return ToolErrorResult(id, "A future ISO-8601 run_at timestamp is required.");

                    var (pOk, pTooLarge, payloadJson, pErr) = ExtractArgPayload(args);
                    if (!pOk || pTooLarge)
                        return ToolErrorResult(id, pErr);

                    var job = await _phase4Store.CreateJobAsync(principal.UserId, kind, runAt.ToUniversalTime(), payloadJson, now, ct);
                    auditOk = true;
                    return ToolTextResult(id, JsonSerializer.Serialize(JobEndpoints.ToDto(job)));
                }

                case "send_scheduled_email":
                {
                    if (!principal.AllowSend)
                        return ToolErrorResult(id, "Permission denied: allow_send is not enabled for this token.");

                    if (!await CanWriteAsync(principal.UserId, now, ct))
                        return ToolErrorResult(id, "Active subscription required to schedule outbound mail.");

                    var runAtRaw = GetOptionalString(args, "run_at");
                    if (!DateTimeOffset.TryParse(runAtRaw, out var runAt) || runAt.ToUniversalTime() <= now)
                        return ToolErrorResult(id, "A future ISO-8601 run_at timestamp is required.");

                    var (pOk, pTooLarge, payloadJson, pErr) = ExtractArgPayload(args);
                    if (!pOk || pTooLarge)
                        return ToolErrorResult(id, pErr);

                    var job = await _phase4Store.CreateJobAsync(
                        principal.UserId, ScheduledJobKinds.ScheduledSend, runAt.ToUniversalTime(), payloadJson, now, ct);
                    auditOk = true;
                    return ToolTextResult(id, JsonSerializer.Serialize(JobEndpoints.ToDto(job)));
                }

                case "delete_permanent_stub":
                {
                    if (!principal.AllowPermanentDelete)
                        return ToolErrorResult(id, "Permission denied: allow_permanent_delete is not enabled for this token.");

                    auditOk = true;
                    return ToolTextResult(id, JsonSerializer.Serialize(new
                    {
                        deleted = false,
                        stub = true,
                        message = "Permanent delete authorized by token; mailbox storage resides on client devices."
                    }));
                }

                default:
                {
                    var (_, exports) = await LoadActiveSpecAsync(principal.UserId, ct);
                    var dynamicExport = exports.FirstOrDefault(e =>
                        string.Equals(e.Kind, "tool", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(ResolveDynamicToolName(e.Name), toolName, StringComparison.Ordinal));

                    if (dynamicExport is null)
                        return JsonRpcError(id, -32602, "Unknown tool.");

                    safeToolName = toolName.Length > MaxToolNameLength ? toolName[..MaxToolNameLength] : toolName;
                    auditOk = true;
                    return ToolTextResult(id, JsonSerializer.Serialize(new
                    {
                        export_id = dynamicExport.Id,
                        name = dynamicExport.Name,
                        kind = dynamicExport.Kind,
                        description = dynamicExport.Description,
                        query = dynamicExport.Query,
                        annotation_namespace = dynamicExport.AnnotationNamespace,
                        action_type = dynamicExport.ActionType,
                        read_only = dynamicExport.ReadOnly,
                        storage_note = "Mailien Cloud is zero-knowledge; live mailbox rows are queried on the client MCP endpoint."
                    }));
                }
            }
        }
        finally
        {
            // Zero-content privacy invariant: record ONLY tool_name, ok, executed_at (plus user/token IDs).
            await _phase4Store.AppendMcpAuditAsync(principal.UserId, principal.TokenId, safeToolName, auditOk, now, ct);
        }
    }

    private async Task<object> HandleResourcesListAsync(McpPrincipal principal, CancellationToken ct)
    {
        var (_, exports) = await LoadActiveSpecAsync(principal.UserId, ct);
        var resources = exports
            .Where(e => string.Equals(e.Kind, "resource", StringComparison.OrdinalIgnoreCase))
            .Select(e => new
            {
                uri = BuildExportResourceUri(e.Id),
                name = e.Name,
                description = e.Description,
                mimeType = "application/json"
            })
            .ToList();

        return new { resources };
    }

    private async Task<object> HandleResourcesReadAsync(
        object? id,
        JsonElement @params,
        McpPrincipal principal,
        CancellationToken ct)
    {
        var uri = GetOptionalString(@params, "uri");
        if (string.IsNullOrWhiteSpace(uri))
            return JsonRpcError(id, -32602, "Resource URI is required.");

        var (_, exports) = await LoadActiveSpecAsync(principal.UserId, ct);
        var match = exports.FirstOrDefault(e =>
            string.Equals(e.Kind, "resource", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(BuildExportResourceUri(e.Id), uri, StringComparison.Ordinal));

        if (match is null)
            return JsonRpcError(id, -32002, $"Resource not found: '{uri}'.");

        var text = JsonSerializer.Serialize(new
        {
            id = match.Id,
            name = match.Name,
            description = match.Description,
            query = match.Query,
            annotation_namespace = match.AnnotationNamespace,
            read_only = match.ReadOnly,
            storage_note = "Mailien Cloud is zero-knowledge; mailbox contents stay E2EE on client devices."
        });

        return JsonRpcResult(id, new
        {
            contents = new[]
            {
                new { uri, mimeType = "application/json", text }
            }
        });
    }

    private async Task<object> HandlePromptsListAsync(McpPrincipal principal, CancellationToken ct)
    {
        var (_, exports) = await LoadActiveSpecAsync(principal.UserId, ct);
        var prompts = exports
            .Where(e => string.Equals(e.Kind, "prompt", StringComparison.OrdinalIgnoreCase))
            .Select(e => new
            {
                name = e.Name,
                description = e.Description,
                arguments = Array.Empty<object>()
            })
            .ToList();

        return new { prompts };
    }

    private async Task<object> HandlePromptsGetAsync(
        object? id,
        JsonElement @params,
        McpPrincipal principal,
        CancellationToken ct)
    {
        var name = GetOptionalString(@params, "name");
        if (string.IsNullOrWhiteSpace(name))
            return JsonRpcError(id, -32602, "Prompt name is required.");

        var (_, exports) = await LoadActiveSpecAsync(principal.UserId, ct);
        var match = exports.FirstOrDefault(e =>
            string.Equals(e.Kind, "prompt", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(e.Name, name, StringComparison.Ordinal));

        if (match is null)
            return JsonRpcError(id, -32602, $"Prompt not found: '{name}'.");

        return JsonRpcResult(id, new
        {
            description = match.Description,
            messages = new[]
            {
                new
                {
                    role = "user",
                    content = new
                    {
                        type = "text",
                        text = string.IsNullOrWhiteSpace(match.Query)
                            ? match.Description
                            : $"{match.Description}\nQuery: {match.Query}"
                    }
                }
            }
        });
    }

    private async Task<(WorkspaceSpec? Spec, IReadOnlyList<McpExportSpec> Exports)> LoadActiveSpecAsync(Guid userId, CancellationToken ct)
    {
        var rec = await _phase4Store.GetServerAutomationAsync(userId, ct);
        if (rec is null || !rec.Enabled)
            return (null, []);

        var spec = TryDeserializeSpec(rec.SpecYaml);
        return (spec, spec?.McpExports ?? []);
    }

    private async Task<bool> CanWriteAsync(Guid userId, DateTimeOffset now, CancellationToken ct)
    {
        if (_config.SelfHosted)
            return true;

        try
        {
            var (_, sub) = await _cloudStore.GetUserAndSubscriptionAsync(userId, ct);
            return EntitlementEvaluator.CanWriteSync(sub, now);
        }
        catch (StoreException)
        {
            return false;
        }
    }

    private static string ResolveDynamicToolName(string rawName) =>
        CoreToolNames.Contains(rawName) ? $"spec.{rawName}" : rawName;

    private static string BuildExportResourceUri(string exportId) =>
        $"mailien://exports/{Uri.EscapeDataString(exportId)}";

    private static WorkspaceSpec? TryDeserializeSpec(string yaml)
    {
        try
        {
            return WorkspaceSpecCodec.DeserializeYaml(yaml);
        }
        catch
        {
            return null;
        }
    }

    private static IReadOnlyList<string> NormalizeScopes(IReadOnlyList<string>? raw)
    {
        if (raw is null || raw.Count == 0)
            return ["mcp:read"];

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in raw)
        {
            var trimmed = (s ?? string.Empty).Trim();
            if (trimmed.Length is 0 or > 64)
                continue;
            if (seen.Add(trimmed))
                result.Add(trimmed);
            if (result.Count >= 32)
                break;
        }

        return result.Count == 0 ? ["mcp:read"] : result;
    }

    private static IReadOnlyList<ServerEvaluationInput> ParseEvaluationInputs(JsonElement args, DateTimeOffset now)
    {
        if (args.ValueKind != JsonValueKind.Object ||
            !args.TryGetProperty("messages", out var msgsProp) ||
            msgsProp.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var dtos = JsonSerializer.Deserialize<List<AutomationEndpoints.EvaluationMessageDto>>(
            msgsProp.GetRawText(), HttpJsonHelper.SnakeCaseJsonOptions);

        return dtos is null ? [] : dtos.Select(d => AutomationEndpoints.MapInput(d, now)).ToList();
    }

    private static (bool Ok, bool TooLarge, string PayloadJson, string Error) ExtractArgPayload(JsonElement args)
    {
        string? rawStr = GetOptionalString(args, "payload_json");
        JsonElement? elem = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("payload", out var p)
            ? p
            : null;
        return JobEndpoints.NormalizePayload(rawStr, elem);
    }

    private static string? GetOptionalString(JsonElement obj, string propName) =>
        obj.ValueKind == JsonValueKind.Object &&
        obj.TryGetProperty(propName, out var prop) &&
        prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static object? CloneId(JsonElement idElem) => idElem.ValueKind switch
    {
        JsonValueKind.Number when idElem.TryGetInt64(out var l) => l,
        JsonValueKind.Number => idElem.GetDouble(),
        JsonValueKind.String => idElem.GetString(),
        _ => null
    };

    private static object JsonRpcResult(object? id, object result) => new
    {
        jsonrpc = "2.0",
        id,
        result
    };

    private static object JsonRpcError(object? id, int code, string message) => new
    {
        jsonrpc = "2.0",
        id,
        error = new { code, message }
    };

    private static object ToolTextResult(object? id, string text) =>
        JsonRpcResult(id, new
        {
            content = new[] { new { type = "text", text } },
            isError = false
        });

    private static object ToolErrorResult(object? id, string message) =>
        JsonRpcResult(id, new
        {
            content = new[] { new { type = "text", text = message } },
            isError = true
        });

    private static async Task WriteJsonRpcAsync(HttpContext ctx, int statusCode, object payload)
    {
        ctx.Response.StatusCode = statusCode;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        await JsonSerializer.SerializeAsync(ctx.Response.Body, payload, (JsonSerializerOptions?)null, ctx.RequestAborted);
    }

    private sealed record McpPrincipal(
        Guid UserId,
        Guid? TokenId,
        IReadOnlyList<string> Scopes,
        bool AllowSend,
        bool AllowPermanentDelete);

    private sealed record CreateMcpTokenRequest(
        string? Name,
        IReadOnlyList<string>? Scopes,
        [property: JsonPropertyName("allow_send")] bool? AllowSend,
        [property: JsonPropertyName("allow_permanent_delete")] bool? AllowPermanentDelete,
        [property: JsonPropertyName("expires_in_days")] int? ExpiresInDays,
        [property: JsonPropertyName("expires_at")] DateTimeOffset? ExpiresAt);
}
