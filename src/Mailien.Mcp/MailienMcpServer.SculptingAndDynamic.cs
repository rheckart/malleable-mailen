using System.Globalization;
using System.Text.Json.Nodes;
using Mailien.AI;
using Mailien.Domain;
using Mailien.Scripting;
using Mailien.Scripting.Api;
using Mailien.Specs;
using static Mailien.Mcp.JsonRpcHelpers;

namespace Mailien.Mcp;

public sealed partial class MailienMcpServer
{
    async Task<WorkspaceSpec?> LoadActiveWorkspaceSpecAsync(CancellationToken ct)
    {
        if (options.ActiveWorkspaceSpecAsyncProvider is not null)
            return await options.ActiveWorkspaceSpecAsyncProvider(ct).ConfigureAwait(false);

        if (options.ActiveWorkspaceSpecProvider is not null)
            return options.ActiveWorkspaceSpecProvider();

        var rev = await options.LocalStore.GetActiveSpecRevisionAsync(ct).ConfigureAwait(false);
        if (rev is null || string.IsNullOrWhiteSpace(rev.SpecYaml))
            return null;

        try
        {
            return WorkspaceSpecCodec.DeserializeYaml(rev.SpecYaml);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    static void AppendDynamicTools(JsonArray tools, WorkspaceSpec spec)
    {
        var seen = new HashSet<string>(McpToolCatalog.CoreAndSculptingToolNames, StringComparer.Ordinal);
        foreach (var export in spec.McpExports)
        {
            if (!string.Equals(export.Kind, "tool", StringComparison.OrdinalIgnoreCase))
                continue;
            if (string.IsNullOrWhiteSpace(export.Name) || !seen.Add(export.Name))
                continue;

            tools.Add((JsonNode)MakeToolDef(
                export.Name,
                string.IsNullOrWhiteSpace(export.Description)
                    ? $"Dynamic WorkspaceSpec export tool '{export.Id}'."
                    : export.Description,
                new JsonObject
                {
                    ["query"] = PropStr("Optional extra query filter."),
                    ["limit"] = PropInt("Maximum items to return (default 50, max 200)."),
                    ["offset"] = PropInt("Pagination offset (default 0).")
                },
                [],
                readOnly: true,
                destructive: false,
                idempotent: true,
                openWorld: false));
        }
    }

    static void AppendDynamicResources(JsonArray resources, WorkspaceSpec spec)
    {
        foreach (var export in spec.McpExports)
        {
            if (!string.Equals(export.Kind, "resource", StringComparison.OrdinalIgnoreCase))
                continue;
            if (string.IsNullOrWhiteSpace(export.Id))
                continue;

            resources.Add((JsonNode)new JsonObject
            {
                ["uri"] = $"mailien://exports/{Uri.EscapeDataString(export.Id)}",
                ["name"] = string.IsNullOrWhiteSpace(export.Name) ? export.Id : export.Name,
                ["description"] = export.Description,
                ["mimeType"] = "application/json"
            });
        }
    }

    static void AppendDynamicPrompts(JsonArray prompts, WorkspaceSpec spec)
    {
        var seen = new HashSet<string>(McpToolCatalog.BuiltInPromptNames, StringComparer.Ordinal);
        foreach (var export in spec.McpExports)
        {
            if (!string.Equals(export.Kind, "prompt", StringComparison.OrdinalIgnoreCase))
                continue;
            if (string.IsNullOrWhiteSpace(export.Name) || !seen.Add(export.Name))
                continue;

            prompts.Add((JsonNode)new JsonObject
            {
                ["name"] = export.Name,
                ["description"] = export.Description,
                ["arguments"] = new JsonArray(
                    new JsonObject
                    {
                        ["name"] = "query",
                        ["description"] = "Optional query refinement.",
                        ["required"] = false
                    })
            });
        }
    }

    async Task<(JsonObject, bool)> DispatchDynamicToolAsync(string name, JsonObject args, CancellationToken ct)
    {
        var spec = await LoadActiveWorkspaceSpecAsync(ct).ConfigureAwait(false);
        var export = spec?.McpExports.FirstOrDefault(e =>
            string.Equals(e.Kind, "tool", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(e.Name, name, StringComparison.Ordinal));

        if (export is null)
            return (MakeToolErrorPayload($"Unknown tool: {name}"), true);

        if (!export.ReadOnly)
            return (MakeToolErrorPayload($"Dynamic MCP export tool '{name}' is not permitted to perform mutating actions."), true);

        string extraQuery = GetString(args, "query").Trim();
        int limit = Math.Clamp(GetInt(args, "limit", 50), 1, 200);
        int offset = Math.Max(0, GetInt(args, "offset", 0));
        return await ExecuteDynamicReadExportAsync(export, extraQuery, limit, offset, ct).ConfigureAwait(false);
    }

    async Task<(JsonObject? Result, int ErrorCode, string ErrorMessage)> ReadDynamicResourceAsync(
        string exportId,
        CancellationToken ct)
    {
        var spec = await LoadActiveWorkspaceSpecAsync(ct).ConfigureAwait(false);
        var export = spec?.McpExports.FirstOrDefault(e =>
            string.Equals(e.Kind, "resource", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(e.Id, exportId, StringComparison.Ordinal));

        if (export is null)
            return (null, -32002, $"Dynamic MCP export resource not found: {exportId}");

        var (payload, isErr) = await ExecuteDynamicReadExportAsync(export, null, 200, 0, ct).ConfigureAwait(false);
        if (isErr)
            return (null, -32002, GetString(payload, "error", "Export execution failed."));
        return (payload, 0, string.Empty);
    }

    async Task<(JsonObject, bool)> ExecuteDynamicReadExportAsync(
        McpExportSpec export,
        string? extraQuery,
        int limit,
        int offset,
        CancellationToken ct)
    {
        string combinedQuery = string.Join(' ',
            new[] { export.Query?.Trim(), extraQuery?.Trim() }.Where(s => !string.IsNullOrEmpty(s)));

        if (!string.IsNullOrWhiteSpace(export.AnnotationNamespace))
        {
            if (options.QueryEngine is null)
                return (MakeToolErrorPayload($"QueryEngine is required to read annotation namespace '{export.AnnotationNamespace}'."), true);

            var annotations = await options.QueryEngine.QueryAnnotationsAsync(
                export.AnnotationNamespace,
                string.IsNullOrEmpty(combinedQuery) ? null : combinedQuery,
                limit,
                ct).ConfigureAwait(false);

            var arr = new JsonArray();
            foreach (var a in annotations.Skip(offset).Take(limit))
                arr.Add((JsonNode)AnnotationToJson(a));

            return (new JsonObject
            {
                ["ok"] = true,
                ["export_id"] = export.Id,
                ["export_name"] = export.Name,
                ["kind"] = "annotations",
                ["namespace"] = export.AnnotationNamespace,
                ["count"] = arr.Count,
                ["annotations"] = arr
            }, false);
        }

        IReadOnlyList<ThreadRecord> threads;
        if (options.QueryEngine is not null)
        {
            threads = await options.QueryEngine.QueryThreadsAsync(combinedQuery, limit, offset, ct).ConfigureAwait(false);
        }
        else
        {
            threads = await options.LocalStore.ListThreadsAsync(limit: limit, offset: offset, ct: ct).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(combinedQuery))
            {
                threads = [.. threads
                    .Where(t =>
                        t.Subject.Contains(combinedQuery, StringComparison.OrdinalIgnoreCase) ||
                        t.Snippet.Contains(combinedQuery, StringComparison.OrdinalIgnoreCase))];
            }
        }

        var threadArr = new JsonArray();
        foreach (var t in threads)
            threadArr.Add((JsonNode)ThreadToJson(t));

        return (new JsonObject
        {
            ["ok"] = true,
            ["export_id"] = export.Id,
            ["export_name"] = export.Name,
            ["kind"] = "threads",
            ["query"] = combinedQuery,
            ["count"] = threadArr.Count,
            ["threads"] = threadArr
        }, false);
    }

    async Task<(JsonObject? Result, int ErrorCode, string ErrorMessage)> GetDynamicPromptAsync(
        string name,
        JsonObject args,
        CancellationToken ct)
    {
        var spec = await LoadActiveWorkspaceSpecAsync(ct).ConfigureAwait(false);
        var export = spec?.McpExports.FirstOrDefault(e =>
            string.Equals(e.Kind, "prompt", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(e.Name, name, StringComparison.Ordinal));

        if (export is null)
            return (null, -32602, $"Unknown prompt: {name}");

        string extraQuery = GetString(args, "query").Trim();
        var promptText = new System.Text.StringBuilder();
        _ = promptText.AppendLine(string.IsNullOrWhiteSpace(export.Description)
            ? $"Run workspace workflow '{export.Name}'."
            : export.Description);

        if (!string.IsNullOrWhiteSpace(export.AnnotationNamespace))
            _ = promptText.AppendLine(CultureInfo.InvariantCulture, $"Target annotation namespace: {export.AnnotationNamespace}");
        if (!string.IsNullOrWhiteSpace(export.Query))
            _ = promptText.AppendLine(CultureInfo.InvariantCulture, $"Base query: {export.Query}");
        if (!string.IsNullOrWhiteSpace(extraQuery))
            _ = promptText.AppendLine(CultureInfo.InvariantCulture, $"Additional filter: {extraQuery}");

        return (new JsonObject
        {
            ["description"] = export.Description,
            ["messages"] = new JsonArray(new JsonObject
            {
                ["role"] = "user",
                ["content"] = new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = promptText.ToString().TrimEnd()
                }
            })
        }, 0, string.Empty);
    }

    static (JsonObject, bool) ToolListComponents()
    {
        var components = new JsonArray();
        foreach (var descriptor in ComponentRegistry.Components.Values.OrderBy(c => c.Name, StringComparer.Ordinal))
        {
            components.Add((JsonNode)new JsonObject
            {
                ["name"] = descriptor.Name,
                ["description"] = descriptor.Description,
                ["allowed_props"] = StringListToJson(descriptor.AllowedProps)
            });
        }

        return (new JsonObject
        {
            ["ok"] = true,
            ["components"] = components,
            ["layout_types"] = StringListToJson(ComponentRegistry.LayoutTypes.Order(StringComparer.Ordinal)),
            ["layout_directions"] = StringListToJson(ComponentRegistry.LayoutDirections.Order(StringComparer.Ordinal)),
            ["breakpoints"] = StringListToJson(ComponentRegistry.Breakpoints.Order(StringComparer.Ordinal)),
            ["events"] = StringListToJson(ComponentRegistry.Events.Order(StringComparer.Ordinal)),
            ["run_on_targets"] = StringListToJson(ComponentRegistry.RunOnTargets.Order(StringComparer.Ordinal)),
            ["action_types"] = StringListToJson(ComponentRegistry.ActionTypes.Order(StringComparer.Ordinal)),
            ["theme_sources"] = StringListToJson(ComponentRegistry.ThemeSources.Order(StringComparer.Ordinal)),
            ["theme_densities"] = StringListToJson(ComponentRegistry.ThemeDensities.Order(StringComparer.Ordinal)),
            ["extractor_sources"] = StringListToJson(ComponentRegistry.ExtractorSources.Order(StringComparer.Ordinal)),
            ["extractor_value_types"] = StringListToJson(ComponentRegistry.ExtractorValueTypes.Order(StringComparer.Ordinal)),
            ["mcp_export_kinds"] = StringListToJson(ComponentRegistry.McpExportKinds.Order(StringComparer.Ordinal))
        }, false);
    }

    (JsonObject, bool) ToolValidateWorkspaceSpec(JsonObject args)
    {
        string yaml = GetString(args, "spec_yaml");
        if (string.IsNullOrWhiteSpace(yaml))
            return (MakeToolErrorPayload("Missing required 'spec_yaml' parameter."), true);

        WorkspaceSpec spec;
        try
        {
            spec = WorkspaceSpecCodec.DeserializeYaml(yaml);
        }
        catch (Exception ex)
        {
            return (new JsonObject
            {
                ["ok"] = true,
                ["valid"] = false,
                ["errors"] = new JsonArray(new JsonObject
                {
                    ["code"] = "MLNSPEC_YAML",
                    ["path"] = "$",
                    ["message"] = ex.Message
                }),
                ["warnings"] = new JsonArray(),
                ["security_diagnostics"] = new JsonArray()
            }, false);
        }

        var validation = WorkspaceSpecValidator.Validate(spec);
        var security = compiler.AnalyzeWorkspaceSpec(spec);

        var errorsArr = new JsonArray();
        foreach (var e in validation.Errors)
        {
            errorsArr.Add((JsonNode)new JsonObject
            {
                ["code"] = e.Code,
                ["path"] = e.Path,
                ["message"] = e.Message
            });
        }

        var warningsArr = new JsonArray();
        foreach (var w in validation.Warnings)
        {
            warningsArr.Add((JsonNode)new JsonObject
            {
                ["code"] = w.Code,
                ["path"] = w.Path,
                ["message"] = w.Message
            });
        }

        var secArr = new JsonArray();
        foreach (var d in security.Diagnostics)
        {
            secArr.Add((JsonNode)new JsonObject
            {
                ["code"] = d.Code,
                ["message"] = d.Message
            });
        }

        bool valid = validation.IsValid && security.Diagnostics.Count == 0;
        return (new JsonObject
        {
            ["ok"] = true,
            ["valid"] = valid,
            ["sha256"] = WorkspaceSpecCodec.ComputeSha256Hex(yaml),
            ["errors"] = errorsArr,
            ["warnings"] = warningsArr,
            ["security_diagnostics"] = secArr,
            ["capabilities"] = StringListToJson(security.Capabilities.AllCapabilities())
        }, false);
    }

    async Task<(JsonObject, bool)> ToolSimulateWorkspaceSpecAsync(JsonObject args, CancellationToken ct)
    {
        string yaml = GetString(args, "spec_yaml");
        if (string.IsNullOrWhiteSpace(yaml))
            return (MakeToolErrorPayload("Missing required 'spec_yaml' parameter."), true);

        int limit = Math.Clamp(GetInt(args, "limit", 50), 1, 200);
        WorkspaceSpec spec;
        try
        {
            spec = WorkspaceSpecCodec.DeserializeYaml(yaml);
        }
        catch (Exception ex)
        {
            return (MakeToolErrorPayload($"Invalid WorkspaceSpec YAML: {ex.Message}"), true);
        }

        var emails = options.SimulationEmailsProvider is not null
            ? options.SimulationEmailsProvider()
            : await BuildSimulationEmailsFromStoreAsync(limit, ct).ConfigureAwait(false);

        var report = simulator.Simulate(spec, emails, DateTimeOffset.UtcNow);
        var resultsArr = new JsonArray();
        foreach (var r in report.Results)
        {
            var actionsArr = new JsonArray();
            foreach (var a in r.PlannedActions)
            {
                var paramsObj = new JsonObject();
                foreach (var (pk, pv) in a.Params)
                    paramsObj[pk] = pv?.ToString();

                actionsArr.Add((JsonNode)new JsonObject
                {
                    ["type"] = a.Type,
                    ["params"] = paramsObj
                });
            }

            var annotationsObj = new JsonObject();
            foreach (var (ns, fields) in r.ExtractedAnnotations)
            {
                var fieldsObj = new JsonObject();
                foreach (var (fk, fv) in fields)
                    fieldsObj[fk] = fv?.ToString();
                annotationsObj[ns] = fieldsObj;
            }

            resultsArr.Add((JsonNode)new JsonObject
            {
                ["message_id"] = r.MessageId,
                ["matched_rules"] = StringListToJson(r.MatchedRules),
                ["planned_actions"] = actionsArr,
                ["extracted_annotations"] = annotationsObj
            });
        }

        var runtimeErrs = new JsonArray();
        foreach (var err in report.RuntimeErrors)
        {
            runtimeErrs.Add((JsonNode)new JsonObject
            {
                ["code"] = err.Code,
                ["message"] = err.Message
            });
        }

        return (new JsonObject
        {
            ["ok"] = true,
            ["email_count"] = emails.Count,
            ["matched_email_count"] = report.Results.Count(r => r.MatchedRules.Count > 0),
            ["elapsed_ms"] = report.ElapsedMs,
            ["results"] = resultsArr,
            ["runtime_errors"] = runtimeErrs
        }, false);
    }

    async Task<IReadOnlyList<SimulationEmail>> BuildSimulationEmailsFromStoreAsync(int limit, CancellationToken ct)
    {
        var threads = await options.LocalStore.ListThreadsAsync(limit: limit, ct: ct).ConfigureAwait(false);
        var contacts = await options.LocalStore.GetContactsAsync(limit: 500, ct: ct).ConfigureAwait(false);
        var accounts = await options.LocalStore.GetAccountsAsync(ct).ConfigureAwait(false);
        var me = accounts.Count > 0
            ? new UserView(accounts[0].Email, accounts[0].DisplayName)
            : new UserView("me@example.com", "Me");

        var now = DateTimeOffset.UtcNow;
        var events = await options.LocalStore.GetCalendarEventsAsync(now, now.AddDays(14), ct: ct).ConfigureAwait(false);
        var meetingTuples = events
            .SelectMany(ev => ev.AttendeeEmails.Select(email => (email, ev.Start, ev.End)))
            .ToList();
        var calendar = new CalendarView(meetingTuples, now);

        var emails = new List<SimulationEmail>();
        foreach (var t in threads)
        {
            if (emails.Count >= limit)
                break;

            var msgs = await options.LocalStore.GetMessagesByThreadAsync(t.Id, ct).ConfigureAwait(false);
            var msg = msgs.OrderByDescending(m => m.Date).FirstOrDefault();
            if (msg is null)
                continue;

            var contact = contacts.FirstOrDefault(c =>
                c.Emails.Any(e => string.Equals(e, msg.From.Email, StringComparison.OrdinalIgnoreCase)));
            string domainName = ExtractDomain(msg.From.Email);
            var intel = string.IsNullOrEmpty(domainName)
                ? null
                : await options.LocalStore.GetDomainIntelAsync(domainName, ct).ConfigureAwait(false);

            emails.Add(new SimulationEmail(
                new MessageView(
                    msg.Id, msg.ThreadId, msg.Subject, msg.BodyText, msg.Snippet,
                    new EmailAddressView(msg.From.Name, msg.From.Email),
                    [.. msg.To.Select(r => new EmailAddressView(r.Name, r.Email))],
                    [.. msg.Cc.Select(r => new EmailAddressView(r.Name, r.Email))],
                    msg.Date, msg.IsRead, msg.IsStarred, msg.HasListUnsubscribe,
                    msg.AuthResults, msg.Labels,
                    [.. msg.Attachments.Select(a => new AttachmentView(a.Filename, a.MimeType, a.SizeBytes))],
                    msg.LinkHosts, msg.LocalScamScore),
                new ThreadView(t.Id, t.Subject, t.MessageCount, t.UnreadCount, t.IsStarred, t.Labels),
                new SenderView(
                    msg.From.Email,
                    msg.From.Name,
                    contact is not null,
                    contact?.Groups ?? [],
                    HasSentReplyTo: false),
                intel is not null
                    ? new DomainIntelView(intel.Domain, intel.AgeDays, intel.Registrar, intel.HasMxRecord, intel.HasWebRecord, intel.EspHint)
                    : new DomainIntelView(domainName, 365, "unknown", true, true, string.Empty),
                calendar,
                me));
        }

        return emails;
    }

    async Task<(JsonObject, bool)> ToolProposeWorkspaceChangeAsync(JsonObject args, CancellationToken ct)
    {
        string prompt = GetString(args, "prompt").Trim();
        if (string.IsNullOrEmpty(prompt))
            return (MakeToolErrorPayload("Missing required 'prompt' parameter."), true);

        if (sculptor is null)
            return (MakeToolErrorPayload("WorkspaceSculptorService is unavailable (no IChatClient configured)."), true);

        string currentSpecYaml = GetString(args, "current_spec_yaml");
        if (string.IsNullOrWhiteSpace(currentSpecYaml))
        {
            var activeRev = await options.LocalStore.GetActiveSpecRevisionAsync(ct).ConfigureAwait(false);
            if (activeRev is not null && !string.IsNullOrWhiteSpace(activeRev.SpecYaml))
            {
                currentSpecYaml = activeRev.SpecYaml;
            }
            else
            {
                var activeSpec = await LoadActiveWorkspaceSpecAsync(ct).ConfigureAwait(false);
                if (activeSpec is not null)
                    currentSpecYaml = WorkspaceSpecCodec.SerializeYaml(activeSpec);
            }
        }

        int maxAttempts = Math.Clamp(GetInt(args, "max_attempts", WorkspaceSculptorService.DefaultMaxAttempts), 1, 5);
        var hints = GetStringList(args, "roslyn_diagnostics_hint");

        var res = await sculptor.SculptAsync(
            new SculptRequest(currentSpecYaml, prompt, hints.Count > 0 ? hints : null),
            maxAttempts,
            ct).ConfigureAwait(false);

        var diagnostics = new JsonArray();
        foreach (var d in res.Diagnostics)
        {
            diagnostics.Add((JsonNode)new JsonObject
            {
                ["code"] = d.Code,
                ["message"] = d.Message
            });
        }

        return (new JsonObject
        {
            ["ok"] = res.Success,
            ["success"] = res.Success,
            ["proposed_spec_yaml"] = res.ProposedSpecYaml,
            ["diff_summary"] = res.DiffSummary,
            ["capabilities"] = res.Capabilities is not null ? StringListToJson(res.Capabilities.AllCapabilities()) : [],
            ["warnings"] = StringListToJson(res.Warnings),
            ["diagnostics"] = diagnostics,
            ["model"] = res.Model,
            ["attempts"] = res.Attempts,
            ["input_tokens"] = res.InputTokens,
            ["output_tokens"] = res.OutputTokens
        }, !res.Success);
    }
}
