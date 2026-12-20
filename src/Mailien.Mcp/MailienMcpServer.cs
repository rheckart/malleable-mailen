using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mailien.AI;
using Mailien.Domain;
using Mailien.Domain.Contracts;
using Mailien.Scripting;
using Mailien.Specs;
using static Mailien.Mcp.JsonRpcHelpers;

namespace Mailien.Mcp;

/// <summary>
/// Full JSON-RPC 2.0 MCP server implementing Mailien's 31 core tools,
/// 4 WorkspaceSpec sculpting tools, and dynamic WorkspaceSpec.McpExports registration.
/// </summary>
public sealed partial class MailienMcpServer
{
    private readonly MailienMcpOptions _options;
    private readonly RoslynScriptCompiler _compiler;
    private readonly InboxSimulator _simulator;
    private readonly WorkspaceSculptorService? _sculptor;
    private McpPolicy _policy;

    public MailienMcpServer(MailienMcpOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        if (_options.LocalStore is null)
            throw new ArgumentException("LocalStore is required.", nameof(options));

        _policy = _options.Policy;
        _compiler = _options.ScriptCompiler ?? new RoslynScriptCompiler();
        _simulator = _options.Simulator ?? new InboxSimulator(_compiler);
        _sculptor = _options.SculptorService ?? (_options.ChatClient is not null
            ? new WorkspaceSculptorService(_options.ChatClient, _compiler)
            : null);
    }

    public McpPolicy Policy
    {
        get => Volatile.Read(ref _policy);
        set => Volatile.Write(ref _policy, value ?? throw new ArgumentNullException(nameof(value)));
    }

    public async Task<byte[]?> HandlePayloadAsync(ReadOnlyMemory<byte> rawJson, CancellationToken ct = default)
    {
        var text = Encoding.UTF8.GetString(rawJson.Span);
        var response = await HandlePayloadAsync(text, ct).ConfigureAwait(false);
        return response is null ? null : Encoding.UTF8.GetBytes(response);
    }

    /// <summary>
    /// Handles a JSON-RPC 2.0 request or batch array.
    /// Returns null when no response should be sent (notifications only).
    /// </summary>
    public async Task<string?> HandlePayloadAsync(string rawJson, CancellationToken ct = default)
    {
        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(rawJson);
        }
        catch (JsonException ex)
        {
            return MakeErrorResponse(null, -32700, $"Parse error: {ex.Message}").ToJsonString();
        }

        if (parsed is JsonObject single)
        {
            var (resp, hasResp) = await HandleSingleRequestAsync(single, ct).ConfigureAwait(false);
            return hasResp && resp is not null ? resp.ToJsonString() : null;
        }

        if (parsed is JsonArray batch)
        {
            if (batch.Count == 0)
                return MakeErrorResponse(null, -32600, "Empty JSON-RPC batch.").ToJsonString();

            var responses = new JsonArray();
            foreach (var item in batch)
            {
                if (item is not JsonObject itemObj)
                {
                    responses.Add(MakeErrorResponse(null, -32600, "Invalid Request in batch."));
                    continue;
                }

                var (resp, hasResp) = await HandleSingleRequestAsync(itemObj, ct).ConfigureAwait(false);
                if (hasResp && resp is not null)
                    responses.Add(resp);
            }

            return responses.Count == 0 ? null : responses.ToJsonString();
        }

        return MakeErrorResponse(null, -32600, "Invalid Request").ToJsonString();
    }

    public async Task<JsonArray> ListToolsJsonAsync(CancellationToken ct = default)
    {
        var tools = McpToolCatalog.BuildBuiltInTools();
        var spec = await LoadActiveWorkspaceSpecAsync(ct).ConfigureAwait(false);
        if (spec is not null)
            AppendDynamicTools(tools, spec);
        return tools;
    }

    public async Task<JsonArray> ListResourcesJsonAsync(CancellationToken ct = default)
    {
        var resources = McpToolCatalog.BuildBuiltInResources();
        var spec = await LoadActiveWorkspaceSpecAsync(ct).ConfigureAwait(false);
        if (spec is not null)
            AppendDynamicResources(resources, spec);
        return resources;
    }

    public JsonArray ListResourceTemplatesJson() => McpToolCatalog.BuildResourceTemplates();

    public async Task<JsonArray> ListPromptsJsonAsync(CancellationToken ct = default)
    {
        var prompts = McpToolCatalog.BuildBuiltInPrompts();
        var spec = await LoadActiveWorkspaceSpecAsync(ct).ConfigureAwait(false);
        if (spec is not null)
            AppendDynamicPrompts(prompts, spec);
        return prompts;
    }

    private async Task<(JsonObject? Response, bool HasResponse)> HandleSingleRequestAsync(
        JsonObject req,
        CancellationToken ct)
    {
        var hasId = req.TryGetPropertyValue("id", out var idNode);
        var jsonrpc = GetString(req, "jsonrpc");
        var method = GetString(req, "method");

        if (jsonrpc != "2.0" || string.IsNullOrEmpty(method))
        {
            if (!hasId)
                return (null, false);
            return (MakeErrorResponse(idNode, -32600, "Invalid Request"), true);
        }

        // JSON-RPC notifications have no "id" and must never produce a response body.
        if (!hasId)
            return (null, false);

        var policy = Policy;
        if (!policy.Enabled && method != "ping")
            return (MakeErrorResponse(idNode, -32001, "Mailien MCP server is disabled by policy."), true);

        var paramsObj = req.TryGetPropertyValue("params", out var pNode) && pNode is JsonObject po
            ? po
            : new JsonObject();

        switch (method)
        {
            case "initialize":
            {
                var clientProto = GetString(paramsObj, "protocolVersion");
                var negotiated = clientProto is "2024-11-05" or "2025-03-26"
                    ? clientProto
                    : DefaultProtocolVersion;

                var result = new JsonObject
                {
                    ["protocolVersion"] = negotiated,
                    ["capabilities"] = new JsonObject
                    {
                        ["tools"] = new JsonObject { ["listChanged"] = false },
                        ["resources"] = new JsonObject { ["subscribe"] = false, ["listChanged"] = false },
                        ["prompts"] = new JsonObject { ["listChanged"] = false }
                    },
                    ["serverInfo"] = new JsonObject
                    {
                        ["name"] = "mailien",
                        ["version"] = _options.ServerVersion
                    },
                    ["instructions"] =
                        "Mailien MCP provides access to configured email accounts, calendars, contacts, Scam Shield, " +
                        "dynamic WorkspaceSpec exports, and malleable workspace sculpting tools. " +
                        "Sending email and permanent deletion require explicit policy flags."
                };
                return (MakeResultResponse(idNode, result), true);
            }

            case "ping":
                return (MakeResultResponse(idNode, new JsonObject()), true);

            case "tools/list":
            {
                var tools = await ListToolsJsonAsync(ct).ConfigureAwait(false);
                return (MakeResultResponse(idNode, new JsonObject { ["tools"] = tools }), true);
            }

            case "tools/call":
            {
                var toolName = GetString(paramsObj, "name").Trim();
                if (string.IsNullOrEmpty(toolName))
                    return (MakeErrorResponse(idNode, -32602, "Missing required 'name' parameter."), true);

                var arguments = paramsObj.TryGetPropertyValue("arguments", out var argsNode) && argsNode is JsonObject ao
                    ? ao
                    : new JsonObject();

                var (payload, isError) = await DispatchToolAsync(toolName, arguments, policy, ct).ConfigureAwait(false);
                var auditName = await ResolveAuditToolNameAsync(toolName, ct).ConfigureAwait(false);
                EmitAudit(auditName, !isError);
                return (MakeResultResponse(idNode, MakeToolCallResponse(payload, isError)), true);
            }

            case "resources/list":
            {
                var resources = await ListResourcesJsonAsync(ct).ConfigureAwait(false);
                return (MakeResultResponse(idNode, new JsonObject { ["resources"] = resources }), true);
            }

            case "resources/templates/list":
                return (MakeResultResponse(idNode, new JsonObject { ["resourceTemplates"] = ListResourceTemplatesJson() }), true);

            case "resources/read":
            {
                var uri = GetString(paramsObj, "uri").Trim();
                if (string.IsNullOrEmpty(uri))
                    return (MakeErrorResponse(idNode, -32602, "Missing required 'uri' parameter."), true);

                var (res, errCode, errMsg) = await DispatchResourceReadAsync(uri, ct).ConfigureAwait(false);
                if (errCode != 0)
                    return (MakeErrorResponse(idNode, errCode, errMsg), true);
                return (MakeResultResponse(idNode, res!), true);
            }

            case "prompts/list":
            {
                var prompts = await ListPromptsJsonAsync(ct).ConfigureAwait(false);
                return (MakeResultResponse(idNode, new JsonObject { ["prompts"] = prompts }), true);
            }

            case "prompts/get":
            {
                var promptName = GetString(paramsObj, "name").Trim();
                if (string.IsNullOrEmpty(promptName))
                    return (MakeErrorResponse(idNode, -32602, "Missing required 'name' parameter."), true);

                var promptArgs = paramsObj.TryGetPropertyValue("arguments", out var paNode) && paNode is JsonObject pao
                    ? pao
                    : new JsonObject();

                var (res, errCode, errMsg) = await DispatchPromptGetAsync(promptName, promptArgs, ct).ConfigureAwait(false);
                if (errCode != 0)
                    return (MakeErrorResponse(idNode, errCode, errMsg), true);
                return (MakeResultResponse(idNode, res!), true);
            }

            default:
                return (MakeErrorResponse(idNode, -32601, $"Method not found: {method}"), true);
        }
    }

    private async Task<string> ResolveAuditToolNameAsync(string toolName, CancellationToken ct)
    {
        if (McpToolCatalog.CoreAndSculptingToolNames.Contains(toolName))
            return toolName;

        var spec = await LoadActiveWorkspaceSpecAsync(ct).ConfigureAwait(false);
        if (spec is not null && spec.McpExports.Any(e =>
                string.Equals(e.Kind, "tool", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(e.Name, toolName, StringComparison.Ordinal)))
        {
            return toolName;
        }

        return "(unknown)";
    }

    private void EmitAudit(string toolName, bool ok)
    {
        if (_options.AuditCallback is null)
            return;

        // Metadata-only audit entry: zero email bodies, subjects, recipients, or arguments.
        _options.AuditCallback(new McpAuditEntry(
            Id: 0,
            UserId: _options.AuditUserId,
            TokenId: _options.AuditTokenId,
            ToolName: toolName,
            Ok: ok,
            ExecutedAt: DateTimeOffset.UtcNow));
    }

    private async Task<(JsonObject Payload, bool IsError)> DispatchToolAsync(
        string name,
        JsonObject args,
        McpPolicy policy,
        CancellationToken ct)
    {
        try
        {
            return name switch
            {
                // Core Mailien tools (31)
                "list_accounts" => await ToolListAccountsAsync(policy, ct).ConfigureAwait(false),
                "list_mailboxes" => await ToolListMailboxesAsync(args, ct).ConfigureAwait(false),
                "list_threads" => await ToolListThreadsAsync(args, ct).ConfigureAwait(false),
                "search_emails" => await ToolSearchEmailsAsync(args, ct).ConfigureAwait(false),
                "get_thread" => await ToolGetThreadAsync(args, ct).ConfigureAwait(false),
                "get_message" => await ToolGetMessageAsync(args, ct).ConfigureAwait(false),
                "download_attachment" => await ToolDownloadAttachmentAsync(args, ct).ConfigureAwait(false),
                "update_thread" => await ToolUpdateThreadAsync(args, policy, ct).ConfigureAwait(false),
                "delete_thread" => await ToolDeleteThreadAsync(args, policy, ct).ConfigureAwait(false),
                "sync_mail" => await ToolSyncMailAsync(args, ct).ConfigureAwait(false),
                "send_email" => await ToolSendEmailAsync(args, policy, ct).ConfigureAwait(false),
                "reply_to_message" => await ToolReplyToMessageAsync(args, policy, ct).ConfigureAwait(false),
                "forward_message" => await ToolForwardMessageAsync(args, policy, ct).ConfigureAwait(false),
                "list_drafts" => await ToolListDraftsAsync(args, ct).ConfigureAwait(false),
                "save_draft" => await ToolSaveDraftAsync(args, ct).ConfigureAwait(false),
                "delete_draft" => await ToolDeleteDraftAsync(args, ct).ConfigureAwait(false),
                "send_draft" => await ToolSendDraftAsync(args, policy, ct).ConfigureAwait(false),
                "list_calendars" => await ToolListCalendarsAsync(args, ct).ConfigureAwait(false),
                "list_calendar_events" => await ToolListCalendarEventsAsync(args, ct).ConfigureAwait(false),
                "save_calendar_event" => await ToolSaveCalendarEventAsync(args, ct).ConfigureAwait(false),
                "delete_calendar_event" => await ToolDeleteCalendarEventAsync(args, ct).ConfigureAwait(false),
                "rsvp_invite" => await ToolRsvpInviteAsync(args, policy, ct).ConfigureAwait(false),
                "list_address_books" => await ToolListAddressBooksAsync(args, ct).ConfigureAwait(false),
                "search_contacts" => await ToolSearchContactsAsync(args, ct).ConfigureAwait(false),
                "save_contact" => await ToolSaveContactAsync(args, ct).ConfigureAwait(false),
                "delete_contact" => await ToolDeleteContactAsync(args, ct).ConfigureAwait(false),
                "check_email_scam" => await ToolCheckEmailScamAsync(args, ct).ConfigureAwait(false),
                "list_scam_alerts" => await ToolListScamAlertsAsync(args, ct).ConfigureAwait(false),
                "block_scam_sender" => await ToolBlockScamSenderAsync(args, ct).ConfigureAwait(false),
                "unblock_scam_sender" => await ToolUnblockScamSenderAsync(args, ct).ConfigureAwait(false),
                "list_blocked_senders" => await ToolListBlockedSendersAsync(ct).ConfigureAwait(false),

                // Malleable spec sculpting tools (4)
                "list_components" => ToolListComponents(),
                "validate_workspace_spec" => ToolValidateWorkspaceSpec(args),
                "simulate_workspace_spec" => await ToolSimulateWorkspaceSpecAsync(args, ct).ConfigureAwait(false),
                "propose_workspace_change" => await ToolProposeWorkspaceChangeAsync(args, ct).ConfigureAwait(false),

                // Dynamic WorkspaceSpec.McpExports tools (strictly read-only; cannot shadow built-ins)
                _ => await DispatchDynamicToolAsync(name, args, ct).ConfigureAwait(false)
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (MakeToolErrorPayload($"Tool '{name}' failed: {ex.Message}"), true);
        }
    }

    private async Task<(JsonObject? Result, int ErrorCode, string ErrorMessage)> DispatchResourceReadAsync(
        string uri,
        CancellationToken ct)
    {
        JsonObject WrapJson(JsonObject payload) => new()
        {
            ["contents"] = new JsonArray(new JsonObject
            {
                ["uri"] = uri,
                ["mimeType"] = "application/json",
                ["text"] = payload.ToJsonString(new JsonSerializerOptions { WriteIndented = true })
            })
        };

        if (uri == "mailien://accounts")
        {
            var (res, _) = await ToolListAccountsAsync(Policy, ct).ConfigureAwait(false);
            return (WrapJson(res), 0, string.Empty);
        }

        if (uri == "mailien://mailboxes")
        {
            var (res, _) = await ToolListMailboxesAsync(new JsonObject(), ct).ConfigureAwait(false);
            return (WrapJson(res), 0, string.Empty);
        }

        if (uri == "mailien://inbox/summary")
        {
            var (recentRes, _) = await ToolListThreadsAsync(new JsonObject
            {
                ["scope"] = "unified:inbox",
                ["limit"] = 20
            }, ct).ConfigureAwait(false);

            var allInbox = await _options.LocalStore.ListThreadsAsync(label: "inbox", limit: 1000, ct: ct).ConfigureAwait(false);
            var unreadInbox = allInbox.Count(t => t.UnreadCount > 0);
            var allStarred = allInbox.Count(t => t.IsStarred && t.UnreadCount > 0);
            var drafts = await _options.LocalStore.ListDraftsAsync(ct: ct).ConfigureAwait(false);

            var summary = new JsonObject
            {
                ["unread"] = new JsonObject
                {
                    ["inbox"] = unreadInbox,
                    ["starred"] = allStarred,
                    ["drafts"] = drafts.Count
                },
                ["recent_inbox_threads"] = recentRes["threads"]?.DeepClone() ?? new JsonArray()
            };
            return (WrapJson(summary), 0, string.Empty);
        }

        if (uri.StartsWith("mailien://thread/", StringComparison.Ordinal))
        {
            var threadId = Uri.UnescapeDataString(uri["mailien://thread/".Length..]);
            var (res, isErr) = await ToolGetThreadAsync(new JsonObject { ["thread_id"] = threadId }, ct).ConfigureAwait(false);
            if (isErr)
                return (null, -32002, GetString(res, "error", "Thread not found."));
            return (WrapJson(res), 0, string.Empty);
        }

        if (uri.StartsWith("mailien://message/", StringComparison.Ordinal))
        {
            var msgId = Uri.UnescapeDataString(uri["mailien://message/".Length..]);
            var (res, isErr) = await ToolGetMessageAsync(new JsonObject { ["message_id"] = msgId }, ct).ConfigureAwait(false);
            if (isErr)
                return (null, -32002, GetString(res, "error", "Message not found."));
            return (WrapJson(res), 0, string.Empty);
        }

        if (uri.StartsWith("mailien://exports/", StringComparison.Ordinal))
        {
            var exportId = Uri.UnescapeDataString(uri["mailien://exports/".Length..]);
            var (res, errCode, errMsg) = await ReadDynamicResourceAsync(exportId, ct).ConfigureAwait(false);
            if (errCode != 0)
                return (null, errCode, errMsg);
            return (WrapJson(res!), 0, string.Empty);
        }

        return (null, -32002, $"Resource not found: {uri}");
    }

    private async Task<(JsonObject? Result, int ErrorCode, string ErrorMessage)> DispatchPromptGetAsync(
        string name,
        JsonObject args,
        CancellationToken ct)
    {
        static JsonObject Msg(string text) => new()
        {
            ["role"] = "user",
            ["content"] = new JsonObject
            {
                ["type"] = "text",
                ["text"] = text
            }
        };

        if (name == "triage_inbox")
        {
            var acc = GetString(args, "account_id").Trim();
            var focus = string.IsNullOrEmpty(acc) ? "all accounts" : $"account {acc}";
            return (new JsonObject
            {
                ["description"] = "Triage unread inbox emails",
                ["messages"] = new JsonArray(Msg(
                    $"List unread inbox threads across {focus} using list_threads(scope='unified:inbox', filter='unread'). " +
                    "Group them into Urgent/Action Required, Needs Reply, FYI/Newsletters, and Spam/Deletable. " +
                    "Summarize each group concisely and ask before executing destructive actions."))
            }, 0, string.Empty);
        }

        if (name == "draft_reply")
        {
            var tid = GetString(args, "thread_id").Trim();
            if (string.IsNullOrEmpty(tid))
                return (null, -32602, "Missing required prompt argument 'thread_id'.");

            var intent = GetString(args, "intent").Trim();
            var intentClause = string.IsNullOrEmpty(intent)
                ? "Draft an appropriate, clear, concise reply."
                : $"Reply intent: {intent}";

            return (new JsonObject
            {
                ["description"] = "Draft a reply to an email thread",
                ["messages"] = new JsonArray(Msg(
                    $"Read thread '{tid}' with get_thread, then save a reply draft using reply_to_message(thread_id='{tid}', as_draft=true). {intentClause}"))
            }, 0, string.Empty);
        }

        if (name == "daily_briefing")
        {
            var today = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd");
            return (new JsonObject
            {
                ["description"] = "Daily schedule and unread email briefing",
                ["messages"] = new JsonArray(Msg(
                    $"Create a concise daily briefing for {today}: call list_calendar_events(start_date='{today}', end_date='{today}') " +
                    "and list_threads(scope='unified:inbox', filter='unread', limit=20), then summarize today's meetings and top priority unread emails."))
            }, 0, string.Empty);
        }

        return await GetDynamicPromptAsync(name, args, ct).ConfigureAwait(false);
    }

    private IMailProvider? ResolveMailProvider(string accountId) =>
        _options.MailProviderResolver?.Invoke(accountId) ?? _options.MailProvider;

    private async Task<(AccountRecord? Account, IdentityRecord? Identity, string? Error)> ResolveIdentityAsync(
        string accountId,
        string identityId,
        string fromEmail,
        CancellationToken ct)
    {
        var accounts = await _options.LocalStore.GetAccountsAsync(ct).ConfigureAwait(false);
        if (accounts.Count == 0)
            return (null, null, "No email accounts are configured.");

        var allIdentities = new List<IdentityRecord>();
        foreach (var acc in accounts)
        {
            var ids = await _options.LocalStore.GetIdentitiesAsync(acc.Id, ct).ConfigureAwait(false);
            allIdentities.AddRange(ids);
        }

        if (!string.IsNullOrWhiteSpace(identityId))
        {
            var match = allIdentities.FirstOrDefault(i => i.Id == identityId.Trim());
            if (match is null)
                return (null, null, $"Identity not found: {identityId}");
            var acc = accounts.FirstOrDefault(a => a.Id == match.AccountId);
            return acc is null
                ? (null, null, $"Account not found for identity: {identityId}")
                : (acc, match, null);
        }

        if (!string.IsNullOrWhiteSpace(fromEmail))
        {
            var wanted = fromEmail.Trim();
            var match = allIdentities.FirstOrDefault(i =>
                string.Equals(i.Email, wanted, StringComparison.OrdinalIgnoreCase) &&
                (string.IsNullOrWhiteSpace(accountId) || i.AccountId == accountId.Trim()));
            if (match is null)
                return (null, null, $"No configured sending identity matches from_email: {wanted}");
            var acc = accounts.FirstOrDefault(a => a.Id == match.AccountId);
            return acc is null
                ? (null, null, $"Account not found for identity: {match.Id}")
                : (acc, match, null);
        }

        if (!string.IsNullOrWhiteSpace(accountId))
        {
            var acc = accounts.FirstOrDefault(a => a.Id == accountId.Trim());
            if (acc is null)
                return (null, null, $"Account not found: {accountId}");
            var id = allIdentities.FirstOrDefault(i => i.AccountId == acc.Id && i.IsDefault)
                ?? allIdentities.FirstOrDefault(i => i.AccountId == acc.Id)
                ?? new IdentityRecord($"{acc.Id}::default", acc.Id, acc.Email, acc.DisplayName, null, string.Empty, true);
            return (acc, id, null);
        }

        var defaultId = allIdentities.FirstOrDefault(i => i.IsDefault) ?? allIdentities.FirstOrDefault();
        if (defaultId is not null)
        {
            var acc = accounts.FirstOrDefault(a => a.Id == defaultId.AccountId);
            if (acc is not null)
                return (acc, defaultId, null);
        }

        var fallbackAcc = accounts[0];
        var fallbackId = new IdentityRecord($"{fallbackAcc.Id}::default", fallbackAcc.Id, fallbackAcc.Email, fallbackAcc.DisplayName, null, string.Empty, true);
        return (fallbackAcc, fallbackId, null);
    }
}
